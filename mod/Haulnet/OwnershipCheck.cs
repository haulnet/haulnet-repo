using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace Haulnet;

/// <summary>
/// In Haulnet games the host's mod asks Steam whether every other player owns R.E.P.O. (ADR 0036).
/// </summary>
/// <remarks>
/// Photon Cloud checks each player's Steam ticket itself; a LuxonServer cannot (that needs the publisher's Web API
/// key), so without this check a Haulnet game would take anyone. Steam lets one player check another with a session
/// ticket and <c>BeginAuthSession</c>, which needs no key. The flow:
/// <list type="number">
/// <item>The host publishes an RSA public key in its Steam lobby (<see cref="LobbyData"/>).</item>
/// <item>A joining player's mod makes a ticket for the host's Steam ID and a random nonce. It sends the nonce to the
/// host as a Photon event, and nonce, own Steam ID and ticket, encrypted with the host's key, as Steam lobby chat
/// (<see cref="OwnershipCrypto"/>). The Haulnet server never sees the ticket.</item>
/// <item>The game hides Steam IDs in Photon (rooms are made with <c>PublishUserId</c> off): Steam names the account
/// that sent the chat, Photon the actor that sent the event, and the nonce pairs them (<see cref="TicketMatcher{T}"/>),
/// so nobody can attach a ticket to another player's actor. The host asks Steam (<c>BeginAuthSession</c> with the
/// sender's Steam ID) and applies the answer to that actor; one Steam account vouches for one actor at a time, so a
/// licensed player cannot seat a second one. Steam confirms ownership, Family Sharing included; a confirmation is
/// final.</item>
/// <item>Confirmed: the host tells the player, whose mod cancels the ticket at once (a live ticket would work as a
/// Photon Cloud login, also for the host). Refused, or no ticket within <see cref="OwnershipLedger.Deadline"/>: the
/// player is removed through <see cref="HostAuthority"/> with an explained reason. Steam not answering: the player
/// stays and the host is told (owner's decision 2026-12-20).</item>
/// </list>
/// The host itself is not checked; nothing in a peer-to-peer game can do that. Photon Cloud games and solo play are
/// not touched. Game members used: <c>SteamLobbyManager.currentLobby</c> (through <see cref="LobbyData"/>); the rest
/// is public Photon and Steamworks API. If any of it fails on the host, the host logs it and plays without the check;
/// if sending a ticket fails, the player logs it and that game goes on without a ticket.
/// </remarks>
internal sealed class OwnershipCheck : MonoBehaviourPunCallbacks
{
    private const byte ConfirmedEvent = 178;   // Haulnet: host → player, "Steam confirmed you, cancel your ticket"
    private const byte NonceEvent = 179;       // Haulnet: player → host, the nonce that is also in the ticket chat
    private const float TicketLifetimeSeconds = 120f;

    private static readonly ConcurrentQueue<(ulong User, int Response, bool Shared)> Answers = new();
    private static readonly OwnershipLedger Ledger = new();
    private static readonly TicketMatcher<PendingTicket> Matcher = new();
    private static readonly HashSet<ulong> Sessions = new();
    private static readonly HashSet<int> ConfirmedActors = new();
    private static readonly HashSet<int> TrackedActors = new();
    private static readonly Dictionary<ulong, int> ActorOfAccount = new();

    private static RSA? _key;
    private static string _keyText = "";
    private static bool _broken;     // host side: off for the rest of this run
    private static bool _subscribed;

    // Player side
    private static AuthTicket? _ticket;
    private static byte[]? _nonce;
    private static float _ticketMadeAt;
    private static bool _sent;

    private float _nextTick;

    public static void Apply(Harmony harmony, GameObject host)
    {
        _ = harmony;
        host.AddComponent<OwnershipCheck>();
    }

    /// <summary>Public key for the host's Steam lobby data; empty when the check is off.</summary>
    public static string HostKeyText
    {
        get
        {
            if (_broken)
            {
                return "";
            }

            try
            {
                if (_key == null)
                {
                    _key = OwnershipCrypto.CreateKey();
                    _keyText = OwnershipCrypto.PublicKeyText(_key);
                }

                return _keyText;
            }
            catch (Exception e)
            {
                Off($"could not make the host key: {e.Message}");
                return "";
            }
        }
    }

