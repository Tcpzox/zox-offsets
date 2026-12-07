using System.Text.Json;

namespace ZoxOffsets;

/// <summary>
/// Reads the dump shapes the community publishes and the one this repo writes,
/// without trusting any of them: a value that is not a plausible module RVA is
/// dropped rather than guessed, and the build stamp is only believed when the
/// dump actually states one.
/// </summary>
public static class DumpReader
{
    /// <summary>Engine blocks that look like flags in some dumps (NtRead's
    /// <c>FFlagOffsets</c>) and are not: importing them creates a flag called
    /// FFlagList pointing at an unrelated struct.</summary>
    private static readonly string[] SkipSubtrees =
        ["fflaglist", "valuegetset", "flagtovalue"];

    /// <summary>
    /// Object keys that are packaging, not a namespace: they must not prefix what
    /// is inside them, or every flag arrives as <c>FFlagOffsets.FFlags.FFlagX</c>
    /// and Zox never finds a single one of them. theo nests the real table two
    /// levels down (FFlagOffsets → FFlags), so both are packaging.
    /// </summary>
    private static readonly string[] Containers =
    [
        "fflagoffsets", "offsets", "fflags", "flags", "data", "values", "sections",
    ];

    private static readonly HashSet<string> MetadataNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "source", "updated", "count", "client_version", "dumped_at", "dumped at",
        "roblox version", "client version", "total offsets", "total",
        "robloxversion", "clientversion", "dumper version", "dumped with",
        "source code", "discord", "generator", "kind",
    };

    public static async Task<string> ReadAsync(string where, HttpClient http,
        CancellationToken ct = default)
    {
        if (where.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, where);
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (zox-offsets)");
            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        if (!File.Exists(where))
            throw new FileNotFoundException($"no such dump: {where}");

        return await File.ReadAllTextAsync(where, ct).ConfigureAwait(false);
    }

    public static (Dictionary<string, ulong> Offsets, string? Version) Parse(string text)
    {
        var offsets = new Dictionary<string, ulong>(StringComparer.Ordinal);

        if (text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('['))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                Collect(document.RootElement, offsets, [], 0);
                return (offsets, FindVersion(document.RootElement));
            }
            catch (JsonException)
            {
                // fall through to HPP
            }
        }

        ParseHpp(text, offsets);
        return (offsets, FindVersionInText(text));
    }

    /// <summary>
    /// Walks a dump, keeping the namespace path: theo's struct table nests
    /// <c>VisualEngine.ViewMatrix</c> as an object, and Zox asks for exactly that
    /// dotted name, so dropping the path silently produces a table of 394
    /// useless bare names like <c>ViewMatrix</c>.
    /// </summary>
    private static void Collect(JsonElement node, Dictionary<string, ulong> into,
        List<string> path, int depth)
    {
        if (depth > 4)
            return;

        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if (SkipSubtrees.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                        continue;

                    if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        if (Containers.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                            Collect(property.Value, into, path, depth + 1);
                        else
                            Collect(property.Value, into, [.. path, property.Name], depth + 1);
                        continue;
                    }

                    if (path.Count == 0 && MetadataNames.Contains(property.Name))
                        continue;
                    if (!IsIdentifier(property.Name))
                        continue;
                    if (!TryValue(property.Value, out ulong value))
                        continue;
                    if (value >= TableValidation.MaxRva)
                        continue;

                    string key = path.Count == 0
                        ? property.Name
                        : string.Join('.', path) + "." + property.Name;
                    into.TryAdd(key, value);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    Collect(item, into, path, depth + 1);
                break;
        }
    }

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsLetterOrDigit(c) || c == '_');

    private static bool TryValue(JsonElement element, out ulong value)
    {
        value = 0;

        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetUInt64(out value);

        if (element.ValueKind != JsonValueKind.String)
            return false;

        string text = (element.GetString() ?? "").Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];

        return text.Length <= 16 && ulong.TryParse(text,
            System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static void ParseHpp(string text, Dictionary<string, ulong> into)
    {
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            int equals = line.IndexOf('=');
            if (equals < 0 || !line.Contains("0x", StringComparison.Ordinal))
                continue;

            string left = line[..equals].Trim();
            string right = line[(equals + 1)..].Trim().TrimEnd(';', ',').Trim();
            if (!right.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                continue;

            int space = left.LastIndexOf(' ');
            string name = space >= 0 ? left[(space + 1)..] : left;
            if (!IsIdentifier(name))
                continue;

            if (ulong.TryParse(right[2..], System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out ulong value) &&
                value < TableValidation.MaxRva)
                into.TryAdd(name, value);
        }
    }

    private static string? FindVersion(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var property in root.EnumerateObject())
        {
            string name = property.Name.ToLowerInvariant();
            if (!name.Contains("version") || property.Value.ValueKind != JsonValueKind.String)
                continue;

            string? text = property.Value.GetString()?.Trim();
            if (text is not null && text.StartsWith("version-", StringComparison.OrdinalIgnoreCase))
                return text;
        }

        return null;
    }

    private static string? FindVersionInText(string text)
    {
        int at = text.IndexOf("version-", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return null;

        int end = at;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '-'))
            end++;

        string version = text[at..end];
        return version.Length > "version-".Length ? version : null;
    }
}

/// <summary>
/// Roblox's own deployment API: which Windows build is live right now. This is
/// the trigger for the whole pipeline — a new GUID is what "the game updated"
/// means, and it is public and needs no key.
/// </summary>
public static class Deployment
{
    public const string WindowsUrl =
        "https://clientsettingscdn.roblox.com/v2/client-version/WindowsPlayer/channel/LIVE";

    /// <summary>
    /// The build id (<c>version-…</c>) — NOT <c>version</c>, which in this
    /// response is the numbered client release (<c>0.749.0.7491426</c>) and is
    /// useless for matching a dump to a build.
    /// </summary>
    public static async Task<string> LatestAsync(HttpClient http, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(WindowsUrl, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

        string upload = document.RootElement.TryGetProperty("clientVersionUpload", out var u)
            ? u.GetString() ?? ""
            : "";

        if (!upload.StartsWith("version-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "the deployment API answered without a version-… build id");

        return upload;
    }
}
