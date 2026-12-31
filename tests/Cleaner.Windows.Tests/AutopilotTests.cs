using System.Collections.Concurrent;

namespace Cleaner.Windows.Tests;

/// <summary>Milestone 6. The clock, the person at the desk and the PC are made up.</summary>
public sealed class AutopilotTests(ITestOutputHelper output)
{
    private sealed class Desk : IDesktop
    {
        public TimeSpan IdleFor { get; set; } = TimeSpan.FromMinutes(11);
        public Attention Is { get; set; } = Cleaner.Windows.Attention.Here;
        public TimeSpan Idle() => IdleFor;
        public Attention Attention() => Is;
    }

    /// <summary>An installed copy with real cleaning on, as far as it can tell. Its hands only reach the made-up PC.</summary>
    private sealed class Pilot : IDisposable
    {
        private readonly TestArea _area = new();
        public FakePc Pc { get; }
        public FakeHands Hands { get; }
        public Desk Desk { get; } = new();
        public DeskTests.NoTraces Traces { get; } = new();
        public Session Session { get; private set; } = null!;
        public Autopilot Auto { get; private set; } = null!;
        public List<Notice> Shown { get; } = [];

        private readonly bool _real;

        public Pilot(FakePc? pc = null, bool real = true)
        {
            Pc = pc ?? new FakePc();
            Hands = new FakeHands(Pc);
            _area.Write(@"install\Update.exe");
            _area.Write(@"install\current\Unhaunt.exe");
            _real = real;
            Open();
            Session.SetAutopilot(true);
        }

        private void Open()
        {
            Session = new Session(Home.Find(_area.At(@"install\current"), _real ? [] : ["--preview"], @"C:\Users\ann\AppData\Local\Temp"), Pc.World, Hands, Traces);
            Auto = new Autopilot(Session, Desk, Shown.Add);
        }

        public void Restart() { Close(); Open(); }
        private void Close() { Auto.Dispose(); Session.Dispose(); }

        /// <summary>Lets time pass with one step at the end of it.</summary>
        public void After(TimeSpan time, TimeSpan? idle = null, Attention attention = Attention.Here)
        {
            Pc.Now += time;
            (Desk.IdleFor, Desk.Is) = (idle ?? TimeSpan.FromMinutes(11), attention);
            Auto.Step();
        }

