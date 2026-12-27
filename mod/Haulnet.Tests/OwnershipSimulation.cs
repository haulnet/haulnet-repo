using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Haulnet;
using Xunit;

namespace Haulnet.Tests;

internal sealed class SimulatedTicket
{
    public ulong Account;
    public bool Licensed;
    public double RegisteredAt;
    public bool Cancelled;
}

/// <summary>
/// A host, joining players, Steam and Photon with random delays that stay within what the real services do; repeatable
/// from its seed. Runs the mod's own <see cref="OwnershipHost"/> and <see cref="OwnershipPlayer{T}"/>.
/// </summary>
internal sealed class World : IOwnershipHostPort
{
    public const ulong HostAccount = 1;
    private const double Step = 0.25;

    private static readonly RSA Key = OwnershipCrypto.CreateKey();
    private static readonly string KeyText = OwnershipCrypto.PublicKeyText(Key);

    private readonly OwnershipHost _host;
    private readonly List<(double At, long Order, Action Do)> _events = new();
    private readonly List<SimulatedTicket> _tickets = new();
    private readonly Dictionary<ulong, int> _sessions = new(); // account → session number
    private readonly Dictionary<int, Joiner> _joiners = new();
    private readonly List<string> _story = new();
    private readonly double _keyAt;
    private double _now;
    private double _hostClock;
    private double _hostBusyUntil;
    private long _order;
    private int _session;
    private int _nextActor = 2;
    private ulong _nextAccount = 100;

    public World(int seed)
    {
        Random = new Random(seed);
        _host = new OwnershipHost(this);
        _keyAt = Random.NextDouble() * 30; // public games: the host's lobby comes up to 30 s after the room
    }

    public Random Random { get; }
    public bool JunkSender { get; set; }
    public bool SteamAnswers { get; set; } = true;
    public bool HostHasLobby { get; set; } = true;
    public bool HostHearsLobby { get; set; } = true;
    public double? HostHangsAt { get; set; }
    public string Story => string.Join("\n", _story);
    public int LiveTickets => _tickets.Count(t => !t.Cancelled);

    public double Now => _now;

    public bool LobbyUp(Joiner joiner) => HostHasLobby && _now >= Math.Max(_keyAt - joiner.SeesKeyLate, joiner.InLobbyAt);

    public string KeyFor(Joiner joiner) => _now >= Math.Max(_keyAt, joiner.InLobbyAt) ? KeyText : "";

    public Joiner Join(bool licensed, bool mod = true, ulong? account = null)
    {
        var actor = _nextActor++;
        var joiner = new Joiner(this, actor, account ?? _nextAccount++, licensed)
        {
            InLobbyAt = Math.Max(_now, _keyAt) + Random.NextDouble() * 10,
            SeesKeyLate = Random.NextDouble() * 3,
        };
        _joiners[actor] = joiner;
        ToHost(() => _host.Entered(actor, HostNow), 0);
        if (mod)
        {
            joiner.Start();
        }

        return joiner;
    }

    /// <summary>The player is gone, their tickets and actor linger; the server drops the actor after 10 s.</summary>
    public void Crash(Joiner joiner)
    {
        Tell($"player {joiner.Actor} crashes");
        joiner.Crashed = true;
        ToHost(() => _host.Left(joiner.Actor), 10);
    }

    public void Run(double seconds)
    {
        var end = _now + seconds;
        while (_now < end)
        {
            _now += Step;
            if (HostHangsAt is { } at && _now >= at)
            {
                HostHangsAt = null;
                _hostBusyUntil = _now + 120;
                Tell("the host's PC hangs for 120 s");
            }

            foreach (var due in _events.Where(e => e.At <= _now).OrderBy(e => e.At).ThenBy(e => e.Order).ToList())
            {
                _events.Remove(due);
                due.Do();
            }

            if (_now >= _hostBusyUntil)
            {
                _hostClock += Step;
                if (_now % 1 == 0)
                {
                    _host.Tick(HostNow, HostHasLobby && _now >= _keyAt);
                }
            }

            if (_now % 1 == 0)
            {
                foreach (var joiner in _joiners.Values.Where(j => !j.Crashed))
                {
                    joiner.Tick();
                }

                if (JunkSender)
                {
                    for (var i = 0; i < 20; i++)
                    {
                        ToHost(() => _host.TicketArrived(66, Guid.NewGuid().ToByteArray(), new byte[] { 255 }, false, HostNow), 0);
                    }
                }
            }
        }
    }

    public SimulatedTicket NewTicket(Joiner joiner, double registration)
    {
        var ticket = new SimulatedTicket { Account = joiner.Account, Licensed = joiner.Licensed, RegisteredAt = _now + registration };
        _tickets.Add(ticket);
        return ticket;
    }

    public byte[] Bytes(SimulatedTicket ticket) => BitConverter.GetBytes(_tickets.IndexOf(ticket));

    public void Cancel(SimulatedTicket ticket)
    {
        ticket.Cancelled = true;
        Tell($"ticket {_tickets.IndexOf(ticket)} cancelled");
    }

    public void At(double delay, Action action) => _events.Add((_now + delay, _order++, action));

