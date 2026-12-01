#requires -Version 7
<#
.SYNOPSIS
    Locate FastFlag names in the running Roblox client, and verify a candidate
    offset table against it.

.DESCRIPTION
    Two jobs, both read-only, both against the client that is running right now:

      -Names   find the flag-name table in the client's memory and write every
               name it holds to names.json. This is YOUR list for THIS build —
               no community dump involved.

      default  verify a table: for every name -> offset, read the target address
               and say whether it is mapped data of a plausible flag type. A
               table whose addresses are unreadable, or land in code, is a table
               for a different build and must not be published.

    Needs administrator rights, because reading another process's memory does.
    Zox itself already runs elevated, so run this from an elevated shell.

    WHAT THIS CANNOT DO: derive the offsets from scratch. The name table is
    findable by string, but the map that stores each flag's live value is
    reached through engine struct offsets (the FFlagList/FlagToValue/ValueGetSet
    numbers a dumper publishes), and those come from disassembly, not strings.
    A from-scratch dumper is a research job; this is the honest half that can be
    checked against the running client.

.PARAMETER Names
    Extract the flag-name list instead of verifying a table.

.PARAMETER Table
    Table to verify. Defaults to FFlags.json.

.PARAMETER Seed
    A flag name known to exist in this build, used to find the name table.
    Defaults to a name from the table being verified.

.PARAMETER Out
    Where to write names.json (with -Names) or the curated table.

.PARAMETER KeepUnknown
    With verification, keep entries whose value does not classify, as long as
    the address is readable data.

.EXAMPLE
    pwsh scripts/find.ps1 -Names

.EXAMPLE
    pwsh scripts/find.ps1 -Table .\FFlags.json
