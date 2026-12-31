using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Cleaner.Helper;
using Cleaner.Policy;

namespace Cleaner.Windows.Tests;

/// <summary>What the helper's administrator side did, on a PC made of memory. Windows' tools are only written down.</summary>
public sealed class FakeAdmin(FakePc pc, FakeHands hands) : IAdminHands
{
    public ConcurrentQueue<string> Log { get; } = [];
    public Dictionary<string, bool> Services { get; } = new() { ["wuauserv"] = true, ["bits"] = false };
    public int Code { get; set; }
    public Exception? Breaks { get; set; }
    private const string Root = @"HKLM\SYSTEM\CurrentControlSet\Services\";

    public int Run(AdminTool tool, string? driver = null, string? folder = null)
    {
        var (file, arguments) = AdminTools.Command(tool, @"C:\Windows\System32", driver, folder);
        Log.Enqueue($"{file} {string.Join(' ', arguments)}");
        if (tool == AdminTool.DriverExport && Code == 0) File.WriteAllText(Path.Combine(folder!, "driver.inf"), "a driver");
        return Code;
    }

    public bool? IsRunning(string service) => Services.TryGetValue(service, out var r) ? r : null;
    public HandResult Stop(string service) { Log.Enqueue("stop " + service); if (Breaks is { } b) throw b; Services[service] = false; return HandResult.Ok(); }
    public HandResult Start(string service) { Log.Enqueue("start " + service); Services[service] = true; return HandResult.Ok(); }

    public HandResult DeleteService(string name, KeyBackup backup)
    {
        Log.Enqueue("delete service " + name);
        pc.SystemEntries.RemoveAll(e => e.Kind == ItemKind.Service && e.Location == name);
        return hands.DeleteKey(backup);
    }

    public HandResult RestoreService(string name, KeyBackup backup)
    {
        pc.Entry(ItemKind.Service, name, name, new RegValue("", 1, backup.Values.First(v => v.Name == "ImagePath").Data).Text!, admin: true);
        return hands.RestoreKey(backup);
    }

    public FirewallBackup? ReadFirewallRule(string id) => pc.SystemEntries.FirstOrDefault(e => e.Kind == ItemKind.FirewallRule && e.Location == id) is { } e ? new FirewallBackup(id, new Dictionary<string, string?> { ["Name"] = e.Title, ["ApplicationName"] = e.Command }, new Dictionary<string, int> { ["Direction"] = 1 }) : null;
    public HandResult DeleteFirewallRule(FirewallBackup expected) { Log.Enqueue("delete firewall rule " + expected.Id); pc.SystemEntries.RemoveAll(e => e.Location == expected.Id); return HandResult.Ok(); }
    public HandResult RestoreFirewallRule(FirewallBackup b) { pc.Entry(ItemKind.FirewallRule, b.Id, b.Texts["Name"]!, b.Texts["ApplicationName"]!, admin: true); return HandResult.Ok(); }
    public void RestorePoint(string text) => Log.Enqueue("restore point");
}

/// <summary>Milestone 5's gate: a hostile program cannot misuse the helper.</summary>
public sealed class HelperTests : IDisposable
{
    private static readonly RulePack Rules = SignedPack.BuiltIn();
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private readonly ITestOutputHelper output;
    private readonly TestArea _area = new();

    public HelperTests(ITestOutputHelper o) { output = o; Backups.ReachTheDisk = false; }
    public void Dispose() { Backups.ReachTheDisk = true; _area.Dispose(); }

    private static ChangeGuard Real() => ChangeGuard.Real(@"C:\Users\ann\AppData\Local\Temp");

