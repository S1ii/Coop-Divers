using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Plugin.UI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes DayManager phase progression, EXACT LOCKSTEP VOTE-TO-ADVANCE Dialogues &amp; Choices
/// (typewriter fast-reveal stays local; advancing lines/sub-messages syncs exact (bundleId, lineIdx, msgIdx)
/// so Host &amp; Client can NEVER drift by even 1 line; real ChoiceDialoguePanel clicks resolve to ONE
/// deterministic decision with zero softlocks), ScenarioManager cutscenes, scene-embedded TimelineControllers,
/// sub-branch-safe TutorialManager progression, MissionManager accepts, and Stealth GameOver/Restart.
/// </summary>
public sealed class StorySyncController
{
    public static StorySyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private bool _applyingRemote;

    // Vote-to-advance state for dialogues, skips, and choices
    private readonly HashSet<ushort> _dialogueAdvanceVotes = new();
    private readonly HashSet<ushort> _dialogueSkipVotes = new();
    private readonly Dictionary<ushort, int> _dialogueChoiceVotes = new();
    private bool _wasDialoguePlaying;

    // Real ChoiceDialoguePanel button interception (works across mouse, keyboard, gamepad & 2-4+ choices)
    private ChoiceDialoguePanel? _activeChoicePanel;
    private readonly Dictionary<int, Button.ButtonClickedEvent> _choiceOriginalClicks = new();

    // Deferred remote scenario & timeline playback (deduplicates async/auto-triggered cutscenes & additive scenes!)
    private readonly Dictionary<string, double> _recentlyStartedScenarios = new(StringComparer.Ordinal);
    private readonly List<(string BundleId, double ExecuteAt)> _pendingRemoteScenarios = new();
    private readonly Dictionary<string, double> _recentlyStartedSceneTimelines = new(StringComparer.Ordinal);
    private readonly List<(string ObjName, double ExecuteAt)> _pendingRemoteSceneTimelines = new();
    private readonly Dictionary<int, double> _recentlyPlayedTimelines = new();
    private readonly List<(int Tid, double ExecuteAt)> _pendingRemoteTimelines = new();

    public string ActiveVoteBanner { get; private set; } = string.Empty;

