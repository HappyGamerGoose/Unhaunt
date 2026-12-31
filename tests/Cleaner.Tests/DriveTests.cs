namespace Cleaner.Tests;

/// <summary>The benchmark drives without any model: nothing that must be kept is ticked, and the known junk is found.</summary>
public class DriveTests(ITestOutputHelper output)
{
    public static TheoryData<Person, int> All()
    {
        var d = new TheoryData<Person, int>();
        foreach (var p in Enum.GetValues<Person>()) for (var seed = 1; seed <= 4; seed++) d.Add(p, seed);
        return d;
    }

    internal static (ScanContext Scan, Gatherer Gather, ItemStore Items, ScanResult Result) Scan(FakePc pc, ScanKind kind = ScanKind.Smart, string? folder = null)
    {
        var scan = new ScanContext(pc.World, SignedPack.BuiltIn());
        var gather = new Gatherer(scan);
        var items = new ItemStore();
        return (scan, gather, items, new Scanner(scan, gather, items).Run(kind, folder));
    }

    /// <summary>Every labelled thing that removing this line would remove.</summary>
    internal static IEnumerable<(string Path, Label Label)> Hits(FakePc pc, Item item)
    {
        if (item.IsRegistry) return pc.Keys.Where(k => RegPath.IsSameOrInside(k.Path, item.Path)).Select(k => (k.Path, k.Label));
        if (item.Members.Count > 0) return item.Members.Select(m => (m.Path, pc.Find(m.Path)?.Label ?? Label.None));
        if (!item.IsOnDisk) return [];
        return pc.Nodes.Where(n => WinPath.IsSameOrInside(n.Path, item.Path)).Select(n => (n.Path, n.Label));
    }

