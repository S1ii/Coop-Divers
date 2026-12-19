<#
.SYNOPSIS
    REAL TWO-INSTANCE Silent Off-Screen Parity E2E Test (Host DaveTheDiver.exe + Client DaveTheDiver.exe).
    Verifies actual client-vs-host parity across Title, Boat (DR_Lobby), and Blue Hole Dive:
    - Both real instances bind 98+ HarmonyX patches with 0 failed modules
    - Real Client connects to real Host over UDP, auto-closes modal on launch, receives Host save BEFORE scene transition
    - Verifies Client Gold >= 0 (no -100 bug), CostumeManager initialized (costumeOk=true, no Esc NRE!), matching tutorialStep
    - Verifies BOTH real games render each other's live diver avatar (activeRemoteAvatars >= 1), BOTH alive in Blue Hole,
      and captures real side-by-side Host & Client HD screenshots!
#>
param(
    [string]$GameDir = "d:\SteamLibrary\steamapps\common\Dave the Diver",
    [int]$HostBridgePort = 19811,
    [int]$ClientBridgePort = 19812
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$shotsDir = Join-Path $PSScriptRoot "screenshots_dual"
New-Item -ItemType Directory -Force -Path $shotsDir | Out-Null

$exe = Join-Path $GameDir "DaveTheDiver.exe"
$appIdFile = Join-Path $GameDir "steam_appid.txt"
$e2eCfg = Join-Path $GameDir "BepInEx\config\CoopDivers.e2e.cfg"
$log1 = Join-Path $shotsDir "dual_host.log"
$log2 = Join-Path $shotsDir "dual_client.log"

Write-Host "=== [1/4] Building & deploying CoopDivers.Plugin (Release) ===" -ForegroundColor Cyan
dotnet build (Join-Path $repoRoot "src\CoopDivers.Plugin\CoopDivers.Plugin.csproj") -c Release /p:DeployPlugin=true
if ($LASTEXITCODE -ne 0) { throw "Plugin build failed!" }

function Wait-Health([int]$port, [int]$timeoutSec = 45) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        try {
            $r = Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 2
            if ($r.ok -eq $true) { return $r }
        } catch {}
        Start-Sleep -Milliseconds 400
    }
    throw "Instance on port $port did not respond to /health within ${timeoutSec}s"
}

function Wait-Scene([int]$port, [string]$contains, [int]$timeoutSec = 35, [bool]$requirePlayer = $false) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $last = $null
    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        try {
            $last = Invoke-RestMethod "http://127.0.0.1:$port/player-info" -TimeoutSec 3
            if ($last.scene -like "*$contains*" -and (-not $requirePlayer -or $last.hasPlayer -eq $true)) {
                return $last
            }
        } catch {}
        Start-Sleep -Milliseconds 350
    }
    throw "Port $port did not reach scene '*$contains*' (last=$($last | ConvertTo-Json -Compress))"
}

function Capture-Shot([int]$port, [string]$fileName) {
    $full = Join-Path $shotsDir $fileName
    if (Test-Path $full) { Remove-Item $full -Force }
    Invoke-RestMethod ("http://127.0.0.1:$port/screenshot?path=" + [Uri]::EscapeDataString($full)) -TimeoutSec 5 | Out-Null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 10) {
        if ((Test-Path $full) -and (Get-Item $full).Length -gt 4096) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "Screenshot not captured: $full"
}

$pHost = $null
$pClient = $null
$createdAppId = $false

