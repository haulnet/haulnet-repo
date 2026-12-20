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
/// <item>A joining player's mod makes a ticket for the host's Steam ID, encrypts it with that key and sends it as
/// Steam lobby chat together with its Photon actor number (<see cref="OwnershipCrypto"/>). Steam names the sender, so
/// the host knows whose ticket it is. The Haulnet server never sees the ticket.</item>
/// <item>The host asks Steam (<c>BeginAuthSession</c> with the sender's Steam ID) and applies the answer to that
/// actor. The game hides Steam IDs in Photon (rooms are made with <c>PublishUserId</c> off), so the actor number is
/// the link; one Steam account vouches for one actor at a time, so a licensed player cannot seat a second one.
/// Steam confirms ownership, Family Sharing included.</item>
/// <item>Confirmed: the host tells the player, whose mod cancels the ticket at once (a live ticket would work as a
/// Photon Cloud login, also for the host). Refused, or no ticket within <see cref="OwnershipLedger.Deadline"/>: the
/// player is removed through <see cref="HostAuthority"/> with an explained reason. Steam not answering: the player
/// stays and the host is told (owner's decision 2026-12-20).</item>
/// </list>
/// The host itself is not checked; nothing in a peer-to-peer game can do that. Photon Cloud games and solo play are
/// not touched. Game members used: <c>SteamLobbyManager.currentLobby</c> (through <see cref="LobbyData"/>); the rest
/// is public Photon and Steamworks API. If any of it fails, the host logs it and plays without the check.
/// </remarks>
internal sealed class OwnershipCheck : MonoBehaviourPunCallbacks
{
    private const byte ConfirmedEvent = 178;   // Haulnet: host → player, "Steam confirmed you, cancel your ticket"
    private const float TicketLifetimeSeconds = 120f;

    private static readonly ConcurrentQueue<(ulong User, int Response)> Answers = new();
    private static readonly OwnershipLedger Ledger = new();
    private static readonly HashSet<ulong> Sessions = new();
    private static readonly HashSet<int> ConfirmedActors = new();
    private static readonly HashSet<int> TrackedActors = new();
    private static readonly Dictionary<ulong, int> ActorOfAccount = new();

    private static RSA? _key;
    private static string _keyText = "";
    private static bool _broken;

    // Player side
    private static AuthTicket? _ticket;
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
        ConfirmedActors.Clear();
        TrackedActors.Clear();
        ActorOfAccount.Clear();
        CancelTicket("left the room");
        _sent = false;
    }

    private static void OnChat(Lobby lobby, Friend friend, string message)
    {
        if (!OwnershipCrypto.IsTicketChat(message) || friend.Id == SteamClient.SteamId || !Hosting || _key == null
            || !lobby.IsOwnedBy(SteamClient.SteamId))
        {
            return;
        }

        var account = friend.Id.Value;
        if (!OwnershipCrypto.TryDecryptChat(_key, message, out var actor, out var ticket))
        {
            Plugin.Log.LogWarning($"Ownership: unreadable ticket from {friend.Name}.");
            return;
        }

        var key = Key(actor);
        if (ActorOfAccount.TryGetValue(account, out var other) && other != actor && TrackedActors.Contains(other))
        {
            Plugin.Log.LogWarning($"Ownership: {friend.Name} already vouches for another player in this game.");
            Ledger.MarkAccountInUse(key);
            return;
        }

        try
        {
            EndSession(account); // a rejoin sends a new ticket
            ActorOfAccount[account] = actor;
            Ledger.TicketReceived(key, DateTime.UtcNow);
            var begin = SteamUser.BeginAuthSession(ticket, friend.Id);
            if (begin == BeginAuthResult.OK)
            {
                Sessions.Add(account);
                Plugin.Log.LogInfo($"Ownership: asking Steam about {friend.Name} (player {actor}).");
            }
            else
            {
                Plugin.Log.LogWarning($"Ownership: Steam refused {friend.Name}'s ticket at once ({begin}).");
                Ledger.TicketRejected(key);
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogError($"Ownership: could not ask Steam about {friend.Name}: {e.Message}");
        }
    }

    // Steam may raise this off the main thread; Update takes it over.
    private static void OnAnswer(SteamId user, SteamId owner, AuthResponse response)
    {
        if (Sessions.Contains(user.Value))
        {
            Answers.Enqueue((user.Value, (int)response));
            if (user != owner)
            {
                Plugin.Log.LogInfo($"Ownership: {user.Value} plays a copy shared by {owner.Value} (Family Sharing).");
            }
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

    private void Update()
    {
        while (Answers.TryDequeue(out var answer))
        {
            Plugin.Log.LogInfo($"Ownership: Steam answered {(AuthResponse)answer.Response} for {answer.User}.");
            if (ActorOfAccount.TryGetValue(answer.User, out var actor))
            {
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

            SendTicketIfNeeded();
            if (_ticket != null && Time.unscaledTime - _ticketMadeAt > TicketLifetimeSeconds)
            {
                CancelTicket("no answer from the host");
            }
        }
        catch (Exception e)
        {
            Off($"{e.GetType().Name}: {e.Message}");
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
        if (_sent || _broken || !Haulnet || PhotonNetwork.IsMasterClient || !SteamClient.IsValid)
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
        lobby.SendChatString(OwnershipCrypto.EncryptForChat(hostKey, PhotonNetwork.LocalPlayer.ActorNumber, _ticket.Data));
        _sent = true;
        Plugin.Log.LogInfo("Ownership: sent the host a Steam ticket.");
    }

    private static void OnEvent(EventData photonEvent)
    {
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