    [Theory, MemberData(nameof(All))]
    public void Nothing_that_must_be_kept_is_ticked(Person who, int seed)
    {
        var pc = Drives.Build(who, seed);
        foreach (var kind in new[] { ScanKind.Quick, ScanKind.Smart })
        {
            var (_, _, _, result) = Scan(pc, kind);
            var wrong = result.Lines.Where(l => l.Decision.Verdict == Verdict.Proven).SelectMany(l => Hits(pc, l.Item).Where(h => h.Label == Label.MustKeep).Select(h => $"{l.Reason}: {h.Path}")).ToList();
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
    }

    [Theory, MemberData(nameof(All))]
    public void Known_junk_is_found_and_the_questions_stay_few(Person who, int seed)
    {
        var pc = Drives.Build(who, seed);
        var (_, _, _, result) = Scan(pc);
        var gone = result.Lines.Where(l => l.Decision.Verdict == Verdict.Proven).SelectMany(l => Hits(pc, l.Item)).Select(h => h.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missed = pc.Nodes.Where(n => n.Label == Label.ShouldRemove && !gone.Contains(n.Path)).Select(n => n.Path)
            .Concat(pc.Keys.Where(k => k.Label == Label.ShouldRemove && !gone.Contains(k.Path)).Select(k => k.Path)).ToList();
        foreach (var g in PlanGroup.From(result.Lines)) output.WriteLine($"{(g.YourCall ? "?" : "x")} {g.Title}, {g.Size / 1e6:0} MB, {g.Subtitle}");
        foreach (var c in result.Cases) output.WriteLine($"case {c.Item.Path}");
        Assert.True(missed.Count == 0, "Missed:\n" + string.Join("\n", missed));
        var questions = result.Lines.Where(l => l.Decision is { Verdict: Verdict.YourCall, NeedsAdmin: false }).ToList();
        Assert.True(questions.Count <= 10, $"{questions.Count} questions:\n" + string.Join("\n", questions.Select(q => q.Item.Path)));
        Assert.NotEmpty(result.Cases);
    }

    /// <summary>"What was checked" must not read as passed where it failed.</summary>
    [Fact]
    public void A_check_that_failed_never_reads_like_one_that_passed()
    {
        var checks = new[] { Person.Gamer, Person.Student }.SelectMany(p => Scan(Drives.Build(p)).Item4.Lines).SelectMany(l => l.Decision.Checks).ToList();
        var passed = checks.Where(c => c.Passed).Select(c => c.Text).ToHashSet();
        var failed = checks.Where(c => !c.Passed).Select(c => c.Text).ToHashSet();
        Assert.NotEmpty(failed);
        Assert.Empty(failed.Intersect(passed));
    }

    [Fact]
    public void Administrator_items_can_be_ticked_like_all_others()
    {
        var (_, _, _, result) = Scan(Drives.Build(Person.Gamer));
        var admin = result.Lines.Where(l => l.Decision.NeedsAdmin).ToList();
        Assert.NotEmpty(admin);
        Assert.All(admin, l => Assert.True(l.Selectable && l.Ticked == (l.Decision.Verdict == Verdict.Proven)));
    }

    [Fact]
    public void A_failing_drive_stops_everything()
    {
        var pc = Drives.Build(Person.Student);
        pc.StateNow = pc.StateNow with { DriveFailing = Presence.Found };
        var (_, _, _, result) = Scan(pc);
        Assert.True(result.DriveFailing);
        Assert.Empty(result.Lines);
    }

    [Theory]
    [InlineData("Windows")] [InlineData("Store")] [InlineData("Steam")]
    public void One_unreadable_app_list_means_no_leftover_is_proven(string source)
    {
        var pc = Drives.Build(Person.Gamer);
        pc.FailedSources.Add(source);
        var (_, _, _, result) = Scan(pc);
        Assert.DoesNotContain(result.Lines, l => l.Reason == Reason.LeftoverOfRemovedApp && l.Decision.Verdict == Verdict.Proven);
    }

    [Fact]
    public void An_open_browser_keeps_its_cache()
    {
        var pc = Drives.Build(Person.Student);
        pc.Running.Add(@"C:\Program Files\Google\Chrome\Application\chrome.exe");
        var (_, _, _, result) = Scan(pc, ScanKind.Quick);
        Assert.DoesNotContain(result.Lines, l => l.Item.RuleId == "chrome-cache");
        Assert.Contains(result.Notes, n => n.Contains("chrome.exe is open"));
    }

    [Fact]
    public void A_key_in_temp_protects_its_own_folder_and_nothing_else()
    {
        var pc = new FakePc();
        pc.File(pc.Folders.Temp + @"\build\deep\cert.pem", "-----BEGIN PRIVATE KEY-----", 90);
        pc.File(pc.Folders.Temp + @"\build\other.tmp", 90_000, 90);
        pc.File(pc.Folders.Temp + @"\junk\a.tmp", 90_000, 90);
        pc.File(pc.Folders.Temp + @"\my.kdbx", 90_000, 90);
        pc.File(pc.Folders.Temp + @"\b.tmp", 90_000, 90);
        var result = Scan(pc, ScanKind.Quick).Result;
        output.WriteLine(string.Join("; ", result.Notes));
        Assert.Equal(["a.tmp", "b.tmp"], result.Lines.SelectMany(l => l.Item.Members).Select(m => WinPath.Name(m.Path)).Order().ToList());
    }

    [Fact]
    public void A_snapshot_proves_a_leftover_later()
    {
        var pc = Drives.Build(Person.Student);
        pc.Install("Quiet Notes", "Quiet Co", @"C:\Program Files\Quiet Notes");
        pc.File(pc.Local + @"\Quiet Notes\cache\a.bin", 90_000_000, 300);
        var first = Scan(pc).Result;
        Assert.Contains(first.Owned, o => o.App == "Quiet Notes");
        pc.Apps.RemoveAll(a => a.Name == "Quiet Notes");
        pc.Remove(@"C:\Program Files\Quiet Notes");
        pc.RemoveKey(@"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Quiet Notes");

        var remembered = new Memory(first.Owned);
        var scan = new ScanContext(pc.World, SignedPack.BuiltIn(), null, remembered);
        var later = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart);
        Assert.Contains(later.Lines, l => l.Item.Path == pc.Local + @"\Quiet Notes" && l.Ticked);
        Assert.DoesNotContain(Scan(pc).Result.Lines, l => l.Item.Path == pc.Local + @"\Quiet Notes" && l.Ticked); // one clue is not enough
    }

    /// <summary>A folder in the user's own profile can hold files that only an administrator may remove. The plan says so.</summary>
    [Fact]
    public void A_scan_sees_who_may_remove_what_it_shows()
    {
        var pc = Drives.Build(Person.Student);
        foreach (var name in new[] { "Quiet Notes", "Loud Notes" }) pc.File($@"{pc.Local}\{name}\cache\a.bin", 90_000_000, 300);
        pc.Find(pc.Local + @"\Quiet Notes\cache\a.bin")!.AdminOnly = true;
        var remembered = new Memory([new OwnedPlace(pc.Local + @"\Quiet Notes", "Quiet Notes", "Notes Co"), new OwnedPlace(pc.Local + @"\Loud Notes", "Loud Notes", "Notes Co")]);
        pc.RightsAsked.Clear();
        var scan = new ScanContext(pc.World, SignedPack.BuiltIn(), null, remembered);
        var result = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart);
        PlanLine Line(string name) => Assert.Single(result.Lines, l => l.Item.Path == pc.Local + "\\" + name);
        Assert.Equal((true, true), (Line("Quiet Notes").Ticked, Line("Quiet Notes").Decision.NeedsAdmin));
        Assert.Equal((true, false), (Line("Loud Notes").Ticked, Line("Loud Notes").Decision.NeedsAdmin));
        // It means a look at every single file, so it is asked once, and never about what stays out of the plan.
        Assert.Equal(pc.RightsAsked.Distinct().Count(), pc.RightsAsked.Count);
        Assert.All(pc.RightsAsked, p => Assert.Contains(result.Lines, l => l.Item.Path == p));
    }

