using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Transport;
using Steamworks;

namespace CoopDivers.Plugin.Transport;

/// <summary>
/// Zero-port-forwarding Steamworks transport powered by SteamMatchmaking (Lobbies + Steam Overlay Invite)
/// and SteamNetworkingMessages (Valve SDR Relay encrypted reliable/unreliable delivery).
/// </summary>
public sealed class SteamNetworkingTransport : ITransport
{
    private const int ChannelNumber = 0;
    private const string LobbyTagKey = "coop_divers_v2";
    private const string LobbyHostNameKey = "host_name";
    private const string LobbyMaxPlayersKey = "max_players";

    private readonly ManualLogSource _log;
    private readonly Queue<TransportEvent> _events = new();
    private readonly Dictionary<PeerId, CSteamID> _peerToSteam = new();
    private readonly Dictionary<ulong, PeerId> _steamToPeer = new();
    private readonly IntPtr[] _msgBuffer = new IntPtr[64];

    private Callback<LobbyCreated_t>? _cbLobbyCreated;
    private Callback<LobbyEnter_t>? _cbLobbyEntered;
    private Callback<LobbyChatUpdate_t>? _cbLobbyChatUpdate;
    private Callback<GameLobbyJoinRequested_t>? _cbJoinRequested;
    private Callback<SteamNetworkingMessagesSessionRequest_t>? _cbSessionRequest;

    private ushort _nextPeerId = 2;
    private bool _callbacksRegistered;
    private bool _running;
    private bool _isServer;
    private CSteamID _currentLobby = CSteamID.Nil;
    private CSteamID _hostSteamId = CSteamID.Nil;

    public bool IsRunning => _running;
    public bool IsServer => _isServer;
    public CSteamID CurrentLobbyId => _currentLobby;
    public string EndpointSummary => _currentLobby.IsValid()
        ? $"steam-lobby:{_currentLobby.m_SteamID}"
        : (_running ? "steam-initializing" : "stopped");

    public event Action<CSteamID>? LobbyCreated;
    public event Action<CSteamID>? LobbyJoined;
    public event Action<CSteamID>? OverlayJoinRequested;

    public SteamNetworkingTransport(ManualLogSource log)
    {
        _log = log;
    }

    public static bool IsSteamAvailable()
    {
        try { return SteamAPI.IsSteamRunning() && SteamUser.BLoggedOn(); }
        catch { return false; }
    }

    public static ulong GetLocalSteamId()
    {
        try { return IsSteamAvailable() ? SteamUser.GetSteamID().m_SteamID : 0UL; }
        catch { return 0UL; }
    }

    public static string GetLocalSteamName()
    {
        try { return IsSteamAvailable() ? SteamFriends.GetPersonaName() : "Diver"; }
        catch { return "Diver"; }
    }

