using System;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using HarmonyLib;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes DayManager phase progression, DialogueManager advancement/skips/choices,
/// ScenarioManager milestones, MissionManager accepts, TutorialManager steps,
/// TimelineManager cutscenes (Play &amp; Skip), and StealthContentsManager GameOver/Restart.
/// </summary>
public sealed class StorySyncController
{
    public static StorySyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private bool _applyingRemote;

    public StorySyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session) => _session = session;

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
        if (_applyingRemote || _session == null || !_session.IsConnected) return true;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new DialogueSyncPacket { Action = 1 }, DeliveryChannel.ReliableOrdered);
            return true;
        }
        // Allow Client to advance locally too so Space/Click never feels frozen
        return true;
    }

    public bool AllowOrSyncDialogueSkip()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return true;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new DialogueSyncPacket { Action = 3 }, DeliveryChannel.ReliableOrdered);
            return true;
        }
        return false;
    }

    public void NotifyMissionAccepted(int missionId)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host)
            return;
        _session.BroadcastAll(new MissionSyncPacket
        {
            MissionTid = missionId,
            State = 1
        }, DeliveryChannel.ReliableOrdered);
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
        // kind 3 = Stealth spotted / GameOver, kind 4 = Stealth Retry/Restart
        if (_applyingRemote || _session == null || !_session.IsConnected) return;
        var pkt = new StoryEventPacket { Kind = kind, BundleId = "Stealth" };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public bool AllowOrSyncDialogueChoice(int choiceIndex)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return true;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new DialogueChoicePacket
            {
                ChoiceIndex = choiceIndex,
                IsAdvanceVote = false
            }, DeliveryChannel.ReliableOrdered);
            return true;
        }
        _session.SendTo(PeerId.Host, new DialogueChoicePacket
        {
            ChoiceIndex = choiceIndex,
            IsAdvanceVote = false
        }, DeliveryChannel.ReliableOrdered);
        return false;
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
                if (Singleton<DialogueManager>.hasInstance)
                {
                    _applyingRemote = true;
                    try
                    {
                        if (dlg.Action == 1)
                            Traverse.Create(Singleton<DialogueManager>.Instance).Method("ContinueDialogue").GetValue();
                        else if (dlg.Action == 3)
                            Singleton<DialogueManager>.Instance.OnSkip();
                    }
                    finally { _applyingRemote = false; }
                }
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
                    if (tm.CurrentStep == tStep)
                    {
                        _applyingRemote = true;
                        try { tm.ProceedTutorial(tStep); }
                        finally { _applyingRemote = false; }
                    }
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

            case DialogueChoicePacket vote when _session.Role == SessionRole.Host && vote.IsAdvanceVote:
                _log.LogDebug($"[StorySync] Received dialogue advance vote from {from}");
                break;

            case DialogueChoicePacket choice when _session.Role == SessionRole.Client && !choice.IsAdvanceVote:
                var panel = UnityEngine.Object.FindFirstObjectByType<ChoiceDialoguePanel>();
                if (panel != null)
                {
                    _applyingRemote = true;
                    try
                    {
                        if (choice.ChoiceIndex == 0) panel.ExcuteFirstDialogue();
                        else panel.ExcuteSecondDialogue();
                    }
                    finally { _applyingRemote = false; }
                }
                break;
        }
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
