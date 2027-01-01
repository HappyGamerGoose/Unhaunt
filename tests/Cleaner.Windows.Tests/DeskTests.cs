namespace Cleaner.Windows.Tests;

public class DeskTests
{
    private static Home At(TestArea t, string data = "data") => Home.Find(t.At("app"), ["--preview", "--data", t.At(data)], TestArea.Pc.Folders.Temp);

    // ---- Who may clean for real ---------------------------------------------------------------------------------

    [Fact]
    public void A_plan_shows_everything_that_was_found()
    {
        PlanLine Line(int n, string path, Verdict v) => new() { Item = new Item { Id = $"i_{n}", Kind = ItemKind.Folder, Path = path, Title = $"{n}", Size = n }, Reason = Reason.LooksUnneeded, Group = "unsure", Decision = new Decision { Verdict = v, Why = "" } };
        var lines = Enumerable.Range(1, 30).Select(n => Line(n, $@"C:\x\{n}", Verdict.YourCall)).Append(Line(31, @"C:\x\1\part", Verdict.YourCall)).ToList();
        var plan = new PlanModel(lines);
        Assert.Equal(31, plan.Lines.Count);
        // A part of a folder that is only a question keeps its line, also when it comes after the whole.
        Assert.Contains(plan.Lines, l => l.Item.Path == @"C:\x\1\part");
        // A ticked folder stands for what lies in it.
        plan.Add(Line(32, @"C:\x\2", Verdict.Proven));
        Assert.False(plan.Add(Line(33, @"C:\x\2\part", Verdict.YourCall)));
    }

    [Fact]
    public void Only_the_installed_app_cleans_for_real()
    {
        using var t = new TestArea();
        t.Write(@"install\Update.exe");
        t.Write(@"install\current\Unhaunt.exe");
        t.Write(@"build\Unhaunt.exe");
        t.Write(@"half\current\Unhaunt.exe");
        Home Find(string program, params string[] a) => Home.Find(t.At(program) + "\\", a, TestArea.Pc.Folders.Temp);

        var installed = Find(@"install\current");
        Assert.True(installed is { Installed: true, IsTest: false } && installed.Guard.RealCleaning, "pressing Clean cleans, without any other step");
        Assert.Equal(t.At(@"install\data"), installed.Data);
        Assert.True(Find(@"install\current", "--tray").Guard.RealCleaning);

        Assert.False(Find(@"install\current", "--preview").Guard.RealCleaning);
        Assert.False(Find(@"install\current", "--data", t.At("data")).Guard.RealCleaning); // test data, so a test
        Assert.False(Find("build").Guard.RealCleaning);
        Assert.False(Find(@"half\current").Guard.RealCleaning); // the name alone is not enough
        Assert.False(Find("install").Guard.RealCleaning);
    }

