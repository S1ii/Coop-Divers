using System;
using System.Collections.Generic;
using System.Linq;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Transport;

namespace CoopDivers.Core.Session;

public enum SessionRole : byte
{
    Offline = 0,
    Host = 1,
    Client = 2
}

public sealed class PeerInfo
{
    public PeerId PeerId { get; set; }
    public string Name { get; set; } = "Diver";
    public ulong SteamId { get; set; }
    public bool IsHost { get; set; }
    public bool IsReady { get; set; }
    public bool SaveSynced { get; set; }
    public string CurrentScene { get; set; } = string.Empty;
    public ushort PingMs { get; set; }
    public double LastHeardSeconds { get; set; }
    public bool HandshakeComplete { get; set; }
}

public sealed class LobbySettings
{
    public byte MaxPlayers { get; set; } = ProtocolConstants.DefaultMaxPlayers;
    public float BossHpScalePerExtraPlayer { get; set; } = 0.5f;
    public bool AllowSplitHubs { get; set; } = false;
}

public sealed class CoopSession : IDisposable
{
    private readonly ITransport _transport;
    private readonly Dictionary<PeerId, PeerInfo> _peers = new();
    private readonly List<(string Sender, string Text)> _chatHistory = new();
    private double _lastHeartbeatSent;
    private uint _heartbeatSeq;
    private uint _sessionId;
    private double _now;

    public SessionRole Role { get; private set; } = SessionRole.Offline;
    public PeerId LocalPeerId { get; private set; } = PeerId.None;
    public string LocalName { get; private set; } = "Diver";
    public ulong LocalSteamId { get; private set; }
    public bool IsConnected => Role == SessionRole.Host
        ? _transport.IsRunning
        : Role == SessionRole.Client && LocalPeerId.IsValid && _transport.IsRunning;
    public bool GameStarted { get; private set; }
    public uint SceneEpoch { get; private set; }
    public string HostScene { get; private set; } = string.Empty;
    public LobbySettings Settings { get; } = new();
    public ITransport Transport => _transport;
    public IReadOnlyDictionary<PeerId, PeerInfo> Peers => _peers;
    public IReadOnlyList<(string Sender, string Text)> ChatHistory => _chatHistory;
    public uint SessionId => _sessionId;
    public long PacketsSent { get; private set; }
    public long PacketsReceived { get; private set; }

    public event Action<PeerId, INetPacket>? PacketReceived;
    public event Action<PeerInfo>? PeerJoined;
    public event Action<PeerId, string>? PeerLeft;
    public event Action<LobbyStatePacket>? LobbyStateUpdated;
    public event Action<string>? StatusChanged;
    public event Action<ChatMessagePacket>? ChatReceived;
    public event Action<LobbyStartPacket>? GameStartReceived;

