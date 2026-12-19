using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using DR.AI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes scene transitions, 100% deterministic Blue Hole additive roadmap generation
/// (via SceneContext.BuildMapLayerData + BuildMapLayerDataByCheat), split-depth union layer
/// retention, and coordinated Dive entry.
/// </summary>
public sealed class SceneSyncController
{
    public static SceneSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private string _lastReportedScene = string.Empty;
    private double _lastLayerReportTime;
    private bool _applyingRemoteTransition;
    private bool _applyingClientRoadmap;
    private bool _bypassPartyGate;
    private readonly HashSet<ushort> _diveReadyPeers = new();
    private readonly HashSet<ushort> _extractReadyPeers = new();
    private string _tempGateHint = string.Empty;
    private double _tempGateHintUntil;

    public SceneRoadmapLedger Roadmap { get; } = new();
    public string ActiveSceneName => SceneManager.GetActiveScene().name ?? string.Empty;
    public bool IsApplyingRemoteTransition => _applyingRemoteTransition;
    public string ActivePartyGateBanner
    {
        get
        {
            if (Time.unscaledTimeAsDouble < _tempGateHintUntil && !string.IsNullOrEmpty(_tempGateHint))
                return _tempGateHint;
            if (_session == null || !_session.IsConnected || _session.Peers.Count <= 1)
                return string.Empty;
            if (_diveReadyPeers.Count > 0)
            {
                int need = CountPeersOnBoat();
                bool iReady = _diveReadyPeers.Contains(_session.LocalPeerId.Value);
                return iReady
                    ? UI.NativeCoopTheme.L($"Ожидание погружения напарника... ({_diveReadyPeers.Count}/{need})", $"Waiting for teammate to dive... ({_diveReadyPeers.Count}/{need})")
                    : UI.NativeCoopTheme.L($"Напарник готов нырнуть! Нажмите «НЫРНУТЬ» ({_diveReadyPeers.Count}/{need})", $"Teammate ready to dive! Press DIVE ({_diveReadyPeers.Count}/{need})");
            }
            if (_extractReadyPeers.Count > 0)
            {
                int need = CountAliveDiversInDive();
                bool iReady = _extractReadyPeers.Contains(_session.LocalPeerId.Value);
                return iReady
                    ? UI.NativeCoopTheme.L($"Ожидание возврата напарника на лодку... ({_extractReadyPeers.Count}/{need})", $"Waiting for teammate to return to Boat... ({_extractReadyPeers.Count}/{need})")
                    : UI.NativeCoopTheme.L($"Напарник возвращается на лодку — всплывайте! ({_extractReadyPeers.Count}/{need})", $"Teammate returning to Boat — surface/extract! ({_extractReadyPeers.Count}/{need})");
            }
            return string.Empty;
        }
    }

