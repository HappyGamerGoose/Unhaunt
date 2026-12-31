using System.Text.RegularExpressions;
using Cleaner.Core;

namespace Cleaner.Agent;

/// <summary>Everything the model sees goes through here. Paths become places, and names that say who the owner is disappear.</summary>
public sealed partial class Redactor
{
    private readonly KnownFolders _f;
    private readonly List<(Regex Find, string Instead)> _names = [];

    public Redactor(KnownFolders folders, IEnumerable<string> userNames, string? computerName)
    {
        _f = folders;
        foreach (var n in userNames.Append(WinPath.Name(folders.Profile)).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length))
            _names.Add((Whole(n), "(the owner)"));
        if (!string.IsNullOrWhiteSpace(computerName)) _names.Insert(0, (Whole(computerName.Trim()), "(this PC)"));
    }

    /// <summary>A long name is replaced wherever it stands, a short one only as a word of its own: "Al" is also in "Alarm".</summary>
    private static Regex Whole(string name) => new(name.Length >= 5 ? Regex.Escape(name) : $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(name)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"[\p{L}\p{N}._%+\-]+@[\p{L}\p{N}.\-]+\.[\p{L}]{2,}", RegexOptions.CultureInvariant)] private static partial Regex Email();
    [GeneratedRegex(@"(?:\\\\\?\\|file:/{2,3})?[A-Za-z]:[\\/][^""<>|\r\n*?;,]*", RegexOptions.CultureInvariant)] private static partial Regex Path();
    [GeneratedRegex(@"\\\\[^\\\s""<>|]+\\[^""<>|\r\n;,]*", RegexOptions.CultureInvariant)] private static partial Regex Share();
    [GeneratedRegex(@"%[A-Za-z0-9_()]+%[\\/][^""<>|\r\n*?;,]*", RegexOptions.CultureInvariant)] private static partial Regex Variable();
    [GeneratedRegex(@"(?i)\b([\w\-]*(?:pass|pwd|secret|token|api[_\-]?key|account[_\-]?key|access[_\-]?key|private[_\-]?key|licen[cs]e|serial|auth|credential|cookie|session)[\w\-]*)([""']?\s*[:=]\s*)(""[^""]*""|'[^']*'|\S+)")] private static partial Regex Secret();
    [GeneratedRegex(@"(?i)\b(password|passwd|passphrase)([ \t]+)\S+")] private static partial Regex Spoken();
    [GeneratedRegex(@"(?i)\b(bearer|basic)[ \t]+[A-Za-z0-9._~+/\-]{8,}={0,2}")] private static partial Regex Bearer();
    [GeneratedRegex(@"(?<=://)[^/\s""'<>]+@")] private static partial Regex SignIn();
    [GeneratedRegex(@"(?i)(<[\w:.\-]*(?:pass|pwd|secret|token|api[_\-]?key|credential|licen[cs]e|serial)[\w:.\-]*(?:\s[^<>]*)?>)[^<]+")] private static partial Regex Element();
    [GeneratedRegex(@"(?i)((?:key|name)\s*=\s*[""'][^""']*(?:pass|pwd|secret|token|api[_\-]?key|credential|licen[cs]e)[^""']*[""'][^<>]{0,100}?value\s*=\s*)(""[^""]*""|'[^']*')")] private static partial Regex Pair();
    [GeneratedRegex(@"\b(?:sk|pk|ghp|gho|ghs|ghu|github_pat_|glpat-|npm_|hf_|AIza|ya29\.|xox[abprs]|AKIA|ASIA|eyJ)[A-Za-z0-9_\-.]{12,}")] private static partial Regex KeyShape();
    /// <summary>A long run of mixed letters and digits is more likely a key than a word.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9+/_\-])(?=[A-Za-z0-9+/_\-]*[a-z])(?=[A-Za-z0-9+/_\-]*[A-Z])(?=[A-Za-z0-9+/_\-]*[0-9])[A-Za-z0-9+/_\-]{32,}={0,2}")] private static partial Regex Random();

    /// <summary>For a name on its own.</summary>
    public string Name(string name)
    {
        var s = Tools.OneLine(name).Replace('"', '\'');
        s = Email().Replace(s, "(an email address)");
        foreach (var (find, instead) in _names) s = find.Replace(s, instead);
        return s.Length <= 80 ? s : s[..60] + "…" + s[^16..];
    }

    /// <summary>For any other text: registry values, facts, file content. <paramref name="path"/> decides what stands for a path.</summary>
    public string Text(string text, Func<string, string>? path = null)
    {
        var s = Share().Replace(Unseen.Remove(text), "(a network place)");
        s = Path().Replace(s, m =>
        {
            var raw = m.Value.Replace('/', '\\').TrimEnd(' ', '\\', '.', ')', '\'');
            var tail = m.Value[Math.Min(m.Value.Length, raw.Length)..];
            return (WinPath.Normalize(raw) is { } p ? (path ?? Place)(p) : "(a path)") + new string([.. tail.Where(c => c is ' ' or '.' or ')')]);
        });
        s = Variable().Replace(s, m => $"\"{Name(m.Value[(m.Value.LastIndexOfAny(['\\', '/']) + 1)..].Trim())}\"");
        s = Email().Replace(s, "(an email address)");
        foreach (var (find, instead) in _names) s = find.Replace(s, instead);
        return s;
    }

    /// <summary>File content, with anything that looks like a password or key taken out as well.</summary>
    public string Content(string text)
    {
        var s = KeyShape().Replace(Unseen.Remove(text), "(hidden)");
        s = SignIn().Replace(Bearer().Replace(s, "$1 (hidden)"), "(hidden)@");
        s = Pair().Replace(Element().Replace(s, "$1(hidden)"), "$1(hidden)");
        s = Spoken().Replace(Secret().Replace(s, "$1$2(hidden)"), "$1$2(hidden)");
        return Random().Replace(Text(s), "(hidden)");
    }

    /// <summary>Names under Documents, Pictures, Desktop, Videos and Music are never sent. Synced folders are the same files.</summary>
    public bool IsPersonal(string path) => _f.Personal().Concat(_f.SyncFolders).Any(p => WinPath.IsInside(path, p));

    /// <summary>"AppData", "Downloads" and so on.</summary>
    public string Area(string path)
    {
        (string? Folder, string Name)[] known =
        [
            (_f.Temp, "the temp folder"), (_f.Local, "AppData"), (_f.LocalLow, "AppData"), (_f.Roaming, "AppData"), (_f.Downloads, "Downloads"), (_f.Desktop, "Desktop"), (_f.Documents, "Documents"),
            (_f.Pictures, "Pictures"), (_f.Videos, "Videos"), (_f.Music, "Music"), (_f.StartMenu, "the Start menu"), (_f.CommonStartMenu, "the Start menu"), (_f.CommonDesktop, "Desktop"),
            (_f.ProgramFilesX86, "Program Files"), (_f.ProgramFiles, "Program Files"), (_f.ProgramData, "ProgramData"), (_f.Windows, "Windows"), (_f.Profile, "the owner's folder"),
        ];
        foreach (var (folder, name) in known) if (folder is not null && WinPath.IsSameOrInside(path, folder)) return name;
        if (_f.SyncFolders.Any(s => WinPath.IsSameOrInside(path, s))) return "a synced folder";
        return $"drive {path[..2]}";
    }

    /// <summary>What a path becomes: its last names and the area, never the way there.</summary>
    public string Place(string path)
    {
        var area = Area(path);
        if (IsPersonal(path)) return $"{Type(path)} in {area}";
        var name = WinPath.Name(path);
        if (_f.All().Any(k => WinPath.Same(k, path)) || WinPath.IsRoot(path)) return area;
        var parent = WinPath.Parent(path);
        var inside = parent is null || WinPath.IsRoot(parent) || _f.All().Any(k => WinPath.Same(k, parent)) ? "" : $" in \"{Name(WinPath.Name(parent))}\"";
        return $"\"{Name(name)}\"{inside}, {area}";
    }

    /// <summary>"Keep this", as the model hears it: the place in the same words as any other, and never a private name.</summary>
    public string Kept(string place, string words) => WinPath.Normalize(place) is { } p
        ? $"Keep {Place(p)}."
        : $"Keep \"{Name(Text(Tools.OneLine(words.StartsWith("Keep ", StringComparison.Ordinal) ? words[5..] : words)))}\".";

    public static string Type(string path) => WinPath.Extension(path) is { Length: > 1 and <= 8 } e ? $"a {e} file" : "an item";
}
