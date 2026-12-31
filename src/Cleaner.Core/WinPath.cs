namespace Cleaner.Core;

/// <summary>
/// Pure path arithmetic for Windows paths, the same on every system. A path it does not fully understand is refused
/// (null), and callers treat refused as protected. It never touches the disk.
/// </summary>
public static class WinPath
{
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// "C:\a\b" for a plain local path. Null for relative, network, device and stream paths, for "..", and for names
    /// that Windows would silently change, because then two spellings could mean one file.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 32_000) return null;
        var p = path.Replace('/', '\\');
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\') return null;

        var parts = p[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (!IsPlainName(part)) return null;
        }
        var root = char.ToUpperInvariant(p[0]) + @":\";
        return parts.Length == 0 ? root : root + string.Join('\\', parts);
    }

    /// <summary>A name that means the same thing to every Windows function.</summary>
    public static bool IsPlainName(string name)
    {
        if (name.Length is 0 or > 255 || name is "." or "..") return false;
        if (name[^1] is '.' or ' ') return false;
        foreach (var c in name)
        {
            if (c < ' ' || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '/' or '\\') return false;
        }
        var dot = name.IndexOf('.');
        return !Devices.Contains((dot < 0 ? name : name[..dot]).TrimEnd());
    }

    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when path is strictly inside folder. Both must already be normalized.</summary>
    public static bool IsInside(string path, string folder)
    {
        if (folder.Length == 0) return false;
        var f = folder[^1] == '\\' ? folder : folder + '\\';
        return path.Length > f.Length && path.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSameOrInside(string path, string folder) => Same(path, folder) || IsInside(path, folder);

    public static bool IsRoot(string path) => path.Length == 3 && path[1] == ':';

    public static string Name(string path)
    {
        var i = path.LastIndexOf('\\');
        return i < 0 ? path : path[(i + 1)..];
    }

    public static string? Parent(string path)
    {
        if (IsRoot(path)) return null;
        var i = path.LastIndexOf('\\');
        return i <= 0 ? null : i == 2 && path[1] == ':' ? path[..3] : path[..i];
    }

    public static string Combine(string folder, string name) => folder[^1] == '\\' ? folder + name : folder + '\\' + name;

    /// <summary>Extension with its dot, in lower case, or an empty string.</summary>
    public static string Extension(string path)
    {
        var name = Name(path);
        var i = name.LastIndexOf('.');
        return i <= 0 ? "" : name[i..].ToLowerInvariant();
    }

    /// <summary>The first folder below root on the way to path: AppData\Local\Foo\x gives AppData\Local\Foo.</summary>
    public static string? ChildOf(string path, string root)
    {
        if (!IsInside(path, root)) return null;
        var start = root[^1] == '\\' ? root.Length : root.Length + 1;
        var i = path.IndexOf('\\', start);
        return i < 0 ? path : path[..i];
    }

    public static int Depth(string path) => IsRoot(path) ? 0 : path.Count(c => c == '\\');
}
