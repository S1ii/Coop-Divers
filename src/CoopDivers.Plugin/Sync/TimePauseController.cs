using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using HarmonyLib;
using UnityEngine;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Prevents local UI menus, phone, inventory, or popups from freezing Time.timeScale = 0
/// during active multiplayer sessions, while allowing Host-authoritative global pause.
/// </summary>
public sealed class TimePauseController
{
    public static TimePauseController? Instance { get; private set; }

    private CoopSession? _session;
    public bool GlobalPaused { get; private set; }
    public float AuthoritativeTimeScale { get; private set; } = 1f;

    public TimePauseController()
    {
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        GlobalPaused = false;
        AuthoritativeTimeScale = 1f;
    }

    public bool IsMultiplayerActive =>
        _session != null && _session.Role != SessionRole.Offline && _session.IsConnected;

    public void SetHostGlobalPause(bool paused, string reason = "HostPause")
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        GlobalPaused = paused;
        AuthoritativeTimeScale = paused ? 0f : 1f;
        ApplyScale();
        _session.BroadcastAll(new TimeScaleSyncPacket
        {
            Scale = AuthoritativeTimeScale,
            GlobalPaused = paused,
            Reason = reason
        }, DeliveryChannel.ReliableOrdered);
    }

    public void HandlePacket(TimeScaleSyncPacket pkt)
    {
        GlobalPaused = pkt.GlobalPaused;
        AuthoritativeTimeScale = Mathf.Clamp(pkt.Scale, 0f, 2f);
        ApplyScale();
    }

    private void ApplyScale()
    {
        Time.timeScale = GlobalPaused ? 0f : AuthoritativeTimeScale;
        if (Time.timeScale > 0f && Time.timeScale <= 1f)
            Time.fixedDeltaTime = 0.02f * Time.timeScale;
    }

    public void Tick()
    {
        if (!IsMultiplayerActive) return;
        Application.runInBackground = true;
        if (!GlobalPaused && Time.timeScale < 0.01f)
        {
            Time.timeScale = 1f;
            Time.fixedDeltaTime = 0.02f;
        }
    }
}

[HarmonyPatch(typeof(TimeManager), nameof(TimeManager.TimeStop))]
internal static class TimeManagerStopPatch
{
    private static bool Prefix(TimeManager __instance, string sender, bool isGamePause)
    {
        var ctrl = TimePauseController.Instance;
        if (ctrl == null || !ctrl.IsMultiplayerActive)
            return true;

        // Track sender so TimeScaleOn cleans up properly, but do NOT freeze Time.timeScale!
        __instance.ScaleSenderList.Add(sender);
        if (!ctrl.GlobalPaused)
            Time.timeScale = 1f;
        return false;
    }
}

[HarmonyPatch(typeof(TimeManager), "SetTimeScaleInternal")]
internal static class TimeManagerSetScalePatch
{
    private static bool Prefix(ref float timeScale)
    {
        var ctrl = TimePauseController.Instance;
        if (ctrl == null || !ctrl.IsMultiplayerActive)
            return true;

        if (!ctrl.GlobalPaused && timeScale < 0.05f)
            timeScale = 1f;
        return true;
    }
}