    /// <summary>Photon events keep their order; the host reads nothing while its game hangs.</summary>
    public void ToHost(Action action, double delay)
    {
        void Deliver()
        {
            if (_now < _hostBusyUntil)
            {
                At(_hostBusyUntil - _now, Deliver);
            }
            else
            {
                action();
            }
        }

        At(delay, Deliver);
    }

    public void Nonce(Joiner joiner, byte[] nonce) => ToHost(() => _host.NonceArrived(joiner.Actor, nonce, HostNow), Random.NextDouble() * 2);

    public void Chat(Joiner joiner, string text) => ToHost(
        () =>
        {
            Assert.True(OwnershipCrypto.TryDecryptChat(Key, text, out var payload));
            Assert.True(OwnershipCrypto.TryUnpack(payload, out var nonce, out _, out var ticket));
            if (!HostHearsLobby)
            {
                return;
            }

            Tell($"ticket {BitConverter.ToInt32(ticket)} of player {joiner.Actor} reaches the host");
            _host.TicketArrived(joiner.Account, nonce, ticket, joiner.Account == HostAccount, HostNow);
        },
        Random.NextDouble() * 3);

    public bool Begin(ulong account, byte[] ticket)
    {
        if (_sessions.ContainsKey(account) || ticket.Length != 4)
        {
            return false; // DuplicateRequest, InvalidTicket
        }

        var session = ++_session;
        _sessions[account] = session;
        var sent = _tickets[BitConverter.ToInt32(ticket)];
        var known = sent.RegisteredAt <= _now;
        if (SteamAnswers)
        {
            ToHost(
                () =>
                {
                    if (_sessions.TryGetValue(account, out var open) && open == session)
                    {
                        var answer = sent.Cancelled ? 6 : !known || sent.Account != account ? 8 : sent.Licensed ? 0 : 2;
                        Tell($"Steam answers {answer} for account {account}");
                        _host.Answered(account, answer, HostNow);
                    }
                },
                0.2 + Random.NextDouble() * 15);
        }

        return true;
    }

    public void End(ulong account) => _sessions.Remove(account);

    public void Confirm(int actor) => ToPlayer(actor, "confirmed", j => j.Side.Confirmed());

    public void PingLobby()
    {
        if (HostHearsLobby)
        {
            ToHost(() => _host.LobbyHeard(HostNow), Random.NextDouble() * 3);
        }
    }

    public void AskAgain(int actor) => ToPlayer(actor, null, j => j.Side.AskedAgain());

    public void Remove(int actor, RefusalCause cause) => ToPlayer(actor, "removed", _ => { });

    public void LeaveUnchecked(int actor, UncheckedCause cause) => ToPlayer(actor, "unchecked", _ => { });

    private TimeSpan HostNow => TimeSpan.FromSeconds(_hostClock);

    private void ToPlayer(int actor, string? outcome, Action<Joiner> action)
    {
        var joiner = _joiners[actor];
        Tell($"host to player {actor}: {outcome ?? "new ticket, please"}");
        joiner.Outcome = outcome ?? joiner.Outcome;
        At(Random.NextDouble() * 2, () =>
        {
            if (!joiner.Crashed)
            {
                action(joiner);
            }
        });
    }

    private void Tell(string what) => _story.Add($"{_now,7:0.00} {what}");
}

internal sealed class Joiner : IOwnershipPlayerPort<SimulatedTicket>
{
    private readonly World _world;
    private bool _started;

    public Joiner(World world, int actor, ulong account, bool licensed)
    {
        _world = world;
        Actor = actor;
        Account = account;
        Licensed = licensed;
        Side = new OwnershipPlayer<SimulatedTicket>(this);
    }

    public OwnershipPlayer<SimulatedTicket> Side { get; }
    public int Actor { get; }
    public ulong Account { get; }
    public bool Licensed { get; }
    public double InLobbyAt { get; set; }
    public double SeesKeyLate { get; set; }
    public bool Crashed { get; set; }
    public string Outcome { get; set; } = "waiting";

    public void Start() => _started = true;

    public void Tick()
    {
        if (_started)
        {
            Side.Tick(TimeSpan.FromSeconds(_world.Now));
        }
    }

    public bool FindHost(out ulong host, out string key)
    {
        host = World.HostAccount;
        key = _world.KeyFor(this);
        return _world.LobbyUp(this);
    }

    public Task<SimulatedTicket?> MakeRegisteredTicket(ulong host)
    {
        var delay = _world.Random.NextDouble() * 8;
        var ticket = _world.NewTicket(this, delay);
        var done = new TaskCompletionSource<SimulatedTicket?>();
        _world.At(delay, () => done.SetResult(ticket));
        return done.Task;
    }

    public SimulatedTicket? MakeTicket(ulong host) => _world.NewTicket(this, 1);
    public byte[] Bytes(SimulatedTicket ticket) => _world.Bytes(ticket);
    public void Cancel(SimulatedTicket ticket, string why) => _world.Cancel(ticket);
    public void SendNonce(byte[] nonce) => _world.Nonce(this, nonce);

    public bool SendChat(string text)
    {
        _world.Chat(this, text);
        return true;
    }

    public void Log(string message)
    {
    }
}
