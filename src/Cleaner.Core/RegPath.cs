namespace Cleaner.Core;

/// <summary>
/// Registry paths written as HKCU\... or HKLM\..., with an optional view: HKLM32\... is the 32-bit view.
/// Pure text, like <see cref="WinPath"/>. Null means "not understood", which callers treat as protected.
/// </summary>
public static class RegPath
{
    private static readonly string[] Hives = ["HKCU", "HKCU32", "HKLM", "HKLM32"];

    public static string? Normalize(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 8_000) return null;
        var parts = key.Split('\\');
        var hive = parts[0].ToUpperInvariant() switch
        {
            "HKEY_CURRENT_USER" => "HKCU",
            "HKEY_LOCAL_MACHINE" => "HKLM",
            var h => h,
        };
        if (Array.IndexOf(Hives, hive) < 0) return null;
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].Length is 0 or > 255 || parts[i].Contains('\0')) return null;
        }
        parts[0] = hive;
        return string.Join('\\', parts);
    }

    public static string Hive(string key) => key.Split('\\', 2)[0];
    public static bool IsMachine(string key) => Hive(key).StartsWith("HKLM", StringComparison.Ordinal);
    public static bool Is32(string key) => Hive(key).EndsWith("32", StringComparison.Ordinal);

    /// <summary>The path below the hive, without the hive itself.</summary>
    public static string SubPath(string key)
    {
        var i = key.IndexOf('\\');
        return i < 0 ? "" : key[(i + 1)..];
    }

    public static string Name(string key) => key[(key.LastIndexOf('\\') + 1)..];
    public static string? Parent(string key)
    {
        var i = key.LastIndexOf('\\');
        return i < 0 ? null : key[..i];
    }

    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static bool IsInside(string key, string parent) => key.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
    public static bool IsSameOrInside(string key, string parent) => Same(key, parent) || IsInside(key, parent);
}
