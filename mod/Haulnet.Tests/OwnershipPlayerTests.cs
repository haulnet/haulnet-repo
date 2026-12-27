using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Haulnet;
using Xunit;

namespace Haulnet.Tests;

/// <summary>The joining player's side one step at a time.</summary>
public class OwnershipPlayerTests
{
    private static readonly RSA HostKey = OwnershipCrypto.CreateKey();
    private static readonly string HostKeyText = OwnershipCrypto.PublicKeyText(HostKey);

    private readonly FakePort _port = new() { Key = HostKeyText };
    private readonly OwnershipPlayer<string> _player;
    private int _now;

    public OwnershipPlayerTests() => _player = new OwnershipPlayer<string>(_port);

    [Fact]
    public void SendsTheTicketOnlyOnceSteamHasRegisteredIt()
    {
        Tick(3);
        Assert.Single(_port.Nonces); // the host hears from this player at once
        Assert.Empty(_port.Chats);

        _port.Finish("t1");
        Tick();
        Assert.True(OwnershipCrypto.TryDecryptChat(HostKey, Assert.Single(_port.Chats), out var payload));
        Assert.True(OwnershipCrypto.TryUnpack(payload, out var nonce, out var account, out var ticket));
        Assert.Equal(_port.Nonces[0], nonce);
        Assert.Equal(_port.Account, account);
        Assert.Equal("t1", System.Text.Encoding.ASCII.GetString(ticket));

        Tick(60);
        Assert.Single(_port.Chats);
        _player.Confirmed();
        Assert.Equal(new[] { "t1" }, _port.Cancelled);
    }

    [Fact]
    public void WaitsForTheSteamLobby()
    {
        _port.InLobby = false;
        Tick(40);
        Assert.Equal(0, _port.Requests);
        _port.InLobby = true;
        Tick();
        Assert.Equal(1, _port.Requests);
    }