    public StorySyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        ClearAllState();
    }

    public void OnSceneReset() => ClearAllState();

    public void OnPeerLeft(PeerId peer)
    {
        _dialogueAdvanceVotes.Remove(peer.Value);
        _dialogueSkipVotes.Remove(peer.Value);
        _dialogueChoiceVotes.Remove(peer.Value);

        if (_session != null && _session.Role == SessionRole.Host && _session.IsConnected)
        {
            int required = CountPeersInSameScene();
            if (_dialogueChoiceVotes.Count > 0 && _dialogueChoiceVotes.Count >= required)
            {
                ResolveAndExecuteHostChoice();
                return;
            }
            if (_dialogueSkipVotes.Count > 0 && _dialogueSkipVotes.Count >= required)
            {
                _session.BroadcastAll(new DialogueSyncPacket { Action = 3 }, DeliveryChannel.ReliableOrdered);
                ExecuteDialogueSkipLocal();
                return;
            }
            if (_dialogueAdvanceVotes.Count > 0 && _dialogueAdvanceVotes.Count >= required)
            {
                ExecuteHostAdvanceAndBroadcastState();
                return;
            }
        }
        RecomputeVoteBanner();
    }

    private void ClearAllState()
    {
        ClearVotes();
        _activeChoicePanel = null;
        _choiceOriginalClicks.Clear();
        _pendingRemoteScenarios.Clear();
        _pendingRemoteSceneTimelines.Clear();
        _pendingRemoteTimelines.Clear();
    }

    private void ClearVotes()
    {
        _dialogueAdvanceVotes.Clear();
        _dialogueSkipVotes.Clear();
        _dialogueChoiceVotes.Clear();
        ActiveVoteBanner = string.Empty;
    }

    public bool IsAnyDialogueOrScenarioActive()
    {
        try
        {
            if (Singleton<DialogueManager>.hasInstance && IsDialogueActuallyActive(Singleton<DialogueManager>.Instance))
                return true;
            if (Singleton<ScenarioManager>.hasInstance && Singleton<ScenarioManager>.Instance.IsPlaying)
                return true;
        }
        catch { }
        return false;
    }

    private static bool IsDialogueActuallyActive(DialogueManager? dm)
    {
        if (dm == null) return false;
        if (dm.IsPlaying) return true;
        try
        {
            // Base-game ScenarioFinish() invokes m_OnNextFinish (starting next dialogue & setting IsPlaying=true),
            // then immediately sets IsPlaying=false on the next line! m_CurrentBundle != null is the true state.
            return Traverse.Create(dm).Field("m_CurrentBundle").GetValue() != null;
        }
        catch { return false; }
    }

    private static bool IsAnyChoicePanelActive(DialogueManager dm)
    {
        try
        {
            if (dm.choiceDialoguePanel != null && dm.choiceDialoguePanel.gameObject.activeSelf) return true;
            if (dm.normalChoiceDialoguePanel != null && dm.normalChoiceDialoguePanel.gameObject.activeSelf) return true;
            if (dm.imageChoiceDialoguePanel != null && dm.imageChoiceDialoguePanel.gameObject.activeSelf) return true;
            if (dm.deliveryDialoguePanel != null && dm.deliveryDialoguePanel.gameObject.activeSelf) return true;
            if (dm.requestMissionDialoguePanel != null && dm.requestMissionDialoguePanel.gameObject.activeSelf) return true;
        }
        catch { }
        return false;
    }

    private static bool IsContinueDialogueNoOp(DialogueManager dm, out BaseDialogue? activePanel)
    {
        activePanel = null;
        try
        {
            if (IsAnyChoicePanelActive(dm)) return true;
            var tr = Traverse.Create(dm);
            var bundle = tr.Field("m_CurrentBundle").GetValue<DialogueBundle>();
            var list = tr.Field("m_CurrentDialogues").GetValue<List<DialogueInfo>>();
            int idx = tr.Field("m_CurrentDialogueIndex").GetValue<int>();
            if (bundle == null || list == null || idx < 0 || idx >= list.Count) return true;
            if (bundle.branchMode && idx == list.Count - 1) return true;
            if (dm.dialogueFadeImage != null && dm.dialogueFadeImage.alpha > 0f) return true;

            activePanel = tr.Field("current").GetValue<BaseDialogue>();
            if (activePanel == null)
                activePanel = tr.Method("GetDialogue", list[idx].alignType).GetValue<BaseDialogue>();
            if (activePanel == null || activePanel.IsForceStay) return true;
            if (activePanel is DialoguePanel dp)
            {
                var dtr = Traverse.Create(dp);
                if (dtr.Field("m_IsPlayTimeFlow").GetValue<bool>() || dtr.Field("m_IsHoldingText").GetValue<bool>())
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    private static (string BundleId, int LineIdx, int MsgIdx, bool Active) CaptureDialogueState(DialogueManager? dm)
    {
        if (dm == null || !IsDialogueActuallyActive(dm))
            return (string.Empty, -1, -1, false);
        try
        {
            var tr = Traverse.Create(dm);
            string bundleId = dm.CurrentBundleID ?? string.Empty;
            int lineIdx = tr.Field("m_CurrentDialogueIndex").GetValue<int>();
            int msgIdx = -1;
            var cur = tr.Field("current").GetValue<BaseDialogue>();
            if (cur is DialoguePanel dp)
                msgIdx = Traverse.Create(dp).Field("m_MsgsIndex").GetValue<int>();
            return (bundleId, lineIdx, msgIdx, true);
        }
        catch { return (string.Empty, -1, -1, false); }
    }

    public void Tick()
    {
        double now = Time.unscaledTimeAsDouble;

        bool playing = Singleton<DialogueManager>.hasInstance && IsDialogueActuallyActive(Singleton<DialogueManager>.Instance);
        if (!playing && _wasDialoguePlaying)
            ClearVotes();
        _wasDialoguePlaying = playing;

        // Self-healing deadlock guard: if Host is waiting on Client's advance/skip vote while Client is NOT
        // in any dialogue (e.g., Client finished 1 frame earlier), auto-confirm so Host is NEVER softlocked!
        if (!playing && _session != null && _session.IsConnected && _session.Role == SessionRole.Client)
        {
            ushort myId = _session.LocalPeerId.Value;
            if (_dialogueAdvanceVotes.Count > 0 && !_dialogueAdvanceVotes.Contains(myId))
            {
                _dialogueAdvanceVotes.Add(myId);
                _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = myId }, DeliveryChannel.ReliableOrdered);
                ClearVotes();
            }
            else if (_dialogueSkipVotes.Count > 0 && !_dialogueSkipVotes.Contains(myId))
            {
                _dialogueSkipVotes.Add(myId);
                _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = -myId, BundleId = "SKIP" }, DeliveryChannel.ReliableOrdered);
                ClearVotes();
            }
        }

        ProcessPendingRemoteScenarios(now);
        ProcessPendingRemoteSceneTimelines(now);
        ProcessPendingRemoteTimelines(now);
    }

    private void ProcessPendingRemoteTimelines(double now)
    {
        if (_pendingRemoteTimelines.Count == 0) return;
        for (int i = _pendingRemoteTimelines.Count - 1; i >= 0; i--)
        {
            var item = _pendingRemoteTimelines[i];
            if (now < item.ExecuteAt) continue;
            _pendingRemoteTimelines.RemoveAt(i);

            try
            {
                if (_recentlyPlayedTimelines.TryGetValue(item.Tid, out double lastAt) && now - lastAt < 12.0)
                    continue;
                if (TimelineManager.Instance == null) continue;
                var cur = TimelineManager.Instance.currentTimeline;
                if (cur != null && cur.TimelineID == item.Tid)
                    continue;
                if (cur != null)
                    continue; // Another timeline is already active locally

                // Never double-load an AdditiveScene cutscene if its scene is already loaded!
                if (Singleton<DataManager>.hasInstance)
                {
                    var cs = Singleton<DataManager>.Instance.GetCutScene(item.Tid);
                    if (cs != null && (TimelineManager.TimelineType)cs.TimelineType == TimelineManager.TimelineType.AdditiveScene
                        && !string.IsNullOrEmpty(cs.ResourceName))
                    {
                        var existingScene = SceneManager.GetSceneByName(cs.ResourceName);
                        if (existingScene.IsValid() && existingScene.isLoaded)
                            continue;
                    }
                }

                _recentlyPlayedTimelines[item.Tid] = now;
                _applyingRemote = true;
                try
                {
                    TimelineManager.Instance.Play(item.Tid, null, null);
                    _log.LogInfo($"[StorySync] Triggered remote Timeline tid={item.Tid}");
                }
                finally { _applyingRemote = false; }
            }
            catch { }
        }
    }

    private void ProcessPendingRemoteScenarios(double now)
    {
        if (_pendingRemoteScenarios.Count == 0) return;
        for (int i = _pendingRemoteScenarios.Count - 1; i >= 0; i--)
        {
            var item = _pendingRemoteScenarios[i];
            if (now < item.ExecuteAt) continue;
            _pendingRemoteScenarios.RemoveAt(i);

            try
            {
                if (!Singleton<ScenarioManager>.hasInstance) continue;
                if (_recentlyStartedScenarios.TryGetValue(item.BundleId, out double lastAt) && now - lastAt < 4.5)
                    continue;

                var sm = Singleton<ScenarioManager>.Instance;
                var cachedId = Traverse.Create(sm).Field("log_cached_played_dialogID").GetValue<string>();
                if (sm.IsPlaying && string.Equals(cachedId, item.BundleId, StringComparison.Ordinal))
                    continue;
                if (sm.IsPlaying)
                    continue;

                _recentlyStartedScenarios[item.BundleId] = now;
                _applyingRemote = true;
                try
                {
                    sm.StartScenario(item.BundleId, null);
                    _log.LogInfo($"[StorySync] Triggered remote scene scenario/animation: {item.BundleId}");
                }
                finally { _applyingRemote = false; }
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[StorySync] Remote scenario '{item.BundleId}' skipped: {ex.Message}");
            }
        }
    }

    private void ProcessPendingRemoteSceneTimelines(double now)
    {
        if (_pendingRemoteSceneTimelines.Count == 0) return;
        for (int i = _pendingRemoteSceneTimelines.Count - 1; i >= 0; i--)
        {
            var item = _pendingRemoteSceneTimelines[i];
            if (now < item.ExecuteAt) continue;
            _pendingRemoteSceneTimelines.RemoveAt(i);

            try
            {
                if (_recentlyStartedSceneTimelines.TryGetValue(item.ObjName, out double lastAt) && now - lastAt < 4.5)
                    continue;
                if (TimelineManager.Instance == null) continue;
                var cur = TimelineManager.Instance.currentTimeline;
                if (cur != null && string.Equals(cur.gameObject.name, item.ObjName, StringComparison.Ordinal))
                    continue;

                TimelineController? found = null;
                foreach (var tc in UnityEngine.Object.FindObjectsByType<TimelineController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (tc != null && string.Equals(tc.gameObject.name, item.ObjName, StringComparison.Ordinal))
                    {
                        found = tc;
                        break;
                    }
                }
                if (found == null) continue;

                _recentlyStartedSceneTimelines[item.ObjName] = now;
                _applyingRemote = true;
                try
                {
                    TimelineManager.Instance.PlayController(found, null, 0);
                    _log.LogInfo($"[StorySync] Triggered remote scene TimelineController: {item.ObjName}");
                }
                finally { _applyingRemote = false; }
            }
            catch { }
        }
    }

    private int CountPeersInSameScene()
    {
        if (_session == null || !_session.IsConnected) return 1;
        string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
        int count = 0;
        foreach (var p in _session.Peers.Values)
        {
            if (string.IsNullOrEmpty(p.CurrentScene) || p.CurrentScene == activeScene)
                count++;
        }
        return Math.Max(1, count);
    }

    private void RecomputeVoteBanner()
    {
        if (_session == null || !_session.IsConnected || _session.Peers.Count <= 1)
        {
            ActiveVoteBanner = string.Empty;
            return;
        }

        int baseTotal = CountPeersInSameScene();
        ushort myId = _session.LocalPeerId.Value;

        if (_dialogueChoiceVotes.Count > 0)
        {
            bool iVoted = _dialogueChoiceVotes.TryGetValue(myId, out int myChoice);
            int total = Math.Max(baseTotal, Math.Max(_dialogueChoiceVotes.Count + (iVoted ? 0 : 1), 2));
            if (iVoted)
            {
                ActiveVoteBanner = CoopLocalization.F("fmt_wait_choice", myChoice + 1, _dialogueChoiceVotes.Count, total);
            }
            else
            {
                int otherPick = 0;
                foreach (var kv in _dialogueChoiceVotes) { otherPick = kv.Value; break; }
                ActiveVoteBanner = CoopLocalization.F("fmt_teammate_choice", otherPick + 1, _dialogueChoiceVotes.Count, total);
            }
            return;
        }

        if (_dialogueSkipVotes.Count > 0)
        {
            bool iVoted = _dialogueSkipVotes.Contains(myId);
            int total = Math.Max(baseTotal, Math.Max(_dialogueSkipVotes.Count + (iVoted ? 0 : 1), 2));
            ActiveVoteBanner = iVoted
                ? CoopLocalization.F("fmt_wait_skip", _dialogueSkipVotes.Count, total)
                : CoopLocalization.F("fmt_teammate_skip", _dialogueSkipVotes.Count, total);
            return;
        }

        if (_dialogueAdvanceVotes.Count > 0)
        {
            bool iVoted = _dialogueAdvanceVotes.Contains(myId);
            int total = Math.Max(baseTotal, Math.Max(_dialogueAdvanceVotes.Count + (iVoted ? 0 : 1), 2));
            ActiveVoteBanner = iVoted
                ? CoopLocalization.F("fmt_wait_teammate", _dialogueAdvanceVotes.Count, total)
                : CoopLocalization.F("fmt_teammate_ready_space", _dialogueAdvanceVotes.Count, total);
            return;
        }

        ActiveVoteBanner = string.Empty;
    }

    public bool AllowOrSyncDayAdvance()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return true;
        if (_session.Role == SessionRole.Host)
        {
            if (SingletonNoMono<DayManager>.hasInstance)
            {
                var dm = SingletonNoMono<DayManager>.Instance;
                _session.BroadcastAll(new DayStateSyncPacket
                {
                    DayTimeState = (int)dm.CurrentTimeState
                }, DeliveryChannel.ReliableOrdered);
            }
            return true;
        }
        return false;
    }

    public bool AllowOrSyncDialogueContinue()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;
        if (Bootstrap.SilentBackgroundMode.IsActive)
        {
            if (_session.Role == SessionRole.Host)
                _session.BroadcastAll(new DialogueSyncPacket { Action = 1 }, DeliveryChannel.ReliableOrdered);
            return true;
        }

        if (!Singleton<DialogueManager>.hasInstance)
            return true;
        var dm = Singleton<DialogueManager>.Instance;

        // CRITICAL #1: Never cast a bogus advance vote when ContinueDialogue() is a base-game NO-OP
        // (e.g., while a ChoiceDialoguePanel is open or fading in on the last branch line)!
        if (IsContinueDialogueNoOp(dm, out var activePanel))
            return true;

        // CRITICAL #2: Pressing [Space] while text is still typing ONLY reveals the current line locally!
        // Never treat local typewriter fast-reveal as a co-op advance vote — that's what caused 1-line drift!
        if (activePanel != null && activePanel.IsTexting)
            return true;

        int required = CountPeersInSameScene();
        if (required <= 1) return true;

        ushort myId = _session.LocalPeerId.Value;
        _dialogueAdvanceVotes.Add(myId);

        if (_session.Role == SessionRole.Host)
        {
            if (_dialogueAdvanceVotes.Count >= required)
            {
                ExecuteHostAdvanceAndBroadcastState();
                return false; // Already executed atomically inside ExecuteHostAdvanceAndBroadcastState!
            }
            _session.BroadcastAll(new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = myId }, DeliveryChannel.ReliableOrdered);
            RecomputeVoteBanner();
            return false;
        }

        _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = myId }, DeliveryChannel.ReliableOrdered);
        RecomputeVoteBanner();
        return false;
    }

    /// <summary>
    /// Advances Host's dialogue by EXACTLY 1 real line/sub-message (first finishing any typewriter animation),
    /// then broadcasts Host's resulting (bundleId, lineIdx, msgIdx, active) so Clients snap to the EXACT same line!
    /// </summary>
    private void ExecuteHostAdvanceAndBroadcastState()
    {
        ClearVotes();
        if (_session == null || !Singleton<DialogueManager>.hasInstance) return;
        var dm = Singleton<DialogueManager>.Instance;
        if (!IsDialogueActuallyActive(dm)) return;

        if (!dm.IsPlaying)
            try { Traverse.Create(dm).Property("IsPlaying").SetValue(true); } catch { }

        _applyingRemote = true;
        try
        {
            if (!IsContinueDialogueNoOp(dm, out var panel) && panel != null)
            {
                if (panel.IsTexting)
                    Traverse.Create(dm).Method("ContinueDialogue").GetValue();
                Traverse.Create(dm).Method("ContinueDialogue").GetValue();
            }
        }
        catch { }
        finally { _applyingRemote = false; }

        var st = CaptureDialogueState(dm);
        string statePayload = $"{st.BundleId}|{st.LineIdx}|{st.MsgIdx}|{(st.Active ? 1 : 0)}";
        _session.BroadcastAll(new DialogueSyncPacket { Action = 1, BundleId = statePayload }, DeliveryChannel.ReliableOrdered);
    }

    public bool AllowOrSyncDialogueSkip()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;
        if (Bootstrap.SilentBackgroundMode.IsActive)
        {
            if (_session.Role == SessionRole.Host)
                _session.BroadcastAll(new DialogueSyncPacket { Action = 3 }, DeliveryChannel.ReliableOrdered);
            return true;
        }

        int required = CountPeersInSameScene();
        if (required <= 1) return true;

        ushort myId = _session.LocalPeerId.Value;
        _dialogueSkipVotes.Add(myId);

        if (_session.Role == SessionRole.Host)
        {
            if (_dialogueSkipVotes.Count >= required)
            {
                ClearVotes();
                _session.BroadcastAll(new DialogueSyncPacket { Action = 3 }, DeliveryChannel.ReliableOrdered);
                return true;
            }
            _session.BroadcastAll(new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = -myId, BundleId = "SKIP" }, DeliveryChannel.ReliableOrdered);
            RecomputeVoteBanner();
            return false;
        }

        _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = -myId, BundleId = "SKIP" }, DeliveryChannel.ReliableOrdered);
        RecomputeVoteBanner();
        return false;
    }

    /// <summary>
    /// Wraps EVERY real ChoiceDialoguePanel button click (mouse, keyboard Enter/Space, gamepad, 2/3/4 choices)
    /// so players ALWAYS vote and execute ONE deterministic unified choice (zero softlocks!).
    /// </summary>
    public void WrapChoiceButtons(ChoiceDialoguePanel panel, ScenarioButtonInfo? buttonInfo)
    {
        if (panel == null || buttonInfo == null || panel.chocieButtonPanel == null)
            return;

        _activeChoicePanel = panel;
        _choiceOriginalClicks.Clear();
        _dialogueChoiceVotes.Clear();
        _dialogueAdvanceVotes.Clear();
        _dialogueSkipVotes.Clear();
        RecomputeVoteBanner();

        int count = Math.Min(buttonInfo.checkChoiceList.Count, panel.chocieButtonPanel.Count);
        for (int i = 0; i < count; i++)
        {
            var btnPanel = panel.chocieButtonPanel[i];
            if (btnPanel == null || btnPanel.choiceButton == null) continue;

            var originalOnClick = btnPanel.choiceButton.onClick;
            _choiceOriginalClicks[i] = originalOnClick;

            int capturedIdx = i;
            var wrapped = new Button.ButtonClickedEvent();
            wrapped.AddListener(() => OnLocalChoiceClicked(panel, capturedIdx));
            btnPanel.choiceButton.onClick = wrapped;
        }
    }

    private void OnLocalChoiceClicked(ChoiceDialoguePanel panel, int choiceIndex)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Peers.Count <= 1 || Bootstrap.SilentBackgroundMode.IsActive)
        {
            ExecuteDialogueChoiceLocal(choiceIndex);
            return;
        }

        int required = CountPeersInSameScene();
        if (required <= 1)
        {
            ExecuteDialogueChoiceLocal(choiceIndex);
            return;
        }

        try
        {
            SoundConfigManager.commonButtonClick?.PlaySound();
            if (panel != null && panel.gameObject.activeInHierarchy)
                panel.OnFocusButton(choiceIndex);
        }
        catch { }

        ushort myId = _session.LocalPeerId.Value;
        _dialogueChoiceVotes[myId] = choiceIndex;

        if (_session.Role == SessionRole.Host)
        {
            if (_dialogueChoiceVotes.Count >= required)
            {
                ResolveAndExecuteHostChoice();
                return;
            }
            _session.BroadcastAll(new DialogueChoicePacket { ChoiceIndex = choiceIndex, IsAdvanceVote = false, BundleId = $"VOTE:{myId}" }, DeliveryChannel.ReliableOrdered);
            RecomputeVoteBanner();
            return;
        }

        _session.SendTo(PeerId.Host, new DialogueChoicePacket { ChoiceIndex = choiceIndex, IsAdvanceVote = false, BundleId = $"VOTE:{myId}" }, DeliveryChannel.ReliableOrdered);
        RecomputeVoteBanner();
    }

    private void ResolveAndExecuteHostChoice()
    {
        if (_session == null) return;

        // Deterministic single-decision consensus: majority wins; on 1:1 tie Host's choice wins so NO softlock can EVER occur!
        var counts = new Dictionary<int, int>();
        foreach (var pick in _dialogueChoiceVotes.Values)
        {
            counts.TryGetValue(pick, out int c);
            counts[pick] = c + 1;
        }

        int hostPick = _dialogueChoiceVotes.TryGetValue(PeerId.Host.Value, out int hp) ? hp : 0;
        int winningChoice = hostPick;
        int bestCount = -1;
        foreach (var kv in counts)
        {
            if (kv.Value > bestCount || (kv.Value == bestCount && kv.Key == hostPick))
            {
                bestCount = kv.Value;
                winningChoice = kv.Key;
            }
        }

        if (counts.Count > 1)
        {
            _session.SendChat(CoopLocalization.F("fmt_split_choice", winningChoice + 1));
        }

        _session.BroadcastAll(new DialogueChoicePacket
        {
            ChoiceIndex = winningChoice,
            IsAdvanceVote = false,
            BundleId = "EXEC"
        }, DeliveryChannel.ReliableOrdered);
        ExecuteDialogueChoiceLocal(winningChoice);
    }

    public void NotifyScenarioStarted(string? bundleId)
    {
        if (_applyingRemote || string.IsNullOrEmpty(bundleId) || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return;

        double now = Time.unscaledTimeAsDouble;
        _recentlyStartedScenarios[bundleId] = now;

        var pkt = new StoryEventPacket { Kind = 7, BundleId = bundleId };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifySceneTimelinePlayed(TimelineController? controller, int tid)
    {
        if (_applyingRemote || controller == null || tid > 0 || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return;

        string objName = controller.gameObject.name;
        if (string.IsNullOrEmpty(objName)) return;

        _recentlyStartedSceneTimelines[objName] = Time.unscaledTimeAsDouble;
        var pkt = new StoryEventPacket { Kind = 8, BundleId = objName };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyMissionAccepted(int missionId)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host)
            return;
        _session.BroadcastAll(new MissionSyncPacket { MissionTid = missionId, State = 1 }, DeliveryChannel.ReliableOrdered);
    }

    /// <summary>
    /// Broadcasts ONLY when TutorialManager.CurrentStep actually transitioned to a strictly NEW step!
    /// Never broadcasts sub-branch advances within the same step (prevents double-advancing and killing the Sushi Bar arrow!).
    /// </summary>
    public void NotifyTutorialStepAdvanced(TutorialStep newCurrentStep)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected)
            return;
        var pkt = new StoryEventPacket { Kind = 2, BundleId = newCurrentStep.ToString() };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyTimelinePlayed(int tid)
    {
        if (tid > 0)
            _recentlyPlayedTimelines[tid] = Time.unscaledTimeAsDouble;
        if (_applyingRemote || _session == null || !_session.IsConnected || tid <= 0)
            return;
        var pkt = new TimelineSyncPacket { TimelineTid = tid, Action = 0 };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyTimelineSkipped()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected)
            return;
        var pkt = new TimelineSyncPacket { TimelineTid = 0, Action = 2 };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyStealthEvent(byte kind)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return;
        var pkt = new StoryEventPacket { Kind = kind, BundleId = "Stealth" };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    private void ExecuteClientDialogueAdvanceToHostState(string statePayload)
    {
        ClearVotes();
        if (!Singleton<DialogueManager>.hasInstance) return;
        var dm = Singleton<DialogueManager>.Instance;
        if (!IsDialogueActuallyActive(dm)) return;

        if (!dm.IsPlaying)
            try { Traverse.Create(dm).Property("IsPlaying").SetValue(true); } catch { }
        if (dm.dialogueFadeImage != null && dm.dialogueFadeImage.alpha > 0f)
            try { dm.ForceHideFade(); } catch { }

        string targetBundle = string.Empty;
        int targetLine = -1;
        int targetMsg = -1;
        bool hostActive = true;
        bool hasExactTarget = false;

        if (!string.IsNullOrEmpty(statePayload))
        {
            var parts = statePayload.Split('|');
            if (parts.Length >= 4
                && int.TryParse(parts[1], out targetLine)
                && int.TryParse(parts[2], out targetMsg))
            {
                targetBundle = parts[0];
                hostActive = parts[3] == "1";
                hasExactTarget = true;
            }
        }

        _applyingRemote = true;
        try
        {
            if (!hasExactTarget)
            {
                if (!IsContinueDialogueNoOp(dm, out var p) && p != null)
                {
                    if (p.IsTexting) Traverse.Create(dm).Method("ContinueDialogue").GetValue();
                    Traverse.Create(dm).Method("ContinueDialogue").GetValue();
                }
                return;
            }

            // Advance Client cleanly to match Host's exact line WITHOUT EVER overshooting across bundle boundaries!
            for (int step = 0; step < 6; step++)
            {
                var cur = CaptureDialogueState(dm);
                if (!cur.Active) break;

                if (hostActive)
                {
                    if (!string.IsNullOrEmpty(targetBundle) && cur.BundleId == targetBundle)
                    {
                        // Already at or past Host's exact line/sub-message -> STOP!
                        if (cur.LineIdx > targetLine) break;
                        if (cur.LineIdx == targetLine && (targetMsg < 0 || cur.MsgIdx >= targetMsg)) break;
                    }
                    else if (step >= 1)
                    {
                        // Different bundle (e.g. transitioning between bundles) -> NEVER advance more than 1 step!
                        break;
                    }
                }
                else if (step >= 2)
                {
                    break;
                }

                if (IsContinueDialogueNoOp(dm, out var activePanel)) break;
                if (activePanel != null && activePanel.IsTexting)
                    Traverse.Create(dm).Method("ContinueDialogue").GetValue();
                Traverse.Create(dm).Method("ContinueDialogue").GetValue();
            }
        }
        catch { }
        finally { _applyingRemote = false; }
    }

    private void ExecuteDialogueSkipLocal()
    {
        ClearVotes();
        if (!Singleton<DialogueManager>.hasInstance) return;
        var dm = Singleton<DialogueManager>.Instance;
        if (!IsDialogueActuallyActive(dm)) return;
        _applyingRemote = true;
        try { dm.OnSkip(); }
        catch { }
        finally { _applyingRemote = false; }
    }

    private void ExecuteDialogueChoiceLocal(int choiceIndex)
    {
        Button.ButtonClickedEvent? orig = null;
        if (!_choiceOriginalClicks.TryGetValue(choiceIndex, out orig))
        {
            foreach (var kv in _choiceOriginalClicks)
            {
                orig = kv.Value;
                break;
            }
        }

        ClearVotes();
        _activeChoicePanel = null;
        _choiceOriginalClicks.Clear();

        _applyingRemote = true;
        try
        {
            if (orig != null)
            {
                orig.Invoke();
            }
            else if (Singleton<DialogueManager>.hasInstance)
            {
                Traverse.Create(Singleton<DialogueManager>.Instance).Method("ScenarioFinish", choiceIndex).GetValue();
            }

            if (Singleton<DialogueManager>.hasInstance)
            {
                var dm = Singleton<DialogueManager>.Instance;
                if (dm != null && !dm.IsPlaying && Traverse.Create(dm).Field("m_CurrentBundle").GetValue() != null)
                    try { Traverse.Create(dm).Property("IsPlaying").SetValue(true); } catch { }
            }
        }
        catch (Exception ex) { _log.LogWarning($"[StorySync] Choice execute failed: {ex.Message}"); }
        finally { _applyingRemote = false; }
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case DayStateSyncPacket day when _session.Role == SessionRole.Client:
                if (SingletonNoMono<DayManager>.hasInstance)
                {
                    _applyingRemote = true;
                    try { SingletonNoMono<DayManager>.Instance.SetTimeState((DayTimeState)day.DayTimeState); }
                    finally { _applyingRemote = false; }
                }
                break;

            case DialogueSyncPacket dlg when _session.Role == SessionRole.Client:
                if (dlg.Action == 1) ExecuteClientDialogueAdvanceToHostState(dlg.BundleId);
                else if (dlg.Action == 3) ExecuteDialogueSkipLocal();
                break;

            case MissionSyncPacket mis when _session.Role == SessionRole.Client:
                if (Singleton<MissionManager>.hasInstance && mis.State == 1)
                {
                    _applyingRemote = true;
                    try { Singleton<MissionManager>.Instance.AcceptMission(mis.MissionTid); }
                    finally { _applyingRemote = false; }
                }
                break;

            case StoryEventPacket ev:
                if (ev.Kind == 2 && SingletonNoMono<TutorialManager>.hasInstance
                    && Enum.TryParse<TutorialStep>(ev.BundleId, out var targetStep))
                {
                    if (_session.Role == SessionRole.Host)
                        _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
                    var tm = SingletonNoMono<TutorialManager>.Instance;
                    _applyingRemote = true;
                    try
                    {
                        // Strictly `< targetStep` (NEVER `<=`!) so sub-branches inside targetStep (like the Sushi Bar arrow!) are NEVER double-fired!
                        int safety = 0;
                        while (tm.CurrentStep < targetStep && !tm.TutorialAllDone && safety++ < 8)
                        {
                            var before = tm.CurrentStep;
                            tm.ProceedTutorial(before);
                            if (tm.CurrentStep == before) break;
                        }
                    }
                    finally { _applyingRemote = false; }
                }
                else if (ev.Kind == 3 && Singleton<StealthContentsManager>.hasInstance)
                {
                    if (_session.Role == SessionRole.Host)
                        _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
                    _applyingRemote = true;
                    try { Singleton<StealthContentsManager>.Instance.GameOver(); }
                    finally { _applyingRemote = false; }
                }
                else if (ev.Kind == 4 && Singleton<StealthContentsManager>.hasInstance)
                {
                    if (_session.Role == SessionRole.Host)
                        _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
                    _applyingRemote = true;
                    try { Singleton<StealthContentsManager>.Instance.RestartGame(); }
                    finally { _applyingRemote = false; }
                }
                else if (ev.Kind == 7 && !string.IsNullOrEmpty(ev.BundleId))
                {
                    if (_session.Role == SessionRole.Host)
                        _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
                    double now = Time.unscaledTimeAsDouble;
                    if (!_recentlyStartedScenarios.TryGetValue(ev.BundleId, out double lastAt) || now - lastAt >= 4.5)
                        _pendingRemoteScenarios.Add((ev.BundleId, now + 0.22));
                }
                else if (ev.Kind == 8 && !string.IsNullOrEmpty(ev.BundleId))
                {
                    if (_session.Role == SessionRole.Host)
                        _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
                    double now = Time.unscaledTimeAsDouble;
                    if (!_recentlyStartedSceneTimelines.TryGetValue(ev.BundleId, out double lastAt) || now - lastAt >= 4.5)
                        _pendingRemoteSceneTimelines.Add((ev.BundleId, now + 0.15));
                }
                break;

            case TimelineSyncPacket tl:
                if (_session.Role == SessionRole.Host)
                    _session.BroadcastExcept(from, tl, DeliveryChannel.ReliableOrdered);
                try
                {
                    if (tl.Action == 0 && tl.TimelineTid > 0)
                    {
                        double now = Time.unscaledTimeAsDouble;
                        if (!_recentlyPlayedTimelines.TryGetValue(tl.TimelineTid, out double lastAt) || now - lastAt >= 12.0)
                        {
                            var cur = TimelineManager.Instance?.currentTimeline;
                            if (cur == null || cur.TimelineID != tl.TimelineTid)
                            {
                                // Defer slightly (1.5s in DR_Lobby_Entry, 0.75s elsewhere) so async LoadScene /
                                // PlayableConditionChecker can start the same cutscene natively ONCE without ever
                                // double-loading an AdditiveScene (which destroys singletons & causes a black screen!).
                                string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
                                double delay = activeScene == "DR_Lobby_Entry" ? 1.5 : 0.75;
                                _pendingRemoteTimelines.Add((tl.TimelineTid, now + delay));
                            }
                        }
                    }
                    else if (tl.Action == 2)
                    {
                        _applyingRemote = true;
                        try { TimelineManager.Instance?.currentTimeline?.Skip(); }
                        finally { _applyingRemote = false; }
                    }
                }
                catch { }
                break;

            case DialogueChoicePacket vote:
                HandleDialogueVotePacket(from, vote);
                break;
        }
    }

    private void HandleDialogueVotePacket(PeerId from, DialogueChoicePacket pkt)
    {
        if (_session == null) return;
        int required = CountPeersInSameScene();

        if (pkt.IsAdvanceVote)
        {
            if (pkt.BundleId == "SKIP")
            {
                ushort voter = _session.Role == SessionRole.Host ? from.Value : (ushort)Math.Abs(pkt.ChoiceIndex);
                _dialogueSkipVotes.Add(voter);
                if (_session.Role == SessionRole.Host)
                {
                    if (_dialogueSkipVotes.Count >= required)
                    {
                        _session.BroadcastAll(new DialogueSyncPacket { Action = 3 }, DeliveryChannel.ReliableOrdered);
                        ExecuteDialogueSkipLocal();
                        return;
                    }
                    _session.BroadcastExcept(from, pkt, DeliveryChannel.ReliableOrdered);
                }
                else if (_session.Role == SessionRole.Client)
                {
                    bool clientInDlg = Singleton<DialogueManager>.hasInstance && IsDialogueActuallyActive(Singleton<DialogueManager>.Instance);
                    if (!clientInDlg)
                    {
                        ushort myId = _session.LocalPeerId.Value;
                        _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = -myId, BundleId = "SKIP" }, DeliveryChannel.ReliableOrdered);
                        ClearVotes();
                        return;
                    }
                }
            }
            else
            {
                ushort voter = _session.Role == SessionRole.Host ? from.Value : (ushort)Math.Abs(pkt.ChoiceIndex);
                _dialogueAdvanceVotes.Add(voter);
                if (_session.Role == SessionRole.Host)
                {
                    if (_dialogueAdvanceVotes.Count >= required)
                    {
                        ExecuteHostAdvanceAndBroadcastState();
                        return;
                    }
                    _session.BroadcastExcept(from, pkt, DeliveryChannel.ReliableOrdered);
                }
                else if (_session.Role == SessionRole.Client)
                {
                    bool clientInDlg = Singleton<DialogueManager>.hasInstance && IsDialogueActuallyActive(Singleton<DialogueManager>.Instance);
                    if (!clientInDlg)
                    {
                        ushort myId = _session.LocalPeerId.Value;
                        _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = myId }, DeliveryChannel.ReliableOrdered);
                        ClearVotes();
                        return;
                    }
                }
            }
            RecomputeVoteBanner();
            return;
        }

        // Choice panel vote or final single-decision execution
        if (pkt.BundleId == "EXEC" && _session.Role == SessionRole.Client)
        {
            ExecuteDialogueChoiceLocal(pkt.ChoiceIndex);
            return;
        }

        ushort chooser = from.Value;
        if (pkt.BundleId.StartsWith("VOTE:", StringComparison.Ordinal) && ushort.TryParse(pkt.BundleId.Substring(5), out var parsed))
            chooser = parsed;
        _dialogueChoiceVotes[chooser] = pkt.ChoiceIndex;

        if (_session.Role == SessionRole.Host)
        {
            if (_dialogueChoiceVotes.Count >= required)
            {
                ResolveAndExecuteHostChoice();
                return;
            }
            _session.BroadcastExcept(from, pkt, DeliveryChannel.ReliableOrdered);
        }
        RecomputeVoteBanner();
    }
}

