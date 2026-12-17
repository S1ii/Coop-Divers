using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using HarmonyLib;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Host-authoritative synchronization for DayManager phase progression, DialogueManager
/// advancement/skips, and TimelineManager cutscene triggers.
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
        return false; // Clients follow Host DayManager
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
                        if (dlg.Action == 3)
                            Singleton<DialogueManager>.Instance.OnSkip();
                    }
                    finally { _applyingRemote = false; }
                }
                break;

            case DialogueChoicePacket vote when _session.Role == SessionRole.Host && vote.IsAdvanceVote:
                _log.LogDebug($"[StorySync] Received dialogue advance vote from {from}");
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

[HarmonyPatch(typeof(DialogueManager), nameof(DialogueManager.OnSkip))]
internal static class DialogueSkipSyncPatch
{
    private static bool Prefix() =>
        StorySyncController.Instance?.AllowOrSyncDialogueSkip() ?? true;
}