    public CoopSession(ITransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public void StartHost(int port, string playerName, ulong steamId = 0, string currentScene = "DR_Title")
    {
        Stop();
        LocalName = PacketFraming.NormalizeName(playerName);
        LocalSteamId = steamId;
        Role = SessionRole.Host;
        LocalPeerId = PeerId.Host;
        HostScene = currentScene;
        GameStarted = false;
        SceneEpoch = 1;
        _sessionId = (uint)(DateTime.UtcNow.Ticks & 0x7FFFFFFF) | 1u;
        _transport.StartHost(port);
        _peers[PeerId.Host] = new PeerInfo
        {
            PeerId = PeerId.Host,
            Name = LocalName,
            SteamId = steamId,
            IsHost = true,
            IsReady = true,
            SaveSynced = true,
            CurrentScene = currentScene,
            HandshakeComplete = true
        };
        StatusChanged?.Invoke($"Hosting on {_transport.EndpointSummary}");
        BroadcastLobbyState();
    }

    public void StartClient(string address, int port, string playerName, ulong steamId = 0)
    {
        Stop();
        LocalName = PacketFraming.NormalizeName(playerName);
        LocalSteamId = steamId;
        Role = SessionRole.Client;
        LocalPeerId = PeerId.None;
        GameStarted = false;
        _transport.StartClient(address, port);
        StatusChanged?.Invoke($"Connecting to {_transport.EndpointSummary}...");
    }

    public void Stop(string reason = "Session closed")
    {
        if (Role != SessionRole.Offline)
        {
            try
            {
                if (Role == SessionRole.Host)
                    BroadcastAll(new DisconnectPacket { Reason = reason }, DeliveryChannel.Unreliable);
                else if (LocalPeerId.IsValid)
                    SendTo(PeerId.Host, new DisconnectPacket { Reason = reason }, DeliveryChannel.Unreliable);
            }
            catch { }
        }
        _transport.Stop();
        _peers.Clear();
        Role = SessionRole.Offline;
        LocalPeerId = PeerId.None;
        GameStarted = false;
        StatusChanged?.Invoke(reason);
    }

    public void Update(double nowSeconds)
    {
        _now = nowSeconds;
        if (Role == SessionRole.Offline) return;

        _transport.Poll(nowSeconds);
        while (_transport.TryDequeueEvent(out var evt))
            HandleTransportEvent(evt, nowSeconds);

        if (Role == SessionRole.Client && LocalPeerId.IsValid && nowSeconds - _lastHeartbeatSent >= ProtocolConstants.HeartbeatIntervalSeconds)
        {
            _lastHeartbeatSent = nowSeconds;
            SendTo(PeerId.Host, new HeartbeatPacket
            {
                Sequence = ++_heartbeatSeq,
                ClientTimeMs = (uint)(nowSeconds * 1000.0)
            }, DeliveryChannel.Unreliable);
        }

        if (Role == SessionRole.Host)
        {
            List<PeerId>? expired = null;
            foreach (var p in _peers.Values)
            {
                if (p.IsHost) continue;
                if (p.LastHeardSeconds <= 0) p.LastHeardSeconds = nowSeconds;
                if (nowSeconds - p.LastHeardSeconds > ProtocolConstants.PeerTimeoutSeconds)
                {
                    expired ??= new List<PeerId>();
                    expired.Add(p.PeerId);
                }
            }
            if (expired != null)
            {
                foreach (var id in expired)
                {
                    _transport.DisconnectPeer(id, "Heartbeat timeout");
                    RemovePeer(id, "Heartbeat timeout");
                }
            }
        }
    }

    private void HandleTransportEvent(TransportEvent evt, double now)
    {
        switch (evt.Type)
        {
            case TransportEventType.PeerConnected:
                if (Role == SessionRole.Client && evt.PeerId == PeerId.Host)
                {
                    SendTo(PeerId.Host, new HelloPacket
                    {
                        PlayerName = LocalName,
                        SteamId = LocalSteamId,
                        GameVersion = "Unity6-Mono"
                    }, DeliveryChannel.ReliableOrdered);
                }
                break;

            case TransportEventType.PeerDisconnected:
                if (Role == SessionRole.Host)
                {
                    RemovePeer(evt.PeerId, evt.Reason);
                }
                else if (Role == SessionRole.Client && evt.PeerId == PeerId.Host)
                {
                    LocalPeerId = PeerId.None;
                    _peers.Clear();
                    PeerLeft?.Invoke(PeerId.Host, evt.Reason);
                    StatusChanged?.Invoke($"Disconnected from host: {evt.Reason}");
                }
                break;

            case TransportEventType.DataReceived:
                if (!PacketFraming.TryDecode(evt.Payload, out _, out var pkt, out _) || pkt == null)
                    return;
                PacketsReceived++;
                if (_peers.TryGetValue(evt.PeerId, out var senderInfo))
                    senderInfo.LastHeardSeconds = now;
                HandlePacket(evt.PeerId, pkt, now);
                break;
        }
    }

    private void HandlePacket(PeerId from, INetPacket pkt, double now)
    {
        switch (pkt)
        {
            case HelloPacket hello when Role == SessionRole.Host:
                HandleHostHello(from, hello, now);
                return;

            case HelloAckPacket ack when Role == SessionRole.Client:
                if (!ack.Accepted)
                {
                    StatusChanged?.Invoke($"Join rejected: {ack.RejectReason}");
                    Stop(ack.RejectReason);
                    return;
                }
                LocalPeerId = new PeerId(ack.AssignedPeerId);
                LocalName = ack.AssignedName;
                _sessionId = ack.SessionId;
                StatusChanged?.Invoke($"Connected as {LocalName} ({LocalPeerId})");
                return;

            case DisconnectPacket disc:
                if (Role == SessionRole.Host)
                    RemovePeer(from, disc.Reason);
                else
                {
                    LocalPeerId = PeerId.None;
                    _peers.Clear();
                    PeerLeft?.Invoke(PeerId.Host, disc.Reason);
                    StatusChanged?.Invoke($"Host closed session: {disc.Reason}");
                }
                return;

            case HeartbeatPacket hb when Role == SessionRole.Host:
                SendTo(from, new HeartbeatAckPacket { Sequence = hb.Sequence, ClientTimeMs = hb.ClientTimeMs }, DeliveryChannel.Unreliable);
                return;

            case HeartbeatAckPacket hba when Role == SessionRole.Client:
                var rtt = (uint)(now * 1000.0) - hba.ClientTimeMs;
                if (_peers.TryGetValue(LocalPeerId, out var me))
                    me.PingMs = (ushort)Math.Min(rtt, 9999);
                return;

            case LobbyReadyPacket ready when Role == SessionRole.Host:
                if (_peers.TryGetValue(from, out var rp))
                {
                    rp.IsReady = ready.IsReady;
                    BroadcastLobbyState();
                }
                return;

            case LobbyStatePacket state when Role == SessionRole.Client:
                ApplyClientLobbyState(state);
                return;

            case LobbyStartPacket start when Role == SessionRole.Client:
                GameStarted = true;
                GameStartReceived?.Invoke(start);
                return;

            case ChatMessagePacket chat:
                if (Role == SessionRole.Host)
                {
                    var name = _peers.TryGetValue(from, out var ci) ? ci.Name : "Diver";
                    var relayed = new ChatMessagePacket { SenderPeerId = from.Value, SenderName = name, Text = chat.Text };
                    RecordChat(relayed);
                    BroadcastAll(relayed, DeliveryChannel.ReliableOrdered);
                }
                else
                {
                    RecordChat(chat);
                }
                return;
        }

        PacketReceived?.Invoke(from, pkt);
    }

    private void HandleHostHello(PeerId from, HelloPacket hello, double now)
    {
        if (_peers.Count >= Settings.MaxPlayers)
        {
            SendTo(from, new HelloAckPacket { Accepted = false, RejectReason = "Lobby is full" }, DeliveryChannel.ReliableOrdered);
            return;
        }

        var uniqueName = MakeUniqueName(hello.PlayerName);
        var info = new PeerInfo
        {
            PeerId = from,
            Name = uniqueName,
            SteamId = hello.SteamId,
            IsHost = false,
            IsReady = false,
            SaveSynced = false,
            CurrentScene = "DR_Title",
            LastHeardSeconds = now,
            HandshakeComplete = true
        };
        _peers[from] = info;

        SendTo(from, new HelloAckPacket
        {
            Accepted = true,
            AssignedPeerId = from.Value,
            AssignedName = uniqueName,
            SessionId = _sessionId
        }, DeliveryChannel.ReliableOrdered);

        PeerJoined?.Invoke(info);
        BroadcastLobbyState();
    }

    private string MakeUniqueName(string requested)
    {
        var baseName = PacketFraming.NormalizeName(requested);
        var existing = new HashSet<string>(_peers.Values.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(baseName)) return baseName;
        for (int i = 2; i <= 16; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!existing.Contains(candidate)) return candidate;
        }
        return $"{baseName}_{_peers.Count + 1}";
    }