    /// <summary>The game writes the room name first, Haulnet the key last.</summary>
    [Fact]
    public void KeyThatComesLaterIsStillUsed()
    {
        _port.Key = "";
        Tick(20);
        Assert.Equal(0, _port.Requests);
        Assert.Single(_port.Messages); // said once
        _port.Key = HostKeyText;
        Tick();
        Assert.Equal(1, _port.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SendsAPlainTicketWhenSteamDoesNotRegisterOne(bool throws)
    {
        _port.Plain = "plain";
        Tick();
        if (throws)
        {
            _port.Fail(new MissingMethodException());
        }
        else
        {
            _port.Finish(null);
        }

        Tick();
        Assert.Single(_port.Chats);
    }

    [Fact]
    public void SendsAPlainTicketWhenTheAsyncCallIsGone()
    {
        _port.Plain = "plain";
        _port.AsyncGone = true;
        Tick(2);
        Assert.Single(_port.Chats);
    }

    [Fact]
    public void TriesAgainWhenSteamMakesNoTicketButNotForever()
    {
        _port.AutoFinish = true;
        Tick(300);
        Assert.Equal(OwnershipPlayer<string>.MaxTickets, _port.Requests);
        Assert.Empty(_port.Chats);
    }

    [Fact]
    public void TriesAgainWhenTheLobbyMessageIsNotTaken()
    {
        _port.ChatWorks = false;
        Tick();
        _port.Finish("t1");
        Tick();
        Assert.Equal(new[] { "t1" }, _port.Cancelled);
        _port.ChatWorks = true;
        Tick(6);
        _port.Finish("t2");
        Tick();
        Assert.Single(_port.Chats);
    }

    [Fact]
    public void AskedAgainSendsANewTicketWithTheSameNonce()
    {
        Tick();
        _port.Finish("t1");
        Tick();
        _player.AskedAgain();
        Assert.Equal(new[] { "t1" }, _port.Cancelled);
        Tick();
        _port.Finish("t2");
        Tick();
        Assert.Equal(2, _port.Chats.Count);
        Assert.Single(_port.Nonces);
        Assert.Equal(_port.Nonces[0], NonceOf(_port.Chats[1]));
    }

    [Fact]
    public void AskedAgainWhileATicketIsBeingMadeChangesNothing()
    {
        Tick();
        _player.AskedAgain();
        Tick(3);
        Assert.Equal(1, _port.Requests);
    }

    [Fact]
    public void AHostCannotCollectTicketsForever()
    {
        _port.Plain = "plain";
        _port.AutoFinish = true;
        for (var i = 0; i < 50; i++)
        {
            Tick(3);
            _player.AskedAgain();
        }

        Assert.Equal(OwnershipPlayer<string>.MaxTickets, _port.Chats.Count);
        Assert.Equal(_port.Chats.Count, _port.Cancelled.Count);
    }

    [Fact]
    public void TicketIsCancelledWhenTheHostNeverAnswers()
    {
        Tick();
        _port.Finish("t1");
        Tick();
        Tick(119);
        Assert.Empty(_port.Cancelled);
        Tick(2);
        Assert.Equal(new[] { "t1" }, _port.Cancelled);
    }

    [Fact]
    public void LeavingCancelsATicketStillBeingMade()
    {
        Tick();
        _player.LeftRoom();
        _port.Finish("late");
        Assert.Equal(new[] { "late" }, _port.Cancelled);
        Assert.Empty(_port.Chats);
    }

    [Fact]
    public void NextRoomStartsOverWithANewNonce()
    {
        Tick();
        _port.Finish("t1");
        Tick();
        _player.Confirmed();
        _player.LeftRoom();
        Tick();
        _port.Finish("t2");
        Tick();
        Assert.Equal(2, _port.Nonces.Count);
        Assert.NotEqual(_port.Nonces[0], _port.Nonces[1]);
        Assert.Equal(2, _port.Chats.Count);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("AAAA.AQAB")]
    [InlineData("!.!")]
    public void BadHostKeyEndsOnlyThisGame(string key)
    {
        _port.Key = key;
        Tick();
        _port.Finish("t1");
        Tick(5);
        Assert.Equal(new[] { "t1" }, _port.Cancelled);
        Assert.Empty(_port.Chats);

        _player.LeftRoom();
        _port.Key = HostKeyText;
        Tick();
        _port.Finish("t2");
        Tick();
        Assert.Single(_port.Chats);
    }

    [Fact]
    public void NothingIsSentAfterConfirmation()
    {
        Tick();
        _port.Finish("t1");
        Tick();
        _player.Confirmed();
        _player.AskedAgain();
        Tick(300);
        Assert.Single(_port.Chats);
    }

    private static byte[] NonceOf(string chat)
    {
        Assert.True(OwnershipCrypto.TryDecryptChat(HostKey, chat, out var payload));
        Assert.True(OwnershipCrypto.TryUnpack(payload, out var nonce, out _, out _));
        return nonce;
    }

    private void Tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            _player.Tick(TimeSpan.FromSeconds(++_now));
        }
    }

    private sealed class FakePort : IOwnershipPlayerPort<string>
    {
        private TaskCompletionSource<string?> _making = new();

        public readonly List<byte[]> Nonces = new();
        public readonly List<string> Chats = new();
        public readonly List<string> Cancelled = new();
        public readonly List<string> Messages = new();
        public string Key = "";
        public string? Plain;
        public bool InLobby = true;
        public bool ChatWorks = true;
        public bool AsyncGone;
        public bool AutoFinish;
        public int Requests;

        public ulong Account => 76561199000000001UL;

        public void Finish(string? ticket) => _making.SetResult(ticket);

        public void Fail(Exception e) => _making.SetException(e);

        public bool FindHost(out ulong host, out string key)
        {
            host = 1;
            key = Key;
            return InLobby;
        }

        public Task<string?> MakeRegisteredTicket(ulong host)
        {
            if (AsyncGone)
            {
                throw new MissingMethodException();
            }

            Requests++;
            _making = new TaskCompletionSource<string?>();
            if (AutoFinish)
            {
                _making.SetResult(null);
            }

            return _making.Task;
        }

        public string? MakeTicket(ulong host) => Plain;
        public byte[] Bytes(string ticket) => System.Text.Encoding.ASCII.GetBytes(ticket);
        public void Cancel(string ticket, string why) => Cancelled.Add(ticket);
        public void SendNonce(byte[] nonce) => Nonces.Add(nonce);

        public bool SendChat(string text)
        {
            if (ChatWorks)
            {
                Chats.Add(text);
            }

            return ChatWorks;
        }

        public void Log(string message) => Messages.Add(message);
    }
}
