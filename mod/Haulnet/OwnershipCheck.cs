using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace Haulnet;

/// <summary>
/// In Haulnet games the host's mod asks Steam whether every other player owns R.E.P.O. (ADR 0036). This class connects
/// the rules (<see cref="OwnershipHost"/>, <see cref="OwnershipPlayer{T}"/>) to Steam, Photon and the game's popups.
/// </summary>
/// <remarks>
/// Photon Cloud checks each player's Steam ticket itself; a LuxonServer cannot (that needs the publisher's Web API
/// key), so without this check a Haulnet game would take anyone. Steam lets one player check another with a session
/// ticket and <c>BeginAuthSession</c>, which needs no key. The flow:
/// <list type="number">
/// <item>The host publishes an RSA public key in its Steam lobby (<see cref="LobbyData"/>).</item>
/// <item>A joining player's mod sends a random nonce to the host as a Photon event. It makes a ticket for the host's
/// Steam ID, waits until Steam has registered it, and sends nonce, own Steam ID and ticket, encrypted with the host's
/// key, as Steam lobby chat (<see cref="OwnershipCrypto"/>). The Haulnet server never sees the ticket.</item>
/// <item>The game hides Steam IDs in Photon (rooms are made with <c>PublishUserId</c> off): Steam names the account
/// that sent the chat, Photon the actor that sent the event, and the nonce pairs them (<see cref="TicketMatcher{T}"/>),
/// so nobody can attach a ticket to another player's actor. The host asks Steam (<c>BeginAuthSession</c> with the
/// sender's Steam ID) and applies the answer to that actor. Steam confirms ownership, Family Sharing included; a
/// confirmation is final.</item>
/// <item>Confirmed: the host tells the player, whose mod cancels the ticket at once (a live ticket would work as a
/// Photon Cloud login, also for the host). Refused ticket: the host asks for another one, twice at most. No licence, or
/// no ticket in time: the player is removed through <see cref="HostAuthority"/> with an explained reason. Steam not
/// answering: the player stays and the host is told (owner's decision 2026-12-20).</item>
/// </list>
/// The host itself is not checked; nothing in a peer-to-peer game can do that. Photon Cloud games and solo play are
/// not touched. Game members used: <c>SteamLobbyManager.currentLobby</c> (through <see cref="LobbyData"/>); the rest
/// is public Photon and Steamworks API. If any of it fails on the host, the check is off for that game, nobody is
/// removed, and the host is told.
/// </remarks>
internal sealed class OwnershipCheck : MonoBehaviourPunCallbacks
{
    private const byte ConfirmedEvent = 178;   // Haulnet: host → player, "Steam confirmed you, cancel your ticket"
    private const byte NonceEvent = 179;       // Haulnet: player → host, the nonce that is also in the ticket chat
    private const byte AskAgainEvent = 180;    // Haulnet: host → player, "send a new ticket"

    private static readonly ConcurrentQueue<(ulong User, int Response, bool Shared)> Answers = new();
    private static readonly OwnershipHost Host = new(new HostPort());
    private static readonly OwnershipPlayer<AuthTicket> Joining = new(new PlayerPort());
    private static readonly List<string> Notices = new();

    private static RSA? _key;
    private static string _keyText = "";
    private static bool _subscribed;
    private static bool _off;            // host side: off until this game ends
    private static bool _joiningFailed;  // player side: off until this game ends
    private static double _clock;        // host side, seconds, see Update

    private float _nextTick;

    private static TimeSpan Now => TimeSpan.FromSeconds(_clock);

    private static bool InHaulnetGame => Session.Current.Kind != TargetKind.Cloud && PhotonNetwork.InRoom;

    private static bool Hosting =>
        _subscribed && !_off && InHaulnetGame && PhotonNetwork.IsMasterClient && SteamClient.IsValid;

