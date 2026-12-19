using System;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using HarmonyLib;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes shared campaign progression across all players:
/// - MissionManager task progress (UpdateMission / SetMissionCondition) from ANY diver
/// - ContentsUnlockManager unlocks (MissionTaskClear / SNSGrade)
/// - SNSInfoManager Cooksta likes &amp; rank-ups
/// - WeatherManager weather &amp; Dredge fog changes
/// - GlobalSignalManager underwater temple switches, pressure plates &amp; glacial gates
/// Note: Personal player gear (iDiver Suit/Tank/Cargo/Harpoon, Weapons, Charms, Loadout)
/// is intentionally NOT synced here so every player maintains their own personal upgrades!
/// </summary>
public sealed class ProgressionSyncController
{
    public static ProgressionSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private bool _applyingRemote;

    public ProgressionSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session) => _session = session;

    public void OnMissionProgressLocal(MissionClearType clearType, int target, int count, bool isSet)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return;
        var pkt = new MissionProgressPacket
        {
            ClearType = (int)clearType,
            Target = target,
            Count = count,
            IsSet = isSet
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void OnWorldProgressionLocal(byte kind, int param1, int param2 = 0)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return;
        var pkt = new WorldProgressionPacket
        {
            Kind = kind,
            IntParam1 = param1,
            IntParam2 = param2
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case MissionProgressPacket mp:
                ApplyMissionProgress(mp);
                if (_session.Role == SessionRole.Host)
                    _session.BroadcastExcept(from, mp, DeliveryChannel.ReliableOrdered);
                break;

            case WorldProgressionPacket wp:
                ApplyWorldProgression(wp);
                if (_session.Role == SessionRole.Host)
                    _session.BroadcastExcept(from, wp, DeliveryChannel.ReliableOrdered);
                break;
        }
    }

    private void ApplyMissionProgress(MissionProgressPacket mp)
    {
        if (!Singleton<MissionManager>.hasInstance) return;
        _applyingRemote = true;
        try
        {
            var mm = Singleton<MissionManager>.Instance;
            if (mp.IsSet)
                mm.SetMissionCondition((MissionClearType)mp.ClearType, mp.Target, mp.Count);
            else
                mm.UpdateMission((MissionClearType)mp.ClearType, mp.Target, mp.Count);
        }
        catch (Exception ex)
        {
            _log.LogDebug($"[ProgressionSync] MissionProgress skipped: {ex.Message}");
        }
        finally { _applyingRemote = false; }
    }

    private void ApplyWorldProgression(WorldProgressionPacket wp)
    {
        _applyingRemote = true;
        try
        {
            switch (wp.Kind)
            {
                case 0: // ContentsUnlock MissionTaskClear
                    if (Singleton<ContentsUnlockManager>.hasInstance)
                        Singleton<ContentsUnlockManager>.Instance.UpdateUnlockConditionMissionTaskClear(wp.IntParam1);
                    break;
                case 1: // ContentsUnlock SNSGrade
                    if (Singleton<ContentsUnlockManager>.hasInstance)
                        Singleton<ContentsUnlockManager>.Instance.UpdateUnlockConditionSNSGrade((SNSGrade)wp.IntParam1);
                    break;
                case 2: // Cooksta likes
                    if (SingletonNoMono<SNSInfoManager>.hasInstance && wp.IntParam1 != 0)
                        SingletonNoMono<SNSInfoManager>.Instance.AddLikeCount(wp.IntParam1);
                    break;
                case 3: // Weather
                    if (SingletonNoMono<WeatherManager>.hasInstance)
                        SingletonNoMono<WeatherManager>.Instance.ChangeCurrentWeather((WeatherType)wp.IntParam1);
                    break;
                case 4: // GlobalSignal Send
                    if (SingletonNoMono<GlobalSignalManager>.hasInstance)
                        SingletonNoMono<GlobalSignalManager>.Instance.manager.SendSignal((GlobalSignal.EType)wp.IntParam1);
                    break;
                case 5: // GlobalSignal Remove
                    if (SingletonNoMono<GlobalSignalManager>.hasInstance)
                        SingletonNoMono<GlobalSignalManager>.Instance.manager.RemoveSignal((GlobalSignal.EType)wp.IntParam1);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug($"[ProgressionSync] WorldProgression kind={wp.Kind} skipped: {ex.Message}");
        }
        finally { _applyingRemote = false; }
    }
}

[HarmonyPatch(typeof(MissionManager), nameof(MissionManager.UpdateMission),
    new[] { typeof(MissionClearType), typeof(int), typeof(int), typeof(bool), typeof(Predicate<MissionData>) })]
internal static class MissionUpdateProgressSyncPatch
{
    private static void Postfix(MissionClearType type, int target, int count) =>
        ProgressionSyncController.Instance?.OnMissionProgressLocal(type, target, count, isSet: false);
}

[HarmonyPatch(typeof(MissionManager), nameof(MissionManager.SetMissionCondition),
    new[] { typeof(MissionClearType), typeof(int), typeof(int), typeof(Predicate<MissionData>) })]
internal static class MissionSetConditionSyncPatch
{
    private static void Postfix(MissionClearType type, int target, int count) =>
        ProgressionSyncController.Instance?.OnMissionProgressLocal(type, target, count, isSet: true);
}

[HarmonyPatch(typeof(ContentsUnlockManager), nameof(ContentsUnlockManager.UpdateUnlockConditionMissionTaskClear))]
internal static class UnlockMissionTaskSyncPatch
{
    private static void Postfix(int missionTaskID) =>
        ProgressionSyncController.Instance?.OnWorldProgressionLocal(0, missionTaskID);
}

[HarmonyPatch(typeof(ContentsUnlockManager), nameof(ContentsUnlockManager.UpdateUnlockConditionSNSGrade))]
internal static class UnlockSnsGradeSyncPatch
{
    private static void Postfix(SNSGrade nowGrade) =>
        ProgressionSyncController.Instance?.OnWorldProgressionLocal(1, (int)nowGrade);
}

[HarmonyPatch(typeof(SNSInfoManager), nameof(SNSInfoManager.AddLikeCount))]
internal static class CookstaLikesSyncPatch
{
    private static void Postfix(int addValue) =>
        ProgressionSyncController.Instance?.OnWorldProgressionLocal(2, addValue);
}

[HarmonyPatch(typeof(WeatherManager), nameof(WeatherManager.ChangeCurrentWeather))]
internal static class WeatherChangeSyncPatch
{
    private static void Postfix(WeatherType weatherType) =>
        ProgressionSyncController.Instance?.OnWorldProgressionLocal(3, (int)weatherType);
}

[HarmonyPatch(typeof(SignalCounterManager<GlobalSignal.EType>), nameof(SignalCounterManager<GlobalSignal.EType>.SendSignal))]
internal static class GlobalSignalSendSyncPatch
{
    private static void Postfix(GlobalSignal.EType signal) =>
        ProgressionSyncController.Instance?.OnWorldProgressionLocal(4, (int)signal);
}

[HarmonyPatch(typeof(SignalCounterManager<GlobalSignal.EType>), nameof(SignalCounterManager<GlobalSignal.EType>.RemoveSignal))]
internal static class GlobalSignalRemoveSyncPatch
{
    private static void Postfix(GlobalSignal.EType signal) =>
        ProgressionSyncController.Instance?.OnWorldProgressionLocal(5, (int)signal);
}
