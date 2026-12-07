# Publishes the current build's tables from this PC, with no one watching.
#
#   pwsh scripts/auto.ps1              # one pass; safe to run any time
#   schtasks /create /tn "Zox offsets" /sc hourly /tr "pwsh -File <this file>"
#
# Exit codes: 0 published or already current, 3 upstream has no dump for this
# build yet, anything else a real failure (nothing is committed in that case).
#
# This does not read the game client: it publishes a VALIDATED table from an
# upstream dump. Producing our own numbers still needs a running client — see
# README "What still needs a live client".

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

Push-Location $repo
try {
    dotnet run --project tools/ZoxOffsets -c Release -- ingest --kind all --out . --only-new
    $status = $LASTEXITCODE

    if ($status -eq 3) {
        Write-Host "upstream has nothing for the live build yet"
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
