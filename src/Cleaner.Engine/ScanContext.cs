using Cleaner.Core;
using Cleaner.Policy;

namespace Cleaner.Engine;

/// <summary>Something that points at a file, and whether that file is there.</summary>
public sealed record Link(string Title, ItemKind Kind, Presence Target, string? Path, string? Note, SystemEntry? Entry, RegistryLink? Registry)
{
    public string KindName => Kind switch
    {
        ItemKind.Service => "service", ItemKind.ScheduledTask => "scheduled task", ItemKind.StartupEntry => "startup entry", ItemKind.Shortcut => "shortcut",
        ItemKind.PathEntry => "PATH entry", ItemKind.FirewallRule => "firewall rule", _ => "registry entry",
    };
}

/// <summary>The finished map of the PC that one scan works from. Built once, read by every check.</summary>
public sealed class ScanContext
{
    public World World { get; }
    public Places Places { get; }
    public Judge Judge { get; }
    public AppCatalog Catalog { get; }
    public RulePack Rules { get; }
    public CommandTarget Targets { get; }
    public RegistryCheck Registry { get; }
    public Walker Walker { get; }
    public IOwnership Ownership { get; }
    public IReadOnlyList<Link> Links { get; }
    public IReadOnlySet<ItemKind> UnreadableKinds { get; }
    public IReadOnlyList<string> Running { get; }
    public bool RunningKnown { get; }
    public IReadOnlySet<string> RemovedThisSession { get; }
    public DateTime Now { get; }

    private static readonly ItemKind[] Kinds = [ItemKind.Service, ItemKind.ScheduledTask, ItemKind.StartupEntry, ItemKind.Shortcut, ItemKind.PathEntry, ItemKind.FirewallRule];

    public ScanContext(World world, RulePack rules, IEnumerable<string>? neverTouch = null, IOwnership? ownership = null, IEnumerable<string>? removedThisSession = null)
    {
        World = world;
        Now = world.Now();
        Rules = rules;
        Places = new Places(world.System.Folders, neverTouch);
        Judge = new Judge(Places);
        Targets = new CommandTarget(world.Files, world.System);
        Registry = new RegistryCheck(world.Registry, Targets);
        var registered = Registry.All().ToList();
        // An uninstall entry whose uninstaller and folder are both gone does not mean the app is installed.
        var dead = registered.Where(r => r is { Place: RegistryPlaces.Place.Uninstall, Target: Presence.Missing }).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Catalog = new AppCatalog([.. world.System.AppSources().Select(s => s with { Apps = [.. s.Apps.Where(a => !dead.Contains(a.Key))] })], rules.Aliases);
        Walker = new Walker(world.Files, Places);
        Ownership = ownership ?? new NoOwnership();
        RemovedThisSession = new HashSet<string>(removedThisSession ?? [], StringComparer.OrdinalIgnoreCase);

        var links = new List<Link>();
        var unreadable = new HashSet<ItemKind>();
        foreach (var kind in Kinds)
        {
            if (world.System.Entries(kind) is not { } entries) { unreadable.Add(kind); continue; }
            foreach (var e in entries) links.Add(ToLink(e));
        }
        foreach (var r in registered) links.Add(new Link(r.Title, ItemKind.RegistryKey, r.Target, r.TargetPath, r.Note, null, r));
        Links = links;
        UnreadableKinds = unreadable;
        var running = world.System.RunningPrograms();
        RunningKnown = running is not null;
        Running = running ?? [];
    }

    public Link ToLink(SystemEntry e)
    {
        var a = e.IsCommandLine ? Targets.Resolve(e.Command) : Targets.ResolvePath(e.Command);
        return new Link(e.Title, e.Kind, a.Presence, a.Path, a.Note, e, null);
    }

    public Presence IsRunning(IEnumerable<string> programs)
    {
        if (!RunningKnown) return Presence.Unknown;
        return programs.Any(p => Running.Any(r => WinPath.Name(r).Equals(p, StringComparison.OrdinalIgnoreCase))) ? Presence.Found : Presence.Missing;
    }

    /// <summary>The first thing that works, or might work, and points into this place.</summary>
    public string? WorkingLinkInto(string path)
    {
        foreach (var l in Links)
        {
            if (l.Path is null || l.Target == Presence.Missing) continue;
            if (WinPath.Normalize(l.Path) is { } p && WinPath.IsSameOrInside(p, path)) return $"The {l.KindName} “{l.Title}”";
        }
        foreach (var r in Running)
        {
            if (WinPath.Normalize(r) is { } p && WinPath.IsInside(p, path)) return $"The running program {WinPath.Name(p)}";
        }
        if (UnreadableKinds.Count > 0) return "Something in a list that could not be read";
        return RunningKnown ? null : "A program that could not be listed";
    }
}
