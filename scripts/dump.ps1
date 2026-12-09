# Runs our own RbxDumperV2 against the game client and puts the result where
# `ingest --from-dump` expects it.
#
#   pwsh scripts/dump.ps1              # dump into dumps/<build>/
#   pwsh scripts/dump.ps1 -Publish     # also ingest, commit and push
#
# Requirements (from theo's guide, offsets.imtheo.lol/docs/dumper):
#   1. Roblox is running and you have JOINED a game. Do not move the camera
#      after joining; rejoin if you did.
#   2. dumper/RbxDumperV2/RbxDumperV2.exe exists — either built with
#      `cmake -B cmake-build-release -DCMAKE_BUILD_TYPE=Release` inside
#      dumper/RbxDumperV2, or taken from theo's release.zip.
#
# The dumper writes <its working dir>/version-xxxxxxxx/, so this script gives it
# a throwaway directory, then moves that folder to dumps/.

[CmdletBinding()]
param(
    [switch]$Publish,
    [int]$WaitSeconds = 180
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$dumperDir = Join-Path $repo 'dumper/RbxDumperV2'
$dumpsDir = Join-Path $repo 'dumps'

if (-not (Test-Path (Join-Path $dumperDir 'config.json'))) {
    throw "dumper/RbxDumperV2/config.json is missing — the dumper needs it before it will run"
}

$exe = @(
    (Join-Path $dumperDir 'RbxDumperV2.exe'),
    (Join-Path $dumperDir 'cmake-build-release/RbxDumperV2/RbxDumperV2.exe'),
    (Join-Path $dumperDir 'cmake-build-debug/RbxDumperV2/RbxDumperV2.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $exe) {
    throw @"
RbxDumperV2.exe was not found. Build it once (see the README's
"Build without Visual Studio" section):
  cmake -S dumper/RbxDumperV2 -B <build dir> -G Ninja -DCMAKE_BUILD_TYPE=Release
  cmake --build <build dir> --target RbxDumperV2
Then copy RbxDumperV2.exe and the three MinGW DLLs into dumper/RbxDumperV2.
"@
}

$client = Get-Process RobloxPlayerBeta -ErrorAction SilentlyContinue
if (-not $client) {
    throw "Roblox is not running. Open it, join the dumper game (113264082193197), then run this again."
}

# A clean scratch dir: the dumper writes into its own working directory, and an
# old version-* folder there would make "the newest one" ambiguous.
$scratch = Join-Path ([System.IO.Path]::GetTempPath()) ("zox-dump-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null

Push-Location $scratch
try {
    Write-Host "Dumping (this takes about a minute)…"
    Copy-Item (Join-Path $dumperDir 'config.json') $scratch
    $process = Start-Process -FilePath $exe -WorkingDirectory $scratch -PassThru
    if (-not $process.WaitForExit($WaitSeconds * 1000)) {
        throw "the dumper did not finish in $WaitSeconds s — it is still running, close it if it hangs"
    }

    $out = Get-ChildItem -Path $scratch -Directory -Filter 'version-*' |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $out) {
        # The dumper only explains itself in its own log, and the scratch dir goes
        # away in `finally`, so keep the log where the next person can read it.
        $log = Get-ChildItem -Path (Join-Path $scratch 'Logs') -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($log) {
            New-Item -ItemType Directory -Path $dumpsDir -Force | Out-Null
            Copy-Item $log.FullName (Join-Path $dumpsDir 'last-dump.log') -Force
            $tail = (Get-Content $log.FullName -Tail 12) -join [Environment]::NewLine
            throw "the dumper wrote no version-* folder. Its log ($($log.Name)) is copied to dumps/last-dump.log. Last lines:" + [Environment]::NewLine + $tail
        }
        throw "the dumper wrote no version-* folder and no log — read the console window it printed to"
    }
    foreach ($needed in 'FFlags.json', 'Offsets.json') {
        if (-not (Test-Path (Join-Path $out.FullName $needed))) {
            throw "$($out.FullName) has no $needed — the dump is incomplete"
        }
    }

    New-Item -ItemType Directory -Path $dumpsDir -Force | Out-Null
    $target = Join-Path $dumpsDir $out.Name
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    Copy-Item $out.FullName $target -Recurse
    Write-Host "dumped $($out.Name) -> $target"
}
finally {
    Pop-Location
    Remove-Item $scratch -Recurse -Force -ErrorAction SilentlyContinue
}

if ($Publish) {
    & (Join-Path $PSScriptRoot 'auto.ps1')
    exit $LASTEXITCODE
}
