using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Haulnet;

/// <summary>
/// Pairs a ticket that came by Steam lobby chat with the Photon player who sent it. Steam names the account that sent
/// the chat, Photon names the actor that sent an event; neither names the other. The player puts the same random
/// nonce into both, so another lobby member cannot attach a ticket to someone else's actor: the nonce travels only to
/// the host (Photon event to the MasterClient) and inside the host-encrypted chat. Whichever arrives first waits.
/// </summary>
internal sealed class TicketMatcher<T>
{
    public const int NonceBytes = 16;

    /// <summary>
    /// Tickets one Steam account may have waiting; its oldest goes first. The limit is per account, so a lobby member
    /// who sends junk pushes out only their own tickets, never another player's.
    /// </summary>
    public const int MaxWaitingPerAccount = 4;

    private readonly Dictionary<string, int> _actorOfNonce = new();
    private readonly Dictionary<int, string> _nonceOfActor = new();
    private readonly List<Waiting> _waiting = new(); // oldest first

    private sealed class Waiting
    {
        public string Nonce = "";
        public ulong Account;
        public T Ticket = default!;
        public TimeSpan Since;
    }

    public bool HasNonce(int actor) => _nonceOfActor.ContainsKey(actor);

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
        var index = _waiting.FindIndex(w => w.Nonce == key);
        if (index < 0)
        {
            return false;
        }

        ticket = _waiting[index].Ticket;
        _waiting.RemoveAt(index);
        return true;
    }

    /// <summary>A ticket came (Steam chat). True, with the actor, when that actor's nonce was already here.</summary>
    public bool AddTicket(ulong account, byte[] nonce, T ticket, TimeSpan now, out int actor)
    {
        var key = Convert.ToBase64String(nonce);
        if (_actorOfNonce.TryGetValue(key, out actor))
        {
            return true;
        }

        _waiting.RemoveAll(w => w.Account == account && w.Nonce == key); // a newer ticket of the same player
        if (_waiting.Count(w => w.Account == account) >= MaxWaitingPerAccount)
        {
            _waiting.RemoveAt(_waiting.FindIndex(w => w.Account == account));
        }

        _waiting.Add(new Waiting { Nonce = key, Account = account, Ticket = ticket, Since = now });
        return false;
    }

    /// <summary>Drops tickets that have waited since before <paramref name="oldest"/>: their player never came.</summary>
    public void Expire(TimeSpan oldest) => _waiting.RemoveAll(w => w.Since < oldest);

    public void Forget(int actor)
    {
        if (_nonceOfActor.TryGetValue(actor, out var key))
        {
            _nonceOfActor.Remove(actor);
            _actorOfNonce.Remove(key);
        }
    }

    public void Clear()
    {
        _actorOfNonce.Clear();
        _nonceOfActor.Clear();
        _waiting.Clear();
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

    /// <summary>The host's message to itself: does lobby chat reach it?</summary>
    public const string PingChat = "HAULNET|own|ping";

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
