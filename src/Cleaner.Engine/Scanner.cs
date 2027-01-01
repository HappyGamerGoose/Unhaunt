using Cleaner.Core;
using Cleaner.Policy;

namespace Cleaner.Engine;

public sealed record ScanProgress(string Step, int Lines, long Bytes);

/// <summary>The seven stages that shrink a PC to a short plan. No model is involved, and nothing is changed.</summary>
public sealed class Scanner(ScanContext scan, Gatherer gather, ItemStore items, Action<ScanProgress>? progress = null, Action<PlanLine>? found = null)
{
    private readonly World _w = scan.World;
    private readonly KnownFolders _f = scan.Places.Folders;
    private readonly List<PlanLine> _lines = [];
    private readonly List<string> _notes = [];
    private readonly List<OwnedPlace> _owned = [];
    private readonly List<(Item Item, string Area)> _unexplained = [];
    private readonly Dictionary<string, long> _ruled = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removedApps = new(StringComparer.OrdinalIgnoreCase);

    public ScanResult Run(ScanKind kind, string? folder = null, CancellationToken stop = default)
    {
        Say("Checking the drive");
        var state = _w.System.State();
        if (state.DriveFailing == Presence.Found)
        {
            return new ScanResult { Kind = kind, State = state, DriveFailing = true, Notes = ["Windows expects this drive to fail. Back up your files now. Unhaunt will not clean it."] };
        }

        DriveMap? map = null;
        // The whole drive is measured beside everything else, at low priority. Nothing that is found before depends on it.
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var waiting = false;
        var measured = kind != ScanKind.Smart ? null : Task.Run(() => DriveMap.Build(_w.Files, _f.SystemDrive, p => WinPath.Same(p, WinPath.Combine(_f.Windows, "WinSxS")) || WinPath.Same(p, _f.SystemDrive + "$Recycle.Bin"), leave.Token,
            n => { if (Volatile.Read(ref waiting)) Say($"Measuring folders, {n:N0} files so far"); }), CancellationToken.None);
        try
        {
        if (kind == ScanKind.Folder)
        {
            if (folder is null || WinPath.Normalize(folder) is not { } path) throw new ArgumentException("Pick a folder on this PC.");
            FolderScan(path, stop);
        }
        else
        {
            RuleItems(stop);
            Downloads(_f.Downloads, stop);
            if (kind == ScanKind.Smart)
            {
                LeftoverFolders(stop);
                RegistryItems(stop);
                Entries(stop);
                WindowsJobs();
                Say("Measuring folders");
                Volatile.Write(ref waiting, true);
                map = measured!.GetAwaiter().GetResult();
                Projects(map.DependencyFolders, stop);
                LargeItems(map.LargeFiles);
            }
        }
        }
        finally
        {
            if (map is null && measured is not null) { leave.Cancel(); ((IAsyncResult)measured).AsyncWaitHandle.WaitOne(); _ = measured.Exception; }
        }

        _notes.InsertRange(0, scan.Catalog.FailedSources.Select(source => $"The list of {source} apps could not be read, so no leftovers are proven this time"));
        var cases = _unexplained.Where(u => !_taken.Contains(u.Item.Path) && !Ruled(u.Item) && (kind == ScanKind.Folder || u.Item.Size >= WorthAsking)).OrderByDescending(u => u.Item.Size).ToList();
        return new ScanResult
        {
            Folders = map is null ? [] : Overview.Of(scan, map, _lines, [.. cases.Select(c => c.Item)], _ruled),
            Kind = kind, Folder = folder, State = state, Lines = BinFit.Apply(_lines, _w.System), Notes = _notes, Owned = _owned, Map = map,
            Cases = [.. cases.Select((c, i) => new Case($"c_{i + 1:0000}", c.Item, c.Area))],
        };
    }

    /// <summary>Below this, a folder nobody can explain simply stays. It is worth neither a question to the owner nor a model's time.</summary>
    private const long WorthAsking = 5L << 20;

    /// <summary>A folder that is mostly a cache some rule knows needs no explaining, even when nothing in it is old enough to go.</summary>
    private bool Ruled(Item item) => _ruled.Any(r => WinPath.IsSameOrInside(item.Path, r.Key)) || _ruled.Where(r => WinPath.IsInside(r.Key, item.Path)).Sum(r => r.Value) > item.Size * 9 / 10;

