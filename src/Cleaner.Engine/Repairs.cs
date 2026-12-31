using System.Text;
using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>Broken shortcuts, wrong extensions and names Windows cannot open. Each returns every possible answer: only one is safe.</summary>
public static class Repairs
{
    private static readonly (byte[] Magic, int At, string[] Extensions)[] Kinds =
    [
        ([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], 0, [".png"]),
        ([0xFF, 0xD8, 0xFF], 0, [".jpg", ".jpeg", ".jpe", ".jfif"]),
        ("GIF8"u8.ToArray(), 0, [".gif"]),
        ("%PDF-"u8.ToArray(), 0, [".pdf"]),
        ("WEBP"u8.ToArray(), 8, [".webp"]),
        ("fLaC"u8.ToArray(), 0, [".flac"]),
    ];

    /// <summary>Only for picture, PDF and sound files whose first bytes leave no doubt.</summary>
    public static IReadOnlyList<string> RightNames(ScanContext scan, string path)
    {
        var ext = WinPath.Extension(path);
        // Only change an extension that claims to be another simple file type. ".bin", ".dat" or none may be on purpose.
        if (!Kinds.SelectMany(k => k.Extensions).Contains(ext)) return [];
        var head = scan.World.Files.ReadHead(path, 16);
        if (head is null) return [];
        var kind = Kinds.Where(k => head.AsSpan().Length >= k.At + k.Magic.Length && head.AsSpan(k.At, k.Magic.Length).SequenceEqual(k.Magic)).ToList();
        if (kind.Count != 1 || kind[0].Extensions.Contains(ext)) return [];
        var name = WinPath.Name(path);
        return [name[..^ext.Length] + kind[0].Extensions[0]];
    }

    /// <summary>Trailing dots and spaces, and device names. Explorer cannot open or delete these.</summary>
    public static IReadOnlyList<string> UsableNames(string path)
    {
        var i = path.LastIndexOf('\\');
        var name = i < 0 ? path : path[(i + 1)..];
        if (WinPath.IsPlainName(name)) return [];
        var b = new StringBuilder(name.TrimEnd('.', ' '));
        if (b.Length == 0) return [];
        var fixedName = b.ToString();
        if (!WinPath.IsPlainName(fixedName)) fixedName = "_" + fixedName;
        return WinPath.IsPlainName(fixedName) ? [fixedName] : [];
    }

    /// <summary>Where a shortcut's program went: same file name, in the folder of an installed app with the shortcut's name.</summary>
    public static IReadOnlyList<string> MovedTargets(ScanContext scan, Item item)
    {
        if (item.Entry is not { } entry || scan.Targets.ResolvePath(entry.Command) is not { Presence: Presence.Missing, Path: { } old }) return [];
        var file = WinPath.Name(old);
        if (WinPath.Extension(file) != ".exe") return [];
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in scan.Catalog.Apps)
        {
            if (WinPath.Normalize(app.InstallFolder?.Trim('"').TrimEnd('\\')) is not { } folder || !scan.Catalog.SameApp(app.Name, item.Title)) continue;
            foreach (var candidate in new[] { folder }.Concat((scan.World.Files.List(folder) ?? []).Where(e => e is { IsFolder: true, IsLink: false }).Select(e => e.Path)))
            {
                var path = WinPath.Combine(candidate, file);
                if (scan.World.Files.Exists(path) == Presence.Found) found.Add(path);
            }
        }
        return [.. found];
    }
}
