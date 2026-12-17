using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Plugin.Sync;
using CoopDivers.Plugin.Transport;
using CoopDivers.Plugin.UI;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Bootstrap;

public sealed class CoopRuntimeBehaviour : MonoBehaviour
{
    public static CoopRuntimeBehaviour? Instance { get; private set; }

    private ManualLogSource _log = null!;
    private ITransport _activeTransport = null!;
    private SteamNetworkingTransport? _steamTransport;
    private LiveTestBridge? _testBridge;
    private LobbyMenuUI _ui = null!;
    private double _startTime;

    public HarmonyPatchRegistry PatchRegistry { get; private set; } = null!;
    public CoopSession Session { get; private set; } = null!;
    public TimePauseController TimePause { get; private set; } = null!;
    public SceneSyncController SceneSync { get; private set; } = null!;
    public DiverSyncController DiverSync { get; private set; } = null!;
    public WorldSyncController WorldSync { get; private set; } = null!;
    public FishSyncController FishSync { get; private set; } = null!;
    public BossSyncController BossSync { get; private set; } = null!;
    public SushiBarSyncController SushiSync { get; private set; } = null!;
    public HubAndSaveSyncController HubAndSaveSync { get; private set; } = null!;
    public StorySyncController StorySync { get; private set; } = null!;

    public string DefaultPlayerName { get; private set; } = "Diver";
    public string LastStatus { get; private set; } = "Offline";

    public void Initialize(ManualLogSource log, HarmonyPatchRegistry patchRegistry, string configuredPlayerName)
    {
        Instance = this;
        _log = log;
        PatchRegistry = patchRegistry;
        _startTime = Time.unscaledTimeAsDouble;

        DefaultPlayerName = !string.IsNullOrWhiteSpace(configuredPlayerName)
            ? PacketFraming.NormalizeName(configuredPlayerName)
            : PacketFraming.NormalizeName(SteamNetworkingTransport.GetLocalSteamName());

        TimePause = new TimePauseController();
        SceneSync = new SceneSyncController(log);
        DiverSync = new DiverSyncController(log);
        WorldSync = new WorldSyncController(log);
        FishSync = new FishSyncController(log);
        BossSync = new BossSyncController(log);
        SushiSync = new SushiBarSyncController(log);
        HubAndSaveSync = new HubAndSaveSyncController(log);
        StorySync = new StorySyncController(log);

        // Register dynamic concrete SABossBase Harmony patches on Mono
        BossSync.RegisterDynamicSaBossPatches(patchRegistry);

        _steamTransport = new SteamNetworkingTransport(log);
        _steamTransport.OverlayJoinRequested += lobbyId => JoinSteamLobby(lobbyId.m_SteamID.ToString(), DefaultPlayerName);

        SwitchTransport(new UdpMultiPeerTransport());
        _ui = new LobbyMenuUI(this);

        _testBridge = new LiveTestBridge(log, HandleTestBridgeRequest);
        _testBridge.TryStart();
    }

    private void SwitchTransport(ITransport transport)
    {
        Session?.Dispose();
        _activeTransport = transport;
        Session = new CoopSession(transport);
        Session.StatusChanged += s => { LastStatus = s; _log.LogInfo($"[Session] {s}"); };
        Session.PacketReceived += DispatchPacket;
        Session.PeerJoined += OnPeerJoined;
        Session.PeerLeft += OnPeerLeft;

        TimePause.Bind(Session);
        SceneSync.Bind(Session);
        DiverSync.Bind(Session);
        WorldSync.Bind(Session);
        FishSync.Bind(Session);
        BossSync.Bind(Session);
        SushiSync.Bind(Session);
        HubAndSaveSync.Bind(Session);
        StorySync.Bind(Session);
    }

    public void HostSteamLobby(string playerName, ELobbyType lobbyType)
    {
        if (_steamTransport == null) return;
        SwitchTransport(_steamTransport);
        var scene = SceneManager.GetActiveScene().name ?? "DR_Title";
        Session.StartHost(Session.Settings.MaxPlayers, playerName, SteamNetworkingTransport.GetLocalSteamId(), scene);
        _steamTransport.StartHostLobby(Session.Settings.MaxPlayers, lobbyType);
    }

    public void JoinSteamLobby(string lobbyId, string playerName)
    {
        if (_steamTransport == null) return;
        SwitchTransport(_steamTransport);
        Session.StartClient(lobbyId, 0, playerName, SteamNetworkingTransport.GetLocalSteamId());
    }

    public void HostUdp(int port, string playerName)
    {
        SwitchTransport(new UdpMultiPeerTransport());
        var scene = SceneManager.GetActiveScene().name ?? "DR_Title";
        Session.StartHost(port, playerName, SteamNetworkingTransport.GetLocalSteamId(), scene);
    }

