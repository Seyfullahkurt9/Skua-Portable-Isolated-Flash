<#
.SYNOPSIS
    Builds a fully self-contained, portable Skua folder.

.DESCRIPTION
    Produces dist\Skua-Portable-<arch>\ containing:
      - Skua.exe / Skua.Manager.exe published as self-contained .NET
        (no installed .NET runtime required)
      - Flash\Flash.ocx loaded registration-free via app.manifest
        (no MSI, no regsvr32, no machine-wide Flash registration)
      - skua.swf, FFDec, scripts data and a portable.txt marker so all
        Skua data is written next to the executable (Data\) instead of
        %APPDATA%\Skua.

.PARAMETER Platform
    win-x64 (default) or win-x86.

.PARAMETER OutputRoot
    Destination root. Default: .\dist

.PARAMETER IncludeFFDec
    Copy the FFDec folder (needed only for the "map item" ScriptMap feature).
    If omitted, ScriptMap decompilation is unavailable but the app still runs.

.EXAMPLE
    .\Publish-Portable.ps1 -Platform win-x64 -IncludeFFDec
#>

param(
    [ValidateSet("win-x64", "win-x86")][string]$Platform = "win-x64",
    [string]$OutputRoot = ".\dist",
    [switch]$IncludeFFDec
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$repo = $PSScriptRoot
$arch = if ($Platform -eq "win-x86") { "x86" } else { "x64" }
$msbuildPlatform = if ($Platform -eq "win-x86") { "x86" } else { "x64" }
$destination = Join-Path (Join-Path $repo $OutputRoot) "Skua-Portable-$arch"
$staging = Join-Path (Join-Path $repo $OutputRoot) "_staging-$arch"

function Write-Step([string]$Message) {
    Write-Host "`n==> $Message" -ForegroundColor Cyan
}

if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
if (Test-Path $destination) { Remove-Item -Recurse -Force $destination }
New-Item -ItemType Directory -Force $staging, $destination | Out-Null

Write-Step "Restoring packages ($Platform)"
& dotnet restore (Join-Path $repo "Skua.Manager\Skua.Manager.csproj") `
    -p:Platform=$msbuildPlatform -r $Platform `
    --source https://api.nuget.org/v3/index.json
if ($LASTEXITCODE -ne 0) { throw "Restore failed" }

# Skua.App.WPF is the actual game client; Skua.Manager is the launcher/updater.
$projects = @(
    "Skua.App.WPF\Skua.App.WPF.csproj",
    "Skua.Manager\Skua.Manager.csproj",
    "Skua.FlashHost\Skua.FlashHost.csproj"
)

foreach ($project in $projects) {
    Write-Step "Publishing $project ($Platform, self-contained)"
    $projectPath = Join-Path $repo $project
    $projectName = [System.IO.Path]::GetFileNameWithoutExtension($project)
    $projectOut = Join-Path $staging $projectName

    & dotnet publish $projectPath `
        -c Release `
        -r $Platform `
        --self-contained true `
        -p:Platform=$msbuildPlatform `
        -p:PublishSingleFile=false `
        -o $projectOut
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $project" }
}

Write-Step "Merging publish output"
# Manager first, then the game client overwrites shared files with the client build.
Copy-Item -Recurse -Force (Join-Path $staging "Skua.Manager\*") $destination
Copy-Item -Recurse -Force (Join-Path $staging "Skua.App.WPF\*") $destination

# Copy only the host's own files. Its self-contained publish also contains a
# WindowsForms runtime with a reference-assembly WindowsBase.dll; copying the
# whole folder would overwrite the WPF app's full WindowsBase.dll. The host
# shares the app's runtime in the same folder instead.
$flashHostOut = Join-Path $staging "Skua.FlashHost"
foreach ($file in @(
    "Skua.FlashHost.exe",
    "Skua.FlashHost.dll",
    "Skua.FlashHost.deps.json",
    "Skua.FlashHost.runtimeconfig.json"
)) {
    Copy-Item (Join-Path $flashHostOut $file) (Join-Path $destination $file) -Force
}

# Symbols are noisy in a portable release; they are not needed at runtime.
Get-ChildItem $destination -Recurse -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force

# The game client renames Skua.App.WPF.exe to Skua.exe in its PostBuild target,
# but publish may still produce the original name. Normalize it.
$appExe = Join-Path $destination "Skua.App.WPF.exe"
if (Test-Path $appExe) {
    Copy-Item $appExe (Join-Path $destination "Skua.exe") -Force
    Remove-Item $appExe -Force
}

Write-Step "Ensuring bundled Flash + SWF + portable marker"
New-Item -ItemType Directory -Force (Join-Path $destination "Flash") | Out-Null
$flashSource = Join-Path $repo "Skua.App.WPF\Flash\$(if ($arch -eq 'x86') { 'Flash32.ocx' } else { 'Flash64.ocx' })"
Copy-Item $flashSource (Join-Path $destination "Flash\Flash.ocx") -Force

Copy-Item (Join-Path $repo "Skua.AS3\skua\bin\skua.swf") (Join-Path $destination "skua.swf") -Force
Copy-Item (Join-Path $repo "Skua.App.WPF\portable.txt") (Join-Path $destination "portable.txt") -Force

if ($IncludeFFDec -and (Test-Path (Join-Path $repo "FFDec"))) {
    Write-Step "Copying FFDec (optional map-item decompiler)"
    Copy-Item -Recurse -Force (Join-Path $repo "FFDec") (Join-Path $destination "FFDec")
}

Write-Step "Writing launcher"
@"
@echo off
rem Portable Skua launcher. All data is stored in .\Data (see portable.txt).
start "" "%~dp0Skua.Manager.exe"
"@ | Set-Content -Encoding ASCII (Join-Path $destination "Start.cmd")

# Optional strong-isolation launcher: runs the package inside a disposable
# Windows Sandbox (Pro/Enterprise/Education + Windows Sandbox feature).
@"
@echo off
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%PS%" set "PS=pwsh"
"%PS%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-Sandbox.ps1" %*
"@ | Set-Content -Encoding ASCII (Join-Path $destination "Start-Sandbox.cmd")
Copy-Item (Join-Path $repo "Start-Sandbox.ps1") (Join-Path $destination "Start-Sandbox.ps1") -Force
Copy-Item (Join-Path $repo "PORTABLE.md") (Join-Path $destination "PORTABLE.md") -Force

Write-Step "Done"
$sizeMb = [math]::Round(((Get-ChildItem $destination -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host "Portable package: $destination" -ForegroundColor Green
Write-Host "Size: $sizeMb MB" -ForegroundColor Green
Write-Host "Run: $destination\Start.cmd (or Skua.exe directly)" -ForegroundColor Green
