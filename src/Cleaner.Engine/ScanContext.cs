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
    public AppCatalog Catalog => _catalog.GetAwaiter().GetResult();
    public RulePack Rules { get; }
    public CommandTarget Targets { get; }
    public RegistryCheck Registry { get; }
    public Walker Walker { get; }
    public IOwnership Ownership { get; }
    public IReadOnlyList<Link> Links => _links.GetAwaiter().GetResult().All;
    /// <summary>The links whose target is a plain path, with that path, in the same order.</summary>
    public IReadOnlyList<(Link Link, string Path)> Pointing => _links.GetAwaiter().GetResult().Pointing;
    public IReadOnlySet<ItemKind> UnreadableKinds => _links.GetAwaiter().GetResult().Unreadable;
    public IReadOnlyList<string> Running => _running.GetAwaiter().GetResult() ?? [];
    public bool RunningKnown => _running.GetAwaiter().GetResult() is not null;
    public IReadOnlySet<string> RemovedThisSession { get; }
    public DateTime Now { get; }

    private static readonly ItemKind[] Kinds = [ItemKind.Service, ItemKind.ScheduledTask, ItemKind.StartupEntry, ItemKind.Shortcut, ItemKind.PathEntry, ItemKind.FirewallRule];

    /// <param name="wait">False: the slow lists are still being read when this returns, and whoever asks for one waits for that one only.</param>
    public ScanContext(World world, RulePack rules, IEnumerable<string>? neverTouch = null, IOwnership? ownership = null, IEnumerable<string>? removedThisSession = null, bool wait = true)
    {
        World = world;
        Now = world.Now();
        Rules = rules;
        Places = new Places(world.System.Folders, neverTouch);
        Judge = new Judge(Places);
        Targets = new CommandTarget(world.Files, world.System);
        Registry = new RegistryCheck(world.Registry, Targets);
        Walker = new Walker(world.Files, Places);
        Ownership = ownership ?? new NoOwnership();
        RemovedThisSession = new HashSet<string>(removedThisSession ?? [], StringComparer.OrdinalIgnoreCase);

        // Every list is read by itself and put together in the old order.
        var system = world.System;
        var programs = Task.Run(system.RunningPrograms);
        var registered = Task.Run(Registry.All);
        var sources = Task.Run(system.AppSources);
        var lists = Kinds.Select(kind => Task.Run(() => system.Entries(kind) is { } entries ? InParallel.Map(entries, ToLink) : null)).ToArray();
        _running = programs;
        _catalog = Task.Run(async () =>
        {
            // An uninstall entry whose uninstaller and folder are both gone does not mean the app is installed.
            var dead = (await registered).Where(r => r is { Place: RegistryPlaces.Place.Uninstall, Target: Presence.Missing }).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new AppCatalog([.. (await sources).Select(s => s with { Apps = [.. s.Apps.Where(a => !dead.Contains(a.Key))] })], rules.Aliases);
        });
        _links = Task.Run(async () =>
        {
            var links = new List<Link>();
            var unreadable = new HashSet<ItemKind>();
            for (var i = 0; i < Kinds.Length; i++) if (await lists[i] is { } list) links.AddRange(list); else unreadable.Add(Kinds[i]);
            links.AddRange((await registered).Select(r => new Link(r.Title, ItemKind.RegistryKey, r.Target, r.TargetPath, r.Note, null, r)));
            return new LinkList(links, [.. links.Select(l => (l, l.Path is null ? null : WinPath.Normalize(l.Path))).Where(x => x.Item2 is not null).Select(x => (x.l, x.Item2!))], unreadable);
        });
        if (!wait) return;
        _ = Running;
        _ = Catalog;
        _ = Links;
    }

    private sealed record LinkList(IReadOnlyList<Link> All, IReadOnlyList<(Link Link, string Path)> Pointing, IReadOnlySet<ItemKind> Unreadable);

    private readonly Task<IReadOnlyList<string>?> _running;
    private readonly Task<AppCatalog> _catalog;
    private readonly Task<LinkList> _links;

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
        foreach (var (l, p) in Pointing)
        {
            if (l.Target != Presence.Missing && WinPath.IsSameOrInside(p, path)) return $"The {l.KindName} “{l.Title}”";
        }
        foreach (var r in Running)
        {
            if (WinPath.Normalize(r) is { } p && WinPath.IsInside(p, path)) return $"The running program {WinPath.Name(p)}";
        }
        if (UnreadableKinds.Count > 0) return "Something in a list that could not be read";
        return RunningKnown ? null : "A program that could not be listed";
    }
}
