using System;
using System.Linq;
using System.Security.Cryptography;
using Haulnet;
using Xunit;

namespace Haulnet.Tests;

public class OwnershipTests
{
    private static readonly byte[] Nonce = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] OtherNonce = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();

    private const ulong Alice = 76561199000000001UL;
    private const ulong Mallory = 76561199000000002UL;

    [Fact]
    public void TicketAfterNonceMatchesTheActor()
    {
        var matcher = new TicketMatcher<string>();
        Assert.False(matcher.AddNonce(3, Nonce, out _));
        Assert.True(matcher.AddTicket(Alice, Nonce, "ticket", TimeSpan.Zero, out var actor));
        Assert.Equal(3, actor);
    }

    [Fact]
    public void TicketBeforeNonceWaits()
    {
        var matcher = new TicketMatcher<string>();
        Assert.False(matcher.AddTicket(Alice, Nonce, "ticket", TimeSpan.Zero, out _));
        Assert.True(matcher.AddNonce(3, Nonce, out var ticket));
        Assert.Equal("ticket", ticket);
    }

    [Fact]
    public void NewerWaitingTicketReplacesTheOlderOne()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddTicket(Alice, Nonce, "cancelled", TimeSpan.Zero, out _);
        matcher.AddTicket(Alice, Nonce, "new", TimeSpan.Zero, out _);
        Assert.True(matcher.AddNonce(3, Nonce, out var ticket));
        Assert.Equal("new", ticket);
    }

    [Fact]
    public void TicketWithAnotherNonceDoesNotReachTheActor()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddNonce(3, Nonce, out _);
        Assert.False(matcher.AddTicket(Mallory, OtherNonce, "someone else's", TimeSpan.Zero, out _));
    }

    [Fact]
    public void OneNoncePerActorAndNoShared()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddNonce(3, Nonce, out _);
        matcher.AddTicket(Alice, OtherNonce, "waiting", TimeSpan.Zero, out _);
        Assert.False(matcher.AddNonce(3, OtherNonce, out _)); // a second nonce from the same actor is ignored
        Assert.False(matcher.AddNonce(4, Nonce, out _));      // another actor cannot take a used nonce
        Assert.True(matcher.AddTicket(Alice, Nonce, "ticket", TimeSpan.Zero, out var actor));
        Assert.Equal(3, actor);
    }

    [Fact]
    public void LeavingForgetsTheNonce()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddNonce(3, Nonce, out _);
        matcher.Forget(3);
        Assert.False(matcher.HasNonce(3));
        Assert.False(matcher.AddTicket(Alice, Nonce, "late", TimeSpan.Zero, out _));
        Assert.False(matcher.AddNonce(3, new byte[3], out _)); // wrong length
    }

    /// <summary>PR #65 review: junk from one lobby member must not cost another player their ticket.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void JunkFromOneAccountDoesNotPushOutAnother(bool junkFirst)
    {
        var matcher = new TicketMatcher<string>();
        void Junk()
        {
            for (var i = 0; i < 1000; i++)
            {
                matcher.AddTicket(Mallory, Guid.NewGuid().ToByteArray(), "junk", TimeSpan.Zero, out _);
            }
        }

        if (junkFirst)
        {
            Junk();
        }

        matcher.AddTicket(Alice, Nonce, "ticket", TimeSpan.Zero, out _);
        if (!junkFirst)
        {
            Junk();
        }

        Assert.True(matcher.AddNonce(3, Nonce, out var ticket));
        Assert.Equal("ticket", ticket);
    }

    [Fact]
    public void OneAccountKeepsOnlyItsNewestTickets()
    {
        var matcher = new TicketMatcher<int>();
        var nonces = Enumerable.Range(0, TicketMatcher<int>.MaxWaitingPerAccount + 1).Select(_ => Guid.NewGuid().ToByteArray()).ToArray();
        for (var i = 0; i < nonces.Length; i++)
        {
            matcher.AddTicket(Alice, nonces[i], i, TimeSpan.Zero, out _);
        }

        Assert.False(matcher.AddNonce(1, nonces[0], out _));
        for (var i = 1; i < nonces.Length; i++)
        {
            Assert.True(matcher.AddNonce(i + 1, nonces[i], out var ticket));
            Assert.Equal(i, ticket);
        }
    }

    [Fact]
    public void WaitingTicketsExpire()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddTicket(Alice, Nonce, "old", TimeSpan.FromSeconds(1), out _);
        matcher.AddTicket(Alice, OtherNonce, "new", TimeSpan.FromSeconds(5), out _);
        matcher.Expire(TimeSpan.FromSeconds(5));
        Assert.False(matcher.AddNonce(1, Nonce, out _));
        Assert.True(matcher.AddNonce(2, OtherNonce, out _));
    }

    [Theory]
    [InlineData(234)]  // ticket size seen in the game
    [InlineData(1)]
    [InlineData(1024)] // Facepunch's buffer size
    public void TicketSurvivesEncryption(int size)
    {
        using var host = OwnershipCrypto.CreateKey();
        var ticket = Enumerable.Range(0, size).Select(i => (byte)(i * 7)).ToArray();
        var payload = OwnershipCrypto.Pack(Nonce, 76561199000000001UL, ticket);
        var chat = OwnershipCrypto.EncryptForChat(OwnershipCrypto.PublicKeyText(host), payload);

        Assert.True(OwnershipCrypto.IsTicketChat(chat));
        Assert.True(chat.Length < 4000, "Steam lobby chat messages are limited to 4 KB");
        Assert.True(OwnershipCrypto.TryDecryptChat(host, chat, out var back));
        Assert.True(OwnershipCrypto.TryUnpack(back, out var nonce, out var account, out var ticketBack));
        Assert.Equal(Nonce, nonce);
        Assert.Equal(76561199000000001UL, account);
        Assert.Equal(ticket, ticketBack);
    }

    [Fact]
    public void HostKeyIs2048Bits()
    {
        using var host = OwnershipCrypto.CreateKey();
        Assert.Equal(256, host.ExportParameters(false).Modulus!.Length);
    }

    /// <summary>The game's Mono gave 1024-bit keys before the fix; block size follows the key, whatever it is.</summary>
    [Theory]
    [InlineData(1024)]
    [InlineData(3072)]
    public void AnyHostKeySizeWorks(int bits)
    {
        using var host = RSA.Create(bits);
        var payload = OwnershipCrypto.Pack(Nonce, 1UL, new byte[234]);
        var chat = OwnershipCrypto.EncryptForChat(OwnershipCrypto.PublicKeyText(host), payload);
        Assert.True(OwnershipCrypto.TryDecryptChat(host, chat, out var back));
        Assert.Equal(payload, back);
    }

    [Fact]
    public void AnotherKeyCannotRead()
    {
        using var host = OwnershipCrypto.CreateKey();
        using var other = OwnershipCrypto.CreateKey();
        var chat = OwnershipCrypto.EncryptForChat(OwnershipCrypto.PublicKeyText(host), new byte[] { 1, 2, 3 });
        Assert.False(OwnershipCrypto.TryDecryptChat(other, chat, out _));
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("HAULNET|unreachable")]
    [InlineData("HAULNET|own|1|not base64!")]
    [InlineData("HAULNET|own|1|5|AAAA")]
    [InlineData("HAULNET|own|1|AAAA")]
    public void OtherChatIsNotATicket(string message)
    {
        using var host = OwnershipCrypto.CreateKey();
        Assert.False(OwnershipCrypto.TryDecryptChat(host, message, out _));
    }

    [Fact]
    public void ShortPayloadIsNotATicket()
    {
        Assert.False(OwnershipCrypto.TryUnpack(new byte[24], out _, out _, out _));
    }

    [Fact]
    public void PublicKeyFitsLobbyData()
    {
        using var host = OwnershipCrypto.CreateKey();
        var text = OwnershipCrypto.PublicKeyText(host);
        Assert.InRange(text.Length, 300, 8000); // Steam lobby data values are limited to 8 KB
    }
}
