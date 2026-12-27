using System;
using System.Collections.Generic;
using System.Linq;

namespace Haulnet;

/// <summary>Why the host removes a player.</summary>
internal enum RefusalCause
{
    /// <summary>Steam says the account has no licence, or refused every ticket the player sent.</summary>
    NotOwned,

    /// <summary>No ticket came in time: no Steam, or a Haulnet version without the check.</summary>
    NoTicket,

    /// <summary>The Steam account already vouches for another player in this game: one copy, one seat.</summary>
    AccountInUse,
}

/// <summary>Why a player stays although Steam confirmed nothing.</summary>
internal enum UncheckedCause
{
    /// <summary>A ticket came, but Steam gave no usable answer.</summary>
    SteamSilent,

    /// <summary>The host has no Steam lobby with its key, or hears nothing from it: no ticket can arrive.</summary>
    NoLobby,
}

/// <summary>What <see cref="OwnershipHost"/> needs from Steam and Photon.</summary>
internal interface IOwnershipHostPort
{
    /// <summary>Steam's <c>BeginAuthSession</c>. False when Steam refuses the ticket at once.</summary>
    bool Begin(ulong account, byte[] ticket);

    /// <summary>Steam's <c>EndAuthSession</c>.</summary>
    void End(ulong account);

    /// <summary>Tells the player that Steam confirmed them, so their mod cancels the ticket.</summary>
    void Confirm(int actor);

    /// <summary>Sends a lobby chat message to the host itself; <see cref="OwnershipHost.LobbyHeard"/> when it arrives.</summary>
    void PingLobby();

    /// <summary>Asks the player's mod for a new ticket.</summary>
    void AskAgain(int actor);

    void Remove(int actor, RefusalCause cause);

    void LeaveUnchecked(int actor, UncheckedCause cause);
}

/// <summary>
/// The host's side of the ownership check: who is waiting, whose ticket Steam is looking at, who stays and who goes.
/// No Steam, Photon or Unity types, so the tests can run it (<see cref="OwnershipCheck"/> connects it).
/// </summary>
/// <remarks>
/// A licensed player must never be removed by mistake, so a player goes only when Steam says the account has no
/// licence, when Steam refused several tickets in a row, or when no ticket came although one could have been
/// delivered. Everything else (Steam silent, no lobby to send a ticket to) lets the player stay and tells the host.
/// All times are the host's own clock, which stands still while the game does not read messages.
/// </remarks>
internal sealed class OwnershipHost
{
    /// <summary>For a player whose game has sent nothing: no Haulnet with the check, or no Steam.</summary>
    public static readonly TimeSpan SilentDeadline = TimeSpan.FromSeconds(45);

    /// <summary>
    /// For a player whose mod has reported in (its nonce came). Longer: in a public game the player gets into the
    /// host's Steam lobby only some time after the room.
    /// </summary>
    public static readonly TimeSpan TicketDeadline = TimeSpan.FromSeconds(90);

    /// <summary>For Steam to answer about a ticket.</summary>
    public static readonly TimeSpan SteamDeadline = TimeSpan.FromSeconds(45);

    /// <summary>A mod that reported in but sent no ticket for this long is asked once more: the chat may be lost.</summary>
    public static readonly TimeSpan ReminderAfter = TimeSpan.FromSeconds(30);

    /// <summary>How often the host checks that lobby chat reaches it, while somebody is waiting.</summary>
    public static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(10);

    /// <summary>The lobby counts as working for this long after the last ping came back: one ping may get lost.</summary>
    public static readonly TimeSpan HeardFor = TimeSpan.FromSeconds(25);

    /// <summary>New tickets asked for after Steam refused one, before the player is removed.</summary>
    public const int MaxNewTickets = 2;

    // Steamworks AuthResponse values (Facepunch.Steamworks, ISteamUser docs).
    public const int ResponseOk = 0;
    public const int ResponseUserNotConnectedToSteam = 1;
    public const int ResponseNoLicenseOrExpired = 2;
    public const int ResponseVacBanned = 3;
    public const int ResponseVacCheckTimedOut = 5;
    public const int ResponseAuthTicketCanceled = 6;
    public const int ResponsePublisherIssuedBan = 9;

