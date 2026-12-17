using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using HarmonyLib;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Host-authoritative synchronization for DayManager phase progression, DialogueManager
/// advancement/skips/completion, ScenarioManager sequence milestones, and MissionManager accepts.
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
        _session.SendTo(PeerId.Host, new DialogueChoicePacket { IsAdvanceVote = true }, DeliveryChannel.ReliableOrdered);
        return false;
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

    public bool AllowClientTutorialActivation()
    {
        // Isolate blocking tutorial popups on Clients so Clients never softlock during shared scenes
        if (_session != null && _session.IsConnected && _session.Role == SessionRole.Client)
            return false;
        return true;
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

            case StoryEventPacket ev when _session.Role == SessionRole.Client:
                if (ev.Kind == 1 && Singleton<ScenarioManager>.hasInstance)
                {
                    _applyingRemote = true;
                    try { Singleton<ScenarioManager>.Instance.SetDoneSequenceEvent(); }
                    finally { _applyingRemote = false; }
                }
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

[HarmonyPatch(typeof(TutorialManager), nameof(TutorialManager.ActivateTutorial))]
internal static class ClientTutorialGuardPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowClientTutorialActivation() ?? true;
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