    private void Say(string step) => progress?.Invoke(new ScanProgress(step, _lines.Count, _lines.Where(l => l.Ticked).Sum(l => l.Item.Size)));

    /// <summary>Everything goes through the judge. What it blocks never reaches the plan.</summary>
    private Decision? Propose(Item? item, Reason reason, string group, string explain, bool onlyProven = false, Facts? facts = null)
    {
        if (item is null || _taken.Contains(Key(item))) return null;
        var decision = gather.Decide(facts ?? gather.Gather(item, reason), reason);
        if (decision.Verdict == Verdict.Blocked || (onlyProven && decision.Verdict != Verdict.Proven)) return decision;
        _taken.Add(Key(item));
        var line = new PlanLine { Item = items.Add(item), Reason = reason, Decision = decision, Group = group, Explain = explain, FoundBy = reason is Reason.RebuildableCache or Reason.OldDiagnosticFile ? "rules" : "engine" };
        _lines.Add(line);
        found?.Invoke(line);
        return decision;
    }

    private static string Key(Item i) => i.Kind switch
    {
        ItemKind.FileGroup => $"{i.Path}|{i.RuleId}",
        ItemKind.PathEntry => $"{i.Path}|{i.Entry?.Command}",
        _ when i.ValueName is not null => $"{i.Path}|{i.ValueName}",
        _ => i.Path,
    };

    // ---- 5. Match rules -----------------------------------------------------------------------------------------

    private void RuleItems(CancellationToken stop)
    {
        // One look per folder, several at once. The plan is made from them in the order of the rules.
        var places = Places(_ => true);
        var last = "";
        Say("Looking at caches");
        foreach (var look in InParallel.InOrder(places, p => Look(p.Rule, p.Reason, p.Folder, stop), stop))
        {
            if (last != (last = look.Rule.Title)) Say($"Looking at {last}");
            Take(look);
        }
    }

    private List<(Rule Rule, Reason Reason, string Folder)> Places(Func<string, bool> which) =>
        [.. InParallel.Map([.. scan.Rules.Rules.Where(r => r.ParsedReason is not null && !r.ExpiredAt(scan.Now))], r => RuleFolders.Expand(r, scan).Where(which).Select(f => (r, r.ParsedReason!.Value, f)).ToList(), atLeast: 2).SelectMany(p => p)];

    private sealed record RuleLook(Rule Rule, Reason Reason, string Folder, long Size, IReadOnlyList<string> Notes, Item? Item, Facts? Facts);

    private void Take(RuleLook look)
    {
        _ruled[look.Folder] = look.Size;
        _notes.AddRange(look.Notes);
        Propose(look.Item, look.Reason, look.Reason == Reason.RebuildableCache ? "caches" : "diagnostics", look.Rule.Title, onlyProven: true, look.Facts);
    }

    /// <summary>Everything there is to know about one folder of a rule. It only looks, and adds to nothing.</summary>
    private RuleLook Look(Rule rule, Reason reason, string folder, CancellationToken stop)
    {
        var members = new List<FileEntry>();
        var notes = new List<string>();
        var names = rule.Files.Split('|');
        var strict = rule.KeepPersonal || scan.Places.IsStrictPlace(folder);
        var oldEnough = scan.Now - TimeSpan.FromDays(rule.MinAgeDays);
        var report = scan.Walker.Walk(folder, reason, members.Add, stop, e =>
            e.NewestUtc <= oldEnough && !e.IsCloudOnly && RuleFolders.NameFits(WinPath.Name(e.Path), names)
            && ProtectedTypes.Personal(e, strict) is null && scan.Places.WhyProtected(e.Path, false, reason) is null);
        RuleLook Nothing() => new(rule, reason, folder, report.Size, notes, null, null);
        if (members.Count == 0) return Nothing();
        // "A folder that holds one of these at any depth is blocked whole": each folder directly inside counts on its own.
        if (report.Protected is { } why && members.RemoveAll(m => report.ProtectedChildren.Contains(WinPath.ChildOf(m.Path, folder)!)) > 0)
            notes.Add($"Part of {rule.Title} was left alone, because it contains {why}");
        if (members.Count == 0) return Nothing();
        if (rule.Owner.Count > 0 && scan.IsRunning(rule.Owner) != Presence.Missing)
        {
            notes.Add($"{rule.Title} was left alone, because {rule.Owner[0]} is open");
            return Nothing();
        }
        var ready = gather.Ready(members, stop);
        if (ready.Count == 0) return Nothing();
        var item = Gatherer.FromGroup(folder, rule.Title, ready, rule.Id);
        return Nothing() with { Item = item, Facts = gather.Gather(item, reason) };
    }