    private static bool Haulnet => Session.Current.Kind != TargetKind.Cloud && PhotonNetwork.InRoom;

    private static bool Hosting => !_broken && Haulnet && PhotonNetwork.IsMasterClient && SteamClient.IsValid;

    public override void OnEnable()
    {
        base.OnEnable();
        try
        {
            SteamMatchmaking.OnChatMessage += OnChat;
            SteamUser.OnValidateAuthTicketResponse += OnAnswer;
            PhotonNetwork.NetworkingClient.EventReceived += OnEvent;
            _subscribed = true;
        }
        catch (Exception e)
        {
            Off($"could not subscribe to Steam: {e.Message}");
        }
    }

    public override void OnDisable()
    {
        SteamMatchmaking.OnChatMessage -= OnChat;
        SteamUser.OnValidateAuthTicketResponse -= OnAnswer;
        PhotonNetwork.NetworkingClient.EventReceived -= OnEvent;
        base.OnDisable();
    }

    private static void Off(string why)
    {
        if (!_broken)
        {
            _broken = true;
            Plugin.Log.LogError($"Ownership check is off: {why}. Haulnet games still work, without the check.");
        }
    }

    // ---------- Host side ----------

    private static string Key(int actor) => "actor:" + actor;

    public override void OnPlayerEnteredRoom(Player newPlayer)
    {
        if (!Hosting || newPlayer.IsLocal)
        {
            return;
        }

        TrackedActors.Add(newPlayer.ActorNumber);
        Ledger.Entered(Key(newPlayer.ActorNumber), DateTime.UtcNow);
        Plugin.Log.LogInfo($"Ownership: waiting for {newPlayer.NickName}'s Steam ticket.");
    }

    public override void OnPlayerLeftRoom(Player otherPlayer)
    {
        var actor = otherPlayer.ActorNumber;
        Ledger.Forget(Key(actor));
        Matcher.Forget(actor);
        ConfirmedActors.Remove(actor);
        TrackedActors.Remove(actor);
        foreach (var account in ActorOfAccount.Where(pair => pair.Value == actor).Select(pair => pair.Key).ToList())
        {
            ActorOfAccount.Remove(account);
            EndSession(account);
        }
    }

    public override void OnLeftRoom()
    {
        foreach (var account in Sessions.ToList())
        {
            EndSession(account);
        }

        Ledger.Clear();
        Matcher.Clear();
        ConfirmedActors.Clear();
        TrackedActors.Clear();
        ActorOfAccount.Clear();
        CancelTicket("left the room");
        _sent = false;
        _nonce = null;
    }

    private sealed class PendingTicket
    {
        public PendingTicket(ulong account, string name, byte[] ticket)
        {
            Account = account;
            Name = name;
            Ticket = ticket;
        }

        public ulong Account { get; }
        public string Name { get; }
        public byte[] Ticket { get; }
    }

    private static void OnChat(Lobby lobby, Friend friend, string message)
    {
        if (!OwnershipCrypto.IsTicketChat(message) || friend.Id == SteamClient.SteamId || !Hosting || _key == null
            || !lobby.IsOwnedBy(SteamClient.SteamId))
        {
            return;
        }

        if (!OwnershipCrypto.TryDecryptChat(_key, message, out var payload)
            || !OwnershipCrypto.TryUnpack(payload, out var nonce, out var account, out var ticket))
        {
            Plugin.Log.LogWarning($"Ownership: unreadable ticket from {friend.Name}.");
            return;
        }

        if (account != friend.Id.Value)
        {
            Plugin.Log.LogWarning($"Ownership: {friend.Name} sent a ticket that is not theirs; ignored.");
            return;
        }

        var pending = new PendingTicket(account, friend.Name, ticket);
        if (Matcher.AddTicket(nonce, pending, out var actor))
        {
            Check(pending, actor);
        }
        else
        {
            Plugin.Log.LogInfo($"Ownership: ticket from {friend.Name}, waiting for their game's Photon message.");
        }
    }

