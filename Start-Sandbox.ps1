#Requires -Version 5.1
<#
.SYNOPSIS
    Runs this portable Skua folder inside a disposable Windows Sandbox.

.DESCRIPTION
    The package folder is mapped into the sandbox READ-ONLY. At logon the
    sandbox copies it to C:\Skua (writable, session-only) and starts Skua.exe.

    This is the strongest containment mode without a full VM: a Flash exploit
    is trapped inside the throwaway sandbox and cannot read or modify the real
    user profile, because the only host folder it can see is this package
    (read-only). Everything written inside the sandbox disappears when its
    window is closed.

    Requirements: Windows 10/11 Pro, Enterprise or Education with the
    "Windows Sandbox" optional feature enabled (admin is needed only to
    enable the feature once, not to run Skua).

.PARAMETER DataFolder
    Optional host folder to map read-write as C:\SkuaData and expose through
    SKUA_PORTABLE_DIR, so settings/scripts survive sandbox sessions. Point it
    at a folder that only contains Skua data (usually the package's Data
    folder). Leave empty for a fully disposable session.

.PARAMETER MemoryInMB
    Sandbox memory in MB. Default: 4096.

.PARAMETER NoLaunch
    Write the .wsb file and print it instead of starting Windows Sandbox.
    Useful for inspecting/validating the generated configuration.
#>
param(
    [string]$DataFolder,
    [int]$MemoryInMB = 4096,
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"
$package = $PSScriptRoot

if (-not (Test-Path (Join-Path $package "Skua.exe"))) {
    throw "Skua.exe was not found next to Start-Sandbox.ps1. Run this script from the portable package folder."
}

$sandboxExe = Join-Path $env:WINDIR "System32\WindowsSandbox.exe"
if (-not $NoLaunch -and -not (Test-Path $sandboxExe)) {
    throw "Windows Sandbox is not available on this machine. Enable 'Windows Sandbox' in 'Turn Windows features on or off' (Windows Pro/Enterprise/Education required)."
}
if ($MemoryInMB -lt 2048) {
    throw "MemoryInMB must be at least 2048."
}

$escape = { param($value) [System.Security.SecurityElement]::Escape($value) }

$xml = New-Object System.Text.StringBuilder
[void]$xml.AppendLine('<Configuration>')
[void]$xml.AppendLine('  <VGpu>Enable</VGpu>')
[void]$xml.AppendLine('  <Networking>Enable</Networking>')
[void]$xml.AppendLine('  <ClipboardRedirection>Disable</ClipboardRedirection>')
[void]$xml.AppendLine("  <MemoryInMB>$MemoryInMB</MemoryInMB>")
[void]$xml.AppendLine('  <MappedFolders>')
[void]$xml.AppendLine('    <MappedFolder>')
[void]$xml.AppendLine('      <HostFolder>' + (& $escape $package) + '</HostFolder>')
[void]$xml.AppendLine('      <SandboxFolder>C:\SkuaSource</SandboxFolder>')
[void]$xml.AppendLine('      <ReadOnly>true</ReadOnly>')
[void]$xml.AppendLine('    </MappedFolder>')

$dataDir = $null
if (-not [string]::IsNullOrWhiteSpace($DataFolder)) {
    if (-not (Test-Path $DataFolder)) {
        throw "DataFolder '$DataFolder' does not exist."
    }
    $dataDir = (Resolve-Path $DataFolder).Path
    [void]$xml.AppendLine('    <MappedFolder>')
    [void]$xml.AppendLine('      <HostFolder>' + (& $escape $dataDir) + '</HostFolder>')
    [void]$xml.AppendLine('      <SandboxFolder>C:\SkuaData</SandboxFolder>')
    [void]$xml.AppendLine('      <ReadOnly>false</ReadOnly>')
    [void]$xml.AppendLine('    </MappedFolder>')
}
[void]$xml.AppendLine('  </MappedFolders>')

$command = 'cmd.exe /c robocopy C:\SkuaSource C:\Skua /E /NFL /NDL /NJH /NJS'
if ($dataDir) {
    $command += ' &amp; set "SKUA_PORTABLE_DIR=C:\SkuaData"'
}
$command += ' &amp; start "" "C:\Skua\Skua.exe"'

[void]$xml.AppendLine('  <LogonCommand>')
[void]$xml.AppendLine('    <Command>' + $command + '</Command>')
[void]$xml.AppendLine('  </LogonCommand>')
[void]$xml.AppendLine('</Configuration>')

$wsb = Join-Path $env:TEMP ("Skua-Sandbox-" + [guid]::NewGuid().ToString("N") + ".wsb")
[System.IO.File]::WriteAllText($wsb, $xml.ToString(), (New-Object System.Text.UTF8Encoding($false)))

Write-Host "Sandbox config: $wsb" -ForegroundColor Cyan
if ($dataDir) {
    Write-Host "Persistent data: $dataDir -> C:\SkuaData (SKUA_PORTABLE_DIR)" -ForegroundColor Cyan
} else {
    Write-Host "Data is disposable (sandbox session only). Use -DataFolder to persist it." -ForegroundColor Yellow
}

if ($NoLaunch) {
    Get-Content $wsb
    return
}

Write-Host "Starting Windows Sandbox..." -ForegroundColor Cyan
Start-Process -FilePath $sandboxExe -ArgumentList ('"' + $wsb + '"')
