using System;
using System.Collections.Generic;
using System.Linq;
using Haulnet;
using Xunit;

namespace Haulnet.Tests;

/// <summary>The host's decisions one by one; <see cref="OwnershipSimulationTests"/> runs both sides together.</summary>
public class OwnershipHostTests
{
    private const ulong Alice = 76561199000000001UL;
    private const ulong Bob = 76561199000000002UL;
    private const ulong HostAccount = 76561199000000099UL;

    private readonly FakePort _port = new();
    private readonly OwnershipHost _host;
    private double _now;

    public OwnershipHostTests() => _host = new OwnershipHost(_port);

    private TimeSpan Now => TimeSpan.FromSeconds(_now);

    [Fact]
    public void ConfirmedPlayerStaysForGood()
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Run(600);
        Assert.Equal(new[] { "begin A", "end A", "confirm 2" }, _port.Log);
    }

    [Fact]
    public void NoSignOfTheModIsRemovedAfter45Seconds()
    {
        _host.Entered(2, Now);
        Run(45);
        Assert.Empty(_port.Log);
        Run(2); // the time starts with the first ping that came back
        Assert.Equal(new[] { "remove 2 NoTicket" }, _port.Log);
        Run(600);
        Assert.Single(_port.Log); // once
    }

    [Fact]
    public void ReportedInPlayerGets90SecondsAndAReminder()
    {
        Join(2);
        Run(90);
        Assert.Equal(new[] { "again 2" }, _port.Log);
        Run(2);
        Assert.Equal(new[] { "again 2", "remove 2 NoTicket" }, _port.Log);
    }

    [Theory]
    [InlineData(1)] // UserNotConnectedToSteam
    [InlineData(5)] // VACCheckTimedOut
    public void SteamTroubleLeavesThePlayerIn(int response)
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, response, Now);
        Run(600);
        Assert.Equal(new[] { "begin A", "end A", "unchecked 2 SteamSilent" }, _port.Log);
    }

    [Theory]
    [InlineData(2)] // NoLicenseOrExpired
    [InlineData(3)] // VACBanned
    [InlineData(9)] // PublisherIssuedBan
    public void NoLicenceIsRemovedAtOnce(int response)
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, response, Now);
        Assert.Equal(new[] { "begin A", "end A", "remove 2 NotOwned" }, _port.Log);
    }

    /// <summary>PR #65 review: Steam may refuse a ticket of a player who owns the game.</summary>
    [Theory]
    [InlineData(4)]  // LoggedInElseWhere
    [InlineData(6)]  // AuthTicketCanceled
    [InlineData(7)]  // AuthTicketInvalidAlreadyUsed
    [InlineData(8)]  // AuthTicketInvalid
    [InlineData(10)] // AuthTicketNetworkIdentityFailure
    [InlineData(99)] // one Steam adds later
    public void RefusedTicketIsAskedForAgainBeforeRemoval(int response)
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, response, Now);
        Ticket(2, Alice);
        _host.Answered(Alice, response, Now);
        Assert.DoesNotContain(_port.Log, l => l.StartsWith("remove"));
        Assert.Equal(2, _port.Log.Count(l => l == "again 2"));

        Ticket(2, Alice);
        _host.Answered(Alice, response, Now);
        Assert.Equal("remove 2 NotOwned", _port.Log.Last());
    }

    [Fact]
    public void SecondTicketCanConfirm()
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, 8, Now);
        Run(60); // the wait starts over with the request
        Ticket(2, Alice);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Run(600);
        Assert.Equal("confirm 2", _port.Log.Last());
    }

    [Fact]
    public void TicketSteamRefusesAtOnceIsAskedForAgain()
    {
        Join(2);
        _port.BeginWorks = false;
        Ticket(2, Alice);
        Assert.Equal(new[] { "begin A", "again 2" }, _port.Log);
        Ticket(2, Alice);
        Ticket(2, Alice);
        Assert.Equal("remove 2 NotOwned", _port.Log.Last());
    }

    [Fact]
    public void SilentSteamLeavesThePlayerInAndALateOkStillConfirms()
    {
        Join(2);
        Ticket(2, Alice);
        Run(46);
        Assert.Equal("unchecked 2 SteamSilent", _port.Log.Last());
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Assert.Equal("confirm 2", _port.Log.Last());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)] // the player's mod cancels the ticket after 120 s
    [InlineData(8)]
    public void AfterSteamWasSilentALateRefusalRemovesNobody(int response)
    {
        Join(2);
        Ticket(2, Alice);
        Run(46);
        _host.Answered(Alice, response, Now);
        Run(600);
        Assert.Equal(new[] { "begin A", "unchecked 2 SteamSilent", "end A" }, _port.Log);
    }

    [Fact]
    public void WithoutALobbyNobodyIsRemoved()
    {
        Join(2);
        _host.Entered(3, Now); // an old version, too: the host cannot tell
        Run(600, lobbyReady: false);
        Assert.Equal(new[] { "unchecked 2 NoLobby", "unchecked 3 NoLobby" }, _port.Log.OrderBy(l => l));
    }

    /// <summary>Found in the game 2026-12-27: the lobby shows its data, but its chat does not reach the host.</summary>
    [Fact]
    public void WhenTheHostHearsNothingNobodyIsRemoved()
    {
        _port.Deaf = true;
        Join(2);
        Run(600);
        Assert.Equal(new[] { "unchecked 2 NoLobby" }, _port.Log);
    }

    [Fact]
    public void LobbyThatGoesSilentWhileAPlayerWaitsRemovesNobody()
    {
        Join(2);
        Run(20);
        _port.Deaf = true;
        Run(600);
        Assert.Equal(new[] { "again 2", "unchecked 2 NoLobby" }, _port.Log);
    }

    [Fact]
    public void OneLostPingChangesNothing()
    {
        _host.Entered(2, Now);
        Run(5);
        _port.Deaf = true;
        Run(10);
        _port.Deaf = false;
        Run(30);
        Assert.Empty(_port.Log);
        Run(2);
        Assert.Equal(new[] { "remove 2 NoTicket" }, _port.Log);
    }

    [Fact]
    public void PingsOnlyWhileSomebodyWaits()
    {
        Run(60);
        Assert.Equal(0, _port.Pings);
        Join(2);
        Run(20);
        Assert.Equal(2, _port.Pings);
        Ticket(2, Alice);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Run(60);
        Assert.Equal(2, _port.Pings);
    }

    [Fact]
    public void TimeStartsWhenTheLobbyIsReady()
    {
        _host.Entered(2, Now);
        Run(40, lobbyReady: false);
        Run(44);
        Assert.Empty(_port.Log);
        Run(3);
        Assert.Equal(new[] { "remove 2 NoTicket" }, _port.Log);
    }

    /// <summary>After a crash the old actor stays in the room until the server drops it.</summary>
    [Fact]
    public void QuickRejoinWaitsForTheOldActorToLeave()
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);

        Join(3);
        Ticket(3, Alice);
        Run(10);
        Assert.Equal("confirm 2", _port.Log.Last());

        _host.Left(2);
        Run(2);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Run(600);
        Assert.Equal("confirm 3", _port.Log.Last());
        Assert.DoesNotContain(_port.Log, l => l.StartsWith("remove"));
    }

    [Fact]
    public void RejoinWhileTheFirstTicketIsStillAtSteam()
    {
        Join(2);
        Ticket(2, Alice);
        _host.Left(2);
        Join(3);
        Ticket(3, Alice);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Assert.Equal(new[] { "begin A", "end A", "begin A", "end A", "confirm 3" }, _port.Log);
    }

    [Fact]
    public void OneAccountCannotSeatTwoPlayers()
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Join(3);
        Ticket(3, Alice);
        Run(92);
        Assert.Equal("remove 3 AccountInUse", _port.Log.Last());
        Assert.DoesNotContain(_port.Log, l => l.Contains(" 2") && l.StartsWith("remove"));
    }

    /// <summary>PR #65 comment: LocalMultiplayer, several copies of the game on the host's Steam account.</summary>
    [Fact]
    public void HostsOwnAccountSeatsSeveralPlayers()
    {
        Join(2);
        Join(3);
        Ticket(2, HostAccount, hostsOwn: true);
        Ticket(3, HostAccount, hostsOwn: true); // Steam allows one session per account: this one waits
        Assert.Single(_port.Log);
        _host.Answered(HostAccount, OwnershipHost.ResponseOk, Now);
        Run(2);
        _host.Answered(HostAccount, OwnershipHost.ResponseOk, Now);
        Run(600);
        Assert.Equal(new[] { "begin H", "end H", "confirm 2", "begin H", "end H", "confirm 3" }, _port.Log);
    }

    [Fact]
    public void HostsOwnAccountIsNotRemovedWhenSteamIsSilent()
    {
        Join(2);
        Join(3);
        Ticket(2, HostAccount, hostsOwn: true);
        Ticket(3, HostAccount, hostsOwn: true);
        Run(600);
        Assert.DoesNotContain(_port.Log, l => l.StartsWith("remove"));
        Assert.Contains("unchecked 3 SteamSilent", _port.Log);
    }

    [Fact]
    public void AnswerGoesToTheRightPlayer()
    {
        Join(2);
        Join(3);
        Ticket(2, Alice);
        Ticket(3, Bob);
        _host.Answered(Bob, 2, Now);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Assert.Contains("remove 3 NotOwned", _port.Log);
        Assert.Contains("confirm 2", _port.Log);
    }

    [Fact]
    public void AStreamOfTicketsDoesNotPutOffTheAnswer()
    {
        Join(2);
        for (var i = 0; i < 50; i++)
        {
            Ticket(2, Alice);
            Run(1);
        }

        Assert.Equal(new[] { "begin A", "unchecked 2 SteamSilent" }, _port.Log);
    }

    [Fact]
    public void TicketAfterConfirmationIsCancelledAgain()
    {
        Join(2);
        Ticket(2, Alice);
        _host.Answered(Alice, OwnershipHost.ResponseOk, Now);
        Ticket(2, Alice);
        Assert.Equal(new[] { "begin A", "end A", "confirm 2", "confirm 2" }, _port.Log);
    }

    [Fact]
    public void RemovedPlayerWhoStaysIsLeftAlone()
    {
        Join(2);
        Run(92);
        Assert.Equal("remove 2 NoTicket", _port.Log.Last());
        _port.Log.Clear();
        Ticket(2, Alice);
        Run(600);
        Assert.Empty(_port.Log);
    }

    [Fact]
    public void StrangersAndClosedSessionsAreIgnored()
    {
        _host.NonceArrived(7, Nonce(7), Now); // was in the room before this PC became the host
        Ticket(7, Alice);
        _host.Answered(Alice, 2, Now);
        _host.Left(7);
        Run(600);
        Assert.Empty(_port.Log);
    }

    [Fact]
    public void ResetClosesSessionsAndForgetsEveryone()
    {
        Join(2);
        Ticket(2, Alice);
        _host.Reset();
        _host.Answered(Alice, 2, Now);
        Run(600);
        Assert.Equal(new[] { "begin A", "end A" }, _port.Log);
        Assert.False(_host.Knows(2));
    }

    private static byte[] Nonce(int actor) => Enumerable.Repeat((byte)actor, 16).ToArray();

    private void Join(int actor)
    {
        _host.Entered(actor, Now);
        _host.NonceArrived(actor, Nonce(actor), Now);
    }

    private void Ticket(int actor, ulong account, bool hostsOwn = false) =>
        _host.TicketArrived(account, Nonce(actor), new byte[] { 1 }, hostsOwn, Now);

    private void Run(int seconds, bool lobbyReady = true)
    {
        for (var i = 0; i < seconds; i++)
        {
            _now++;
            var pings = _port.Pings;
            _host.Tick(Now, lobbyReady);
            if (_port.Pings > pings && !_port.Deaf)
            {
                _host.LobbyHeard(Now);
            }
        }
    }

    private sealed class FakePort : IOwnershipHostPort
    {
        public readonly List<string> Log = new();
        public bool BeginWorks = true;
        public bool Deaf;
        public int Pings;

        public bool Begin(ulong account, byte[] ticket)
        {
            Log.Add("begin " + Name(account));
            return BeginWorks;
        }

        public void End(ulong account) => Log.Add("end " + Name(account));
        public void PingLobby() => Pings++;
        public void Confirm(int actor) => Log.Add($"confirm {actor}");
        public void AskAgain(int actor) => Log.Add($"again {actor}");
        public void Remove(int actor, RefusalCause cause) => Log.Add($"remove {actor} {cause}");
        public void LeaveUnchecked(int actor, UncheckedCause cause) => Log.Add($"unchecked {actor} {cause}");

        private static string Name(ulong account) => account == Alice ? "A" : account == Bob ? "B" : "H";
    }
}