[HarmonyPatch(typeof(DayManager), nameof(DayManager.ProceedTimeState))]
internal static class DayManagerProceedPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowOrSyncDayAdvance() ?? true;
}

[HarmonyPatch(typeof(DialogueManager), "ContinueDialogue")]
internal static class DialogueContinueSyncPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowOrSyncDialogueContinue() ?? true;
}

[HarmonyPatch(typeof(DialogueManager), nameof(DialogueManager.OnSkip))]
internal static class DialogueSkipSyncPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowOrSyncDialogueSkip() ?? true;
}

[HarmonyPatch]
internal static class ScenarioStartSyncPatch
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach (var m in AccessTools.GetDeclaredMethods(typeof(ScenarioManager)))
            if (m.Name == "StartScenarioInternal")
                yield return m;
    }

    private static void Postfix(string dialogueBundleID) =>
        StorySyncController.Instance?.NotifyScenarioStarted(dialogueBundleID);
}

[HarmonyPatch(typeof(MissionManager), nameof(MissionManager.AcceptMission))]
internal static class MissionAcceptSyncPatch
{
    private static void Postfix(int missionID) =>
        StorySyncController.Instance?.NotifyMissionAccepted(missionID);
}

[HarmonyPatch(typeof(TutorialManager), nameof(TutorialManager.ProceedTutorial))]
internal static class TutorialProceedSyncPatch
{
    private static void Prefix(TutorialManager __instance, out TutorialStep __state) =>
        __state = __instance != null ? __instance.CurrentStep : default;