    // ---- Downloads: duplicates, setup files, unpacked archives --------------------------------------------------

    private void Downloads(string folder, CancellationToken stop)
    {
        Say("Comparing downloads");
        var all = new List<FileEntry>();
        scan.Walker.Walk(folder, Reason.LooksUnneeded, e => { if (!e.IsCloudOnly && e.Size > 0) all.Add(e); }, stop);

        if (WinPath.IsSameOrInside(folder, _f.Downloads))
        {
            foreach (var same in all.Where(e => e.Size >= 10_000).GroupBy(e => e.Size).Where(g => g.Count() > 1))
            {
                foreach (var twins in same.GroupBy(e => Ends(e.Path, e.Size)).Where(g => g.Key is not null && g.Count() > 1))
                {
                    stop.ThrowIfCancellationRequested();
                    // The copy with the shortest name is the original: "report.zip" stays, "report (1).zip" goes.
                    var ordered = twins.OrderBy(e => WinPath.Name(e.Path).Length).ThenBy(e => e.CreatedUtc).ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
                    foreach (var copy in ordered.Skip(1))
                    {
                        var item = gather.FromFile(copy.Path, "Downloads");
                        if (item is null || item.Kind != ItemKind.File) continue;
                        item = item with { Companion = ordered[0].Path };
                        var facts = gather.Gather(item, Reason.ExactDuplicate);
                        if (facts.Duplicate is not { FullHashesMatch: true, KeptCopyOpens: true }) continue;
                        Propose(item, Reason.ExactDuplicate, "duplicates", $"The same file as {WinPath.Name(ordered[0].Path)}");
                    }
                }
            }
        }

        foreach (var e in all)
        {
            stop.ThrowIfCancellationRequested();
            var ext = WinPath.Extension(e.Path);
            if (ext is ".exe" or ".msi") Propose(gather.FromFile(e.Path, "Downloads"), Reason.InstallerAlreadyInstalled, "setup", "The setup file of an app that is installed", onlyProven: true);
            else if (ext == ".zip")
            {
                var beside = e.Path[..^4];
                foreach (var target in new[] { beside, WinPath.Combine(beside, WinPath.Name(beside)) })
                {
                    if (_w.Files.Stat(target) is not { IsFolder: true, IsLink: false }) continue;
                    if (Propose(gather.FromFile(e.Path, "Downloads") is { } zip ? zip with { Companion = target } : null, Reason.ExtractedArchive, "setup",
                        $"Already unpacked into {WinPath.Name(target)}", onlyProven: true)?.Verdict == Verdict.Proven) break;
                }
            }
        }
        FixNames(all);
    }

