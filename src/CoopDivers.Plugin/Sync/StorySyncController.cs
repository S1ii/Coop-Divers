using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Plugin.UI;
using HarmonyLib;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes DayManager phase progression, LOCKSTEP VOTE-TO-ADVANCE Dialogues &amp; Choices
/// (neither Host nor Client skips ahead alone — everyone confirms!), ScenarioManager milestones,
/// MissionManager accepts, TutorialManager steps (with clean intermediate marker cleanup),
/// TimelineManager cutscenes (Play &amp; Skip), and StealthContentsManager GameOver/Restart.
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

    public string ActiveVoteBanner { get; private set; } = string.Empty;

    public StorySyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        ClearVotes();
    }

    public void OnSceneReset() => ClearVotes();

    public void OnPeerLeft(PeerId peer)
    {
        _dialogueAdvanceVotes.Remove(peer.Value);
        _dialogueSkipVotes.Remove(peer.Value);
        _dialogueChoiceVotes.Remove(peer.Value);
        RecomputeVoteBanner();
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
            if (Singleton<DialogueManager>.hasInstance && Singleton<DialogueManager>.Instance.IsPlaying)
                return true;
            if (Singleton<ScenarioManager>.hasInstance && Singleton<ScenarioManager>.Instance.IsPlaying)
                return true;
        }
        catch { }
        return false;
    }

    public void Tick()
    {
        bool playing = Singleton<DialogueManager>.hasInstance && Singleton<DialogueManager>.Instance.IsPlaying;
        if (!playing && _wasDialoguePlaying)
            ClearVotes();
        _wasDialoguePlaying = playing;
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
            bool iVoted = _dialogueChoiceVotes.ContainsKey(myId);
            int total = Math.Max(baseTotal, Math.Max(_dialogueChoiceVotes.Count + (iVoted ? 0 : 1), 2));
            ActiveVoteBanner = iVoted
                ? NativeCoopTheme.L($"Ожидание выбора напарника... ({_dialogueChoiceVotes.Count}/{total})", $"Waiting for teammate's choice... ({_dialogueChoiceVotes.Count}/{total})")
                : NativeCoopTheme.L($"Напарник выбрал вариант — выберите свой ({_dialogueChoiceVotes.Count}/{total})", $"Teammate voted — pick your choice ({_dialogueChoiceVotes.Count}/{total})");
            return;
        }

        if (_dialogueSkipVotes.Count > 0)
        {
            bool iVoted = _dialogueSkipVotes.Contains(myId);
            int total = Math.Max(baseTotal, Math.Max(_dialogueSkipVotes.Count + (iVoted ? 0 : 1), 2));
            ActiveVoteBanner = iVoted
                ? NativeCoopTheme.L($"Ожидание пропуска диалога... ({_dialogueSkipVotes.Count}/{total})", $"Waiting for dialogue skip... ({_dialogueSkipVotes.Count}/{total})")
                : NativeCoopTheme.L($"Напарник хочет пропустить диалог ({_dialogueSkipVotes.Count}/{total})", $"Teammate wants to skip ({_dialogueSkipVotes.Count}/{total})");
            return;
        }

        if (_dialogueAdvanceVotes.Count > 0)
        {
            bool iVoted = _dialogueAdvanceVotes.Contains(myId);
            int total = Math.Max(baseTotal, Math.Max(_dialogueAdvanceVotes.Count + (iVoted ? 0 : 1), 2));
            ActiveVoteBanner = iVoted
                ? NativeCoopTheme.L($"Ожидание напарника... ({_dialogueAdvanceVotes.Count}/{total})", $"Waiting for teammate... ({_dialogueAdvanceVotes.Count}/{total})")
                : NativeCoopTheme.L($"Напарник готов — нажмите [Space] ({_dialogueAdvanceVotes.Count}/{total})", $"Teammate ready — press [Space] ({_dialogueAdvanceVotes.Count}/{total})");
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

        int required = CountPeersInSameScene();
        if (required <= 1) return true;

        ushort myId = _session.LocalPeerId.Value;
        _dialogueAdvanceVotes.Add(myId);

        if (_session.Role == SessionRole.Host)
        {
            if (_dialogueAdvanceVotes.Count >= required)
            {
                ClearVotes();
                _session.BroadcastAll(new DialogueSyncPacket { Action = 1 }, DeliveryChannel.ReliableOrdered);
                return true;
            }
            // Tell clients Host is ready and waiting for them!
            _session.BroadcastAll(new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = myId }, DeliveryChannel.ReliableOrdered);
            RecomputeVoteBanner();
            return false;
        }

        // Client votes to continue -> Host advances everyone once all peers voted!
        _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true, ChoiceIndex = myId }, DeliveryChannel.ReliableOrdered);
        RecomputeVoteBanner();
        return false;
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

    public bool AllowOrSyncDialogueChoice(int choiceIndex)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        int required = CountPeersInSameScene();
        if (required <= 1) return true;

        ushort myId = _session.LocalPeerId.Value;
        _dialogueChoiceVotes[myId] = choiceIndex;

        if (_session.Role == SessionRole.Host)
        {
            if (_dialogueChoiceVotes.Count >= required)
            {
                ClearVotes();
                _session.BroadcastAll(new DialogueChoicePacket { ChoiceIndex = choiceIndex, IsAdvanceVote = false, BundleId = "EXEC" }, DeliveryChannel.ReliableOrdered);
                return true;
            }
            _session.BroadcastAll(new DialogueChoicePacket { ChoiceIndex = choiceIndex, IsAdvanceVote = false, BundleId = $"VOTE:{myId}" }, DeliveryChannel.ReliableOrdered);
            RecomputeVoteBanner();
            return false;
        }

        _session.SendTo(PeerId.Host, new DialogueChoicePacket { ChoiceIndex = choiceIndex, IsAdvanceVote = false, BundleId = $"VOTE:{myId}" }, DeliveryChannel.ReliableOrdered);
        RecomputeVoteBanner();
        return false;
    }

    public void NotifyMissionAccepted(int missionId)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host)
            return;
        _session.BroadcastAll(new MissionSyncPacket { MissionTid = missionId, State = 1 }, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyTutorialProceeded(TutorialStep step)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected)
            return;
        var pkt = new StoryEventPacket { Kind = 2, BundleId = step.ToString() };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyTimelinePlayed(int tid)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host || tid <= 0)
            return;
        _session.BroadcastAll(new TimelineSyncPacket { TimelineTid = tid, Action = 0 }, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyTimelineSkipped()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host)
            return;
        _session.BroadcastAll(new TimelineSyncPacket { TimelineTid = 0, Action = 2 }, DeliveryChannel.ReliableOrdered);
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

    public bool AllowScenarioDoneSequence()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return true;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new StoryEventPacket { Kind = 1 }, DeliveryChannel.ReliableOrdered);
            return true;
        }
        return false;
    }

    private void ExecuteDialogueContinueLocal()
    {
        ClearVotes();
        if (!Singleton<DialogueManager>.hasInstance) return;
        var dm = Singleton<DialogueManager>.Instance;
        if (dm == null || !dm.IsPlaying) return;
        _applyingRemote = true;
        try { Traverse.Create(dm).Method("ContinueDialogue").GetValue(); }
        catch { }
        finally { _applyingRemote = false; }
    }

    private void ExecuteDialogueSkipLocal()
    {
        ClearVotes();
        if (!Singleton<DialogueManager>.hasInstance) return;
        var dm = Singleton<DialogueManager>.Instance;
        if (dm == null || !dm.IsPlaying) return;
        _applyingRemote = true;
        try { dm.OnSkip(); }
        catch { }
        finally { _applyingRemote = false; }
    }

    private void ExecuteDialogueChoiceLocal(int choiceIndex)
    {
        ClearVotes();
        var panel = UnityEngine.Object.FindFirstObjectByType<ChoiceDialoguePanel>();
        if (panel == null) return;
        _applyingRemote = true;
        try
        {
            if (choiceIndex == 0) panel.ExcuteFirstDialogue();
            else panel.ExcuteSecondDialogue();
        }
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
                if (dlg.Action == 1) ExecuteDialogueContinueLocal();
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
                if (ev.Kind == 1 && _session.Role == SessionRole.Client && Singleton<ScenarioManager>.hasInstance)
                {
                    _applyingRemote = true;
                    try { Singleton<ScenarioManager>.Instance.SetDoneSequenceEvent(); }
                    finally { _applyingRemote = false; }
                }
                else if (ev.Kind == 2 && SingletonNoMono<TutorialManager>.hasInstance
                         && Enum.TryParse<TutorialStep>(ev.BundleId, out var tStep))
                {
                    if (_session.Role == SessionRole.Host)
                        _session.BroadcastExcept(from, ev, DeliveryChannel.ReliableOrdered);
                    var tm = SingletonNoMono<TutorialManager>.Instance;
                    _applyingRemote = true;
                    try
                    {
                        // Cleanly catch up ALL intermediate steps so old markers (e.g. orange waypoint!) deactivate properly!
                        int safety = 0;
                        while (tm.CurrentStep <= tStep && !tm.TutorialAllDone && safety++ < 8)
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
                break;

            case TimelineSyncPacket tl when _session.Role == SessionRole.Client:
                _applyingRemote = true;
                try
                {
                    if (tl.Action == 0 && tl.TimelineTid > 0)
                    {
                        var cur = TimelineManager.Instance?.currentTimeline;
                        if (cur == null || cur.TimelineID != tl.TimelineTid)
                            TimelineManager.Instance?.Play(tl.TimelineTid, null, null);
                    }
                    else if (tl.Action == 2)
                    {
                        TimelineManager.Instance?.currentTimeline?.Skip();
                    }
                }
                catch { }
                finally { _applyingRemote = false; }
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
            }
            else
            {
                ushort voter = _session.Role == SessionRole.Host ? from.Value : (ushort)Math.Abs(pkt.ChoiceIndex);
                _dialogueAdvanceVotes.Add(voter);
                if (_session.Role == SessionRole.Host)
                {
                    if (_dialogueAdvanceVotes.Count >= required)
                    {
                        _session.BroadcastAll(new DialogueSyncPacket { Action = 1 }, DeliveryChannel.ReliableOrdered);
                        ExecuteDialogueContinueLocal();
                        return;
                    }
                    _session.BroadcastExcept(from, pkt, DeliveryChannel.ReliableOrdered);
                }
            }
            RecomputeVoteBanner();
            return;
        }

        // Choice panel vote or final execution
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
                int finalChoice = _dialogueChoiceVotes.TryGetValue(PeerId.Host.Value, out var hostPick) ? hostPick : pkt.ChoiceIndex;
                _session.BroadcastAll(new DialogueChoicePacket { ChoiceIndex = finalChoice, IsAdvanceVote = false, BundleId = "EXEC" }, DeliveryChannel.ReliableOrdered);
                ExecuteDialogueChoiceLocal(finalChoice);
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

[HarmonyPatch(typeof(ScenarioManager), nameof(ScenarioManager.SetDoneSequenceEvent))]
internal static class ScenarioDoneSequenceSyncPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowScenarioDoneSequence() ?? true;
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
    private static void Postfix(TutorialStep step) =>
        StorySyncController.Instance?.NotifyTutorialProceeded(step);
}

[HarmonyPatch(typeof(ChoiceDialoguePanel), nameof(ChoiceDialoguePanel.ExcuteFirstDialogue))]
internal static class ChoiceDialogueFirstSyncPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowOrSyncDialogueChoice(0) ?? true;
}

[HarmonyPatch(typeof(ChoiceDialoguePanel), nameof(ChoiceDialoguePanel.ExcuteSecondDialogue))]
internal static class ChoiceDialogueSecondSyncPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowOrSyncDialogueChoice(1) ?? true;
}

[HarmonyPatch(typeof(TimelineManager), nameof(TimelineManager.Play),
    new[] { typeof(int), typeof(Action), typeof(Action<bool>), typeof(bool), typeof(UnityEngine.Vector3?) })]
internal static class TimelinePlaySyncPatch
{
    private static void Postfix(int tid) =>
        StorySyncController.Instance?.NotifyTimelinePlayed(tid);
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
