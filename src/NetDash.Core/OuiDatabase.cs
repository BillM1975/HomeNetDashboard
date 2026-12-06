namespace NetDash.Core;

/// <summary>
/// Maps the first 3 bytes of a MAC (the OUI) to the manufacturer, using the
/// IEEE MA-L registry. Downloaded once and cached under %LOCALAPPDATA%.
/// </summary>
public sealed class OuiDatabase
{
    public const string SourceUrl = "https://standards-oui.ieee.org/oui/oui.csv";

    private readonly Dictionary<string, string> _vendors;
    private OuiDatabase(Dictionary<string, string> vendors) => _vendors = vendors;

    public int Count => _vendors.Count;
    public static string? LastError { get; private set; }
    public static OuiDatabase Empty { get; } = new(new());

    public string? Lookup(string mac)
    {
        var key = mac.Replace(":", "")[..6].ToUpperInvariant();
        return _vendors.GetValueOrDefault(key);
    }

    /// <summary>
    /// Uses %LOCALAPPDATA%\HomeNetDashboard\oui.csv if present (lets users update it),
    /// otherwise the copy bundled into the app at build time (src\NetDash.Core\Data\oui.csv).
    /// IEEE's site blocks scripted downloads, so the app never fetches it at runtime.
    /// </summary>
    public static Task<OuiDatabase> LoadAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            var overridePath = Path.Combine(AppPaths.DataDir, "oui.csv");
            if (File.Exists(overridePath))
                return new OuiDatabase(Parse(File.ReadLines(overridePath)));

            using var stream = typeof(OuiDatabase).Assembly.GetManifestResourceStream("NetDash.Core.oui.csv");
            if (stream is null) { LastError = "vendor list not bundled (see README)"; return Empty; }
            using var reader = new StreamReader(stream);
            return new OuiDatabase(Parse(ReadLines(reader)));
        }
        catch (Exception ex) { LastError = ex.Message; return Empty; }
    }, ct);

    private static IEnumerable<string> ReadLines(StreamReader r)
    {
        while (r.ReadLine() is { } line) yield return line;
    }

    // Columns: Registry,Assignment,Organization Name,Organization Address (names may be quoted)
    private static Dictionary<string, string> Parse(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, string>(40_000);
        foreach (var line in lines.Skip(1))
        {
            var fields = SplitCsv(line);
            if (fields.Count < 3 || fields[1].Length != 6) continue;
            map[fields[1].ToUpperInvariant()] = Tidy(fields[2]);
        }
        return map;
    }

    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }

    // "Sony Interactive Entertainment Inc." -> "Sony Interactive Entertainment"
    private static string Tidy(string name)
    {
        name = name.Trim();
        foreach (var suffix in new[] { ", Inc.", " Inc.", " Inc", ",Inc.", " Co., Ltd.", " Co.,Ltd.", " Co.,Ltd",
                                       " Corporation", " Corp.", " LLC", " Ltd.", " Ltd", " GmbH", " Limited" })
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name[..^suffix.Length].TrimEnd(',', ' ');
        return name;
    }
}