    private static void OnNonce(int actor, object data)
    {
        if (!Hosting || !TrackedActors.Contains(actor))
        {
            return;
        }

        if (Matcher.AddNonce(actor, data as byte[] ?? Array.Empty<byte>(), out var pending))
        {
            Check(pending, actor);
        }
    }

    private static void Check(PendingTicket pending, int actor)
    {
        var key = Key(actor);
        var account = pending.Account;
        if (ActorOfAccount.TryGetValue(account, out var other) && other != actor && TrackedActors.Contains(other))
        {
            Plugin.Log.LogWarning($"Ownership: {pending.Name} already vouches for another player in this game.");
            Ledger.MarkAccountInUse(key);
            return;
        }

        try
        {
            EndSession(account); // a rejoin sends a new ticket
            ActorOfAccount[account] = actor;
            Ledger.TicketReceived(key, DateTime.UtcNow);
            var begin = SteamUser.BeginAuthSession(pending.Ticket, account);
            if (begin == BeginAuthResult.OK)
            {
                Sessions.Add(account);
                Plugin.Log.LogInfo($"Ownership: asking Steam about {pending.Name} (player {actor}).");
            }
            else
            {
                Plugin.Log.LogWarning($"Ownership: Steam refused {pending.Name}'s ticket at once ({begin}).");
                Ledger.TicketRejected(key);
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"Ownership: could not ask Steam about {pending.Name}: {e.Message}");
        }
    }

    // Facepunch raises Steam callbacks from its dispatch loop on Unity's main thread (seen in the game 2026-12-20);
    // the queue keeps the bookkeeping in Update all the same. Steam IDs stay out of the log: the game hides them.
    private static void OnAnswer(SteamId user, SteamId owner, AuthResponse response)
    {
        if (Sessions.Contains(user.Value))
        {
            Answers.Enqueue((user.Value, (int)response, user != owner));
        }
    }

    private static void EndSession(ulong account)
    {
        if (Sessions.Remove(account))
        {
            try
            {
                SteamUser.EndAuthSession(account);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Ownership: could not end the Steam session: {e.Message}");
            }
        }
    }

    private static void EndSessionOf(int actor)
    {
        foreach (var account in ActorOfAccount.Where(pair => pair.Value == actor).Select(pair => pair.Key).ToList())
        {
            EndSession(account);
        }
    }

    private void Update()
    {
        while (Answers.TryDequeue(out var answer))
        {
            if (ActorOfAccount.TryGetValue(answer.User, out var actor))
            {
                Plugin.Log.LogInfo($"Ownership: Steam answered {(AuthResponse)answer.Response} for player {actor}"
                    + (answer.Shared ? " (a copy shared through Family Sharing)." : "."));
                Ledger.Answer(Key(actor), answer.Response);
            }
        }

        if (Time.unscaledTime < _nextTick)
        {
            return;
        }

        _nextTick = Time.unscaledTime + 1f;
        try
        {
            if (Hosting)
            {
                Judge();
            }
        }
        catch (Exception e)
        {
            Off($"{e.GetType().Name}: {e.Message}");
        }

        try
        {
            SendTicketIfNeeded();
            if (_ticket != null && Time.unscaledTime - _ticketMadeAt > TicketLifetimeSeconds)
            {
                CancelTicket("no answer from the host");
            }
        }
        catch (Exception e)
        {
            // Only this game: a bad key from one host must not keep this player from proving ownership to the next.
            _sent = true;
            CancelTicket("could not send it");
            Plugin.Log.LogWarning($"Ownership: could not send the host a Steam ticket ({e.GetType().Name}: {e.Message}).");
        }
    }