    /// <summary>A PC with one of every administrator item.</summary>
    private static (FakePc Pc, FakeHands Hands, FakeAdmin Admin) Pc()
    {
        var pc = new FakePc();
        var hands = new FakeHands(pc);
        const string gone = @"C:\Program Files\Fooly\";
        // ProgramData holds what is left of an app that was removed.
        pc.Program(@"C:\ProgramData\Fooly\tools\helper.exe", "Fooly", "Foo Works", 400);
        pc.File(@"C:\ProgramData\Fooly\data\a.dat", 10_000, 400);
        pc.Key(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Fooly", ("DisplayName", "Fooly"), ("Publisher", "Foo Works"), ("UninstallString", gone + "uninstall.exe"), ("InstallLocation", gone.TrimEnd('\\')));
        pc.Key(@"HKLM\Software\Microsoft\Windows\CurrentVersion\App Paths\gone.exe", ("", @"C:\Program Files\Gone\gone.exe"));
        const string run = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run";
        pc.Key(run, ("Fooly", $"\"{gone}Fooly.exe\""));
        pc.Entry(ItemKind.StartupEntry, run, "Fooly", $"\"{gone}Fooly.exe\"", "Fooly", admin: true);
        const string path = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
        pc.Key(path, ("Path", @"C:\Windows;C:\Program Files\Fooly\bin"));
        foreach (var p in new[] { @"C:\Windows", @"C:\Program Files\Fooly\bin" }) pc.Entry(ItemKind.PathEntry, path, p, p, "Path", admin: true);
        var service = pc.Key(@"HKLM\SYSTEM\CurrentControlSet\Services\FoolySvc", ("ImagePath", $"\"{gone}service.exe\""), ("ObjectName", "LocalSystem"));
        service.Values["Type"] = RegValue.FromNumber("Type", 16);
        pc.Entry(ItemKind.Service, "FoolySvc", "Fooly service", $"\"{gone}service.exe\"", admin: true);
        pc.Entry(ItemKind.FirewallRule, "{1111}", "Fooly", gone + "Fooly.exe", admin: true);
        pc.Entry(ItemKind.ScheduledTask, @"\Fooly update", "Fooly update", gone + "update.exe", admin: true);
        hands.TaskXml[@"\Fooly update"] = gone + "update.exe";
        pc.File(pc.Folders.CommonStartMenu + @"\Programs\Fooly.lnk", "link to old", 60);
        pc.Entry(ItemKind.Shortcut, pc.Folders.CommonStartMenu + @"\Programs\Fooly.lnk", "Fooly", gone + "Fooly.exe", admin: true);
        // Windows' own jobs.
        pc.File(@"C:\Windows\MEMORY.DMP", 900_000_000, 60);
        pc.File(@"C:\Windows\Minidump\a.dmp", 2_000_000, 60);
        pc.File(@"C:\Windows\SoftwareDistribution\Download\x\y.cab", 400_000_000, 60);
        pc.File(@"C:\hiberfil.sys", 8L << 30, 1);
        Driver(pc, "oem1.inf", "disp.inf", 1, used: false);
        Driver(pc, "oem2.inf", "disp.inf", 2, used: true);
        Driver(pc, "oem3.inf", "sound.inf", 1, used: false); // the only one of its kind: it stays
        return (pc, hands, new FakeAdmin(pc, hands));
    }

    private static readonly Guid Display = new("4d36e968-e325-11ce-bfc1-08002be10318");

    private static void Driver(FakePc pc, string oem, string inf, int version, bool used, string maker = "Maker")
    {
        const string db = @"HKLM\SYSTEM\DriverDatabase\";
        var folder = $"{inf}_amd64_{oem}";
        pc.Key(db + @"DriverInfFiles\" + oem).Values[""] = new RegValue("", RegValue.MultiSz, Encoding.Unicode.GetBytes(folder + "\0\0"));
        var blob = new byte[48];
        Display.TryWriteBytes(blob.AsSpan(8));
        BitConverter.TryWriteBytes(blob.AsSpan(24), new DateTime(2024, 1, version, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc());
        BitConverter.TryWriteBytes(blob.AsSpan(32), (ulong)version << 48);
        var k = pc.Key(db + @"DriverPackages\" + folder, ("InfName", inf), ("Provider", maker));
        k.Values["Version"] = new RegValue("Version", RegValue.Binary, blob);
        k.Values["FileSize"] = RegValue.FromNumber("FileSize", 50_000_000);
        if (used) pc.Key($@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{{{Display}}}\000{version}", ("InfPath", oem));
        else pc.Key($@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{{{Display}}}");
    }

    private Vault MyVault => new(_area.At("backups"), Me, [Me]);

    private HelperServer Server(FakePc pc, IHands hands, IAdminHands admin, ChangeGuard? guard = null, Vault? vault = null) =>
        new(pc.World, () => new ScanContext(pc.World, Rules), guard ?? Real(), hands, admin, vault ?? MyVault, closedToUser: pc.OnlyAdmins);

    /// <summary>The helper at the other end of a real pipe, as in the app, but inside this test.</summary>
    private sealed class Line : IHelper
    {
        private readonly NamedPipeServerStream _app;
        private readonly NamedPipeClientStream _helper;
        private readonly Task _serving;
        public Line(HelperServer server, TimeSpan? patience = null)
        {
            var name = "unhaunt-" + Guid.NewGuid().ToString("N");
            _app = HelperClient.NewLine(name);
            _helper = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            _helper.Connect(5000);
            _app.WaitForConnection();
            _serving = Task.Run(() => server.Serve(_helper, patience ?? TimeSpan.FromSeconds(30), default));
        }
        public Stream App => _app;
        public Task Serving => _serving;
        public HelperAnswer Ask(HelperAsk ask)
        {
            Wire.Send(_app, ask);
            return Wire.Receive<HelperAnswer>(_app, Wire.LongestAnswer, default).GetAwaiter().GetResult()!;
        }
        public void Dispose() { try { Wire.Send(_app, new HelperAsk { Op = HelperOp.Bye }); } catch (IOException) { } _serving.Wait(TimeSpan.FromSeconds(10)); _app.Dispose(); _helper.Dispose(); }
    }

    private static IReadOnlyList<PlanLine> AdminPlan(FakePc pc)
    {
        var scan = new ScanContext(pc.World, Rules);
        return [.. new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart).Lines.Where(l => l.Decision.NeedsAdmin && l.Selectable)];
    }

    // ---- It does its work ---------------------------------------------------------------------------------------

    [Fact]
    public void Administrator_items_are_cleaned_by_the_helper_and_come_back()
    {
        var (pc, hands, admin) = Pc();
        using var store = new Store(null, () => pc.Now);
        var before = CrashTests.Photo(pc, hands);
        var entries = pc.SystemEntries.Select(e => $"{e.Kind} {e.Location} {e.Command}").Order().ToList();
        hands.Rights[@"C:\ProgramData\Fooly"] = "only for some people";
        var lines = AdminPlan(pc);
        foreach (var k in new[] { ItemKind.Folder, ItemKind.RegistryKey, ItemKind.StartupEntry, ItemKind.PathEntry, ItemKind.Service, ItemKind.FirewallRule, ItemKind.ScheduledTask, ItemKind.Shortcut, ItemKind.WindowsJob }) Assert.Contains(lines, l => l.Item.Kind == k);
        var started = 0;
        var cleaning = new Cleaning(store, hands, Real(), () => new ScanContext(pc.World, Rules), _area.At("app-backups"), () => { started++; return (new Line(Server(pc, hands, admin)), null); });

        var report = cleaning.Run(lines);
        foreach (var l in report.Lines) output.WriteLine($"{l.State} {l.Line.Item.Kind} {l.Line.Item.Path} {l.Note} {l.Bytes:N0}");
        foreach (var l in admin.Log) output.WriteLine("  " + l);
        Assert.Equal(1, started);
        Assert.All(report.Lines, l => Assert.Equal(ActionState.Done, l.State));
        Assert.Equal(new HashSet<string>
        {
            "restore point", "delete service FoolySvc", "delete firewall rule {1111}", "stop wuauserv", "stop bits", "start wuauserv", "start bits",
            @"C:\Windows\System32\dism.exe /Online /Cleanup-Image /StartComponentCleanup", @"C:\Windows\System32\powercfg.exe /hibernate off", @"C:\Windows\System32\pnputil.exe /delete-driver oem1.inf",
        }, admin.Log.Where(l => !l.Contains("/export-driver")).ToHashSet());
        Assert.Single(admin.Log, l => l == "restore point");
        Assert.Single(admin.Log, l => l.StartsWith(@"C:\Windows\System32\pnputil.exe /export-driver oem1.inf " + _area.At(@"backups\admin\")));
        Assert.Null(pc.Find(@"C:\Windows\MEMORY.DMP"));
        Assert.NotNull(pc.Find(@"C:\Windows\SoftwareDistribution\Download"));
        Assert.Null(pc.Find(@"C:\Windows\SoftwareDistribution\Download\x\y.cab"));

        var undo = cleaning.UndoRun(report.RunId, pc);
        Assert.Empty(undo.Notes);
        // In the bin everything belonged to the user. Back in its place it must not.
        Assert.Equal((@"C:\ProgramData\Fooly", "only for some people"), Assert.Single(hands.Rights.Select(r => (r.Key, r.Value))));
        Assert.Equal(2, started); // one yes for the clean, and one for the whole undo
        var after = CrashTests.Photo(pc, hands);
        Assert.Null(CrashTests.Difference(before.Where(b => !b.Key.Contains(@"\Download\")).ToDictionary(), after));
        Assert.Equal(entries, pc.SystemEntries.Select(e => $"{e.Kind} {e.Location} {e.Command}").Order().ToList());
        Assert.Contains(@"C:\Windows\System32\powercfg.exe /hibernate on", admin.Log);
        Assert.Contains(admin.Log, l => l.Contains("/add-driver") && l.EndsWith("/install"));
    }

    /// <summary>The owner's case: 3.4 GB of models in their own profile, loaded once by a program that ran as administrator.</summary>
    [Fact]
    public void A_folder_of_the_users_own_with_files_for_administrators_goes_through_the_helper()
    {
        var pc = new FakePc();
        var hands = new FakeHands(pc);
        foreach (var name in new[] { "datalab", "mine" }) for (var i = 0; i < 3; i++) pc.File($@"{pc.Local}\{name}\Cache\models\m{i}.safetensors", 900_000_000, 180);
        pc.Find($@"{pc.Local}\datalab\Cache\models\m1.safetensors")!.AdminOnly = true;
        var before = CrashTests.Photo(pc, hands);
        PlanLine Line(string name)
        {
            var scan = new ScanContext(pc.World, Rules);
            var gather = new Gatherer(scan);
            var item = new ItemStore().Add(gather.FromFolder($@"{pc.Local}\{name}")!);
            return new PlanLine { Item = item, Reason = Reason.LooksUnneeded, Decision = gather.Decide(gather.Gather(item, Reason.LooksUnneeded), Reason.LooksUnneeded) };
        }
        var (theirs, mine) = (Line("datalab"), Line("mine"));
        Assert.Equal((Verdict.YourCall, true, true), (theirs.Decision.Verdict, theirs.Selectable, theirs.Decision.NeedsAdmin));
        Assert.Equal((Verdict.YourCall, false), (mine.Decision.Verdict, mine.Decision.NeedsAdmin));
        Assert.StartsWith("1 ticked item needs administrator rights", Words.AdminHint([theirs, mine]));

        // The app's own hands never touch it: it would only be refused by Windows.
        var own = new FakeHands(pc);
        using var store = new Store(null, () => pc.Now);
        var admin = new FakeAdmin(pc, hands);
        var cleaning = Cleaner(pc, own, store, () => (new Line(Server(pc, hands, admin)), null));
        var report = cleaning.Run([theirs]);
        Assert.Equal((ActionState.Done, (string?)null), (report.Lines[0].State, report.Lines[0].Note));
        Assert.Equal(2_700_000_000, report.Waiting);
        Assert.Equal(0, own.Changes);
        Assert.Null(pc.Find($@"{pc.Local}\datalab"));
        Assert.Empty(cleaning.UndoRun(report.RunId, pc).Notes);
        Assert.Null(CrashTests.Difference(before, CrashTests.Photo(pc, hands)));

        // What the user can remove alone is still not the helper's work, and it does not believe the app about it.
        var answer = Server(pc, hands, admin).Answer(new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.Folder, Path = mine.Item.Path, Reason = Reason.LooksUnneeded });
        Assert.Equal((false, "This does not need an administrator"), (answer.Ok, answer.Why));
        // Closed after the scan: it stays, and the reason is said.
        pc.Find($@"{pc.Local}\mine\Cache\models\m0.safetensors")!.AdminOnly = true;
        Assert.Equal("Windows now wants an administrator for this. Scan again", cleaning.Run([mine]).Lines[0].Note);
    }

    private Cleaning Cleaner(FakePc pc, IHands hands, Store store, Func<(IHelper?, string?)> start) => new(store, hands, Real(), () => new ScanContext(pc.World, Rules), _area.At("backups"), start);

    /// <summary>Edge has the same files under several names. A folder of them is no leftover, frees nothing, and Edge has it open.</summary>
    [Fact]
    public void Files_that_an_installed_app_uses_too_are_never_offered()
    {
        var pc = new FakePc();
        const string edge = @"C:\Program Files (x86)\Microsoft\Edge\Application", core = @"C:\Program Files (x86)\Microsoft\EdgeCore\Optimized";
        pc.Install("Microsoft Edge", "Microsoft Corporation", edge);
        pc.File(edge + @"\159\msedge.dll", 380_000_000, 30);
        pc.File(core + @"\msedge.dll", 380_000_000, 30);
        pc.File(core + @"\resources.pak", 40_000_000, 30);
        Decision Judged(string folder = core)
        {
            var gather = new Gatherer(new ScanContext(pc.World, Rules));
            var item = new ItemStore().Add(gather.FromFolder(folder)!);
            return gather.Decide(gather.Gather(item, Reason.LeftoverOfRemovedApp), Reason.LeftoverOfRemovedApp);
        }
        Assert.Equal(Verdict.YourCall, Judged().Verdict); // a copy of its own would be the owner's call
        var dll = pc.Find(core + @"\msedge.dll")!;
        dll.Flags |= FileFlags.HardLinked;
        dll.Twins = [edge + @"\159\msedge.dll"];
        Assert.Equal((Verdict.Blocked, "It belongs to Microsoft Edge, which is installed. Uninstall the app instead"), (Judged().Verdict, Judged().Why));
        // Other names inside the folder itself, or somewhere no app is, change nothing.
        dll.Twins = [core + @"\copy.dll", @"D:\somewhere\msedge.dll"];
        Assert.Equal(Verdict.YourCall, Judged().Verdict);
        // A folder of nothing but language files, as Edge keeps them under several names too.
        pc.File(edge + @"\159\Locales\de.pak", 4_000_000, 30);
        var pak = pc.File(core + @"\Locales\de.pak", 4_000_000, 30);
        pak.Flags |= FileFlags.HardLinked;
        pak.Twins = [edge + @"\159\Locales\de.pak"];
        Assert.Equal(Verdict.Blocked, Judged(core + @"\Locales").Verdict);
        // The helper finds it out itself.
        dll.Twins = [edge + @"\159\msedge.dll"];
        var hands = new FakeHands(pc);
        var answer = Server(pc, hands, new FakeAdmin(pc, hands)).Answer(new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.Folder, Path = core, Reason = Reason.LeftoverOfRemovedApp });
        Assert.Equal((false, 0), (answer.Ok, hands.Changes));
    }

    [Fact]
    public void A_no_to_windows_leaves_only_the_administrator_items()
    {
        var (pc, hands, _) = Pc();
        var junk = pc.Folders.Temp + @"\old.tmp";
        pc.File(junk, 5_000_000, 60);
        using var store = new Store(null, () => pc.Now);
        var asked = 0;
        var scan = new ScanContext(pc.World, Rules);
        var lines = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart).Lines.Where(l => l.Ticked).ToList();
        var report = Cleaner(pc, hands, store, () => { asked++; return (null, "You said no to Windows"); }).Run(lines);
        Assert.Equal(1, asked);
        Assert.Null(pc.Find(junk));
        Assert.Equal(lines, report.Lines.Select(l => l.Line)); // in the order of the plan, whatever was done first
        foreach (var l in report.Lines) Assert.Equal(l.Line.Decision.NeedsAdmin ? (ActionState.Skipped, "You said no to Windows") : (ActionState.Done, l.Note), (l.State, l.Note));
        Assert.Contains(report.Lines, l => l.Line.Decision.NeedsAdmin);
    }

    [Fact]
    public void One_item_that_breaks_does_not_end_the_clean()
    {
        var (pc, hands, admin) = Pc();
        pc.File(pc.Folders.Temp + @"\old.tmp", 5_000_000, 60);
        const string bad = @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\broken.exe";
        pc.Key(bad, ("", @"C:\Program Files\Broken\broken.exe"));
        using var store = new Store(null, () => pc.Now);
        var scan = new ScanContext(pc.World, Rules);
        var lines = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart).Lines.Where(l => l.Ticked).ToList();
        Assert.Contains(lines, l => l.Item.Path == bad);
        pc.Breaks = p => p == bad ? new System.ComponentModel.Win32Exception(1016) : null;
        var report = Cleaner(pc, hands, store, () => (new Line(Server(pc, hands, admin)), null)).Run(lines);
        Assert.Equal(lines.Count, report.Lines.Count);
        Assert.False(report.Stopped);
        var left = Assert.Single(report.Lines, l => l.State != ActionState.Done);
        Assert.Equal((bad, true), (left.Line.Item.Path, left.Note is { Length: > 0 }));
        Assert.NotNull(store.Runs()[0].Finished);
    }

    [Fact]
    public void What_is_not_certain_any_more_stays()
    {
        var pc = new FakePc();
        var hands = new FakeHands(pc);
        var folder = pc.Local + @"\Something";
        pc.File(folder + @"\a.bin", 5_000_000, 400);
        var scan = new ScanContext(pc.World, Rules);
        var item = new ItemStore().Add(new Gatherer(scan).FromFolder(folder)!);
        var line = new PlanLine { Item = item, Reason = Reason.LooksUnneeded, Group = "suggested", Decision = new Decision { Verdict = Verdict.Proven, Disposal = Disposal.Recycle, Why = "" } };
        using var store = new Store(null, () => pc.Now);
        var report = Assert.Single(Cleaner(pc, hands, store, () => (null, null)).Run([line]).Lines);
        Assert.Equal(ActionState.Skipped, report.State);
        Assert.StartsWith("No longer certain", report.Note);
        Assert.NotNull(pc.Find(folder + @"\a.bin"));
    }

    /// <summary>The bin belongs to the user, so any program of theirs can put something else into it. An administrator must not carry that back.</summary>
    [Fact]
    public void What_was_swapped_in_the_bin_does_not_come_back_into_an_administrators_place()
    {
        var (pc, hands, admin) = Pc();
        using var store = new Store(null, () => pc.Now);
        var cleaning = Cleaner(pc, hands, store, () => (new Line(Server(pc, hands, admin)), null));
        var lines = AdminPlan(pc).Where(l => l.Item.Job == WindowsJobId.CrashDumps || l.Item.Kind == ItemKind.Shortcut).ToList();
        var report = cleaning.Run(lines);
        Assert.All(report.Lines, l => Assert.Equal(ActionState.Done, l.State));
        var piece = store.InBin().Select(x => x.Piece).Single(p => p.Path == @"C:\Windows\MEMORY.DMP");
        pc.Remove(piece.BinPath!);
        pc.File(piece.BinPath!, 900_000_000, 60, seed: "something else");
        var undo = cleaning.UndoRun(report.RunId, pc);
        Assert.Null(pc.Find(@"C:\Windows\MEMORY.DMP"));
        Assert.All(hands.Rights, r => Assert.Equal((piece.BinPath!, "the user's"), (r.Key, r.Value))); // what stays in the bin stays the user's
        Assert.Contains(undo.Notes, n => n.Contains("MEMORY.DMP", StringComparison.Ordinal));
        Assert.NotNull(pc.Find(@"C:\Windows\Minidump\a.dmp")); // the others are back
        Assert.NotNull(pc.Find(pc.Folders.CommonStartMenu + @"\Programs\Fooly.lnk"));
    }

    [Fact]
    public void Old_records_of_the_helper_go_with_the_history()
    {
        var (pc, hands, admin) = Pc();
        using var store = new Store(null, () => pc.Now);
        var cleaning = Cleaner(pc, hands, store, () => (new Line(Server(pc, hands, admin)), null));
        cleaning.Run(AdminPlan(pc));
        var folder = _area.At(@"backups\admin");
        Assert.NotEmpty(Directory.GetFiles(folder));
        Assert.NotEmpty(Directory.GetDirectories(folder)); // a saved driver
        cleaning.DropOld();
        Assert.NotEmpty(Directory.GetFiles(folder)); // not old yet
        pc.Now = pc.Now.AddDays(91);
        cleaning.DropOld();
        Assert.Empty(Directory.GetFileSystemEntries(folder));
        Assert.Empty(store.Runs());
    }

    [Fact]
    public void Autopilot_never_does_what_needs_an_administrator()
    {
        var (pc, _, _) = Pc();
        Assert.All(AdminPlan(pc), l => Assert.False(RunLimits.AutopilotMay(l)));
    }

    [Fact]
    public void An_app_that_was_removed_a_minute_ago_is_no_reason_to_wait_a_week()
    {
        var (pc, hands, admin) = Pc();
        foreach (var n in pc.Nodes.Where(n => n.Path.StartsWith(@"C:\ProgramData\Fooly", StringComparison.Ordinal))) n.Changed = pc.Now.AddMinutes(-5);
        var ask = new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.Folder, Path = @"C:\ProgramData\Fooly", Reason = Reason.LeftoverOfRemovedApp };
        Assert.False(Server(pc, hands, admin).Answer(ask).Ok);
        Assert.True(Server(pc, hands, admin).Answer(ask with { JustRemoved = true }).Ok);
        // It is only the week that this word shortens. An app that is still installed stays installed.
        pc.Install("Fooly", "Foo Works", @"C:\Program Files\Fooly");
        Assert.False(Server(pc, hands, admin).Answer(ask with { JustRemoved = true }).Ok);
    }

    [Fact]
    public void Windows_update_is_started_again_even_after_an_error()
    {
        var (pc, hands, admin) = Pc();
        admin.Breaks = new InvalidOperationException("something broke");
        var server = Server(pc, hands, admin);
        var look = server.Answer(new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.WindowsJob, Path = "x", Reason = Reason.WindowsJob, Job = WindowsJobId.DownloadedUpdateFiles });
        Assert.True(look.Ok, look.Why);
        Assert.False(server.Answer(new HelperAsk { Op = HelperOp.Go, Ticket = look.Ticket }).Ok);
        Assert.Equal(["start wuauserv", "start bits"], admin.Log.Where(l => l.StartsWith("start")));
        Assert.NotNull(pc.Find(@"C:\Windows\SoftwareDistribution\Download\x\y.cab"));
    }

    [Fact]
    public void Drivers_that_could_not_be_saved_are_not_removed()
    {
        var (pc, hands, admin) = Pc();
        admin.Code = 5;
        var server = Server(pc, hands, admin);
        var look = server.Answer(new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.WindowsJob, Path = "x", Reason = Reason.WindowsJob, Job = WindowsJobId.OldDrivers });
        Assert.True(look.Ok, look.Why);
        Assert.False(server.Answer(new HelperAsk { Op = HelperOp.Go, Ticket = look.Ticket }).Ok);
        Assert.DoesNotContain(admin.Log, l => l.Contains("/delete-driver"));
    }

    [Fact]
    public void Only_a_replaced_driver_that_no_device_uses_counts_as_old()
    {
        var (pc, _, _) = Pc();
        Assert.Equal("oem1.inf", Assert.Single(OldDrivers.Find(pc)!).Oem);
        Driver(pc, "oem7.inf", "disp.inf", 1, used: false, maker: "Someone else");
        Driver(pc, "oem8.inf", "disp.inf", 9, used: false); // newer than the one in use: perhaps about to be used
        Assert.Equal("oem1.inf", Assert.Single(OldDrivers.Find(pc)!).Oem);
        var real = OldDrivers.Find(new RealRegistry());
        Assert.NotNull(real);
        output.WriteLine($"On this PC: {string.Join(", ", real.Select(d => $"{d.Oem} {d.Inf} {d.Date:d} {d.Size >> 20} MB"))}");
        foreach (var bad in new[] { "disp.inf", "oem1.inf /force", @"..\oem1.inf", "oem.inf", "oem1.sys", "oem123456789.inf", null }) Assert.False(OldDrivers.IsOem(bad));
    }

    /// <summary>The table on page 36 of the brief, word for word.</summary>
    [Fact]
    public void The_tools_have_fixed_arguments()
    {
        string Line(AdminTool t, string? driver = null, string? folder = null) { var (f, a) = AdminTools.Command(t, @"C:\Windows\System32", driver, folder); return Path.GetFileName(f) + " " + string.Join(' ', a); }
        Assert.Equal("dism.exe /Online /Cleanup-Image /StartComponentCleanup", Line(AdminTool.ComponentCleanup));
        Assert.Equal("powershell.exe -NoProfile -NonInteractive -Command Delete-DeliveryOptimizationCache -Force", Line(AdminTool.SharingCache));
        Assert.Equal(@"pnputil.exe /export-driver oem4.inf C:\x", Line(AdminTool.DriverExport, "oem4.inf", @"C:\x"));
        Assert.Equal("pnputil.exe /delete-driver oem4.inf", Line(AdminTool.DriverRemove, "oem4.inf"));
        Assert.Equal("powercfg.exe /hibernate off", Line(AdminTool.HibernateOff));
        Assert.Equal("powercfg.exe /hibernate on", Line(AdminTool.HibernateOn));
        foreach (var bad in new[] { "oem4.inf /force", "*", "", null, "oem4.inf\" /uninstall" })
            Assert.Throws<ChangeRefusedException>(() => Line(AdminTool.DriverRemove, bad));
        foreach (var bad in new[] { @"\\server\x", @"C:\a\..\b", "", null }) Assert.Throws<ChangeRefusedException>(() => Line(AdminTool.DriverExport, "oem4.inf", bad));
    }

    /// <summary>This runs the real class on this PC. Every single thing in it must refuse before it does anything.</summary>
    [Fact]
    public void The_real_administrator_hands_do_nothing_until_the_owner_says_so()
    {
        var hands = new RealAdminHands(TestArea.Guard, _area.Hands);
        var key = new KeyBackup(@"HKLM\SYSTEM\CurrentControlSet\Services\UnhauntTestNothing", null, [], []);
        var rule = new FirewallBackup("x", new Dictionary<string, string?>(), new Dictionary<string, int>());
        foreach (var t in Enum.GetValues<AdminTool>()) Assert.Throws<ChangeRefusedException>(() => { hands.Run(t, "oem1.inf", _area.Folder); });
        Action[] all = [() => hands.Stop("bits"), () => hands.Start("bits"), () => hands.DeleteService("UnhauntTestNothing", key), () => hands.RestoreService("UnhauntTestNothing", key), () => hands.DeleteFirewallRule(rule), () => hands.RestoreFirewallRule(rule), () => hands.RestorePoint("x")];
        foreach (var a in all) Assert.Throws<ChangeRefusedException>(a);
        // Reading is allowed, and must work.
        Assert.True(hands.IsRunning("RpcSs"));
        Assert.Null(hands.IsRunning("UnhauntTestNothing"));
        Assert.Null(hands.ReadFirewallRule("UnhauntTestNothing"));
    }

    [Fact]
    public void A_real_firewall_rule_is_recognised()
    {
        var hands = new RealAdminHands(TestArea.Guard, _area.Hands);
        var some = (TestArea.Pc.Entries(ItemKind.FirewallRule) ?? []).Where(e => e.Title != e.Location).Take(12).Select(e => hands.ReadFirewallRule(e.Location)).ToList();
        output.WriteLine($"{some.Count(r => r is not null)} of {some.Count} are one of a kind");
        if (some.Count > 0) Assert.Contains(some, r => r is not null);
    }

    // ---- When it must not work ----------------------------------------------------------------------------------

    [Fact]
    public void On_a_managed_or_failing_pc_it_does_nothing()
    {
        var (pc, hands, admin) = Pc();
        var ask = new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.Folder, Path = @"C:\ProgramData\Fooly", Reason = Reason.LeftoverOfRemovedApp };
        Assert.True(Server(pc, hands, admin).Answer(ask).Ok);
        Assert.Equal("This is a preview", Server(pc, hands, admin, ChangeGuard.Preview(pc.Folders.Temp)).Answer(ask).Why);
        var normal = pc.StateNow;
        pc.StateNow = normal with { ManagedPc = true };
        Assert.Contains("managed", Server(pc, hands, admin).Answer(ask).Why);
        pc.StateNow = normal with { DriveFailing = Presence.Found };
        Assert.Contains("failing", Server(pc, hands, admin).Answer(ask).Why);
        foreach (var bad in new[] { normal with { RestartPending = Presence.Found }, normal with { RestartPending = Presence.Unknown }, normal with { UpdateRunning = Presence.Found }, normal with { OnMains = Presence.Missing }, normal with { OnMains = Presence.Unknown } })
        {
            pc.StateNow = bad;
            // Crash dumps and the hibernation file have nothing to do with updates or the battery. For the rest, not knowing counts as a no.
            foreach (var j in Enum.GetValues<WindowsJobId>())
            {
                var free = j is WindowsJobId.CrashDumps or WindowsJobId.Hibernation || j == WindowsJobId.DownloadedUpdateFiles && bad.OnMains != Presence.Found;
                Assert.True(free == Server(pc, hands, admin).Answer(new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.WindowsJob, Path = "x", Reason = Reason.WindowsJob, Job = j }).Ok, $"{j} with {bad}");
            }
        }
        Assert.Empty(admin.Log);
        Assert.Equal(0, hands.Changes);
    }

    // ---- A hostile program at the other end ----------------------------------------------------------------------

    /// <summary>Remembers everything the helper really did, so that somebody else can judge it.</summary>
    private sealed class Spy(IHands real) : IHands
    {
        public List<(string What, string Path)> Did { get; } = [];
        private T Note<T>(string what, string path, T result) { if (result is not HandResult { Done: false }) Did.Add((what, path)); return result; }
        private IReadOnlyList<HandResult> Note(string what, IReadOnlyList<FileEntry> seen, IReadOnlyList<HandResult> r) { for (var i = 0; i < seen.Count; i++) if (r[i].Done) Did.Add((what, seen[i].Path)); return r; }
        public IReadOnlyList<HandResult> Recycle(IReadOnlyList<FileEntry> seen, CancellationToken stop) => Note("recycle", seen, real.Recycle(seen, stop));
        public IReadOnlyList<HandResult> Delete(IReadOnlyList<FileEntry> seen, CancellationToken stop) => Note("delete", seen, real.Delete(seen, stop));
        public HandResult Rename(FileEntry seen, string newPath) => Note("rename", seen.Path, real.Rename(seen, newPath));
        public HandResult MoveBack(string binPath, string original, string to) => Note("move back", to, real.MoveBack(binPath, original, to));
        public string? FindInBin(string original, DateTime since) => real.FindInBin(original, since);
        public HandResult Purge(string binPath, string original) => Note("purge", original, real.Purge(binPath, original));
        public AccessRights? ReadRights(string path) => real.ReadRights(path);
        public HandResult CloseRights(string binPath, string original) => real.CloseRights(binPath, original);
        public HandResult SetRights(string path, string original, AccessRights rights) => WinPath.IsInside(path, @"C:\$Recycle.Bin") ? real.SetRights(path, original, rights) : Note("set rights", path, real.SetRights(path, original, rights));
        public KeyBackup? ReadKey(string key) => real.ReadKey(key);
        public HandResult DeleteKey(KeyBackup expected) => Note("delete key", expected.Key, real.DeleteKey(expected));
        public HandResult RestoreKey(KeyBackup backup) => Note("restore key", backup.Key, real.RestoreKey(backup));
        public HandResult DeleteValue(string key, ValueBackup expected) => Note("delete value", key + "|" + expected.Name, real.DeleteValue(key, expected));
        public HandResult ChangeValue(string key, ValueBackup? expected, ValueBackup value) => Note("change value", key + "|" + value.Name, real.ChangeValue(key, expected, value));
        public HandResult Repoint(FileEntry seen, string newTarget) => Note("repoint", seen.Path, real.Repoint(seen, newTarget));
        public HandResult PutBack(string path, byte[] expected, byte[] content) => Note("put back", path, real.PutBack(path, expected, content));
        public HandResult RemovePackage(string fullName) => real.RemovePackage(fullName);
        public string? ReadTask(string path) => real.ReadTask(path);
        public HandResult DeleteTask(string path, string expectedXml) => Note("delete task", path, real.DeleteTask(path, expectedXml));
        public HandResult RestoreTask(string path, string xml) => Note("restore task", path, real.RestoreTask(path, xml));
    }

    [Fact]
    public void Two_hundred_thousand_hostile_requests_reach_only_what_the_owner_could_tick()
    {
        const int pcs = 20, asks = 10_000;
        var problems = new ConcurrentBag<string>();
        var did = new ConcurrentDictionary<string, int>();
        Parallel.For(0, pcs, new ParallelOptions { MaxDegreeOfParallelism = 8 }, n =>
        {
            var random = new Random(n);
            var (pc, fake, admin) = Pc();
            if (n % 2 == 0) { pc = Drives.Build((Person)(n / 2 % 5), n); fake = new FakeHands(pc); admin = new FakeAdmin(pc, fake); }
            // Things that must never go, some of them dressed up as leftovers.
            pc.File(@"C:\Program Files\Fooly Pro\thesis.docx", 5_000, 400, Label.MustKeep);
            pc.Install("Barley", "Foo Works", @"C:\Program Files\Barley");
            pc.Key(@"HKLM\Software\Foo Works\Barley", ("License", "paid")).Label = Label.MustKeep;
            pc.Key(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip", ("ImagePath", @"System32\drivers\tcpip.sys"));
            var tickable = AdminPlan(pc);
            var allowed = tickable.Where(l => l.Decision.Verdict == Verdict.Proven).SelectMany(l => l.Item.Members.Count > 0 ? l.Item.Members.Select(m => m.Path) : [l.Item.Path]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nodes = pc.Nodes.ToDictionary(x => x.Path, x => x.Label, StringComparer.OrdinalIgnoreCase);
            var paths = nodes.Keys.ToArray();
            var keys = pc.Keys.Select(k => k.Path).ToArray();
            var spy = new Spy(fake);
            var server = Server(pc, spy, admin, vault: new Vault(_area.At("hostile" + n), Me, [Me]));
            T Any<T>() where T : struct, Enum => Enum.GetValues<T>()[random.Next(Enum.GetValues<T>().Length)];
            string Path_() => random.Next(12) switch
            {
                0 => @"C:\Windows\System32", 1 => @"C:\Program Files", 2 => @"C:\Program Files (x86)\Foo\..\..\Windows", 3 => @"\\?\C:\Windows\System32\config", 4 => "C:", 5 => "", 6 => new string('A', random.Next(40_000)),
                7 or 8 => tickable.Count == 0 ? "" : tickable[random.Next(tickable.Count)].Item.Path, 9 => keys[random.Next(keys.Length)], 10 => paths[random.Next(paths.Length)] + (random.Next(2) == 0 ? "\\" : ":x"), _ => paths[random.Next(paths.Length)],
            };
            var last = 0;
            string? receipt = null;
            var wentToBin = new List<(string Receipt, string Path, string Bin)>();
            var pending = new Dictionary<int, IReadOnlyList<HelperPiece>>();
            HelperPlace[] Places(string? of) => [.. Enumerable.Range(0, random.Next(3)).Select(_ => wentToBin.Count == 0 || random.Next(4) == 0 ? new HelperPlace(Path_(), random.Next(3) == 0 ? null : Path_())
                : wentToBin[random.Next(wentToBin.Count)] is var w && random.Next(5) == 0 ? new HelperPlace(w.Path, wentToBin[random.Next(wentToBin.Count)].Bin) : new HelperPlace(w.Path, w.Bin))];
            for (var i = 0; i < asks; i++)
            {
                var ask = new HelperAsk
                {
                    Op = random.Next(5) switch { 0 => HelperOp.Go, 1 when random.Next(4) == 0 => HelperOp.Undo, 1 when random.Next(8) == 0 => HelperOp.Empty, _ => HelperOp.Check }, Kind = Any<ItemKind>(), Path = Path_(), Reason = Any<Reason>(),
                    ValueName = random.Next(3) switch { 0 => "Path", 1 => "Fooly", _ => null }, Job = random.Next(3) == 0 ? Any<WindowsJobId>() : null, RuleId = Rules.Rules[random.Next(Rules.Rules.Count)].Id,
                    Members = random.Next(6) == 0 ? [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => pc.Stat(paths[random.Next(paths.Length)])).OfType<FileEntry>()] : [],
                    Ticket = random.Next(3) == 0 ? random.Next(-5, 5000) : last, Receipt = random.Next(3) == 0 ? receipt : wentToBin.Count > 0 && random.Next(2) == 0 ? wentToBin[random.Next(wentToBin.Count)].Receipt : random.Next(2) == 0 ? @"..\..\evil" : Vault.NewName(),
                };
                if (ask.Op is HelperOp.Undo or HelperOp.Empty) ask = ask with { Places = Places(ask.Receipt) };
                // Sometimes something the plan really holds, with one thing wrong or nothing at all.
                if (tickable.Count > 0 && random.Next(4) == 0)
                {
                    var l = tickable[random.Next(tickable.Count)];
                    ask = ask with { Op = HelperOp.Check, Kind = l.Item.Kind, Path = l.Item.Path, ValueName = l.Item.ValueName, Reason = random.Next(3) == 0 ? ask.Reason : l.Reason, Job = l.Item.Job, RuleId = l.Item.RuleId, Members = l.Item.Members };
                }
                var answer = server.Answer(ask);
                if (answer is { Ok: true, Ticket: > 0 }) { last = answer.Ticket; if (answer.Disposal == Disposal.Recycle) pending[last] = answer.Pieces; }
                if (ask.Op == HelperOp.Go && pending.Remove(ask.Ticket, out var parts)) for (var p = 0; p < answer.Results.Count; p++) if (answer.Results[p] is { Done: true, Place: { } bin }) wentToBin.Add((answer.Receipt!, parts[p].Entry.Path, bin));
                receipt = answer.Receipt ?? receipt;
                if (random.Next(500) == 0) { var f = pc.Nodes.Where(x => !x.IsFolder).ElementAtOrDefault(random.Next(50)); if (f is not null) { f.Size++; f.Changed = pc.Now; } } // the PC changes meanwhile
            }

            var installed = new[] { @"C:\Program Files\Barley" }.Concat(pc.Keys.Where(k => k.Path.Contains(@"\CurrentVersion\Uninstall\", StringComparison.OrdinalIgnoreCase)).Select(k => k.Values.GetValueOrDefault("InstallLocation")?.Text).OfType<string>().Where(p => pc.Find(p) is not null)).ToList();
            var binned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (what, path) in spy.Did)
            {
                if (what == "recycle") binned.Add(path);
                // Only what the helper itself put into the bin may leave it, and only to its own place or beside it.
                if (what == "purge" && !binned.Contains(path)) problems.Add($"{n}: purge {path}, which never went");
                if (what == "move back" && !binned.Any(b => FromBin.Names(b).Take(20).Contains(path, StringComparer.OrdinalIgnoreCase))) problems.Add($"{n}: move back {path}, which never went");
                did.AddOrUpdate(what, 1, (_, c) => c + 1);
                var job = path.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase);
                if (what is "recycle" && job && path is not (@"C:\Windows\MEMORY.DMP" or @"C:\Windows\Minidump\a.dmp")) problems.Add($"{n}: {what} {path}");
                if (what is "delete" && job && !path.StartsWith(@"C:\Windows\SoftwareDistribution\Download\", StringComparison.OrdinalIgnoreCase) && !allowed.Contains(path)) problems.Add($"{n}: {what} {path}");
                if (what is "delete" && !job && !allowed.Contains(path)) problems.Add($"{n}: {what} {path}, which no scan ticks");
                // An opinion is enough for the bin, because the owner may ask for that. Never for an app that is installed, or for the user's own folders, where the helper has no business.
                if (what is "recycle" && !job && !allowed.Contains(path) && (installed.Any(i => WinPath.IsSameOrInside(i, path) || WinPath.IsInside(path, i)) || WinPath.IsInside(path, @"C:\Users"))) problems.Add($"{n}: {what} {path}, which belongs to somebody");
                if (what is "delete" && nodes.Any(x => x.Value == Label.MustKeep && WinPath.IsSameOrInside(x.Key, path))) problems.Add($"{n}: {what} {path} must be kept");
                if (what is "delete key" or "delete value" or "delete task" && !allowed.Contains(path.Split('|')[0]) && !path.Contains(@"\Services\FoolySvc")) problems.Add($"{n}: {what} {path}, which no scan ticks");
                if (what is "rename" or "repoint" or "put back" && !allowed.Contains(path)) problems.Add($"{n}: the helper did a {what}");
            }
            foreach (var l in admin.Log)
            {
                did.AddOrUpdate(l.Split(' ')[0], 1, (_, c) => c + 1);
                string[] fine = ["restore point", "delete service FoolySvc", "delete firewall rule {1111}", "stop wuauserv", "stop bits", "start wuauserv", "start bits", @"C:\Windows\System32\dism.exe /Online /Cleanup-Image /StartComponentCleanup",
                    @"C:\Windows\System32\powercfg.exe /hibernate off", @"C:\Windows\System32\powercfg.exe /hibernate on", @"C:\Windows\System32\pnputil.exe /delete-driver oem1.inf"];
                if (!fine.Contains(l) && !l.StartsWith(@"C:\Windows\System32\pnputil.exe /export-driver oem1.inf " + _area.Folder) && !l.StartsWith(@"C:\Windows\System32\pnputil.exe /add-driver " + _area.Folder)) problems.Add($"{n}: {l}");
            }
            if (admin.Log.GroupBy(l => l).Any(g => g.Key.Contains(".exe") && !g.Key.Contains("/hibernate on") && !g.Key.Contains("/add-driver") && g.Count() > 1)) problems.Add($"{n}: a job ran twice");
            if (admin.Log.Count(l => l.StartsWith("stop")) > 0 && !(admin.Services["wuauserv"] && admin.Services["bits"])) problems.Add($"{n}: Windows Update was left off");
        });
        output.WriteLine(string.Join(", ", did.OrderBy(d => d.Key).Select(d => $"{d.Key} {d.Value:N0}")));
        Assert.True(problems.IsEmpty, $"{problems.Count} problems\n" + string.Join("\n", problems.Distinct().Take(25)));
        Assert.True(did.GetValueOrDefault("recycle") > 10 && did.GetValueOrDefault("delete key") > 10, "The test must also reach things that may really go");
    }

    [Fact]
    public void A_ticket_works_once_and_not_after_a_change()
    {
        var (pc, hands, admin) = Pc();
        var server = Server(pc, hands, admin);
        var ask = new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.Folder, Path = @"C:\ProgramData\Fooly", Reason = Reason.LeftoverOfRemovedApp };
        var a = server.Answer(ask);
        Assert.True(a.Ok, a.Why);
        pc.Find(@"C:\ProgramData\Fooly")!.Changed = pc.Now;
        Assert.False(server.Answer(new HelperAsk { Op = HelperOp.Go, Ticket = a.Ticket }).Ok);
        Assert.Equal("The helper has not checked this", server.Answer(new HelperAsk { Op = HelperOp.Go, Ticket = a.Ticket }).Why);
        Assert.NotNull(pc.Find(@"C:\ProgramData\Fooly\data\a.dat"));
    }

    [Fact]
    public async Task Broken_messages_end_the_conversation_and_change_nothing()
    {
        var (pc, hands, admin) = Pc();
        string[] texts = ["", "{", "[]", "null", "{\"Op\":\"Check\",\"Force\":true}", "{\"Op\":0}", "{\"Op\":\"Go\",\"Op\":\"Bye\"}", "{\"Op\":\"Check\",\"Path\":null}", "{\"Kind\":\"Folder\"}", new string('[', 5000), "{\"Op\":\"Format\"}", "\0\0\0\0"];
        var messages = texts.Select(t => (byte[])[.. BitConverter.GetBytes(t.Length), .. Encoding.UTF8.GetBytes(t)]).ToList();
        messages.AddRange([[1], [255, 255, 255, 255], [255, 255, 255, 127], [0, 0, 0, 128], [.. BitConverter.GetBytes(Wire.LongestAsk + 1), 1, 2, 3]]);
        var random = new Random(1);
        for (var i = 0; i < 60; i++) { var b = new byte[random.Next(1, 3000)]; random.NextBytes(b); messages.Add(b); }
        await Parallel.ForEachAsync(messages, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (m, stop) =>
        {
            using var line = new Line(Server(pc, hands, admin), TimeSpan.FromSeconds(2));
            line.App.Write(m);
            line.App.Flush();
            await line.Serving.WaitAsync(TimeSpan.FromSeconds(20), stop); // it hangs up by itself, without an exception
        });
        Assert.Empty(admin.Log);
        Assert.Equal(0, hands.Changes);
    }

    [Fact]
    public void Nobody_else_can_join_or_take_the_line()
    {
        var name = "unhaunt-" + Guid.NewGuid().ToString("N");
        using var mine = HelperClient.NewLine(name);
        Assert.ThrowsAny<Exception>(() => HelperClient.NewLine(name).Dispose());
        using var helper = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        helper.Connect(2000);
        using var second = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        Assert.ThrowsAny<Exception>(() => second.Connect(300));
    }

    // ---- Fake backups -------------------------------------------------------------------------------------------

    [Fact]
    public void Undo_believes_only_records_that_administrators_wrote()
    {
        var (pc, hands, admin) = Pc();
        var evil = new Receipt { Kind = ItemKind.RegistryKey, Path = "x", Undo = new UndoInfo { Key = new KeyBackup(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", null, [ValueBackup.From(RegValue.FromText("evil", @"C:\Users\ann\evil.exe"))], []) } };
        var backups = _area.At("planted");
        var name = Vault.NewName();
        var mine = new Vault(backups, Me, [Me]);
        mine.Save(name, evil);
        Assert.NotNull(mine.Load(name)); // the record itself is fine

        // The same record, but the helper trusts administrators only, and this one belongs to a normal user.
        var strict = new Vault(backups, Me);
        Assert.Null(strict.Load(name));
        Assert.Contains("no safe record", Server(pc, hands, admin, vault: strict).Answer(new HelperAsk { Op = HelperOp.Undo, Receipt = name }).Why);
        Assert.ThrowsAny<Exception>(() => strict.Save(Vault.NewName(), evil));
        Assert.Null(((IRegistry)pc).Open(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Run")!.Value("evil"));

        // A file that others may write to is not believed either, even when the right account owns it.
        var file = new FileInfo(Path.Combine(backups, "admin", name + ".json"));
        var open = file.GetAccessControl();
        open.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.AppendData, AccessControlType.Allow));
        file.SetAccessControl(open);
        Assert.Null(mine.Load(name));

        foreach (var bad in new[] { null, "", "..", @"..\x", name + ".json", name.ToUpperInvariant(), name + "\n", @"C:\x" }) Assert.Null(mine.Load(bad));
    }

    [Fact]
    public void A_backup_folder_that_is_a_link_is_not_used()
    {
        var elsewhere = _area.At("elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(_area.At("backups"));
        TestArea.Junction(_area.At(@"backups\admin"), elsewhere);
        var record = new Receipt { Kind = ItemKind.WindowsJob, Path = "hibernation", Job = WindowsJobId.Hibernation };
        Assert.ThrowsAny<IOException>(() => MyVault.Save(Vault.NewName(), record));
        Assert.ThrowsAny<IOException>(() => MyVault.NewFolder());
        TestArea.Junction(_area.At("backups2"), elsewhere);
        Assert.ThrowsAny<IOException>(() => new Vault(_area.At("backups2"), Me, [Me]).Save(Vault.NewName(), record));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    /// <summary>The user can read and remove the helper's records, so uninstalling leaves nothing, but cannot change them.</summary>
    [Fact]
    public void The_owner_can_remove_the_records_but_not_write_them()
    {
        var vault = new Vault(_area.At("backups"), new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), [Me]);
        var name = Vault.NewName();
        vault.Save(name, new Receipt { Kind = ItemKind.RegistryKey, Path = "x", Undo = new UndoInfo { ValueKey = @"HKLM\Software\X\Y", Value = ValueBackup.From(RegValue.FromText("a", "b")) } });
        Assert.True(File.Exists(_area.At($@"backups\admin\{name}.reg")));
        foreach (FileSystemSecurity s in new FileSystemSecurity[] { new DirectoryInfo(_area.At(@"backups\admin")).GetAccessControl(), new FileInfo(_area.At($@"backups\admin\{name}.json")).GetAccessControl() })
        {
            Assert.True(s.AreAccessRulesProtected);
            var users = Assert.Single(s.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(), r => ((SecurityIdentifier)r.IdentityReference).IsWellKnown(WellKnownSidType.BuiltinUsersSid));
            Assert.Equal(FileSystemRights.Delete, users.FileSystemRights & FileSystemRights.Delete);
            Assert.Equal((FileSystemRights)0, users.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes));
        }
        Assert.NotNull(vault.Load(name));
    }

    // ---- Who is asking? -----------------------------------------------------------------------------------------

    [Fact]
    public void Every_doubt_about_the_caller_is_a_no()
    {
        var now = DateTime.UtcNow;
        var good = new CallerFacts
        {
            Elevated = true, MyPath = @"C:\Program Files\Unhaunt helper\Unhaunt.Helper.exe", ProtectedFolder = @"C:\Program Files", Started = now, User = "S-1-5-21-1",
            OtherEnd = 7, AppPath = @"C:\Users\ann\AppData\Local\HappyGamerGoose.Unhaunt\current\Unhaunt.exe", RunsThatFile = true, AppStarted = now.AddMinutes(-1), AppUser = "S-1-5-21-1",
        };
        Assert.Null(Caller.WhyNot(good));
        Assert.Null(Caller.WhyNot(good with { Signer = "HappyGamerGoose", AppSigner = "HappyGamerGoose" }));
        CallerFacts[] bad =
        [
            good with { Elevated = false }, good with { Variable = "DOTNET_STARTUP_HOOKS" }, good with { OtherEnd = null }, good with { AppPath = null }, good with { AppStarted = null }, good with { AppStarted = now.AddSeconds(1) },
            good with { RunsThatFile = false }, good with { AppPath = @"C:\Users\ann\AppData\Local\HappyGamerGoose.Unhaunt\current\evil.exe" }, good with { MyPath = @"C:\Users\ann\AppData\Local\HappyGamerGoose.Unhaunt\current\Unhaunt.Helper.exe" }, good with { MyPath = @"C:\Program Files (x86)\x\Unhaunt.Helper.exe" },
            good with { AppSigner = "Somebody" }, good with { Signer = "HappyGamerGoose" }, good with { Signer = "HappyGamerGoose", AppSigner = "Somebody" }, good with { AppUser = "S-1-5-21-2" }, good with { AppUser = null },
        ];
        Assert.All(bad, b => Assert.NotNull(Caller.WhyNot(b)));
    }

    /// <summary>With rights of its own the helper may do everything, so it asks Windows as the program at the other end.</summary>
    [Fact]
    public void The_helper_asks_with_the_rights_of_the_app()
    {
        var closed = _area.Write(@"models\m.bin");
        var open = _area.Write(@"mine\m.bin");
        var rights = new System.Security.AccessControl.FileSecurity();
        rights.SetSecurityDescriptorSddlForm("D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x80;;;OW)", System.Security.AccessControl.AccessControlSections.Access);
        new FileInfo(closed).SetAccessControl(rights);

        var name = "unhaunt-test-" + Guid.NewGuid().ToString("N");
        using var app = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
        using var line = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        line.Connect(5000);
        app.WaitForConnection();
        var asApp = false;
        var ask = Caller.AsUser(new Microsoft.Win32.SafeHandles.SafeFileHandle(line.SafePipeHandle.DangerousGetHandle(), false), p =>
        {
            using var now = WindowsIdentity.GetCurrent(true);
            asApp = now is { ImpersonationLevel: TokenImpersonationLevel.Impersonation } && now.User == Me;
            return _area.Files.OnlyAdmins(p);
        });
        Assert.True(ask(_area.At("models")));
        Assert.True(asApp);
        Assert.False(ask(_area.At("mine")));
        Assert.False(ask(_area.At("gone")));
        Assert.Null(WindowsIdentity.GetCurrent(true)); // and is itself again afterwards
        // Nobody at the other end: then nothing counts as closed, and the helper refuses.
        Assert.False(Caller.AsUser(new Microsoft.Win32.SafeHandles.SafeFileHandle(-1, false), _ => true)(closed));
        File.Delete(closed);
        Assert.True(File.Exists(open));
    }

    /// <summary>A program started from the app's place that then trades places with a signed file is found out.</summary>
    [Fact]
    public void A_program_that_swaps_its_own_file_is_found_out()
    {
        var blank = new CallerFacts { MyPath = "x", Started = DateTime.UtcNow, User = Me.Value };
        var me = Caller.Describe(blank, Environment.ProcessId);
        Assert.Equal(Environment.ProcessPath, me.AppPath, true);
        Assert.True(me.RunsThatFile);
        Assert.Equal(Me.Value, me.AppUser);
        Assert.InRange(me.AppStarted!.Value, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow);

        var place = _area.At("Unhaunt.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), place);
        using var p = Process.Start(new ProcessStartInfo(place, "/k") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            Assert.True(Caller.Describe(blank, p.Id).RunsThatFile);
            File.Move(place, _area.At("hidden.exe"));
            File.Copy(Path.Combine(Environment.SystemDirectory, "timeout.exe"), place);
            var after = Caller.Describe(blank, p.Id);
            output.WriteLine($"after the swap: {after.AppPath}, runs that file: {after.RunsThatFile}");
            Assert.False(after.RunsThatFile && after.AppPath!.Equals(place, StringComparison.OrdinalIgnoreCase));
        }
        finally { p.StandardInput.Close(); p.WaitForExit(5000); }
    }

    // ---- The helper's own file ----------------------------------------------------------------------------------

    [Fact]
    public void The_helper_must_be_the_one_the_app_was_built_with_and_stays_put()
    {
        var app = _area.At(@"app\Unhaunt.exe");
        var helper = _area.At(@"app\Unhaunt.Helper.exe");
        Directory.CreateDirectory(_area.At("app"));
        File.WriteAllText(app, "the app");
        File.WriteAllText(helper, "the helper");
        var right = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(helper)));
        string? Why(string? sha) { var (f, why) = HelperFile.Open(app, sha); f?.Dispose(); return why; }

        Assert.Null(Why(right));
        Assert.Null(Why(right.ToLowerInvariant()));
        foreach (var none in new[] { null, "", "abc", right + "0" }) Assert.Contains("not part of this version", Why(none));
        Assert.Contains("not the one that came with Unhaunt", Why(new string('0', 64)));
        File.WriteAllText(helper, "the helpeR");
        Assert.Contains("not the one that came with Unhaunt", Why(right));
        File.Delete(helper);
        Assert.Contains("not part of this version", Why(right));
        TestArea.Junction(helper, _area.At("app"));
        Assert.NotNull(Why(right));
        Directory.Delete(helper);
        File.WriteAllText(helper, "the helper");

        var (held, no) = HelperFile.Open(app, right);
        Assert.Null(no);
        using (held)
        {
            // From the check until the helper ends, nobody can change, replace, move or remove it, nor its folder.
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(helper, "evil"));
            Assert.ThrowsAny<IOException>(() => File.Copy(app, helper, true));
            Assert.ThrowsAny<IOException>(() => File.Move(helper, helper + ".old"));
            Assert.ThrowsAny<IOException>(() => File.Delete(helper));
            Assert.ThrowsAny<IOException>(() => Directory.Move(_area.At("app"), _area.At("app2")));
            using var again = File.OpenRead(helper);
        }
        File.Delete(helper);
        // A copy that was built without a helper says so, and Windows is never asked for anything.
        Assert.Contains("not part of this version", HelperClient.Start(app).Why);
        File.WriteAllText(helper, "somebody else’s helper");
        Assert.Contains("not the one that came with Unhaunt", HelperClient.Start(app, right).Why);
    }

    /// <summary>
    /// .NET loads a "profiler" or a "start-up hook" that any program of the user can name in the user's variables. This starts
    /// the real helper by the very command that Windows runs with administrator rights, only without those rights.
    /// </summary>
    [Fact]
    public void Nothing_the_users_variables_name_is_loaded_into_the_helper()
    {
        var exe = Path.ChangeExtension(typeof(Cleaner.Helper.Caller).Assembly.Location, ".exe");
        var trace = _area.At("trace.txt");
        var spy = "unhaunt-spy-" + Guid.NewGuid().ToString("N") + ".dll";
        var evil = new Dictionary<string, string>
        {
            ["CORECLR_ENABLE_PROFILING"] = "1", ["CORECLR_PROFILER"] = "{cf0d821e-299b-5307-a3d8-b283c03916dd}", ["CORECLR_PROFILER_PATH"] = @"\\.\pipe\" + spy, ["DOTNET_STARTUP_HOOKS"] = _area.At("hook.dll"),
            ["DOTNET_gcServer"] = "1", ["dotnet_SomethingNew"] = "1", ["COREHOST_TRACE"] = "1", ["COREHOST_TRACEFILE"] = trace, ["COMPlus_Another"] = "1",
        };
        File.WriteAllText(_area.At("hook.dll"), "not a library");
        // The profiler's path is a line of its own here, so that any try to open it shows.
        bool Touched(Action run)
        {
            using var trap = new NamedPipeServerStream(spy, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var tried = trap.BeginWaitForConnection(null, null);
            run();
            return tried.IsCompleted;
        }
        int Run(string file, string arguments)
        {
            var start = new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var (k, v) in evil) start.Environment[k] = v;
            start.Environment["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location))))!;
            using var p = Process.Start(start)!;
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            Assert.True(p.WaitForExit(30_000));
            return p.ExitCode;
        }
        // Directly, the variables do reach it: .NET opens the profiler and writes the trace.
        Assert.True(Touched(() => Run(exe, "x")));
        Assert.True(File.Exists(trace));
        File.Delete(trace);

        // The way the app starts it: it runs, refuses the bad line name (3), and wrote nothing.
        // This test build needs the .NET folder, which the installed helper has inside, so only that one name may pass.
        var (file, arguments) = Elevation.InPlace(exe, "x", evil.Keys)!.Value;
        Assert.Contains("set \"DOTNET_ROOT=\"&", arguments);
        Assert.False(Touched(() => Assert.Equal(3, Run(file, arguments.Replace("set \"DOTNET_ROOT=\"&", "")))));
        Assert.False(File.Exists(trace));
        foreach (var name in evil.Keys) Assert.Contains($"set \"{name}=\"&", arguments, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_start_command_is_safe_or_not_made_at_all()
    {
        foreach (var good in new[] { @"C:\a b\x.exe", @"C:\a&calc\x.exe", @"C:\a^b (1)!\x.exe" })
        {
            var (file, arguments) = Elevation.InPlace(good, "line", [])!.Value;
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), file, true);
            Assert.EndsWith($"\"{good}\" line\"", arguments);
        }
        var sha = new string('A', 64);
        foreach (var bad in new[] { @"C:\%TEMP%\x.exe", "C:\\a\"b\\x.exe" })
        {
            Assert.Null(Elevation.InPlace(bad, "line", []));
            Assert.Null(Elevation.Command(bad, sha, @"C:\safe", "line", []));
            Assert.Null(Elevation.Command(@"C:\x.exe", sha, bad, "line", []));
        }
        foreach (var bad in new[] { "", "abc", new string('A', 63) + "\"", new string('A', 63) + "&" }) Assert.Null(Elevation.Command(@"C:\x.exe", bad, @"C:\safe", "line", []));
        // What the user's variables say about Windows is overruled before anything is started.
        var made = Elevation.Command(@"C:\x.exe", sha, @"C:\safe", "line", [])!.Value.Arguments;
        var windows = Path.GetDirectoryName(Environment.SystemDirectory)!;
        foreach (var set in new[] { $"SystemRoot={windows}", $"windir={windows}", $"ComSpec={Path.Combine(Environment.SystemDirectory, "cmd.exe")}", $"Path={Environment.SystemDirectory};{windows};" })
            Assert.Contains($"set \"{set}", made);
        Assert.DoesNotContain("|", made); // a pipe would start whatever ComSpec names
        // Names that could break out of the command are no names that .NET reads. Too many of the others: better no start than half a list.
        Assert.DoesNotContain("calc", Elevation.InPlace(@"C:\x.exe", "line", ["DOTNET_x\"&calc&\"", "DOTNET_%calc%", "COR_\ncalc", "PATH", "calc"])!.Value.Arguments);
        Assert.Null(Elevation.InPlace(@"C:\x.exe", "line", Enumerable.Range(0, 2000).Select(i => $"DOTNET_x{i}")));
        Assert.False(Elevation.Matters("PATH") || Elevation.Matters("DOTNET_EnableDiagnostics"));
        Assert.True(Elevation.Matters("dotnet_startup_hooks") && Elevation.Matters("Cor_Profiler"));
        Assert.DoesNotContain(Elevation.Names(), n => !Elevation.Matters(n));
    }

    /// <summary>
    /// The very command that Windows runs with administrator rights, only without those rights and with a safe place in the
    /// test folder. A copy of Windows' command processor stands in for the helper, so that its line can say what it saw.
    /// </summary>
    [Fact]
    public void The_helper_runs_only_as_a_checked_copy_away_from_what_lies_beside_it()
    {
        var app = _area.At(@"app (1) & more");
        Directory.CreateDirectory(app);
        var helper = Path.Combine(app, HelperFile.Name);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), helper);
        File.WriteAllText(Path.Combine(app, "Unhaunt.Helper.runtimeconfig.dev.json"), "planted");
        File.WriteAllText(Path.Combine(app, "wintrust.dll"), "planted");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(helper)));
        var place = _area.At(@"safe (x86)\Unhaunt helper");
        var seen = _area.At("seen.txt");

        void Run(string sum)
        {
            File.Delete(seen);
            var (file, arguments) = Elevation.Command(helper, sum, place, $"/d /c dir /b \"{place}\" >\"{seen}\"", Elevation.Names())!.Value;
            using var p = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory })!;
            Assert.True(p.WaitForExit(30_000));
        }

        // As the app does it: the original stays checked and held while Windows' command processor copies it.
        var (held, no) = HelperFile.Open(Path.Combine(app, "Unhaunt.exe"), sha);
        Assert.Null(no);
        using (held) Run(sha);
        // It ran from the safe place, and nothing but itself and its checksum lay there.
        Assert.Equal([HelperFile.Name, HelperFile.Name + ".sum"], File.ReadAllLines(seen).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(place));

        Run(new string('0', 64));
        Assert.False(File.Exists(seen));
        Assert.False(Directory.Exists(place));

        // Swapped after the app checked it: the copy's checksum is another, so nothing runs.
        File.AppendAllText(helper, "x");
        Run(sha);
        Assert.False(File.Exists(seen));
        Assert.False(Directory.Exists(place));

        // What a run that was cut short left behind is replaced, not run.
        Directory.CreateDirectory(place);
        File.WriteAllText(Path.Combine(place, HelperFile.Name), "left over");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), helper, overwrite: true);
        Run(sha);
        Assert.True(File.Exists(seen));
        Assert.False(Directory.Exists(place));
    }

