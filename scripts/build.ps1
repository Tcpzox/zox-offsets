#requires -Version 7
<#
.SYNOPSIS
    Build FFlags.json for the zox-offsets repo.

.DESCRIPTION
    Turns a Roblox offset dump (HPP or JSON, any of the shapes the community
    publishes) into the one file Zox fetches:

        {
          "metadata": { "client_version": "version-…", "dumped_at": "…",
                        "count": 14636, "source": "…" },
          "offsets":  { "FFlagFoo": "1A2B3C4", … }
        }

    Rules that keep the table safe, and that this script enforces:

      * Offsets are written as QUOTED HEX without 0x. Zox reads JSON strings as
        hex and JSON numbers as decimal, so quoting every value removes the
        single most expensive way to get this wrong ("255" is 0x255).
      * The client_version stamp comes from the dump when the dump carries one.
        -Version only fills it in for a dump that says nothing, and the installed
        client is the last resort. A table labelled with the wrong build wins
        merges it should lose, and a wrong offset is written into the client.
      * A flag that is missing stays missing. Offset 0 is a real offset, so
        nothing is ever zero-filled to "fill a hole".

.PARAMETER Source
    A file path or an https URL. HPP or JSON, flat or nested.

.PARAMETER FromZoxCache
    Use the table Zox itself already fetched and cached (%LOCALAPPDATA%\Zox\
    cache\offset_cache.json). This is the easiest honest start: it is a real
    table for a real build, already in the shape Zox expects.

.PARAMETER Version
    Override the client_version stamp, e.g. version-2c6fd5e09aaf4cfa.
    Only used when the dump itself does not name a build.

.PARAMETER Merge
    Keep entries the new dump does not contain (the new dump still wins on
    overlap). Default is replace, so a fresh full dump cannot leave yesterday's
    values behind for flags it dropped.

.PARAMETER Out
    Output path. Defaults to FFlags.json at the repo root.

.EXAMPLE
    pwsh scripts/build.ps1 -Source https://imtheo.lol/Offsets/FFlags.json

.EXAMPLE
    pwsh scripts/build.ps1 -Source .\dump.hpp -Version version-2c6fd5e09aaf4cfa -Merge
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string] $Source,

    [string] $Version,

    [switch] $Merge,

    [switch] $FromZoxCache,

    [string] $Out
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path $PSScriptRoot -Parent
if (-not $Out) { $Out = Join-Path $repoRoot 'FFlags.json' }

# A table key has to be a plain identifier. This is what keeps "Total Offsets",
# "Dumped At" and prose out of a table whose container holds scalar metadata
# beside real flags.
$TableKeyPattern = '^[A-Za-z_][A-Za-z0-9_]*$'

# Scalars that sit inside a table container but describe it rather than being a
# flag. Their names are plain identifiers too, so they need naming.
$MetadataNames = @(
    'source', 'updated', 'count', 'client_version', 'dumped_at', 'dumped at',
    'roblox version', 'client version', 'total offsets', 'total',
    'robloxversion', 'clientversion'
)

# Container keys that hold the real name -> offset map. When a dump nests the
# table ({"FFlags": {…}}, {"metadata": …, "offsets": {…}}) this is where it is.
# 'fflagsoffsets' is deliberately absent: it is NtRead's ENGINE block, not flags.
$ContainerNames = @('offsets', 'fflags', 'flags', 'data', 'flags_offsets')

# ---------------------------------------------------------------- source text

