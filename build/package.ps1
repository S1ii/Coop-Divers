param(
    [string]$Configuration = "Release",
    [string]$GameInstallPath = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $repoRoot "artifacts"
$stageDir = Join-Path $outDir "stage\BepInEx\plugins\CoopDivers"

if (Test-Path $stageDir) { Remove-Item (Join-Path $outDir "stage") -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

$buildArgs = @("build", (Join-Path $repoRoot "src\CoopDivers.Plugin\CoopDivers.Plugin.csproj"), "-c", $Configuration, "-p:DeployPlugin=false")
if ($GameInstallPath) { $buildArgs += "-p:GameInstallPath=$GameInstallPath" }
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "Build failed!" }

$binDir = Join-Path $repoRoot "src\CoopDivers.Plugin\bin\$Configuration\netstandard2.1"
Copy-Item (Join-Path $binDir "CoopDivers.Plugin.dll") $stageDir
Copy-Item (Join-Path $binDir "CoopDivers.Core.dll") $stageDir

$zipPath = Join-Path $outDir "CoopDivers-v2-Mono.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $outDir "stage\*") -DestinationPath $zipPath
Write-Host "Packaged: $zipPath" -ForegroundColor Green
