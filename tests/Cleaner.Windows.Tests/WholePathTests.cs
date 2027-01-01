using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Cleaner.Windows.Tests;

/// <summary>Scan, clean, crash and undo on the real disk, in a made-up user profile inside the test folder.</summary>
public class WholePathTests(ITestOutputHelper output)
{
    /// <summary>A small profile with junk and things that must stay.</summary>
    internal static void Fill(TestArea t)
    {
        for (var i = 0; i < 12; i++) t.Write($@"ann\AppData\Local\Temp\old{i}.tmp", new string('t', 3_000 + i));
        t.Write(@"ann\AppData\Local\Temp\new.tmp", "fresh", 1);
        t.Write(@"ann\AppData\Local\Temp\letter.docx", "an open mail attachment");
        for (var i = 0; i < 8; i++) t.Write($@"ann\AppData\Local\CrashDumps\app.{i}.dmp", new string('d', 4_000 + i));
        var same = new string('z', 40_000);
        t.Write(@"ann\Downloads\report.zip", same);
        t.Write(@"ann\Downloads\report (1).zip", same);
        t.Write(@"ann\Downloads\report (2).zip", same);
        File.WriteAllBytes(t.At(@"ann\Downloads\photo.png"), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4]);
        TestArea.Age(t.At(@"ann\Downloads\photo.png"), 60);
        foreach (var f in new[] { "Desktop", "Documents", "Pictures", "Videos", "Music", @"AppData\Roaming", @"AppData\LocalLow", @"AppData\Local\Programs" }) Directory.CreateDirectory(t.At("ann\\" + f));
        t.Write(@"ann\Documents\thesis.docx", "the only copy");
    }

    private static KnownFolders Move(KnownFolders f, string root) => f with
    {
        Users = root, Profile = root + @"\ann", Local = root + @"\ann\AppData\Local", LocalLow = root + @"\ann\AppData\LocalLow", Roaming = root + @"\ann\AppData\Roaming", Temp = root + @"\ann\AppData\Local\Temp",
        Desktop = root + @"\ann\Desktop", Documents = root + @"\ann\Documents", Downloads = root + @"\ann\Downloads", Pictures = root + @"\ann\Pictures", Videos = root + @"\ann\Videos", Music = root + @"\ann\Music", SyncFolders = [], OwnFolder = null,
    };

    /// <summary>Real files and a real Recycle Bin, with made-up lists of apps so that it is quick.</summary>
    internal static World Light(string root)
    {
        var pc = new FakePc();
        pc.Folders = Move(TestArea.Pc.Folders, root);
        return new World(TestArea.Pc.Files, pc, new RealPrograms(TestArea.Pc.Files), pc, pc, () => DateTime.UtcNow);
    }

    private static readonly RulePack Rules = SignedPack.BuiltIn();

    private static IReadOnlyList<PlanLine> Plan(World world)
    {
        var scan = new ScanContext(world, Rules);
        var items = new ItemStore();
        var f = world.System.Folders;
        return [.. new[] { f.Local, f.Downloads }.SelectMany(x => new Scanner(scan, new Gatherer(scan), items).Run(ScanKind.Folder, x).Lines).Where(l => l.Ticked)];
    }

    private static Cleaning New(Store store, World world, string root, Action<string>? hook = null) =>
        new(store, new RealHands(TestArea.Guard, TestArea.Pc.Files) { BetweenCheckAndChange = hook }, TestArea.Guard, () => new ScanContext(world, Rules), root + @"\backups");

    internal static SortedDictionary<string, string> Photo(string root)
    {
        var d = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(root + @"\ann", "*", SearchOption.AllDirectories)) d[f[root.Length..]] = File.GetLastWriteTimeUtc(f).Ticks + "|" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)));
        return d;
    }

    [Fact]
    public void Clean_undo_empty_with_everything_real()
    {
        using var t = new TestArea();
        Fill(t);
        var system = new RealSystem(null, f => Move(f, t.Folder));
        using var store = new Store(t.At(@"data\unhaunt.db"));
        var before = Photo(t.Folder);
        var lines = Plan(system.World);
        foreach (var l in lines) output.WriteLine($"{l.Item.Kind} {l.Reason} {l.Decision.Disposal} {l.Item.Path} {l.Item.Files}");
        Assert.Equal(["caches", "diagnostics", "duplicates", "duplicates", "repairs"], lines.Select(l => l.Group).Order());

        var cleaning = New(store, system.World, t.Folder);
        Assert.True(cleaning.WouldChange(lines));
        var r = cleaning.Run(lines);
        foreach (var l in r.Lines) output.WriteLine($"{l.State} {l.Line.Item.Title}: {l.Note}");
        Assert.All(r.Lines, l => Assert.Equal(ActionState.Done, l.State));
        Assert.True(r is { Preview: false, FreedNow: > 30_000, Waiting: > 100_000 });
        var after = Photo(t.Folder).Keys;
        foreach (var kept in new[] { @"\ann\AppData\Local\Temp\new.tmp", @"\ann\AppData\Local\Temp\letter.docx", @"\ann\Documents\thesis.docx", @"\ann\Downloads\report.zip", @"\ann\Downloads\photo.jpg" }) Assert.Contains(kept, after);
        Assert.Equal(5, after.Count);
        Assert.Equal((10, r.Waiting), cleaning.Waiting(t.Files));

        // Undo one group, then the rest.
        Assert.Equal(2, cleaning.UndoGroup(r.RunId, "duplicates", t.Files).Restored);
        var rest = cleaning.UndoRun(r.RunId, t.Files);
        Assert.Empty(rest.Notes);
        Assert.Equal(before.Where(x => !x.Key.Contains(@"Temp\old")), Photo(t.Folder));
        Assert.Equal(0, cleaning.UndoRun(r.RunId, t.Files).Restored);
        Assert.Equal((0, 0L), cleaning.Waiting(t.Files));

        // Clean again and empty only what this app put in the bin.
        var again = cleaning.Run(Plan(system.World));
        var mine = store.InBin().Select(x => x.Piece.BinPath!).ToList();
        Assert.Equal(10, mine.Count);
        Assert.Equal(again.Waiting, cleaning.EmptyOurs(t.Files).Bytes);
        Assert.All(mine, b => Assert.False(File.Exists(b) || File.Exists(RecycleBin.InfoFile(b))));
        Assert.Equal(0, cleaning.UndoRun(again.RunId, t.Files).Restored - 1); // only the renamed photo can still go back
    }

    /// <summary>The owner may also empty the bin, or take things out of it, without Unhaunt.</summary>
    [Fact]
    public void What_happens_to_the_bin_in_File_Explorer_is_noticed()
    {
        using var t = new TestArea();
        Fill(t);
        var system = new RealSystem(null, f => Move(f, t.Folder));
        using var store = new Store(t.At(@"data\unhaunt.db"));
        var cleaning = New(store, system.World, t.Folder);
        var r = cleaning.Run(Plan(system.World));
        long freed = store.SoFar().Freed;
        Assert.Equal(r.FreedNow, freed);
        void Empty(Piece p) { File.Delete(RecycleBin.InfoFile(p.BinPath!)!); File.Delete(p.BinPath!); }

        // One duplicate is emptied, and an app makes a new file at its place. The other one is put back.
        var twins = store.Actions(r.RunId).Where(a => a.Group == "duplicates").ToList();
        var (lost, back) = (Assert.Single(store.Pieces(twins[0].Id)), Assert.Single(store.Pieces(twins[1].Id)));
        Empty(lost);
        File.WriteAllText(lost.Path, "new");
        File.SetCreationTimeUtc(lost.Path, DateTime.UtcNow.AddMinutes(1)); // Windows gives a file made within 15 seconds the age of the old one
        File.Move(back.BinPath!, back.Path);
        File.Delete(RecycleBin.InfoFile(back.BinPath!)!);
        // Of a group of files, one is put back, and later the rest is emptied.
        var group = store.Actions(r.RunId).Single(a => a.Group == "diagnostics");
        var parts = store.Pieces(group.Id);
        Assert.True(parts.Count > 2);
        File.Move(parts[0].BinPath!, parts[0].Path);

        Assert.Equal((parts.Count - 1, parts.Skip(1).Sum(p => p.Size)), cleaning.Waiting(t.Files));
        Assert.Equal((ActionState.Emptied, false), (store.Action(twins[0].Id)!.State, store.Action(twins[0].Id)!.CanUndo));
        Assert.Equal(ActionState.Undone, store.Action(twins[1].Id)!.State);
        Assert.Equal(ActionState.Done, store.Action(group.Id)!.State);
        Assert.Equal(freed + lost.Size, store.SoFar().Freed);

        foreach (var p in parts.Skip(1)) Empty(p);
        Assert.Equal((0, 0L), cleaning.Waiting(t.Files));
        Assert.Equal((ActionState.Undone, $"1 put back, {parts.Count - 1} emptied from the Recycle Bin"), (store.Action(group.Id)!.State, store.Action(group.Id)!.Note));
        Assert.Equal(freed + lost.Size + parts.Skip(1).Sum(p => p.Size), store.SoFar().Freed);
        Assert.Equal(2, store.Undos(DateTime.UnixEpoch).Count); // putting back counts, whoever does it
        File.Delete(RecycleBin.InfoFile(parts[0].BinPath!)!);
    }

    [Fact]
    public void A_cache_the_model_found_goes_to_the_bin_file_by_file_and_comes_back()
    {
        using var t = new TestArea();
        Fill(t);
        for (var i = 0; i < 5; i++) t.Write($@"ann\Studio\Shader Cache\part{i}\old{i}.bin", new string('c', 5_000 + i));
        t.Write(@"ann\Studio\Shader Cache\part0\new.bin", "made today", 0);
        var world = Light(t.Folder);
        var scan = new ScanContext(world, Rules);
        var gather = new Gatherer(scan);
        var items = new ItemStore();
        var folder = items.Add(gather.FromFolder(t.At(@"ann\Studio\Shader Cache"), "Studio")!);
        var box = new Cleaner.Agent.Toolbox(scan, gather, items, new Cleaner.Agent.Redactor(world.System.Folders, [], null), new ScanResult { Kind = ScanKind.Smart, State = world.System.State(), Cases = [new Case("c_0001", folder, "Studio")] }, false, Cleaner.Agent.Clearance.Full);
        var line = Assert.Single(box.Run(new Cleaner.Agent.ToolCall { Tool = Cleaner.Agent.Tools.Get("recycle"), Items = [folder.Id], Reason = Reason.RebuildableCache, Explain = "Copies it makes again.", Learned = "x" }).Lines);
        Assert.Equal((ItemKind.FileGroup, 5, false, Disposal.Recycle), (line.Item.Kind, line.Item.Members.Count, line.Ticked, line.Decision.Disposal));

        // The owner ticks it. One of the files is used again after the scan, so it stays as well.
        var before = Photo(t.Folder);
        File.SetLastWriteTimeUtc(t.At(@"ann\Studio\Shader Cache\part4\old4.bin"), DateTime.UtcNow);
        using var store = new Store(t.At(@"data\unhaunt.db"));
        var cleaning = New(store, world, t.Folder);
        var r = cleaning.Run([line]);
        var done = Assert.Single(r.Lines);
        output.WriteLine($"{done.State}, {done.Bytes} bytes. {done.Note}");
        Assert.Equal((ActionState.Done, true, 0L), (done.State, done.InBin, r.FreedNow));
        var left = Photo(t.Folder).Keys;
        Assert.Equal(before.Keys.Except(Enumerable.Range(0, 4).Select(i => $@"\ann\Studio\Shader Cache\part{i}\old{i}.bin"), StringComparer.OrdinalIgnoreCase), left);
        Assert.Equal(4, cleaning.UndoRun(r.RunId, t.Files).Restored);
        Assert.Equal(before.Keys, Photo(t.Folder).Keys);
        Assert.Equal(before[@"\ann\Studio\Shader Cache\part0\old0.bin"], Photo(t.Folder)[@"\ann\Studio\Shader Cache\part0\old0.bin"]);
    }

    [Fact]
    public void Real_plans_outside_the_test_area_only_preview()
    {
        using var t = new TestArea();
        using var store = new Store(null);
        var world = TestArea.Pc.World;
        var scan = new ScanContext(world, Rules);
        var lines = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Folder, world.System.Folders.Local + @"\CrashDumps").Lines;
        var hands = new NoHands();
        var c = new Cleaning(store, hands, TestArea.Guard, () => scan, t.At("backups"));
        var made = new PlanLine { Item = new Item { Kind = ItemKind.RegistryKey, Path = @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\x.exe", Title = "x" }, Reason = Reason.DeadRegistryEntry, Decision = new Decision { Verdict = Verdict.Proven, Disposal = Disposal.BackUpAndRemove, Why = "" } };
        var r = c.Run([.. lines, made]);
        Assert.True(r.Preview);
        Assert.Empty(store.Runs());
    }

    /// <summary>Any call is a failure.</summary>
    private sealed class NoHands : IHands
    {
        private static T Never<T>() => throw new Xunit.Sdk.XunitException("A preview tried to change something");
        public IReadOnlyList<HandResult> Recycle(IReadOnlyList<FileEntry> seen, CancellationToken stop) => Never<IReadOnlyList<HandResult>>();
        public IReadOnlyList<HandResult> Delete(IReadOnlyList<FileEntry> seen, CancellationToken stop) => Never<IReadOnlyList<HandResult>>();
        public HandResult Rename(FileEntry seen, string newPath) => Never<HandResult>();
        public HandResult MoveBack(string binPath, string original, string to) => Never<HandResult>();
        public string? FindInBin(string original, DateTime since) => Never<string>();
        public HandResult Purge(string binPath, string original) => Never<HandResult>();
        public AccessRights? ReadRights(string path) => Never<AccessRights>();
        public HandResult CloseRights(string binPath, string original) => Never<HandResult>();
        public HandResult SetRights(string path, string original, AccessRights rights) => Never<HandResult>();
        public KeyBackup? ReadKey(string key) => Never<KeyBackup>();
        public HandResult DeleteKey(KeyBackup expected) => Never<HandResult>();
        public HandResult RestoreKey(KeyBackup backup) => Never<HandResult>();
        public HandResult DeleteValue(string key, ValueBackup expected) => Never<HandResult>();
        public HandResult ChangeValue(string key, ValueBackup? expected, ValueBackup value) => Never<HandResult>();
        public HandResult Repoint(FileEntry seen, string newTarget) => Never<HandResult>();
        public HandResult PutBack(string path, byte[] expected, byte[] content) => Never<HandResult>();
        public HandResult RemovePackage(string fullName) => throw new NotSupportedException();
        public string? ReadTask(string path) => Never<string>();
        public HandResult DeleteTask(string path, string expectedXml) => Never<HandResult>();
        public HandResult RestoreTask(string path, string xml) => Never<HandResult>();
    }

    [Fact]
    public void A_full_bin_makes_things_your_call_instead_of_pushing_others_out()
    {
        using var t = new TestArea();
        Fill(t);
        var world = Light(t.Folder);
        ((FakePc)world.System).Room = 90_000; // the crash dumps and one of the two duplicates
        using var store = new Store(null);
        var scan = new ScanContext(world, Rules);
        var copies = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Folder, world.System.Folders.Downloads).Lines.Where(l => l.Reason == Reason.ExactDuplicate).ToList();
        Assert.Equal(2, copies.Count(l => l.Ticked)); // both fit: 80,000 bytes
        ((FakePc)world.System).Room = 50_000;
        Assert.Equal((1, 1), (BinFit.Apply(copies, world.System).Count(l => l.Ticked), BinFit.Apply(copies, world.System).Count(l => l.Decision is { Verdict: Verdict.YourCall, Why: BinFit.Why })));

        // Even a plan made while there was room stops when there is none any more.
        var cleaning = New(store, world, t.Folder);
        var r = cleaning.Run(copies);
        Assert.Equal(40_000, r.Waiting);
        Assert.Equal(BinFit.Why, Assert.Single(r.Lines, l => l.State == ActionState.Skipped).Note);
        Assert.Equal(1, cleaning.UndoRun(r.RunId, t.Files).Restored);
    }

    // ---- Processes that are really killed -----------------------------------------------------------------------

    private const string Probe = "UNHAUNT_CRASH_PROBE";

    /// <summary>When started as a victim, this program cleans the given folder and kills itself on the way.</summary>
    [ModuleInitializer]
    internal static void Victim()
    {
        if (Environment.GetEnvironmentVariable(Probe) is not { Length: > 0 } order) return;
        var parts = order.Split('|'); // folder | step to die at (0: never) | milliseconds after the first change (0: never)
        int left = int.Parse(parts[1]), wait = int.Parse(parts[2]);
        void Step(string _)
        {
            if (wait > 0) { var ms = wait; wait = 0; new Thread(() => { Thread.Sleep(ms); Process.GetCurrentProcess().Kill(); }).Start(); }
            if (left > 0 && --left == 0) Process.GetCurrentProcess().Kill();
        }
        var world = Light(parts[0]);
        var plan = Plan(world);
        using var store = new Store(parts[0] + @"\data\unhaunt.db") { OnWrite = Step };
        New(store, world, parts[0], Step).Run(plan);
        Environment.Exit(7);
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2), InlineData(3)]
    public void A_killed_clean_loses_nothing(int part)
    {
        var results = new System.Collections.Concurrent.ConcurrentBag<string>();
        int killed = 0;
        Parallel.For(0, 12, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
        {
            var n = part * 12 + i;
            using var t = new TestArea();
            Fill(t);
            var before = Photo(t.Folder);
            // Two in three die at a counted step, the others after some milliseconds, wherever that is.
            var order = n % 3 < 2 ? $"{t.Folder}|{1 + n}|0" : $"{t.Folder}|0|{1 + n * 5}";
            using (var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, Environment = { [Probe] = order } })!)
            {
                Assert.True(p.WaitForExit(60_000));
                if (p.ExitCode != 7) Interlocked.Increment(ref killed);
            }
            using var store = new Store(t.At(@"data\unhaunt.db"));
            var world = Light(t.Folder);
            var cleaning = New(store, world, t.Folder);
            var after = Photo(t.Folder);
            cleaning.Recover(t.Files);
            if (!after.SequenceEqual(Photo(t.Folder))) results.Add($"{order}: the start-up check changed files");
            if (store.Unfinished().Count > 0) results.Add($"{order}: something is unfinished");
            foreach (var run in store.Runs()) foreach (var note in cleaning.UndoRun(run.Id, t.Files).Notes) results.Add($"{order}: {note}");
            var end = Photo(t.Folder);
            foreach (var (path, content) in before.Where(x => !x.Key.Contains(@"Temp\old"))) if (end.GetValueOrDefault(path) != content) results.Add($"{order}: {path} did not come back");
        });
        output.WriteLine($"{killed} of 12 were killed on the way");
        Assert.Empty(results);
        Assert.True(killed >= 8);
    }
}
