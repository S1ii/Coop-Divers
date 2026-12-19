using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    public ProgressionSyncController ProgressionSync { get; private set; } = null!;
    public MinigameSyncController MinigameSync { get; private set; } = null!;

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
        ProgressionSync = new ProgressionSyncController(log);
        MinigameSync = new MinigameSyncController(log);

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
        ProgressionSync.Bind(Session);
        MinigameSync.Bind(Session);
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

    public void CloseLobbyModal()
    {
        if (_ui != null) _ui.IsVisible = false;
    }

    public bool IsLobbyModalOpen => _ui != null && _ui.IsVisible;

    public bool IsOnTitleScene()
    {
        var sc = SceneManager.GetActiveScene().name ?? string.Empty;
        return sc.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public bool CanContinueTitleSave()
    {
        try
        {
            return Singleton<DR.Save.SaveSystem>.hasInstance
                && Singleton<DR.Save.SaveSystem>.Instance.GameDataManager != null
                && Singleton<DR.Save.SaveSystem>.Instance.GameDataManager.HasPrevData;
        }
        catch { return false; }
    }

    public void StartCoopContinue()
    {
        if (Session.Role != SessionRole.Host) return;
        CloseLobbyModal();
        try
        {
            var tm = UnityEngine.Object.FindFirstObjectByType<DR.Title.TitleManager>();
            if (tm != null)
            {
                tm.OnContinueGame();
                _log.LogInfo("[Coop] Host started co-op game (Continue) directly from Co-op Lobby.");
            }
        }
        catch (Exception ex) { _log.LogWarning($"[Coop] StartCoopContinue failed: {ex.Message}"); }
    }

    public void StartCoopNewGame()
    {
        if (Session.Role != SessionRole.Host) return;
        CloseLobbyModal();
        try
        {
            var tm = UnityEngine.Object.FindFirstObjectByType<DR.Title.TitleManager>();
            if (tm != null)
            {
                var m = HarmonyLib.AccessTools.Method(typeof(DR.Title.TitleManager), "OnNewGame")
                    ?? HarmonyLib.AccessTools.Method(typeof(DR.Title.TitleManager), "NewGame");
                m?.Invoke(tm, null);
                _log.LogInfo("[Coop] Host started co-op game (New Game) directly from Co-op Lobby.");
            }
        }
        catch (Exception ex) { _log.LogWarning($"[Coop] StartCoopNewGame failed: {ex.Message}"); }
    }

    public void OpenCoopLoadSave()
    {
        if (Session.Role != SessionRole.Host) return;
        CloseLobbyModal();
        try
        {
            var tm = UnityEngine.Object.FindFirstObjectByType<DR.Title.TitleManager>();
            if (tm != null)
            {
                tm.OnLoadGame();
                _log.LogInfo("[Coop] Host opened Load Save popup directly from Co-op Lobby.");
            }
        }
        catch (Exception ex) { _log.LogWarning($"[Coop] OpenCoopLoadSave failed: {ex.Message}"); }
    }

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
        // Drop-in / Reconnect state sync
        if (Session.Role == SessionRole.Host)
        {
            Session.SendTo(info.PeerId, new TimeScaleSyncPacket
            {
                Scale = TimePause.AuthoritativeTimeScale,
                GlobalPaused = TimePause.GlobalPaused,
                Reason = "DropInSync"
            }, DeliveryChannel.ReliableOrdered);

            if (SingletonNoMono<DayManager>.hasInstance)
            {
                Session.SendTo(info.PeerId, new DayStateSyncPacket
                {
                    DayTimeState = (int)SingletonNoMono<DayManager>.Instance.CurrentTimeState
                }, DeliveryChannel.ReliableOrdered);
            }

            if (SceneSync.Roadmap.OrderedLayers.Count > 0)
            {
                var list = new List<int>(SceneSync.Roadmap.OrderedLayers);
                Session.SendTo(info.PeerId, new MapRoadmapPacket
                {
                    SceneEpoch = Session.SceneEpoch,
                    LayerSceneTids = list.ToArray(),
                    FishSpawnSeed = SceneSync.Roadmap.FishSpawnSeed
                }, DeliveryChannel.ReliableOrdered);
            }

            // If Host is already inside an active gameplay scene, auto-sync save + pull Client into the scene!
            var curScene = SceneManager.GetActiveScene().name ?? string.Empty;
            if (!string.IsNullOrEmpty(curScene) &&
                curScene.IndexOf("Title", StringComparison.OrdinalIgnoreCase) < 0 &&
                curScene != "DR_Start" &&
                curScene != "DR_Logo")
            {
                HubAndSaveSync.SendHostSaveBundleToPeer(info.PeerId);
                Session.SendTo(info.PeerId, new SceneTransitionPacket
                {
                    SceneEpoch = Session.SceneEpoch,
                    SceneName = curScene,
                    TransitionType = (int)SceneTransitionType.FadeOutIn,
                    RandomSeed = SceneSync.Roadmap.FishSpawnSeed
                }, DeliveryChannel.ReliableOrdered);
            }
        }
    }

    private void OnPeerLeft(PeerId peer, string reason)
    {
        _log.LogInfo($"[Coop] Player left: {peer} ({reason})");
        SceneSync.OnPeerLeft(peer);
        DiverSync.OnPeerLeft(peer);
        WorldSync.OnPeerLeft(peer);
        FishSync.OnPeerLeft(peer);
        SushiSync.OnPeerLeft(peer);
        MinigameSync.OnPeerLeft(peer);
        StorySync.OnPeerLeft(peer);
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
            case DiverTransformPacket or DiverVisualPacket or DiverVitalsPacket or DiverWeaponActionPacket or DiverHarpoonEventPacket or DiverReviveEventPacket:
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
            case SushiShiftStatePacket or SushiCustomerBatchPacket or SushiOrderQueuePacket or SushiActionRequestPacket or SushiActionResultPacket or SushiMenuSyncPacket:
                SushiSync.HandlePacket(from, pkt);
                break;
            case SaveChunkPacket or SaveAckPacket or EconomyDeltaPacket or IngredientsDeltaPacket or DiverLootEventPacket:
                HubAndSaveSync.HandlePacket(from, pkt);
                break;
            case StoryEventPacket ev when ev.Kind == 5 || ev.Kind == 6 || ev.Kind == 10:
                SceneSync.HandlePartyGateEvent(from, ev);
                break;
            case StoryEventPacket or DialogueSyncPacket or DialogueChoicePacket or MissionSyncPacket or TimelineSyncPacket or DayStateSyncPacket:
                StorySync.HandlePacket(from, pkt);
                break;
            case MissionProgressPacket or WorldProgressionPacket:
                ProgressionSync.HandlePacket(from, pkt);
                break;
            case MinigameStatePacket:
                MinigameSync.HandlePacket(from, pkt);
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
        HubAndSaveSync?.Tick(now);
        StorySync?.Tick();
        MinigameSync?.Tick(now);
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

            case "/ui":
                if (q.TryGetValue("open", out var openStr))
                    _ui.IsVisible = !string.Equals(openStr, "false", StringComparison.OrdinalIgnoreCase);
                if (q.TryGetValue("tab", out var tabStr) && int.TryParse(tabStr, out int tabIdx))
                    _ui.ActiveTab = tabIdx;
                return (200, $"{{\"visible\":{(_ui.IsVisible ? "true" : "false")},\"tab\":{_ui.ActiveTab}}}");

            case "/continue-game":
                return HandleContinueFromTitle();

            case "/go-dive":
                return HandleEnterBlueHoleDive();

            case "/go-sushibar":
                return HandleEnterSushiBar();

            case "/go-farm":
                return HandleEnterFarm();

            case "/open-sushibar":
                return HandleOpenSushiBarShift();

            case "/skip-cutscene":
                return HandleSkipCutsceneOrEntry();

            case "/player-info":
                var lp = DiverSync.LastLocalPosition;
                var layers = DiverSync.LastCapturedLocalLayers;
                var lsb = new StringBuilder();
                lsb.Append("[");
                for (int i = 0; i < layers.Length; i++)
                {
                    if (i > 0) lsb.Append(',');
                    var l = layers[i];
                    lsb.Append("{\"h\":").Append(l.SpriteHash)
                       .Append(",\"ox\":").Append(l.OffsetX.ToString("F3", CultureInfo.InvariantCulture))
                       .Append(",\"oy\":").Append(l.OffsetY.ToString("F3", CultureInfo.InvariantCulture))
                       .Append(",\"oz\":").Append(l.OffsetZ.ToString("F3", CultureInfo.InvariantCulture))
                       .Append(",\"r\":").Append(l.RotationDeg.ToString("F2", CultureInfo.InvariantCulture))
                       .Append(",\"sx\":").Append(l.ScaleX.ToString("F3", CultureInfo.InvariantCulture))
                       .Append(",\"sy\":").Append(l.ScaleY.ToString("F3", CultureInfo.InvariantCulture))
                       .Append(",\"fx\":").Append(l.FlipX ? "true" : "false")
                       .Append(",\"fy\":").Append(l.FlipY ? "true" : "false")
                       .Append(",\"sl\":").Append(l.SortingLayerId)
                       .Append(",\"so\":").Append(l.SortingOrder).Append('}');
                }
                lsb.Append("]");
                bool saveLoaded = Singleton<DR.Save.SaveSystem>.hasInstance && Singleton<DR.Save.SaveSystem>.Instance.IsLoadFinished;
                float oxy = 0f, maxOxy = 0f;
                bool isDead = false;
                if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
                {
                    var pc = Singleton<InGameManager>.Instance.playerCharacter;
                    isDead = pc.IsRealDead();
                    if (pc.BreathHandler != null && pc.BreathHandler.MaxHP > 1f)
                    {
                        maxOxy = pc.BreathHandler.MaxHP;
                        oxy = pc.BreathHandler.HP;
                    }
                }
                int sushiCustomers = Singleton<SushiBarManager>.hasInstance
                    ? UnityEngine.Object.FindObjectsByType<SushiBar.Customer.SushiBarCustomer>(FindObjectsSortMode.None).Length
                    : 0;
                int gold = -999;
                string tutStep = "";
                bool costumeOk = false;
                try
                {
                    if (Singleton<DR.Save.SaveSystem>.hasInstance && Singleton<DR.Save.SaveSystem>.Instance.GameDataManager?.GameSave?.playerInfo != null)
                    {
                        var pi = Singleton<DR.Save.SaveSystem>.Instance.GameDataManager.GameSave.playerInfo;
                        var rawGold = HarmonyLib.Traverse.Create(pi).Field("m_Gold").GetValue()?.ToString();
                        if (int.TryParse(rawGold, out int parsedGold)) gold = parsedGold;
                        tutStep = pi.tutorialStep.ToString();
                    }
                }
                catch { }
                try
                {
                    if (SingletonNoMono<CostumeManager>.hasInstance)
                    {
                        var st = SingletonNoMono<SceneContext>.hasInstance ? SingletonNoMono<SceneContext>.Instance.SceneType : SceneType.none;
                        costumeOk = !string.IsNullOrEmpty(SingletonNoMono<CostumeManager>.Instance.GetSceneBasedCostumeType(st));
                    }
                }
                catch { costumeOk = false; }
                return (200,
                    $"{{\"scene\":\"{LiveTestBridge.EscapeJson(SceneManager.GetActiveScene().name)}\"," +
                    $"\"hasPlayer\":{(DiverSync.HasLocalPlayer ? "true" : "false")}," +
                    $"\"isSceneLoading\":{(SceneLoader.IsSceneLoading ? "true" : "false")}," +
                    $"\"isSaveLoaded\":{(saveLoaded ? "true" : "false")}," +
                    $"\"isDead\":{(isDead ? "true" : "false")}," +
                    $"\"isDowned\":{(DiverSync.IsLocalDowned ? "true" : "false")}," +
                    $"\"oxygen\":{oxy.ToString("F1", CultureInfo.InvariantCulture)}," +
                    $"\"maxOxygen\":{maxOxy.ToString("F1", CultureInfo.InvariantCulture)}," +
                    $"\"gold\":{gold}," +
                    $"\"tutorialStep\":\"{LiveTestBridge.EscapeJson(tutStep)}\"," +
                    $"\"costumeOk\":{(costumeOk ? "true" : "false")}," +
                    $"\"modalOpen\":{(_ui != null && _ui.IsVisible ? "true" : "false")}," +
                    $"\"x\":{lp.x.ToString("F3", CultureInfo.InvariantCulture)}," +
                    $"\"y\":{lp.y.ToString("F3", CultureInfo.InvariantCulture)}," +
                    $"\"z\":{lp.z.ToString("F3", CultureInfo.InvariantCulture)}," +
                    $"\"activeRemoteAvatars\":{DiverSync.ActiveRemoteAvatars}," +
                    $"\"fishCount\":{FishSync.TrackedFishCount}," +
                    $"\"bossCount\":{BossSync.TrackedBossCount}," +
                    $"\"sushiCustomers\":{sushiCustomers}," +
                    $"\"timeScale\":{Time.timeScale.ToString("F2", CultureInfo.InvariantCulture)}," +
                    $"\"layers\":{lsb}}}");

            case "/screenshot":
                string shotPath = q.TryGetValue("path", out var sp) ? sp : string.Empty;
                if (string.IsNullOrWhiteSpace(shotPath))
                    return (400, "{\"error\":\"Missing path query parameter\"}");
                StartCoroutine(CaptureScreenshotRoutine(shotPath));
                return (200, $"{{\"capturing\":true,\"path\":\"{LiveTestBridge.EscapeJson(shotPath)}\"}}");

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

    private (int Code, string Json) HandleContinueFromTitle()
    {
        try
        {
            if (SceneLoader.IsSceneLoading)
                return (200, "{\"ok\":false,\"reason\":\"SceneLoader.IsSceneLoading\"}");

            if (Singleton<GlobalSceneLoader>.hasInstance && Singleton<GlobalSceneLoader>.Instance.sceneLoader != null)
            {
                if (Singleton<MissionManager>.hasInstance)
                    Singleton<MissionManager>.Instance.RefreshMissionsByZone(ZoneType.Bluehole, isSkipRefresh: false);
                Singleton<GlobalSceneLoader>.Instance.sceneLoader.GoToLobbyEntry(SceneTransitionType.FadeOutIn, initLoading: true);
                return (200, "{\"ok\":true,\"via\":\"GlobalSceneLoader.GoToLobbyEntry\"}");
            }
            var titleMgr = UnityEngine.Object.FindFirstObjectByType<DR.Title.TitleManager>();
            if (titleMgr != null)
            {
                titleMgr.OnContinueGame();
                return (200, "{\"ok\":true,\"via\":\"TitleManager.OnContinueGame\"}");
            }
            return (404, "{\"ok\":false,\"error\":\"Neither GlobalSceneLoader nor TitleManager found\"}");
        }
        catch (Exception ex)
        {
            return (500, $"{{\"ok\":false,\"error\":\"{LiveTestBridge.EscapeJson(ex.Message)}\"}}");
        }
    }

    private (int Code, string Json) HandleEnterBlueHoleDive()
    {
        try
        {
            if (SingletonNoMono<DayManager>.hasInstance &&
                SingletonNoMono<DayManager>.Instance.IsEvening &&
                !SingletonNoMono<DayManager>.Instance.IsNightDivingCountAvailable())
            {
                SingletonNoMono<DayManager>.Instance.SetTimeState(DayTimeState.Morning);
            }

            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader == null) return (404, "{\"ok\":false,\"error\":\"SceneLoader not found\"}");
            if (loader.IsChangingScene) return (200, "{\"ok\":false,\"busy\":true,\"error\":\"SceneLoader.IsChangingScene\"}");

            if (SingletonNoMono<SceneContext>.hasInstance)
            {
                var ctx = SingletonNoMono<SceneContext>.Instance;
                ctx.Clear();
                ctx.ClearAllCache();
                ctx.CurrentSceneName = SceneLoader.k_SceneName_LobbyMain;

                IEnumerator<int>? overrideList = null;
                if (Singleton<LobbyManager>.hasInstance && Singleton<LobbyManager>.Instance.SceneOverrider != null)
                    overrideList = Singleton<LobbyManager>.Instance.SceneOverrider.GetOverrideList();

                if (overrideList != null)
                {
                    ctx.BuildMapLayerDataByCheat(overrideList);
                }
                else
                {
                    try
                    {
                        ctx.BuildMapLayerData();
                    }
                    catch (Exception buildEx)
                    {
                        _log.LogWarning($"[Bridge] BuildMapLayerData fallback ({buildEx.Message}); building chain via DataManager.");
                        var tids = new List<int>();
                        if (Singleton<DataManager>.hasInstance)
                        {
                            var cur = Singleton<DataManager>.Instance.GetScene(SceneLoader.k_SceneName_LobbyMain);
                            var visited = new HashSet<int>();
                            while (cur != null && cur.NextSceneIDList != null && cur.NextSceneIDList.Count > 0)
                            {
                                int nextId = 0;
                                foreach (int cand in cur.NextSceneIDList)
                                {
                                    if (cand > 0 && !visited.Contains(cand))
                                    {
                                        var candScene = Singleton<DataManager>.Instance.GetScene(cand);
                                        if (candScene != null && (candScene.SceneType == 4 || candScene.SceneType == 3))
                                        {
                                            nextId = cand;
                                            break;
                                        }
                                    }
                                }
                                if (nextId <= 0) break;
                                visited.Add(nextId);
                                tids.Add(nextId);
                                cur = Singleton<DataManager>.Instance.GetScene(nextId);
                            }
                        }
                        if (tids.Count > 0)
                            ctx.BuildMapLayerDataByCheat(tids.GetEnumerator());
                    }
                }

                if (Singleton<ResourceManager>.hasInstance && ctx.GetSelectedMapLayerCached != null)
                {
                    foreach (var item in ctx.GetSelectedMapLayerCached)
                    {
                        if (item != null && !string.IsNullOrEmpty(item.SceneName))
                            Singleton<ResourceManager>.Instance.LoadInGameAddressable(item.SceneName + "_Terrain");
                    }
                }
            }

            int firstSceneId = SingletonNoMono<SceneContext>.hasInstance
                ? SingletonNoMono<SceneContext>.Instance.GetFirstSceneId()
                : 0;
            string sceneName = "DR_BlueHole_Depth01_A01";
            if (firstSceneId > 0 && Singleton<DataManager>.hasInstance)
            {
                var scene = Singleton<DataManager>.Instance.GetScene(firstSceneId);
                if (scene != null && !string.IsNullOrEmpty(scene.SceneName))
                    sceneName = scene.SceneName;
            }

            loader.GoToLevelScene(sceneName, SceneTransitionType.IngameMove);
            return (200, $"{{\"ok\":true,\"via\":\"SceneLoader.GoToLevelScene\",\"target\":\"{LiveTestBridge.EscapeJson(sceneName)}\"}}");
        }
        catch (Exception ex)
        {
            _log.LogError($"[Bridge] /go-dive exception: {ex}");
            return (500, $"{{\"ok\":false,\"error\":\"{LiveTestBridge.EscapeJson(ex.ToString())}\"}}");
        }
    }

    private (int Code, string Json) HandleEnterSushiBar()
    {
        try
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader == null) return (404, "{\"ok\":false,\"error\":\"SceneLoader not found\"}");
            if (loader.IsChangingScene) return (200, "{\"ok\":false,\"busy\":true,\"error\":\"SceneLoader.IsChangingScene\"}");
            if (Singleton<InGameManager>.hasInstance)
            {
                // Unload Blue Hole additive layers cleanly via empty scene before entering Sushi Bar
                SingletonNoMono<SceneContext>.Instance.PreviousSceneType = SceneType.none;
                SingletonNoMono<SceneContext>.Instance.SceneType = SceneType.zone_sushi;
                loader.ChangeSceneAsync("DR_SushiBar", SceneTransitionType.FadeOutIn, throughEmptyScene: true);
            }
            else
            {
                loader.GoToSushiBar(SceneTransitionType.FadeOutIn);
            }
            return (200, "{\"ok\":true,\"via\":\"SceneLoader.GoToSushiBar\"}");
        }
        catch (Exception ex)
        {
            _log.LogError($"[Bridge] /go-sushibar exception: {ex}");
            return (500, $"{{\"ok\":false,\"error\":\"{LiveTestBridge.EscapeJson(ex.ToString())}\"}}");
        }
    }

    private (int Code, string Json) HandleEnterFarm()
    {
        try
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader == null) return (404, "{\"ok\":false,\"error\":\"SceneLoader not found\"}");
            if (loader.IsChangingScene) return (200, "{\"ok\":false,\"busy\":true,\"error\":\"SceneLoader.IsChangingScene\"}");
            loader.GoToFarm(SceneTransitionType.FadeOutIn);
            return (200, "{\"ok\":true,\"via\":\"SceneLoader.GoToFarm\"}");
        }
        catch (Exception ex)
        {
            _log.LogError($"[Bridge] /go-farm exception: {ex}");
            return (500, $"{{\"ok\":false,\"error\":\"{LiveTestBridge.EscapeJson(ex.ToString())}\"}}");
        }
    }

    private (int Code, string Json) HandleOpenSushiBarShift()
    {
        try
        {
            if (!Singleton<SushiBarManager>.hasInstance)
                return (404, "{\"ok\":false,\"error\":\"SushiBarManager not active\"}");
            if (SingletonNoMono<DayManager>.hasInstance && !SingletonNoMono<DayManager>.Instance.IsEvening)
                SingletonNoMono<DayManager>.Instance.SetTimeState(DayTimeState.Evening);
            Singleton<SushiBarManager>.Instance.OnEventSushiBarOpened();
            return (200, "{\"ok\":true,\"via\":\"SushiBarManager.OnEventSushiBarOpened\"}");
        }
        catch (Exception ex)
        {
            _log.LogError($"[Bridge] /open-sushibar exception: {ex}");
            return (500, $"{{\"ok\":false,\"error\":\"{LiveTestBridge.EscapeJson(ex.ToString())}\"}}");
        }
    }

    private (int Code, string Json) HandleSkipCutsceneOrEntry()
    {
        try
        {
            if (Singleton<DialogueManager>.hasInstance)
            {
                try { Singleton<DialogueManager>.Instance.ForceFinishDialogue(showHUD: true); } catch { }
                try { Singleton<DialogueManager>.Instance.OnSkip(); } catch { }
            }
            if (Singleton<ScenarioManager>.hasInstance)
            {
                try { Singleton<ScenarioManager>.Instance.ForceStopScenario(); } catch { }
            }
            var cur = SceneManager.GetActiveScene().name ?? string.Empty;
            if (cur == SceneLoader.k_SceneName_Lobby)
            {
                var loader = UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
                loader?.GoToLobbyFromEntry();
            }
            return (200, $"{{\"ok\":true,\"scene\":\"{LiveTestBridge.EscapeJson(cur)}\"}}");
        }
        catch (Exception ex)
        {
            return (500, $"{{\"ok\":false,\"error\":\"{LiveTestBridge.EscapeJson(ex.Message)}\"}}");
        }
    }

    private IEnumerator CaptureScreenshotRoutine(string outPath)
    {
        yield return new WaitForEndOfFrame();
        Texture2D? tex = null;
        try
        {
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            tex = ScreenCapture.CaptureScreenshotAsTexture();
            if (tex == null || tex.width < 16 || tex.height < 16)
            {
                // Fallback: render active cameras into an off-screen RenderTexture
                var rt = new RenderTexture(960, 540, 24);
                var prevRt = RenderTexture.active;
                var cams = Camera.allCameras;
                Array.Sort(cams, (a, b) => a.depth.CompareTo(b.depth));
                foreach (var cam in cams)
                {
                    if (cam == null || !cam.enabled) continue;
                    var prevTarget = cam.targetTexture;
                    cam.targetTexture = rt;
                    cam.Render();
                    cam.targetTexture = prevTarget;
                }
                RenderTexture.active = rt;
                tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                tex.Apply();
                RenderTexture.active = prevRt;
                rt.Release();
                UnityEngine.Object.Destroy(rt);
            }

            var png = ImageConversion.EncodeToPNG(tex);
            var tmp = outPath + ".tmp";
            File.WriteAllBytes(tmp, png);
            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmp, outPath);
            _log.LogInfo($"[Screenshot] Saved {outPath} ({tex.width}x{tex.height}, {png.Length} bytes)");
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[Screenshot] Failed saving {outPath}: {ex.Message}");
        }
        finally
        {
            if (tex != null) UnityEngine.Object.Destroy(tex);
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
