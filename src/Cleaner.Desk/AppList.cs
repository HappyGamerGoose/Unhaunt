using System.Collections.Concurrent;
using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Windows;

namespace Cleaner.Desk;

/// <summary>One line of the Apps page. Size and last use are filled in when they are known.</summary>
public sealed record AppLine(InstalledApp App, long? Size, DateTime? LastUsed)
{
    public bool CanUninstall => App.UninstallCommand is { Length: > 0 } || App.Source == "Store";
}

public static class AppList
{
    /// <summary>Every app once, without the hidden parts of others. An app that two sources list keeps the entry that can be uninstalled.</summary>
    public static IReadOnlyList<AppLine> From(IEnumerable<AppSource> sources, IReadOnlyDictionary<string, DateTime> used)
    {
        var apps = sources.SelectMany(s => s.Apps).Where(a => !a.Hidden && a.Name.Length > 0 && !a.Name.EndsWith(".extension", StringComparison.OrdinalIgnoreCase))
            .GroupBy(a => (string.Concat(AppCatalog.Words(a.Name)) is { Length: > 0 } w ? w : a.Name.ToLowerInvariant(), a.Version?.Split('.')[0]))
            .Select(g => g.OrderByDescending(a => a.UninstallCommand is { Length: > 0 }).ThenByDescending(a => a.InstallFolder is { Length: > 0 }).First() is var best && best.Icon is { Length: > 0 }
                ? best : best with { Icon = g.Select(a => a.Icon).FirstOrDefault(i => i is { Length: > 0 }) });
        return [.. apps.Select(a => new AppLine(a, null, a.LastUsedUtc ?? Used(a, used))).OrderBy(a => a.App.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static string? Folder(InstalledApp a) => WinPath.Normalize(a.InstallFolder?.Trim().Trim('"').TrimEnd('\\')) is { } f && WinPath.Depth(f) >= 2 ? f : null;

    private static DateTime? Used(InstalledApp a, IReadOnlyDictionary<string, DateTime> used)
    {
        if (Folder(a) is not { } folder) return null;
        var times = used.Where(u => WinPath.IsInside(u.Key, folder)).Select(u => u.Value).ToList();
        return times.Count > 0 ? times.Max() : null;
    }

    /// <summary>The real size: its own folder plus the folders an earlier scan saw it keep in AppData.</summary>
    public static void Measure(IReadOnlyList<AppLine> apps, IFiles files, IReadOnlyList<(string Place, string App)> owned, Action<AppLine> each, CancellationToken stop)
    {
        var shared = apps.Select(a => Folder(a.App)).OfType<string>().GroupBy(f => f, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            Parallel.ForEach(Partitioner.Create(apps, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop }, a =>
            {
                long size = 0;
                var known = false;
                var places = owned.Where(o => o.App == a.App.Name && WinPath.Normalize(o.Place) is not null).Select(o => o.Place).ToList();
                if (Folder(a.App) is { } f && !shared.Contains(f)) places.Add(f);
                foreach (var place in places.Where(p => !places.Any(other => WinPath.IsInside(p, other))))
                {
                    if (files.Exists(place) != Presence.Found) continue;
                    size += DriveMap.Build(files, place, _ => false, stop, workers: 1).Bytes;
                    known = true;
                }
                if (size == 0) (size, known) = (a.App.Size, a.App.Size > 0);
                if (known) each(a with { Size = size });
            });
        }
        catch (OperationCanceledException) { }
    }
}