    private void RemovePeer(PeerId id, string reason)
    {
        if (_peers.Remove(id))
        {
            PeerLeft?.Invoke(id, reason);
            BroadcastLobbyState();
        }
    }

    private void ApplyClientLobbyState(LobbyStatePacket state)
    {
        _sessionId = state.SessionId;
        Settings.MaxPlayers = state.MaxPlayers;
        Settings.BossHpScalePerExtraPlayer = state.BossHpScalePerExtraPlayer;
        Settings.AllowSplitHubs = state.AllowSplitHubs;
        GameStarted = state.GameStarted;
        HostScene = state.HostScene;

        _peers.Clear();
        foreach (var m in state.Members)
        {
            var pid = new PeerId(m.PeerId);
            _peers[pid] = new PeerInfo
            {
                PeerId = pid,
                Name = m.Name,
                SteamId = m.SteamId,
                IsHost = m.IsHost,
                IsReady = m.IsReady,
                SaveSynced = m.SaveSynced,
                CurrentScene = m.CurrentScene,
                PingMs = m.PingMs,
                HandshakeComplete = true
            };
        }
        LobbyStateUpdated?.Invoke(state);
    }

    public void SetLocalReady(bool ready)
    {
        if (Role == SessionRole.Host && _peers.TryGetValue(PeerId.Host, out var h))
        {
            h.IsReady = ready;
            BroadcastLobbyState();
        }
        else if (Role == SessionRole.Client && LocalPeerId.IsValid)
        {
            SendTo(PeerId.Host, new LobbyReadyPacket { IsReady = ready }, DeliveryChannel.ReliableOrdered);
        }
    }

