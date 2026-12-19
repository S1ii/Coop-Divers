using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using UnityEngine;

namespace CoopDivers.Plugin.Bootstrap;

/// <summary>
/// Enables completely silent, off-screen background execution during automated E2E tests
/// (activated via BepInEx/config/CoopDivers.e2e.cfg, COOP_TEST_SILENT=1, or --coop-silent).
/// Uses off-screen positioning + WS_EX_TOOLWINDOW (instead of SW_HIDE) so Unity 6 DX11
/// continues ticking Update() at full speed while staying 100% off-screen, silent, and out of taskbar/Alt+Tab.
/// </summary>
internal static class SilentBackgroundMode
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOSIZE = 0x0001;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public static bool IsActive { get; private set; }
    private static double _lastSweep = -10.0;

    public static Dictionary<string, string> ReadE2EConfig()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = Path.Combine(Paths.ConfigPath, "CoopDivers.e2e.cfg");
            if (!File.Exists(path)) return map;
            foreach (var line in File.ReadAllLines(path))
            {
                var t = line.Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith("#")) continue;
                int eq = t.IndexOf('=');
                if (eq > 0)
                    map[t.Substring(0, eq).Trim()] = t.Substring(eq + 1).Trim();
            }
        }
        catch { }
        return map;
    }

    public static void DetectAndInitialize()
    {
        var cfg = ReadE2EConfig();
        var env = Environment.GetEnvironmentVariable("COOP_TEST_SILENT");
        var args = Environment.GetCommandLineArgs();
        IsActive = (cfg.TryGetValue("silent", out var cfgVal) && (cfgVal == "1" || cfgVal.Equals("true", StringComparison.OrdinalIgnoreCase)))
            || string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase)
            || Array.Exists(args, a => string.Equals(a, "--coop-silent", StringComparison.OrdinalIgnoreCase));

        if (!IsActive) return;
        try { Screen.SetResolution(1280, 720, FullScreenMode.Windowed); } catch { }
        EnforceEveryFrame();
    }

    public static void EnforceEveryFrame()
    {
        if (!IsActive) return;
        try
        {
            Application.runInBackground = true;
            AudioListener.volume = 0f;
            AudioListener.pause = true;
        }
        catch { }

        double now = Time.unscaledTimeAsDouble;
        if (now - _lastSweep >= 0.5)
        {
            _lastSweep = now;
            MoveOwnWindowsOffScreen();
        }
    }

    private static void MoveOwnWindowsOffScreen()
    {
        try
        {
            uint myPid = (uint)Process.GetCurrentProcess().Id;
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == myPid)
                {
                    long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                    long nextStyle = (style | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
                    if (nextStyle != style)
                        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(nextStyle));
                    SetWindowPos(hwnd, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }
}