    /// <summary>Size, first and last 64 KB. The whole file is only compared when these agree.</summary>
    private string? Ends(string path, long size)
    {
        var head = _w.Files.ReadHead(path, 65_536);
        var tail = size > 65_536 ? _w.Files.ReadTail(path, 65_536) : [];
        return head is null || tail is null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. head, .. tail]));
    }

    private void FixNames(List<FileEntry> files)
    {
        foreach (var e in files)
        {
            if (Repairs.UsableNames(e.Path) is [var usable])
                Propose(gather.FromFile(e.Path, "Repairs") is { } i ? i with { Repair = new RepairPlan(usable, $"Rename it to {usable}") } : null, Reason.UnusableName, "repairs", "Windows cannot open this name", onlyProven: true);
            else if (Repairs.RightNames(scan, e.Path) is [var right])
                Propose(gather.FromFile(e.Path, "Repairs") is { } i ? i with { Repair = new RepairPlan(right, $"Rename it to {right}") } : null, Reason.WrongExtension, "repairs", "The file is another type than its name says", onlyProven: true);
        }
    }

    // ---- Leftovers of removed apps ------------------------------------------------------------------------------

    private void LeftoverFolders(CancellationToken stop)
    {
        (string? Root, string Area)[] roots =
        [
            (_f.Local, "AppData"), (WinPath.Combine(_f.Local, "Programs"), "AppData"), (_f.LocalLow, "AppData"), (_f.Roaming, "AppData"),
            (_f.ProgramData, "ProgramData"), (_f.ProgramFiles, "Program Files"), (_f.ProgramFilesX86, "Program Files"),
        ];
        var children = new List<(string Path, string Area)>();
        foreach (var (root, area) in roots)
        {
            if (root is null || _w.Files.List(root) is not { } all) continue;
            children.AddRange(all.Where(c => c is { IsFolder: true, IsLink: false } && !roots.Any(r => r.Root is not null && WinPath.Same(r.Root, c.Path))).Select(c => (c.Path, area)));
        }
        gather.Prepare([.. children.Select(c => c.Path).Where(NeedsLook)], p => Say($"Checking who owns {WinPath.Name(p)}"), stop);
        foreach (var (child, area) in children)
        {
            stop.ThrowIfCancellationRequested();
            Examine(child, area, mayDescend: true, stop);
        }
    }

    private InstalledApp? Owner(string path, string name, string full) =>
        scan.Catalog.OwnerOf(path) ?? scan.Catalog.Apps.FirstOrDefault(a => scan.Catalog.SameApp(a.Name, name) || scan.Catalog.SameApp(a.Name, full));

    /// <summary>Folders of installed apps and protected ones need no walk.</summary>
    private bool NeedsLook(string path) =>
        scan.Places.WhyProtected(path, true, Reason.LeftoverOfRemovedApp) is null && Owner(path, WinPath.Name(path), WinPath.Name(path)) is null;

    private void Examine(string path, string area, bool mayDescend, CancellationToken stop)
    {
        if (_taken.Contains(path) || scan.Places.WhyProtected(path, true, Reason.LeftoverOfRemovedApp) is not null) return;
        var name = WinPath.Name(path);
        var parent = WinPath.Parent(path)!;
        var full = mayDescend ? name : $"{WinPath.Name(parent)} {name}";

        // Installed apps keep their folders. Remember who owns them, so a later scan can prove a leftover.
        var owner = Owner(path, name, full);
        if (owner is not null)
        {
            if (!WinPath.IsInside(WinPath.Normalize(owner.InstallFolder?.TrimEnd('\\')) ?? "", path)) _owned.Add(new OwnedPlace(path, owner.Name, owner.Publisher));
            else if (mayDescend) Descend(path, area, stop);
            return;
        }

        // A folder that only holds folders is usually a maker's: look at each app in it.
        if (mayDescend && _w.Files.List(path) is { Count: > 0 and <= 40 } inside && inside.All(e => e.IsFolder)
            && (inside.Count > 1 || scan.Catalog.FindPublisher(name) is not null))
        {
            var before = _lines.Count;
            var whole = Leftover(path, area, onlyProven: true);
            if (whole?.Verdict != Verdict.Proven && _lines.Count == before) Descend(path, area, stop);
            // Clearly from a removed app, but not proven, and nothing in it was either: then at least show it.
            if (whole?.Verdict == Verdict.YourCall && _lines.Count == before) Leftover(path, area, onlyProven: false, orUnexplained: false);
            return;
        }
        Leftover(path, area, onlyProven: false);
    }

    private void Descend(string path, string area, CancellationToken stop)
    {
        foreach (var e in (_w.Files.List(path) ?? []).Where(e => e is { IsFolder: true, IsLink: false })) Examine(e.Path, area, mayDescend: false, stop);
    }

    private Decision? Leftover(string path, string area, bool onlyProven, bool orUnexplained = true)
    {
        if (gather.FromFolder(path, area) is not { } item) return null;
        var facts = gather.Gather(item, Reason.LeftoverOfRemovedApp);
        var app = facts.Leftover!.App;
        item = item with { AppName = app };
        var decision = gather.Decide(facts with { Item = item }, Reason.LeftoverOfRemovedApp, shown: false); // Propose looks at the rights
        if (decision.Verdict == Verdict.Blocked) return decision;
        var families = facts.Leftover.Clues.Select(c => c.Family).Distinct().Count();
        // Two clues and a removed app, but with saves or databases inside: that is worth showing, unticked.
        var clearly = families >= 2 && facts.Leftover is { StillInstalled: null, SamePublisherInstalled: null, WorkingLink: null, AppListsComplete: true };
        // A tracked install saw the installer make this folder. That alone proves nothing, but the user asked to be told.
        clearly |= facts.Leftover is { StillInstalled: null, SamePublisherInstalled: null, WorkingLink: null, AppListsComplete: true } && scan.Ownership.InstalledBy(path) is not null;
        if (decision.Verdict == Verdict.Proven || (clearly && !onlyProven))
        {
            _removedApps.Add(app);
            Propose(item, Reason.LeftoverOfRemovedApp, "leftovers", $"{app} is no longer installed");
        }
        else if (!onlyProven && orUnexplained && facts.Leftover.StillInstalled is null && item.Files > 0)
        {
            _unexplained.Add((items.Add(item), area));
        }
        return decision;
    }

    // ---- Registry, services, tasks, startup, shortcuts ----------------------------------------------------------

    private void RegistryItems(CancellationToken stop)
    {
        Say("Checking registry entries");
        foreach (var link in scan.Links.Where(l => l.Registry is not null && l.Target == Presence.Missing))
        {
            stop.ThrowIfCancellationRequested();
            if (link.Registry!.Place == RegistryPlaces.Place.Uninstall) _removedApps.Add(link.Title);
            Propose(gather.FromRegistry(link.Registry), Reason.DeadRegistryEntry, "registry", $"Points at {link.Path}, which does not exist", onlyProven: true);
        }

        foreach (var hive in new[] { "HKCU", "HKLM", "HKLM32" })
        {
            foreach (var publisher in _w.Registry.Open(hive + @"\Software")?.SubKeys ?? [])
            {
                stop.ThrowIfCancellationRequested();
                var key = $@"{hive}\Software\{publisher}";
                if (RegistryPlaces.WhyProtected(key, null, Reason.LeftoverOfRemovedApp) is not null || _w.Registry.Open(key) is not { IsLink: false } k) continue;
                AppKey(key, publisher);
                foreach (var product in k.SubKeys.Take(200)) AppKey($@"{key}\{product}", $"{publisher} {product}", product);
            }
        }
    }

    private void AppKey(string key, params string[] names)
    {
        if (scan.Catalog.Apps.FirstOrDefault(a => names.Any(n => scan.Catalog.SameApp(a.Name, n))) is { } app) { _owned.Add(new OwnedPlace(key, app.Name, app.Publisher)); return; }
        if (!names.Any(n => _removedApps.Any(r => scan.Catalog.SameApp(r, n))) && scan.Ownership.SeenBefore(key) is null && scan.Ownership.InstalledBy(key) is null) return;
        Propose(gather.FromKey(key, names[^1]) is { } i ? i with { AppName = names[0] } : null, Reason.LeftoverOfRemovedApp, "registry", $"Settings of {names[^1]}, which is no longer installed", onlyProven: true);
    }

    private void Entries(CancellationToken stop)
    {
        Say("Checking services, tasks and shortcuts");
        foreach (var kind in scan.UnreadableKinds) _notes.Add($"The list of {kind.Snake().Replace('_', ' ')}s could not be read");
        foreach (var link in scan.Links.Where(l => l.Entry is not null && l.Target == Presence.Missing))
        {
            stop.ThrowIfCancellationRequested();
            if (gather.FromEntry(link.Entry!) is not { } item) continue;
            if (item.Kind == ItemKind.Shortcut && Repairs.MovedTargets(scan, item) is [var moved])
            {
                Propose(item with { Repair = new RepairPlan(moved, $"Point it at {moved}") }, Reason.MovedTarget, "repairs", $"{link.Title} moved to {moved}", onlyProven: true);
                continue;
            }
            Propose(item, Reason.DeadSystemEntry, "entries", $"This {link.KindName} points at {link.Path}, which does not exist", onlyProven: true);
        }
    }

    private void WindowsJobs()
    {
        foreach (var job in Cleaner.Engine.WindowsJobs.All)
        {
            if (!job.Offer(scan, out var size)) continue;
            Propose(new Item { Kind = ItemKind.WindowsJob, Path = job.Id.Snake(), Title = job.Title, Job = job.Id, Area = "Windows", Size = size }, Reason.WindowsJob, job.Id.Snake(), job.Explain);
        }
    }

    // ---- Developer leftovers and large files --------------------------------------------------------------------

    private void Projects(IEnumerable<string> folders, CancellationToken stop)
    {
        Say("Looking for idle projects");
        foreach (var path in folders.Where(p => WinPath.IsInside(p, _f.Profile) && !WinPath.IsInside(p, WinPath.Combine(_f.Profile, "AppData"))))
        {
            stop.ThrowIfCancellationRequested();
            var marker = DeveloperFolders.Known[WinPath.Name(path)];
            var root = WinPath.Parent(path)!;
            if (marker.Length > 0 && _w.Files.Exists(WinPath.Combine(root, marker)) != Presence.Found) continue;
            // An idle project only: anything edited in the last 90 days is not worth a question.
            if (_w.Files.List(root) is not { } top || top.Where(e => !WinPath.Same(e.Path, path)).Select(e => e.ChangedUtc).DefaultIfEmpty(DateTime.MaxValue).Max() > scan.Now - Limits.IdleProjectAge) continue;
            if (gather.FromFolder(path, "Projects") is not { Size: > 20_000_000 } item) continue;
            var named = item with { Title = $"{WinPath.Name(root)}\\{WinPath.Name(path)}" };
            // The newest change may lie deep inside the project, and a tool's own folder is nobody's project.
            var facts = gather.Gather(named, Reason.IdleProjectDependencies);
            if (!Judge.Holds(facts, Reason.IdleProjectDependencies, scan.Now)) continue;
            Propose(named, Reason.IdleProjectDependencies, "projects", $"Downloaded parts of the project {WinPath.Name(root)}", facts: facts);
        }
    }

    private void LargeItems(IEnumerable<FileEntry> files)
    {
        var old = scan.Now - TimeSpan.FromDays(180);
        foreach (var e in files.Where(e => WinPath.IsInside(e.Path, _f.Profile) && !WinPath.IsInside(e.Path, WinPath.Combine(_f.Profile, "AppData")) && e.NewestUtc < old))
        {
            Propose(gather.FromFile(e.Path, "Large files"), Reason.LooksUnneeded, "large", $"Not changed since {e.NewestUtc:MMMM yyyy}");
        }
    }

    // ---- One folder ---------------------------------------------------------------------------------------------

    private void FolderScan(string path, CancellationToken stop)
    {
        if (_w.Files.Stat(path) is not { IsFolder: true }) throw new ArgumentException("That folder could not be opened.");
        if (!_w.System.IsFixedDrive(path[..3])) throw new ArgumentException("Drives without a Recycle Bin, such as USB sticks and network drives, are not scanned.");
        foreach (var look in InParallel.InOrder(Places(f => WinPath.IsSameOrInside(f, path)), p => Look(p.Rule, p.Reason, p.Folder, stop), stop)) Take(look);
        Downloads(path, stop);
        var map = DriveMap.Build(_w.Files, path, _ => false, stop);
        Projects(map.DependencyFolders, stop);
        LargeItems(map.LargeFiles);

        string?[] appRoots = [_f.Local, _f.LocalLow, _f.Roaming, _f.ProgramData, _f.ProgramFiles, _f.ProgramFilesX86, WinPath.Combine(_f.Local, "Programs")];
        if (appRoots.OfType<string>().Any(r => WinPath.IsInside(path, r))) Examine(path, "Folder", mayDescend: true, stop);
        else if (appRoots.OfType<string>().Any(r => WinPath.Same(path, r)))
            foreach (var e in (_w.Files.List(path) ?? []).Where(e => e is { IsFolder: true, IsLink: false })) Examine(e.Path, "Folder", mayDescend: true, stop);
        else if (scan.Places.WhyProtected(path, true, Reason.LooksUnneeded) is null && gather.FromFolder(path, "Folder") is { } item) _unexplained.Add((items.Add(item), "Folder"));
    }
}
