using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Common.Contents;
using Common.UI;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using DR.AI;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes scene transitions, 100% deterministic Blue Hole additive roadmap generation
/// (via SceneContext.BuildMapLayerData + BuildMapLayerDataByCheat), split-depth union layer
/// retention, remote depth-layer preloading, and a NATIVE ON-PLAQUE UNANIMOUS PARTY READY-CHECK
/// across ALL locations (MoveScenePanel elements, Boat Dive button, Underwater Return, Escape Pods/Mirrors,
/// Boss Arenas). Renders live (1/2) / (2/4) vote badges directly on the game's own plaques without ever
/// hiding MoveScenePanel prematurely or locking player movement!
/// </summary>
public sealed class SceneSyncController
{
    public static SceneSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private string _lastReportedScene = string.Empty;
    private double _lastLayerReportTime;
    private double _lastPlaqueUiRefresh;
    private bool _applyingRemoteTransition;
    private bool _applyingClientRoadmap;
    private bool _bypassPartyGate;
    private string _approvedLocalTravelTarget = string.Empty;
    private double _approvedLocalTravelUntil;
    private double _clientBoatCutsceneUntil;
    private int _inScenarioCutsceneTransition;
    private double _blackFadeStuckSince;
    private readonly HashSet<int> _hostRequestedAdditiveLayers = new();

    // Per-peer travel vote: PeerId -> (TargetKey, TransitionType). Clean toggle on second click, no auto-vanish!
    private readonly Dictionary<ushort, (string TargetKey, SceneTransitionType Transition)> _peerTravelVotes = new();
    private SceneTransitionPacket? _deferredClientTransition;
    private string _tempGateHint = string.Empty;
    private double _tempGateHintUntil;

    private sealed class InlineVoteTextState
    {
        public UIDataText DataText = null!;
        public string BaseFallback = string.Empty;
        public string AppliedSuffix = string.Empty;
        public bool OrigAutoSize;
        public float OrigFontSize;
        public float OrigFontMin;
        public float OrigFontMax;
        public bool SavedFontProps;
    }

    // Inline native text modification cache (embeds " 1/2" directly inside MoveSceneElement._text / Dive button text!)
    private readonly Dictionary<int, InlineVoteTextState> _inlineVoteTexts = new();

    public SceneRoadmapLedger Roadmap { get; } = new();
    public string ActiveSceneName => SceneManager.GetActiveScene().name ?? string.Empty;
    public bool IsApplyingRemoteTransition => _applyingRemoteTransition;

