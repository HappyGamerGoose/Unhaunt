using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>
/// Everything that is installed, from every source. Matching leans towards "still installed": a wrong yes keeps junk,
/// a wrong no could remove something needed.
/// </summary>
public sealed class AppCatalog
{
    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "x64", "x86", "64bit", "32bit", "bit", "64", "32", "inc", "llc", "ltd", "gmbh", "corp", "corporation", "co", "company", "sa", "ab", "bv", "srl", "sro", "pty", "limited",
        "software", "technologies", "technology", "the", "for", "windows", "edition", "version", "user", "machine", "wide", "en", "us", "setup", "installer", "beta", "preview",
        "systems", "studios", "studio", "entertainment", "interactive", "games", "labs", "group", "holdings", "international", "foundation", "community",
    };

    /// <summary>Words that turn "Razer Synapse" into "Razer Synapse Service" without naming another app.</summary>
    private static readonly HashSet<string> Helpers = new(StringComparer.Ordinal)
    {
        "service", "services", "helper", "updater", "update", "launcher", "uninstall", "uninstaller", "agent", "tray", "startup", "autostart", "task", "client", "app",
        "elevation", "crash", "handler", "reporter", "host", "background", "monitor", "assistant", "desktop", "data", "cache", "logs", "telemetry",
    };

    private readonly Dictionary<string, string> _aliases;
    private readonly List<(InstalledApp App, string[] Words, string Joined, string[] Maker)> _apps = [];

    private readonly (InstalledApp App, string Folder)[] _homes;

    public bool Complete { get; }
    public IReadOnlyList<string> FailedSources { get; }
    public IReadOnlyList<InstalledApp> Apps { get; }

    public AppCatalog(IReadOnlyList<AppSource> sources, IEnumerable<Alias>? aliases = null)
    {
        FailedSources = [.. sources.Where(s => s.Failed).Select(s => s.Name)];
        Complete = sources.Count > 0 && FailedSources.Count == 0;
        Apps = [.. sources.SelectMany(s => s.Apps)];
        _homes = [.. Apps.Select(a => (a, WinPath.Normalize(a.InstallFolder?.Trim().Trim('"').TrimEnd('\\')))).Where(x => x.Item2 is not null && WinPath.Depth(x.Item2) >= 2).Select(x => (x.a, x.Item2!))];
        _aliases = (aliases ?? []).GroupBy(a => Join(Words(a.Folder)), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().App, StringComparer.Ordinal);
        foreach (var app in Apps)
        {
            var words = Words(app.Name);
            _apps.Add((app, words, Join(words), Words(app.Publisher)));
        }
    }

    public static string[] Words(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return [];
        var b = new System.Text.StringBuilder(name.Length + 8);
        var previous = ' ';
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                if (char.IsUpper(c) && char.IsLower(previous)) b.Append(' '); // "RazerSynapse" is two words
                b.Append(char.ToLowerInvariant(c));
            }
            else if (c is '\'' or '’' or '™' or '®' or '©') { }
            else b.Append(' ');
            previous = c;
        }
        return [.. b.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Noise.Contains(w) && !w.All(char.IsDigit) && !IsVersion(w))];
    }

    private static bool IsVersion(string w) => w.Length > 1 && w[0] == 'v' && w[1..].All(char.IsDigit);
    private static string Join(string[] words) => string.Concat(words);

    /// <summary>"TslGame" gives "PUBG: BATTLEGROUNDS". Only from the signed alias list.</summary>
    public string? AliasOf(string folderName) => _aliases.GetValueOrDefault(Join(Words(folderName)));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string[] Words, string Joined)> _known = new(StringComparer.Ordinal);

    private (string[] Words, string Joined) Known(string name)
    {
        if (_known.TryGetValue(name, out var k)) return k;
        var words = Words(AliasOf(name) ?? name);
        if (_known.Count > 20_000) _known.Clear();
        return _known[name] = (words, Join(words));
    }

    /// <summary>Two names for one app, strict enough to count as evidence.</summary>
    public bool SameApp(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        var (x, xj) = Known(a);
        var (y, yj) = Known(b);
        if (x.Length == 0 || y.Length == 0) return false;
        if (xj == yj) return true;
        var (s, l) = x.Length <= y.Length ? (x, y) : (y, x);
        return l.Take(s.Length).SequenceEqual(s) && l.Skip(s.Length).All(Helpers.Contains);
    }

    /// <summary>An installed app that this name could mean. Generous on purpose.</summary>
    public InstalledApp? FindInstalled(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        foreach (var candidate in new[] { name, AliasOf(name) }.OfType<string>())
        {
            var words = Words(candidate);
            var joined = Join(words);
            if (joined.Length < 2) continue;
            foreach (var (app, w, j, _) in _apps)
            {
                if (j.Length < 2) continue;
                if (j == joined) return app;
                if (Contains(w, words) || Contains(words, w)) return app;
                if (Math.Min(j.Length, joined.Length) >= 4 && (j.Contains(joined, StringComparison.Ordinal) || joined.Contains(j, StringComparison.Ordinal))) return app;
            }
        }
        return null;
    }

    private static bool Contains(string[] longer, string[] shorter)
    {
        if (shorter.Length == 0 || shorter.Length > longer.Length || string.Concat(shorter).Length < 3) return false;
        for (var i = 0; i + shorter.Length <= longer.Length; i++)
        {
            if (longer.Skip(i).Take(shorter.Length).SequenceEqual(shorter)) return true;
        }
        return false;
    }

    public InstalledApp? FindPublisher(string? publisher)
    {
        var words = Words(publisher);
        if (words.Length == 0 || Join(words).Length < 3) return null;
        foreach (var (app, w, _, maker) in _apps)
        {
            if (maker.Length > 0 && maker[0] == words[0]) return app;
            if (w.Length > 0 && w[0] == words[0]) return app; // "Adobe Reader" without a publisher field
        }
        return null;
    }

    /// <summary>The app whose own folder this is, or lies in, or contains.</summary>
    public InstalledApp? OwnerOf(string path)
    {
        foreach (var (app, folder) in _homes) if (WinPath.IsSameOrInside(path, folder) || WinPath.IsInside(folder, path)) return app;
        return null;
    }

    public IEnumerable<InstalledApp> Search(string query)
    {
        var words = Words(query);
        if (words.Length == 0) return [];
        var joined = Join(words);
        return _apps.Where(a => words.All(w => a.Joined.Contains(w, StringComparison.Ordinal) || Join(a.Maker).Contains(w, StringComparison.Ordinal))
            || (joined.Length >= 3 && a.Joined.Contains(joined, StringComparison.Ordinal))
            || (AliasOf(query) is { } alias && a.Joined == Join(Words(alias)))).Select(a => a.App).Take(25);
    }
}
