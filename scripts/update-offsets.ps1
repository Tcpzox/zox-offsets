# One command for a Roblox update: dump our own offsets, check them against the
# live build, publish and push. It asks Windows for administrator by itself.
#
# Before you run it:
#   1. Roblox is open and you have JOINED a game.
#   2. Your character stands still and you do not move the camera.
#   3. The Roblox window is restored, not minimized.
#
#   pwsh scripts/update-offsets.ps1            # do everything
#   pwsh scripts/update-offsets.ps1 -DryRun    # check the setup, change nothing
#
# It stops (and publishes nothing) when the dump is for a different build than
# the one Roblox serves, because those numbers would be wrong.

[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$LaunchedElevated
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$dumperDir = Join-Path $repo 'dumper/RbxDumperV2'
$dumperExe = Join-Path $dumperDir 'RbxDumperV2.exe'

function Test-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal $identity
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-LiveBuild {
    $line = (dotnet run --project (Join-Path $repo 'tools/ZoxOffsets') -c Release -- deploy 2>$null |
        Select-Object -Last 1) -replace '^latest Windows build:\s*', ''
    return $line.Trim()
}

function Stop-WithHelp($message, [string[]]$steps) {
    Write-Host ''
    Write-Host "STOPPED: $message" -ForegroundColor Red
    foreach ($step in $steps) { Write-Host "  - $step" }
    exit 1
}

# ---------------------------------------------------------------- setup checks

if (-not (Test-Path $dumperExe)) {
    Stop-WithHelp 'the dumper is not built.' @(
        'Build it once, see the README section "Build without Visual Studio".',
        "Then copy RbxDumperV2.exe and its three DLLs into $dumperDir."
    )
}

if (-not (Test-Path (Join-Path $dumperDir 'config.json'))) {
    Stop-WithHelp 'dumper/RbxDumperV2/config.json is missing.' @(
        'Restore it from git: git checkout -- dumper/RbxDumperV2/config.json'
    )
}

$client = Get-Process RobloxPlayerBeta -ErrorAction SilentlyContinue
if (-not $client) {
    Stop-WithHelp 'Roblox is not running.' @(
        'Open Roblox and join a game.',
        'Wait until your character stands still, then run this again.'
    )
}

if ($DryRun) {
    Write-Host 'Setup looks fine:'
    Write-Host "  dumper   : $dumperExe"
    Write-Host "  client   : RobloxPlayerBeta, pid $($client.Id -join ', ')"
    Write-Host "  admin    : $(if (Test-Admin) { 'yes' } else { 'no - the real run asks Windows for it' })"
    Write-Host ''
    Write-Host 'A real run would: dump, compare the build with the live build, publish and push.'
    exit 0
}

# ------------------------------------------------------------------ elevation

if (-not (Test-Admin)) {
    $shell = (Get-Process -Id $PID).Path
    if (-not $shell) { $shell = 'pwsh.exe' }

    Write-Host 'Asking Windows for administrator - approve the prompt.'
    Start-Process -FilePath $shell -Verb RunAs -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', "`"$PSCommandPath`"",
        '-LaunchedElevated'
    )
    exit 0
}

# ----------------------------------------------------------------------- dump

$live = Get-LiveBuild
if ($live -notmatch '^version-') {
    Stop-WithHelp "could not read the live build from 'deploy' (got '$live')." @(
        'Check your internet connection.',
        'Run: dotnet run --project tools/ZoxOffsets -c Release -- deploy'
    )
}
Write-Host "Roblox serves: $live"

& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'dump.ps1')
if ($LASTEXITCODE -ne 0) {
    Stop-WithHelp "the dump failed (exit $LASTEXITCODE)." @(
        'Open dumps/last-dump.log and read the last lines.',
        'Join a game, wait until your character stands, keep the window restored, and run again.',
        'Do not move the camera after you join.'
    )
}

$dumped = Get-ChildItem -Path (Join-Path $repo 'dumps') -Directory -Filter 'version-*' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1

if (-not $dumped) {
    Stop-WithHelp 'no dump folder was written.' @(
        'Open dumps/last-dump.log and read the last lines.'
    )
}

if ($dumped.Name -ne $live) {
    Stop-WithHelp "the dump is for $($dumped.Name), but Roblox serves $live." @(
        'Your client is not on the LIVE channel, so these numbers are for another build.',
        'Put Roblox on the production channel (Fishstrap: Configure Settings -> Deployment -> Channel production).',
        'Join a game again and run this script again.'
    )
}

# -------------------------------------------------------------------- publish

Write-Host "Dump matches the live build. Publishing $($dumped.Name)..."
& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'auto.ps1')
$status = $LASTEXITCODE

if ($status -ne 0) {
    Stop-WithHelp "publishing failed (exit $status). Nothing was pushed." @(
        'Read the messages above.',
        'If it says the table did not validate, run the dump again from a game.'
    )
}

$published = (Select-String -Path (Join-Path $repo 'latest.json') -Pattern '"client_version":\s*"([^"]+)"' |
    Select-Object -First 1).Matches[0].Groups[1].Value

Write-Host ''
if ($published -eq $live) {
    Write-Host "Published $published." -ForegroundColor Green
}
else {
    Write-Host "Published $published, but the live build is $live - check latest.json." -ForegroundColor Yellow
}

Write-Host 'Next: start Zox and read the log line "cheat offsets: ... from ...". It must name this build.'
Write-Host 'Then test aimbot, ESP and FOV in the game.'

if ($LaunchedElevated) {
    Read-Host 'Press Enter to close this window'
}