    public SceneSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        _lastReportedScene = string.Empty;
        _diveReadyPeers.Clear();
        _extractReadyPeers.Clear();
        Roadmap.Clear();
    }

    public void OnPeerLeft(PeerId peer)
    {
        Roadmap.RemovePeer(peer);
        _diveReadyPeers.Remove(peer.Value);
        _extractReadyPeers.Remove(peer.Value);
    }

    private void ShowTempGateHint(string msg, double seconds = 3.5)
    {
        _tempGateHint = msg;
        _tempGateHintUntil = Time.unscaledTimeAsDouble + seconds;
    }

    private int CountPeersOnBoat()
    {
        if (_session == null) return 1;
        int n = 0;
        foreach (var p in _session.Peers.Values)
            if (string.IsNullOrEmpty(p.CurrentScene) || p.CurrentScene.StartsWith("DR_Lobby", StringComparison.OrdinalIgnoreCase))
                n++;
        return Math.Max(1, n);
    }

    private int CountAliveDiversInDive()
    {
        if (_session == null) return 1;
        int n = 0;
        var diverLedger = DiverSyncController.Instance?.Ledger;
        foreach (var p in _session.Peers.Values)
        {
            bool inDive = !string.IsNullOrEmpty(p.CurrentScene) && !p.CurrentScene.StartsWith("DR_", StringComparison.OrdinalIgnoreCase);
            if (!inDive) continue;
            if (diverLedger != null && diverLedger.Divers.TryGetValue(p.PeerId, out var st) && st.IsDead) continue;
            n++;
        }
        return Math.Max(1, n);
    }

    public void Tick(double now)
    {
        if (_session == null || !_session.IsConnected) return;

        var current = ActiveSceneName;
        if (!string.IsNullOrEmpty(current) && current != _lastReportedScene)
        {
            _lastReportedScene = current;
            _diveReadyPeers.Clear();
            _extractReadyPeers.Clear();
            _hostRequestedAdditiveLayers.Clear();
            // Clear stale fish/world/dialogue vote caches from the previous scene/dive!
            FishSyncController.Instance?.ResetScene();
            WorldSyncController.Instance?.OnSceneReset();
            StorySyncController.Instance?.OnSceneReset();
            if (_session.Role == SessionRole.Host)
            {
                _session.SetPeerScene(PeerId.Host, current);
                TryBroadcastCurrentBlueHoleRoadmap();
            }
            else if (_session.Role == SessionRole.Client)
            {
                _session.SendTo(PeerId.Host, new SceneLoadedPacket
                {
                    SceneEpoch = _session.SceneEpoch,
                    SceneName = current
                }, DeliveryChannel.ReliableOrdered);
            }
        }

        if (now - _lastLayerReportTime >= 0.5)
        {
            _lastLayerReportTime = now;
            ReportActiveAdditiveLayers();
            if (_session.Role == SessionRole.Host && Singleton<InGameManager>.hasInstance)
                EnsureHostLoadsRemoteDepthLayers();
        }
    }

    private readonly HashSet<int> _hostRequestedAdditiveLayers = new();

    private void EnsureHostLoadsRemoteDepthLayers()
    {
        try
        {
            if (!SingletonNoMono<SceneContext>.hasInstance || DiverSyncController.Instance == null) return;
            var ctx = SingletonNoMono<SceneContext>.Instance;
            var loader = Singleton<GlobalSceneLoader>.hasInstance ? Singleton<GlobalSceneLoader>.Instance.sceneLoader : null;
            if (loader == null) return;

            foreach (var kv in DiverSyncController.Instance.Ledger.Divers)
            {
                if (kv.Key == PeerId.Host || kv.Value.IsDead) continue;
                var candidates = ctx.GetSceneDataCandidateListByPlayerPos(Mathf.RoundToInt(kv.Value.Y));
                if (candidates == null) continue;
                foreach (var layer in candidates)
                {
                    if (layer != null && !layer.IsSceneLoaded && layer.SceneID > 0 && _hostRequestedAdditiveLayers.Add(layer.SceneID))
                    {
                        loader.StartCoroutine(loader.coLoadAdditiveScene(layer.SceneID));
                    }
                }
            }
        }
        catch { }
    }

    private void ReportActiveAdditiveLayers()
    {
        if (_session == null || !_session.IsConnected) return;
        var tids = CollectLoadedSceneTids();
        if (tids.Length == 0) return;

        if (_session.Role == SessionRole.Host)
        {
            Roadmap.UpdatePeerActiveLayers(PeerId.Host, tids);
        }
        else if (_session.Role == SessionRole.Client && _session.LocalPeerId.IsValid)
        {
            _session.SendTo(PeerId.Host, new AdditiveLayersPacket
            {
                SceneEpoch = _session.SceneEpoch,
                PeerId = _session.LocalPeerId.Value,
                ActiveLayerTids = tids
            }, DeliveryChannel.Unreliable);
        }
    }

    private static int[] CollectLoadedSceneTids()
    {
        var list = new List<int>();
        try
        {
            if (!Singleton<DataManager>.hasInstance) return Array.Empty<int>();
            var dm = Singleton<DataManager>.Instance;
            int count = SceneManager.sceneCount;
            for (int i = 0; i < count; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded) continue;
                int tid = dm.GetSceneTID(sc.name);
                if (tid > 0 && !list.Contains(tid)) list.Add(tid);
            }
        }
        catch { }
        return list.ToArray();
    }

    public bool OnClientBeforeBuildMapLayerData(SceneContext ctx)
    {
        if (_applyingClientRoadmap || _session == null || !_session.IsConnected || _session.Role != SessionRole.Client)
            return true;

        if (Roadmap.OrderedLayers.Count == 0)
            return true;

        _applyingClientRoadmap = true;
        try
        {
            ctx.BuildMapLayerDataByCheat(Roadmap.OrderedLayers.GetEnumerator());
            UnityEngine.Random.InitState(Roadmap.FishSpawnSeed);
            _log.LogInfo($"[SceneSync] Built exact Host Blue Hole map ({Roadmap.OrderedLayers.Count} layers, seed={Roadmap.FishSpawnSeed}).");
            return false; // Skip client random generation!
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SceneSync] BuildMapLayerDataByCheat fallback: {ex.Message}");
            return true;
        }
        finally
        {
            _applyingClientRoadmap = false;
        }
    }

    public void OnHostAfterBuildMapLayerData() => TryBroadcastCurrentBlueHoleRoadmap();

    private void TryBroadcastCurrentBlueHoleRoadmap()
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        try
        {
            if (!SingletonNoMono<SceneContext>.hasInstance) return;
            var ctx = SingletonNoMono<SceneContext>.Instance;
            var cached = ctx.GetSelectedMapLayerCached;
            if (cached == null || cached.Count == 0) return;

            var tids = new List<int>();
            foreach (var layer in cached)
            {
                if (layer != null && layer.SceneID > 0)
                    tids.Add(layer.SceneID);
            }
            if (tids.Count == 0) return;

            int seed = (int)(_session.SessionId ^ (_session.SceneEpoch * 2654435761u));
            Roadmap.SetRoadmap(_session.SceneEpoch, tids, seed);
            UnityEngine.Random.InitState(seed);
            _session.BroadcastAll(new MapRoadmapPacket
            {
                SceneEpoch = _session.SceneEpoch,
                LayerSceneTids = tids.ToArray(),
                FishSpawnSeed = seed
            }, DeliveryChannel.ReliableOrdered);
            _log.LogInfo($"[SceneSync] Broadcast Blue Hole roadmap ({tids.Count} layers, seed={seed}).");
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SceneSync] Roadmap broadcast skipped: {ex.Message}");
        }
    }

    public void OnHostInitiatedSceneChange(string sceneName, SceneTransitionType transitionType)
    {
        if (_session == null || _session.Role != SessionRole.Host || !_session.IsConnected || _applyingRemoteTransition)
            return;
        if (string.IsNullOrEmpty(sceneName) || sceneName == SceneLoader.k_SceneName_EmptyScene)
            return;

        // Never broadcast a scene transition to Clients if Host's SceneLoader is still busy transitioning
        // and will silently drop the call (`if (... && !IsChangingScene)` in SceneLoader)!
        var activeLoader = Singleton<GlobalSceneLoader>.hasInstance ? Singleton<GlobalSceneLoader>.Instance.sceneLoader : null;
        if (activeLoader != null && activeLoader.IsChangingScene)
            return;

        if (_session.Settings.AllowSplitHubs && IsPeacefulHubScene(sceneName))
            return;

        // Push Host's live SaveData BEFORE ordering the scene transition so Clients ALWAYS receive
        // initialized NewGame/Continue GameSave (gold, missions, tutorialStep, costumes) before Awake/Start!
        if (sceneName == "DR_Lobby_Entry"
            || ActiveSceneName.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            HubAndSaveSyncController.Instance?.SendHostSaveBundleToAllClients();
        }

        uint epoch = _session.AdvanceSceneEpoch();
        int seed = (int)(_session.SessionId ^ (epoch * 16777619u));
        TryBroadcastCurrentBlueHoleRoadmap();
        _session.BroadcastAll(new SceneTransitionPacket
        {
            SceneEpoch = epoch,
            SceneName = sceneName,
            TransitionType = (int)transitionType,
            RandomSeed = seed
        }, DeliveryChannel.ReliableOrdered);
        _log.LogInfo($"[SceneSync] Host commanding scene transition -> {sceneName} (epoch={epoch})");
    }

    public static bool IsPeacefulHubScene(string sceneName) =>
        sceneName == SceneLoader.k_SceneName_LobbyMain
        || sceneName == SceneLoader.k_SceneName_Farm
        || sceneName == SceneLoader.k_SceneName_FishFarm
        || sceneName == SceneLoader.k_SceneName_SushiBar_Branch;

    public bool TryLoadScene(string sceneName)
    {
        try
        {
            var loader = UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader == null) return false;
            loader.ChangeSceneAsync(sceneName, SceneTransitionType.FadeOutIn);
            return true;
        }
        catch { return false; }
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case SceneLoadedPacket loaded when _session.Role == SessionRole.Host:
                _session.SetPeerScene(from, loaded.SceneName);
                _session.BroadcastLobbyState();
                break;

            case AdditiveLayersPacket layers when _session.Role == SessionRole.Host:
                Roadmap.UpdatePeerActiveLayers(from, layers.ActiveLayerTids);
                break;

            case MapRoadmapPacket rm when _session.Role == SessionRole.Client:
                Roadmap.SetRoadmap(rm.SceneEpoch, rm.LayerSceneTids, rm.FishSpawnSeed);
                UnityEngine.Random.InitState(rm.FishSpawnSeed);
                if (SingletonNoMono<SceneContext>.hasInstance)
                    OnClientBeforeBuildMapLayerData(SingletonNoMono<SceneContext>.Instance);
                break;

            case SceneTransitionPacket tr when _session.Role == SessionRole.Client:
                ApplyClientSceneTransition(tr);
                break;

            case SceneTransitionPacket tr when _session.Role == SessionRole.Host && tr.SceneName.StartsWith("BOSS:", StringComparison.Ordinal):
                // A Client entered a Boss Room -> pull Host & all other divers into that Boss Arena together!
                if (int.TryParse(tr.SceneName.Substring(5), out int bossInt))
                {
                    _session.BroadcastExcept(from, tr, DeliveryChannel.ReliableOrdered);
                    ApplyBossArenaTransition((EnumBossFishType)bossInt, (SceneTransitionType)tr.TransitionType);
                }
                break;
        }
    }

    public bool AllowOrSyncBossSceneEntry(EnumBossFishType bossType, SceneTransitionType transitionType)
    {
        if (_applyingRemoteTransition || _session == null || !_session.IsConnected)
            return true;

        var pkt = new SceneTransitionPacket
        {
            SceneEpoch = _session.Role == SessionRole.Host ? _session.AdvanceSceneEpoch() : _session.SceneEpoch,
            SceneName = $"BOSS:{(int)bossType}",
            TransitionType = (int)transitionType,
            RandomSeed = (int)(_session.SessionId ^ (uint)bossType)
        };

        if (_session.Role == SessionRole.Host)
        {
            HubAndSaveSyncController.Instance?.SendHostSaveBundleToAllClients();
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
            _log.LogInfo($"[SceneSync] Host pulling entire party into Boss Arena: {bossType}");
            return true;
        }

        // Client entered Boss Room -> ask Host to pull the whole party in!
        _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
        _log.LogInfo($"[SceneSync] Client requesting party pull-in to Boss Arena: {bossType}");
        return true;
    }

    private void ApplyBossArenaTransition(EnumBossFishType bossType, SceneTransitionType transitionType)
    {
        try
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader == null) return;
            _applyingRemoteTransition = true;
            Bootstrap.CoopRuntimeBehaviour.Instance?.CloseLobbyModal();
            try { SingletonNoMono<SceneContext>.Instance.InteractionObjectBackup(); } catch { }
            loader.GoToBossScene(bossType, transitionType);
            _log.LogInfo($"[SceneSync] Entered shared Boss Arena: {bossType}");
        }
        catch (Exception ex) { _log.LogWarning($"[SceneSync] Boss Arena transition failed: {ex.Message}"); }
        finally { _applyingRemoteTransition = false; }
    }

    public bool AllowDiveStart(LobbyStartGamePanelUI? panel)
    {
        if (_bypassPartyGate || _applyingRemoteTransition || Bootstrap.SilentBackgroundMode.IsActive
            || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        if (StorySyncController.Instance != null && StorySyncController.Instance.IsAnyDialogueOrScenarioActive())
        {
            ShowTempGateHint(UI.NativeCoopTheme.L("Дождитесь окончания диалога!", "Finish dialogue before diving!"));
            return false;
        }

        int required = CountPeersOnBoat();
        if (required <= 1) return true;

        ushort myId = _session.LocalPeerId.Value;
        _diveReadyPeers.Add(myId);

        if (_session.Role == SessionRole.Host)
        {
            if (_diveReadyPeers.Count >= required)
            {
                _diveReadyPeers.Clear();
                return true;
            }
            _session.BroadcastAll(new StoryEventPacket { Kind = 5, BundleId = $"DIVE:{myId}" }, DeliveryChannel.ReliableOrdered);
            return false;
        }

        // Client confirms ready to dive -> Host launches both together once everyone is ready!
        _session.SendTo(PeerId.Host, new StoryEventPacket { Kind = 5, BundleId = $"DIVE:{myId}" }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public bool AllowOrSyncReturnToLobby(bool isPlayerDead)
    {
        if (_bypassPartyGate || _applyingRemoteTransition || Bootstrap.SilentBackgroundMode.IsActive
            || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
        {
            if (_session != null && _session.Role == SessionRole.Host && _session.IsConnected && !_applyingRemoteTransition)
                OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn);
            return true;
        }

        if (StorySyncController.Instance != null && StorySyncController.Instance.IsAnyDialogueOrScenarioActive())
        {
            ShowTempGateHint(UI.NativeCoopTheme.L("Нельзя вернуться на лодку во время диалога!", "Cannot return to Boat during dialogue!"));
            return false;
        }

        int required = CountAliveDiversInDive();
        ushort myId = _session.LocalPeerId.Value;
        _extractReadyPeers.Add(myId);

        if (_session.Role == SessionRole.Host)
        {
            if (_extractReadyPeers.Count >= required || isPlayerDead && required <= 1)
            {
                _extractReadyPeers.Clear();
                OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn);
                return true;
            }
            _session.BroadcastAll(new StoryEventPacket { Kind = 6, BundleId = $"EXIT:{myId}" }, DeliveryChannel.ReliableOrdered);
            return false;
        }

        // Client NEVER returns to Boat alone while Host is still diving or in dialogue!
        _session.SendTo(PeerId.Host, new StoryEventPacket { Kind = 6, BundleId = $"EXIT:{myId}" }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public void HandlePartyGateEvent(PeerId from, StoryEventPacket ev)
    {
        if (_session == null) return;
        ushort actor = from.Value;
        int colon = ev.BundleId.IndexOf(':');
        if (colon >= 0 && ushort.TryParse(ev.BundleId.Substring(colon + 1), out var parsed))
            actor = parsed;

        if (ev.Kind == 5) // Dive Ready
        {
            _diveReadyPeers.Add(actor);
            if (_session.Role == SessionRole.Host)
            {
                if (_diveReadyPeers.Count >= CountPeersOnBoat())
                {
                    _diveReadyPeers.Clear();
                    var panel = UnityEngine.Object.FindFirstObjectByType<LobbyStartGamePanelUI>();
                    if (panel != null)
                    {
                        _bypassPartyGate = true;
                        try { HarmonyLib.Traverse.Create(panel).Method("StartGame").GetValue(); }
                        finally { _bypassPartyGate = false; }
                    }
                    return;
                }
                _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
            }
        }
        else if (ev.Kind == 6) // Return-to-Boat Ready
        {
            _extractReadyPeers.Add(actor);
            if (_session.Role == SessionRole.Host)
            {
                if (StorySyncController.Instance != null && StorySyncController.Instance.IsAnyDialogueOrScenarioActive())
                {
                    _extractReadyPeers.Remove(actor);
                    return;
                }
                if (_extractReadyPeers.Count >= CountAliveDiversInDive())
                {
                    _extractReadyPeers.Clear();
                    if (Singleton<InGameManager>.hasInstance)
                    {
                        _bypassPartyGate = true;
                        try
                        {
                            OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn);
                            Singleton<InGameManager>.Instance.GoToLobby();
                        }
                        finally { _bypassPartyGate = false; }
                    }
                    return;
                }
                _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
            }
        }
    }

    private void ApplyClientSceneTransition(SceneTransitionPacket tr)
    {
        if (string.IsNullOrEmpty(tr.SceneName) || tr.SceneName == ActiveSceneName)
            return;
        if (tr.SceneName.StartsWith("BOSS:", StringComparison.Ordinal) && int.TryParse(tr.SceneName.Substring(5), out int bossId))
        {
            ApplyBossArenaTransition((EnumBossFishType)bossId, (SceneTransitionType)tr.TransitionType);
            return;
        }
        try
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader == null) return;
            _applyingRemoteTransition = true;
            // Auto-close Co-op lobby window so Client enters gameplay/cutscenes cleanly!
            Bootstrap.CoopRuntimeBehaviour.Instance?.CloseLobbyModal();
            UnityEngine.Random.InitState(tr.RandomSeed);

            // Ensure SOSingletonFacade (autoTalker, dialogueDictionary, etc.) & managers are initialized
            // whenever Client leaves Title or enters LobbyEntry, preventing CostumeManager NRE & missing dialogues!
            bool comingFromTitle = ActiveSceneName.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0;
            if (comingFromTitle || tr.SceneName == "DR_Lobby_Entry")
            {
                try { AccessTools.Method(AccessTools.TypeByName("SOSingletonFacade"), "Init")?.Invoke(null, null); } catch { }
                try { if (SingletonNoMono<DayManager>.hasInstance) SingletonNoMono<DayManager>.Instance.ReloadSaveData(); } catch { }
                try { if (SingletonNoMono<TutorialManager>.hasInstance) SingletonNoMono<TutorialManager>.Instance.RefreshTutorialHandler(); } catch { }
                try { if (Singleton<MissionManager>.hasInstance) Singleton<MissionManager>.Instance.RefreshMissionsByZone(ZoneType.Bluehole, isSkipRefresh: false); } catch { }
            }

            bool isBlueHoleLevel = !tr.SceneName.StartsWith("DR_", StringComparison.OrdinalIgnoreCase);
            if (isBlueHoleLevel)
            {
                if (SingletonNoMono<SceneContext>.hasInstance && Roadmap.OrderedLayers.Count > 0)
                {
                    var ctx = SingletonNoMono<SceneContext>.Instance;
                    ctx.Clear();
                    ctx.ClearAllCache();
                    OnClientBeforeBuildMapLayerData(ctx);
                    if (Singleton<ResourceManager>.hasInstance && ctx.GetSelectedMapLayerCached != null)
                    {
                        foreach (var item in ctx.GetSelectedMapLayerCached)
                            if (item != null && !string.IsNullOrEmpty(item.SceneName))
                                Singleton<ResourceManager>.Instance.LoadInGameAddressable(item.SceneName + "_Terrain");
                    }
                }
                loader.GoToLevelScene(tr.SceneName, (SceneTransitionType)tr.TransitionType);
            }
            else if (tr.SceneName == "DR_Lobby_Entry")
            {
                LobbyEntry.EnterLobbyTransition = (SceneTransitionType)tr.TransitionType;
                loader.GoToLobbyEntry((SceneTransitionType)tr.TransitionType, initLoading: true);
            }
            else if (tr.SceneName == SceneLoader.k_SceneName_SushiBar && Singleton<InGameManager>.hasInstance)
            {
                SingletonNoMono<SceneContext>.Instance.PreviousSceneType = SceneType.none;
                SingletonNoMono<SceneContext>.Instance.SceneType = SceneType.zone_sushi;
                loader.ChangeSceneAsync(tr.SceneName, (SceneTransitionType)tr.TransitionType, throughEmptyScene: true);
            }
            else
            {
                loader.ChangeSceneAsync(tr.SceneName, (SceneTransitionType)tr.TransitionType, initLoading: comingFromTitle);
            }
            _log.LogInfo($"[SceneSync] Client transitioning to {tr.SceneName} (epoch={tr.SceneEpoch})");
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SceneSync] Client transition failed: {ex.Message}");
        }
        finally
        {
            _applyingRemoteTransition = false;
        }
    }

    public bool ShouldBlockUnload(int sceneTid)
    {
        if (_session == null || !_session.IsConnected) return false;
        return Roadmap.IsLayerRequiredByAnyPeer(sceneTid, neighborPadding: 1);
    }
}

