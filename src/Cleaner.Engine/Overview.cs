using System.Text.RegularExpressions;
using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>One large folder nobody looked into yet, and the installed app its name points to, if any.</summary>
public sealed record FolderLine(string Path, long Size, string? App);

/// <summary>
/// The large folders of a PC, for the model to go through. What may never go, what an installed app or a running program lives
/// in, what is private and what the plan covers already is not on the list. Being on it means nothing else.
/// </summary>
public static class Overview
{
    public static IReadOnlyList<FolderLine> Of(ScanContext scan, DriveMap map, IReadOnlyList<PlanLine> lines, IReadOnlyList<Item> cases, IReadOnlyDictionary<string, long> ruled)
    {
        // A place a signed rule looked after is settled, with what the rule left there. So is a whole folder in the plan or among the cases.
        var whole = ruled.Select(r => (Path: r.Key, Size: r.Value)).Concat(lines.Select(l => l.Item).Concat(cases).Where(i => i.Kind == ItemKind.Folder).Select(i => (i.Path, i.Size))).ToList();
        var known = whole.Where(w => !whole.Any(o => WinPath.IsInside(w.Path, o.Path))).DistinctBy(w => w.Path, StringComparer.OrdinalIgnoreCase).ToList();
        known.AddRange(lines.Where(l => l.Item.Kind == ItemKind.File && !whole.Any(w => WinPath.IsInside(l.Item.Path, w.Path))).Select(l => (l.Item.Path, l.Item.Size)));
        var running = scan.Running.Select(WinPath.Normalize).OfType<string>().ToList();
        // What lies beside a running program is most likely its data. Places many programs share say nothing.
        var homes = running.Select(WinPath.Parent).OfType<string>().Where(h => WinPath.Depth(h) >= 2 && !scan.Places.Folders.All().Any(k => WinPath.Same(k, h))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var chosen = new List<FolderLine>();
        // From the top down: a folder that is nearly all of the one above it would only be the same thing twice.
        foreach (var (path, size) in map.Folders.Where(f => f.Value >= Limits.FolderWorthALook).OrderBy(f => WinPath.Depth(f.Key)).ThenByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (WinPath.IsRoot(path) || scan.Places.WhyProtected(path, true, Reason.LooksUnneeded) is not null) continue;
            if (scan.Places.IsPersonalPlace(path) || scan.Places.InSyncFolder(path)) continue;
            if (whole.Any(w => WinPath.IsSameOrInside(path, w.Path))) continue;
            if (size - known.Where(k => WinPath.IsInside(k.Path, path)).Sum(k => k.Size) < Limits.FolderWorthALook) continue;
            if (chosen.Any(c => WinPath.IsInside(path, c.Path) && size >= c.Size / 10 * 9)) continue;
            if (scan.Catalog.OwnerOf(path) is not null || running.Any(r => WinPath.IsInside(r, path)) || homes.Any(h => WinPath.IsInside(path, h))) continue;
            chosen.Add(new FolderLine(path, size, AppOf(scan, path)));
        }
        return [.. chosen.OrderByDescending(c => c.Size)];
    }

    private static string? AppOf(ScanContext scan, string path)
    {
        var name = WinPath.Name(path);
        var parent = WinPath.Name(WinPath.Parent(path)!);
        return scan.Catalog.Apps.FirstOrDefault(a => scan.Catalog.SameApp(a.Name, name) || scan.Catalog.SameApp(a.Name, $"{parent} {name}") || scan.Catalog.SameApp(a.Name, parent))?.Name;
    }
}

public static partial class CacheNames
{
    [GeneratedRegex(@"cache|thumbnail|crash|dump|(?<![a-z])(?:temp|tmp|logs?)(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Known();

    /// <summary>The folder, or the one it lies in, calls itself a cache, a temp folder or a log folder.</summary>
    public static bool Fits(string path, KnownFolders folders)
    {
        if (Known().IsMatch(WinPath.Name(path))) return true;
        return WinPath.Parent(path) is { } up && !WinPath.IsRoot(up) && !folders.All().Any(k => WinPath.Same(k, up)) && Known().IsMatch(WinPath.Name(up));
    }
}
