using System.Collections.Concurrent;
using Cleaner.Policy;

namespace Cleaner.Windows.Tests;

/// <summary>Milestone 2's gate: 10,000 simulated crashes lose nothing.</summary>
public sealed class CrashTests : IDisposable
{
    private readonly ITestOutputHelper output;
    public CrashTests(ITestOutputHelper o) { output = o; Backups.ReachTheDisk = false; }
    public void Dispose() { Backups.ReachTheDisk = true; if (Directory.Exists(Backup)) Directory.Delete(Backup, true); }

    private static readonly RulePack Rules = SignedPack.BuiltIn();
    private static readonly string Backup = Path.Combine(Path.GetTempPath(), ChangeGuard.TestFolderName, $"crash-backups-{Environment.ProcessId}");

    /// <summary>One of everything that can be cleaned without administrator rights.</summary>
    private static (FakePc Pc, FakeHands Hands) Pc()
    {
        var pc = new FakePc();
        var hands = new FakeHands(pc);
        for (var i = 0; i < 4; i++) pc.File($@"{pc.Folders.Temp}\old{i}.tmp", 50_000 + i, 60);
        for (var i = 0; i < 3; i++) pc.File($@"{pc.Local}\CrashDumps\app{i}.dmp", 90_000 + i, 60);
        pc.File(pc.Downloads + @"\report.zip", 500_000, 60, seed: "same");
        pc.File(pc.Downloads + @"\report (1).zip", 500_000, 60, seed: "same");
        pc.File(pc.Downloads + @"\photo.png", [0xFF, 0xD8, 0xFF, 1, 2, 3, 4], 60);
        pc.Program(pc.Local + @"\Fooly\bin\Fooly.exe", "Fooly", "Foo Works", 400);
        pc.File(pc.Local + @"\Fooly\data\a.dat", 10_000, 400);
        pc.File(pc.Local + @"\Fooly\b.dat", 20_000, 400);
        pc.Key(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Fooly", ("DisplayName", "Fooly"), ("Publisher", "Foo Works"), ("UninstallString", @"C:\Program Files\Fooly\uninstall.exe"), ("InstallLocation", @"C:\Program Files\Fooly"));
        pc.Key(@"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\gone.exe", ("", @"C:\Program Files\Gone\gone.exe"), ("Path", @"C:\Program Files\Gone"));
        pc.Key(@"HKCU\Software\Fooly", ("Theme", "dark"));
        pc.Key(@"HKCU\Software\Fooly\Windows\Main", ("Left", "10"));
        const string run = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
        pc.Key(run, ("Fooly", "\"C:\\Program Files\\Fooly\\Fooly.exe\" --quiet"));
        pc.Entry(ItemKind.StartupEntry, run, "Fooly", "\"C:\\Program Files\\Fooly\\Fooly.exe\" --quiet", "Fooly");
        pc.Key(@"HKCU\Environment", ("Path", @"C:\Windows;C:\Program Files\Fooly\bin;C:\Users"));
        foreach (var p in new[] { @"C:\Windows", @"C:\Program Files\Fooly\bin", @"C:\Users" }) pc.Entry(ItemKind.PathEntry, @"HKCU\Environment", p, p, "Path");
        pc.File(pc.Folders.Desktop + @"\Fooly.lnk", "link to old", 60);
        pc.Entry(ItemKind.Shortcut, pc.Folders.Desktop + @"\Fooly.lnk", "Fooly", @"C:\Program Files\Fooly\Fooly.exe");
        var moved = pc.Install("Barley", "Bar Ltd", @"C:\Program Files\Barley 2");
        pc.File(pc.Folders.Desktop + @"\Barley.lnk", "link to old", 60);
        pc.Entry(ItemKind.Shortcut, pc.Folders.Desktop + @"\Barley.lnk", "Barley", @"C:\Program Files\Barley 1\Barley.exe");
        pc.Entry(ItemKind.ScheduledTask, @"\Fooly update", "Fooly update", @"C:\Program Files\Fooly\update.exe");
        hands.TaskXml[@"\Fooly update"] = @"C:\Program Files\Fooly\update.exe";
        pc.File(pc.Profile + @"\old-video.bin", 3L << 30, 400);
        return (pc, hands);
    }

    private static ScanContext Look(FakePc pc) => new(pc.World, Rules);

    private static IReadOnlyList<PlanLine> Plan(FakePc pc)
    {
        var scan = Look(pc);
        return [.. new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart).Lines.Where(l => l.Selectable && !l.Decision.NeedsAdmin)];
    }