    public void JoinUdp(string ip, int port, string playerName)
    {
        SwitchTransport(new UdpMultiPeerTransport());
        Session.StartClient(ip, port, playerName, SteamNetworkingTransport.GetLocalSteamId());
    }

    public void DisconnectSession(string reason) => Session.Stop(reason);

    public void SyncHostSaveToAllClients()
    {
        if (Session.Role != SessionRole.Host) return;
        foreach (var peer in Session.Peers.Keys)
            if (peer != PeerId.Host)
                HubAndSaveSync.SendHostSaveBundleToPeer(peer);
    }

    private void OnPeerJoined(PeerInfo info)
    {
        _log.LogInfo($"[Coop] Player joined: {info.Name} ({info.PeerId})");
    }

    private void OnPeerLeft(PeerId peer, string reason)
    {
        _log.LogInfo($"[Coop] Player left: {peer} ({reason})");
        SceneSync.OnPeerLeft(peer);
        DiverSync.OnPeerLeft(peer);
        WorldSync.OnPeerLeft(peer);
        FishSync.OnPeerLeft(peer);
        SushiSync.OnPeerLeft(peer);
    }

    private void DispatchPacket(PeerId from, INetPacket pkt)
    {
        switch (pkt)
        {
            case TimeScaleSyncPacket ts:
                TimePause.HandlePacket(ts);
                break;
            case SceneTransitionPacket or SceneLoadedPacket or MapRoadmapPacket or AdditiveLayersPacket:
                SceneSync.HandlePacket(from, pkt);
                break;
            case DiverTransformPacket or DiverVitalsPacket or DiverWeaponActionPacket or DiverHarpoonEventPacket or DiverReviveEventPacket or DiverLootEventPacket:
                DiverSync.HandlePacket(from, pkt);
                break;
            case WorldInteractionRequestPacket or WorldInteractionResultPacket or WorldObjectStatePacket:
                WorldSync.HandlePacket(from, pkt);
                break;
            case FishSnapshotBatchPacket or FishDamageRequestPacket or FishLifecyclePacket:
                FishSync.HandlePacket(from, pkt);
                break;
            case BossSnapshotPacket or BossDamageRequestPacket or BossEventPacket:
                BossSync.HandlePacket(from, pkt);
                break;
            case SushiShiftStatePacket or SushiCustomerBatchPacket or SushiOrderQueuePacket or SushiActionRequestPacket or SushiActionResultPacket:
                SushiSync.HandlePacket(from, pkt);
                break;
            case SaveChunkPacket or SaveAckPacket or EconomyDeltaPacket or IngredientsDeltaPacket:
                HubAndSaveSync.HandlePacket(from, pkt);
                break;
            case StoryEventPacket or DialogueSyncPacket or DialogueChoicePacket or MissionSyncPacket or TimelineSyncPacket or DayStateSyncPacket:
                StorySync.HandlePacket(from, pkt);
                break;
        }
    }

    private void Update()
    {
        SilentBackgroundMode.EnforceEveryFrame();
        _testBridge?.PumpMainThread();

        double now = Time.unscaledTimeAsDouble;
        float dt = Time.unscaledDeltaTime;

        _steamTransport?.EnsureCallbacksRegistered();
        Session?.Update(now);
        TimePause?.Tick();
        SceneSync?.Tick(now);
        DiverSync?.Tick(now, dt);
        FishSync?.Tick(now, dt);
        BossSync?.Tick(now, dt);
        SushiSync?.Tick(now);
        _ui?.OnUpdate();
    }

    private void OnGUI() => _ui?.OnGUI();

    private void OnDestroy()
    {
        _testBridge?.Dispose();
        Session?.Dispose();
        _steamTransport?.Dispose();
    }