    /// <summary>Public key for the host's Steam lobby data; empty when the check is off.</summary>
    public static string HostKeyText
    {
        get
        {
            if (_off || !_subscribed)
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
                Off("could not make the host key", e);
                return "";
            }
        }
    }

    public static void Apply(Harmony harmony, GameObject host)
    {
        _ = harmony;
        host.AddComponent<OwnershipCheck>();
    }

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
            Off("could not subscribe to Steam", e);
        }
    }

    public override void OnDisable()
    {
        _subscribed = false;
        SteamMatchmaking.OnChatMessage -= OnChat;
        SteamUser.OnValidateAuthTicketResponse -= OnAnswer;
        PhotonNetwork.NetworkingClient.EventReceived -= OnEvent;
        base.OnDisable();
    }

    public override void OnPlayerEnteredRoom(Player newPlayer)
    {
        if (Hosting && !newPlayer.IsLocal)
        {
            Host.Entered(newPlayer.ActorNumber, Now);
            Plugin.Log.LogInfo($"Ownership: waiting for {newPlayer.NickName}'s Steam ticket (player {newPlayer.ActorNumber}).");
        }
    }

    public override void OnPlayerLeftRoom(Player otherPlayer) => Guard(() => Host.Left(otherPlayer.ActorNumber));

    public override void OnLeftRoom()
    {
        Guard(Host.Reset);
        Joining.LeftRoom();
        _off = false; // the next game tries again
        _joiningFailed = false;
    }

    private void Update()
    {
        // The host's deadlines count only time in which messages arrive: a PC that sleeps, hangs or loads a level must
        // not remove players whose tickets it has not read yet.
        if (PhotonNetwork.IsMessageQueueRunning)
        {
            _clock += Math.Min(Time.unscaledDeltaTime, 1f);
        }

        while (Answers.TryDequeue(out var answer))
        {
            Plugin.Log.LogInfo($"Ownership: Steam answered {(AuthResponse)answer.Response}"
                + (answer.Shared ? " (a copy shared through Family Sharing)." : "."));
            Guard(() => Host.Answered(answer.User, answer.Response, Now));
        }

        if (Time.unscaledTime < _nextTick)
        {
            return;
        }

        _nextTick = Time.unscaledTime + 1f;
        if (Hosting)
        {
            Guard(() => Host.Tick(Now, LobbyHasKey()));
        }

        TickJoining();
        ShowNotices();
    }

    private static void OnEvent(EventData photonEvent)
    {
        if (photonEvent.Code == NonceEvent)
        {
            if (Hosting)
            {
                Guard(() => Host.NonceArrived(photonEvent.Sender, photonEvent.CustomData as byte[] ?? Array.Empty<byte>(), Now));
            }

            return;
        }

        if (photonEvent.Code is not (ConfirmedEvent or AskAgainEvent) || !InHaulnetGame
            || PhotonNetwork.MasterClient == null || photonEvent.Sender != PhotonNetwork.MasterClient.ActorNumber)
        {
            return;
        }

        if (photonEvent.Code == ConfirmedEvent)
        {
            Joining.Confirmed();
        }
        else
        {
            Joining.AskedAgain();
        }
    }

    // ---------- Host side ----------

    /// <summary>
    /// Turns the check off for this game. Nobody is removed without a working check, and the host must not believe it
    /// works: a popup, and no key in the lobby, so players see that this host does not check.
    /// </summary>
    private static void Off(string why, Exception e)
    {
        if (_off)
        {
            return;
        }

        _off = true;
        Plugin.Log.LogError($"Ownership check is off for this game: {why}. Players can join without it. {e}");
        Notices.Add(Text.OwnershipOffBody);
        try
        {
            LobbyData.ClearOwnershipKey(LobbyData.CurrentLobby());
            Host.Reset();
        }
        catch (Exception cleanup)
        {
            Plugin.Log.LogWarning($"Ownership: could not clean up: {cleanup.Message}");
        }
    }

    private static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Off("an error in the check", e);
        }
    }

    /// <summary>The lobby of this game is ours and carries our key.</summary>
    private static bool LobbyHasKey()
    {
        var lobby = LobbyData.CurrentLobby();
        return _keyText.Length > 0 && lobby.Id.IsValid && lobby.IsOwnedBy(SteamClient.SteamId)
            && LobbyData.ReadOwnershipKey(lobby) == _keyText;
    }

    private static void OnChat(Lobby lobby, Friend friend, string message)
    {
        if (message == OwnershipCrypto.PingChat)
        {
            if (friend.Id == SteamClient.SteamId && Hosting)
            {
                Host.LobbyHeard(Now);
            }

            return;
        }

        if (!OwnershipCrypto.IsTicketChat(message) || !Hosting || _key == null || !lobby.IsOwnedBy(SteamClient.SteamId))
        {
            return;
        }

        if (!OwnershipCrypto.TryDecryptChat(_key, message, out var payload)
            || !OwnershipCrypto.TryUnpack(payload, out var nonce, out var account, out var ticket))
        {
            Plugin.Log.LogWarning($"Ownership: unreadable ticket from {friend.Name}.");
            return;
        }

        // A second copy of the game on the host's account (local co-op mods) may give itself another Steam ID; Steam
        // still names the real sender, and nobody else can send as the host.
        var hostsOwnAccount = friend.Id == SteamClient.SteamId;
        if (account != friend.Id.Value && !hostsOwnAccount)
        {
            Plugin.Log.LogWarning($"Ownership: {friend.Name} sent a ticket that is not theirs; ignored.");
            return;
        }

        Plugin.Log.LogInfo($"Ownership: ticket from {friend.Name}{(hostsOwnAccount ? " (this PC's own Steam account)" : "")}.");
        Guard(() => Host.TicketArrived(friend.Id.Value, nonce, ticket, hostsOwnAccount, Now));
    }

    // Facepunch raises Steam callbacks from its dispatch loop on Unity's main thread (seen in the game 2026-12-20);
    // the queue keeps the bookkeeping in Update all the same. Steam IDs stay out of the log: the game hides them.
    private static void OnAnswer(SteamId user, SteamId owner, AuthResponse response)
    {
        if (Hosting)
        {
            Answers.Enqueue((user.Value, (int)response, user != owner));
        }
    }

    private static void ShowNotices()
    {
        if (Notices.Count == 0 || !SemiFunc.MenuLevel() || MenuManager.instance == null)
        {
            return; // during a level the notice waits for the next menu
        }

        var body = string.Join("\n\n", Notices);
        Notices.Clear();
        try
        {
            MenuManager.instance.PagePopUp(Text.OwnershipHeader, Popups.Accent, body, Text.Ok, richText: false);
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning($"Could not show popup: {e.Message}");
        }
    }

    private sealed class HostPort : IOwnershipHostPort
    {
        public bool Begin(ulong account, byte[] ticket)
        {
            var result = SteamUser.BeginAuthSession(ticket, account);
            if (result != BeginAuthResult.OK)
            {
                Plugin.Log.LogWarning($"Ownership: Steam refused a ticket at once ({result}).");
            }

            return result == BeginAuthResult.OK;
        }

        public void End(ulong account) => SteamUser.EndAuthSession(account);

        public void Confirm(int actor)
        {
            Plugin.Log.LogInfo($"Ownership: Steam confirmed {Name(actor)}.");
            Raise(ConfirmedEvent, actor);
        }

        public void PingLobby() => LobbyData.CurrentLobby().SendChatString(OwnershipCrypto.PingChat);

        public void AskAgain(int actor)
        {
            Plugin.Log.LogInfo($"Ownership: asking {Name(actor)} for a new ticket.");
            Raise(AskAgainEvent, actor);
        }

        public void Remove(int actor, RefusalCause cause)
        {
            var name = Name(actor);
            Plugin.Log.LogWarning($"Ownership: removing {name} ({cause}).");
            Notices.Add(cause switch
            {
                RefusalCause.NoTicket => Text.OwnershipNoTicketBody(name),
                RefusalCause.AccountInUse => Text.OwnershipInUseBody(name),
                _ => Text.OwnershipRefusedBody(name),
            });
            if (PhotonNetwork.CurrentRoom?.GetPlayer(actor) is { } player)
            {
                HostAuthority.Refuse(player,
                    cause == RefusalCause.AccountInUse ? HostAuthority.ReasonAccountInUse : HostAuthority.ReasonNotVerified);
            }
        }

        public void LeaveUnchecked(int actor, UncheckedCause cause)
        {
            var name = Name(actor);
            Plugin.Log.LogWarning($"Ownership: {name} stays unchecked ({cause}).");
            Notices.Add(cause == UncheckedCause.NoLobby ? Text.OwnershipNoLobbyBody(name) : Text.OwnershipUncheckedBody(name));
        }

        private static string Name(int actor) =>
            PhotonNetwork.CurrentRoom?.GetPlayer(actor)?.NickName is { Length: > 0 } name ? name : $"player {actor}";

        private static void Raise(byte code, int actor) => PhotonNetwork.RaiseEvent(code, null,
            new RaiseEventOptions { TargetActors = new[] { actor } }, SendOptions.SendReliable);
    }

    // ---------- Player side ----------

    private static void TickJoining()
    {
        if (_joiningFailed || !_subscribed || !InHaulnetGame || PhotonNetwork.IsMasterClient || !SteamClient.IsValid)
        {
            return;
        }

        try
        {
            Joining.Tick(TimeSpan.FromSeconds(Time.unscaledTimeAsDouble));
        }
        catch (Exception e)
        {
            // Only this game: an error with one host must not keep this player from proving ownership to the next.
            _joiningFailed = true;
            Joining.LeftRoom();
            Plugin.Log.LogError($"Ownership: could not send the host a Steam ticket: {e}");
        }
    }

    private sealed class PlayerPort : IOwnershipPlayerPort<AuthTicket>
    {
        public ulong Account => SteamClient.SteamId.Value;

        // The Steam lobby of this game: the game writes the Photon room name into it (key RoomName). Steam IDs are
        // hidden in Photon, so the lobby owner is how the player learns the host's Steam ID.
        public bool FindHost(out ulong host, out string key)
        {
            host = 0;
            key = "";
            var lobby = LobbyData.CurrentLobby();
            if (!lobby.Id.IsValid || lobby.GetData("RoomName") != PhotonNetwork.CurrentRoom.Name)
            {
                return false;
            }

            host = lobby.Owner.Id.Value;
            key = LobbyData.ReadOwnershipKey(lobby);
            return host != 0;
        }

        // Waits for Steam's GetAuthSessionTicketResponse_t (10 s at most): a ticket sent earlier may be refused.
        public async Task<AuthTicket?> MakeRegisteredTicket(ulong host) => await SteamUser.GetAuthSessionTicketAsync((SteamId)host);

        public AuthTicket? MakeTicket(ulong host) => SteamUser.GetAuthSessionTicket((SteamId)host);

        public byte[] Bytes(AuthTicket ticket) => ticket.Data;

        public void Cancel(AuthTicket ticket, string why)
        {
            try
            {
                ticket.Cancel();
                Plugin.Log.LogInfo($"Ownership: ticket cancelled ({why}).");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Ownership: could not cancel the ticket: {e.Message}");
            }
        }

        public void SendNonce(byte[] nonce) => PhotonNetwork.RaiseEvent(NonceEvent, nonce,
            new RaiseEventOptions { Receivers = ReceiverGroup.MasterClient }, SendOptions.SendReliable);

        public bool SendChat(string text) => LobbyData.CurrentLobby().SendChatString(text);

        public void Log(string message) => Plugin.Log.LogInfo("Ownership: " + message);
    }
}