#>
[CmdletBinding(DefaultParameterSetName = 'Verify')]
param(
    [Parameter(ParameterSetName = 'Names')]
    [switch] $Names,

    [string] $Table,

    [string] $Seed,

    [string] $Out,

    [switch] $KeepUnknown
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path $PSScriptRoot -Parent
if (-not $Table) { $Table = Join-Path $repoRoot 'FFlags.json' }

# The whole Win32 + scan core is C#: scanning a few GB from PowerShell's own
# byte loops takes minutes and pegs a core. Compiled once per run.
if (-not ('ZoxMemory' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class ZoxMemory
{
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool ReadProcessMemory(IntPtr h, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Module32FirstW(IntPtr snap, ref MODULEENTRY32W entry);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Module32NextW(IntPtr snap, ref MODULEENTRY32W entry);
    [DllImport("kernel32", SetLastError = true)]
    static extern IntPtr VirtualQueryEx(IntPtr h, IntPtr address, out MEMORY_BASIC_INFORMATION mbi, IntPtr length);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MODULEENTRY32W
    {
        public uint dwSize, th32ModuleID, th32ProcessID, GlblcntUsage, ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public UIntPtr RegionSize;
        public uint State, Protect, Type;
    }

    const uint PROCESS_VM_READ = 0x0010;
    const uint PROCESS_QUERY_INFORMATION = 0x0400;
    const uint MEM_COMMIT = 0x1000;
    const uint PAGE_GUARD = 0x100;
    const uint TH32CS_SNAPMODULE = 0x08;

    static IntPtr _handle;
    public static bool IsOpen { get { return _handle != IntPtr.Zero; } }
    public static ulong Base { get; private set; }
    public static uint Pid { get; private set; }

    public static string Open(uint pid, string moduleName)
    {
        Pid = pid;
        _handle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
        if (_handle == IntPtr.Zero)
            return "OpenProcess failed (" + Marshal.GetLastWin32Error() + ") — run this from an elevated shell";

        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, pid);
        try
        {
            var entry = new MODULEENTRY32W();
            entry.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
            bool ok = Module32FirstW(snap, ref entry);
            while (ok)
            {
                if (string.Equals(entry.szModule, moduleName, StringComparison.OrdinalIgnoreCase))
                {
                    Base = (ulong)entry.modBaseAddr.ToInt64();
                    return null;
                }
                ok = Module32NextW(snap, ref entry);
            }
        }
        finally { CloseHandle(snap); }

        return "could not find " + moduleName + " in pid " + pid;
    }

    public static byte[] Read(ulong address, int size)
    {
        if (_handle == IntPtr.Zero) return null;
        var buffer = new byte[size];
        IntPtr got;
        if (!ReadProcessMemory(_handle, new IntPtr((long)address), buffer, new IntPtr(size), out got))
            return null;
        if (got.ToInt64() != size) return null;
        return buffer;
    }

    /// <summary>Regions that are safe to read: committed, not guarded.</summary>
    public static List<ulong[]> ReadableRegions()
    {
        var found = new List<ulong[]>();
        MEMORY_BASIC_INFORMATION mbi;
        ulong address = 0;
        while (address < 0x7FFFFFFF0000UL)
        {
            if (VirtualQueryEx(_handle, new IntPtr((long)address), out mbi, new IntPtr(Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION)))) == IntPtr.Zero)
                break;

            ulong baseAddress = (ulong)mbi.BaseAddress.ToInt64();
            ulong size = (ulong)mbi.RegionSize.ToUInt64();
            uint protect = mbi.Protect & 0xFF;
            bool readable = protect == 0x02 || protect == 0x04 || protect == 0x08
                         || protect == 0x20 || protect == 0x40 || protect == 0x80;

            if (mbi.State == MEM_COMMIT && (mbi.Protect & PAGE_GUARD) == 0 && readable)
                found.Add(new ulong[] { baseAddress, size, protect });

            if (size == 0) break;
            address = baseAddress + size;
        }
        return found;
    }

    /// <summary>Every address holding the ASCII bytes, scanning 4 MB at a time.</summary>
    public static List<ulong> FindAscii(byte[] needle)
    {
        var hits = new List<ulong>();
        const int chunk = 4 * 1024 * 1024;

        foreach (var region in ReadableRegions())
        {
            ulong start = region[0];
            ulong size = region[1];
            if (size > 512UL * 1024 * 1024) continue;

            for (ulong offset = 0; offset < size; offset += chunk)
            {
                int want = (int)Math.Min((ulong)chunk, size - offset);
                byte[] data = Read(start + offset, want);
                if (data == null) continue;

                int i = IndexOf(data, needle, 0);
                while (i >= 0)
                {
                    hits.Add(start + offset + (ulong)i);
                    i = IndexOf(data, needle, i + 1);
                }
                if (hits.Count > 20000) return hits;
            }
        }
        return hits;
    }

    static int IndexOf(byte[] haystack, byte[] needle, int from)
    {
        int last = haystack.Length - needle.Length;
        for (int i = from; i <= last; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }

    public static void Close()
    {
        if (_handle != IntPtr.Zero) { CloseHandle(_handle); _handle = IntPtr.Zero; }
    }
}
'@
}

# ------------------------------------------------------------------ helpers

function Get-RobloxPid {
    $process = Get-Process -Name RobloxPlayerBeta -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if (-not $process) { throw "Roblox is not running — start the client first" }
    return [uint32] $process.Id
}

function Open-Client {
    # $pid is a read-only automatic variable in PowerShell; naming this one
    # $pid silently rewrites the session's own id instead.
    $clientPid = Get-RobloxPid
    $problem = [ZoxMemory]::Open($clientPid, 'RobloxPlayerBeta.exe')
    if ($problem) { throw $problem }
    Write-Host ("attached to pid {0}, module base 0x{1:X}" -f $clientPid, [ZoxMemory]::Base)
}

function Read-UInt64([ulong] $address) {
    $bytes = [ZoxMemory]::Read($address, 8)
    if ($null -eq $bytes) { return $null }
    return [BitConverter]::ToUInt64($bytes, 0)
}

# ------------------------------------------------------------- name extraction

function Get-NamesFromMemory([string] $seedName) {
    $needle = [Text.Encoding]::ASCII.GetBytes($seedName)
    $hits = [ZoxMemory]::FindAscii($needle)
    Write-Host ("seed '{0}': {1} hit(s)" -f $seedName, $hits.Count)

    if ($hits.Count -eq 0) {
        throw "no '$seedName' in memory — the client is a different build, pick a name that exists (try -Seed with one of your flags)"
    }

    # The names live in one packed block, each NUL-terminated and padded to
    # 8 bytes. Walk a window either side of the seed and keep every
    # NUL-terminated identifier in it.
    $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $window = 8 * 1024 * 1024
    $step = 65536
    $anchors = [System.Collections.Generic.List[double]]::new()

    foreach ($hit in $hits) {
        # One walk per cluster of hits: the pool has copies, and re-reading the
        # same 16 MB per copy is the whole cost of this mode.
        $near = $false
        foreach ($seen in $anchors) {
            if ([Math]::Abs($seen - [double] $hit) -lt 4 * 1024 * 1024) { $near = $true; break }
        }
        if ($near) { continue }
        $anchors.Add([double] $hit)

        $from = [Math]::Max(0, [double] $hit - $window)
        $to = [double] $hit + $window

        for ($cursor = [ulong] $from; [double] $cursor -lt $to; $cursor += $step) {
            $chunk = [ZoxMemory]::Read($cursor, $step)
            if ($null -eq $chunk) { continue }

            $text = [Text.Encoding]::ASCII.GetString($chunk)
            foreach ($piece in $text.Split([char] 0)) {
                if ($piece -match '^[A-Za-z][A-Za-z0-9_]{2,63}$') {
                    [void] $names.Add($piece)
                }
            }
        }
    }

    return $names
}

# ------------------------------------------------------------------ verifying

function Get-ValueClass([byte[]] $bytes) {
    if ($null -eq $bytes) { return 'unreadable' }

    $u64 = [BitConverter]::ToUInt64($bytes, 0)
    $u32 = [BitConverter]::ToUInt32($bytes, 0)

    # A pointer into readable memory that starts with printable text is how a
    # string flag is stored: the value is the address of the string.
    if ($u64 -gt 0x10000 -and $u64 -lt 0x7FFFFFFFFFFF) {
        $head = [ZoxMemory]::Read($u64, 16)
        if ($null -ne $head -and $head[0] -ge 0x20 -and $head[0] -lt 0x7F) {
            return 'string'
        }
    }

    if ($u32 -le 1) { return 'bool' }
    if ($u32 -lt 1000000) { return 'int' }

    $double = [BitConverter]::ToDouble($bytes, 0)
    if (-not [double]::IsNaN($double) -and -not [double]::IsInfinity($double) `
        -and [Math]::Abs($double) -lt 1e12 -and $double -ne 0) {
        return 'number'
    }

    return 'unknown'
}

# ---------------------------------------------------------------------- main

Open-Client
try {
    if ($Names) {
        $list = Get-NamesFromMemory $(if ($Seed) { $Seed } else { 'FFlagDebugSkyGray' })
        if ($list.Count -eq 0) { throw "found the seed but no flag-like names around it" }

        $sorted = @($list | Sort-Object)
        $target = if ($Out) { $Out } else { Join-Path $repoRoot 'names.json' }
        $document = [ordered]@{
            metadata = [ordered]@{
                client_version = ''
                dumped_at      = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
                count          = $sorted.Count
                source         = 'memory'
            }
            names = $sorted
        }
        [System.IO.File]::WriteAllText(
            $target,
            (($document | ConvertTo-Json -Depth 4) + "`n"),
            [System.Text.UTF8Encoding]::new($false))

        Write-Host ""
        Write-Host "wrote $target"
        Write-Host "  names : $($sorted.Count)"
        Write-Host "  first : $($sorted[0])"
        return
    }

    # ------------------------------------------------------------- verify
    if (-not (Test-Path -LiteralPath $Table)) { throw "no table at $Table" }

    $document = Get-Content -LiteralPath $Table -Raw | ConvertFrom-Json -AsHashtable
    $offsets = $document['offsets']
    if (-not $offsets) { throw "$Table has no 'offsets' object" }

    $base = [ZoxMemory]::Base
    $kept = [ordered]@{}
    $classes = @{}
    $dropped = 0

    foreach ($name in ($offsets.Keys | Sort-Object)) {
        $hex = ([string] $offsets[$name]) -replace '^0x', ''
        $offset = [Convert]::ToUInt64($hex, 16)
        $address = $base + $offset

        # Whatever the table claims, the address has to be inside the module to
        # be a module-relative offset at all.
        if ($offset -ge 0x10000000) { $dropped++; continue }

        $bytes = [ZoxMemory]::Read($address, 16)
        $class = Get-ValueClass $bytes
        $classes[$class] = ($classes[$class] ?? 0) + 1

        if ($class -eq 'unreadable') { $dropped++; continue }
        if ($class -eq 'unknown' -and -not $KeepUnknown) { $dropped++; continue }

        $kept[$name] = '0x{0:x}' -f $offset
    }

    Write-Host ""
    Write-Host "verified against pid $([ZoxMemory]::Pid) (base 0x$('{0:x}' -f $base))"
    foreach ($class in ($classes.Keys | Sort-Object)) {
        Write-Host ("  {0,-11} {1}" -f $class, $classes[$class])
    }
    Write-Host ("  kept {0} of {1}, dropped {2}" -f $kept.Count, $offsets.Count, $dropped)

    if ($kept.Count -eq 0) {
        throw "nothing verified — this table is for a different build"
    }

    $ratio = $kept.Count / $offsets.Count
    if ($ratio -lt 0.5) {
        Write-Warning ("only {0:P0} of the table verified: treat it as a different build" -f $ratio)
    }

    $outPath = if ($Out) { $Out } else { Join-Path $repoRoot 'FFlags.verified.json' }
    $verified = [ordered]@{
        metadata = [ordered]@{
            client_version = [string] $document['metadata']['client_version']
            dumped_at      = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
            count          = $kept.Count
            source         = "$([string] $document['metadata']['source']) + live verification"
        }
        offsets = $kept
    }
    [System.IO.File]::WriteAllText(
        $outPath,
        (($verified | ConvertTo-Json -Depth 5) + "`n"),
        [System.Text.UTF8Encoding]::new($false))

    Write-Host ""
    Write-Host "wrote $outPath"
    Write-Host "publish it with: pwsh scripts/publish.ps1 -Table .\FFlags.verified.json"
}
finally {
    [ZoxMemory]::Close()
}