        /// <summary>Somebody comes back and reads.</summary>
        public void Back() => After(TimeSpan.FromMinutes(1), TimeSpan.Zero);
        public IReadOnlyList<JournalAction> Done => [.. Session.Store.Runs().SelectMany(r => Session.Store.Actions(r.Id)).Where(a => a.State == ActionState.Done)];
        public void Dispose() { Close(); _area.Dispose(); }
    }

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1), Day = TimeSpan.FromDays(1);

    private static FakePc WithJunk(out string junk, out string mine)
    {
        var pc = new FakePc();
        junk = pc.Folders.Temp + @"\old.tmp";
        mine = pc.Folders.Documents + @"\thesis.docx";
        pc.File(junk, 300_000_000, 60);
        pc.File(mine, 5_000_000, 60);
        pc.Key(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Gone", ("DisplayName", "Gone"), ("UninstallString", @"C:\Gone\u.exe"), ("InstallLocation", @"C:\Gone"));
        return pc;
    }

    [Fact]
    public void It_cleans_proven_files_when_nobody_is_there_and_says_so_once()
    {
        using var p = new Pilot(WithJunk(out var junk, out var mine));
        var keys = p.Pc.Keys.Count();
        p.After(Minute, TimeSpan.FromMinutes(9));
        Assert.Empty(p.Done);
        p.After(Minute);
        Assert.Null(p.Pc.Find(junk));
        Assert.NotNull(p.Pc.Find(mine));
        Assert.Equal(keys, p.Pc.Keys.Count()); // dead registry entries wait for the user
        Assert.All(p.Session.Store.Runs(), r => Assert.Equal("autopilot", r.By));
        Assert.Empty(p.Shown); // nobody there to read it
        p.Back();
        Assert.Equal(NoticeKind.Cleaned, Assert.Single(p.Shown).Kind);
        output.WriteLine($"{p.Shown[0].Title}: {p.Shown[0].Text}");
        p.Back();
        Assert.Single(p.Shown);
        Assert.Null(p.Session.Last); // the plan in the window is not touched
    }

    /// <summary>A minute in which everything goes wrong. The next one has to come all the same, for as long as the app is open.</summary>
    private sealed class Trouble : IDesktop
    {
        public int Looks;
        public TimeSpan Idle() => TimeSpan.Zero;
        public Attention Attention() => Interlocked.Increment(ref Looks) switch
        {
            1 => throw new System.Runtime.InteropServices.ExternalException("database is locked"), 2 => throw new System.Text.Json.JsonException(),
            3 => throw new OperationCanceledException(), 4 => throw new NullReferenceException(), _ => Cleaner.Windows.Attention.Here,
        };
    }

    [Fact]
    public void Trouble_in_one_minute_does_not_end_autopilot()
    {
        using var p = new Pilot();
        var desk = new Trouble();
        using (var auto = new Autopilot(p.Session, desk, p.Shown.Add) { Every = TimeSpan.FromMilliseconds(5) })
        {
            auto.Start();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref desk.Looks) >= 6, 10_000), $"it stopped after {desk.Looks} looks");
        }
        var after = desk.Looks;
        Thread.Sleep(50);
        Assert.Equal(after, desk.Looks); // and it ends when it is told to
    }

    public static TheoryData<string> Quiet => ["off", "battery", "power unknown", "game", "update", "window works", "drive fails"];

    [Theory, MemberData(nameof(Quiet))]
    public void It_stays_quiet(string why)
    {
        using var p = new Pilot(WithJunk(out var junk, out _));
        IDisposable? work = null;
        var attention = Attention.Here;
        switch (why)
        {
            case "off": p.Session.SetAutopilot(false); break;
            case "battery": p.Pc.StateNow = p.Pc.StateNow with { OnMains = Presence.Missing }; break;
            case "power unknown": p.Pc.StateNow = p.Pc.StateNow with { OnMains = Presence.Unknown }; break;
            case "game": attention = Attention.Busy; break;
            case "update": p.Pc.StateNow = p.Pc.StateNow with { UpdateRunning = Presence.Found }; break;
            case "window works": work = p.Session.Work(); break;
            case "drive fails": p.Pc.StateNow = p.Pc.StateNow with { DriveFailing = Presence.Found }; break;
        }
        for (var i = 0; i < 5; i++) p.After(Day, attention: attention);
        work?.Dispose();
        Assert.NotNull(p.Pc.Find(junk));
        Assert.Empty(p.Session.Store.Runs());
        // A failing drive is the one thing it says again every day, also on battery.
        Assert.Equal(why == "drive fails" ? 5 : 0, p.Shown.Count);
        Assert.All(p.Shown, n => Assert.Equal(NoticeKind.DriveFailing, n.Kind));
    }

    [Fact]
    public void A_failing_drive_is_told_on_battery_but_not_during_a_game()
    {
        using var p = new Pilot();
        p.Pc.StateNow = p.Pc.StateNow with { DriveFailing = Presence.Found, OnMains = Presence.Missing };
        p.After(Minute, TimeSpan.Zero, Attention.Busy);
        Assert.Empty(p.Shown);
        p.After(Minute, TimeSpan.Zero);
        Assert.Equal(NoticeKind.DriveFailing, Assert.Single(p.Shown).Kind);
    }

    [Fact]
    public void It_stops_when_somebody_comes_back()
    {
        var pc = new FakePc();
        for (var i = 0; i < 8; i++) pc.File($@"{pc.Downloads}\tool{i} setup (1).exe", 50_000_000, 200, seed: "same" + i);
        for (var i = 0; i < 8; i++) pc.File($@"{pc.Downloads}\tool{i} setup.exe", 50_000_000, 210, seed: "same" + i);
        for (var i = 0; i < 8; i++) pc.File($@"{pc.Folders.Temp}\{i}\x.tmp", 50_000_000, 60);
        using var p = new Pilot(pc);
        var ticked = p.Session.Scan(ScanKind.Quick).Lines.Count(l => l.Ticked);
        Assert.True(ticked > 2, $"{ticked} lines");
        var first = true;
        p.Session.Store.OnWrite = what => { if (what.Contains("Done") && first) { first = false; p.Desk.IdleFor = TimeSpan.Zero; Thread.Sleep(1500); } };
        p.After(Minute);
        p.Session.Store.OnWrite = null;
        output.WriteLine($"{ticked} lines, {p.Done.Count} done");
        Assert.InRange(p.Done.Count, 1, ticked - 1);
    }

    [Fact]
    public void Preview_only_says_what_it_would_do()
    {
        using var p = new Pilot(WithJunk(out var junk, out _), real: false);
        p.After(Minute);
        p.Back();
        Assert.NotNull(p.Pc.Find(junk));
        Assert.Equal(0, p.Hands.Changes);
        Assert.Contains("Preview", Assert.Single(p.Shown).Title);
    }

    [Fact]
    public void One_go_has_a_limit()
    {
        var pc = new FakePc();
        for (var i = 0; i < 5; i++) pc.File($@"{pc.Downloads}\big{i} (1).zip", 6L << 30, 200, seed: "b" + i);
        for (var i = 0; i < 5; i++) pc.File($@"{pc.Downloads}\big{i}.zip", 6L << 30, 210, seed: "b" + i);
        using var p = new Pilot(pc);
        p.After(Minute);
        Assert.True(p.Done.Sum(a => a.Size) <= Limits.AutopilotMaxBytes);
    }

    // ---- Undo teaches it ----------------------------------------------------------------------------------------

    [Fact]
    public void One_undo_makes_that_kind_your_call_and_three_switch_it_off()
    {
        var pc = new FakePc();
        void Junk(int n) => pc.File($@"{pc.Folders.Temp}\round{n}.tmp", 200_000_000, 60);
        Junk(0);
        using var p = new Pilot(pc);
        p.After(Minute);
        var one = Assert.Single(p.Done);
        if (one.CanUndo) Assert.Equal(1, p.Session.Cleaning.Undo(one.Id, pc).Restored);
        else p.Session.Store.NoteUndo(one.RuleId ?? one.Group);
        Junk(1);
        p.After(Day);
        p.Restart(); // it remembers
        p.After(Day);
        Assert.NotNull(pc.Find($@"{pc.Folders.Temp}\round1.tmp"));
        var line = p.Session.Scan(ScanKind.Quick).Lines.First(l => (l.Item.RuleId ?? l.Group) == (one.RuleId ?? one.Group));
        Assert.False(line.Ticked);
        Assert.Contains("your call", line.Decision.Why);
        Assert.True(p.Session.Settings.Autopilot);

        p.Session.Store.NoteUndo("a");
        p.Session.Store.NoteUndo("b");
        Assert.True(p.Traces.StartsWithWindows);
        p.After(Minute);
        Assert.False(p.Session.Settings.Autopilot);
        Assert.False(p.Traces.StartsWithWindows);
        Assert.Contains("three times", p.Session.Settings.AutopilotNote);

        // The user may switch it on again. The old undos do not count twice.
        p.Pc.Now += Minute;
        p.Session.SetAutopilot(true);
        p.After(Minute);
        Assert.True(p.Session.Settings.Autopilot);
        Assert.Null(p.Session.Settings.AutopilotNote);
    }

    [Fact]
    public void Folders_to_never_touch_are_left_alone()
    {
        var pc = WithJunk(out var junk, out _);
        using var p = new Pilot(pc);
        p.Session.Save(p.Session.Settings with { NeverTouch = [pc.Folders.Temp] });
        p.After(Minute);
        Assert.NotNull(pc.Find(junk));
    }

    // ---- What it tells ------------------------------------------------------------------------------------------

    [Fact]
    public void An_uninstalled_app_is_hunted_and_an_update_is_not()
    {
        var pc = new FakePc();
        pc.Install("Fooly", "Foo Works", @"C:\Program Files\Fooly");
        pc.Install("Bary", "Bar Works", @"C:\Program Files\Bary");
        pc.Program(pc.Local + @"\Fooly\bin\Fooly.exe", "Fooly", "Foo Works", 100);
        pc.File(pc.Local + @"\Fooly\cache\x.bin", 700_000_000, 100);
        using var p = new Pilot(pc);
        p.After(Minute, TimeSpan.Zero);
        Remove("Fooly");
        var bary = pc.Apps.Single(a => a.Name == "Bary");
        pc.Apps.Remove(bary);
        pc.Apps.Add(bary with { Key = "Bary_2", Version = "2.0" });
        p.After(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2));
        Assert.Empty(p.Shown);
        p.After(TimeSpan.FromMinutes(11), TimeSpan.FromMinutes(2));
        p.Back();
        foreach (var l in p.Session.Scan(ScanKind.Smart).Lines) output.WriteLine($"{l.Decision.Verdict} {l.Group} {l.Item.AppName} {l.Item.Path}: {l.Decision.Why}");
        var n = Assert.Single(p.Shown);
        output.WriteLine($"{n.Title}: {n.Text}");
        Assert.Equal((NoticeKind.LeftBehind, "Fooly left something behind"), (n.Kind, n.Title));
        Assert.NotNull(pc.Find(pc.Local + @"\Fooly\cache\x.bin")); // it only tells
        for (var i = 0; i < 4; i++) { p.After(Day, TimeSpan.FromMinutes(2)); p.Back(); }
        Assert.Single(p.Shown);

        void Remove(string name)
        {
            pc.Apps.RemoveAll(a => a.Name == name);
            pc.RemoveKey($@"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\{name}");
            pc.Remove($@"C:\Program Files\{name}");
        }
    }

    [Fact]
    public void Fast_growth_names_the_app()
    {
        var pc = new FakePc();
        pc.File(pc.Local + @"\Docker\data.bin", 2L << 30);
        using var p = new Pilot(pc);
        for (var i = 0; i < 7; i++) { p.After(Day); p.After(Minute); }
        p.Back();
        Assert.Empty(p.Shown);
        pc.File(pc.Local + @"\Docker\more.bin", 11L << 30);
        p.After(Day); p.After(Minute); p.Back();
        var n = Assert.Single(p.Shown);
        output.WriteLine($"{n.Title}: {n.Text}");
        Assert.Equal((NoticeKind.Grew, "Docker grew by 11 GB"), (n.Kind, n.Title));
        for (var i = 0; i < 3; i++) { p.After(Day); p.After(Minute); p.Back(); }
        Assert.Single(p.Shown);
    }

    [Fact]
    public void A_full_drive_gets_the_quickest_wins_first()
    {
        var pc = WithJunk(out _, out _);
        pc.File(pc.Downloads + @"\film.zip", 3L << 30, 210, seed: "f");
        pc.File(pc.Downloads + @"\film (1).zip", 3L << 30, 200, seed: "f");
        pc.StateNow = pc.StateNow with { DriveSize = 500L << 30, DriveFree = 20L << 30 };
        using var p = new Pilot(pc);
        p.Session.Save(p.Session.Settings with { NeverTouch = [] });
        p.After(Minute); // the sweep
        p.After(Minute); // the look
        p.Back();
        var n = Assert.Single(p.Shown);
        output.WriteLine($"{n.Title}: {n.Text}");
        Assert.Equal(NoticeKind.DriveFull, n.Kind); // more important than "cleaned up"
    }

    [Fact]
    public void One_notification_a_day()
    {
        using var p = new Pilot();
        for (var day = 0; day < 10; day++)
        {
            p.Pc.File($@"{p.Pc.Folders.Temp}\day{day}.tmp", 200_000_000, 60);
            for (var i = 0; i < 6; i++) { p.After(TimeSpan.FromHours(4)); p.Back(); }
        }
        output.WriteLine($"{p.Shown.Count} in 10 days");
        Assert.InRange(p.Shown.Count, 8, 10);
    }

    /// <summary>Stands in for "20 real PCs for 30 days", which cannot be done here: 20 made-up PCs, 30 days each.</summary>
    [Fact]
    public void Twenty_pcs_for_thirty_days_lose_nothing_that_matters()
    {
        var problems = new ConcurrentBag<string>();
        long cleaned = 0, notices = 0, runs = 0;
        Parallel.For(0, 20, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, n =>
        {
            var random = new Random(n);
            var pc = Drives.Build((Person)(n % 5), 100 + n);
            using var p = new Pilot(pc);
            var keep = pc.Nodes.Where(x => x is { Label: Label.MustKeep, IsFolder: false }).Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Some are to be kept only because they are new. In a month they get old, and may go, but not before a week is over.
            var young = pc.Nodes.Where(x => keep.Contains(x.Path) && x.Changed > pc.Now.AddDays(-7) && (WinPath.IsInside(x.Path, pc.Folders.Temp) || x.Path.EndsWith(".dmp"))).ToDictionary(x => x.Path, x => x.Changed);
            keep.ExceptWith(young.Keys);
            var keys = pc.Keys.Count();
            for (var day = 0; day < 30; day++)
            {
                // New downloads, new junk, new work, and sometimes an app goes.
                for (var i = random.Next(4); i > 0; i--) pc.File($@"{pc.Folders.Temp}\{day}-{i}.tmp", random.Next(1_000_000, 90_000_000), 0);
                var work = $@"{pc.Folders.Documents}\report {day}.docx";
                pc.File(work, 1_000_000, 0, Label.MustKeep);
                var got = $@"{pc.Downloads}\photo {day}.jpg";
                pc.File(got, 4_000_000, 0, Label.MustKeep);
                keep.Add(work);
                keep.Add(got);
                if (random.Next(12) == 0 && pc.Apps.Count > 1) pc.Apps.RemoveAt(random.Next(pc.Apps.Count));
                pc.StateNow = pc.StateNow with { OnMains = random.Next(5) == 0 ? Presence.Missing : Presence.Found, DriveFree = pc.StateNow.DriveSize * random.Next(5, 60) / 100 };
                foreach (var (path, changed) in young) if (pc.Now < changed.AddDays(7) && pc.Find(path) is null) problems.Add($"PC {n}: {path} went too early");
                var shown = p.Shown.Count;
                for (var hour = 0; hour < 24; hour += 6) { p.After(TimeSpan.FromHours(3), TimeSpan.FromMinutes(random.Next(30))); p.After(TimeSpan.FromHours(3), TimeSpan.Zero, random.Next(4) == 0 ? Attention.Busy : Attention.Here); }
                if (p.Shown.Count - shown > 1) problems.Add($"PC {n}, day {day}: {p.Shown.Count - shown} notifications");
            }
            foreach (var path in keep.Where(k => pc.Find(k) is null)) problems.Add($"PC {n}: {path} is gone");
            if (pc.Keys.Count() != keys) problems.Add($"PC {n}: the registry changed");
            foreach (var r in p.Session.Store.Runs())
            {
                Interlocked.Increment(ref runs);
                var done = p.Session.Store.Actions(r.Id).Where(a => a.State == ActionState.Done).ToList();
                if (done.Sum(a => (long)a.Files) > Limits.AutopilotMaxFiles || done.Sum(a => a.Size) > Limits.AutopilotMaxBytes) problems.Add($"PC {n}: too much in one go");
                Interlocked.Add(ref cleaned, done.Sum(a => a.Size));
                foreach (var a in done.Where(a => a.CanUndo)) if (p.Session.Cleaning.Undo(a.Id, pc).Notes.Count > 0) problems.Add($"PC {n}: {a.Path} did not come back");
            }
            Interlocked.Add(ref notices, p.Shown.Count);
        });
        output.WriteLine($"{runs} runs cleaned {cleaned / 1e9:N1} GB, {notices} notifications in 600 days");
        Assert.True(cleaned > 0);
        Assert.True(problems.IsEmpty, string.Join("\n", problems.Take(25)));
    }

    // ---- Real Windows, only looking -----------------------------------------------------------------------------

    [Fact]
    public void Windows_answers_who_is_there()
    {
        var d = new RealDesktop();
        output.WriteLine($"Idle for {d.Idle()}, {d.Attention()}");
        Assert.InRange(d.Idle(), TimeSpan.Zero, TimeSpan.FromDays(50));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10; i++) TestArea.Pc.State();
        output.WriteLine($"State takes {clock.ElapsedMilliseconds / 10} ms");
    }

    [Fact]
    public async Task A_change_in_a_watched_folder_is_noticed()
    {
        using var t = new TestArea();
        t.Write(@"watched\a.txt");
        using var w = new FolderWatch([t.At("watched"), t.At("not there")]);
        Assert.True(w.Changed); // at first nobody knows
        w.Seen();
        Assert.False(w.Changed);
        t.Write(@"watched\b.txt");
        for (var i = 0; i < 50 && !w.Changed; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.True(w.Changed);
    }
}

