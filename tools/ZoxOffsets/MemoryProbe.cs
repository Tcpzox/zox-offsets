using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ZoxOffsets;

/// <summary>
/// The live half of the pipeline. The flag registry is not written to disk in
/// plaintext (see <c>probe</c>: 12 literals, 0 pointers in the 139 MB client), so
/// the only place the names and their addresses exist together is process memory
/// while a game is loaded.
///
/// This is a DIAGNOSTIC, not a producer yet: it finds the names, finds what points
/// at them, and votes on the entry layout — the same vote <c>probe</c> runs on the
/// file — scoring each candidate against a known dump. Once one layout wins on
/// nearly every name (and matches the known dump exactly), that layout becomes
/// <c>scan</c> and the pipeline can produce its own numbers.
/// </summary>
internal static class MemoryProbe
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageGuard = 0x100;

    private const int ChunkSize = 8 * 1024 * 1024;
    private const int Overlap = 512;          // a name may straddle a chunk edge

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address,
        byte[] buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address,
        out MemoryBasicInformation info, IntPtr length);

    [DllImport("kernel32")]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    public static int Run(string processName, string? knownPath, string? savePath = null)
    {
        var processes = Process.GetProcessesByName(processName);
        if (processes.Length == 0)
        {
            Console.Error.WriteLine(
                $"error: {processName}.exe is not running — open Roblox, join any game, " +
                "wait until your character is in the world, then run this again");
            return 1;
        }

        using var process = processes[0];
        Console.WriteLine($"{processName} pid {process.Id}");

        ulong moduleSize;
        try
        {
            using var module = process.MainModule!;
            moduleSize = (ulong)module.ModuleMemorySize;
            Console.WriteLine($"module base 0x{module.BaseAddress.ToInt64():x}, " +
                              $"size 0x{moduleSize:x}");
        }
        catch (Win32Exception)
        {
            moduleSize = 0;
        }

        IntPtr handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, process.Id);
        if (handle == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            Console.Error.WriteLine(error == 5
                ? "error: access denied reading the client — run this from an elevated " +
                  "terminal (the client refuses an unelevated handle)"
                : $"error: OpenProcess failed (win32 {error})");
            return 1;
        }

        try
        {
            var regions = ReadableRegions(handle);
            Console.WriteLine($"readable regions: {regions.Count} " +
                              $"({regions.Sum(r => (double)r.Size) / (1024 * 1024):F0} MB)");

            var names = FindNames(handle, regions);
            Console.WriteLine($"flag-like names in memory: {names.Count}");
            if (names.Count == 0)
            {
                Console.WriteLine("  (no names — is a game actually loaded, not just the menu?)");
                return 0;
            }

            var known = knownPath is null ? null : Program.LoadKnownTable(knownPath);
            if (known is not null)
            {
                Console.WriteLine($"known dump: {known.Count} entries");

                // Is the name block the flag registry at all? If most of these are
                // names the dump also has, the extraction is right and only the
                // entry layout is unknown; if almost none match, we are reading
                // some other string table (Lua source, logs, ad payloads).
                int matched = names.Values.Count(n => Program.TryKnown(known, n, out _));
                Console.WriteLine($"names the dump also has: {matched} of {names.Count}");
            }

            if (savePath is not null)
            {
                var payload = new
                {
                    build = process.MainModule?.FileName is { } file
                        ? System.Text.RegularExpressions.Regex.Match(file, "version-[0-9a-f]+").Value
                        : "",
                    pid = process.Id,
                    names = names.ToDictionary(p => p.Value,
                        p => "0x" + p.Key.ToString("x"), StringComparer.Ordinal),
                };
                File.WriteAllText(savePath,
                    System.Text.Json.JsonSerializer.Serialize(payload,
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"saved {names.Count} names to {savePath}");
            }

            // Restrict the vote to names the known dump can confirm: if the layout
            // is right, those light up together and match exactly. If nothing
            // matches, the strings we found are not the registry, full stop.
            HashSet<string>? confirmable = known is null
                ? null
                : new HashSet<string>(names.Values.Where(n => Program.TryKnown(known, n, out _)),
                    StringComparer.Ordinal);

            var votes = VoteOnLayout(handle, regions, names, moduleSize, confirmable);
            Report(votes, known);
            return 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ------------------------------------------------------------- regions

    private sealed record Region(ulong Base, ulong Size);

    private static List<Region> ReadableRegions(IntPtr handle)
    {
        var regions = new List<Region>();
        ulong at = 0x10000;
        const ulong limit = 0x0000_7FFF_FFFF_FFFF;

        while (at < limit)
        {
            if (VirtualQueryEx(handle, (IntPtr)(long)at, out var info,
                    (IntPtr)Marshal.SizeOf<MemoryBasicInformation>()) == IntPtr.Zero)
                break;

            ulong size = (ulong)info.RegionSize.ToInt64();
            if (size == 0)
                break;

            // PAGE_READONLY 0x02, READWRITE 0x04, WRITECOPY 0x08,
            // EXECUTE_READ 0x20, EXECUTE_READWRITE 0x40, EXECUTE_WRITECOPY 0x80.
            const uint readableBits = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80;

            bool readable = info.State == MemCommit &&
                            (info.Protect & PageNoAccess) == 0 &&
                            (info.Protect & PageGuard) == 0 &&
                            (info.Protect & readableBits) != 0;

            if (readable)
                regions.Add(new Region((ulong)info.BaseAddress.ToInt64(), size));

            at += size;
        }

        return regions;
    }

    /// <summary>Every committed readable byte, handed over in chunks that keep a
    /// straddling string intact (a fixed overlap, then de-duplicated by address).</summary>
    private static void Scan(IntPtr handle, List<Region> regions,
        Action<byte[], int, ulong> visit)
    {
        var buffer = new byte[ChunkSize];

        foreach (var region in regions)
        {
            ulong offset = 0;
            while (offset < region.Size)
            {
                int want = (int)Math.Min((ulong)ChunkSize, region.Size - offset);
                if (!ReadProcessMemory(handle, (IntPtr)(long)(region.Base + offset),
                        buffer, (IntPtr)want, out IntPtr read) || read.ToInt64() <= 0)
                    break;

                int got = (int)read.ToInt64();
                visit(buffer, got, region.Base + offset);

                if (got < want)
                    break;

                if (region.Size - offset <= (ulong)ChunkSize)
                    break;

                // Step back so a string crossing the edge is seen whole.
                offset += (ulong)(got - Overlap);
            }
        }
    }

    // --------------------------------------------------------------- names

    private static Dictionary<ulong, string> FindNames(IntPtr handle, List<Region> regions)
    {
        var found = new Dictionary<ulong, string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        Scan(handle, regions, (buffer, length, baseAddress) =>
        {
            int i = 0;
            while (i < length)
            {
                byte b = buffer[i];
                if (!((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z')))
                {
                    i++;
                    continue;
                }

                int start = i;
                while (i < length && IsIdentifierByte(buffer[i]))
                    i++;

                int nameLength = i - start;
                if (nameLength is >= 8 and <= 96 &&
                    i < length && buffer[i] == 0 &&
                    HasFlagPrefix(buffer, start, nameLength))
                {
                    string name = Encoding.ASCII.GetString(buffer, start, nameLength);
                    if (seen.Add(name))
                        found[baseAddress + (ulong)start] = name;
                }

                if (i == start)
                    i++;
            }
        });

        return found;
    }

    private static bool IsIdentifierByte(byte b) =>
        (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9') || b == '_';

    private static readonly string[] FlagPrefixes =
    [
        "FFlag", "DFFlag", "SFloat", "DFloat", "FInt", "DFInt",
        "FString", "DString", "FLog", "DLog", "SInt",
    ];

    private static bool HasFlagPrefix(byte[] data, int start, int length)
    {
        foreach (string prefix in FlagPrefixes)
        {
            if (length <= prefix.Length)
                continue;

            bool match = true;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (data[start + i] != prefix[i])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return true;
        }

        return false;
    }

    // --------------------------------------------------------------- vote

    private sealed class Vote
    {
        public required int Delta { get; init; }
        public required int Width { get; init; }
        public Dictionary<string, ulong> Values { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// For each pointer to a name, read the 4/8 bytes at a fixed distance after it
    /// and keep the ones that look like a module RVA. The winning distance is the
    /// entry layout: <c>{ const char* name; uintptr_t offset; }</c> and friends.
    /// </summary>
    private static List<Vote> VoteOnLayout(IntPtr handle, List<Region> regions,
        Dictionary<ulong, string> names, ulong moduleSize, HashSet<string>? only)
    {
        var votes = new Dictionary<(int, int), Vote>();
        foreach (int width in new[] { 4, 8 })
            for (int delta = 4; delta <= 96; delta += 4)
                votes[(delta, width)] = new Vote { Delta = delta, Width = width };

        Scan(handle, regions, (buffer, length, baseAddress) =>
        {
            for (int i = 0; i + 8 <= length; i += 8)
            {
                ulong pointedAt = BitConverter.ToUInt64(buffer, i);
                if (!names.TryGetValue(pointedAt, out string? name))
                    continue;
                if (only is not null && !only.Contains(name))
                    continue;

                foreach (var (key, vote) in votes)
                {
                    int at = i + key.Item1;
                    if (at + key.Item2 > length)
                        continue;

                    ulong value = key.Item2 == 4
                        ? BitConverter.ToUInt32(buffer, at)
                        : BitConverter.ToUInt64(buffer, at);

                    if (value == 0 || value >= moduleSize)
                        continue;

                    vote.Values.TryAdd(name, value);
                }
            }
        });

        return votes.Values.ToList();
    }

    private static void Report(List<Vote> votes, Dictionary<string, ulong>? known)
    {
        var ranked = votes.OrderByDescending(v => v.Values.Count).Take(12).ToList();

        Console.WriteLine();
        Console.WriteLine("entry-layout votes (flag names whose value is inside the module):");
        foreach (var vote in ranked)
        {
            Console.WriteLine($"  +{vote.Delta,-3} {(vote.Width == 4 ? "u32" : "u64")} " +
                              $"coverage {vote.Values.Count,6} names");
        }

        if (known is null || ranked.Count == 0)
            return;

        Console.WriteLine();
        Console.WriteLine("scored against the known dump:");
        foreach (var vote in ranked.Take(6))
        {
            int exact = 0;
            int compared = 0;
            foreach (var (name, value) in vote.Values)
            {
                if (!Program.TryKnown(known, name, out ulong expected))
                    continue;
                compared++;
                if (expected == value)
                    exact++;
            }

            double precision = compared == 0 ? 0 : (double)exact / compared;
            Console.WriteLine($"  +{vote.Delta,-3} {(vote.Width == 4 ? "u32" : "u64")} " +
                              $"exact {exact,6}/{compared,-6} ({precision:P1})");
        }
    }
}