    private readonly IOwnershipHostPort _port;
    private readonly TicketMatcher<Ticket> _matcher = new();
    private readonly Dictionary<int, Seat> _seats = new();
    private TimeSpan? _lobbySince;
    private TimeSpan? _pingedAt;
    private TimeSpan? _heardAt;

    public OwnershipHost(IOwnershipHostPort port) => _port = port;

    private enum State
    {
        Waiting,
        Confirmed,
        Unchecked,
        Removed,
    }

    private sealed class Ticket
    {
        public ulong Account;
        public byte[] Bytes = Array.Empty<byte>();
        public bool HostsOwnAccount;
    }

    private sealed class Seat
    {
        public int Actor;
        public State State;
        public TimeSpan Since;       // entered, or asked for a new ticket
        public ulong? Account;
        public bool AtSteam;         // an auth session is open for Account
        public TimeSpan AtSteamSince;
        public Ticket? Held;         // waits until the account's other seat is free
        public int NewTickets;
        public bool Reminded;
    }

    public bool Knows(int actor) => _seats.ContainsKey(actor);

    public void Entered(int actor, TimeSpan now) => _seats[actor] = new Seat { Actor = actor, Since = now };

    public void Left(int actor)
    {
        _matcher.Forget(actor);
        if (_seats.TryGetValue(actor, out var seat))
        {
            Close(seat);
            _seats.Remove(actor);
        }
    }

    /// <summary>The game is over, or the check is off: forget everyone.</summary>
    public void Reset()
    {
        foreach (var seat in _seats.Values)
        {
            Close(seat);
        }

        _seats.Clear();
        _matcher.Clear();
        _lobbySince = null;
        _pingedAt = null;
        _heardAt = null;
    }

    /// <summary>The host's own ping came back through the lobby.</summary>
    public void LobbyHeard(TimeSpan now) => _heardAt = now;

    /// <summary>A player's mod reported in (Photon event).</summary>
    public void NonceArrived(int actor, byte[] nonce, TimeSpan now)
    {
        if (_seats.TryGetValue(actor, out var seat) && _matcher.AddNonce(actor, nonce, out var ticket))
        {
            Take(seat, ticket, now);
        }
    }

    /// <summary>
    /// A ticket came by Steam lobby chat; <paramref name="account"/> is the sender Steam names.
    /// <paramref name="hostsOwnAccount"/>: the host's own Steam account sent it, from a second copy of the game (local
    /// co-op mods). It may vouch for several seats: the host is not checked in the first place.
    /// </summary>
    public void TicketArrived(ulong account, byte[] nonce, byte[] bytes, bool hostsOwnAccount, TimeSpan now)
    {
        var ticket = new Ticket { Account = account, Bytes = bytes, HostsOwnAccount = hostsOwnAccount };
        if (_matcher.AddTicket(account, nonce, ticket, now, out var actor) && _seats.TryGetValue(actor, out var seat))
        {
            Take(seat, ticket, now);
        }
    }

    /// <summary>Steam's answer about an account.</summary>
    public void Answered(ulong account, int response, TimeSpan now)
    {
        var seat = _seats.Values.FirstOrDefault(s => s.AtSteam && s.Account == account);
        if (seat == null)
        {
            return; // an answer about a session that is already closed
        }

        // Closed after the first answer: Steam keeps reporting on an open session (the player cancels the ticket, goes
        // offline), and none of that makes a confirmed copy unlicensed.
        Close(seat);
        if (response == ResponseOk)
        {
            seat.State = State.Confirmed;
            _port.Confirm(seat.Actor);
        }
        else if (seat.State == State.Waiting)
        {
            switch (response)
            {
                case ResponseUserNotConnectedToSteam:
                case ResponseVacCheckTimedOut:
                    LeaveUnchecked(seat, UncheckedCause.SteamSilent);
                    break;
                case ResponseNoLicenseOrExpired:
                case ResponseVacBanned:
                case ResponsePublisherIssuedBan:
                    Remove(seat, RefusalCause.NotOwned);
                    break;
                default:
                    TicketRefused(seat, now); // says something about the ticket, not about the licence
                    break;
            }
        }
    }

