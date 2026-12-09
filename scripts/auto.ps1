# Publishes the current build's tables from this PC, with no one watching.
#
#   pwsh scripts/auto.ps1              # one pass; safe to run any time
#   schtasks /create /tn "Zox offsets" /sc hourly /tr "pwsh -File <this file>"
#
# Which dump it uses, in order:
#   1. dumps/<live build>/  — OUR OWN numbers from RbxDumperV2 (scripts/dump.ps1).
#      This is the path that does not depend on any other offsets provider.
#   2. the upstream mirror — bootstrap only, for a build we have not dumped yet.
#      It is validated exactly like our own, and the log line says which was used.
#
# Exit codes: 0 published or already current, 3 upstream has no dump for this
# build yet, anything else a real failure (nothing is committed in that case).

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

Push-Location $repo
try {
    $live = (dotnet run --project tools/ZoxOffsets -c Release -- deploy 2>$null |
        Select-Object -Last 1) -replace '^latest Windows build:\s*', ''
    if ($live -notmatch '^version-') {
        Write-Error "could not read the live build: '$live'"
        exit 1
    }

    $own = Join-Path $repo "dumps/$live"
    $ingestArgs = @('ingest', '--kind', 'all', '--out', '.', '--only-new')
    if ((Test-Path (Join-Path $own 'FFlags.json')) -and
        (Test-Path (Join-Path $own 'Offsets.json'))) {
        Write-Host "using our own dump: dumps/$live"
        $ingestArgs += @('--from-dump', $own, '--build-version', $live)
    }
    else {
        Write-Host "no own dump for $live — bootstrapping from the upstream mirror"
        $ingestArgs += @('--build-version', $live)
    }

    & dotnet run --project tools/ZoxOffsets -c Release -- @ingestArgs
    $status = $LASTEXITCODE

    if ($status -eq 3) {
        Write-Host "no dump for the live build yet (run scripts/dump.ps1 while the game is open)"
        exit 0
    }
    if ($status -ne 0) {
        Write-Error "ingest failed (exit $status) — nothing committed"
        exit $status
    }

    $changed = git status --porcelain -- FFlags.json latest.json struct
    if (-not $changed) {
        Write-Host "nothing changed"
        exit 0
    }

    $version = (Select-String -Path latest.json -Pattern '"client_version":\s*"([^"]+)"' |
        Select-Object -First 1).Matches[0].Groups[1].Value

    git add FFlags.json latest.json struct
    git -c user.name="zox-offsets" -c user.email="offsets@users.noreply.github.com" `
        commit -m "offsets: $version"
    git push
}
finally {
    Pop-Location
}
