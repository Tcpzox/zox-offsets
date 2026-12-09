using System.Text;
using System.Text.Json;

namespace ZoxOffsets;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                zox-offsets — derive Roblox offset tables without a running client.

                  probe <client.exe> [--known <dump.json>]
                      Reconnaissance: find the FastFlag name block and vote on the
                      entry layout, scoring the result against a known dump.

                  deploy
                      Print the Windows build Roblox is serving right now — the
                      trigger the pipeline watches for.

                  verify <client.exe> [--table <FFlags.json>] [--min <percent>]
                      Score a table against the binary it claims to describe: every
                      address must land on a writable byte, and a boolean flag's
                      default has to be 0 or 1 there.

                  ingest --kind fflags|struct|all [--url <dump[,dump]>] [--out <dir>]
                         [--from-dump <dir>] [--build-version version-…] [--no-write]
                      Read any dump shape, validate it, and write the repository
                      layout Zox fetches (FFlags.json, struct/<build>.json,
                      latest.json). Nothing is written when validation fails.

                      --from-dump reads OUR OWN RbxDumperV2 output: <dir>/FFlags.json
                      for the flags and <dir>/Offsets.json for the struct table.
                """);
            return 0;
        }

        try
        {
            return args[0] switch
            {
                "probe" => Probe(args),
                "deploy" => Deploy(),
                "verify" => Verify(args),
                "ingest" => Ingest(args),
                _ => Fail($"unknown command '{args[0]}'"),
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return 1;
    }

    // --------------------------------------------------------------- probe

    private static int Probe(string[] args)
    {
        string? knownPath = Value(args, "--known");

        // The live half: memory, where the flag registry actually exists.
        if (args.Contains("--process"))
            return MemoryProbe.Run(Value(args, "--name") ?? "RobloxPlayerBeta", knownPath,
                Value(args, "--save"));

        string exe = args.Length > 1 ? args[1] : throw new ArgumentException("probe needs a client exe");

        var image = PeImage.Load(exe);
        Console.WriteLine($"{Path.GetFileName(exe)}: {image.Data.Length / (1024 * 1024)} MB, " +
                          $"image base 0x{image.ImageBase:X}, image size 0x{image.SizeOfImage:X}");
        foreach (var section in image.Sections)
            Console.WriteLine($"  {section}");

        // ---- 1. flag-name strings -------------------------------------
        var names = FindFlagNames(image, out var stats);
        Console.WriteLine();
        Console.WriteLine($"identifier runs with a flag prefix: {stats.Runs}");
        Console.WriteLine($"  NUL-terminated : {stats.NulTerminated}");
        Console.WriteLine($"  length-prefixed: {stats.LengthPrefixed}");
        Console.WriteLine($"  other          : {stats.Other}");
        Console.WriteLine($"  utf-16 runs    : {stats.Utf16}");
        Console.WriteLine($"flag-like names (unique): {names.Count}");

        foreach (var sample in stats.Samples)
            Console.WriteLine($"  sample: {sample}");

        // A name is one entry; several copies of the string are normal.
        var vaToName = new Dictionary<ulong, string>(names.Count);
        foreach (var (rva, name) in names)
            vaToName.TryAdd(image.ImageBase + rva, name);

        // ---- 2. pointers to them --------------------------------------
        var pointers = new List<(ulong At, string Name)>();
        var data = image.Data;
        for (int at = 0; at + 8 <= data.Length; at += 8)
        {
            ulong value = BitConverter.ToUInt64(data, at);
            if (value < image.ImageBase)
                continue;
            if (vaToName.TryGetValue(value, out string? name))
                pointers.Add(((ulong)at, name));
        }

        Console.WriteLine($"pointers to a flag name: {pointers.Count}");

        // ---- 3. vote on the entry layout ------------------------------
        var layouts = new List<LayoutVote>();
        foreach (int width in new[] { 4, 8 })
        {
            for (int delta = 4; delta <= 64; delta += 4)
            {
                foreach (bool writableOnly in new[] { false, true })
                {
                    var namesHit = new HashSet<string>(StringComparer.Ordinal);
                    var values = new Dictionary<string, ulong>(StringComparer.Ordinal);

                    foreach (var (at, name) in pointers)
                    {
                        ulong address = (ulong)at + (ulong)delta;
                        if (!TryRead(image, data, address, width, out ulong value))
                            continue;
                        if (value == 0 || value >= image.SizeOfImage)
                            continue;

                        var section = image.SectionOf(value);
                        if (section is null)
                            continue;
                        if (writableOnly && !section.IsWritable)
                            continue;

                        namesHit.Add(name);
                        values.TryAdd(name, value);
                    }

                    if (namesHit.Count == 0)
                        continue;

                    layouts.Add(new LayoutVote(delta, width, writableOnly,
                        namesHit.Count, values));
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine("entry-layout votes (unique flag names whose value lands inside the image):");
        foreach (var vote in layouts.OrderByDescending(v => v.Coverage).Take(12))
        {
            Console.WriteLine($"  +{vote.Delta,-3} {(vote.Width == 4 ? "u32" : "u64")} " +
                              $"{(vote.WritableOnly ? "writable" : "any     ")} " +
                              $"coverage {vote.Coverage,6} names");
        }

        if (layouts.Count == 0)
        {
            Console.WriteLine("  (none — the flag table is not a plain pointer+offset array)");
            return 0;
        }

        var best = layouts.OrderByDescending(v => v.Coverage).First();
        Console.WriteLine();
        Console.WriteLine($"best: +{best.Delta} {(best.Width == 4 ? "u32" : "u64")} " +
                          $"{(best.WritableOnly ? "writable" : "any")}, {best.Coverage} names");

        foreach (var entry in best.Values.Take(5))
        {
            var section = image.SectionOf(entry.Value);
            Console.WriteLine($"  {entry.Key,-48} 0x{entry.Value:x}  ({section?.Name})");
        }

        // ---- 4. score against a known dump ----------------------------
        if (knownPath is not null)
        {
            var known = LoadKnownTable(knownPath);
            Console.WriteLine();
            Console.WriteLine($"known dump: {known.Count} entries from {Path.GetFileName(knownPath)}");

            foreach (var vote in layouts.OrderByDescending(v => v.Coverage).Take(6))
            {
                int exact = 0, checkedNames = 0;
                foreach (var (name, value) in vote.Values)
                {
                    if (!TryKnown(known, name, out ulong expected))
                        continue;
                    checkedNames++;
                    if (expected == value)
                        exact++;
                }

                double precision = checkedNames == 0 ? 0 : (double)exact / checkedNames;
                Console.WriteLine($"  +{vote.Delta,-3} {(vote.Width == 4 ? "u32" : "u64")} " +
                                  $"{(vote.WritableOnly ? "writable" : "any     ")} " +
                                  $"exact {exact,6}/{checkedNames,-6} names " +
                                  $"({precision:P1} of those the dump also has)");
            }
        }

        return 0;
    }

    private sealed record LayoutVote(int Delta, int Width, bool WritableOnly,
        int Coverage, Dictionary<string, ulong> Values);

    // -------------------------------------------------------------- deploy

    private static int Deploy()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        string build = Deployment.LatestAsync(http).GetAwaiter().GetResult();
        Console.WriteLine($"latest Windows build: {build}");
        return 0;
    }

    // -------------------------------------------------------------- verify

    /// <summary>
    /// Scores a table against the binary it claims to describe. A flag's address
    /// must be a writable byte in the image, and a boolean flag's default is 0 or
    /// 1 there — so numbers copied from another build fail wholesale instead of
    /// silently half-working. This is the difference between a count and coverage:
    /// 15,000 addresses that exist in THIS client beat 30,000 from last week's.
    /// </summary>
    private static int Verify(string[] args)
    {
        string exe = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
            ? args[1]
            : throw new ArgumentException("verify needs a client exe");

        string tablePath = Value(args, "--table") ?? "FFlags.json";
        int minimum = int.TryParse(Value(args, "--min"), out int parsed) ? parsed : 0;

        var image = PeImage.Load(exe);
        var (parsedTable, stamp) = DumpReader.Parse(File.ReadAllText(tablePath));

        // Our own publications describe themselves; that is packaging, not a flag.
        var table = parsedTable
            .Where(e => !e.Key.StartsWith("metadata.", StringComparison.OrdinalIgnoreCase))
            .ToList();

        string build = System.Text.RegularExpressions.Regex
            .Match(exe, "version-[0-9a-f]+").Value;

        Console.WriteLine($"client: {Path.GetFileName(exe)}" +
                          (build.Length == 0 ? "" : $"  build {build}") +
                          $"  image 0x{image.SizeOfImage:x}");
        Console.WriteLine($"table : {Path.GetFileName(tablePath)}  {table.Count} entries" +
                          (stamp is null ? "" : $"  stamped {stamp}"));
        if (build.Length > 0 && stamp is not null &&
            !string.Equals(build, stamp, StringComparison.OrdinalIgnoreCase))
            Console.WriteLine($"  ! the table is for {stamp}, the binary is {build}");

        int boolean = 0, otherValue = 0, readOnly = 0, virtualTail = 0, unmapped = 0;
        var notWritable = new List<string>();
        var missing = new List<string>();

        foreach (var (name, rva) in table)
        {
            var section = image.SectionOf(rva);
            if (section is null)
            {
                unmapped++;
                if (missing.Count < 5)
                    missing.Add($"{name} 0x{rva:x}");
                continue;
            }

            int at = image.FileOffsetOf(rva);
            if (at < 0)
            {
                virtualTail++;
                continue;
            }

            if (!section.IsWritable || section.IsExecutable)
            {
                readOnly++;
                if (notWritable.Count < 5)
                    notWritable.Add($"{name} 0x{rva:x} ({section.Name})");
                continue;
            }

            byte value = image.Data[at];
            if (value is 0 or 1)
                boolean++;
            else
                otherValue++;
        }

        Console.WriteLine();
        Console.WriteLine($"  writable byte, value 0/1   {boolean,7}  " +
                          $"({Percent(boolean, table.Count):P1})");
        Console.WriteLine($"  writable byte, other value {otherValue,7}");
        Console.WriteLine($"  read-only section          {readOnly,7}   can never take effect");
        Console.WriteLine($"  section's virtual tail     {virtualTail,7}   no bytes on disk");
        Console.WriteLine($"  outside every section      {unmapped,7}");

        foreach (string sample in notWritable)
            Console.WriteLine($"    read-only: {sample}");
        foreach (string sample in missing)
            Console.WriteLine($"    unmapped : {sample}");

        double usable = Percent(boolean + otherValue, table.Count);
        Console.WriteLine();
        Console.WriteLine($"verdict: {usable:P1} of the table addresses a writable byte in this build");

        if (minimum > 0 && usable * 100 < minimum)
        {
            Console.Error.WriteLine($"error: below --min {minimum}% — this table is not for this build");
            return 2;
        }

        return 0;
    }

    private static double Percent(int part, int whole) =>
        whole == 0 ? 0 : (double)part / whole;

    // -------------------------------------------------------------- ingest

    /// <summary>
    /// The publication step. One dump (or several, merged) → the files Zox
    /// fetches, or nothing at all: a table that fails validation is not written,
    /// so the repository can never serve a table the app would refuse.
    /// </summary>
    private static int Ingest(string[] args)
    {
        string kind = Value(args, "--kind") ?? "fflags";
        string? url = Value(args, "--url");
        string? dumpDir = Value(args, "--from-dump");
        string? buildVersion = Value(args, "--build-version");
        string outDir = Value(args, "--out") ?? Directory.GetCurrentDirectory();
        bool write = !args.Contains("--no-write");

        if (kind is not ("fflags" or "struct" or "all"))
            return Fail("kind must be fflags, struct or all");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };

        // A scheduled run must be cheap and quiet: when the build users are being
        // served is already published, there is nothing to do and nothing to commit.
        if (args.Contains("--only-new"))
        {
            string live = Deployment.LatestAsync(http).GetAwaiter().GetResult();
            string published = PublishedVersion(outDir);
            if (string.Equals(live, published, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"already published for {live} — nothing to do");
                return 0;
            }
            Console.WriteLine($"published {published switch { "" => "(nothing)", _ => published }}, " +
                              $"live {live}");
        }
        // A local dump is preferred when asked for: it is our own number, not a
        // copy of a mirror. RbxDumperV2 writes <build>/FFlags.json + Offsets.json.
        if (dumpDir is not null)
        {
            if (!Directory.Exists(dumpDir))
                return Fail($"no such dump directory: {dumpDir}");
            string flags = Path.Combine(dumpDir, "FFlags.json");
            string structs = Path.Combine(dumpDir, "Offsets.json");
            if (!File.Exists(flags) || !File.Exists(structs))
                return Fail($"{dumpDir} needs FFlags.json and Offsets.json from the dumper");
        }

        // `--url` may name two dumps separated by ';' (flags first, struct second);
        // with none named, each kind reads the build Roblox is serving.
        string[] urls = url?.Split(';', StringSplitOptions.TrimEntries) ?? [];
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        var tables = new List<OffsetTable>();
        bool failed = false;

        foreach (string single in kind == "all" ? new[] { "fflags", "struct" } : new[] { kind })
        {
            string? source = url;
            if (dumpDir is not null)
                source = Path.Combine(dumpDir,
                    single == "fflags" ? "FFlags.json" : "Offsets.json");
            else if (kind == "all")
            {
                string? named = urls.ElementAtOrDefault(single == "fflags" ? 0 : 1);
                source = string.IsNullOrWhiteSpace(named) ? null : named;
            }

            var result = IngestOne(http, single, source, buildVersion);
            if (result.Unavailable is not null)
            {
                // Upstream has no dump for this build yet. Not an error: the next
                // scheduled run will find it. Exit 3 so a workflow can tell this
                // apart from a real failure.
                Console.WriteLine($"upstream not ready for {single} — {result.Unavailable}");
                return 3;
            }

            if (result.Problems.Count > 0)
            {
                failed = true;
                Console.WriteLine($"refusing to publish {single}:");
                foreach (string problem in result.Problems)
                    Console.WriteLine($"  - {problem}");
                continue;
            }

            Console.WriteLine($"{single}: {result.Table.Offsets.Count} entries for " +
                              $"{result.Table.ClientVersion}");
            tables.Add(result.Table);
        }

        if (failed)
        {
            // Nothing is written when any table fails: a half-updated repository
            // is worse than an old one, because the app trusts what it fetches.
            Console.WriteLine("nothing written — validation failed");
            return 2;
        }

        if (write)
        {
            foreach (var table in tables)
            {
                foreach (var (path, hash) in Publisher.Write(outDir, table))
                {
                    written[path] = hash;
                    Console.WriteLine($"  wrote {path}  sha256 {hash[..16]}…");
                }
            }

            string version = tables[^1].ClientVersion;
            Publisher.WriteLatest(outDir, written, version);
            Console.WriteLine($"  wrote latest.json ({written.Count} file(s), {version})");
        }
        else
        {
            Console.WriteLine("validated only — nothing written (--no-write)");
        }

        return 0;
    }

    private sealed record IngestResult(OffsetTable Table, List<string> Problems,
        string? Unavailable = null);

    /// <summary>The build the repository currently serves, or "" when it has none.
    /// Read from latest.json, which only this tool writes.</summary>
    private static string PublishedVersion(string directory)
    {
        string path = Path.Combine(directory, "latest.json");
        if (!File.Exists(path))
            return "";

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("client_version", out var version)
                ? version.GetString() ?? ""
                : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static IngestResult IngestOne(HttpClient http, string kind, string? url,
        string? buildVersion)
    {
        var sources = new List<TableSource>();
        var offsets = new Dictionary<string, ulong>(StringComparer.Ordinal);
        string? dumpVersion = null;

        string? target = url;
        if (target is null)
        {
            // No dump named: use the build Roblox is serving, so a scheduled run
            // always lands on a build that users can actually install.
            buildVersion ??= Deployment.LatestAsync(http).GetAwaiter().GetResult();
            // .json, not .hpp: the JSON carries the build stamp and the namespace
            // structure that both tables need. getvexor replaced imtheo as the
            // bootstrap mirror on 2026-12-09; a dump from our own dumper is
            // preferred whenever one exists for the build (see scripts/auto.ps1).
            target = kind == "struct"
                ? $"https://getvexor.fyi/{buildVersion}/offsets.json"
                : $"https://getvexor.fyi/{buildVersion}/fflags.json";
            Console.WriteLine($"no dump given — reading {target}");
        }

        foreach (string source in target.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string text;
            try
            {
                text = DumpReader.ReadAsync(source, http).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (StatusCode(ex) == System.Net.HttpStatusCode.NotFound)
            {
                return new IngestResult(EmptyTable(kind, buildVersion ?? ""), [],
                    $"{source}: HTTP 404");
            }
            catch (Exception ex)
            {
                return new IngestResult(EmptyTable(kind, buildVersion ?? ""),
                    [$"{source}: {ex.Message}"]);
            }

            var (map, version) = DumpReader.Parse(text);
            dumpVersion ??= version;

            int added = 0;
            int overlapping = 0;
            foreach (var (name, value) in map)
            {
                if (offsets.TryAdd(name, value))
                    added++;
                else
                    overlapping++;
            }

            sources.Add(new TableSource(HostOf(source), source, map.Count, overlapping, kind));
            Console.WriteLine($"  {HostOf(source)}: {map.Count} entries, {added} new, " +
                              $"{overlapping} already present" +
                              (version is null ? "" : $", stamped {version}"));
        }

        if (buildVersion is not null && dumpVersion is not null &&
            !string.Equals(buildVersion, dumpVersion, StringComparison.OrdinalIgnoreCase))
        {
            return new IngestResult(EmptyTable(kind, buildVersion),
            [
                $"the dump is for {dumpVersion} but {buildVersion} was requested — " +
                "relabelling is never allowed",
            ]);
        }

        var table = new OffsetTable
        {
            ClientVersion = buildVersion ?? dumpVersion ?? "",
            Kind = kind,
            Offsets = offsets,
            Sources = sources,
        };

        return new IngestResult(table, TableValidation.Check(table));
    }

    private static OffsetTable EmptyTable(string kind, string version) => new()
    {
        ClientVersion = version,
        Kind = kind,
        Offsets = new Dictionary<string, ulong>(),
        Sources = [],
    };

    private static System.Net.HttpStatusCode? StatusCode(Exception ex) =>
        ex is HttpRequestException { StatusCode: { } code } ? code : null;

    private static string HostOf(string where)
    {
        try
        {
            return where.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? new Uri(where).Host
                : Path.GetFileName(where);
        }
        catch (UriFormatException)
        {
            return where;
        }
    }

    private static bool TryRead(PeImage image, byte[] data, ulong address, int width,
        out ulong value)
    {
        value = 0;
        if (address + (ulong)width > (ulong)data.Length)
            return false;

        int at = (int)address;
        value = width == 4 ? BitConverter.ToUInt32(data, at) : BitConverter.ToUInt64(data, at);
        return true;
    }

    // ------------------------------------------------------------- helpers

    /// <summary>
    /// Every NUL-terminated identifier with an FFlag-family prefix, as
    /// (RVA, name). Read from the sections that are not code: the names live in
    /// the read-only data next to everything else the engine keeps as text.
    /// </summary>
    private sealed class NameStats
    {
        public int Runs, NulTerminated, LengthPrefixed, Other, Utf16;
        public List<string> Samples { get; } = [];
    }

    private static List<(ulong Rva, string Name)> FindFlagNames(PeImage image, out NameStats stats)
    {
        var found = new List<(ulong, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        byte[] data = image.Data;
        stats = new NameStats();

        // EVERY section, code included: the client keeps most literals inside
        // .text, so "only look at .rdata" finds almost none of them.
        foreach (var section in image.Sections)
        {
            int start = (int)section.RawPointer;
            int end = Math.Min(data.Length, start + (int)section.RawSize);
            if (start < 0 || start >= end)
                continue;

            int i = start;
            while (i < end)
            {
                byte b = data[i];
                bool startsName = (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z');
                if (!startsName)
                {
                    i++;
                    continue;
                }

                int nameStart = i;
                while (i < end && IsIdentifierByte(data[i]))
                    i++;

                int length = i - nameStart;
                if (length >= 8 && length <= 96 && LooksLikeFlagName(data, nameStart, length))
                {
                    stats.Runs++;

                    bool nul = i < end && data[i] == 0;
                    bool lengthPrefixed = nameStart > start &&
                        (data[nameStart - 1] == length ||
                         (nameStart > start + 1 && data[nameStart - 2] == length));

                    if (nul)
                        stats.NulTerminated++;
                    else if (lengthPrefixed)
                        stats.LengthPrefixed++;
                    else
                        stats.Other++;

                    if (stats.Samples.Count < 6)
                    {
                        int from = Math.Max(start, nameStart - 6);
                        int to = Math.Min(end, i + 6);
                        stats.Samples.Add($"0x{section.VirtualAddress + (ulong)(nameStart - (int)section.RawPointer):x} " +
                            $"[{section.Name}] " + Hex(data, from, to - from) + "  \"" +
                            Encoding.ASCII.GetString(data, nameStart, length) + "\"");
                    }

                    if ((nul || lengthPrefixed) &&
                        seen.Add(Encoding.ASCII.GetString(data, nameStart, length)))
                    {
                        ulong rva = section.VirtualAddress +
                                    (ulong)(nameStart - (int)section.RawPointer);
                        found.Add((rva, Encoding.ASCII.GetString(data, nameStart, length)));
                    }
                }

                if (i == nameStart)
                    i++;
            }
        }

        return found;
    }

    private static string Hex(byte[] data, int from, int count)
    {
        var text = new StringBuilder(count * 3);
        for (int i = 0; i < count; i++)
        {
            byte b = data[from + i];
            text.Append(b.ToString("x2")).Append(' ');
        }
        return text.ToString().TrimEnd();
    }

    private static bool IsIdentifierByte(byte b) =>
        (b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9') || b == '_';

    private static readonly string[] FlagPrefixes =
    [
        "FFlag", "DFFlag", "SFloat", "DFloat", "FInt", "DFInt",
        "FString", "DString", "FLog", "DLog", "SInt",
    ];

    private static bool LooksLikeFlagName(byte[] data, int start, int length)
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

    private static string? Value(string[] args, string name)
    {
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    /// <summary>
    /// A community dump as name → offset, from any of the shapes in use: a root
    /// map, {"FFlags": …}, {"offsets": …}, with hex strings or decimal numbers.
    /// </summary>
    internal static Dictionary<string, ulong> LoadKnownTable(string path)
    {
        var table = new Dictionary<string, ulong>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Collect(document.RootElement, table, depth: 0);
        return table;
    }

    private static void Collect(JsonElement node, Dictionary<string, ulong> into, int depth)
    {
        if (depth > 3)
            return;

        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        Collect(property.Value, into, depth + 1);
                        continue;
                    }
                    if (TryOffset(property.Value, out ulong value))
                        into.TryAdd(property.Name, value);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    Collect(item, into, depth + 1);
                break;
        }
    }

    private static bool TryOffset(JsonElement element, out ulong value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetUInt64(out value);

        if (element.ValueKind != JsonValueKind.String)
            return false;

        string text = (element.GetString() ?? "").Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];

        return ulong.TryParse(text, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    internal static bool TryKnown(Dictionary<string, ulong> known, string name, out ulong value)
    {
        if (known.TryGetValue(name, out value))
            return true;

        // Community dumps store most entries as the prefix-stripped alias, and
        // the app resolves those by re-prefixing, so compare that shape too.
        foreach (string prefix in FlagPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) &&
                name.Length > prefix.Length &&
                known.TryGetValue(name[prefix.Length..], out value))
                return true;
        }

        return false;
    }
}
