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
        if (entry.Response != ResponseOk)
        {
            entry.Response = null;
        }
    }

    /// <summary>The ticket could not be started (<c>BeginAuthSession</c> refused it).</summary>
    public void TicketRejected(string userId)
    {
        var entry = Get(userId);
        entry.TicketReceived = true;
        if (entry.Response != ResponseOk)
        {
            entry.Response = -1;
        }
    }

    /// <summary>
    /// Steam's answer. A confirmation is final: Steam keeps reporting on an open session (the player cancelling the
    /// ticket, going offline, logging in elsewhere), and none of that makes a confirmed copy unlicensed.
    /// </summary>
    public void Answer(string userId, int response)
    {
        var entry = Get(userId);
        if (entry.Response == ResponseOk)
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
/// Pairs a ticket that came by Steam lobby chat with the Photon player who sent it. Steam names the account that sent
/// the chat, Photon names the actor that sent an event; neither names the other. The player puts the same random
/// nonce into both, so another lobby member cannot attach a ticket to someone else's actor: the nonce travels only to
/// the host (Photon event to the MasterClient) and inside the host-encrypted chat. Whichever arrives first waits.
/// </summary>
internal sealed class TicketMatcher<T>
{
    public const int NonceBytes = 16;
    private const int MaxPending = 64;

    private readonly Dictionary<string, int> _actorOfNonce = new();
    private readonly Dictionary<int, string> _nonceOfActor = new();
    private readonly Dictionary<string, T> _pending = new();

    /// <summary>The actor's nonce came (Photon). True, with the ticket, when its chat was already here.</summary>
    public bool AddNonce(int actor, byte[] nonce, out T ticket)
    {
        ticket = default!;
        if (nonce == null || nonce.Length != NonceBytes || _nonceOfActor.ContainsKey(actor))
        {
            return false; // one nonce per actor and room
        }

        var key = Convert.ToBase64String(nonce);
        if (_actorOfNonce.ContainsKey(key))
        {
            return false; // a nonce another actor already sent
        }

        _actorOfNonce[key] = actor;
        _nonceOfActor[actor] = key;
        if (_pending.TryGetValue(key, out var waiting))
        {
            _pending.Remove(key);
            ticket = waiting!;
            return true;
        }

        return false;
    }

    /// <summary>A ticket came (Steam chat). True, with the actor, when that actor's nonce was already here.</summary>
    public bool AddTicket(byte[] nonce, T ticket, out int actor)
    {
        var key = Convert.ToBase64String(nonce);
        if (_actorOfNonce.TryGetValue(key, out actor))
        {
            return true;
        }

        if (_pending.Count < MaxPending)
        {
            _pending[key] = ticket;
        }

        return false;
    }

    public void Forget(int actor)
    {
        if (_nonceOfActor.TryGetValue(actor, out var key))
        {
            _nonceOfActor.Remove(actor);
            _actorOfNonce.Remove(key);
            _pending.Remove(key);
        }
    }

    public void Clear()
    {
        _actorOfNonce.Clear();
        _nonceOfActor.Clear();
        _pending.Clear();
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
    private const int OaepSha1Overhead = 2 * 20 + 2;
    private const int AccountBytes = 8;

    /// <summary>
    /// A 2048-bit key. On the game's Mono <c>RSA.Create()</c> is an <c>RSACryptoServiceProvider</c> whose key size is
    /// fixed when it is made: setting <c>KeySize</c> afterwards leaves 1024 bits (seen in the game 2026-12-20).
    /// </summary>
    public static RSA CreateKey()
    {
        var rsa = RSA.Create();
        rsa.KeySize = KeyBits;
        if (rsa.KeySize != KeyBits)
        {
            rsa.Dispose();
            rsa = new RSACryptoServiceProvider(KeyBits);
        }

        var modulus = rsa.ExportParameters(false).Modulus; // generate now, not on the first ticket
        if (modulus == null || modulus.Length * 8 < KeyBits)
        {
            rsa.Dispose();
            throw new CryptographicException($"got a {modulus?.Length * 8}-bit key instead of {KeyBits}");
        }

        return rsa;
    }

    /// <summary>Public key as lobby data text: base64 modulus, a dot, base64 exponent.</summary>
    public static string PublicKeyText(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return Convert.ToBase64String(p.Modulus!) + "." + Convert.ToBase64String(p.Exponent!);
    }

    /// <summary>What the player encrypts: the nonce it also sends by Photon, its Steam ID, the ticket.</summary>
    public static byte[] Pack(byte[] nonce, ulong account, byte[] ticket)
    {
        var payload = new byte[nonce.Length + AccountBytes + ticket.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, nonce.Length);
        for (var i = 0; i < AccountBytes; i++)
        {
            payload[nonce.Length + i] = (byte)(account >> (8 * i));
        }

        Buffer.BlockCopy(ticket, 0, payload, nonce.Length + AccountBytes, ticket.Length);
        return payload;
    }

    public static bool TryUnpack(byte[] payload, out byte[] nonce, out ulong account, out byte[] ticket)
    {
        const int head = TicketMatcher<object>.NonceBytes + AccountBytes;
        nonce = Array.Empty<byte>();
        ticket = Array.Empty<byte>();
        account = 0;
        if (payload.Length <= head)
        {
            return false;
        }

        nonce = payload.Take(TicketMatcher<object>.NonceBytes).ToArray();
        for (var i = 0; i < AccountBytes; i++)
        {
            account |= (ulong)payload[TicketMatcher<object>.NonceBytes + i] << (8 * i);
        }

        ticket = payload.Skip(head).ToArray();
        return true;
    }

    /// <summary>Chat text: prefix, then the payload encrypted in blocks as large as the host's key allows.</summary>
    public static string EncryptForChat(string publicKeyText, byte[] payload)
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

        var blockBytes = Convert.FromBase64String(parts[0]).Length - OaepSha1Overhead;
        if (blockBytes < 64)
        {
            throw new FormatException("host key too short");
        }

        var blocks = new List<string>();
        for (var offset = 0; offset < payload.Length; offset += blockBytes)
        {
            var chunk = payload.Skip(offset).Take(blockBytes).ToArray();
            blocks.Add(Convert.ToBase64String(rsa.Encrypt(chunk, RSAEncryptionPadding.OaepSHA1)));
        }

        return ChatPrefix + string.Join(".", blocks);
    }

    public static bool IsTicketChat(string message) => message.StartsWith(ChatPrefix, StringComparison.Ordinal);

    public static bool TryDecryptChat(RSA rsa, string message, out byte[] payload)
    {
        payload = Array.Empty<byte>();
        if (!IsTicketChat(message))
        {
            return false;
        }

        try
        {
            using var output = new MemoryStream();
            foreach (var block in message.Substring(ChatPrefix.Length).Split('.'))
            {
                var plain = rsa.Decrypt(Convert.FromBase64String(block), RSAEncryptionPadding.OaepSHA1);
                output.Write(plain, 0, plain.Length);
            }

            payload = output.ToArray();
            return payload.Length > 0;
        }
        catch (Exception e) when (e is FormatException || e is CryptographicException)
        {
            return false;
        }
    }
}