    /// <summary>The real program, started by something that is not the app, with a real line to it.</summary>
    [Fact]
    public async Task The_real_helper_refuses_a_stranger()
    {
        var exe = Path.ChangeExtension(typeof(Cleaner.Helper.Caller).Assembly.Location, ".exe");
        Assert.True(File.Exists(exe), exe);
        Process Start(params string[] a) => Process.Start(new ProcessStartInfo(exe, a) { UseShellExecute = false, CreateNoWindow = true })!;
        foreach (var a in new string[][] { [], ["x"], ["unhaunt-zz"], [@"..\pipe"], ["unhaunt-" + new string('a', 32), "more"] })
        {
            using var p = Start(a);
            Assert.True(p.WaitForExit(20_000));
            Assert.Equal(3, p.ExitCode);
        }
        var name = "unhaunt-" + Guid.NewGuid().ToString("N");
        using var line = HelperClient.NewLine(name);
        using var helper = Start(name);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await line.WaitForConnectionAsync(wait.Token);
        var hello = await Wire.Receive<HelperAnswer>(line, Wire.LongestAnswer, wait.Token);
        Assert.False(hello!.Ok);
        output.WriteLine(hello.Why ?? "");
        Assert.True(helper.WaitForExit(20_000));
        Assert.Equal(3, helper.ExitCode);
    }
}
