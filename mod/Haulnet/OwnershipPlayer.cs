using System;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Haulnet;

/// <summary>What <see cref="OwnershipPlayer{T}"/> needs from Steam and Photon. <typeparamref name="T"/>: a ticket.</summary>
internal interface IOwnershipPlayerPort<T> where T : class
{
    /// <summary>This player's Steam ID.</summary>
    ulong Account { get; }

    /// <summary>
    /// The host's Steam ID and key from the Steam lobby of this game. False while the player is not in that lobby; the
    /// key is empty while the lobby has none.
    /// </summary>
    bool FindHost(out ulong host, out string key);

    /// <summary>A ticket for the host, once Steam's servers know it; null when Steam did not register it.</summary>
    Task<T?> MakeRegisteredTicket(ulong host);

    /// <summary>A ticket for the host at once, registered or not; null when Steam makes none.</summary>
    T? MakeTicket(ulong host);

    byte[] Bytes(T ticket);

    void Cancel(T ticket, string why);

    /// <summary>Photon event to the host.</summary>
    void SendNonce(byte[] nonce);

    /// <summary>Steam lobby chat. False when Steam did not take the message.</summary>
    bool SendChat(string text);

    void Log(string message);
}

/// <summary>
/// The joining player's side of the ownership check, for one room at a time: report in, get a ticket, send it, cancel
/// it. No Steam, Photon or Unity types, so the tests can run it (<see cref="OwnershipCheck"/> connects it).
/// </summary>
internal sealed class OwnershipPlayer<T> where T : class
{
    /// <summary>A live ticket works as a Photon Cloud login, so it is cancelled even when the host never answers.</summary>
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromSeconds(120);

    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>Tickets one host can get out of this player in one room.</summary>
    public const int MaxTickets = 4;

    private readonly IOwnershipPlayerPort<T> _port;
    private State _state;
    private byte[]? _nonce;
    private Task<T?>? _making;
    private T? _ticket;
    private ulong _host;
    private string _hostKey = "";
    private int _tickets;
    private TimeSpan _notBefore;
    private TimeSpan _sentAt;
    private bool _saidNoKey;

    public OwnershipPlayer(IOwnershipPlayerPort<T> port) => _port = port;

    private enum State
    {
        NeedsTicket,
        Making,
        Sent,
        Done,      // the host did not answer, or sending failed; the host may ask again
        Confirmed,
    }

    /// <summary>Called about once a second while this player is in someone else's Haulnet game.</summary>
    public void Tick(TimeSpan now)
    {
        if (_nonce == null)
        {
            _nonce = new byte[TicketMatcher<object>.NonceBytes];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(_nonce);
            }

            _port.SendNonce(_nonce); // tells the host at once that a ticket will follow
        }

        switch (_state)
        {
            case State.NeedsTicket when now >= _notBefore:
                Make();
                break;
            case State.Making when _making!.IsCompleted:
                Send(now);
                break;
            case State.Sent when now - _sentAt >= TicketLifetime:
                Cancel("no answer from the host");
                _state = State.Done;
                break;
        }
    }

    /// <summary>The host says Steam confirmed this player.</summary>
    public void Confirmed()
    {
        Cancel("the host confirmed it");
        Abandon();
        _state = State.Confirmed;
    }

    /// <summary>The host needs a new ticket: Steam refused the last one, or none arrived.</summary>
    public void AskedAgain()
    {
        if (_state is not (State.Sent or State.Done) || _tickets >= MaxTickets)
        {
            return; // a ticket is on its way already
        }

        Cancel("the host asked for a new one");
        _state = State.NeedsTicket;
        _notBefore = TimeSpan.Zero;
    }

    public void LeftRoom()
    {
        Cancel("left the room");
        Abandon();
        _state = State.NeedsTicket;
        _nonce = null;
        _tickets = 0;
        _notBefore = TimeSpan.Zero;
        _saidNoKey = false;
    }

    private void Make()
    {
        if (!_port.FindHost(out _host, out _hostKey))
        {
            return; // public games: the player joins the host's Steam lobby some time after the room
        }

        if (_hostKey.Length == 0)
        {
            // Keep looking: the game writes the room name into the lobby first and Haulnet the key last, so the key
            // may only be on its way.
            if (!_saidNoKey)
            {
                _saidNoKey = true;
                _port.Log("the host's lobby has no key (yet); without one the host does not check game ownership.");
            }

            return;
        }

        _tickets++;
        _state = State.Making;
        try
        {
            _making = _port.MakeRegisteredTicket(_host);
        }
        catch (Exception e)
        {
            _making = Task.FromException<T?>(e); // e.g. gone after a game update; Send falls back to a plain ticket
        }
    }

    private void Send(TimeSpan now)
    {
        var made = _making!;
        _making = null;
        _ticket = made.Status == TaskStatus.RanToCompletion ? made.Result : null;
        if (_ticket == null)
        {
            // Steam's servers did not register it in time. Let the host's Steam decide about a plain one: without any
            // ticket the host would have to remove this player.
            _port.Log($"Steam did not register a ticket{(made.Exception is { } e ? $" ({e.GetBaseException().Message})" : "")}; sending an unregistered one.");
            _ticket = _port.MakeTicket(_host);
        }

        if (_ticket == null)
        {
            Retry(now, "Steam made no ticket");
            return;
        }

        string chat;
        try
        {
            chat = OwnershipCrypto.EncryptForChat(_hostKey, OwnershipCrypto.Pack(_nonce!, _port.Account, _port.Bytes(_ticket)));
        }
        catch (Exception e) when (e is FormatException || e is CryptographicException)
        {
            // Only this game: a bad key from one host must not keep this player from proving ownership to the next.
            Cancel("the host's key is unusable");
            _port.Log($"the host's key is unusable ({e.Message}); no ticket sent.");
            _state = State.Done;
            return;
        }

        if (!_port.SendChat(chat))
        {
            Cancel("could not send it");
            Retry(now, "Steam did not take the lobby message");
            return;
        }

        _state = State.Sent;
        _sentAt = now;
        _port.Log("sent the host a Steam ticket.");
    }

    private void Retry(TimeSpan now, string why)
    {
        _state = _tickets < MaxTickets ? State.NeedsTicket : State.Done;
        _notBefore = now + RetryAfter;
        _port.Log(_state == State.Done ? $"{why}; giving up." : $"{why}; trying again.");
    }

    private void Cancel(string why)
    {
        if (_ticket != null)
        {
            _port.Cancel(_ticket, why);
            _ticket = null;
        }
    }

    /// <summary>A ticket still being made is cancelled as soon as it exists.</summary>
    private void Abandon()
    {
        _making?.ContinueWith(
            t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result is { } ticket)
                {
                    _port.Cancel(ticket, "no longer needed");
                }
            },
            TaskContinuationOptions.ExecuteSynchronously);
        _making = null;
    }
}