    /// <summary>
    /// Compact top-center status strip for temporary hints (e.g. "Finish dialogue first!") and active
    /// party travel votes (so a teammate across the boat or underwater immediately sees where to go).
    /// Individual destination plaques embed " 1/2" inline directly into the game's own button text!
    /// </summary>
    public string ActivePartyGateBanner
    {
        get
        {
            double now = Time.unscaledTimeAsDouble;
            if (now < _tempGateHintUntil && !string.IsNullOrEmpty(_tempGateHint))
                return _tempGateHint;
            if (_session == null || !_session.IsConnected || _session.Peers.Count <= 1)
                return string.Empty;

            if (_peerTravelVotes.Count > 0)
            {
                string? topKey = GetTopVotedTarget(out int count);
                if (!string.IsNullOrEmpty(topKey) && count > 0)
                {
                    int need = Math.Max(2, GetRequiredTravelVotes(topKey));
                    string loc = FormatLocationName(topKey);
                    bool iVoted = _peerTravelVotes.TryGetValue(_session.LocalPeerId.Value, out var myVote) && myVote.TargetKey == topKey;
                    return iVoted
                        ? UI.CoopLocalization.F("fmt_travel_wait", loc, count, need)
                        : UI.CoopLocalization.F("fmt_travel_ready", loc, count, need);
                }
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
        ClearTravelVotes();
        _hostRequestedAdditiveLayers.Clear();
        Roadmap.Clear();
    }

    public void OnPeerLeft(PeerId peer)
    {
        Roadmap.RemovePeer(peer);
        _peerTravelVotes.Remove(peer.Value);
        RefreshAllPlaqueBadges();

        if (_session != null && _session.Role == SessionRole.Host && _peerTravelVotes.Count > 0)
        {
            string? topKey = GetTopVotedTarget(out int count);
            if (!string.IsNullOrEmpty(topKey) && count >= GetRequiredTravelVotes(topKey))
            {
                var tr = GetTransitionForTarget(topKey);
                ClearTravelVotes();
                BroadcastAndExecuteTravel(topKey, tr);
            }
        }
    }

    private void ClearTravelVotes()
    {
        _peerTravelVotes.Clear();
        RefreshAllPlaqueBadges();
    }

    private void ShowTempGateHint(string msg, double seconds = 3.5)
    {
        _tempGateHint = msg;
        _tempGateHintUntil = Time.unscaledTimeAsDouble + seconds;
    }

    private int CountVotesFor(string targetKey)
    {
        int n = 0;
        foreach (var kv in _peerTravelVotes)
            if (string.Equals(kv.Value.TargetKey, targetKey, StringComparison.Ordinal))
                n++;
        return n;
    }

    private string? GetTopVotedTarget(out int topCount)
    {
        topCount = 0;
        string? best = null;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in _peerTravelVotes)
        {
            counts.TryGetValue(kv.Value.TargetKey, out int c);
            c++;
            counts[kv.Value.TargetKey] = c;
            if (c > topCount)
            {
                topCount = c;
                best = kv.Value.TargetKey;
            }
        }
        return best;
    }

    private SceneTransitionType GetTransitionForTarget(string targetKey)
    {
        foreach (var kv in _peerTravelVotes)
            if (string.Equals(kv.Value.TargetKey, targetKey, StringComparison.Ordinal))
                return kv.Value.Transition;
        return SceneTransitionType.GameTip;
    }

    private int GetRequiredTravelVotes(string targetKey)
    {
        if (_session == null || !_session.IsConnected) return 1;
        if (targetKey == SceneLoader.k_SceneName_LobbyMain && Singleton<InGameManager>.hasInstance)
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
            _inlineVoteTexts.Clear();
            _approvedLocalTravelTarget = string.Empty;
            _clientBoatCutsceneUntil = 0;
            ClearTravelVotes();
            _hostRequestedAdditiveLayers.Clear();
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

        // Apply deferred Client scene transition once SceneLoader & synchronized boat departure finish
        if (_deferredClientTransition != null && _session.Role == SessionRole.Client)
        {
            var loader = Singleton<GlobalSceneLoader>.hasInstance
                ? Singleton<GlobalSceneLoader>.Instance.sceneLoader
                : UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            bool waitingBoatCutscene = now < _clientBoatCutsceneUntil && IsClientLobbyMoveRunning();
            if (loader != null && !loader.IsChangingScene && !waitingBoatCutscene)
            {
                var queued = _deferredClientTransition;
                _deferredClientTransition = null;
                _clientBoatCutsceneUntil = 0;
                ApplyClientSceneTransition(queued);
            }
        }

        if (now - _lastPlaqueUiRefresh >= 0.20)
        {
            _lastPlaqueUiRefresh = now;
            if (_peerTravelVotes.Count > 0 || _inlineVoteTexts.Count > 0)
                RefreshAllPlaqueBadges();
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
    /// Embeds live party vote counters (" 1/2", " 2/4") INLINE directly inside the game's own native
    /// UIDataText labels (MoveSceneElement._text such as "SUSHI 1/2" and LobbyStartGamePanelUI "НЫРНУТЬ 1/2")
    /// with ZERO extra floating boxes or overlapping badges!
    /// </summary>
    private void RefreshAllPlaqueBadges()
    {
        if (_session == null || !_session.IsConnected || _session.Peers.Count <= 1)
        {
            RestoreAllInlineVoteTexts();
            return;
        }

        int partySize = Math.Max(2, _session.Peers.Count);
        try
        {
            // 1) MoveSceneElement rows -> embed " 1/2" inline inside _text (e.g. "SUSHI 1/2")
            var panels = UnityEngine.Object.FindObjectsByType<MoveScenePanel>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var panel in panels)
            {
                if (panel == null) continue;
                var elements = Traverse.Create(panel).Field("m_Elements").GetValue<List<MoveSceneElement>>();
                if (elements == null) continue;

                foreach (var elem in elements)
                {
                    if (elem == null) continue;
                    var uidata = Traverse.Create(elem).Field("_text").GetValue<UIDataText>();
                    if (uidata == null) continue;

                    string key = MapMoveElementToKey(elem.Scene);
                    int votes = CountVotesFor(key);
                    string suffix = votes > 0 ? $" <color=#FFDA52>{votes}/{partySize}</color>" : string.Empty;
                    ApplyInlineVoteSuffix(uidata, suffix);
                }
            }

            // 2) Boat "НЫРНУТЬ" / "DIVE" buttons -> embed " 1/2" inline inside the button's native UIDataText
            int diveVotes = CountVotesFor("DIVE");
            var divePanel = UnityEngine.Object.FindFirstObjectByType<LobbyStartGamePanelUI>(FindObjectsInactive.Include);
            if (divePanel != null)
            {
                string diveSuffix = diveVotes > 0 ? $" {diveVotes}/{partySize}" : string.Empty;
                if (divePanel.normalButton != null)
                {
                    foreach (var dt in divePanel.normalButton.GetComponentsInChildren<UIDataText>(true))
                        ApplyInlineVoteSuffix(dt, diveSuffix);
                }
                if (divePanel.nightButton != null)
                {
                    foreach (var dt in divePanel.nightButton.GetComponentsInChildren<UIDataText>(true))
                        ApplyInlineVoteSuffix(dt, diveSuffix);
                }
            }
        }
        catch { }
    }

    private void ApplyInlineVoteSuffix(UIDataText uidata, string suffix)
    {
        if (uidata == null) return;
        int id = uidata.GetInstanceID();
        var tmp = uidata.GetComponentInChildren<TMP_Text>(true);

        if (!_inlineVoteTexts.TryGetValue(id, out var st))
        {
            if (string.IsNullOrEmpty(suffix))
                return; // Never modified — leave 100% untouched!

            st = new InlineVoteTextState
            {
                DataText = uidata,
                BaseFallback = uidata.text != null ? (uidata.text.text ?? string.Empty) : (tmp != null ? (tmp.text ?? string.Empty) : string.Empty)
            };
            if (tmp != null)
            {
                st.OrigAutoSize = tmp.enableAutoSizing;
                st.OrigFontSize = tmp.fontSize;
                st.OrigFontMin = tmp.fontSizeMin;
                st.OrigFontMax = tmp.fontSizeMax;
                st.SavedFontProps = true;
            }
            _inlineVoteTexts[id] = st;
        }

        if (string.Equals(st.AppliedSuffix, suffix, StringComparison.Ordinal))
            return;

        st.AppliedSuffix = suffix;
        if (string.IsNullOrEmpty(suffix))
        {
            uidata.SetOverride(null, refresh: true);
            if (st.SavedFontProps && tmp != null)
            {
                tmp.enableAutoSizing = st.OrigAutoSize;
                tmp.fontSizeMin = st.OrigFontMin;
                tmp.fontSizeMax = st.OrigFontMax;
                tmp.fontSize = st.OrigFontSize;
            }
            _inlineVoteTexts.Remove(id);
            return;
        }

        string capturedSuffix = suffix;
        string capturedFallback = st.BaseFallback;
        uidata.SetOverride(key =>
        {
            string baseStr = !string.IsNullOrEmpty(key) ? key.ToDataText() : capturedFallback;
            if (string.IsNullOrEmpty(baseStr)) baseStr = capturedFallback;
            return baseStr + capturedSuffix;
        }, refresh: true);

        if (st.SavedFontProps && tmp != null)
        {
            float origSize = st.OrigFontSize > 4f ? st.OrigFontSize : 20f;
            tmp.enableAutoSizing = true;
            tmp.fontSizeMax = origSize;
            tmp.fontSizeMin = Mathf.Max(10f, origSize * 0.68f);
        }
    }

    private void RestoreAllInlineVoteTexts()
    {
        if (_inlineVoteTexts.Count == 0) return;
        var list = _inlineVoteTexts.Values.ToList();
        _inlineVoteTexts.Clear();
        foreach (var st in list)
        {
            try
            {
                if (st.DataText == null) continue;
                st.DataText.SetOverride(null, refresh: true);
                var tmp = st.DataText.GetComponentInChildren<TMP_Text>(true);
                if (st.SavedFontProps && tmp != null)
                {
                    tmp.enableAutoSizing = st.OrigAutoSize;
                    tmp.fontSizeMin = st.OrigFontMin;
                    tmp.fontSizeMax = st.OrigFontMax;
                    tmp.fontSize = st.OrigFontSize;
                }
            }
            catch { }
        }
    }

    private static bool IsClientLobbyMoveRunning()
    {
        try
        {
            if (!Singleton<LobbyManager>.hasInstance) return false;
            return Traverse.Create(Singleton<LobbyManager>.Instance).Field("m_corMoveScene").GetValue() != null;
        }
        catch { return false; }
    }

    private static void ClearStaleGuideUiBeforeSceneChange()
    {
        try
        {
            if (Singleton<GlobalUI>.hasInstance && Singleton<GlobalUI>.Instance.guideHelper != null)
            {
                Singleton<GlobalUI>.Instance.guideHelper.HideGuideTextUI();
                Singleton<GlobalUI>.Instance.guideHelper.HideGuidePointerUI();
            }
        }
        catch { }
    }

    private static string MapMoveElementToKey(MoveSceneElement.SceneName scene) => scene switch
    {
        MoveSceneElement.SceneName.Lobby => "DR_Lobby",
        MoveSceneElement.SceneName.SuShi => "DR_SushiBar",
        MoveSceneElement.SceneName.Farm => "DR_Farm",
        MoveSceneElement.SceneName.FishFarm => "DR_FishFarm",
        MoveSceneElement.SceneName.SushiBranch => "DR_SushiBar_Branch",
        MoveSceneElement.SceneName.Dredge => "DR_Dredge",
        MoveSceneElement.SceneName.Jungle => "DR_Jungle",
        _ => string.Empty
    };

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
            return false;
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
    /// Intercepts MoveSceneElement.OnClick() BEFORE parent.Hide() runs!
    /// Never hides MoveScenePanel or locks movement while waiting 1/2 — instead renders (1/2) directly on
    /// the destination plaque and lets clicking the same row toggle your vote off or Esc close the list freely!
    /// </summary>
    public bool AllowMoveSceneElementClick(MoveSceneElement element)
    {
        if (_bypassPartyGate || _applyingRemoteTransition || Bootstrap.SilentBackgroundMode.IsActive
            || _session == null || !_session.IsConnected || _session.Peers.Count <= 1 || element == null)
            return true;

        // If base game's checkers or unlock would reject this click anyway, let base game handle it cleanly
        try
        {
            var tr = Traverse.Create(element);
            if (tr.Field("m_Checker").GetValue() is System.Collections.IEnumerable checkers)
            {
                foreach (var c in checkers)
                {
                    if (c != null && !Traverse.Create(c).Method("Check").GetValue<bool>())
                        return true;
                }
            }
            var unlock = tr.Field("unLock").GetValue<ContentsUnlockUI>();
            if (unlock == null || !unlock.IsUnlock)
                return true;
        }
        catch { }

        string targetKey = MapMoveElementToKey(element.Scene);
        if (string.IsNullOrEmpty(targetKey))
            return true;

        if (ToggleOrConfirmTravelVote(targetKey, SceneTransitionType.GameTip, allowToggleOff: true))
        {
            if (_session.Role == SessionRole.Host)
            {
                _approvedLocalTravelTarget = targetKey;
                _approvedLocalTravelUntil = Time.unscaledTimeAsDouble + 12.0;
                // Immediately notify all clients to run the exact same MoveSceneElement.OnClick() (boat animation + tutorial clear)!
                _session.BroadcastAll(new StoryEventPacket
                {
                    Kind = 7,
                    BundleId = $"{targetKey}|{(int)SceneTransitionType.GameTip}"
                }, DeliveryChannel.ReliableOrdered);
            }
            return true; // All players confirmed! Let MoveSceneElement.OnClick() run normally (hides panel, clears tutorial, sails boat)!
        }

        // Not all ready yet -> tactile click sound, keep MoveScenePanel 100% open & interactive, show inline 1/2!
        try { SoundConfigManager.commonButtonClick?.PlaySound(); } catch { }
        RefreshAllPlaqueBadges();
        return false;
    }

    public bool AllowOrSyncChangeScene(string sceneName, SceneTransitionType transitionType)
    {
        if (_applyingRemoteTransition || _session == null || !_session.IsConnected)
            return true;
        if (string.IsNullOrEmpty(sceneName) || sceneName == SceneLoader.k_SceneName_EmptyScene)
            return true;

        bool isSystemOrTitle = ActiveSceneName.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName == "DR_Lobby_Entry"
            || sceneName == "DR_Title"
            || sceneName == ActiveSceneName;
        bool isScriptedScenarioMove = _inScenarioCutsceneTransition > 0;
        bool isApprovedTarget = !string.IsNullOrEmpty(_approvedLocalTravelTarget)
            && string.Equals(_approvedLocalTravelTarget, sceneName, StringComparison.Ordinal)
            && Time.unscaledTimeAsDouble < _approvedLocalTravelUntil;

        // Client just finished its synchronized boat departure (EnterBoat) -> do NOT start a duplicate local load;
        // wait for Host's SceneTransitionPacket (or let deferred transition run right now)!
        if (_session.Role == SessionRole.Client && isApprovedTarget)
        {
            _approvedLocalTravelTarget = string.Empty;
            _clientBoatCutsceneUntil = 0;
            ClearStaleGuideUiBeforeSceneChange();
            return false;
        }

        bool isApprovedHostMove = _session.Role == SessionRole.Host && isApprovedTarget;
        if (isApprovedHostMove)
            _approvedLocalTravelTarget = string.Empty;

        if (_bypassPartyGate || isApprovedHostMove || Bootstrap.SilentBackgroundMode.IsActive || _session.Peers.Count <= 1 || isSystemOrTitle || isScriptedScenarioMove)
        {
            if (_session.Role == SessionRole.Host)
                OnHostInitiatedSceneChange(sceneName, transitionType);
            return true;
        }

        if (ToggleOrConfirmTravelVote(sceneName, transitionType, allowToggleOff: true))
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

        var activeLoader = Singleton<GlobalSceneLoader>.hasInstance ? Singleton<GlobalSceneLoader>.Instance.sceneLoader : null;
        if (activeLoader != null && activeLoader.IsChangingScene)
            return;

        if (_session.Settings.AllowSplitHubs && IsPeacefulHubScene(sceneName))
            return;

        if (sceneName != ActiveSceneName)
            ClearStaleGuideUiBeforeSceneChange();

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
            if (!ToggleOrConfirmTravelVote(targetKey, transitionType, allowToggleOff: false))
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

    public bool AllowDiveStart(LobbyStartGamePanelUI? panel)
    {
        if (_bypassPartyGate || _applyingRemoteTransition || Bootstrap.SilentBackgroundMode.IsActive
            || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        if (ToggleOrConfirmTravelVote("DIVE", SceneTransitionType.IngameMove, allowToggleOff: true))
        {
            if (_session.Role == SessionRole.Host)
            {
                _session.BroadcastAll(new StoryEventPacket
                {
                    Kind = 7,
                    BundleId = $"DIVE|{(int)SceneTransitionType.IngameMove}"
                }, DeliveryChannel.ReliableOrdered);
            }
            return true;
        }

        // Reset hold gauge & sound cleanly so holding Space doesn't spam StartGame() every frame!
        try { panel?.ReleaseStartGame(); } catch { }
        RefreshAllPlaqueBadges();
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

        if (isPlayerDead && CountAliveDiversInDive() <= 1 && _session.Role == SessionRole.Host)
        {
            ClearTravelVotes();
            OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn);
            return true;
        }

        if (ToggleOrConfirmTravelVote(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn, allowToggleOff: false))
        {
            if (_session.Role == SessionRole.Host)
                OnHostInitiatedSceneChange(SceneLoader.k_SceneName_LobbyMain, SceneTransitionType.FadeOutIn);
            return true;
        }
        return false;
    }

    private bool ToggleOrConfirmTravelVote(string targetKey, SceneTransitionType transitionType, bool allowToggleOff)
    {
        if (_session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        if (StorySyncController.Instance != null && StorySyncController.Instance.IsAnyDialogueOrScenarioActive())
        {
            ShowTempGateHint(UI.NativeCoopTheme.L("Дождитесь окончания диалога!", "Finish dialogue before travelling!"));
            return false;
        }

        ushort myId = _session.LocalPeerId.Value;

        // Clicking the SAME destination you already voted for cleanly cancels your vote (no [N] hotkey needed!)
        if (allowToggleOff && _peerTravelVotes.TryGetValue(myId, out var existing) && string.Equals(existing.TargetKey, targetKey, StringComparison.Ordinal))
        {
            _peerTravelVotes.Remove(myId);
            var cancelPkt = new StoryEventPacket { Kind = 6, BundleId = $"{targetKey}|{myId}" };
            if (_session.Role == SessionRole.Host)
                _session.BroadcastAll(cancelPkt, DeliveryChannel.ReliableOrdered);
            else
                _session.SendTo(PeerId.Host, cancelPkt, DeliveryChannel.ReliableOrdered);
            RefreshAllPlaqueBadges();
            return false;
        }

        _peerTravelVotes[myId] = (targetKey, transitionType);
        RefreshAllPlaqueBadges();

        int required = GetRequiredTravelVotes(targetKey);
        int votes = CountVotesFor(targetKey);

        if (_session.Role == SessionRole.Host)
        {
            if (votes >= required)
            {
                ClearTravelVotes();
                return true;
            }
            _session.BroadcastAll(new StoryEventPacket
            {
                Kind = 5,
                BundleId = $"{targetKey}|{myId}|{(int)transitionType}"
            }, DeliveryChannel.ReliableOrdered);
            return false;
        }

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
        var transition = SceneTransitionType.GameTip;
        if (parts.Length >= 3 && int.TryParse(parts[2], out var parsedTr))
            transition = (SceneTransitionType)parsedTr;

        if (ev.Kind == 6) // Peer toggled their own vote OFF (or Host rejected due to active dialogue)
        {
            _peerTravelVotes.Remove(actor);
            if (parts.Length >= 3 && parts[2] == "DLG" && actor == _session.LocalPeerId.Value)
                ShowTempGateHint(UI.NativeCoopTheme.L("Напарник ещё в диалоге!", "Teammate is still in dialogue!"));
            if (_session.Role == SessionRole.Host)
                _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
            RefreshAllPlaqueBadges();
            return;
        }

        if (ev.Kind == 7) // Host approved unanimous travel -> Client plays exact same departure/dive animation & tutorial cleanup!
        {
            if (_session.Role == SessionRole.Client)
            {
                var trType = SceneTransitionType.GameTip;
                if (parts.Length >= 2 && int.TryParse(parts[1], out var parsedTr7))
                    trType = (SceneTransitionType)parsedTr7;
                ClearTravelVotes();
                ExecuteClientApprovedTravel(targetKey, trType);
            }
            return;
        }

        if (ev.Kind == 5) // Peer cast/switched vote for targetKey
        {
            if (StorySyncController.Instance != null && StorySyncController.Instance.IsAnyDialogueOrScenarioActive())
            {
                if (_session.Role == SessionRole.Host)
                    _session.SendTo(from, new StoryEventPacket { Kind = 6, BundleId = $"{targetKey}|{actor}|DLG" }, DeliveryChannel.ReliableOrdered);
                return;
            }

            _peerTravelVotes[actor] = (targetKey, transition);
            RefreshAllPlaqueBadges();

            if (_session.Role == SessionRole.Host)
            {
                int required = GetRequiredTravelVotes(targetKey);
                if (CountVotesFor(targetKey) >= required)
                {
                    ClearTravelVotes();
                    BroadcastAndExecuteTravel(targetKey, transition);
                    return;
                }
                _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
            }
        }
    }

    private void BroadcastAndExecuteTravel(string targetKey, SceneTransitionType transitionType)
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        _session.BroadcastAll(new StoryEventPacket
        {
            Kind = 7,
            BundleId = $"{targetKey}|{(int)transitionType}"
        }, DeliveryChannel.ReliableOrdered);
        ExecuteHostTravel(targetKey, transitionType);
    }

    private static MoveSceneElement? FindMoveSceneElementForKey(string targetKey)
    {
        var panels = UnityEngine.Object.FindObjectsByType<MoveScenePanel>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        foreach (var panel in panels)
        {
            if (panel == null) continue;
            var elements = Traverse.Create(panel).Field("m_Elements").GetValue<List<MoveSceneElement>>();
            if (elements == null) continue;
            foreach (var elem in elements)
            {
                if (elem == null) continue;
                if (string.Equals(MapMoveElementToKey(elem.Scene), targetKey, StringComparison.Ordinal))
                {
                    var unlock = Traverse.Create(elem).Field("unLock").GetValue<ContentsUnlockUI>();
                    if (unlock != null && unlock.IsUnlock)
                        return elem;
                }
            }
        }
        return null;
    }

    private void ExecuteClientApprovedTravel(string targetKey, SceneTransitionType transitionType)
    {
        _approvedLocalTravelTarget = targetKey;
        _approvedLocalTravelUntil = Time.unscaledTimeAsDouble + 12.0;
        _bypassPartyGate = true;
        try
        {
            if (targetKey == "DIVE")
            {
                var divePanel = UnityEngine.Object.FindFirstObjectByType<LobbyStartGamePanelUI>(FindObjectsInactive.Include);
                divePanel?.OnActiveStartButton(false);
                if (Singleton<LobbyManager>.hasInstance && Singleton<LobbyManager>.Instance.lobbyPlayer != null)
                {
                    Singleton<LobbyManager>.Instance.SetInputLock(true);
                    Singleton<LobbyManager>.Instance.lobbyPlayer.OnStartDiving();
                }
                return;
            }

            // Prefer invoking the real MoveSceneElement.OnClick() so unLock.Execute() runs BOTH
            // tutorial cleanup (ProceedTutorial_Introduce_Bancho / GuideHelperPanel hide) AND the boat sail animation!
            var elem = FindMoveSceneElementForKey(targetKey);
            if (elem != null)
            {
                _clientBoatCutsceneUntil = Time.unscaledTimeAsDouble + 3.5;
                elem.OnClick();
                return;
            }

            // Fallback: play boat departure via LobbyManager if we are on the boat
            var lobbyMgr = UnityEngine.Object.FindFirstObjectByType<LobbyManager>();
            if (lobbyMgr != null)
            {
                _clientBoatCutsceneUntil = Time.unscaledTimeAsDouble + 3.5;
                switch (targetKey)
                {
                    case "DR_SushiBar": lobbyMgr.OnMoveScene_SushiBar(); break;
                    case "DR_SushiBar_Branch": lobbyMgr.OnMoveScene_SushiBarBranch(); break;
                    case "DR_Farm": lobbyMgr.OnMoveScene_Farm(); break;
                    case "DR_FishFarm": lobbyMgr.OnMoveScene_FishFarm(); break;
                    case "DR_Dredge": lobbyMgr.OnMoveScene_Dredge(); break;
                    case "DR_Jungle": lobbyMgr.OnMoveScene_Jungle(); break;
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SceneSync] ExecuteClientApprovedTravel('{targetKey}') failed: {ex.Message}");
        }
        finally
        {
            _bypassPartyGate = false;
        }
    }

    private void ExecuteHostTravel(string targetKey, SceneTransitionType transitionType)
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        _approvedLocalTravelTarget = targetKey;
        _approvedLocalTravelUntil = Time.unscaledTimeAsDouble + 12.0;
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
                    Traverse.Create(panel).Method("StartGame", new object?[] { null }).GetValue();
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

            // CRITICAL: Invoke the real MoveSceneElement.OnClick() first so unLock.Execute() runs ALL native events
            // (including ProceedTutorial_Introduce_Bancho which dismisses the "Press Space near arrow" guide banner
            // AND LobbyManager.OnMoveScene_SushiBar which plays the boat sailing animation)!
            var elem = FindMoveSceneElementForKey(targetKey);
            if (elem != null)
            {
                elem.OnClick();
                return;
            }

            foreach (var mp in UnityEngine.Object.FindObjectsByType<MoveScenePanel>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (mp != null) mp.ShowList(false);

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
                case "DR_Jungle":
                    if (lobbyMgr != null) lobbyMgr.OnMoveScene_Jungle();
                    else loader.ChangeSceneAsync(targetKey, transitionType);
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
        if (key == "DIVE") return UI.NativeCoopTheme.L("Нырнуть", "Dive");
        if (key.StartsWith("BOSS:", StringComparison.Ordinal)) return UI.NativeCoopTheme.L("Арена босса", "Boss Arena");
        return key switch
        {
            "DR_Lobby" or "DR_Lobby_Entry" => UI.NativeCoopTheme.L("Лодка", "Boat"),
            "DR_SushiBar" => UI.NativeCoopTheme.L("Суши-бар", "Sushi Bar"),
            "DR_SushiBar_Branch" => UI.NativeCoopTheme.L("Филиал", "Branch"),
            "DR_Farm" => UI.NativeCoopTheme.L("Ферма", "Farm"),
            "DR_FishFarm" => UI.NativeCoopTheme.L("Рыб. ферма", "Fish Farm"),
            "DR_Village" => UI.NativeCoopTheme.L("Деревня", "Village"),
            "DR_Dredge" => "Dredge",
            "DR_Jungle" => UI.NativeCoopTheme.L("Джунгли", "Jungle"),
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
            if (loader.IsChangingScene || (Time.unscaledTimeAsDouble < _clientBoatCutsceneUntil && IsClientLobbyMoveRunning()))
            {
                _deferredClientTransition = tr;
                _log.LogInfo($"[SceneSync] Client busy/sailing — queued transition to {tr.SceneName}");
                return;
            }
            _applyingRemoteTransition = true;
            _approvedLocalTravelTarget = string.Empty;
            _clientBoatCutsceneUntil = 0;
            ClearTravelVotes();
            ClearStaleGuideUiBeforeSceneChange();
            Bootstrap.CoopRuntimeBehaviour.Instance?.CloseLobbyModal();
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

[HarmonyPatch(typeof(MoveSceneElement), nameof(MoveSceneElement.OnClick))]
internal static class MoveSceneElementClickGatePatch
{
    private static bool Prefix(MoveSceneElement __instance) =>
        SceneSyncController.Instance?.AllowMoveSceneElementClick(__instance) ?? true;
}

/// <summary>
/// Quality-of-life fix for Dave the Diver's SaveLoadPopup: clicking an already-focused save slot
/// (double-click / second click) OR clicking the bottom OK button now loads/saves with the mouse
/// instead of requiring [Space] only!
/// </summary>
[HarmonyPatch(typeof(SaveLoadPopupCell), "OnPointerClick")]
internal static class SaveLoadPopupCellMouseLoadPatch
{
    private static void Postfix(SaveLoadPopupCell __instance, IScrollerCellData prevFocused)
    {
        try
        {
            if (__instance == null || __instance.Data == null) return;
            if (!ReferenceEquals(prevFocused, __instance.Data)) return;
            if (__instance.parent is SaveLoadPopup popup)
            {
                var tr = Traverse.Create(popup);
                if (tr.Field("m_CanDoAction").GetValue<bool>() && tr.Method("CanLoadOrSave").GetValue<bool>())
                    tr.Method("OnOK").GetValue();
            }
        }
        catch { }
    }
}

[HarmonyPatch(typeof(SaveLoadPopup), nameof(SaveLoadPopup.Show), new Type[0])]
internal static class SaveLoadPopupOkButtonMousePatch
{
    private static void Postfix(SaveLoadPopup __instance)
    {
        try
        {
            if (__instance == null) return;
            var okGo = Traverse.Create(__instance).Field("m_ButtonOK").GetValue<GameObject>();
            if (okGo == null) return;
            if (okGo.GetComponent<Graphic>() == null)
            {
                var rayImg = okGo.AddComponent<Image>();
                rayImg.color = new Color(1f, 1f, 1f, 0.001f);
                rayImg.raycastTarget = true;
            }
            var btn = okGo.GetComponent<Button>() ?? okGo.AddComponent<Button>();
            btn.onClick.RemoveAllListeners();
            btn.onClick.AddListener(() =>
            {
                try
                {
                    var tr = Traverse.Create(__instance);
                    if (tr.Field("m_CanDoAction").GetValue<bool>() && tr.Method("CanLoadOrSave").GetValue<bool>())
                        tr.Method("OnOK").GetValue();
                }
                catch { }
            });
        }
        catch { }
    }
}