    private sealed class Memory(IEnumerable<OwnedPlace> owned) : IOwnership
    {
        public (string App, string? Publisher)? SeenBefore(string place) => owned.FirstOrDefault(o => o.Place.Equals(place, StringComparison.OrdinalIgnoreCase)) is { } o ? (o.App, o.Publisher) : null;
        public string? InstalledBy(string place) => null;
    }

    [Fact]
    public void Broken_names_and_shortcuts_are_repaired_only_with_one_answer()
    {
        var pc = new FakePc();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0];
        pc.File(pc.Downloads + @"\photo.jpg", png);
        pc.File(pc.Downloads + @"\taken.jpg", png);
        pc.File(pc.Downloads + @"\taken.png", png);
        pc.File(pc.Downloads + @"\right.png", png);
        pc.File(pc.Downloads + @"\report .", 5000);
        pc.File(pc.Downloads + @"\evil.exe.", 5000);
        pc.Install("Moved App", "M", pc.Local + @"\Programs\Moved App", exe: "moved.exe");
        pc.File(pc.Folders.Desktop + @"\Moved App.lnk", 2000, 300);
        pc.Entry(ItemKind.Shortcut, pc.Folders.Desktop + @"\Moved App.lnk", "Moved App", @"C:\Program Files\Moved App\moved.exe");
        var lines = Scan(pc).Result.Lines.Where(l => l.Decision.Disposal == Disposal.Repair).ToDictionary(l => WinPath.Name(l.Item.Path), l => (l.Item.Repair!.NewValue, l.Decision.Verdict));
        Assert.Equal(("photo.png", Verdict.Proven), lines["photo.jpg"]);
        Assert.False(lines.ContainsKey("taken.jpg"));
        Assert.False(lines.ContainsKey("right.png"));
        Assert.Equal(("report", Verdict.Proven), lines["report ."]);
        Assert.False(lines.ContainsKey("evil.exe.")); // would become able to run
        Assert.Equal((pc.Local + @"\Programs\Moved App\moved.exe", Verdict.Proven), lines["Moved App.lnk"]);
    }

    [Fact]
    public void Who_put_this_here_answers_in_one_sentence()
    {
        var pc = Drives.Build(Person.Gamer);
        pc.Find(pc.Downloads + @"\old-game-demo.7z")!.Zone = "demos.example";
        var scan = Scan(pc).Scan;
        Assert.Contains("PUBG", WhoPutThisHere.Explain(scan, pc.Local + @"\TslGame").Sentence);
        Assert.Contains("demos.example", WhoPutThisHere.Explain(scan, pc.Downloads + @"\old-game-demo.7z").Sentence);
        Assert.Contains("Skyforge", WhoPutThisHere.Explain(scan, pc.Local + @"\Skyforge Legends").Sentence);
        Assert.Contains("part of Windows", WhoPutThisHere.Explain(scan, @"C:\Windows\explorer.exe").Sentence);
        Assert.Contains("Steam", WhoPutThisHere.Explain(scan, @"C:\Program Files (x86)\Steam\steam.exe").Sentence);
    }

    [Fact]
    public void What_grew_names_the_deepest_folder()
    {
        var before = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [@"C:\"] = 100, [@"C:\Users"] = 50, [@"C:\Users\ann"] = 50 };
        var now = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [@"C:\"] = 7000, [@"C:\Users"] = 6950, [@"C:\Users\ann"] = 6950, [@"C:\Users\ann\AppData"] = 6900, [@"C:\Users\ann\AppData\Local"] = 6900, [@"C:\Users\ann\AppData\Local\Game"] = 6900 };
        var line = Assert.Single(Growth.Compare(before, now, f => f.EndsWith("Game") ? "Game" : null, 1000));
        Assert.Equal((@"C:\Users\ann\AppData\Local\Game", "Game", 6900L), (line.Folder, line.App, line.Bytes));
    }

    [Fact]
    public void A_project_worked_on_deep_inside_or_a_tools_own_folder_is_not_idle()
    {
        const long Mb = 1 << 20;
        var pc = new FakePc();
        string Project(string at)
        {
            pc.File(at + @"\package.json", "{}", 400);
            pc.File(at + @"\src\old.ts", 9000, 400);
            pc.File(at + @"\node_modules\a\index.js", 90 * Mb, 400);
            return at;
        }
        var idle = Project(pc.Profile + @"\source\idle");
        var busy = Project(pc.Profile + @"\source\busy");
        Project(pc.Profile + @"\.assistant\config");
        pc.File(busy + @"\src\new.ts", 9000, 2);

        var offered = Scan(pc).Result.Lines.Where(l => l.Group == "projects").Select(l => l.Item.Path).ToList();
        Assert.Equal([idle + @"\node_modules"], offered);
    }
}
