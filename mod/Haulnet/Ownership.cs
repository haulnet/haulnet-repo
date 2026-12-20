using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Haulnet;

/// <summary>
/// What the host's ownership check decided about one player (<see cref="OwnershipCheck"/>).
/// </summary>
internal enum OwnershipVerdict
{
    /// <summary>No decision yet: waiting for the player's ticket or for Steam's answer.</summary>
    Waiting,

    /// <summary>Steam confirmed the account owns the game (Family Sharing included).</summary>
    Owns,

    /// <summary>Steam refused the ticket, or no ticket came in time: the player is removed.</summary>
    Refused,

    /// <summary>A ticket came, but Steam gave no usable answer in time: the player stays, the host is told.</summary>
    LetInUnchecked,
}

/// <summary>Why a player was refused, for the host's notice.</summary>
internal enum RefusalCause
{
    None,
    NotOwned,
    NoTicket,

    /// <summary>The Steam account already vouches for another player in this game: one copy, one seat.</summary>
    AccountInUse,
}

/// <summary>
/// The host's bookkeeping for the ownership check, without Steam or Photon types so it can be tested.
/// Players are keyed by their Photon actor number as text: the game creates rooms with <c>PublishUserId</c> off, so
/// the host does not see other players' Steam IDs in Photon (game code, <c>NetworkConnect.TryJoiningRoom</c>).
/// </summary>
internal sealed class OwnershipLedger
{
    /// <summary>How long a joining player has to deliver a ticket and Steam to answer.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(45);

    // Steamworks AuthResponse values (Facepunch.Steamworks, ISteamUser docs).
    public const int ResponseOk = 0;
    public const int ResponseUserNotConnectedToSteam = 1;
    public const int ResponseVacCheckTimedOut = 5;
    public const int ResponseAuthTicketCanceled = 6;

    private readonly Dictionary<string, Entry> _entries = new();

    private sealed class Entry
    {
        public DateTime Entered;
        public bool InRoom;
        public bool TicketReceived;
        public int? Response;
        public RefusalCause Refusal;
        public bool Reported;
    }

    public void Entered(string userId, DateTime now)
    {
        var entry = Get(userId);
        entry.Entered = now;
        entry.InRoom = true;
        entry.Reported = false;
    }

    public void TicketReceived(string userId, DateTime now)
    {
        var entry = Get(userId);
        if (!entry.InRoom)
        {
            entry.Entered = now; // the ticket may come before Photon reports the player
        }

        entry.TicketReceived = true;
        entry.Response = null;
    }

    /// <summary>The ticket could not be started (<c>BeginAuthSession</c> refused it).</summary>
    public void TicketRejected(string userId)
    {
        var entry = Get(userId);
        entry.TicketReceived = true;
        entry.Response = -1;
    }

    /// <summary>Steam's answer. A cancellation after a confirmed answer is the player ending the check, not news.</summary>
    public void Answer(string userId, int response)
    {
        var entry = Get(userId);
        if (response == ResponseAuthTicketCanceled && entry.Response == ResponseOk)
        {
            return;
        }

        entry.Response = response;
    }

    public void MarkAccountInUse(string userId) => Get(userId).Refusal = RefusalCause.AccountInUse;

    public void Forget(string userId) => _entries.Remove(userId);

    public void Clear() => _entries.Clear();

    public IEnumerable<string> Known => _entries.Keys.ToList();

    public OwnershipVerdict Verdict(string userId, DateTime now) => Verdict(userId, now, out _);

    public OwnershipVerdict Verdict(string userId, DateTime now, out RefusalCause cause)
    {
        cause = RefusalCause.None;
        if (!_entries.TryGetValue(userId, out var entry))
        {
            return OwnershipVerdict.Waiting;
        }

        if (entry.Refusal != RefusalCause.None)
        {
            cause = entry.Refusal;
            return OwnershipVerdict.Refused;
        }

        if (entry.Response == ResponseOk)
        {
            return OwnershipVerdict.Owns;
        }

        var late = entry.InRoom && now - entry.Entered >= Deadline;
        if (entry.Response is { } response)
        {
            if (response == ResponseUserNotConnectedToSteam || response == ResponseVacCheckTimedOut)
            {
                return OwnershipVerdict.LetInUnchecked;
            }

            cause = RefusalCause.NotOwned;
            return OwnershipVerdict.Refused;
        }

        if (!late)
        {
            return OwnershipVerdict.Waiting;
        }

        if (entry.TicketReceived)
        {
            return OwnershipVerdict.LetInUnchecked;
        }

        cause = RefusalCause.NoTicket;
        return OwnershipVerdict.Refused;
    }