    /// <param name="lobbyHasKey">The host's Steam lobby carries its key.</param>
    public void Tick(TimeSpan now, bool lobbyHasKey)
    {
        _matcher.Expire(now - TicketDeadline);
        var waiting = _seats.Values.Where(s => s.State == State.Waiting).ToList();
        if (waiting.Count > 0 && lobbyHasKey && !(now - _pingedAt < PingEvery))
        {
            _pingedAt = now;
            _port.PingLobby();
        }

        // The key alone proves little: Steam shows a lobby's data also to a host who no longer hears its chat (seen in
        // the game 2026-12-27 after another copy on the same account had left the lobby). No player is removed for a
        // ticket the host could not have received.
        _lobbySince = lobbyHasKey && now - _heardAt < HeardFor ? _lobbySince ?? now : null;
        foreach (var seat in waiting)
        {
            Judge(seat, now);
        }
    }

    private void Judge(Seat seat, TimeSpan now)
    {
        if (seat.AtSteam)
        {
            if (now - seat.AtSteamSince >= SteamDeadline)
            {
                LeaveUnchecked(seat, UncheckedCause.SteamSilent); // the session stays open: a late OK still counts
            }

            return;
        }

        if (seat.Held is { } held && !InUse(held, seat))
        {
            AskSteam(seat, held, now);
            return;
        }

        if (_lobbySince is not { } lobbySince)
        {
            if (now - seat.Since >= SilentDeadline)
            {
                LeaveUnchecked(seat, UncheckedCause.NoLobby);
            }

            return;
        }

        var waited = now - (seat.Since > lobbySince ? seat.Since : lobbySince);
        var reportedIn = _matcher.HasNonce(seat.Actor);
        if (waited >= (reportedIn ? TicketDeadline : SilentDeadline))
        {
            if (seat.Held == null)
            {
                Remove(seat, RefusalCause.NoTicket);
            }
            else if (seat.Held.HostsOwnAccount)
            {
                LeaveUnchecked(seat, UncheckedCause.SteamSilent);
            }
            else
            {
                Remove(seat, RefusalCause.AccountInUse);
            }
        }
        else if (reportedIn && seat.Held == null && !seat.Reminded && waited >= ReminderAfter)
        {
            seat.Reminded = true;
            _port.AskAgain(seat.Actor);
        }
    }

    private void Take(Seat seat, Ticket ticket, TimeSpan now)
    {
        if (seat.State == State.Confirmed)
        {
            _port.Confirm(seat.Actor); // so that the player cancels this ticket too
            return;
        }

        if (seat.State == State.Removed || seat.AtSteam)
        {
            return; // Steam is on it already; a stream of new tickets must not put its answer off
        }

        if (InUse(ticket, seat))
        {
            // Usually the same player after a crash: the old actor stays in the room until the server drops it.
            seat.Held = ticket;
            return;
        }

        AskSteam(seat, ticket, now);
    }

    /// <summary>Another seat stands in the way: Steam allows one session per account, Haulnet one seat.</summary>
    private bool InUse(Ticket ticket, Seat seat) => _seats.Values.Any(other =>
        other != seat && other.Account == ticket.Account && other.State != State.Removed
        && (other.AtSteam || !ticket.HostsOwnAccount));

    private void AskSteam(Seat seat, Ticket ticket, TimeSpan now)
    {
        seat.Held = null;
        seat.Account = ticket.Account;
        if (_port.Begin(ticket.Account, ticket.Bytes))
        {
            seat.AtSteam = true;
            seat.AtSteamSince = now;
        }
        else
        {
            TicketRefused(seat, now);
        }
    }

    private void TicketRefused(Seat seat, TimeSpan now)
    {
        if (seat.State != State.Waiting)
        {
            return;
        }

        seat.Account = null;
        if (seat.NewTickets >= MaxNewTickets)
        {
            Remove(seat, RefusalCause.NotOwned);
            return;
        }

        seat.NewTickets++;
        seat.Since = now;
        _port.AskAgain(seat.Actor);
    }

    private void Remove(Seat seat, RefusalCause cause)
    {
        seat.State = State.Removed;
        _port.Remove(seat.Actor, cause);
    }

    private void LeaveUnchecked(Seat seat, UncheckedCause cause)
    {
        seat.State = State.Unchecked;
        _port.LeaveUnchecked(seat.Actor, cause);
    }

    private void Close(Seat seat)
    {
        if (seat.AtSteam)
        {
            seat.AtSteam = false;
            _port.End(seat.Account!.Value);
        }
    }
}