    private (int Code, string Json) HandleTestBridgeRequest(string path, string query)
    {
        var q = ParseQuery(query);
        switch (path.ToLowerInvariant())
        {
            case "/health":
                var scene = SceneManager.GetActiveScene().name ?? string.Empty;
                return (200,
                    $"{{\"ok\":true,\"version\":\"2.0.0-alpha.1\",\"unity\":\"{LiveTestBridge.EscapeJson(Application.unityVersion)}\"," +
                    $"\"scene\":\"{LiveTestBridge.EscapeJson(scene)}\",\"frame\":{Time.frameCount}," +
                    $"\"uptimeSec\":{(Time.unscaledTimeAsDouble - _startTime).ToString("F2", CultureInfo.InvariantCulture)},\"silent\":{(SilentBackgroundMode.IsActive ? "true" : "false")}," +
                    $"\"steamAvailable\":{(SteamNetworkingTransport.IsSteamAvailable() ? "true" : "false")}," +
                    $"\"patchesBound\":{PatchRegistry.TotalPatchedMethods},\"failedPatchModules\":{PatchRegistry.FailedModules}," +
                    $"\"saBossTypesDiscovered\":{BossSync.DiscoveredSaBossTypes}}}");

            case "/patches":
                var sb = new StringBuilder();
                sb.Append("{\"total\":").Append(PatchRegistry.TotalPatchedMethods)
                  .Append(",\"failed\":").Append(PatchRegistry.FailedModules)
                  .Append(",\"modules\":[");
                for (int i = 0; i < PatchRegistry.Reports.Count; i++)
                {
                    var r = PatchRegistry.Reports[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"name\":\"").Append(LiveTestBridge.EscapeJson(r.ModuleName))
                      .Append("\",\"success\":").Append(r.Success ? "true" : "false")
                      .Append(",\"count\":").Append(r.PatchCount)
                      .Append(",\"error\":\"").Append(LiveTestBridge.EscapeJson(r.Error)).Append("\"}");
                }
                sb.Append("]}");
                return (200, sb.ToString());

            case "/state":
                int boundUdpPort = _activeTransport is UdpMultiPeerTransport u ? u.BoundPort : 0;
                return (200,
                    $"{{\"role\":\"{Session.Role}\",\"connected\":{(Session.IsConnected ? "true" : "false")}," +
                    $"\"peerCount\":{Session.Peers.Count},\"localPeerId\":{Session.LocalPeerId.Value}," +
                    $"\"localName\":\"{LiveTestBridge.EscapeJson(Session.LocalName)}\"," +
                    $"\"udpPort\":{boundUdpPort},\"scene\":\"{LiveTestBridge.EscapeJson(SceneManager.GetActiveScene().name)}\"," +
                    $"\"tx\":{Session.PacketsSent},\"rx\":{Session.PacketsReceived}," +
                    $"\"chatCount\":{Session.ChatHistory.Count}," +
                    $"\"timeScale\":{Time.timeScale.ToString("F2", CultureInfo.InvariantCulture)}}}");

            case "/host":
                int port = q.TryGetValue("port", out var ps) && int.TryParse(ps, out int pv) ? pv : 0;
                string hostName = q.TryGetValue("name", out var hn) ? hn : "TestHost";
                HostUdp(port, hostName);
                int actualPort = _activeTransport is UdpMultiPeerTransport uh ? uh.BoundPort : port;
                return (200, $"{{\"hosting\":true,\"port\":{actualPort}}}");

            case "/join":
                string ip = q.TryGetValue("ip", out var ips) ? ips : "127.0.0.1";
                int jport = q.TryGetValue("port", out var jps) && int.TryParse(jps, out int jv) ? jv : ProtocolConstants.DefaultUdpPort;
                string cname = q.TryGetValue("name", out var cn) ? cn : "TestClient";
                JoinUdp(ip, jport, cname);
                return (200, $"{{\"joining\":true,\"ip\":\"{LiveTestBridge.EscapeJson(ip)}\",\"port\":{jport}}}");

            case "/chat":
                if (q.TryGetValue("text", out var msg)) Session.SendChat(Uri.UnescapeDataString(msg));
                return (200, "{\"sent\":true}");

            case "/sync-save":
                SyncHostSaveToAllClients();
                return (200, $"{{\"status\":\"{LiveTestBridge.EscapeJson(HubAndSaveSync.LastSaveSyncStatus)}\"}}");

            case "/load-scene":
                string targetScene = q.TryGetValue("name", out var sn) ? sn : SceneLoader.k_SceneName_Title;
                bool ok = SceneSync.TryLoadScene(targetScene);
                return (200, $"{{\"requested\":\"{LiveTestBridge.EscapeJson(targetScene)}\",\"ok\":{(ok ? "true" : "false")}}}");

            case "/ready":
                bool val = !q.TryGetValue("value", out var vs) || !string.Equals(vs, "false", StringComparison.OrdinalIgnoreCase);
                Session.SetLocalReady(val);
                return (200, $"{{\"ready\":{(val ? "true" : "false")}}}");

            case "/stop":
                DisconnectSession("Stopped via LiveTestBridge");
                return (200, "{\"stopped\":true}");

            case "/quit":
                DisconnectSession("Quit via LiveTestBridge");
                Application.Quit();
                return (200, "{\"quitting\":true}");

            default:
                return (404, "{\"error\":\"Unknown endpoint\"}");
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return dict;
        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0)
                dict[pair.Substring(0, idx)] = Uri.UnescapeDataString(pair.Substring(idx + 1));
        }
        return dict;
    }
}