function Read-SourceText {
    param([Parameter(Mandatory)] [string] $Where)

    if ($Where -match '^https?://') {
        Write-Host "fetching $Where"
        $response = Invoke-WebRequest -Uri $Where -UseBasicParsing -TimeoutSec 60 `
            -Headers @{ 'Cache-Control' = 'no-cache'; 'User-Agent' = 'Mozilla/5.0 (Zox offsets build)' }
        return [string] $response.Content
    }

    if (-not (Test-Path -LiteralPath $Where)) {
        throw "no such file: $Where"
    }

    Write-Host "reading $Where"
    return Get-Content -LiteralPath $Where -Raw
}

# -------------------------------------------------------------------- parsing

function Convert-OffsetValue {
    <#
        One JSON/loose value to a ulong. Strings are hex (Zox's rule), numbers
        are decimal (JSON's rule). Anything else is skipped rather than guessed.
    #>
    param($Value)

    if ($Value -is [string]) {
        $text = $Value.Trim()
        if ($text -match '^0[xX](?<hex>[0-9A-Fa-f]+)$') { $text = $Matches['hex'] }
        if ($text -notmatch '^[0-9A-Fa-f]+$' -or $text.Length -gt 16) { return $null }
        return [System.Convert]::ToUInt64($text, 16)
    }

    if ($Value -is [bool]) { return [uint64]($(if ($Value) { 1 } else { 0 })) }

    if ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal]) {
        $number = [double] $Value
        if ($number -lt 0 -or $number -gt 1.8446744073709552E19) { return $null }
        return [uint64][Math]::Round($number)
    }

    return $null
}

# Subtrees that hold ENGINE offsets, not FastFlags. NtRead publishes
# {"FFlagOffsets": {"FFlagList": "0x8E1B0D0", …}} beside the real table; those
# keys match the flag prefix but are not flags, and importing them into the
# table is how a flag called FFlagList ends up pointing at an unrelated struct.
# Zox's own parser never descends here either.
$SkipSubtrees = @('fflagsoffsets')

# The handful of engine keys that appear at the root of some dumps as well.
$SkipNames = @('FFlagList', 'ValueGetSet', 'FlagToValue')

function Add-FlatTable {
    <#
        Copy one name -> offset container into the map. Names are NOT filtered by
        flag prefix: Zox's own cache stores most entries as the prefix-stripped
        alias ("AckPaceEnabled"), which the resolver re-prefixes on lookup, so a
        prefix whitelist would throw away 99% of a perfectly good table.
        Instead a nested object is worth one more level ({"FFlags": {...}}), and
        every scalar in the container is a flag unless it is named as metadata.
    #>
    param($Node, [hashtable] $Into, [int] $Depth = 0)

    if ($null -eq $Node -or $Depth -gt 3) { return }
    if ($Node -isnot [System.Collections.IDictionary]) { return }

    foreach ($key in $Node.Keys) {
        $name = [string] $key
        $lower = $name.ToLowerInvariant()

        if ($SkipSubtrees -contains $lower) { continue }

        $value = $Node[$key]

        if ($value -is [System.Collections.IDictionary]) {
            Add-FlatTable $value $Into ($Depth + 1)
            continue
        }

        if ($name -notmatch $TableKeyPattern) { continue }
        if ($MetadataNames -contains $lower) { continue }
        if ($SkipNames -contains $name) { continue }

        $parsed = Convert-OffsetValue $value
        if ($null -ne $parsed) { $Into[$name] = $parsed }
    }
}

function Get-TableContainer {
    <#
        The object that actually holds name -> offset. A root container wins; a
        flat table is its own container. Order matters only when a dump has both
        (external offsets beside flags) — the flags container is preferred.
    #>
    param($Root)

    if ($Root -isnot [System.Collections.IDictionary]) { return $Root }

    foreach ($wanted in @('fflags', 'offsets', 'flags', 'flags_offsets', 'data')) {
        foreach ($key in $Root.Keys) {
            if ([string] $key -ieq $wanted -and $Root[$key] -is [System.Collections.IDictionary]) {
                return $Root[$key]
            }
        }
    }

    return $Root
}

function Read-HppTable {
    param([string] $Text, [hashtable] $Into)

    # Same shape Zox parses, so anything this accepts the app accepts too.
    $pattern = '(?:uintptr_t|uint32_t|uint64_t|size_t|auto|const\s+\w+|DWORD)\s+(?<name>\w+)\s*=\s*(?<value>0x[0-9A-Fa-f]+)\s*;?'
    foreach ($match in [regex]::Matches($Text, $pattern)) {
        $name = $match.Groups['name'].Value
        if ($name -notmatch $TableKeyPattern) { continue }
        if ($SkipNames -contains $name) { continue }

        $hex = $match.Groups['value'].Value -replace '^0[xX]', ''
        try { $Into[$name] = [System.Convert]::ToUInt64($hex, 16) } catch { continue }
    }
}

function Read-Table {
    param([string] $Text)

    $map = @{}

    if ($Text.TrimStart().StartsWith('{') -or $Text.TrimStart().StartsWith('[')) {
        try {
            $document = $Text | ConvertFrom-Json -AsHashtable -Depth 100
            Add-FlatTable (Get-TableContainer $document) $map
            return $map
        }
        catch {
            Write-Host "not JSON ($($_.Exception.Message)) — trying HPP"
        }
    }

    Read-HppTable $Text $map
    return $map
}

# ------------------------------------------------------------------- stamps

function Find-VersionInText {
    param([string] $Text)

    if ($Text -match '"?(?:client_version|client version|roblox version)"?\s*[:=]\s*"?(?<v>version-[0-9a-fA-F]+|[\w.\-]+)"?') {
        return $Matches['v'].Trim('"')
    }

    if ($Text -match 'Roblox\s*Version\s*[:=]\s*"?(?<v>version-[0-9a-fA-F]+)"?') {
        return $Matches['v']
    }

    return $null
}

function Get-InstalledClientVersion {
    <#
        The build actually on this machine: the newest version folder across the
        official layout and the folder shapes other launchers lay down. Only a
        fallback — a dump that names its own build is always believed first.
    #>
    $roots = [System.Collections.Generic.List[string]]::new()
    $roots.Add((Join-Path $env:LOCALAPPDATA 'Roblox\Versions'))
    foreach ($candidate in Get-ChildItem -LiteralPath $env:LOCALAPPDATA -Directory -ErrorAction SilentlyContinue) {
        $roots.Add((Join-Path $candidate.FullName 'RblxVersions'))
        $roots.Add((Join-Path $candidate.FullName 'Library\Versions'))
    }

    $best = $null
    foreach ($root in $roots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        foreach ($folder in Get-ChildItem -LiteralPath $root -Directory -ErrorAction SilentlyContinue) {
            if ($folder.Name -notmatch '^version-[0-9a-fA-F]+$') { continue }
            if ($null -eq $best -or $folder.LastWriteTimeUtc -gt $best.LastWriteTimeUtc) { $best = $folder }
        }
    }

    return $(if ($best) { $best.Name } else { $null })
}

# ---------------------------------------------------------------------- main

if ($FromZoxCache) {
    $Source = Join-Path $env:LOCALAPPDATA 'Zox\cache\offset_cache.json'
    if (-not (Test-Path -LiteralPath $Source)) {
        throw "no Zox cache at $Source — run Zox once so it fetches a table, or pass -Source instead"
    }
}

if (-not $Source) {
    throw "give a dump to read: pwsh scripts/build.ps1 -Source <path-or-url>  (or -FromZoxCache)"
}

$text = Read-SourceText $Source
$table = Read-Table $text

if ($table.Count -eq 0) {
    throw "no flag offsets found in $Source — check that it is an offset dump and not a page"
}

$stampVersion = $Version
if (-not $stampVersion) { $stampVersion = Find-VersionInText $text }
$versionOrigin = 'dump'
if (-not $stampVersion) {
    $stampVersion = Get-InstalledClientVersion
    $versionOrigin = 'installed client'
}
if (-not $stampVersion) {
    $versionOrigin = 'none'
    Write-Warning "this dump names no build and no installed client was found — the table will have an empty client_version and will lose merges it should win"
}

$previousCount = 0
if ($Merge -and (Test-Path -LiteralPath $Out)) {
    try {
        $existing = Read-Table (Get-Content -LiteralPath $Out -Raw)
        $previousCount = $existing.Count
        foreach ($key in $existing.Keys) {
            if (-not $table.ContainsKey($key)) { $table[$key] = $existing[$key] }
        }
    }
    catch {
        Write-Warning "could not read the existing $Out — writing a fresh table"
    }
}

$offsets = [ordered]@{}
foreach ($key in ($table.Keys | Sort-Object)) {
    # Lowercase, 0x-prefixed: byte-for-byte the shape Zox writes to its own
    # offset_cache.json, so a reader can diff the two files without surprises.
    $offsets[$key] = '0x{0:x}' -f $table[$key]
}

$sourceLabel = $(if ($Source -match '^https?://') { ([uri]$Source).Host } else { Split-Path $Source -Leaf })
$document = [ordered]@{
    metadata = [ordered]@{
        client_version = $(if ($stampVersion) { $stampVersion } else { '' })
        dumped_at      = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        count          = $table.Count
        source         = $sourceLabel
    }
    offsets  = $offsets
}

$json = $document | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($Out, $json + "`n", [System.Text.UTF8Encoding]::new($false))

Write-Host ""
Write-Host "wrote $Out"
Write-Host "  flags          : $($table.Count)"
if ($previousCount -gt 0) { Write-Host "  kept from old  : $($table.Count - ($table.Count - $previousCount))" }
Write-Host "  client_version : $(if ($stampVersion) { "$stampVersion ($versionOrigin)" } else { '(empty)' })"
Write-Host "  source         : $sourceLabel"
if ($table.Count -lt 100) {
    Write-Warning "a table this small is almost certainly a partial dump"
}
Write-Host ""
Write-Host "next: pwsh scripts/publish.ps1   (or test it in Zox first — see README)"