    public void EnsureCallbacksRegistered()
    {
        if (_callbacksRegistered || !IsSteamAvailable()) return;
        try
        {
            SteamNetworkingUtils.InitRelayNetworkAccess();
            _cbLobbyCreated = Callback<LobbyCreated_t>.Create(OnLobbyCreated);
            _cbLobbyEntered = Callback<LobbyEnter_t>.Create(OnLobbyEntered);
            _cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _cbJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
            _cbSessionRequest = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            _callbacksRegistered = true;
            _log.LogInfo("[SteamTransport] SteamMatchmaking + SteamNetworkingMessages callbacks registered.");
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SteamTransport] Callback init failed: {ex.Message}");
        }
    }

    public void StartHost(int maxPlayers) => StartHostLobby(maxPlayers, ELobbyType.k_ELobbyTypeFriendsOnly);

    public void StartHostLobby(int maxPlayers, ELobbyType lobbyType)
    {
        Stop();
        EnsureCallbacksRegistered();
        if (!IsSteamAvailable())
        {
            _log.LogError("[SteamTransport] Steam is not running.");
            return;
        }
        _isServer = true;
        _running = true;
        _nextPeerId = 2;
        _hostSteamId = SteamUser.GetSteamID();
        int clamped = Math.Clamp(maxPlayers, 2, ProtocolConstants.HardMaxPlayers);
        SteamMatchmaking.CreateLobby(lobbyType, clamped);
    }

    public void StartClient(string lobbyIdText, int unusedPort = 0)
    {
        Stop();
        EnsureCallbacksRegistered();
        if (!IsSteamAvailable())
        {
            _log.LogError("[SteamTransport] Steam is not running.");
            return;
        }
        if (!ulong.TryParse(lobbyIdText.Trim(), out var rawId) || rawId == 0)
        {
            _log.LogError($"[SteamTransport] Invalid Steam Lobby ID: {lobbyIdText}");
            return;
        }
        _isServer = false;
        _running = true;
        SteamMatchmaking.JoinLobby(new CSteamID(rawId));
    }

    public void OpenSteamInviteOverlay()
    {
        if (_currentLobby.IsValid() && IsSteamAvailable())
            SteamFriends.ActivateGameOverlayInviteDialog(_currentLobby);
    }

    private void OnLobbyCreated(LobbyCreated_t data)
    {
        if (!_running || !_isServer) return;
        if (data.m_eResult != EResult.k_EResultOK)
        {
            _log.LogError($"[SteamTransport] CreateLobby failed: {data.m_eResult}");
            Stop();
            return;
        }
        _currentLobby = new CSteamID(data.m_ulSteamIDLobby);
        SteamMatchmaking.SetLobbyData(_currentLobby, LobbyTagKey, "1");
        SteamMatchmaking.SetLobbyData(_currentLobby, LobbyHostNameKey, GetLocalSteamName());
        SteamMatchmaking.SetLobbyData(_currentLobby, LobbyMaxPlayersKey, ProtocolConstants.DefaultMaxPlayers.ToString());
        _log.LogInfo($"[SteamTransport] Steam Lobby created: {_currentLobby.m_SteamID}");
        LobbyCreated?.Invoke(_currentLobby);
    }

    private void OnLobbyEntered(LobbyEnter_t data)
    {
        if (!_running) return;
        _currentLobby = new CSteamID(data.m_ulSteamIDLobby);
        if (_isServer) return;

        _hostSteamId = SteamMatchmaking.GetLobbyOwner(_currentLobby);
        if (!_hostSteamId.IsValid())
        {
            _log.LogError("[SteamTransport] Joined lobby has invalid owner.");
            Stop();
            return;
        }
        _peerToSteam[PeerId.Host] = _hostSteamId;
        _steamToPeer[_hostSteamId.m_SteamID] = PeerId.Host;
        _events.Enqueue(new TransportEvent(TransportEventType.PeerConnected, PeerId.Host));
        _log.LogInfo($"[SteamTransport] Joined Steam Lobby {_currentLobby.m_SteamID}, host={_hostSteamId.m_SteamID}");
        LobbyJoined?.Invoke(_currentLobby);
    }

    private void OnLobbyChatUpdate(LobbyChatUpdate_t data)
    {
        if (!_running || data.m_ulSteamIDLobby != _currentLobby.m_SteamID) return;
        var user = new CSteamID(data.m_ulSteamIDUserChanged);
        var flags = (EChatMemberStateChange)data.m_rgfChatMemberStateChange;

        if ((flags & (EChatMemberStateChange.k_EChatMemberStateChangeLeft |
                      EChatMemberStateChange.k_EChatMemberStateChangeDisconnected |
                      EChatMemberStateChange.k_EChatMemberStateChangeKicked |
                      EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0)
        {
            if (_steamToPeer.TryGetValue(user.m_SteamID, out var pid))
            {
                RemoveSteamPeer(pid, "Left Steam lobby");
            }
        }
    }

    private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t data)
    {
        _log.LogInfo($"[SteamTransport] Steam Overlay join requested for lobby {data.m_steamIDLobby.m_SteamID}");
        OverlayJoinRequested?.Invoke(data.m_steamIDLobby);
    }

    private void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t req)
    {
        if (!_running) return;
        var remote = req.m_identityRemote.GetSteamID();
        // Accept peers who are in our current lobby
        if (_currentLobby.IsValid() && IsInCurrentLobby(remote))
        {
            SteamNetworkingMessages.AcceptSessionWithUser(ref req.m_identityRemote);
            if (_isServer && !_steamToPeer.ContainsKey(remote.m_SteamID))
            {
                var pid = new PeerId(_nextPeerId++);
                _peerToSteam[pid] = remote;
                _steamToPeer[remote.m_SteamID] = pid;
                _events.Enqueue(new TransportEvent(TransportEventType.PeerConnected, pid));
            }
        }
    }

    private bool IsInCurrentLobby(CSteamID steamId)
    {
        if (!_currentLobby.IsValid()) return false;
        int count = SteamMatchmaking.GetNumLobbyMembers(_currentLobby);
        for (int i = 0; i < count; i++)
        {
            if (SteamMatchmaking.GetLobbyMemberByIndex(_currentLobby, i) == steamId)
                return true;
        }
        return false;
    }

    public void Poll(double nowSeconds)
    {
        if (!_running || !IsSteamAvailable()) return;
        int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(ChannelNumber, _msgBuffer, _msgBuffer.Length);
        for (int i = 0; i < count; i++)
        {
            var ptr = _msgBuffer[i];
            if (ptr == IntPtr.Zero) continue;
            try
            {
                var msg = Marshal.PtrToStructure<SteamNetworkingMessage_t>(ptr);
                var senderSteam = msg.m_identityPeer.GetSteamID();
                if (!_steamToPeer.TryGetValue(senderSteam.m_SteamID, out var pid))
                {
                    if (_isServer && IsInCurrentLobby(senderSteam))
                    {
                        pid = new PeerId(_nextPeerId++);
                        _peerToSteam[pid] = senderSteam;
                        _steamToPeer[senderSteam.m_SteamID] = pid;
                        _events.Enqueue(new TransportEvent(TransportEventType.PeerConnected, pid));
                    }
                    else continue;
                }
                if (msg.m_cbSize > 0 && msg.m_pData != IntPtr.Zero)
                {
                    var payload = new byte[msg.m_cbSize];
                    Marshal.Copy(msg.m_pData, payload, 0, msg.m_cbSize);
                    _events.Enqueue(new TransportEvent(TransportEventType.DataReceived, pid, payload));
                }
            }
            finally
            {
                SteamNetworkingMessage_t.Release(ptr);
            }
        }
    }

    public void Send(PeerId peer, byte[] payload, DeliveryChannel channel)
    {
        if (!_running || !IsSteamAvailable() || !_peerToSteam.TryGetValue(peer, out var remote)) return;
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID(remote);
        int flags = channel == DeliveryChannel.ReliableOrdered
            ? Constants.k_nSteamNetworkingSend_Reliable
            : Constants.k_nSteamNetworkingSend_UnreliableNoNagle;

        var pinned = GCHandle.Alloc(payload, GCHandleType.Pinned);
        try
        {
            SteamNetworkingMessages.SendMessageToUser(ref identity, pinned.AddrOfPinnedObject(), (uint)payload.Length, flags, ChannelNumber);
        }
        finally
        {
            pinned.Free();
        }
    }

    public void DisconnectPeer(PeerId peer, string reason) => RemoveSteamPeer(peer, reason);

    private void RemoveSteamPeer(PeerId peer, string reason)
    {
        if (_peerToSteam.Remove(peer, out var steam))
        {
            _steamToPeer.Remove(steam.m_SteamID);
            if (IsSteamAvailable())
            {
                var id = new SteamNetworkingIdentity();
                id.SetSteamID(steam);
                SteamNetworkingMessages.CloseSessionWithUser(ref id);
            }
            _events.Enqueue(new TransportEvent(TransportEventType.PeerDisconnected, peer, null, reason));
        }
    }

    public bool TryDequeueEvent(out TransportEvent evt)
    {
        if (_events.Count > 0) { evt = _events.Dequeue(); return true; }
        evt = default;
        return false;
    }

    public void Stop()
    {
        if (_currentLobby.IsValid() && IsSteamAvailable())
        {
            try { SteamMatchmaking.LeaveLobby(_currentLobby); } catch { }
        }
        foreach (var steam in _peerToSteam.Values)
        {
            if (!IsSteamAvailable()) break;
            try
            {
                var id = new SteamNetworkingIdentity();
                id.SetSteamID(steam);
                SteamNetworkingMessages.CloseSessionWithUser(ref id);
            }
            catch { }
        }
        _peerToSteam.Clear();
        _steamToPeer.Clear();
        _events.Clear();
        _currentLobby = CSteamID.Nil;
        _hostSteamId = CSteamID.Nil;
        _running = false;
    }

    public void Dispose()
    {
        Stop();
        _cbLobbyCreated?.Dispose();
        _cbLobbyEntered?.Dispose();
        _cbLobbyChatUpdate?.Dispose();
        _cbJoinRequested?.Dispose();
        _cbSessionRequest?.Dispose();
    }
}
