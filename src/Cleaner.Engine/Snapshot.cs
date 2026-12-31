using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>
/// Where installers put things: app folders two levels deep, their registry keys, services, tasks and shortcuts.
/// One before and one after an installer show what it added, without any background service.
/// </summary>
public sealed record Snapshot
{
    /// <summary>Every place, with a word for what it is.</summary>
    public Dictionary<string, string> Places { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Folders, keys and lists that could not be read. What lies in there is never called new.</summary>
    public HashSet<string> Unread { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Apps { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>These change all the time, whoever installs what.</summary>
    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase) { "Temp", "Packages", "Microsoft", "WindowsApps", "CrashDumps", "D3DSCache", "ConnectedDevicesPlatform", "Package Cache", "USOShared", "USOPrivate", "Windows", "Classes", "Policies" };
    private static readonly ItemKind[] Lists = [ItemKind.Service, ItemKind.ScheduledTask, ItemKind.StartupEntry, ItemKind.Shortcut];

    public static Snapshot Take(World w)
    {
        var s = new Snapshot();
        var f = w.System.Folders;
        var roots = new[] { f.ProgramFiles, f.ProgramFilesX86, f.ProgramData, f.Local, WinPath.Combine(f.Local, "Programs"), f.LocalLow, f.Roaming }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var root in roots) s.Folders(w.Files, root, 2);
        foreach (var hive in new[] { "HKCU", "HKLM", "HKLM32" })
        {
            s.Keys(w.Registry, hive + @"\Software", 2);
            s.Keys(w.Registry, hive + @"\Software\Microsoft\Windows\CurrentVersion\Uninstall", 1);
            s.Keys(w.Registry, hive + @"\Software\Microsoft\Windows\CurrentVersion\App Paths", 1);
        }
        foreach (var kind in Lists)
        {
            if (w.System.Entries(kind) is not { } all) { s.Unread.Add(kind.ToString()); continue; }
            foreach (var e in all) s.Places.TryAdd(e.ValueName is null ? e.Location : $"{e.Location} | {e.ValueName}", kind.ToString());
        }
        foreach (var source in w.System.AppSources())
        {
            if (source.Failed) s.Unread.Add("apps");
            foreach (var a in source.Apps.Where(a => !a.Hidden)) s.Apps.TryAdd(a.Key, a.Name);
        }
        return s;
    }

    private void Folders(IFiles files, string folder, int deep)
    {
        if (files.List(folder) is not { } all) { Unread.Add(folder); return; }
        foreach (var e in all.Where(e => e is { IsFolder: true, IsLink: false } && !Noise.Contains(WinPath.Name(e.Path))))
        {
            Places.TryAdd(e.Path, nameof(ItemKind.Folder));
            if (deep > 1) Folders(files, e.Path, deep - 1);
        }
    }

    private void Keys(IRegistry registry, string key, int deep)
    {
        if (registry.Open(key) is not { } k) { if (registry.Exists(key) != Presence.Missing) Unread.Add(key); return; }
        if (k.IsLink) return;
        foreach (var name in k.SubKeys.Where(n => !Noise.Contains(n)))
        {
            Places.TryAdd($@"{key}\{name}", nameof(ItemKind.RegistryKey));
            if (deep > 1) Keys(registry, $@"{key}\{name}", deep - 1);
        }
    }

    /// <summary>What is there now and was not there before.</summary>
    public IReadOnlyList<(string Place, string Kind)> AddedTo(Snapshot before) =>
        [.. Places.Where(p => !before.Places.ContainsKey(p.Key) && !before.Unread.Contains(p.Value) && !before.Unread.Contains(p.Key[..Math.Max(0, p.Key.LastIndexOf('\\'))]))
            .Select(p => (p.Key, p.Value)).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The new app in the list of installed apps. Of several, the one that is called like the installer, else the first that is no runtime.</summary>
    public string? NewApp(Snapshot before, string installer)
    {
        if (before.Unread.Contains("apps")) return null;
        var names = Apps.Where(a => !before.Apps.ContainsKey(a.Key)).Select(a => a.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var words = AppCatalog.Words(installer);
        return names.OrderByDescending(n => AppCatalog.Words(n).Intersect(words, StringComparer.OrdinalIgnoreCase).Count())
            .ThenBy(n => n.Contains("Redistributable", StringComparison.OrdinalIgnoreCase) || n.Contains("Runtime", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
    }
}