    private static void Postfix(TutorialManager __instance, TutorialStep __state)
    {
        // Only broadcast if TutorialManager ACTUALLY moved to a strictly newer TutorialStep!
        // Sub-branches of the same step (e.g., showing the pink Sushi Bar arrow inside Introduce_Bancho) stay untouched!
        if (__instance != null && __instance.CurrentStep > __state)
            StorySyncController.Instance?.NotifyTutorialStepAdvanced(__instance.CurrentStep);
    }
}

[HarmonyPatch(typeof(ChoiceDialoguePanel), nameof(ChoiceDialoguePanel.SetDialogueEntryList))]
internal static class ChoiceDialogueWrapPatch
{
    private static void Postfix(ChoiceDialoguePanel __instance, ScenarioButtonInfo buttonInfo) =>
        StorySyncController.Instance?.WrapChoiceButtons(__instance, buttonInfo);
}

[HarmonyPatch(typeof(TimelineManager), nameof(TimelineManager.Play),
    new[] { typeof(int), typeof(Action), typeof(Action<bool>), typeof(bool), typeof(Vector3?) })]
internal static class TimelinePlaySyncPatch
{
    private static void Postfix(int tid) =>
        StorySyncController.Instance?.NotifyTimelinePlayed(tid);
}

[HarmonyPatch(typeof(TimelineManager), nameof(TimelineManager.PlayController),
    new[] { typeof(TimelineController), typeof(Action<bool>), typeof(int) })]
internal static class TimelinePlayControllerSyncPatch
{
    private static void Postfix(TimelineController controller, int tid) =>
        StorySyncController.Instance?.NotifySceneTimelinePlayed(controller, tid);
}

[HarmonyPatch(typeof(TimelineController), nameof(TimelineController.Skip))]
internal static class TimelineSkipSyncPatch
{
    private static void Prefix() =>
        StorySyncController.Instance?.NotifyTimelineSkipped();
}

[HarmonyPatch(typeof(StealthContentsManager), nameof(StealthContentsManager.GameOver))]
internal static class StealthGameOverSyncPatch
{
    private static void Postfix() =>
        StorySyncController.Instance?.NotifyStealthEvent(3);
}

[HarmonyPatch(typeof(StealthContentsManager), nameof(StealthContentsManager.RestartGame))]
internal static class StealthRestartSyncPatch
{
    private static void Postfix() =>
        StorySyncController.Instance?.NotifyStealthEvent(4);
}