    /// <summary>Everything on the PC as text, so two moments can be compared.</summary>
    internal static Dictionary<string, string> Photo(FakePc pc, FakeHands hands)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in pc.Nodes.Where(n => !n.IsFolder)) d[n.Path] = $"{n.Size}|{n.Seed}|{(n.Content is null ? "" : Convert.ToHexString(n.Content))}";
        foreach (var k in pc.Keys) { d[k.Path] = "key"; foreach (var v in k.Values.Values) d[$"{k.Path}|{v.Name}"] = $"{v.Type}|{Convert.ToHexString(v.Raw)}"; }
        foreach (var t in hands.TaskXml) d["task " + t.Key] = t.Value;
        return d;
    }

    internal static string? Difference(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        foreach (var (k, v) in a) if (!b.TryGetValue(k, out var w)) return $"{k} is gone"; else if (v != w) return $"{k} changed";
        foreach (var k in b.Keys) if (!a.ContainsKey(k)) return $"{k} is new";
        return null;
    }

    [Fact]
    public void The_small_pc_offers_one_of_everything()
    {
        var (pc, _) = Pc();
        var lines = Plan(pc);
        foreach (var l in lines) output.WriteLine($"{l.Decision.Verdict} {l.Item.Kind} {l.Reason} {l.Decision.Disposal} {l.Item.Path}");
        foreach (var d in new[] { Disposal.DeleteNow, Disposal.Recycle, Disposal.BackUpAndRemove, Disposal.SaveAndRemove, Disposal.Repair }) Assert.Contains(lines, l => l.Decision.Disposal == d);
        foreach (var k in new[] { ItemKind.File, ItemKind.Folder, ItemKind.FileGroup, ItemKind.RegistryKey, ItemKind.StartupEntry, ItemKind.PathEntry, ItemKind.ScheduledTask, ItemKind.Shortcut }) Assert.Contains(lines, l => l.Item.Kind == k);
        foreach (var r in new[] { Reason.MovedTarget, Reason.WrongExtension, Reason.LooksUnneeded }) Assert.Contains(lines, l => l.Reason == r);
    }

    [Fact]
    public void Without_a_crash_everything_is_cleaned_and_undone()
    {
        var (pc, hands) = Pc();
        using var store = new Store(null, () => pc.Now);
        var before = Photo(pc, hands);
        var lines = Plan(pc);
        var cleaning = new Cleaning(store, hands, Real(), () => Look(pc), Backup);
        var report = cleaning.Run(lines);
        foreach (var l in report.Lines) output.WriteLine($"{l.State} {l.Line.Item.Path} {l.Note}");
        Assert.All(report.Lines, l => Assert.Equal(ActionState.Done, l.State));
        var caches = lines.Where(l => l.Decision.Disposal == Disposal.DeleteNow).SelectMany(l => l.Item.Members).Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var undo = cleaning.UndoRun(report.RunId, pc);
        Assert.Empty(undo.Notes);
        Assert.Null(Difference(before.Where(x => !caches.Contains(x.Key)).ToDictionary(), Photo(pc, hands)));
    }

    [Fact]
    public void A_folder_takes_what_lies_in_it_and_nothing_is_counted_twice()
    {
        var pc = new FakePc();
        var hands = new FakeHands(pc);
        var folder = pc.Profile + @"\stuff";
        pc.File(folder + @"\sub\old.bin", 3 << 20, 400);
        pc.File(folder + @"\other.bin", 2 << 20, 400);
        using var store = new Store(null, () => pc.Now);
        var scan = Look(pc);
        var (gather, items) = (new Gatherer(scan), new ItemStore());
        PlanLine Line(Item item) => new() { Item = items.Add(item), Reason = Reason.LooksUnneeded, Decision = gather.Decide(gather.Gather(item, Reason.LooksUnneeded), Reason.LooksUnneeded), Group = "requested", FoundBy = "model" };
        // The part comes first in the list, and both are ticked by hand.
        PlanLine[] lines = [Line(gather.FromFile(folder + @"\sub\old.bin", "x")!), Line(gather.FromFolder(folder, "x")!)];
        Assert.Equal("Clean 5 MB", Words.CleanButton(lines));

        var before = Photo(pc, hands);
        var cleaning = new Cleaning(store, hands, Real(), () => Look(pc), Backup);
        var report = cleaning.Run(lines);
        Assert.All(report.Lines, l => Assert.Equal((ActionState.Done, (string?)null), (l.State, l.Note)));
        Assert.Equal((5 << 20, 0L), (report.Waiting, report.FreedNow));
        Assert.DoesNotContain(pc.Nodes, n => WinPath.IsSameOrInside(n.Path, folder));
        Assert.Empty(cleaning.UndoRun(report.RunId, pc).Notes);
        Assert.Null(Difference(before, Photo(pc, hands)));

        Item Key(string path, ItemKind kind = ItemKind.RegistryKey) => new() { Kind = kind, Path = path, Title = "x" };
        Assert.True(Key(@"HKCU\Software\Fooly").Takes(Key(@"HKCU\Software\Fooly\Main")));
        Assert.True(Key(@"HKCU\Software\Fooly").Takes(Key(@"HKCU\Software\Fooly", ItemKind.RegistryValue)));
        Assert.False(Key(@"HKCU\Software\Fooly").Takes(Key(@"HKCU\Software\Fooly")));
        Assert.False(Key(@"HKCU\Software\Fooly").Takes(Key(@"HKCU\Software\Fooly2")));
    }

    /// <summary>What a clean leaves pointing at nothing was found by the next check only, and cleaned by a second click.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public void What_a_clean_leaves_pointing_at_nothing_goes_with_it(bool kept)
    {
        var pc = new FakePc();
        var hands = new FakeHands(pc);
        var folder = pc.Profile + @"\old sdk";
        pc.File(folder + @"\bin\tool.bin", 3 << 20, 400);
        // One entry was dead already. The owner did not tick it, so it stays.
        pc.Key(@"HKCU\Environment", ("Path", @"C:\Windows;" + folder + @"\bin;" + folder + @"\never there;C:\Users"));
        foreach (var p in new[] { @"C:\Windows", folder + @"\bin", folder + @"\never there", @"C:\Users" }) pc.Entry(ItemKind.PathEntry, @"HKCU\Environment", p, p, "Path");
        pc.File(pc.Folders.Desktop + @"\Old tool.lnk", "link to old", 60);
        pc.Entry(ItemKind.Shortcut, pc.Folders.Desktop + @"\Old tool.lnk", "Old tool", folder + @"\bin\tool.bin");
        using var store = new Store(null, () => pc.Now);
        var scan = Look(pc);
        var gather = new Gatherer(scan);
        var item = new ItemStore().Add(gather.FromFolder(folder, "x")!);
        var decision = gather.Decide(gather.Gather(item, Reason.LooksUnneeded), Reason.LooksUnneeded);
        // The owner reads it under the line before pressing Clean.
        Assert.Contains(decision.Checks, c => c.Text == "2 entries that point into it are removed with it");

        var before = Photo(pc, hands);
        var cleaning = new Cleaning(store, hands, Real(), () => Look(pc), Backup, mine: kept ? () => _ => null : null);
        var report = cleaning.Run([new PlanLine { Item = item, Reason = Reason.LooksUnneeded, Decision = decision, Group = "requested", FoundBy = "model" }]);
        foreach (var l in report.Lines) output.WriteLine($"{l.State} {l.Line.Item.Kind} {l.Line.Item.Path} {l.Note}");
        Assert.All(report.Lines, l => Assert.Equal(ActionState.Done, l.State));
        Assert.Equal(kept ? 0 : 2, report.Along);
        Assert.Equal(!kept, pc.Find(pc.Folders.Desktop + @"\Old tool.lnk") is null);
        var path = pc.Keys.Single(k => k.Path == @"HKCU\Environment").Values["Path"].Text!;
        Assert.Equal(!kept, !path.Contains(@"old sdk\bin", StringComparison.Ordinal));
        Assert.Contains(@"old sdk\never there", path, StringComparison.Ordinal);
        Assert.Empty(cleaning.UndoRun(report.RunId, pc).Notes);
        Assert.Null(Difference(before, Photo(pc, hands)));
    }

    private static ChangeGuard Real() => ChangeGuard.Real(@"C:\Users\ann\AppData\Local\Temp");

    [Fact]
    public void Ten_thousand_crashes_lose_nothing()
    {
        // How many places are there to pull the plug? One full run and its undo tell.
        int runSteps, undoSteps;
        IReadOnlyList<PlanLine> plan; // every one of these PCs is the same, so one scan does for all
        {
            var (pc, hands) = Pc();
            plan = Plan(pc);
            using var store = new Store(null, () => pc.Now) { OnWrite = _ => hands.Step() };
            var c = new Cleaning(store, hands, Real(), () => Look(pc), Backup);
            var id = c.Run(plan).RunId;
            runSteps = hands.Steps;
            c.UndoRun(id, pc);
            undoSteps = hands.Steps - runSteps;
        }
        output.WriteLine($"{runSteps} steps in a run, {undoSteps} in its undo");

        var problems = new ConcurrentBag<string>();
        var crashes = 0;
        var places = new ConcurrentDictionary<int, bool>();
        Parallel.For(0, 10_000, new ParallelOptions { MaxDegreeOfParallelism = 16 }, n =>
        {
            var random = new Random(n);
            var (pc, hands) = Pc();
            using var store = new Store(null, () => pc.Now) { OnWrite = _ => hands.Step() };
            var before = Photo(pc, hands);
            var lines = plan.OrderBy(_ => random.Next()).ToList();
            var caches = lines.Where(l => l.Decision.Disposal == Disposal.DeleteNow).SelectMany(l => l.Item.Members).Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var mustReturn = before.Where(x => !caches.Contains(x.Key)).ToDictionary();
            Cleaning New() => new(store, hands, Real(), () => Look(pc), Backup);
            void Bad(string what) => problems.Add($"#{n}: {what}");

            // 1. The plug is pulled somewhere in the run, sometimes at its very end.
            var at = 1 + random.Next(runSteps);
            places[at] = true;
            hands.Fuse = at;
            try { New().Run(lines); hands.Fuse = null; } catch (PowerCut) { Interlocked.Increment(ref crashes); }

            // 2. The next start labels what is unfinished. It may be cut short as well, and it changes nothing on the PC.
            var after = Photo(pc, hands);
            var changes = hands.Changes;
            if (random.Next(3) == 0) { hands.Fuse = 1 + random.Next(6); try { New().Recover(pc); hands.Fuse = null; } catch (PowerCut) { } }
            New().Recover(pc);
            if (hands.Changes != changes || Difference(after, Photo(pc, hands)) is not null) Bad("the start-up check changed something");
            if (store.Unfinished().Count > 0) Bad("something is still unfinished");
            foreach (var run in store.Runs()) foreach (var a in store.Actions(run.Id)) if (a.Disposal == Disposal.Recycle && a.State == ActionState.Failed) Bad($"{a.Path} was lost: {a.Note}");

            // 3. Everything missing is in the bin and in the journal, or was a cache file.
            var inBin = store.InBin().Select(x => x.Piece.Path).ToList();
            foreach (var path in mustReturn.Keys.Where(k => k[1] == ':' && !after.ContainsKey(k)))
                if (!inBin.Any(b => WinPath.IsSameOrInside(path, b)) && !store.Runs().SelectMany(r => store.Actions(r.Id)).Any(a => a.Disposal == Disposal.Repair && a.State == ActionState.Done && a.Path == path)) Bad($"{path} is gone and nobody knows where");

            // 4. Undo brings all of it back, even if undo itself is cut short.
            var runs = store.Runs().Select(r => r.Id).ToList();
            if (random.Next(2) == 0) { hands.Fuse = 1 + random.Next(undoSteps); try { foreach (var r in runs) New().UndoRun(r, pc); hands.Fuse = null; } catch (PowerCut) { New().Recover(pc); } }
            foreach (var r in runs) New().UndoRun(r, pc);
            var end = Photo(pc, hands).Where(x => !caches.Contains(x.Key)).ToDictionary();
            if (Difference(mustReturn, end) is { } d) Bad($"cut at {at}: after undo, {d}");
        });
        output.WriteLine($"{crashes:N0} crashes in runs, at {places.Count} of {runSteps} places, {problems.Count} problems");
        foreach (var p in problems.Order().Take(15)) output.WriteLine(p);
        Assert.Empty(problems);
        Assert.True(crashes > 9_000);
    }
}