    private static void Judge()
    {
        var now = DateTime.UtcNow;
        foreach (var player in PhotonNetwork.PlayerListOthers)
        {
            if (!TrackedActors.Contains(player.ActorNumber))
            {
                continue; // in the room before this PC became the host
            }

            var key = Key(player.ActorNumber);

            var verdict = Ledger.Verdict(key, now, out var cause);
            switch (verdict)
            {
                case OwnershipVerdict.Owns:
                    if (ConfirmedActors.Add(player.ActorNumber))
                    {
                        Plugin.Log.LogInfo($"Ownership: Steam confirmed {player.NickName}.");
                        PhotonNetwork.RaiseEvent(ConfirmedEvent, null,
                            new RaiseEventOptions { TargetActors = new[] { player.ActorNumber } }, SendOptions.SendReliable);
                        EndSessionOf(player.ActorNumber); // confirmation is final; the player cancels the ticket now
                    }

                    break;
                case OwnershipVerdict.Refused when Ledger.FirstReport(key):
                    Plugin.Log.LogWarning($"Ownership: removing {player.NickName} ({cause}).");
                    HostAuthority.Refuse(player, HostAuthority.ReasonNotVerified);
                    Notify(cause == RefusalCause.NoTicket
                        ? Text.OwnershipNoTicketBody(player.NickName)
                        : Text.OwnershipRefusedBody(player.NickName));
                    break;
                case OwnershipVerdict.LetInUnchecked when Ledger.FirstReport(key):
                    Notify(Text.OwnershipUncheckedBody(player.NickName));
                    break;
            }
        }
    }

    private static void Notify(string body)
    {
        Plugin.Log.LogWarning(body);
        try
        {
            if (SemiFunc.MenuLevel() && MenuManager.instance != null)
            {
                MenuManager.instance.PagePopUp(Text.OwnershipHeader, Popups.Accent, body, Text.Ok, richText: false);
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"Could not show popup: {e.Message}");
        }
    }

    // ---------- Player side ----------

    private static void SendTicketIfNeeded()
    {
        if (_sent || !_subscribed || !Haulnet || PhotonNetwork.IsMasterClient || !SteamClient.IsValid)
        {
            return;
        }

        // The Steam lobby of this game: the game writes the Photon room name into it (key RoomName). Steam IDs are
        // hidden in Photon, so the lobby owner is how the player learns the host's Steam ID.
        var lobby = LobbyData.CurrentLobby();
        if (!lobby.Id.IsValid || lobby.GetData("RoomName") != PhotonNetwork.CurrentRoom.Name
            || lobby.Owner.Id == SteamClient.SteamId)
        {
            return; // not (yet) in the host's Steam lobby: public games join it a moment after the room
        }

        var hostKey = LobbyData.ReadOwnershipKey(lobby);
        if (hostKey.Length == 0)
        {
            _sent = true; // a host without the check
            Plugin.Log.LogInfo("Ownership: the host does not check game ownership.");
            return;
        }

        CancelTicket("new ticket");
        _ticket = SteamUser.GetAuthSessionTicket(lobby.Owner.Id);
        if (_ticket?.Data == null)
        {
            Plugin.Log.LogWarning("Ownership: Steam made no ticket for the host.");
            _sent = true;
            return;
        }

        _ticketMadeAt = Time.unscaledTime;
        _sent = true; // once per room, also when something below fails
        _nonce = new byte[TicketMatcher<object>.NonceBytes];
        using (var random = RandomNumberGenerator.Create())
        {
            random.GetBytes(_nonce);
        }

        var chat = OwnershipCrypto.EncryptForChat(hostKey, OwnershipCrypto.Pack(_nonce, SteamClient.SteamId.Value, _ticket.Data));
        PhotonNetwork.RaiseEvent(NonceEvent, _nonce, new RaiseEventOptions { Receivers = ReceiverGroup.MasterClient },
            SendOptions.SendReliable);
        lobby.SendChatString(chat);
        Plugin.Log.LogInfo("Ownership: sent the host a Steam ticket.");
    }

    private static void OnEvent(EventData photonEvent)
    {
        if (photonEvent.Code == NonceEvent)
        {
            OnNonce(photonEvent.Sender, photonEvent.CustomData);
            return;
        }

        if (photonEvent.Code == ConfirmedEvent && PhotonNetwork.MasterClient != null
            && photonEvent.Sender == PhotonNetwork.MasterClient.ActorNumber)
        {
            CancelTicket("the host confirmed it");
        }
    }

    private static void CancelTicket(string why)
    {
        if (_ticket == null)
        {
            return;
        }

        try
        {
            _ticket.Cancel();
            Plugin.Log.LogInfo($"Ownership: ticket cancelled ({why}).");
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"Ownership: could not cancel the ticket: {e.Message}");
        }

        _ticket = null;
    }
}
