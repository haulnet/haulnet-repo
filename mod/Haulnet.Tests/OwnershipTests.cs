using System;
using System.Linq;
using System.Security.Cryptography;
using Haulnet;
using Xunit;

namespace Haulnet.Tests;

public class OwnershipTests
{
    private static readonly DateTime T0 = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private const string Id = "76561199000000001";

    [Fact]
    public void WaitsUntilTheDeadline()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        Assert.Equal(OwnershipVerdict.Waiting, ledger.Verdict(Id, T0 + OwnershipLedger.Deadline - TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void NoTicketByTheDeadlineIsRefused()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        Assert.Equal(OwnershipVerdict.Refused, ledger.Verdict(Id, T0 + OwnershipLedger.Deadline, out var cause));
        Assert.Equal(RefusalCause.NoTicket, cause);
    }

    [Fact]
    public void SteamOkConfirms()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        ledger.TicketReceived(Id, T0);
        ledger.Answer(Id, OwnershipLedger.ResponseOk);
        Assert.Equal(OwnershipVerdict.Owns, ledger.Verdict(Id, T0 + TimeSpan.FromHours(1)));
    }

    [Fact]
    public void TicketBeforeThePhotonJoinCounts()
    {
        var ledger = new OwnershipLedger();
        ledger.TicketReceived(Id, T0);
        ledger.Answer(Id, OwnershipLedger.ResponseOk);
        ledger.Entered(Id, T0 + TimeSpan.FromSeconds(2));
        Assert.Equal(OwnershipVerdict.Owns, ledger.Verdict(Id, T0 + TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void CancelAfterConfirmationIsIgnored()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        ledger.TicketReceived(Id, T0);
        ledger.Answer(Id, OwnershipLedger.ResponseOk);
        ledger.Answer(Id, OwnershipLedger.ResponseAuthTicketCanceled);
        Assert.Equal(OwnershipVerdict.Owns, ledger.Verdict(Id, T0 + TimeSpan.FromMinutes(5)));
    }

    [Theory]
    [InlineData(2)]   // NoLicenseOrExpired
    [InlineData(8)]   // AuthTicketInvalid
    [InlineData(10)]  // AuthTicketNetworkIdentityFailure
    [InlineData(6)]   // AuthTicketCanceled before any confirmation
    public void RefusingAnswersRemove(int response)
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        ledger.TicketReceived(Id, T0);
        ledger.Answer(Id, response);
        Assert.Equal(OwnershipVerdict.Refused, ledger.Verdict(Id, T0, out var cause));
        Assert.Equal(RefusalCause.NotOwned, cause);
    }

    [Theory]
    [InlineData(1)] // UserNotConnectedToSteam
    [InlineData(5)] // VACCheckTimedOut
    public void SteamTroubleLetsIn(int response)
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        ledger.TicketReceived(Id, T0);
        ledger.Answer(Id, response);
        Assert.Equal(OwnershipVerdict.LetInUnchecked, ledger.Verdict(Id, T0));
    }

    [Fact]
    public void TicketWithoutAnswerLetsInAtTheDeadline()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        ledger.TicketReceived(Id, T0);
        Assert.Equal(OwnershipVerdict.Waiting, ledger.Verdict(Id, T0 + TimeSpan.FromSeconds(10)));
        Assert.Equal(OwnershipVerdict.LetInUnchecked, ledger.Verdict(Id, T0 + OwnershipLedger.Deadline));
    }

    [Fact]
    public void RejectedTicketIsRefused()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        ledger.TicketRejected(Id);
        Assert.Equal(OwnershipVerdict.Refused, ledger.Verdict(Id, T0));
    }

    [Fact]
    public void AccountInUseIsRefusedAtOnce()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered("actor:3", T0);
        ledger.MarkAccountInUse("actor:3");
        Assert.Equal(OwnershipVerdict.Refused, ledger.Verdict("actor:3", T0, out var cause));
        Assert.Equal(RefusalCause.AccountInUse, cause);
    }

    [Fact]
    public void ReportsOncePerEntry()
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        Assert.True(ledger.FirstReport(Id));
        Assert.False(ledger.FirstReport(Id));
        ledger.Entered(Id, T0); // rejoin
        Assert.True(ledger.FirstReport(Id));
    }

    [Theory]
    [InlineData(4)]   // LoggedInElseWhere
    [InlineData(1)]   // UserNotConnectedToSteam
    [InlineData(6)]   // AuthTicketCanceled
    [InlineData(8)]   // AuthTicketInvalid
    public void ConfirmationIsFinal(int later)
    {
        var ledger = new OwnershipLedger();
        ledger.Entered(Id, T0);
        ledger.TicketReceived(Id, T0);
        ledger.Answer(Id, OwnershipLedger.ResponseOk);
        ledger.Answer(Id, later);
        ledger.TicketReceived(Id, T0);
        ledger.TicketRejected(Id);
        Assert.Equal(OwnershipVerdict.Owns, ledger.Verdict(Id, T0 + TimeSpan.FromMinutes(5)));
    }

    private static readonly byte[] Nonce = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] OtherNonce = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();

    [Fact]
    public void TicketAfterNonceMatchesTheActor()
    {
        var matcher = new TicketMatcher<string>();
        Assert.False(matcher.AddNonce(3, Nonce, out _));
        Assert.True(matcher.AddTicket(Nonce, "ticket", out var actor));
        Assert.Equal(3, actor);
    }

    [Fact]
    public void TicketBeforeNonceWaits()
    {
        var matcher = new TicketMatcher<string>();
        Assert.False(matcher.AddTicket(Nonce, "ticket", out _));
        Assert.True(matcher.AddNonce(3, Nonce, out var ticket));
        Assert.Equal("ticket", ticket);
    }

    [Fact]
    public void TicketWithAnotherNonceDoesNotReachTheActor()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddNonce(3, Nonce, out _);
        Assert.False(matcher.AddTicket(OtherNonce, "someone else's", out _));
    }

    [Fact]
    public void OneNoncePerActorAndNoShared()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddNonce(3, Nonce, out _);
        matcher.AddTicket(OtherNonce, "pending", out _);
        Assert.False(matcher.AddNonce(3, OtherNonce, out _)); // a second nonce from the same actor is ignored
        Assert.False(matcher.AddNonce(4, Nonce, out _));      // another actor cannot take a used nonce
        Assert.True(matcher.AddTicket(Nonce, "ticket", out var actor));
        Assert.Equal(3, actor);
    }

    [Fact]
    public void LeavingForgetsTheNonce()
    {
        var matcher = new TicketMatcher<string>();
        matcher.AddNonce(3, Nonce, out _);
        matcher.Forget(3);
        Assert.False(matcher.AddTicket(Nonce, "late", out _));
        Assert.False(matcher.AddNonce(3, new byte[3], out _)); // wrong length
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