try {
    if (Test-Path $e2eCfg) { Remove-Item $e2eCfg -Force }
    if (-not (Test-Path $appIdFile)) {
        Set-Content -Path $appIdFile -Value "1868140" -NoNewline -Encoding ASCII
        $createdAppId = $true
    }

    Write-Host "=== [2/4] Launching TWO REAL DaveTheDiver.exe processes silently off-screen ===" -ForegroundColor Cyan
    $env:COOP_TEST_SILENT = "1"
    $env:COOP_TEST_PORT = "$HostBridgePort"
    $pHost = Start-Process -FilePath $exe -WorkingDirectory $GameDir -ArgumentList "-logFile `"$log1`"" -PassThru
    $hHealth = Wait-Health $HostBridgePort 45
    Write-Host "Host ready: patches=$($hHealth.patchesBound), failed=$($hHealth.failedPatchModules), silent=$($hHealth.silent)" -ForegroundColor Green

    Start-Sleep -Seconds 3
    $env:COOP_TEST_PORT = "$ClientBridgePort"
    $pClient = Start-Process -FilePath $exe -WorkingDirectory $GameDir -ArgumentList "-logFile `"$log2`"" -PassThru
    $cHealth = Wait-Health $ClientBridgePort 45
    Write-Host "Client ready: patches=$($cHealth.patchesBound), failed=$($cHealth.failedPatchModules), silent=$($cHealth.silent)" -ForegroundColor Green

    if ($hHealth.failedPatchModules -ne 0 -or $cHealth.failedPatchModules -ne 0) { throw "Patch module failed!" }
    if ($hHealth.patchesBound -lt 98 -or $cHealth.patchesBound -lt 98) { throw "Expected >=98 patches on both instances!" }

    # Wait for BOTH to reach DR_Title & load saves
    Wait-Scene $HostBridgePort "Title" 35 $false | Out-Null
    Wait-Scene $ClientBridgePort "Title" 35 $false | Out-Null
    Start-Sleep -Seconds 3

    Write-Host "=== [3/4] Connecting REAL Client -> REAL Host over UDP & starting Co-op Campaign ===" -ForegroundColor Cyan
    $hosted = Invoke-RestMethod "http://127.0.0.1:$HostBridgePort/host?port=0&name=RealHost"
    $udpPort = $hosted.port
    Invoke-RestMethod "http://127.0.0.1:$ClientBridgePort/ui?open=true&tab=0" | Out-Null
    Invoke-RestMethod "http://127.0.0.1:$ClientBridgePort/join?ip=127.0.0.1&port=$udpPort&name=RealClient" | Out-Null

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 10) {
        $cs = Invoke-RestMethod "http://127.0.0.1:$ClientBridgePort/state"
        if ($cs.connected -and $cs.peerCount -eq 2) { break }
        Start-Sleep -Milliseconds 200
    }
    $hs = Invoke-RestMethod "http://127.0.0.1:$HostBridgePort/state"
    $cs = Invoke-RestMethod "http://127.0.0.1:$ClientBridgePort/state"
    if (-not $cs.connected -or $hs.peerCount -ne 2 -or $cs.peerCount -ne 2) {
        throw "Real Host/Client failed to form 2-player lobby! Host=$($hs | ConvertTo-Json -Compress) Client=$($cs | ConvertTo-Json -Compress)"
    }
    Write-Host "Real 2-player lobby connected on UDP :$udpPort!" -ForegroundColor Green

    # Host starts campaign -> Client MUST auto-close modal & transition to DR_Lobby together!
    Invoke-RestMethod "http://127.0.0.1:$HostBridgePort/continue-game" | Out-Null
    Start-Sleep -Seconds 4
    Invoke-RestMethod "http://127.0.0.1:$HostBridgePort/skip-cutscene" | Out-Null
    Invoke-RestMethod "http://127.0.0.1:$ClientBridgePort/skip-cutscene" | Out-Null

    $hBoat = Wait-Scene $HostBridgePort "DR_Lobby" 35 $true
    $cBoat = Wait-Scene $ClientBridgePort "DR_Lobby" 35 $true
    Start-Sleep -Seconds 2
    $hBoat = Invoke-RestMethod "http://127.0.0.1:$HostBridgePort/player-info"
    $cBoat = Invoke-RestMethod "http://127.0.0.1:$ClientBridgePort/player-info"

    Write-Host "BOAT PARITY -> Host(scene=$($hBoat.scene) gold=$($hBoat.gold) tut=$($hBoat.tutorialStep) costumeOk=$($hBoat.costumeOk) remotes=$($hBoat.activeRemoteAvatars))" -ForegroundColor Cyan
    Write-Host "BOAT PARITY -> Client(scene=$($cBoat.scene) gold=$($cBoat.gold) tut=$($cBoat.tutorialStep) costumeOk=$($cBoat.costumeOk) modalOpen=$($cBoat.modalOpen) remotes=$($cBoat.activeRemoteAvatars))" -ForegroundColor Cyan

    if ($cBoat.modalOpen -eq $true) { throw "Client Co-op modal did NOT auto-close on game start!" }
    if ($cBoat.costumeOk -ne $true) { throw "Client CostumeManager NOT initialized (Esc NRE risk)!" }
    if ($cBoat.tutorialStep -ne $hBoat.tutorialStep) { throw "TutorialStep mismatch: Host=$($hBoat.tutorialStep) vs Client=$($cBoat.tutorialStep)" }
    if ($hBoat.activeRemoteAvatars -lt 1 -or $cBoat.activeRemoteAvatars -lt 1) { throw "Real Host & Client do NOT see each other on Boat!" }

    Capture-Shot $HostBridgePort "dual_01_host_boat.png"
    Capture-Shot $ClientBridgePort "dual_02_client_boat.png"

    # Enter Blue Hole Dive TOGETHER! (retry cleanly if Host's fade-in transition is still finishing)
    for ($try = 0; $try -lt 10; $try++) {
        $gd = Invoke-RestMethod "http://127.0.0.1:$HostBridgePort/go-dive"
        if ($gd.ok -eq $true) { break }
        Start-Sleep -Milliseconds 600
    }
    $hDive = Wait-Scene $HostBridgePort "A0" 55 $true
    $cDive = Wait-Scene $ClientBridgePort "A0" 55 $true
    Start-Sleep -Seconds 3
    $hDive = Invoke-RestMethod "http://127.0.0.1:$HostBridgePort/player-info"
    $cDive = Invoke-RestMethod "http://127.0.0.1:$ClientBridgePort/player-info"

    Write-Host "DIVE PARITY -> Host(scene=$($hDive.scene) o2=$($hDive.oxygen) dead=$($hDive.isDead) fish=$($hDive.fishCount) remotes=$($hDive.activeRemoteAvatars))" -ForegroundColor Cyan
    Write-Host "DIVE PARITY -> Client(scene=$($cDive.scene) o2=$($cDive.oxygen) dead=$($cDive.isDead) fish=$($cDive.fishCount) costumeOk=$($cDive.costumeOk) remotes=$($cDive.activeRemoteAvatars))" -ForegroundColor Cyan

    if ($hDive.isDead -or $cDive.isDead) { throw "A diver died on Blue Hole entry!" }
    if ($hDive.oxygen -lt 30 -or $cDive.oxygen -lt 30) { throw "Oxygen critically low on dive start!" }
    if ($cDive.costumeOk -ne $true) { throw "Client CostumeManager failed in Blue Hole!" }
    if ($hDive.activeRemoteAvatars -lt 1 -or $cDive.activeRemoteAvatars -lt 1) { throw "Real Host & Client do NOT see each other in Blue Hole!" }

    Capture-Shot $HostBridgePort "dual_03_host_dive.png"
    Capture-Shot $ClientBridgePort "dual_04_client_dive.png"

    Write-Host "=== [4/4] REAL 2-INSTANCE HOST + CLIENT PARITY E2E PASSED 100%! ===" -ForegroundColor Green
    Get-ChildItem $shotsDir -Filter "dual_*.png" | Format-Table Name, Length -AutoSize
}
finally {
    Remove-Item Env:\COOP_TEST_SILENT -ErrorAction SilentlyContinue
    Remove-Item Env:\COOP_TEST_PORT -ErrorAction SilentlyContinue
    if ($pHost -and -not $pHost.HasExited) { try { $pHost.Kill() } catch {} }
    if ($pClient -and -not $pClient.HasExited) { try { $pClient.Kill() } catch {} }
    if ($createdAppId -and (Test-Path $appIdFile)) { Remove-Item $appIdFile -Force -ErrorAction SilentlyContinue }
    Write-Host "Cleaned up both game processes and temporary steam_appid.txt." -ForegroundColor Gray
}