    /// <summary>True once per player and decision: the host acts (removes, notifies) only the first time.</summary>
    public bool FirstReport(string userId)
    {
        var entry = Get(userId);
        if (entry.Reported)
        {
            return false;
        }

        entry.Reported = true;
        return true;
    }

    private Entry Get(string userId)
    {
        if (!_entries.TryGetValue(userId, out var entry))
        {
            entry = new Entry();
            _entries[userId] = entry;
        }

        return entry;
    }
}

/// <summary>
/// Keeps the joining player's Steam ticket readable only by the host. A session ticket works as a login to the
/// game's Photon Cloud app even when it is made for another Steam ID (seen 2026-12-20), so it never travels in clear:
/// the host puts an RSA public key into its Steam lobby (only the lobby owner can write lobby data), the player
/// encrypts the ticket with it and sends it as Steam lobby chat.
/// </summary>
internal static class OwnershipCrypto
{
    public const string ChatPrefix = "HAULNET|own|1|";

    private const int KeyBits = 2048;
    private const int BlockBytes = 190; // below the 214-byte limit of OAEP-SHA1 with a 2048-bit key

    public static RSA CreateKey()
    {
        var rsa = RSA.Create();
        rsa.KeySize = KeyBits;
        rsa.ExportParameters(false); // generate now, not on the first ticket
        return rsa;
    }

    /// <summary>Public key as lobby data text: base64 modulus, a dot, base64 exponent.</summary>
    public static string PublicKeyText(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return Convert.ToBase64String(p.Modulus!) + "." + Convert.ToBase64String(p.Exponent!);
    }

    /// <summary>Chat text: prefix, the sender's Photon actor number, then the encrypted ticket blocks.</summary>
    public static string EncryptForChat(string publicKeyText, int actor, byte[] ticket)
    {
        var parts = publicKeyText.Split('.');
        if (parts.Length != 2)
        {
            throw new FormatException("bad host key");
        }

        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Convert.FromBase64String(parts[0]),
            Exponent = Convert.FromBase64String(parts[1]),
        });

        var blocks = new List<string>();
        for (var offset = 0; offset < ticket.Length; offset += BlockBytes)
        {
            var chunk = ticket.Skip(offset).Take(BlockBytes).ToArray();
            blocks.Add(Convert.ToBase64String(rsa.Encrypt(chunk, RSAEncryptionPadding.OaepSHA1)));
        }

        return ChatPrefix + actor + "|" + string.Join(".", blocks);
    }

    public static bool IsTicketChat(string message) => message.StartsWith(ChatPrefix, StringComparison.Ordinal);

    public static bool TryDecryptChat(RSA rsa, string message, out int actor, out byte[] ticket)
    {
        ticket = Array.Empty<byte>();
        actor = 0;
        if (!IsTicketChat(message))
        {
            return false;
        }

        var rest = message.Substring(ChatPrefix.Length);
        var bar = rest.IndexOf('|');
        if (bar <= 0 || !int.TryParse(rest.Substring(0, bar), out actor) || actor <= 0)
        {
            return false;
        }

        try
        {
            using var output = new MemoryStream();
            foreach (var block in rest.Substring(bar + 1).Split('.'))
            {
                var plain = rsa.Decrypt(Convert.FromBase64String(block), RSAEncryptionPadding.OaepSHA1);
                output.Write(plain, 0, plain.Length);
            }

            ticket = output.ToArray();
            return ticket.Length > 0;
        }
        catch (Exception e) when (e is FormatException || e is CryptographicException)
        {
            return false;
        }
    }
}
