namespace Rendezvous;

// Clients append " V=<app version>" to every text command. The gate strips that tag and decides whether the
// version may use the server. The policy is a plain text file beside the server (one version per line, or
// "all"); it is re-read whenever it changes, so editing it takes effect without a restart.
public sealed class VersionGate
{
    public const string TagPrefix = "V=";
    public const string Rejection = "ERR UPDATE";

    readonly string? _path;
    readonly object _lock = new();
    DateTime _loadedStamp = DateTime.MinValue;
    bool _acceptAll;
    HashSet<string> _accepted = new(StringComparer.OrdinalIgnoreCase);

    VersionGate(string? path, bool acceptAll) { _path = path; _acceptAll = acceptAll; }

    public static VersionGate AcceptAll { get; } = new(null, true);

    // Creates the file with defaultVersions when it does not exist yet.
    public static VersionGate FromFile(string path, params string[] defaultVersions)
    {
        if (!File.Exists(path))
            File.WriteAllText(path,
                "# Versions allowed to use this rendezvous server, one per line (for example 1.0.0-beta.2).\n" +
                "# Write \"all\" on its own line to accept every version, including builds that send none.\n" +
                "# Saved changes apply to the next message; no restart is needed.\n" +
                string.Join("\n", defaultVersions) + "\n");
        var gate = new VersionGate(path, false);
        gate.Reload();
        return gate;
    }

    public string Describe()
    {
        Reload();
        lock (_lock) return _acceptAll ? "all versions" : _accepted.Count == 0 ? "no versions" : string.Join(", ", _accepted);
    }

    // Splits the version tag off a command. Returns the command without it and the version (null when absent).
    public static (string Command, string? Version) Split(string line)
    {
        int space = line.LastIndexOf(' ');
        string last = space < 0 ? line : line[(space + 1)..];
        if (!last.StartsWith(TagPrefix, StringComparison.Ordinal))
            return (line, null);
        return (space < 0 ? "" : line[..space].TrimEnd(), last[TagPrefix.Length..]);
    }

    public bool Accepts(string? version)
    {
        Reload();
        lock (_lock)
            return _acceptAll || (version is not null && _accepted.Contains(version.TrimStart('v', 'V')));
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
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // mid-save; keep the previous policy and try again next message
            var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool all = false;
            foreach (var raw in lines)
            {
                string entry = raw.Trim();
                if (entry.Length == 0 || entry.StartsWith('#')) continue;
                if (entry.Equals("all", StringComparison.OrdinalIgnoreCase)) all = true;
                else accepted.Add(entry.TrimStart('v', 'V'));
            }
            _acceptAll = all;
            _accepted = accepted;
            _loadedStamp = stamp;
        }
    }
}
