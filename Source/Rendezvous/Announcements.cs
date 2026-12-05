namespace Rendezvous;

// Announcements the apps show in a scrolling banner. The server owner writes them in a plain text file beside the
// server; it is re-read whenever it changes, so editing it takes effect without a restart. An app asks with
// "ANNOUNCE <app> V=<version>" over TCP and gets "OK" (nothing to show) or "OK <text>[\t<text>...]".
//
//   [name]
//   show-to: all | refused | <version>[, <version>...] | below <version>
//   apps: all | android, windows, switch
//   text: One line of plain text.
public sealed class Announcements
{
    public const string Command = "ANNOUNCE";
    public static readonly string[] Apps = { "android", "windows", "switch" };

    sealed record Entry(string Name, string ShowTo, HashSet<string> Apps, string Text);

    readonly string? _path;
    readonly object _lock = new();
    DateTime _loadedStamp = DateTime.MinValue;
    List<Entry> _entries = new();

    Announcements(string? path) { _path = path; }

    public static Announcements None { get; } = new(null);

    // Creates a file holding only the explanation when it does not exist yet, so nothing is announced.
    public static Announcements FromFile(string path)
    {
        if (!File.Exists(path))
            File.WriteAllText(path,
                "# Announcements shown in a scrolling banner in the apps. Saved changes apply within about a minute;\n" +
                "# no restart is needed. Remove a block, or put # in front of its lines, to stop showing it.\n" +
                "#\n" +
                "# [name]                          any name, only for you\n" +
                "# show-to: all                    or: 1.0.0-beta.2, 1.0.0-beta.3   or: below 1.0.0-beta.3\n" +
                "#                                 or: refused (versions that accepted-versions.txt turns away)\n" +
                "# apps: all                       or any of: android, windows, switch\n" +
                "# text: One line of text, any length. Colour marks: {red}...{/} (also green, yellow, orange, blue,\n" +
                "#       white, or {#RRGGBB}); {/} returns to the normal colour.\n" +
                "#\n" +
                "# Example:\n" +
                "# [update]\n" +
                "# show-to: refused\n" +
                "# text: This version no longer connects. Please update from the releases page.\n");
        var announcements = new Announcements(path);
        announcements.Reload();
        return announcements;
    }

    public int Count { get { Reload(); lock (_lock) return _entries.Count; } }

    // The reply for one app: "OK" when nothing is announced to it.
    public string Reply(string app, string? version, bool versionAccepted)
    {
        Reload();
        List<string> shown;
        lock (_lock)
            shown = _entries.Where(e => e.Apps.Contains(app) && Matches(e.ShowTo, version, versionAccepted))
                .Select(e => e.Text).ToList();
        return shown.Count == 0 ? "OK" : "OK " + string.Join('\t', shown);
    }

    static bool Matches(string showTo, string? version, bool versionAccepted)
    {
        if (showTo.Equals("all", StringComparison.OrdinalIgnoreCase)) return true;
        if (showTo.Equals("refused", StringComparison.OrdinalIgnoreCase)) return !versionAccepted;
        if (version is null) return false;
        if (showTo.StartsWith("below ", StringComparison.OrdinalIgnoreCase))
            return CompareVersions(version, showTo[6..].Trim()) is < 0;
        return showTo.Split(',').Any(v => v.Trim().TrimStart('v', 'V').Equals(version.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase));
    }

    // Semantic version order, as the apps' update check uses it: a pre-release (-beta.2) sorts before the release,
    // numeric parts compare as numbers, "+build" is ignored. Null when either side is not a version.
    public static int? CompareVersions(string a, string b)
    {
        static (long[] Core, string[] Pre)? Parse(string text)
        {
            string s = text.Trim().TrimStart('v', 'V');
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s[..plus];
            string[] pre = Array.Empty<string>();
            int dash = s.IndexOf('-');
            if (dash >= 0) { pre = s[(dash + 1)..].Split('.'); s = s[..dash]; }
            var parts = s.Split('.');
            if (parts.Length != 3 || pre.Any(p => p.Length == 0)) return null;
            var core = new long[3];
            for (int i = 0; i < 3; i++)
                if (!long.TryParse(parts[i], System.Globalization.NumberStyles.None, null, out core[i])) return null;
            return (core, pre);
        }
        if (Parse(a) is not { } x || Parse(b) is not { } y) return null;
        for (int i = 0; i < 3; i++)
            if (x.Core[i] != y.Core[i]) return x.Core[i].CompareTo(y.Core[i]);
        if (x.Pre.Length == 0 || y.Pre.Length == 0) return x.Pre.Length == y.Pre.Length ? 0 : x.Pre.Length == 0 ? 1 : -1;
        for (int i = 0; i < Math.Min(x.Pre.Length, y.Pre.Length); i++)
        {
            bool numA = long.TryParse(x.Pre[i], out long na), numB = long.TryParse(y.Pre[i], out long nb);
            int order = numA && numB ? na.CompareTo(nb) : numA ? -1 : numB ? 1 : string.CompareOrdinal(x.Pre[i], y.Pre[i]);
            if (order != 0) return Math.Sign(order);
        }
        return x.Pre.Length.CompareTo(y.Pre.Length);
    }

    // Single-line text: control characters (tabs and line breaks included) become spaces. No length limit.
    static string Clean(string text)
    {
        var chars = text.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    void Reload()
    {
        if (_path is null) return;
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(_path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        lock (_lock)
        {
            if (stamp == _loadedStamp) return;
            string[] lines;
            try { lines = File.ReadAllLines(_path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // mid-save; keep the previous ones
            var entries = new List<Entry>();
            string? name = null, showTo = "all", text = null;
            var apps = new HashSet<string>(Apps);
            void Finish()
            {
                if (name is not null && text is { Length: > 0 }) entries.Add(new Entry(name, showTo, apps, text));
                name = null; showTo = "all"; text = null; apps = new HashSet<string>(Apps);
            }
            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.StartsWith('[') && line.EndsWith(']')) { Finish(); name = line[1..^1].Trim(); continue; }
                int colon = line.IndexOf(':');
                if (name is null || colon < 0) continue;
                string key = line[..colon].Trim().ToLowerInvariant(), value = line[(colon + 1)..].Trim();
                if (key == "text") text = Clean(value);
                else if (key == "show-to" && value.Length > 0) showTo = value;
                else if (key == "apps" && !value.Equals("all", StringComparison.OrdinalIgnoreCase))
                    apps = new HashSet<string>(value.Split(',').Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0));
            }
            Finish();
            _entries = entries;
            _loadedStamp = stamp;
        }
    }
}
