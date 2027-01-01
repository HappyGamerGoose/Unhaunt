using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Engine;
using Cleaner.Executor;
using Cleaner.Windows;

namespace Cleaner.Desk;

/// <summary>A scan and what it saw grow, since when.</summary>
public sealed record LookResult(ScanContext Context, ItemStore Items, ScanResult Result, string? Grew, IReadOnlyList<GrowthLine> Growth, DateTime? Since);

public sealed class AlreadyOpenException() : IOException("Unhaunt is already open.");

/// <summary>Everything the window can do. One per data folder, held by a lock file.</summary>
public sealed class Session : IDisposable
{
    private readonly FileStream _lock;
    private readonly RulePack _rules = SignedPack.BuiltIn();
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);

    public Home Home { get; }
    public World World { get; }
    public Store Store { get; }
    public Cleaning Cleaning { get; }
    public IHands Hands { get; }
    public ITraces Traces { get; }
    public Settings Settings { get; private set; }
    public IFiles Files => World.Files;
    /// <summary>True in every copy that is not installed, and in every run with --preview.</summary>
    public bool Preview => !Home.Guard.RealCleaning;
    /// <summary>What an interrupted run left in the journal, for one line on the first screen.</summary>
    public IReadOnlyList<JournalAction> Interrupted { get; }

    /// <summary>The model of the user, if there is one.</summary>
    public ModelDesk Model { get; }
    public TrackedInstalls Installs { get; }

    public ItemStore Items { get; private set; } = new();
    public ScanContext? Context { get; private set; }
    public ScanResult? Last { get; private set; }
    public string? Grew { get; private set; }

    public Session(Home home, World? world = null, IHands? hands = null, ITraces? traces = null)
    {
        Home = home;
        Directory.CreateDirectory(home.Data);
        try { _lock = new FileStream(Path.Combine(home.Data, "open.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { throw new AlreadyOpenException(); }
        World = world ?? new RealSystem(home.Root).World;
        // Without its notes the app cannot run. Whoever tries again must not find this try in the way.
        try { Store = new Store(home.Database, () => World.Now()); }
        catch { _lock.Dispose(); throw; }
        Traces = traces ?? new RealTraces(home.IsTest);
        Hands = hands ?? new RealHands(home.Guard, (RealFiles)World.Files);
        Cleaning = new Cleaning(Store, Hands, home.Guard, () => Fresh(wait: false), home.Backups, () => { var (helper, why) = HelperClient.Start(Environment.ProcessPath!); return (helper, why); }, Mine);
        Settings = Store.Get<Settings>("settings") ?? new Settings();
        Model = new ModelDesk(this);
        Installs = new TrackedInstalls(this);
        Interrupted = Cleaning.Recover(World.Files);
        Cleaning.DropOld();
    }

    public void Save(Settings settings)
    {
        Store.Set("settings", settings);
        Settings = settings;
    }

    /// <summary>Folders the user named, and everything they or the model with their word decided to keep.</summary>
    private IEnumerable<string> NeverTouch => Settings.NeverTouch.Concat(Store.Keeps().Select(k => k.Place).Where(p => WinPath.Normalize(p) is not null));

    public ScanContext Fresh() => Fresh(true);
    private ScanContext Fresh(bool wait) => new(World, _rules, NeverTouch, Store, Removed(), wait);
    private HashSet<string> Removed() { lock (_removed) return new(_removed, StringComparer.OrdinalIgnoreCase); }

    public SystemState State() => World.System.State();

    // ---- Scan ---------------------------------------------------------------------------------------------------

    public ScanResult Scan(ScanKind kind, string? folder = null, Action<ScanProgress>? progress = null, Action<PlanLine>? found = null, CancellationToken stop = default)
    {
        using var _ = Work();
        var l = LookQuietly(kind, folder, progress, found, stop);
        (Context, Items, Last, Grew, Growth) = (l.Context, l.Items, l.Result, l.Grew, l.Growth);
        return l.Result;
    }

    private int _working;
    /// <summary>The window is scanning, cleaning or talking to the model. Autopilot waits.</summary>
    public bool Working => Volatile.Read(ref _working) > 0;
    public IDisposable Work() { Interlocked.Increment(ref _working); return new Done(() => Interlocked.Decrement(ref _working)); }
    private sealed class Done(Action done) : IDisposable { private Action? _done = done; public void Dispose() => Interlocked.Exchange(ref _done, null)?.Invoke(); }

    /// <summary>The window is gone, and its plan with it.</summary>
    public void Forget()
    {
        (Context, Items, Last, Grew, Growth) = (null, new(), null, null, []);
        GiveBack();
    }

    /// <summary>A scan that leaves the plan in the window alone.</summary>
    public LookResult LookQuietly(ScanKind kind, string? folder = null, Action<ScanProgress>? progress = null, Action<PlanLine>? found = null, CancellationToken stop = default)
    {
        var context = Fresh(wait: false); // caches need no list of apps, so nobody waits for one
        var items = new ItemStore();
        var mine = Mine();
        var result = new Scanner(context, new Gatherer(context), items, progress, found is null ? null : l => { if (mine(l) is { } line) found(line); }).Run(kind, folder, stop);
        var kept = Kept();
        result = result with { Lines = [.. result.Lines.Select(mine).OfType<PlanLine>()], Cases = [.. result.Cases.Where(c => !IsKept(kept, c.Item))] };
        if (result.Owned.Count > 0) Store.Remember(result.Owned.Select(o => (o.Place, o.App, o.Publisher)));
        var (grew, growth, since) = kind == ScanKind.Smart && result.Map is { } map ? CompareSizes(context, map) : (null, [], null);
        GiveBack();
        return new LookResult(context, items, result, grew, growth, since);
    }

    /// <summary>A scan reads the whole drive. What it needed on the way goes back to Windows at once, not whenever .NET feels like it.</summary>
    public static void GiveBack()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public IReadOnlyList<GrowthLine> Growth { get; private set; } = [];

    private (string? Grew, IReadOnlyList<GrowthLine> Growth, DateTime? Since) CompareSizes(ScanContext context, DriveMap map)
    {
        var now = World.Now();
        var root = World.System.Folders.SystemDrive;
        (string?, IReadOnlyList<GrowthLine>, DateTime?) answer = (null, [], null);
        if (Store.SizesBefore(now.AddDays(-7)) is { } old && now - old.Taken > TimeSpan.FromHours(20))
        {
            string? Owner(string f) => context.Catalog.OwnerOf(f)?.Name ?? Store.SeenBefore(f)?.App ?? context.Catalog.AliasOf(WinPath.Name(f));
            var growth = Engine.Growth.Compare(old.Folders, map.Folders, Owner);
            answer = (Words.Grew(root, old.Taken, now, map.Folders.GetValueOrDefault(root) - old.Folders.GetValueOrDefault(root), growth), growth, old.Taken);
        }
        Store.SaveSizes(map.Folders);
        return answer;
    }

    // ---- Clean, undo, the bin -----------------------------------------------------------------------------------

    public RunReport Clean(IReadOnlyList<PlanLine> lines, Action<string>? say = null, CancellationToken stop = default)
    {
        using var _ = Work();
        return Cleaning.Run(lines, "click", say, stop);
    }

    public (int Items, long Bytes) Waiting() => Cleaning.Waiting(Files);

    /// <summary>"Keep this" on any line: no scan offers it again.</summary>
    public void Keep(Item item) => Store.Keep(PlaceOf(item), $"Keep {item.Title}");

    /// <summary>Many startup entries share one key, and all parts of PATH share one value. Keeping one says nothing about the others.</summary>
    private static string PlaceOf(Item i) => i.IsOnDisk ? i.Path : i.Kind == ItemKind.PathEntry && i.Entry is { } e ? $"{i.Path}|{e.Command}" : i.ValueName is { } v ? $"{i.Path}|{v}" : i.Path;
    private HashSet<string> Kept() => Store.Keeps().Select(k => k.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private static bool IsKept(HashSet<string> kept, Item i) => kept.Count > 0 && (kept.Contains(PlaceOf(i)) || kept.Contains(i.Path));

    /// <summary>
    /// What the user decided before, put on a new line, whoever found it. Null when they keep this item.
    /// "One undo turns that kind of item back to 'your call'."
    /// </summary>
    public Func<PlanLine, PlanLine?> Mine()
    {
        var undone = Store.Undos(DateTime.UnixEpoch).Select(u => u.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = Kept();
        return l => IsKept(kept, l.Item) ? null : l.Decision.Verdict != Verdict.Proven || !undone.Contains(l.Item.RuleId ?? l.Group) ? l
            : l with { Decision = l.Decision with { Verdict = Verdict.YourCall, Why = "You put one of these back before, so this is your call" } };
    }

    // ---- Autopilot ----------------------------------------------------------------------------------------------

    /// <summary>Raised after the switch moved, on whatever thread moved it.</summary>
    public event Action? AutopilotChanged;

    /// <summary>Only an installed copy starts with Windows, and only while autopilot is on.</summary>
    public void SetAutopilot(bool on, string? note = null)
    {
        Save(Settings with { Autopilot = on, AutopilotSince = on ? World.Now() : Settings.AutopilotSince, AutopilotNote = note });
        if (Home is { Installed: true, IsTest: false })
        {
            try { Traces.StartWithWindows(on ? Path.Combine(Home.Root, "current", "Unhaunt.exe") : null); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Security.SecurityException) { } // it still works while the app is open
        }
        AutopilotChanged?.Invoke();
    }

    /// <summary>"Three undos in a week turn autopilot off."</summary>
    public bool TooManyUndos(DateTime now)
    {
        var week = now.AddDays(-7);
        return Store.Undos(week > Settings.AutopilotSince ? week : Settings.AutopilotSince).Count >= 3;
    }

    // ---- Apps ---------------------------------------------------------------------------------------------------

    public IReadOnlyList<AppLine> Apps() => AppList.From(World.System.AppSources(), LastUse.Read(World.Registry, World.System.Folders));

    public bool IsInstalled(InstalledApp app) => World.System.AppSources().Any(s => s.Failed || s.Apps.Any(a => a.Key == app.Key));

    /// <summary>The 7-day rule does not hold for the folders of an app that was uninstalled in this session.</summary>
    public void WasRemoved(InstalledApp app) => WasRemoved(app.Name);
    public void WasRemoved(string app) { lock (_removed) _removed.Add(app); }

    /// <summary>The last scan knows what is installed, but the app may be open for weeks. After a while it looks again.</summary>
    public Origin Who(string path) => WhoPutThisHere.Explain(Context is { } c && World.Now() - c.Now < TimeSpan.FromMinutes(10) ? c : Fresh(), path);

    // ---- Uninstalling this app ----------------------------------------------------------------------------------

    /// <summary>All registry backups. The helper keeps its own beside those of the app, and the .reg files in there work without Unhaunt too.</summary>
    public IReadOnlyList<string> BackupFiles => [.. new[] { Home.Backups, Path.Combine(Home.Backups, "admin") }.Where(Directory.Exists).SelectMany(Directory.GetFiles)];

    /// <summary>Copies the registry backups where they survive the uninstall. Returns the new folder, or null when there are none.</summary>
    public string? SaveBackups(string documents)
    {
        var files = BackupFiles;
        if (files.Count == 0) return null;
        var to = Path.Combine(documents, "Unhaunt registry backups");
        Directory.CreateDirectory(to);
        foreach (var f in files) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), overwrite: true);
        return to;
    }

    public void Dispose()
    {
        Model.Dispose();
        Store.Dispose();
        _lock.Dispose();
    }
}