    public void SetPeerScene(PeerId peer, string sceneName)
    {
        if (Role == SessionRole.Host && _peers.TryGetValue(peer, out var info))
        {
            info.CurrentScene = sceneName;
            if (peer == PeerId.Host) HostScene = sceneName;
            BroadcastLobbyState();
        }
    }

    public void SetPeerSaveSynced(PeerId peer, bool synced)
    {
        if (Role == SessionRole.Host && _peers.TryGetValue(peer, out var info))
        {
            info.SaveSynced = synced;
            BroadcastLobbyState();
        }
    }

    public bool AreAllClientsReady() =>
        _peers.Values.All(p => p.IsHost || p.IsReady);

    public bool StartCoopGame(string initialScene, int saveSlot = 0)
    {
        if (Role != SessionRole.Host) return false;
        GameStarted = true;
        SceneEpoch++;
        HostScene = initialScene;
        var pkt = new LobbyStartPacket { InitialScene = initialScene, SaveSlot = saveSlot };
        BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        BroadcastLobbyState();
        GameStartReceived?.Invoke(pkt);
        return true;
    }

    public uint AdvanceSceneEpoch()
    {
        SceneEpoch++;
        return SceneEpoch;
    }

    public void SendChat(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var clean = text.Trim();
        if (clean.Length > ProtocolConstants.MaxChatMessageLength)
            clean = clean.Substring(0, ProtocolConstants.MaxChatMessageLength);

        var pkt = new ChatMessagePacket { SenderPeerId = LocalPeerId.Value, SenderName = LocalName, Text = clean };
        if (Role == SessionRole.Host)
        {
            RecordChat(pkt);
            BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        }
        else if (Role == SessionRole.Client && LocalPeerId.IsValid)
        {
            SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
        }
    }

    private void RecordChat(ChatMessagePacket chat)
    {
        _chatHistory.Add((chat.SenderName, chat.Text));
        if (_chatHistory.Count > 64) _chatHistory.RemoveAt(0);
        ChatReceived?.Invoke(chat);
    }

    public LobbyStatePacket BuildLobbyState() => new()
    {
        SessionId = _sessionId,
        MaxPlayers = Settings.MaxPlayers,
        BossHpScalePerExtraPlayer = Settings.BossHpScalePerExtraPlayer,
        AllowSplitHubs = Settings.AllowSplitHubs,
        GameStarted = GameStarted,
        HostScene = HostScene,
        Members = _peers.Values.OrderBy(p => p.PeerId.Value).Select(p => new LobbyMemberEntry
        {
            PeerId = p.PeerId.Value,
            Name = p.Name,
            SteamId = p.SteamId,
            IsHost = p.IsHost,
            IsReady = p.IsReady,
            SaveSynced = p.SaveSynced,
            CurrentScene = p.CurrentScene,
            PingMs = p.PingMs
        }).ToArray()
    };

    public void BroadcastLobbyState()
    {
        if (Role != SessionRole.Host) return;
        var state = BuildLobbyState();
        BroadcastAll(state, DeliveryChannel.ReliableOrdered);
        LobbyStateUpdated?.Invoke(state);
    }

    public void SendTo(PeerId target, INetPacket packet, DeliveryChannel channel)
    {
        if (!_transport.IsRunning || !target.IsValid) return;
        var bytes = PacketFraming.Encode(packet);
        _transport.Send(target, bytes, channel);
        PacketsSent++;
    }

    public void BroadcastAll(INetPacket packet, DeliveryChannel channel)
    {
        if (Role != SessionRole.Host || !_transport.IsRunning) return;
        var bytes = PacketFraming.Encode(packet);
        foreach (var peer in _peers.Keys)
        {
            if (peer == PeerId.Host) continue;
            _transport.Send(peer, bytes, channel);
            PacketsSent++;
        }
    }

    public void BroadcastExcept(PeerId excluded, INetPacket packet, DeliveryChannel channel)
    {
        if (Role != SessionRole.Host || !_transport.IsRunning) return;
        var bytes = PacketFraming.Encode(packet);
        foreach (var peer in _peers.Keys)
        {
            if (peer == PeerId.Host || peer == excluded) continue;
            _transport.Send(peer, bytes, channel);
            PacketsSent++;
        }
    }

    public void Dispose() => Stop("Disposed");
}