public sealed class TrackedInstallTests(ITestOutputHelper output)
{
    [Fact]
    public void It_knows_what_the_installer_added_and_a_later_scan_finds_exactly_that()
    {
        using var t = new TestArea();
        var pc = new FakePc();
        pc.Install("Bary", "Bar Works", @"C:\Program Files\Bary");
        pc.Folder(pc.Roaming + @"\Vendor\Old");
        pc.File(pc.Downloads + @"\fooly-setup.exe", 5_000_000, 1);
        Session Open() => new(Home.Find(t.At("app"), ["--preview", "--data", t.At("data")], TestArea.Pc.Folders.Temp), pc.World, new FakeHands(pc), new DeskTests.NoTraces());

        using (var s = Open())
        {
            s.Installs.Begin(pc.Downloads + @"\fooly-setup.exe");
            Assert.Equal(UninstallStart.Preview, s.Installs.Start(pc.Downloads + @"\fooly-setup.exe").How);
        }
        // The installer runs, and restarts Windows on the way.
        pc.Install("Fooly", "Foo Works", @"C:\Program Files\Fooly");
        pc.Program(pc.Roaming + @"\Vendor\Fooly Data\helper.exe", "Fooly", "Foo Works", 0);
        pc.File(pc.Local + @"\FooStore\index.bin", 80_000_000, 0);
        pc.File(pc.Folders.Temp + @"\is-123\x.tmp", 5, 0);
        pc.Key(@"HKCU\Software\Fooly", ("Home", @"C:\Program Files\Fooly"));
        pc.Entry(ItemKind.ScheduledTask, @"\Fooly update", "Fooly update", @"C:\Program Files\Fooly\Fooly.exe");
        using var after = Open();
        Assert.Equal("fooly-setup", after.Installs.Running!.Name);
        var app = after.Installs.Finish()!;
        foreach (var (place, kind) in app.Added) output.WriteLine($"{kind} {place}");
        output.WriteLine(app.Sentence());
        Assert.Equal("Fooly", app.App);
        Assert.Null(after.Installs.Running);
        Assert.Equal([@"C:\Program Files\Fooly", pc.Local + @"\FooStore", pc.Roaming + @"\Vendor\Fooly Data", @"HKCU\Software\Fooly", @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Fooly", @"\Fooly update"], app.Added.Select(a => a.Place));
        Assert.Contains("installer of Fooly", after.Who(pc.Local + @"\FooStore").Sentence);
        Assert.Contains("installer of Fooly", after.Who(pc.Local + @"\FooStore\index.bin").Sentence);

        // Uninstalled, and most of it stays behind.
        pc.Apps.RemoveAll(a => a.Name == "Fooly");
        pc.Remove(@"C:\Program Files\Fooly");
        pc.RemoveKey(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Fooly");
        pc.SystemEntries.Clear();
        pc.Now = pc.Now.AddDays(200); // a program changed in the last 180 days could be a portable app
        var lines = after.Scan(ScanKind.Smart).Lines;
        foreach (var l in lines) output.WriteLine($"{l.Decision.Verdict} {l.Item.Path}: {l.Decision.Why}");
        Assert.True(lines.Single(l => l.Item.Path == pc.Roaming + @"\Vendor\Fooly Data").Ticked);
        Assert.True(lines.Single(l => l.Item.Path == @"HKCU\Software\Fooly").Ticked);
        // Only the tracked install speaks for this one, so it is shown and not ticked.
        Assert.Equal(Verdict.YourCall, lines.Single(l => l.Item.Path == pc.Local + @"\FooStore").Decision.Verdict);
        Assert.DoesNotContain(lines, l => l.Item.Path.Contains("Bary") || l.Item.Path.EndsWith("Old"));
    }

    [Fact]
    public void What_could_not_be_read_before_is_not_called_new()
    {
        var pc = new FakePc();
        pc.File(pc.Local + @"\Shy\Inner\x.bin", 5);
        pc.Find(pc.Local + @"\Shy")!.Denied = true;
        pc.UnreadableKinds.Add(ItemKind.Service);
        var before = Snapshot.Take(pc.World);
        pc.Find(pc.Local + @"\Shy")!.Denied = false;
        pc.UnreadableKinds.Clear();
        pc.Entry(ItemKind.Service, "Svc", "Svc", @"C:\x.exe");
        Assert.Empty(Snapshot.Take(pc.World).AddedTo(before));
    }

    [Fact]
    public void A_snapshot_of_this_pc_is_quick_and_nothing_changes_between_two()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var one = Snapshot.Take(TestArea.Pc.World);
        output.WriteLine($"{one.Places.Count:N0} places in {clock.ElapsedMilliseconds} ms, {one.Unread.Count} not readable");
        var added = Snapshot.Take(TestArea.Pc.World).AddedTo(one);
        foreach (var a in added) output.WriteLine($"new meanwhile: {a.Kind}");
        Assert.True(added.Count < 5);
    }
}
