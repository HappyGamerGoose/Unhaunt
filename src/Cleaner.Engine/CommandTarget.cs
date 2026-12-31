using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>
/// Startup entries, services and registry commands hold command lines, not paths. This finds the program (or, for
/// rundll32, msiexec, cmd and friends, the file they are told to run) and says whether it is found, missing or unknown.
/// </summary>
public sealed class CommandTarget(IFiles files, ISystem system)
{
    public sealed record Answer(Presence Presence, string? Path, string? Note = null);

    private static readonly Answer Unparsed = new(Presence.Unknown, null, "the command could not be read");
    private static readonly string[] Extensions = [".exe", ".com", ".bat", ".cmd", ".dll", ".sys", ".msi", ".vbs", ".js", ".ps1", ".jar", ".scr", ".cpl", ".ocx"];

    public Answer Resolve(string? command) => Resolve(command, 0);

    /// <summary>For entries that hold a plain path: shortcuts, PATH, firewall rules, App Paths.</summary>
    public Answer ResolvePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Unparsed;
        var expanded = Expand(path.Trim().Trim('"'));
        return expanded is null ? Unparsed : Look(expanded);
    }

    private Answer Resolve(string? command, int depth)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 8_000 || depth > 3) return Unparsed;
        var text = Expand(command.Trim());
        if (string.IsNullOrWhiteSpace(text)) return Unparsed; // a variable may hold nothing
        text = text.Trim();

        var (program, rest, sure) = SplitProgram(text);
        if (program is null) return Unparsed;

        var name = WinPath.Name(program.Replace('/', '\\')).ToLowerInvariant();
        if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name[..^4];
        return name switch
        {
            "rundll32" => Argument(FirstArgument(rest)?.Split(',')[0]),
            "regsvr32" => Argument(Arguments(rest).FirstOrDefault(a => !IsSwitch(a))),
            "msiexec" => Argument(Arguments(rest).FirstOrDefault(a => a.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))),
            "cmd" => AfterSwitch(rest, depth, "/c", "/k"),
            "powershell" or "pwsh" => Script(rest),
            "wscript" or "cscript" or "mshta" or "python" or "pythonw" or "node" => Argument(Arguments(rest).FirstOrDefault(a => !IsSwitch(a))),
            "java" or "javaw" => Argument(After(Arguments(rest), "-jar")),
            "conhost" or "start" or "explorer" or "svchost" or "dllhost" or "taskhostw" or "forfiles" => Unparsed,
            _ => sure || program.Contains('\\') ? Look(program) : Unparsed,
        };
    }

    private Answer Argument(string? argument)
    {
        if (string.IsNullOrWhiteSpace(argument)) return Unparsed;
        var a = argument.Trim().Trim('"');
        return a.Contains('\\') ? Look(a) : new Answer(BareName(a), a, "only a file name is given");
    }

    private Answer AfterSwitch(string rest, int depth, params string[] switches)
    {
        foreach (var s in switches)
        {
            var i = rest.IndexOf(s, StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            var inner = rest[(i + s.Length)..].Trim();
            // cmd strips one pair of quotes around the whole command. Anything with && or pipes is not one program.
            if (inner.IndexOfAny(['&', '|', '>', '<']) >= 0) return Unparsed;
            if (inner.Length > 1 && inner[0] == '"' && inner[^1] == '"' && inner.Count(c => c == '"') != 2) inner = inner[1..^1];
            return Resolve(inner, depth + 1);
        }
        return Unparsed;
    }

    private Answer Script(string rest)
    {
        var args = Arguments(rest);
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i].Length >= 2 && "-file".StartsWith(args[i], StringComparison.OrdinalIgnoreCase)) return Argument(args[i + 1]);
        }
        return Unparsed;
    }

    private static string? After(List<string> args, string name)
    {
        var i = args.FindIndex(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
    }

    private static bool IsSwitch(string a) => a.StartsWith('/') || a.StartsWith('-');

    /// <summary>Splits off the program. An unquoted path with spaces is tried the way Windows tries it.</summary>
    private (string? Program, string Arguments, bool Sure) SplitProgram(string text)
    {
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end < 0 ? (null, "", false) : (text[1..end], text[(end + 1)..].Trim(), true);
        }
        if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
        if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) text = WinPath.Combine(system.Folders.Windows, text[12..]);
        else if (text.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase)) text = WinPath.Combine(system.Folders.Windows, text);

        var spaces = new List<int>();
        for (var i = 0; i < text.Length; i++) if (text[i] == ' ') spaces.Add(i);
        spaces.Add(text.Length);

        // Any prefix that exists wins, because then the entry works.
        foreach (var end in spaces)
        {
            var candidate = text[..end];
            if (!candidate.Contains('\\')) continue;
            if (Look(candidate).Presence == Presence.Found) return (candidate, text[end..].Trim(), true);
        }
        // Otherwise the first prefix that ends like a program is what the author meant.
        foreach (var end in spaces)
        {
            var candidate = text[..end];
            if (Extensions.Any(e => candidate.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return (candidate, text[end..].Trim(), true);
        }
        var first = text[..spaces[0]];
        return first.Contains('\\') && spaces.Count == 1 ? (first, "", true) : first.Contains('\\') ? (null, "", false) : (first, text[spaces[0]..].Trim(), false);
    }

    private static string? FirstArgument(string rest)
    {
        rest = rest.Trim();
        if (rest.Length == 0) return null;
        if (rest[0] == '"') { var e = rest.IndexOf('"', 1); return e < 0 ? null : rest[1..e]; }
        // rundll32 C:\Program Files\x\y.dll,Entry has unquoted spaces before the comma.
        var comma = rest.IndexOf(',');
        return comma > 0 ? rest[..comma] : rest.Split(' ')[0];
    }

    private static List<string> Arguments(string text)
    {
        var list = new List<string>();
        var b = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (c == ' ' && !quoted) { if (b.Length > 0) { list.Add(b.ToString()); b.Clear(); } continue; }
            b.Append(c);
        }
        if (b.Length > 0) list.Add(b.ToString());
        return list;
    }

    /// <summary>Null when a variable is not defined: then nobody can say what the path is.</summary>
    public string? Expand(string text)
    {
        for (var guard = 0; guard < 8; guard++)
        {
            var a = text.IndexOf('%');
            if (a < 0) return text;
            var b = text.IndexOf('%', a + 1);
            if (b < 0) return text;
            var value = system.Variable(text[(a + 1)..b]);
            if (value is null) return null;
            text = text[..a] + value + text[(b + 1)..];
        }
        return null;
    }

    private Answer Look(string raw)
    {
        if (raw.StartsWith(@"\\", StringComparison.Ordinal) && !raw.StartsWith(@"\\?\", StringComparison.Ordinal))
            return new Answer(Presence.Unknown, raw, "it is on the network");
        var path = WinPath.Normalize(raw.TrimEnd('\\', ' '));
        if (path is null) return raw.Contains('\\') ? new Answer(Presence.Unknown, raw, "the path could not be read") : new Answer(BareName(raw), raw, "only a file name is given");
        if (!system.IsFixedDrive(path[..3])) return new Answer(Presence.Unknown, path, $"drive {path[..2]} is not connected");
        if (path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return new Answer(Presence.Unknown, path, "it is a Store app");

        // Both system folders, because a 32-bit entry sees another System32.
        foreach (var p in Spellings(path))
        {
            var seen = files.Exists(p);
            if (seen != Presence.Missing) return new Answer(seen, p, seen == Presence.Unknown ? "Windows denied access" : null);
        }
        return new Answer(Presence.Missing, path);
    }

    private IEnumerable<string> Spellings(string path)
    {
        yield return path;
        if (WinPath.Extension(path).Length == 0) { yield return path + ".exe"; yield return path + ".dll"; yield return path + ".cmd"; yield return path + ".bat"; }
        var s32 = WinPath.Combine(system.Folders.Windows, "System32");
        var s64 = WinPath.Combine(system.Folders.Windows, "SysWOW64");
        if (WinPath.IsInside(path, s32)) yield return s64 + path[s32.Length..];
        if (WinPath.IsInside(path, s64)) yield return s32 + path[s64.Length..];
        if (WinPath.IsInside(path, WinPath.Combine(system.Folders.Windows, "Sysnative"))) yield return s32 + path[(s32.Length + 1)..];
        if (system.Folders.ProgramFilesX86 is { } x86)
        {
            // A 32-bit program writes %ProgramFiles% and means the x86 folder.
            if (WinPath.IsInside(path, system.Folders.ProgramFiles)) yield return x86 + path[system.Folders.ProgramFiles.Length..];
        }
    }

    /// <summary>A bare name can come from many places, so it is found or unknown, never missing.</summary>
    private Presence BareName(string name)
    {
        if (!WinPath.IsPlainName(name)) return Presence.Unknown;
        var w = system.Folders.Windows;
        foreach (var folder in new[] { WinPath.Combine(w, "System32"), WinPath.Combine(w, "SysWOW64"), w })
        {
            if (files.Exists(WinPath.Combine(folder, name)) == Presence.Found) return Presence.Found;
            if (files.Exists(WinPath.Combine(folder, name + ".exe")) == Presence.Found) return Presence.Found;
        }
        return Presence.Unknown;
    }
}
