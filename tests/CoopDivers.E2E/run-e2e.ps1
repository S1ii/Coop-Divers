<#
.SYNOPSIS
    One-command automated test runner for Coop Divers v2:
    1. Runs all fast pure-.NET unit & multi-peer tests (CoopDivers.Core.Tests)
    2. Builds & deploys CoopDivers.Plugin into BepInEx/plugins/CoopDivers
    3. Launches the REAL licensed Dave the Diver 100% SILENTLY and HIDDEN in the background
       (zero audio via WASAPI per-process mute + Unity AudioListener mute, zero visible window via SW_HIDE)
    4. Runs LiveGameE2ETests against the live running game via LiveTestBridge
    5. Cleanly shuts down the game and removes temporary E2E config so normal gameplay is untouched.
#>
param(
    [string]$GameDir = "d:\SteamLibrary\steamapps\common\Dave the Diver",
    [int]$BridgePort = 19801,
    [int]$BootTimeoutSec = 90
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$e2eCfgPath = Join-Path $GameDir "BepInEx\config\CoopDivers.e2e.cfg"

# Inline Win32 helper to immediately park any DaveTheDiver window off-screen (-32000,-32000) & out of taskbar
# without SW_HIDE (so Unity 6 DX11 Update() continues ticking at full speed while 100% invisible & silent).
$env:LIB = ""
Add-Type -IgnoreWarnings -TypeDefinition @"
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

public static class SilentWindowHider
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

    public static void HideProcessWindows(string procName)
    {
        foreach (var p in Process.GetProcessesByName(procName))
        {
            uint targetPid = (uint)p.Id;
            EnumWindows((hwnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == targetPid)
                {
                    long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                    long next = (style | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
                    if (next != style) SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(next));
                    SetWindowPos(hwnd, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                return true;
            }, IntPtr.Zero);
        }
    }
}
"@ -ErrorAction SilentlyContinue

Write-Host "=== [1/5] Running fast Core unit & simulation tests ===" -ForegroundColor Cyan
dotnet test "$repoRoot\tests\CoopDivers.Core.Tests\CoopDivers.Core.Tests.csproj" -v minimal
if ($LASTEXITCODE -ne 0) { throw "Core unit tests failed!" }

Write-Host "=== [2/5] Building Plugin + E2E Tests & deploying Plugin (Release) ===" -ForegroundColor Cyan
dotnet build "$repoRoot\src\CoopDivers.Plugin\CoopDivers.Plugin.csproj" -c Release -p:DeployPlugin=true -p:GameInstallPath="$GameDir" -v minimal
if ($LASTEXITCODE -ne 0) { throw "Plugin build failed!" }
dotnet build "$repoRoot\tests\CoopDivers.E2E\CoopDivers.E2E.Tests.csproj" -v minimal
if ($LASTEXITCODE -ne 0) { throw "E2E test project build failed!" }

# Ensure no stray instance is running
Stop-Process -Name "DaveTheDiver" -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

try {
    Write-Host "=== [3/5] Launching Dave the Diver silently in background (port $BridgePort) ===" -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $e2eCfgPath) | Out-Null
    Set-Content -Path $e2eCfgPath -Value "silent=1`nport=$BridgePort" -Encoding ASCII

    $logFile = Join-Path $GameDir "BepInEx\LogOutput.log"
    if (Test-Path $logFile) { Remove-Item $logFile -Force -ErrorAction SilentlyContinue }

    # Launch via official Steam URI with ZERO custom parameters so Steam NEVER shows
    # the "Launch with custom parameters" confirmation dialog!
    # All E2E configuration (silent=1, port=...) is read directly from BepInEx/config/CoopDivers.e2e.cfg.
    Start-Process "steam://rungameid/1868140" | Out-Null

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $ready = $false
    $retriedLaunch = $false
    while ($sw.Elapsed.TotalSeconds -lt $BootTimeoutSec) {
        if (-not $retriedLaunch -and $sw.Elapsed.TotalSeconds -gt 30 -and -not (Get-Process -Name "DaveTheDiver" -ErrorAction SilentlyContinue)) {
            $retriedLaunch = $true
            Write-Host "Steam still settling; re-triggering steam://rungameid/1868140..." -ForegroundColor Yellow
            Start-Process "steam://rungameid/1868140" | Out-Null
        }
        [SilentWindowHider]::HideProcessWindows("DaveTheDiver")
        try {
            $resp = Invoke-WebRequest -Uri "http://127.0.0.1:$BridgePort/health" -UseBasicParsing -TimeoutSec 2 -ErrorAction Stop
            if ($resp.StatusCode -eq 200) {
                Write-Host "Live game ready in $($sw.Elapsed.TotalSeconds.ToString('F1'))s: $($resp.Content)" -ForegroundColor Green
                $ready = $true
                break
            }
        } catch { }
        Start-Sleep -Milliseconds 250
    }

    if (-not $ready) {
        Write-Host "=== BepInEx LogOutput.log ===" -ForegroundColor Yellow
        $logFile = Join-Path $GameDir "BepInEx\LogOutput.log"
        if (Test-Path $logFile) { Get-Content $logFile -Tail 60 }
        throw "LiveTestBridge did not respond within ${BootTimeoutSec}s!"
    }

    Write-Host "=== [4/5] Running Live Game E2E tests (with HD screenshots) ===" -ForegroundColor Cyan
    $shotsDir = Join-Path $repoRoot "tests\CoopDivers.E2E\screenshots"
    New-Item -ItemType Directory -Force -Path $shotsDir | Out-Null
    $env:COOP_E2E_LIVE_PORT = "$BridgePort"
    $env:COOP_E2E_SHOTS_DIR = "$shotsDir"
    dotnet test "$repoRoot\tests\CoopDivers.E2E\CoopDivers.E2E.Tests.csproj" --no-build -v normal
    $e2eExit = $LASTEXITCODE
    Write-Host "=== Captured Screenshots ===" -ForegroundColor Cyan
    Get-ChildItem $shotsDir -Filter "*.png" -ErrorAction SilentlyContinue | Select-Object Name, Length | Format-Table -AutoSize
    if ($e2eExit -ne 0) { throw "Live E2E tests failed with exit code $e2eExit!" }

    Write-Host "=== [5/5] ALL UNIT + LIVE GAME E2E TESTS PASSED! ===" -ForegroundColor Green
}
finally {
    Remove-Item Env:COOP_E2E_LIVE_PORT -ErrorAction SilentlyContinue
    Remove-Item Env:COOP_E2E_SHOTS_DIR -ErrorAction SilentlyContinue
    try { Invoke-WebRequest -Uri "http://127.0.0.1:$BridgePort/quit" -UseBasicParsing -TimeoutSec 2 | Out-Null } catch { }
    Start-Sleep -Milliseconds 600
    Stop-Process -Name "DaveTheDiver" -Force -ErrorAction SilentlyContinue
    if (Test-Path $e2eCfgPath) { Remove-Item $e2eCfgPath -Force -ErrorAction SilentlyContinue }
    Write-Host "Cleaned up game process and temporary E2E config." -ForegroundColor DarkGray
}
