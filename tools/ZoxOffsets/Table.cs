using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZoxOffsets;

/// <summary>Where a table's numbers came from, kept per publication so a wrong
/// entry can be traced to the dump that produced it.</summary>
public sealed record TableSource(string Name, string Url, int Entries, int Matched, string Kind);

/// <summary>
/// One published table: the numbers, the build they belong to, and where they
/// came from. Both tables Zox consumes use this shape:
///
///   { "metadata": { "client_version", "generated_at", "count", "kind",
///                   "generator", "sha256", "sources": [ … ] },
///     "offsets":  { "Name": "0x1a2b" } }
///
/// Values are QUOTED HEX with 0x, which is what Zox writes in its own cache and
/// reads as hex; a JSON number would be read as decimal and every offset would
/// be wrong by a factor of ten per digit.
/// </summary>
public sealed class OffsetTable
{
    public required string ClientVersion { get; init; }
    public required string Kind { get; init; }             // "fflags" | "struct"
    public required IReadOnlyDictionary<string, ulong> Offsets { get; init; }
    public required IReadOnlyList<TableSource> Sources { get; init; }
    public string GeneratedAt { get; init; } =
        DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    public string ToJson()
    {
        var offsets = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in Offsets)
            offsets[name] = "0x" + value.ToString("x");

        var document = new
        {
            metadata = new
            {
                client_version = ClientVersion,
                generated_at = GeneratedAt,
                // Zox reads freshness from these keys (OffsetParser.StampKeys),
                // so the merge can tell a fresh table from a stale one.
                dumped_at = GeneratedAt,
                count = Offsets.Count,
                kind = Kind,
                generator = $"{Generator.Name} {Generator.Version}",
                sources = Sources.Select(s => new
                {
                    name = s.Name,
                    url = s.Url,
                    entries = s.Entries,
                    matched = s.Matched,
                    kind = s.Kind,
                }),
            },
            offsets,
        };

        return JsonSerializer.Serialize(document,
            new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    public string Sha256 => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(ToJson()))).ToLowerInvariant();
}

public static class Generator
{
    public const string Name = "zox-offsets";
    public const string Version = "1.0.0";
}

public static class TableValidation
{
    /// <summary>The struct keys a session cannot start without — the same set
    /// <c>CheatOffsetTable.IsUsable</c> enforces in the app, minus the camera
    /// CFrame, which the app resolves per camera object at runtime.</summary>
    public static readonly string[] RequiredStructKeys =
    [
        "FakeDataModel.Pointer", "FakeDataModel.RealDataModel",
        "Instance.ChildrenStart", "Primitive.Position",
        "VisualEngine.ViewMatrix", "Workspace.CurrentCamera",
    ];

    /// <summary>An RVA past this is not a module-relative offset. The client is
    /// ~150 MB, so 256 MB leaves room without accepting an absolute address.</summary>
    public const ulong MaxRva = 0x1000_0000;

    public static List<string> Check(OffsetTable table)
    {
        var problems = new List<string>();

        if (table.Offsets.Count == 0)
            problems.Add("no offsets at all");

        if (!table.ClientVersion.StartsWith("version-", StringComparison.OrdinalIgnoreCase))
            problems.Add($"client_version '{table.ClientVersion}' is not a Roblox build id");

        if (table.Kind == "struct")
        {
            foreach (string key in RequiredStructKeys)
            {
                if (!table.Offsets.TryGetValue(key, out ulong value))
                    problems.Add($"struct key '{key}' is missing");
                else if (value == 0)
                    problems.Add($"struct key '{key}' is 0");
            }

            if (table.Offsets.Count < 16)
                problems.Add($"only {table.Offsets.Count} struct entries");
        }
        else if (table.Offsets.Count < 100)
        {
            // A partial FFlag table is legitimate, but this small is almost
            // always a truncated download or an error page that parsed.
            problems.Add($"only {table.Offsets.Count} flag entries");
        }

        int bad = 0;
        foreach (var (name, value) in table.Offsets)
        {
            if (value >= MaxRva)
                bad++;
            if (name.Length == 0 || name.Any(char.IsWhiteSpace))
                bad++;
        }
        if (bad > 0)
            problems.Add($"{bad} entries are not a usable name/RVA pair");

        return problems;
    }
}

/// <summary>
/// Writes the repository layout Zox reads. Every file is written atomically and
/// the publication carries the hashes of what it wrote, so a bad push is
/// visible without diffing 17,000 keys.
/// </summary>
public static class Publisher
{
    public static Dictionary<string, string> Write(string directory, OffsetTable table)
    {
        var written = new Dictionary<string, string>(StringComparer.Ordinal);

        if (table.Kind == "fflags")
        {
            // The path Zox already fetches (and the shape its parser expects).
            written["FFlags.json"] = WriteFile(
                Path.Combine(directory, "FFlags.json"), table.ToJson());
        }
        else
        {
            written[$"struct/{table.ClientVersion}.json"] = WriteFile(
                Path.Combine(directory, "struct", table.ClientVersion + ".json"),
                table.ToJson());
        }

        return written;
    }

    /// <summary>The one file a client can read to discover everything else.</summary>
    public static string WriteLatest(string directory,
        IReadOnlyDictionary<string, string> files, string clientVersion)
    {
        var latest = new
        {
            client_version = clientVersion,
            generated_at = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            generator = $"{Generator.Name} {Generator.Version}",
            files = files.OrderBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => new { path = f.Key, sha256 = f.Value }),
        };

        string json = JsonSerializer.Serialize(latest,
            new JsonSerializerOptions { WriteIndented = true }) + "\n";
        WriteFile(Path.Combine(directory, "latest.json"), json);
        return json;
    }

    private static string WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }
}