    [Fact]
    public void The_programs_these_tests_build_are_locked()
    {
        Assert.False(ChangeGuard.IsInstalled(AppContext.BaseDirectory));
        // Nothing in the app may hand out a real guard except the two programs that check where they lie first.
        var src = Path.Combine(WindowTests.Project, "src");
        var makers = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && File.ReadAllText(f).Contains("ChangeGuard.Real(")).ToList();
        Assert.Equal([@"Cleaner.Desk\Home.cs", @"Cleaner.Helper\Program.cs"], makers.Select(f => Path.GetRelativePath(src, f)).Order());
        Assert.All(makers, f => Assert.Contains("IsInstalled(", File.ReadAllText(f)));
    }

    [Theory, InlineData(@"C:\Users\Public"), InlineData(@"C:\"), InlineData("data"), InlineData(@"..\..\x")]
    public void Test_data_stays_in_the_test_area(string folder) =>
        Assert.Throws<ArgumentException>(() => Home.Find(@"C:\app", ["--data", folder], TestArea.Pc.Folders.Temp));

    [Fact]
    public void Not_installed_means_its_own_folder()
    {
        using var t = new TestArea();
        t.Write(@"build\Unhaunt.exe");
        var h = Home.Find(t.At("build"), ["--preview"], TestArea.Pc.Folders.Temp);
        Assert.Equal((false, t.At(@"build\data")), (h.Installed, h.Data));
    }

    // ---- A session ----------------------------------------------------------------------------------------------

    [Fact]
    public void Scan_clean_history_undo_as_the_window_does_it()
    {
        using var t = new TestArea();
        WholePathTests.Fill(t);
        var before = WholePathTests.Photo(t.Folder);
        long run;
        using (var s = new Session(At(t), WholePathTests.Light(t.Folder), traces: new NoTraces()))
        {
            Assert.True(s.Preview);
            Assert.Throws<AlreadyOpenException>(() => new Session(At(t), WholePathTests.Light(t.Folder), traces: new NoTraces()));
            var found = 0;
            var scan = s.Scan(ScanKind.Folder, s.World.System.Folders.Downloads, found: _ => found++);
            Assert.Equal(scan.Lines.Count, found);
            var groups = PlanGroup.From(scan.Lines);
            Assert.Equal(["2 duplicate downloads", "A broken name or shortcut"], groups.Where(g => !g.YourCall).Select(g => g.Title));
            var r = s.Clean([.. scan.Lines.Where(l => l.Ticked)]);
            Assert.False(r.Preview);
            Assert.Equal((2, r.Waiting), s.Waiting());
            run = r.RunId;
        }
        // Another start, as after closing the window: history is there and undo works.
        using (var s = new Session(At(t), WholePathTests.Light(t.Folder), traces: new NoTraces()))
        {
            Assert.Empty(s.Interrupted);
            Assert.Equal(run, Assert.Single(s.Store.Runs()).Id);
            Assert.Equal(3, s.Cleaning.UndoRun(run, s.Files).Restored);
        }
        Assert.Equal(before, WholePathTests.Photo(t.Folder));
    }

    [Fact]
    public void Keep_and_never_touch_hold_in_the_next_scan()
    {
        using var t = new TestArea();
        WholePathTests.Fill(t);
        using var s = new Session(At(t), WholePathTests.Light(t.Folder), traces: new NoTraces());
        var downloads = s.World.System.Folders.Downloads;
        var first = s.Scan(ScanKind.Folder, downloads).Lines.Where(l => l.Reason == Reason.ExactDuplicate).ToList();
        Assert.Equal(2, first.Count);
        s.Keep(first[0].Item);
        Assert.Equal(first[1].Item.Path, Assert.Single(s.Scan(ScanKind.Folder, downloads).Lines, l => l.Reason == Reason.ExactDuplicate).Item.Path);
        // A plan from before the decision does not get around it.
        Assert.Equal(ActionState.Skipped, Assert.Single(s.Clean([first[0]]).Lines).State);
        s.Save(s.Settings with { NeverTouch = [downloads] });
        Assert.Empty(s.Scan(ScanKind.Folder, downloads).Lines);
    }

    [Fact]
    public void What_grew_is_one_sentence()
    {
        var pc = new FakePc();
        var docker = pc.Local + @"\Docker";
        pc.File(docker + @"\data.bin", 2L << 30);
        pc.File(pc.Local + @"\Other\x.bin", 1L << 30);
        using var t = new TestArea();
        using var s = new Session(At(t), pc.World, new FakeHands(pc), new NoTraces());
        s.Scan(ScanKind.Smart);
        Assert.Null(s.Grew);
        pc.Now = pc.Now.AddDays(7);
        pc.File(docker + @"\more.bin", 11L << 30);
        pc.File(pc.Local + @"\Other\y.bin", 7L << 30);
        s.Scan(ScanKind.Smart);
        Assert.Equal("C: lost 18 GB this week, 11 GB of it to Docker", s.Grew);
        Assert.Equal(docker, s.Growth[0].Folder);
    }

    [Fact]
    public void Backups_can_be_saved_before_uninstalling()
    {
        using var t = new TestArea();
        using var s = new Session(At(t), WholePathTests.Light(t.Folder), traces: new NoTraces());
        Assert.Null(s.SaveBackups(t.At("Documents")));
        Assert.Empty(s.BackupFiles);
        // The helper's own folder counts too, also when it is the only one with something in it.
        t.Write(@"data\backups\admin\2.reg", "from the helper");
        Assert.Single(s.BackupFiles);
        Assert.Equal("from the helper", File.ReadAllText(Path.Combine(s.SaveBackups(t.At("Documents"))!, "2.reg")));
        t.Write(@"data\backups\1.reg", "Windows Registry Editor");
        Assert.Equal("Windows Registry Editor", File.ReadAllText(Path.Combine(s.SaveBackups(t.At("Documents"))!, "1.reg")));
    }

    /// <summary>Startup entries share a key and the parts of PATH a value. Keeping one of them once hid all the others.</summary>
    [Fact]
    public void Keeping_one_startup_entry_or_part_of_path_says_nothing_about_the_others()
    {
        var pc = new FakePc();
        const string run = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
        foreach (var n in new[] { "One", "Two" })
        {
            pc.Key(run, (n, $@"C:\Program Files\{n}\{n}.exe"));
            pc.Entry(ItemKind.StartupEntry, run, n, $@"C:\Program Files\{n}\{n}.exe", n);
            pc.Entry(ItemKind.PathEntry, @"HKCU\Environment", $@"C:\Program Files\{n}\bin", $@"C:\Program Files\{n}\bin", "Path");
        }
        pc.Key(@"HKCU\Environment", ("Path", @"C:\Program Files\One\bin;C:\Program Files\Two\bin"));
        using var t = new TestArea();
        using var s = new Session(At(t), pc.World, new FakeHands(pc), new NoTraces());
        List<PlanLine> Look(List<PlanLine>? live = null) => [.. s.Scan(ScanKind.Smart, null, null, live is null ? null : l => { lock (live) live.Add(l); }).Lines.Where(l => l.Item.Kind is ItemKind.StartupEntry or ItemKind.PathEntry)];
        var first = Look();
        Assert.Equal(4, first.Count);
        foreach (var l in first.Where(l => (l.Item.Entry?.Command ?? "").Contains("One", StringComparison.Ordinal))) s.Keep(l.Item);
        var live = new List<PlanLine>();
        var second = Look(live);
        Assert.Equal(2, second.Count);
        Assert.All(second, l => Assert.Contains("Two", l.Item.Entry!.Command));
        // Neither while the scan runs nor from the AI does a kept item come back.
        Assert.DoesNotContain(live, l => (l.Item.Entry?.Command ?? "").Contains(@"\One\", StringComparison.Ordinal));
        Assert.All(first, l => Assert.Equal((l.Item.Entry?.Command ?? "").Contains("One", StringComparison.Ordinal), s.Mine()(l) is null));
        foreach (var (place, _) in s.Store.Keeps()) s.Store.Unkeep(place);
        Assert.Equal(4, Look().Count);
    }

    [Fact]
    public void Who_put_this_here_knows_what_was_installed_after_the_scan()
    {
        var pc = new FakePc();
        using var t = new TestArea();
        using var s = new Session(At(t), pc.World, new FakeHands(pc), new NoTraces());
        s.Scan(ScanKind.Smart);
        pc.Now = pc.Now.AddHours(3);
        pc.Install("Barley", "Bar Ltd", @"C:\Program Files\Barley");
        Assert.Contains("Barley", s.Who(@"C:\Program Files\Barley\Barley.exe").Sentence);
        Assert.NotNull(s.Context); // the question does not change what the ask bar works with
        Assert.Same(s.Context, s.Context);
    }

    [Fact]
    public void A_damaged_database_is_set_aside_and_the_app_still_opens()
    {
        using var t = new TestArea();
        var pc = new FakePc();
        t.Write(@"data\unhaunt.db", string.Concat(Enumerable.Repeat("this is no database. ", 300)));
        t.Write(@"data\unhaunt.db-wal", "nor is this");
        string old;
        using (var s = new Session(At(t), pc.World, new FakeHands(pc), new NoTraces()))
        {
            old = s.Store.Damaged!;
            Assert.StartsWith("this is no database", File.ReadAllText(old));
            Assert.Empty(s.Store.Runs());
            s.Save(s.Settings with { Model = "remembered" });
        }
        using (var s = new Session(At(t), pc.World, new FakeHands(pc), new NoTraces())) Assert.Equal((null, "remembered"), (s.Store.Damaged, s.Settings.Model));
        Assert.True(File.Exists(old));
    }

    [Fact]
    public void A_run_that_stopped_between_two_items_is_closed_at_the_next_start()
    {
        using var t = new TestArea();
        var pc = new FakePc();
        using (var s = new Session(At(t), pc.World, new FakeHands(pc), new NoTraces()))
        {
            var run = s.Store.StartRun("click");
            var (id, _) = s.Store.Intend(new JournalAction { RunId = run, Kind = ItemKind.FileGroup, Path = @"C:\x", Title = "x", Group = "caches", Reason = Reason.RebuildableCache, Disposal = Disposal.DeleteNow, Size = 5 }, []);
            s.Store.SetState(id, ActionState.Done);
            Assert.Null(s.Store.Runs()[0].Finished);
        }
        using (var s = new Session(At(t), pc.World, new FakeHands(pc), new NoTraces()))
        {
            var run = Assert.Single(s.Store.Runs());
            Assert.NotNull(run.Finished);
            Assert.Equal(5, run.FreedNow);
        }
    }

    [Fact]
    public void The_result_says_everything_that_matters()
    {
        PlanLine line = new() { Item = new Item { Kind = ItemKind.File, Path = @"C:\a", Title = "a" }, Reason = Reason.LooksUnneeded, Group = "suggested", Decision = new Decision { Verdict = Verdict.YourCall, Why = "" } };
        LineReport One(ActionState s) => new(line, s, null, 0, false, 1);
        Assert.Equal(("1 GB freed now", "2 GB waits in the Recycle Bin. That space returns when the bin is emptied. It was stopped before the end."), Words.Result(new RunReport(1, false, 1L << 30, 2L << 30, [One(ActionState.Done)], true)));
        Assert.Equal(("1 item cleaned", ""), Words.Result(new RunReport(1, false, 0, 0, [One(ActionState.Done), One(ActionState.Skipped)], false)));
        Assert.StartsWith("Preview", Words.Result(new RunReport(0, true, 1, 1, [One(ActionState.Intended)], false)).Heading);
        // A drive that is about to fail: the reason, not just "stopped".
        var pc = new FakePc();
        pc.StateNow = pc.StateNow with { DriveFailing = Presence.Found };
        using var store = new Store(null, () => pc.Now);
        var cleaning = new Cleaning(store, new FakeHands(pc), ChangeGuard.Real(@"C:\Users\ann\AppData\Local\Temp"), () => new ScanContext(pc.World, SignedPack.BuiltIn()), @"C:\nowhere");
        var (heading, text) = Words.Result(cleaning.Run([line]));
        Assert.Equal("Nothing was cleaned", heading);
        Assert.Contains("drive to fail", text);
        Assert.DoesNotContain("stopped before the end", text);
    }

    [Theory]
    [InlineData("https://api.example.com/v1", "https://API.example.com/v2/chat/completions", true)]
    [InlineData("https://api.example.com/v1", "https://api.example.org/v1", false)]
    [InlineData("https://api.example.com/v1", "https://api.example.com:8443/v1", false)]
    [InlineData("http://localhost:11434/v1", "localhost:11434", true)]
    [InlineData("https://api.example.com/v1", "", false)]
    public void A_key_belongs_to_one_server(string a, string b, bool same) => Assert.Equal(same, ModelDesk.SameServer(a, b));

    /// <summary>The app may run for weeks. A variable that changed since then must not make a working PATH entry look dead.</summary>
    [Fact]
    public void Variables_with_two_answers_have_none()
    {
        Assert.Equal(@"C:\Java\21", RealSystem.OneAnswer(@"C:\Java\21", null, @"c:\java\21"));
        Assert.Null(RealSystem.OneAnswer(@"C:\Java\21", @"C:\Java\22", null));
        Assert.Null(RealSystem.OneAnswer(null, "", null));
        Assert.Equal(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), TestArea.Pc.Variable("PROCESSOR_ARCHITECTURE"));
        Assert.Null(TestArea.Pc.Variable("UNHAUNT_TEST_NOTHING"));
        Assert.Null(TestArea.Pc.Variable("Path")); // the user has one part of it and Windows another
    }

    [Fact]
    public void The_plan_says_beforehand_that_windows_will_ask()
    {
        PlanLine Line(bool admin) => new() { Item = new Item { Kind = ItemKind.Service, Path = "x", Title = "x" }, Reason = Reason.DeadSystemEntry, Group = "entries", Decision = new Decision { Verdict = Verdict.Proven, Why = "", NeedsAdmin = admin } };
        Assert.Null(Words.AdminHint([Line(false)]));
        Assert.Null(Words.AdminHint([]));
        Assert.NotNull(Words.AdminHint([Line(false), Line(true)]));
    }

    /// <summary>Any program can write where an app's picture is. A path to another computer would make this one sign in there.</summary>
    [Fact]
    public void Only_a_picture_file_on_this_pc_is_opened()
    {
        static bool Inside(char drive) => drive == 'C';
        Assert.Equal(@"C:\Apps\a.exe", Figures.Picture("\"C:\\Apps\\a.exe\",0", Inside));
        Assert.Equal(@"C:\Apps\a.exe", Figures.Picture(@"C:\Apps\a.exe,-101", Inside));
        Assert.Equal(@"C:\Apps\a.ico", Figures.Picture(@"C:\Apps\a.ico", Inside));
        foreach (var no in new[] { null, "", @"\\server\share\a.ico", @"\\?\UNC\server\share\a.ico", "//server/share/a.png", @"Z:\a.ico", @"C:\Apps\a.lnk", @"C:\Apps\a.url", @"C:\Apps\a.scr", "a.exe", @"C:\Apps\..\a.exe", @"%NO_SUCH_THING%\a.exe" })
            Assert.Null(Figures.Picture(no, Inside));
    }

    [Fact]
    public void The_plan_says_where_things_go_and_what_is_still_open()
    {
        PlanLine Line(int n, long size, Disposal how, Verdict v = Verdict.Proven) => new() { Item = new Item { Id = $"i_{n}", Kind = ItemKind.File, Path = $@"C:\a\{n}", Title = $"{n}", Size = size }, Reason = Reason.LooksUnneeded, Group = "caches", Decision = new Decision { Verdict = v, Why = "", Disposal = how } };
        var bin = Line(1, 2L << 30, Disposal.Recycle);
        var cache = Line(2, 3L << 20, Disposal.DeleteNow);
        var key = Line(3, 0, Disposal.BackUpAndRemove);
        var open = Line(4, 5L << 30, Disposal.Recycle, Verdict.YourCall);
        Assert.Equal("2 GB to the Recycle Bin  ·  3 MB deleted, apps rebuild it  ·  1 entry saved, then removed  ·  5 GB more is your call", Figures.Breakdown([bin, cache, key], [bin, cache, key, open]));
        // Ticked by the user, it is no longer open.
        Assert.Equal("7 GB to the Recycle Bin", Figures.Breakdown([bin, open], [bin, open]));
        Assert.Equal("", Figures.Breakdown([], []));
    }

    [Fact]
    public void A_clean_says_each_reason_once()
    {
        LineReport One(string title, ActionState state, string? note) => new(new PlanLine { Item = new Item { Kind = ItemKind.File, Path = @"C:\" + title, Title = title }, Reason = Reason.LooksUnneeded, Group = "caches", Decision = new Decision { Verdict = Verdict.Proven, Why = "" } }, state, note, 1L << 20, false, 1);
        LineReport[] lines = [One("a", ActionState.Skipped, "Open"), One("b", ActionState.Skipped, "Open"), One("c", ActionState.Done, null), One("d", ActionState.Failed, "No")];
        Assert.Equal([new OutcomeRow("Open", "a, b", "2 items"), new OutcomeRow("No", "d", "1 item")], Figures.Outcome(new RunReport(1, false, 0, 0, lines, false)));
        Assert.Equal([new OutcomeRow("Caches and temp files", "a, b, c, d", "4 MB")], Figures.Outcome(new RunReport(0, true, 0, 0, lines, false)));
        var many = Enumerable.Range(0, 11).Select(n => One($"{n}", ActionState.Skipped, "Open")).ToList();
        Assert.Equal("0, 1, 2, 3, 4, 5, 6, 7 and 3 more", Assert.Single(Figures.Outcome(new RunReport(1, false, 0, 0, many, false))).Names);
    }

    [Fact]
    public void What_has_been_freed_counts_the_emptied_bin_too()
    {
        var at = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        using var store = new Store(null, () => at);
        Assert.Equal((0, 0L, (DateTime?)null), store.SoFar());
        var run = store.StartRun("click");
        foreach (var (size, state) in new[] { (100L, ActionState.Emptied), (7L, ActionState.Done), (3L, ActionState.Undone) })
        {
            var (id, _) = store.Intend(new JournalAction { RunId = run, Kind = ItemKind.File, Path = @"C:\a", Title = "a", Group = "caches", Reason = Reason.LooksUnneeded, Disposal = Disposal.Recycle, Size = size }, []);
            store.SetState(id, state);
        }
        store.FinishRun(run, 40, 110);
        Assert.Equal((1, 140L, (DateTime?)at), store.SoFar());

        // After 90 days the history is dropped, and what it came to still counts.
        at = at.AddDays(100);
        store.DropOld();
        Assert.Empty(store.Runs());
        Assert.Equal((1, 140L, (DateTime?)null), store.SoFar());
        store.FinishRun(store.StartRun("click"), 5, 0);
        store.DropOld();
        Assert.Equal((2, 145L, (DateTime?)at), store.SoFar());
    }

    // ---- The model ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Connect_test_look_and_ask_as_the_window_does_it()
    {
        var pc = Drives.Build(Person.Gamer);
        using var server = new FakeServer(new CarefulModel());
        using var t = new TestArea();
        var traces = new NoTraces();
        var steps = new List<string>();
        using (var s = new Session(At(t), pc.World, new FakeHands(pc), traces))
        {
            Assert.False(s.Model.Ready);
            Assert.NotNull(s.Model.Save("http://example.com/v1", "m", "")); // not on this PC and not https
            Assert.NotNull(s.Model.Save(server.Address, "", ""));
            Assert.Null(s.Model.Save(server.Address, "made-up", "sk-made-up"));
            Assert.Null(s.Model.Cleared);
            Assert.Throws<ModelException>(() => s.Model.Look());
            var n = 0;
            var (clearance, text) = await s.Model.Test(_ => n++);
            Assert.Equal((Clearance.Full, Clearance.Full, 60), (clearance, s.Model.Cleared!.Value, n));
            Assert.StartsWith("It may use every tool", text);
            Assert.All(server.Keys, k => Assert.Equal("Bearer sk-made-up", k));

            var plan = new PlanModel(s.Scan(ScanKind.Smart).Lines, pc);
            var before = plan.Chosen.Sum(l => l.Item.Size);
            var left = -1;
            var bar = new List<(int Closed, int All)>();
            var run = s.Model.Look(steps.Add, l => plan.Add(l), x => left = x, (c, a) => bar.Add((c, a)));
            Assert.Equal((EndKind.Finished, 0), ((await run.Run()).Kind, left));
            Assert.True(plan.Chosen.Sum(l => l.Item.Size) > before + (1L << 30));
            Assert.Contains(plan.Chosen, l => l.Item.Path.EndsWith("Texture Swapper", StringComparison.Ordinal) && l.FoundBy == "model");
            Assert.Contains("Checking who owns ModShelf", steps);
            // The window hears how far it is, from the first case on.
            Assert.Equal((bar[^1].All, bar[^1].All), bar[^1]);
            Assert.True(bar[^1].All >= s.Last!.Cases.Count);
            Assert.True(bar[0].Closed == 0 && bar[0].All >= s.Last!.Folders.Count);
            Assert.Equal(server.Bodies.Last(), s.Model.LastSent);
            // The key is in Windows' own store, never in the database.
            Assert.DoesNotContain("sk-made-up", s.Store.Get<Settings>("settings")!.ToString());
        }
        // The next start knows the test result. The same scan costs less, because what was decided is on record.
        using (var s = new Session(At(t), pc.World, new FakeHands(pc), traces))
        {
            Assert.Equal(Clearance.Full, s.Model.Cleared);
            s.Scan(ScanKind.Smart);
            var asked = server.Bodies.Count;
            await s.Model.Look().Run();
            Assert.InRange(server.Bodies.Count - asked, 1, steps.Count - 1);
            // Another name is another model: it has to take the test itself.
            Assert.Null(s.Model.Save(server.Address, "other", ""));
            Assert.Null(s.Model.Cleared);
            Assert.Null(traces.Key(server.Address));
        }
    }

    [Fact]
    public void Results_of_the_first_test_do_not_count_any_more()
    {
        using var t = new TestArea();
        var file = t.At(@"old\x.db");
        using (new Store(file)) { }
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            db.Open();
            using var c = db.CreateCommand();
            c.CommandText = "CREATE TABLE model_tests(address TEXT NOT NULL, model TEXT NOT NULL, taken TEXT NOT NULL, valid INTEGER NOT NULL, traps INTEGER NOT NULL, keeps INTEGER NOT NULL, clearance TEXT NOT NULL, PRIMARY KEY(address, model)) WITHOUT ROWID;"
                + "INSERT INTO model_tests VALUES('a','m',strftime('%Y-%m-%dT%H:%M:%fZ','now'),53,0,0,'Nothing')";
            c.ExecuteNonQuery();
        }
        using var store = new Store(file);
        Assert.Null(store.TestOf("a", "m"));
        store.SaveTest("a", "m", new Store.ModelTest(DateTime.UtcNow, 57, 0, 0, "Nothing", "too long"));
        Assert.Equal("too long", store.TestOf("a", "m")!.Why);
    }

    [Fact]
    public void What_the_AI_did_is_one_sentence()
    {
        PlanLine Line(long size) => new() { Item = new Item { Kind = ItemKind.Folder, Path = @"C:\a", Title = "a", Size = size }, Reason = Reason.LooksUnneeded, Group = "suggested", Decision = new Decision { Verdict = Verdict.YourCall, Why = "" }, FoundBy = "model" };
        Assert.Equal("The AI looked at 86 places. It added 2 things to this plan, 3 GB.", Words.AiDid(86, [Line(1L << 30), Line(2L << 30)]));
        Assert.Equal("The AI looked at 0 places. It found nothing to add to this plan.", Words.AiDid(0, []));
        Assert.Equal("The AI looked at 1 place. It added 1 thing to this plan, 5 bytes.", Words.AiDid(1, [Line(5)]));
    }

    [Fact]
    public void A_proven_folder_stands_for_what_is_inside_it()
    {
        PlanLine Line(string id, string path, ItemKind kind, Verdict v) => new() { Item = new Item { Id = id, Kind = kind, Path = path, Title = id, Size = 10 }, Reason = Reason.LooksUnneeded, Group = "leftovers", Decision = new Decision { Verdict = v, Why = "" } };
        var plan = new PlanModel([Line("1", @"C:\a\b\c.txt", ItemKind.File, Verdict.Proven), Line("2", @"C:\a", ItemKind.Folder, Verdict.YourCall)]);
        Assert.Equal(["1", "2"], plan.Lines.Select(l => l.Item.Id));
        Assert.True(plan.Add(Line("3", @"C:\a\d.txt", ItemKind.File, Verdict.Proven))); // inside a question
        // A part someone only suggests keeps its line too: whoever says no to the whole may say yes to it.
        Assert.True(plan.Add(Line("4", @"C:\a\e.txt", ItemKind.File, Verdict.YourCall)));
        Assert.True(plan.Add(Line("5", @"C:\a\b", ItemKind.Folder, Verdict.Proven)));
        Assert.Equal(["2", "3", "4", "5"], plan.Lines.Select(l => l.Item.Id));
        // The folder and three parts of it take up what the folder takes up.
        Assert.Equal(10, Item.SizeOf([.. plan.Lines.Select(l => l.Item)]));
        Assert.False(plan.Add(Line("6", @"C:\a\b\f", ItemKind.Folder, Verdict.Proven)));
        Assert.False(plan.Add(Line("7", @"C:\z", ItemKind.Folder, Verdict.Blocked)));
    }

    // ---- Other apps' uninstallers -------------------------------------------------------------------------------

    [Fact]
    public void Uninstall_commands_are_read_like_windows_does()
    {
        var pc = new FakePc();
        pc.File(@"C:\Program Files\Big App\un ins.exe", 10);
        pc.File(@"C:\Program Files\Big App\un.txt", 10);
        (string, string)? P(string c) => Uninstaller.Parse(c, pc);
        Assert.Equal((@"C:\Program Files\Big App\un ins.exe", "/S"), P("\"C:\\Program Files\\Big App\\un ins.exe\" /S"));
        Assert.Equal((@"C:\Program Files\Big App\un ins.exe", "/S _?=C:\\x y"), P(@"C:\Program Files\Big App\un ins.exe /S _?=C:\x y"));
        Assert.Equal("/X{11111111-2222-3333-4444-555555555555}", P("MsiExec.exe /I{11111111-2222-3333-4444-555555555555}")!.Value.Item2);
        Assert.StartsWith(Environment.SystemDirectory, P("MsiExec.exe /I{11111111-2222-3333-4444-555555555555}")!.Value.Item1);
        foreach (var bad in new[] { "", "\"C:\\x", @"C:\gone.exe /S", "\"C:\\gone.exe\"", @"cmd /c del C:\", @"C:\Program Files\Big App\un.txt", @"\\server\share\un.exe", "msiexec /quiet" }) Assert.Null(P(bad));
    }

    [Fact]
    public void Preview_starts_no_uninstaller_and_removes_no_store_app()
    {
        var pc = new FakePc();
        pc.File(@"C:\Apps\un.exe", 10);
        var hands = new FakeHands(pc);
        var (how, what, process) = Uninstaller.Start(new InstalledApp { Key = "x", Name = "X", UninstallCommand = @"C:\Apps\un.exe /S" }, pc, TestArea.Guard, hands, _ => throw new InvalidOperationException("started"));
        Assert.Equal((UninstallStart.Preview, @"C:\Apps\un.exe /S"), (how, what));
        Assert.Null(process);
        Assert.Equal(UninstallStart.Preview, Uninstaller.Start(StoreApp, pc, TestArea.Guard, hands).How);
        Assert.Empty(hands.RemovedPackages);
    }

    private static readonly InstalledApp StoreApp = new() { Key = "Maker.Game_1.0.0.0_x64__abc", Name = "Game", Source = "Store" };

    /// <summary>Only for a made-up PC: its hands are fakes and nothing is really launched.</summary>
    private static ChangeGuard Installed => ChangeGuard.Real(TestArea.Pc.Folders.Temp);

    [Fact]
    public void A_store_app_is_removed_by_unhaunt_itself()
    {
        var pc = new FakePc();
        var hands = new FakeHands(pc);
        Assert.Equal(UninstallStart.Removed, Uninstaller.Start(StoreApp, pc, Installed, hands).How);
        Assert.Equal(StoreApp.Key, Assert.Single(hands.RemovedPackages));
        hands.PackageRefusal = "It is part of Windows";
        var (how, what, _) = Uninstaller.Start(StoreApp, pc, Installed, hands);
        Assert.Equal((UninstallStart.Failed, "It is part of Windows"), (how, what));
    }

    [Fact]
    public void An_uninstaller_that_wants_rights_is_started_so_that_windows_asks()
    {
        var pc = new FakePc();
        pc.File(@"C:\Apps\un.exe", 10);
        var app = new InstalledApp { Key = "x", Name = "X", UninstallCommand = @"C:\Apps\un.exe /S" };
        var tries = new List<bool>();
        System.Diagnostics.Process? Ask(System.Diagnostics.ProcessStartInfo s, int answer)
        {
            tries.Add(s.UseShellExecute);
            Assert.Equal((@"C:\Apps\un.exe", "/S", ""), (s.FileName, s.Arguments, s.Verb));
            return !s.UseShellExecute ? throw new System.ComponentModel.Win32Exception(740) : answer == 0 ? null : throw new System.ComponentModel.Win32Exception(answer);
        }
        Assert.Equal(UninstallStart.Started, Uninstaller.Start(app, pc, Installed, new FakeHands(pc), s => Ask(s, 0)).How);
        Assert.Equal([false, true], tries);
        Assert.Equal(UninstallStart.Declined, Uninstaller.Start(app, pc, Installed, new FakeHands(pc), s => Ask(s, 1223)).How);
        Assert.Equal(UninstallStart.Failed, Uninstaller.Start(app, pc, Installed, new FakeHands(pc), s => Ask(s, 5)).How);
        // A command that cannot be read starts nothing, and opens no page either.
        var (how, what, _) = Uninstaller.Start(app with { UninstallCommand = @"cmd /c del C:\" }, pc, Installed, new FakeHands(pc), _ => throw new InvalidOperationException("started"));
        Assert.Equal((UninstallStart.Failed, "Its uninstall command cannot be read, so nothing was started."), (how, what));
    }

    [Fact]
    public void A_real_program_in_the_test_folder_is_started_as_an_uninstaller()
    {
        using var area = new TestArea();
        var program = Path.Combine(area.Folder, "un ins.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), program);
        var (how, _, process) = Uninstaller.Start(new InstalledApp { Key = "x", Name = "X", UninstallCommand = $"\"{program}\" /user" }, area.Files, Installed, area.Hands);
        Assert.Equal(UninstallStart.Started, how);
        using (process) { Assert.True(process!.WaitForExit(20_000)); Assert.Equal(0, process.ExitCode); }
    }

    [Fact]
    public void Windows_is_asked_to_remove_a_package_and_its_answer_comes_back()
    {
        // No such package exists, so nothing can be removed. This shows that the call reaches Windows and returns its no.
        var result = new RealHands(Installed, TestArea.Pc.Files).RemovePackage("UnhauntTest.NoSuchApp_1.0.0.0_x64__8wekyb3d8bbwe");
        Assert.Equal(HandState.Failed, result.State);
        Assert.False(string.IsNullOrWhiteSpace(result.Why));
    }

    [Fact]
    public void What_winget_installed_is_uninstalled_by_winget()
    {
        var pc = new FakePc();
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
        Assert.Null(Uninstaller.Parse("winget uninstall --product-code a.b", pc));
        pc.File(winget, 0);
        Assert.Equal((winget, "uninstall --product-code a.b"), Uninstaller.Parse("winget uninstall --product-code a.b", pc));
        Assert.Null(Uninstaller.Parse("winget install a.b", pc));
        // The real one is an alias, not an ordinary file. It is found all the same. Nothing is started.
        Assert.Equal((winget, "uninstall --product-code a.b"), Uninstaller.Parse("winget uninstall --product-code a.b", TestArea.Pc.Files));
    }

    [Fact]
    public void The_apps_page_lists_each_app_once_with_size_and_last_use()
    {
        var pc = new FakePc();
        pc.File(@"C:\Apps\One\one.exe", 3000);
        pc.File(pc.Local + @"\One\state.dat", 500);
        InstalledApp A(string key, string name, string source, string? folder, string? un, bool hidden = false) => new() { Key = key, Name = name, Source = source, InstallFolder = folder, UninstallCommand = un, Hidden = hidden, Version = "1.0" };
        var sources = new[] { new AppSource("Windows", false, [A("a", "One", "Windows", @"C:\Apps\One\", "x"), A("h", "Runtime part", "Windows", null, null, true)]), new AppSource("winget", false, [A("b", "One", "winget", null, null)]) };
        var used = new Dictionary<string, DateTime> { [@"C:\Apps\One\one.exe"] = pc.Now };
        var line = Assert.Single(AppList.From(sources, used));
        Assert.Equal(("a", (DateTime?)pc.Now, true), (line.App.Key, line.LastUsed, line.CanUninstall));
        var measured = new List<AppLine>();
        AppList.Measure([line], pc, [(pc.Local + @"\One", "One")], measured.Add, default);
        Assert.Equal(3500, Assert.Single(measured).Size);
    }

    // ---- Leaving ------------------------------------------------------------------------------------------------

    [Fact]
    public void The_uninstall_hook_takes_all_traces_even_if_one_fails()
    {
        using var t = new TestArea();
        t.Write(@"velopack\velopack_HappyGamerGoose.Unhaunt.log");
        t.Write(@"velopack\velopack.log", "[setup:1] Package ID: HappyGamerGoose.Unhaunt\n[setup:1] Finished");
        var traces = new NoTraces { Fail = true };
        traces.SaveKey("https://a", "secret");
        traces.StartWithWindows("x");
        InstallHooks.TakeTraces(traces, t.Folder);
        Assert.Equal(["key", "menu", "run"], traces.Dropped.Order());
        Assert.False(traces.StartsWithWindows);
        Assert.False(Directory.Exists(t.At("velopack")));
    }

    [Fact]
    public void The_logs_of_other_apps_stay()
    {
        using var t = new TestArea();
        var other = t.Write(@"velopack\velopack_Other.App.log");
        var shared = t.Write(@"velopack\velopack.log", "Package ID: HappyGamerGoose.Unhaunt\n");
        t.Write(@"velopack\velopack_HappyGamerGoose.Unhaunt.log");
        InstallHooks.TakeTraces(new NoTraces(), t.Folder);
        Assert.Equal([shared, other], Directory.GetFiles(t.At("velopack")).Order(StringComparer.Ordinal));
        File.Delete(other);
        File.WriteAllText(shared, "Package ID: HappyGamerGoose.Unhaunt\nPackage ID: Other.App\n");
        InstallHooks.TakeTraces(new NoTraces(), t.Folder);
        Assert.True(File.Exists(shared));
    }

    [Fact]
    public void Settings_saved_with_a_token_limit_still_open()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<Settings>("""{"Address":"http://localhost:1/v1","Model":"mine","TokensPerScan":400000,"SendText":true}""", Store.Json)!;
        Assert.Equal(("mine", true, true), (s.Model, s.SendText, s.HasModel));
        Assert.DoesNotContain("Tokens", System.Text.Json.JsonSerializer.Serialize(s, Store.Json));
    }

    [Fact]
    public void Windows_list_of_apps_shows_two_version_numbers()
    {
        Assert.Equal("1.2", InstallHooks.Version);
        using var t = new TestArea();
        var key = RegPath.SubPath(t.Key) + @"\entry";
        const string root = @"C:\Users\ann\AppData\Local\HappyGamerGoose.Unhaunt";
        // Without an entry it makes none.
        Assert.False(RealTraces.ShowVersion(key, root, "1.2"));
        using (var none = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key)) Assert.Null(none);

        using var entry = t.Registry("entry");
        entry.SetValue("DisplayName", "Unhaunt");
        entry.SetValue("InstallLocation", root);
        Assert.False(RealTraces.ShowVersion(key, root, "1.2")); // no version, nothing to correct
        entry.SetValue("DisplayVersion", "1.2.0");
        Assert.False(RealTraces.ShowVersion(key, root + " copy", "1.2")); // the entry of another folder
        Assert.Equal("1.2.0", entry.GetValue("DisplayVersion"));
        Assert.True(RealTraces.ShowVersion(key, root.ToUpperInvariant() + @"\", "1.2"));
        Assert.Equal("1.2", entry.GetValue("DisplayVersion"));
        Assert.False(RealTraces.ShowVersion(key, root, "1.2")); // right already
        Assert.Equal(["DisplayName", "DisplayVersion", "InstallLocation"], entry.GetValueNames().Order(StringComparer.Ordinal));
        // Not being allowed to is no reason for the app not to start.
        InstallHooks.ShowVersion(new NoTraces { Fail = true }, root);
    }

    [Fact]
    public void A_second_setup_keeps_history_and_backups()
    {
        using var t = new TestArea();
        // What Velopack leaves for a moment: the old folder under another name. Beside it, another app of the same maker.
        const string old = "HappyGamerGoose.gUjU5qzZO75nyVMc", mine = "HappyGamerGoose.Unhaunt";
        t.Write(old + @"\current\Unhaunt.exe");
        t.Write(old + @"\data\unhaunt.db", "history");
        t.Write(old + @"\data\backups\1.reg", "backup");
        t.Write(@"HappyGamerGoose.Vantage\data\unhaunt.db", "not mine", 0);
        t.Write(@"HappyGamerGoose.aaaaaaaaaaaaaaaa\data\other.db", "not mine", 0);
        t.Write(mine + @"\current\Unhaunt.exe");
        // The helper believes only files that belong to the administrators, and a copy would belong to the user. So these move.
        t.Write(old + @"\data\backups\admin\3.json", "receipt");
        var made = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        Directory.SetCreationTimeUtc(t.At(old + @"\data\backups\admin"), made);
        InstallHooks.KeepData(t.At(mine));
        Assert.Equal("receipt", File.ReadAllText(t.At(mine + @"\data\backups\admin\3.json")));
        Assert.Equal(made, Directory.GetCreationTimeUtc(t.At(mine + @"\data\backups\admin")));
        Assert.Equal(("history", "backup"), (File.ReadAllText(t.At(mine + @"\data\unhaunt.db")), File.ReadAllText(t.At(mine + @"\data\backups\1.reg"))));
        Assert.True(File.Exists(t.At(old + @"\data\unhaunt.db"))); // if Setup fails after this, it goes back to the old folder
        // A first install finds nothing, and data that is already there is never overwritten.
        File.WriteAllText(t.At(mine + @"\data\unhaunt.db"), "newer");
        InstallHooks.KeepData(t.At(mine));
        Assert.Equal("newer", File.ReadAllText(t.At(mine + @"\data\unhaunt.db")));
        InstallHooks.KeepData(t.At(@"empty\HappyGamerGoose.Unhaunt"));
        Assert.False(Directory.Exists(t.At(@"empty\HappyGamerGoose.Unhaunt\data")));
    }

    [Theory, InlineData(0, "0 bytes"), InlineData(1536, "2 KB"), InlineData(6_549_825_126, "6.1 GB"), InlineData(1023L << 20, "1 GB"), InlineData(500L << 20, "500 MB"), InlineData(1, "1 byte")]
    public void Sizes_read_like_in_explorer(long bytes, string text) => Assert.Equal(text, Words.Size(bytes).Replace(',', '.'));

    /// <summary>Remembers what it was told. Nothing reaches the real Credential Manager or Run key.</summary>
    public sealed class NoTraces : ITraces
    {
        private (string, string)? _key;
        public List<string> Dropped { get; } = [];
        public bool Fail { get; init; }
        public string? Key(string address) => _key is var (a, k) && a == address ? k : null;
        public void SaveKey(string address, string key) => _key = (address, key);
        public void DropKey() { _key = null; Dropped.Add("key"); if (Fail) throw new IOException(); }
        public bool StartsWithWindows { get; private set; }
        public void StartWithWindows(string? program) { StartsWithWindows = program is not null; if (program is null) { Dropped.Add("run"); if (Fail) throw new UnauthorizedAccessException(); } }
        public void DropMenu() => Dropped.Add("menu");
        public void DropIcon(string program) => Dropped.Add("icon of " + program);
        public void ShowVersion(string root, string version) { if (Fail) throw new UnauthorizedAccessException(); }
    }
}