[HarmonyPatch(typeof(SceneContext), nameof(SceneContext.IsUnloadable))]
internal static class SceneContextUnloadablePatch
{
    private static void Postfix(int sceneId, ref bool __result)
    {
        if (!__result) return;
        var ctrl = SceneSyncController.Instance;
        if (ctrl != null && ctrl.ShouldBlockUnload(sceneId))
            __result = false;
    }
}

[HarmonyPatch(typeof(SceneContext), nameof(SceneContext.BuildMapLayerData))]
internal static class SceneContextBuildMapPatch
{
    private static bool Prefix(SceneContext __instance) =>
        SceneSyncController.Instance?.OnClientBeforeBuildMapLayerData(__instance) ?? true;

    private static void Postfix() =>
        SceneSyncController.Instance?.OnHostAfterBuildMapLayerData();
}

[HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.ChangeSceneAsync))]
internal static class SceneLoaderChangeScenePatch
{
    private static void Prefix(string sceneName, SceneTransitionType sceneTranstionType) =>
        SceneSyncController.Instance?.OnHostInitiatedSceneChange(sceneName, sceneTranstionType);
}

[HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.GoToLevelScene), new[] { typeof(string), typeof(SceneTransitionType) })]
internal static class SceneLoaderGoToLevelPatch
{
    private static void Prefix(string sceneName, SceneTransitionType transtionType) =>
        SceneSyncController.Instance?.OnHostInitiatedSceneChange(sceneName, transtionType);
}

[HarmonyPatch(typeof(LobbyStartGamePanelUI), "StartGame")]
internal static class LobbyDiveStartGuardPatch
{
    private static bool Prefix(LobbyStartGamePanelUI __instance) =>
        SceneSyncController.Instance?.AllowDiveStart(__instance) ?? true;
}

[HarmonyPatch(typeof(InGameManager), nameof(InGameManager.GoToLobby))]
internal static class InGameGoToLobbySyncPatch
{
    private static bool Prefix(bool isPlayerDead) =>
        SceneSyncController.Instance?.AllowOrSyncReturnToLobby(isPlayerDead) ?? true;
}

[HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.GoToBossScene))]
internal static class SceneLoaderGoToBossPatch
{
    private static bool Prefix(EnumBossFishType bossType, SceneTransitionType transtionType) =>
        SceneSyncController.Instance?.AllowOrSyncBossSceneEntry(bossType, transtionType) ?? true;
}
