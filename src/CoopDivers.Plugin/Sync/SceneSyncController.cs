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
/// retention, remote depth-layer preloading, and a UNIFIED PARTY TRAVEL READY-CHECK across ALL
/// locations (Blue Hole Dive, Boat Return, Escape Pods/Mirrors, Sushi Bar, Branch, Farm,
/// Fish Farm, Sea People Village, Boss Arenas, etc.) with instant [Y] Accept / [N] Decline!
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
    private string _approvedHostSceneTarget = string.Empty;
    private double _approvedHostSceneUntil;
    private int _inScenarioCutsceneTransition;
    private double _blackFadeStuckSince;
    private readonly HashSet<int> _hostRequestedAdditiveLayers = new();

    // Unified party travel vote state (covers Dive, Boat Return, Sushi Bar, Farm, Fish Farm, Village, Boss Arena, etc.)
    private string _pendingTravelKey = string.Empty;
    private SceneTransitionType _pendingTravelTransition = SceneTransitionType.FadeOutIn;
    private readonly HashSet<ushort> _pendingTravelPeers = new();
    private double _pendingTravelExpiresAt;
    private SceneTransitionPacket? _deferredClientTransition;
    private string _tempGateHint = string.Empty;
    private double _tempGateHintUntil;

    public SceneRoadmapLedger Roadmap { get; } = new();
    public string ActiveSceneName => SceneManager.GetActiveScene().name ?? string.Empty;
    public bool IsApplyingRemoteTransition => _applyingRemoteTransition;

    public string ActivePartyGateBanner
    {
        get
        {
            double now = Time.unscaledTimeAsDouble;
            if (now < _tempGateHintUntil && !string.IsNullOrEmpty(_tempGateHint))
                return _tempGateHint;
            if (_session == null || !_session.IsConnected || _session.Peers.Count <= 1)
                return string.Empty;
            if (!string.IsNullOrEmpty(_pendingTravelKey) && _pendingTravelPeers.Count > 0)
            {
                int need = Math.Max(2, GetRequiredTravelVotes(_pendingTravelKey));
                bool iReady = _pendingTravelPeers.Contains(_session.LocalPeerId.Value);
                string loc = FormatLocationName(_pendingTravelKey);
                if (iReady)
                {
                    return UI.NativeCoopTheme.L(
                        $"Ожидание напарника: {loc} ({_pendingTravelPeers.Count}/{need})  [N — отмена]",
                        $"Waiting for teammate: {loc} ({_pendingTravelPeers.Count}/{need})  [N — cancel]");
                }
                if (_pendingTravelKey == "DIVE")
                {
                    return UI.NativeCoopTheme.L(
                        $"Напарник готов нырнуть — подойдите к краю лодки и нажмите «НЫРНУТЬ» ({_pendingTravelPeers.Count}/{need})",
                        $"Teammate ready to dive — go to boat edge and press DIVE ({_pendingTravelPeers.Count}/{need})");
                }
                if (_pendingTravelKey == SceneLoader.k_SceneName_LobbyMain && Singleton<InGameManager>.hasInstance)
                {
                    return UI.NativeCoopTheme.L(
                        $"Напарник ждёт возврата на лодку — всплывайте / активируйте капсулу ({_pendingTravelPeers.Count}/{need})",
                        $"Teammate returning to Boat — surface or activate pod ({_pendingTravelPeers.Count}/{need})");
                }
                return UI.NativeCoopTheme.L(
                    $"Напарник ждёт у перехода: {loc} — подойдите и активируйте ({_pendingTravelPeers.Count}/{need})",
                    $"Teammate waiting at {loc} — go there and interact ({_pendingTravelPeers.Count}/{need})");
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
        _deferredClientTransition = null;
        ClearTravelVote();
        _hostRequestedAdditiveLayers.Clear();
        Roadmap.Clear();
    }

    public void OnPeerLeft(PeerId peer)
    {
        Roadmap.RemovePeer(peer);
        _pendingTravelPeers.Remove(peer.Value);
        if (_session != null && _session.Role == SessionRole.Host && !string.IsNullOrEmpty(_pendingTravelKey))
        {
            if (_session.Peers.Count <= 1 || _pendingTravelPeers.Count >= GetRequiredTravelVotes(_pendingTravelKey))
            {
                string key = _pendingTravelKey;
                var tr = _pendingTravelTransition;
                ClearTravelVote();
                ExecuteHostTravel(key, tr);
            }
        }
    }

    private void ClearTravelVote()
    {
        _pendingTravelKey = string.Empty;
        _pendingTravelPeers.Clear();
        _pendingTravelExpiresAt = 0;
    }

    private void ShowTempGateHint(string msg, double seconds = 3.5)
    {
        _tempGateHint = msg;
        _tempGateHintUntil = Time.unscaledTimeAsDouble + seconds;
    }

    private int GetRequiredTravelVotes(string targetKey)
    {
        if (_session == null || !_session.IsConnected) return 1;
        if (targetKey == "DR_Lobby" && Singleton<InGameManager>.hasInstance)
            return CountAliveDiversInDive();
        return Math.Max(1, _session.Peers.Count);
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
            ClearTravelVote();
            _hostRequestedAdditiveLayers.Clear();
            // Clear stale fish/world/dialogue vote caches from the previous scene/dive!
            FishSyncController.Instance?.ResetScene();
            WorldSyncController.Instance?.OnSceneReset();
            StorySyncController.Instance?.OnSceneReset();
            if (_session.Role == SessionRole.Host)
            {
                _session.SetPeerScene(PeerId.Host, current);
                _session.BroadcastLobbyState();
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

        // Apply deferred Client scene transition as soon as previous SceneLoader fade finishes (prevents dropped transitions!)
        if (_deferredClientTransition != null && _session.Role == SessionRole.Client)
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader != null && !loader.IsChangingScene)
            {
                var queued = _deferredClientTransition;
                _deferredClientTransition = null;
                ApplyClientSceneTransition(queued);
            }
        }

        // Handle active party travel ready-check timeout and [N] cancel (both players must physically perform the same interaction!)
        if (!string.IsNullOrEmpty(_pendingTravelKey))
        {
            if (now >= _pendingTravelExpiresAt)
            {
                string expiredLoc = FormatLocationName(_pendingTravelKey);
                ClearTravelVote();
                ShowTempGateHint(UI.NativeCoopTheme.L($"Ожидание перехода ({expiredLoc}) истекло.", $"Travel wait ({expiredLoc}) timed out."));
            }
            else if (!Bootstrap.SilentBackgroundMode.IsActive && !(Bootstrap.CoopRuntimeBehaviour.Instance?.IsLobbyModalOpen ?? false))
            {
                if (Input.GetKeyDown(KeyCode.N))
                {
                    CancelPendingTravel(localInitiated: true);
                }
            }
        }

        if (now - _lastLayerReportTime >= 0.5)
        {
            _lastLayerReportTime = now;
            ReportActiveAdditiveLayers();
            if (_session.Role == SessionRole.Host && Singleton<InGameManager>.hasInstance)
                EnsureHostLoadsRemoteDepthLayers();
            RecoverStuckBlackFade(now);
        }
    }

    /// <summary>
    /// Safety recovery: if DialogueManager.dialogueFadeImage remains solid black (>0.9 alpha) for >3.5s
    /// after a scene has already finished loading and no Timeline cutscene is running, fade it back out
    /// so neither Host nor Client can EVER be left staring at a stuck black screen!
    /// </summary>
    private void RecoverStuckBlackFade(double now)
    {
        try
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance ? Singleton<GlobalSceneLoader>.Instance.sceneLoader : null;
            if (loader != null && loader.IsChangingScene)
            {
                _blackFadeStuckSince = 0;
                return;
            }
            if (TimelineManager.Instance != null && TimelineManager.Instance.currentTimeline != null)
            {
                _blackFadeStuckSince = 0;
                return;
            }
            if (!Singleton<DialogueManager>.hasInstance) return;
            var dm = Singleton<DialogueManager>.Instance;
            if (dm != null && dm.dialogueFadeImage != null && dm.dialogueFadeImage.alpha > 0.85f)
            {
                if (_blackFadeStuckSince <= 0)
                    _blackFadeStuckSince = now;
                else if (now - _blackFadeStuckSince >= 3.5)
                {
                    _blackFadeStuckSince = 0;
                    dm.HideFade(0.5f);
                    _log.LogInfo("[SceneSync] Cleared stuck DialogueManager black fade overlay.");
                }
            }
            else
            {
                _blackFadeStuckSince = 0;
            }
        }
        catch { }
    }

    public void EnterScenarioCutsceneTransition() => _inScenarioCutsceneTransition++;
    public void ExitScenarioCutsceneTransition() => _inScenarioCutsceneTransition = Math.Max(0, _inScenarioCutsceneTransition - 1);

    private void CancelPendingTravel(bool localInitiated)
    {
        if (string.IsNullOrEmpty(_pendingTravelKey) || _session == null) return;
        string key = _pendingTravelKey;
        string loc = FormatLocationName(key);
        ClearTravelVote();

        if (localInitiated)
        {
            ushort myId = _session.LocalPeerId.Value;
            var pkt = new StoryEventPacket { Kind = 6, BundleId = $"{key}|{myId}" };
            if (_session.Role == SessionRole.Host)
                _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
            else
                _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
        }
        ShowTempGateHint(UI.NativeCoopTheme.L($"Переход ({loc}) отменён.", $"Travel to {loc} declined."));
    }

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

    /// <summary>
    /// Unified gate for ALL manual location transitions via SceneLoader.ChangeSceneAsync
    /// (Sushi Bar, Branch, Farm, Fish Farm, Sea People Village, Boat, Dredge, etc.).
    /// </summary>
    public bool AllowOrSyncChangeScene(string sceneName, SceneTransitionType transitionType)
    {
        if (_applyingRemoteTransition || _session == null || !_session.IsConnected)
            return true;
        if (string.IsNullOrEmpty(sceneName) || sceneName == SceneLoader.k_SceneName_EmptyScene)
            return true;

        // Title -> Campaign entry, LobbyEntry, Title return, E2E silent runs, or true scripted ScenarioManager cutscene transitions bypass the manual travel gate!
        // Manual player clicks (GoToSushiBar, GoToFarm, GoToFishFarm, GoToLobby, Village doors, etc.) ALWAYS require BOTH players!
        bool isSystemOrTitle = ActiveSceneName.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName == "DR_Lobby_Entry"
            || sceneName == "DR_Title"
            || sceneName == ActiveSceneName;
        bool isScriptedScenarioMove = _inScenarioCutsceneTransition > 0;

        bool isApprovedHostMove = _session.Role == SessionRole.Host
            && !string.IsNullOrEmpty(_approvedHostSceneTarget)
            && string.Equals(_approvedHostSceneTarget, sceneName, StringComparison.Ordinal)
            && Time.unscaledTimeAsDouble < _approvedHostSceneUntil;
        if (isApprovedHostMove)
            _approvedHostSceneTarget = string.Empty;

        if (_bypassPartyGate || isApprovedHostMove || Bootstrap.SilentBackgroundMode.IsActive || _session.Peers.Count <= 1 || isSystemOrTitle || isScriptedScenarioMove)
        {
            if (_session.Role == SessionRole.Host)
                OnHostInitiatedSceneChange(sceneName, transitionType);
            return true;
        }

        // Manual location switch in multiplayer -> require unanimous party confirmation!
        if (RequestOrConfirmTravel(sceneName, transitionType))
        {
            if (_session.Role == SessionRole.Host)
                OnHostInitiatedSceneChange(sceneName, transitionType);
            return true;
        }
        return false;
    }

    public void OnHostInitiatedSceneChange(string sceneName, SceneTransitionType transitionType)
    {
        if (_session == null || _session.Role != SessionRole.Host || !_session.IsConnected || _applyingRemoteTransition)
            return;
        if (string.IsNullOrEmpty(sceneName) || sceneName == SceneLoader.k_SceneName_EmptyScene)
            return;

        // Never broadcast a scene transition to Clients if Host's SceneLoader is still busy transitioning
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

        string targetKey = $"BOSS:{(int)bossType}";
        if (!_bypassPartyGate && !Bootstrap.SilentBackgroundMode.IsActive && _session.Peers.Count > 1)
        {
            if (!RequestOrConfirmTravel(targetKey, transitionType))
                return false;
        }

        var pkt = new SceneTransitionPacket
        {
            SceneEpoch = _session.Role == SessionRole.Host ? _session.AdvanceSceneEpoch() : _session.SceneEpoch,
            SceneName = targetKey,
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

        _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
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

    public bool AllowLobbyMoveScene(string methodName)
    {
        if (_bypassPartyGate || _applyingRemoteTransition || Bootstrap.SilentBackgroundMode.IsActive
            || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        string targetKey = methodName switch
        {
            nameof(LobbyManager.OnMoveScene_SushiBar) => "DR_SushiBar",
            nameof(LobbyManager.OnMoveScene_SushiBarBranch) => "DR_SushiBar_Branch",
            nameof(LobbyManager.OnMoveScene_Farm) => "DR_Farm",
            nameof(LobbyManager.OnMoveScene_FishFarm) => "DR_FishFarm",
            nameof(LobbyManager.OnMoveScene_Dredge) => "DR_Dredge",
            _ => string.Empty
        };
        if (string.IsNullOrEmpty(targetKey))
            return true;

        if (RequestOrConfirmTravel(targetKey, SceneTransitionType.GameTip))
        {
            if (_session.Role == SessionRole.Host)
            {
                _approvedHostSceneTarget = targetKey;
                _approvedHostSceneUntil = Time.unscaledTimeAsDouble + 10.0;
            }
            return true;
        }
        return false;
    }

    public bool AllowDiveStart(LobbyStartGamePanelUI? panel)
    {
        if (_bypassPartyGate || _applyingRemoteTransition || Bootstrap.SilentBackgroundMode.IsActive
            || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        return RequestOrConfirmTravel("DIVE", SceneTransitionType.IngameMove);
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

        if (isPlayerDead && CountAliveDiversInDive() <= 1 && _session.Role == SessionRole.Host)
        {
            ClearTravelVote();
            OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn);
            return true;
        }

        if (RequestOrConfirmTravel(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn))
        {
            if (_session.Role == SessionRole.Host)
                OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Core unanimous party ready-check for EVERY location change (Dive, Boat, Sushi Bar, Farm, Village, Boss Arena).
    /// Returns true ONLY on Host when all required peers have confirmed; otherwise opens/updates the vote banner.
    /// </summary>
    private bool RequestOrConfirmTravel(string targetKey, SceneTransitionType transitionType)
    {
        if (_session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        if (StorySyncController.Instance != null && StorySyncController.Instance.IsAnyDialogueOrScenarioActive())
        {
            ShowTempGateHint(UI.NativeCoopTheme.L("Дождитесь окончания диалога!", "Finish dialogue before travelling!"));
            return false;
        }

        // If switching to a different travel target, reset the old vote cleanly
        if (!string.Equals(_pendingTravelKey, targetKey, StringComparison.Ordinal))
        {
            _pendingTravelKey = targetKey;
            _pendingTravelTransition = transitionType;
            _pendingTravelPeers.Clear();
        }
        _pendingTravelExpiresAt = Time.unscaledTimeAsDouble + 25.0;

        ushort myId = _session.LocalPeerId.Value;
        _pendingTravelPeers.Add(myId);

        int required = GetRequiredTravelVotes(targetKey);
        if (_session.Role == SessionRole.Host)
        {
            if (_pendingTravelPeers.Count >= required)
            {
                ClearTravelVote();
                return true;
            }
            _session.BroadcastAll(new StoryEventPacket
            {
                Kind = 5,
                BundleId = $"{targetKey}|{myId}|{(int)transitionType}"
            }, DeliveryChannel.ReliableOrdered);
            return false;
        }

        // Client votes/requests -> Host executes for the entire party once everyone agrees!
        _session.SendTo(PeerId.Host, new StoryEventPacket
        {
            Kind = 5,
            BundleId = $"{targetKey}|{myId}|{(int)transitionType}"
        }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public void HandlePartyGateEvent(PeerId from, StoryEventPacket ev)
    {
        if (_session == null || string.IsNullOrEmpty(ev.BundleId)) return;

        var parts = ev.BundleId.Split('|');
        string targetKey = parts[0];
        ushort actor = from.Value;
        if (parts.Length >= 2 && ushort.TryParse(parts[1], out var parsedActor))
            actor = parsedActor;
        var transition = SceneTransitionType.FadeOutIn;
        if (parts.Length >= 3 && int.TryParse(parts[2], out var parsedTr))
            transition = (SceneTransitionType)parsedTr;

        if (ev.Kind == 6) // Cancel / Decline
        {
            if (_session.Role == SessionRole.Host)
                _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
            if (string.IsNullOrEmpty(_pendingTravelKey) || _pendingTravelKey == targetKey)
                CancelPendingTravel(localInitiated: false);
            return;
        }

        if (ev.Kind == 5) // Travel Ready / Accept
        {
            if (StorySyncController.Instance != null && StorySyncController.Instance.IsAnyDialogueOrScenarioActive())
            {
                if (_session.Role == SessionRole.Host)
                    _session.SendTo(from, new StoryEventPacket { Kind = 6, BundleId = $"{targetKey}|{PeerId.Host.Value}" }, DeliveryChannel.ReliableOrdered);
                return;
            }

            if (!string.Equals(_pendingTravelKey, targetKey, StringComparison.Ordinal))
            {
                _pendingTravelKey = targetKey;
                _pendingTravelTransition = transition;
                _pendingTravelPeers.Clear();
            }
            _pendingTravelPeers.Add(actor);
            _pendingTravelExpiresAt = Time.unscaledTimeAsDouble + 25.0;

            if (_session.Role == SessionRole.Host)
            {
                int required = GetRequiredTravelVotes(targetKey);
                if (_pendingTravelPeers.Count >= required)
                {
                    ClearTravelVote();
                    ExecuteHostTravel(targetKey, transition);
                    return;
                }
                _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
            }
        }
    }

    private void ExecuteHostTravel(string targetKey, SceneTransitionType transitionType)
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        _approvedHostSceneTarget = targetKey;
        _approvedHostSceneUntil = Time.unscaledTimeAsDouble + 10.0;
        _bypassPartyGate = true;
        try
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();

            if (targetKey == "DIVE")
            {
                var panel = UnityEngine.Object.FindFirstObjectByType<LobbyStartGamePanelUI>();
                if (panel != null)
                {
                    Traverse.Create(panel).Method("StartGame").GetValue();
                    return;
                }
            }
            else if (targetKey == SceneLoader.k_SceneName_LobbyMain && Singleton<InGameManager>.hasInstance)
            {
                OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, transitionType);
                Singleton<InGameManager>.Instance.GoToLobby();
                return;
            }
            else if (targetKey.StartsWith("BOSS:", StringComparison.Ordinal) && int.TryParse(targetKey.Substring(5), out int bossId) && loader != null)
            {
                loader.GoToBossScene((EnumBossFishType)bossId, transitionType);
                return;
            }

            if (loader == null) return;
            var lobbyMgr = UnityEngine.Object.FindFirstObjectByType<LobbyManager>();
            switch (targetKey)
            {
                case "DR_SushiBar":
                    if (lobbyMgr != null) lobbyMgr.OnMoveScene_SushiBar();
                    else loader.GoToSushiBar(transitionType);
                    break;
                case "DR_SushiBar_Branch":
                    if (lobbyMgr != null) lobbyMgr.OnMoveScene_SushiBarBranch();
                    else loader.GoToSushiBarBranch(transitionType);
                    break;
                case "DR_Farm":
                    if (lobbyMgr != null) lobbyMgr.OnMoveScene_Farm();
                    else loader.GoToFarm(transitionType);
                    break;
                case "DR_FishFarm":
                    if (lobbyMgr != null) lobbyMgr.OnMoveScene_FishFarm();
                    else loader.GoToFishFarm(transitionType);
                    break;
                case "DR_Dredge":
                    if (lobbyMgr != null) lobbyMgr.OnMoveScene_Dredge();
                    else loader.GoToDredge(transitionType);
                    break;
                default:
                    loader.ChangeSceneAsync(targetKey, transitionType);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SceneSync] ExecuteHostTravel('{targetKey}') failed: {ex.Message}");
        }
        finally
        {
            _bypassPartyGate = false;
        }
    }

    private static string FormatLocationName(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        if (key == "DIVE") return UI.NativeCoopTheme.L("Синяя бездна", "Blue Hole");
        if (key.StartsWith("BOSS:", StringComparison.Ordinal)) return UI.NativeCoopTheme.L("Арена босса", "Boss Arena");
        return key switch
        {
            "DR_Lobby" or "DR_Lobby_Entry" => UI.NativeCoopTheme.L("Лодка", "Boat"),
            "DR_SushiBar" => UI.NativeCoopTheme.L("Суши-бар", "Sushi Bar"),
            "DR_SushiBar_Branch" => UI.NativeCoopTheme.L("Филиал", "Branch"),
            "DR_Farm" => UI.NativeCoopTheme.L("Ферма", "Farm"),
            "DR_FishFarm" => UI.NativeCoopTheme.L("Рыбная ферма", "Fish Farm"),
            "DR_Village" => UI.NativeCoopTheme.L("Деревня морского народа", "Sea People Village"),
            "DR_Dredge" => "Dredge",
            _ => key.Replace("DR_", "")
        };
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
            if (loader.IsChangingScene)
            {
                _deferredClientTransition = tr;
                _log.LogInfo($"[SceneSync] Client SceneLoader busy — queued transition to {tr.SceneName}");
                return;
            }
            _applyingRemoteTransition = true;
            ClearTravelVote();
            Bootstrap.CoopRuntimeBehaviour.Instance?.CloseLobbyModal();
            // Clean up any lingering dialogue or black fade from the previous scene so it NEVER corrupts the destination!
            try
            {
                if (Singleton<DialogueManager>.hasInstance)
                {
                    var dm = Singleton<DialogueManager>.Instance;
                    if (dm != null)
                    {
                        dm.ForceFinishDialogue(showHUD: true);
                        dm.ForceHideFade();
                    }
                }
            }
            catch { }
            UnityEngine.Random.InitState(tr.RandomSeed);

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
            else if (tr.SceneName == SceneLoader.k_SceneName_SushiBar)
            {
                loader.GoToSushiBar((SceneTransitionType)tr.TransitionType);
            }
            else if (tr.SceneName == SceneLoader.k_SceneName_SushiBar_Branch)
            {
                loader.GoToSushiBarBranch((SceneTransitionType)tr.TransitionType);
            }
            else if (tr.SceneName == SceneLoader.k_SceneName_Farm)
            {
                loader.GoToFarm((SceneTransitionType)tr.TransitionType);
            }
            else if (tr.SceneName == SceneLoader.k_SceneName_FishFarm)
            {
                loader.GoToFishFarm((SceneTransitionType)tr.TransitionType);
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
    private static bool Prefix(string sceneName, SceneTransitionType sceneTranstionType) =>
        SceneSyncController.Instance?.AllowOrSyncChangeScene(sceneName, sceneTranstionType) ?? true;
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

[HarmonyPatch(typeof(ScenarioManager), "SceneTransitionCutsceneSequence")]
internal static class ScenarioCutsceneSceneMovePatch
{
    private static void Prefix() => SceneSyncController.Instance?.EnterScenarioCutsceneTransition();
    private static void Finalizer() => SceneSyncController.Instance?.ExitScenarioCutsceneTransition();
}

[HarmonyPatch]
internal static class LobbyMoveSceneGatePatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        var t = typeof(LobbyManager);
        string[] names =
        {
            nameof(LobbyManager.OnMoveScene_SushiBar),
            nameof(LobbyManager.OnMoveScene_SushiBarBranch),
            nameof(LobbyManager.OnMoveScene_Farm),
            nameof(LobbyManager.OnMoveScene_FishFarm),
            nameof(LobbyManager.OnMoveScene_Dredge)
        };
        foreach (var n in names)
        {
            var m = AccessTools.Method(t, n);
            if (m != null) yield return m;
        }
    }

    private static bool Prefix(System.Reflection.MethodBase __originalMethod) =>
        SceneSyncController.Instance?.AllowLobbyMoveScene(__originalMethod.Name) ?? true;
}
