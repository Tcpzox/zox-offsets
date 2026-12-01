#requires -Version 7
<#
.SYNOPSIS
    Publish FFlags.json to github.com/Tcpzox/zox-offsets and prove the URL serves it.

.DESCRIPTION
    One command from "I have a new dump" to "Zox can fetch it":

        1. optionally rebuilds FFlags.json (pass -Source, same args as build.ps1)
        2. makes this folder a git repo on first run, and creates the GitHub repo
           with `gh` if it does not exist yet
        3. commits, pushes, then downloads the raw URL and checks that the file
           that arrived parses to the same table that was built

    Step 3 is the point. "Pushed" and "served" are different claims, and GitHub's
    raw CDN lags a push by a few seconds to a few minutes.

.PARAMETER Source
    Optional dump (file or https URL) to rebuild FFlags.json from before publishing.

.PARAMETER Version
    Optional client_version override, same rule as build.ps1.

.PARAMETER Merge
    Keep entries the new dump lacks (see build.ps1).

.PARAMETER Message
    Commit message. Defaults to "Offsets for <client_version> · <date>".

.PARAMETER NoPush
    Commit locally and stop.

.EXAMPLE
    pwsh scripts/publish.ps1 -Source https://imtheo.lol/Offsets/FFlags.json

.EXAMPLE
    pwsh scripts/publish.ps1            # just commit and push what is already built
#>
[CmdletBinding()]
param(
    [string] $Source,
    [string] $Version,
    [switch] $Merge,
    [string] $Table,
    [string] $Message,
    [switch] $NoPush,
    [string] $RemoteSlug = 'Tcpzox/zox-offsets'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path $PSScriptRoot -Parent
$tablePath = if ($Table) { $Table } else { Join-Path $repoRoot 'FFlags.json' }
$rawUrl = "https://raw.githubusercontent.com/$RemoteSlug/main/FFlags.json"
$repoUrl = "https://github.com/$RemoteSlug.git"

function Invoke-Git {
    # $args, not a declared parameter: git's own switches (-A, -m, -u) are not
    # PowerShell parameter names, and a declared [string[]] would try to bind them.
    & git @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed (exit $LASTEXITCODE)" }
}

# ----------------------------------------------------------------- 1. build

if ($Source) {
    $buildArgs = @{ Source = $Source }
    if ($Version) { $buildArgs.Version = $Version }
    if ($Merge) { $buildArgs.Merge = $true }
    & (Join-Path $PSScriptRoot 'build.ps1') @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 failed" }
}

if (-not (Test-Path -LiteralPath $tablePath)) {
    throw "no $tablePath yet — run: pwsh scripts/build.ps1 -Source <dump>"
}

$document = Get-Content -LiteralPath $tablePath -Raw | ConvertFrom-Json -AsHashtable
$count = [int] $document['metadata']['count']
$clientVersion = [string] $document['metadata']['client_version']

if ($count -le 0) { throw "FFlags.json has no offsets — refusing to publish an empty table" }
if (-not $clientVersion) {
    Write-Warning "client_version is empty: Zox will use this table only to fill gaps, never as the table for a build"
}

if (-not $Message) {
    $Message = "Offsets for $(if ($clientVersion) { $clientVersion } else { 'unknown build' }) · $(Get-Date -Format 'yyyy-MM-dd')"
}

# --------------------------------------------------------------- 2. repo

Push-Location $repoRoot
try {
    if (-not (Test-Path -LiteralPath (Join-Path $repoRoot '.git'))) {
        Write-Host "initialising the repo"
        Invoke-Git init -b main
    }

    $hasOrigin = $false
    & git remote get-url origin *> $null
    $hasOrigin = $LASTEXITCODE -eq 0

    if (-not $hasOrigin) {
        $gh = Get-Command gh -ErrorAction SilentlyContinue
        $remoteExists = $false
        if ($gh) {
            & gh repo view $RemoteSlug *> $null
            $remoteExists = $LASTEXITCODE -eq 0
        }

        if ($gh -and -not $remoteExists) {
            Write-Host "creating github.com/$RemoteSlug"
            Invoke-Git remote add origin $repoUrl
            & gh repo create $RemoteSlug --public --source . --remote origin --description "Offset tables for Zox" *> $null
            if ($LASTEXITCODE -ne 0) {
                throw "gh repo create failed — is gh authenticated? (gh auth login)"
            }
        }
        elseif ($gh) {
            Invoke-Git remote add origin $repoUrl
        }
        else {
            Invoke-Git remote add origin $repoUrl
            Write-Warning "gh is not installed; the repo must already exist on GitHub for the push to work"
        }
    }

    Invoke-Git add -A

    & git diff --cached --quiet
    if ($LASTEXITCODE -eq 0) {
        Write-Host "nothing new to commit"
    }
    else {
        Invoke-Git commit -m $Message
    }

    if ($NoPush) {
        Write-Host "committed locally; -NoPush was given so nothing was pushed"
        return
    }

    Invoke-Git push -u origin main
}
finally {
    Pop-Location
}

# --------------------------------------------------------------- 3. verify

Write-Host ""
Write-Host "checking $rawUrl"
$served = $null
for ($attempt = 1; $attempt -le 4; $attempt++) {
    try {
        $response = Invoke-WebRequest -Uri $rawUrl -UseBasicParsing -TimeoutSec 30 `
            -Headers @{ 'Cache-Control' = 'no-cache' }
        $served = [string] $response.Content
        break
    }
    catch {
        Write-Host "  attempt $attempt did not answer ($($_.Exception.Message)), waiting for the CDN"
        Start-Sleep -Seconds 10
    }
}

if ($null -eq $served) {
    Write-Warning "pushed, but $rawUrl is not answering yet — GitHub can take a minute. Re-check before pointing Zox at it."
    return
}

try {
    $remote = $served | ConvertFrom-Json -AsHashtable
    $remoteCount = [int] $remote['metadata']['count']
    $remoteVersion = [string] $remote['metadata']['client_version']
}
catch {
    throw "the URL answered but the body is not JSON — check the repo's default branch is main"
}

Write-Host ""
Write-Host "published"
Write-Host "  flags          : $count (served: $remoteCount)"
Write-Host "  client_version : $(if ($clientVersion) { $clientVersion } else { '(empty)' }) (served: $(if ($remoteVersion) { $remoteVersion } else { '(empty)' }))"
Write-Host ""
Write-Host "use it in Zox: Settings > Offsets > Source: Custom URL… > $rawUrl"

if ($remoteCount -ne $count -or $remoteVersion -ne $clientVersion) {
    Write-Warning "the served copy does not match what was built yet — the CDN is still catching up, or the push landed on another branch"
}
