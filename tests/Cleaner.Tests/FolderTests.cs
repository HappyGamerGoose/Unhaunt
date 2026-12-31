using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cleaner.Agent;

namespace Cleaner.Tests;

/// <summary>In a Smart scan every large folder of the PC is a case for the model. What it may see, open and offer.</summary>
public class FolderTests(ITestOutputHelper output)
{
    private const long MB = 1L << 20;

    private static JsonObject With(string learned, params (string Name, object Value)[] f)
    {
        var o = new JsonObject { ["learned"] = learned };
        foreach (var (name, v) in f) o[name] = v is string[] a ? new JsonArray([.. a.Select(x => (JsonNode)x)]) : (string)v;
        return o;
    }

    /// <summary>Says this about each folder of one of these names, and keeps every other.</summary>
    private sealed class Picker(string[] names, Func<string, string, (string, JsonObject)>? verdict = null) : ScriptedModel
    {
        /// <summary>Which case was asked about, one entry a request.</summary>
        public List<string> Asked { get; } = [];
        public List<string> Texts { get; } = [];
        protected override (string?, JsonObject?) Answer(ModelRequest r)
        {
            Texts.Add(r.System + r.Lines + r.Status + string.Join("\n", r.Steps.Select(s => s.Arguments + s.Result)));
            Asked.Add(Case(r));
            var id = ItemOf(r);
            var about = r.Status.Split('\n').FirstOrDefault(l => l.StartsWith(id, StringComparison.Ordinal)) ?? "";
            return verdict is not null && names.Any(n => about.Contains(n, StringComparison.OrdinalIgnoreCase)) ? verdict(id, r.Status) : ("keep", With("x", ("items", new[] { id }), ("explain", "It stays.")));
        }
    }

    private static (string, JsonObject) Recycle(string id, string reason, string explain) => ("recycle", With("x", ("items", new[] { id }), ("reason", reason), ("explain", explain)));

    [Fact]
    public void It_goes_through_folders_no_rule_knows_and_its_opinion_is_never_ticked()
    {
        var pc = new FakePc();
        foreach (var part in new[] { "a", "b" }) pc.File(pc.Profile + $@"\Old builds\2019\{part}.bin", 350 * MB, 900);
        pc.File(@"C:\Games shelf\readme.bin", 300 * MB, 900);
        var model = new Picker(["Old builds"], (id, _) => Recycle(id, "looks_unneeded", "Build results from 2019 that nothing uses."));
        var r = BenchmarkTests.Run(pc, model);
        Assert.Empty(r.Scan.Cases); // the rules alone had nothing to say about any of this
        Assert.Equal([pc.Profile + @"\Old builds", @"C:\Games shelf"], r.Scan.Folders.Select(f => f.Path));
        var line = Assert.Single(r.Added);
        Assert.Equal((pc.Profile + @"\Old builds", Verdict.YourCall, "suggested", false), (line.Item.Path, line.Decision.Verdict, line.Group, line.Ticked));
        Assert.Equal((2, 0), (r.End.Closed, r.End.StillOpen));
        var group = Assert.Single(PlanGroup.From(r.Added));
        Assert.Equal(("The AI thinks Old builds can go", "Build results from 2019 that nothing uses."), (group.Title, group.Subtitle));
    }

    [Fact]
    public void What_must_stay_or_is_known_is_not_even_on_the_list()
    {
        var pc = new FakePc();
        var f = pc.Folders;
        string[] never =
        [
            f.Documents + @"\Thesis", f.Pictures + @"\Raw", f.Desktop + @"\Stuff", f.Profile + @"\OneDrive\Work", f.Windows + @"\Fonts2", f.OwnFolder + @"\data",
            @"C:\Program Files\Paint Thing\data", @"C:\Tools\Runner\data", @"C:\Kept by the owner\x",
        ];
        foreach (var n in never) pc.File(n + @"\big.bin", 400 * MB, 500);
        pc.Install("Paint Thing", "Paint People", @"C:\Program Files\Paint Thing");
        pc.Program(@"C:\Tools\Runner\runner.exe", "Runner", "Run Inc");
        pc.Running.Add(@"C:\Tools\Runner\runner.exe");
        pc.File(@"C:\Free\big.bin", 400 * MB, 500);
        var scan = new ScanContext(pc.World, SignedPack.BuiltIn(), [@"C:\Kept by the owner"]);
        var result = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart);
        output.WriteLine(string.Join("\n", result.Folders.Select(x => $"{x.Size / MB} MB {x.Path} {x.App}")));
        Assert.Equal([@"C:\Free"], result.Folders.Select(x => x.Path));
    }

    /// <summary>The owner's case. The AI had seen "lib" and "d57" as folders of their own, and took them for unneeded.</summary>
    [Fact]
    public void It_sees_whole_packages_and_nothing_of_google_drive()
    {
        var pc = new FakePc();
        var package = pc.Profile + @"\.nuget\packages\uno.ui.hotdesign";
        foreach (var part in new[] { "lib", "tools" }) pc.File($@"{package}\1.23.68\{part}\net9.0\big.bin", 300 * MB, 200);
        pc.File(package + @"\1.23.68\.nupkg.metadata", 200, 200);
        pc.File(pc.Profile + @"\.nuget\packages\other\2.0.0\lib\big.bin", 700 * MB, 200);
        foreach (var n in new[] { 57, 59 }) pc.File($@"{pc.Local}\Google\DriveFS\1067\content_cache\d{n}\{n}00", 500 * MB, 200);

        // A model that insists on a part only hears why not.
        var scan = new ScanContext(pc.World, SignedPack.BuiltIn());
        var gather = new Gatherer(scan);
        foreach (var (path, why) in new[] { (package + @"\1.23.68\lib", "This is only a part of a NuGet package"), (pc.Local + @"\Google\DriveFS\1067\content_cache\d57", "Google Drive keeps files here") })
        {
            var folder = gather.FromFolder(path)!;
            var d = gather.Decide(gather.Gather(folder, Reason.LooksUnneeded), Reason.LooksUnneeded);
            Assert.Equal(Verdict.Blocked, d.Verdict);
            Assert.StartsWith(why, d.Why);
            Assert.Null(gather.FromCacheFolder(folder, Reason.RebuildableCache, _ => false));
        }

        var r = BenchmarkTests.Run(pc, new Picker(["packages", "uno", "DriveFS", "content", "d57", "d59"], (id, _) => Recycle(id, "looks_unneeded", "An old package.")));
        output.WriteLine(string.Join("\n", r.Scan.Folders.Select(f => f.Path).Concat(r.Scan.Cases.Select(c => c.Item.Path)).Concat(r.Added.Select(l => "added " + l.Item.Path))));
        Assert.Contains(r.Added, l => l.Item.Path == package && l is { Selectable: true, Ticked: false }); // whole, it is the owner's call
        Assert.All(r.Scan.Folders.Select(f => f.Path).Concat(r.Scan.Cases.Select(c => c.Item.Path)).Concat(r.Added.Select(l => l.Item.Path)), p =>
        {
            Assert.DoesNotContain("DriveFS", p);
            Assert.False(p.StartsWith(package + @"\1.23.68\", StringComparison.OrdinalIgnoreCase), p);
        });
    }

    /// <summary>An old cache can hold whole packages. Taking the old files of one apart would leave half of it.</summary>
    [Fact]
    public void Old_files_of_a_cache_leave_the_packages_in_it_alone()
    {
        var pc = new FakePc();
        var cache = pc.Profile + @"\Studio\build cache";
        pc.File(cache + @"\old.bin", 20 * MB, 60);
        pc.File(cache + @"\archive-v0\XqTz\torch\model.bin", 200 * MB, 60);
        pc.File(cache + @"\web\node_modules\x\data.bin", 200 * MB, 60);
        var gather = new Gatherer(new ScanContext(pc.World, SignedPack.BuiltIn()));
        var old = gather.FromCacheFolder(gather.FromFolder(cache)!, Reason.RebuildableCache, _ => false)!;
        Assert.Equal([cache + @"\old.bin"], old.Members.Select(m => m.Path));
    }

    [Theory, MemberData(nameof(DriveTests.All), MemberType = typeof(DriveTests))]
    public void Nothing_on_the_list_is_protected_or_settled_already(Person who, int seed)
    {
        var (scan, _, _, result) = DriveTests.Scan(Drives.Build(who, seed));
        output.WriteLine(string.Join("\n", result.Folders.Select(x => $"{x.Size / MB} MB {x.Path} {x.App}")));
        foreach (var f in result.Folders)
        {
            Assert.Null(scan.Places.WhyProtected(f.Path, true, Reason.LooksUnneeded));
            Assert.False(scan.Places.IsPersonalPlace(f.Path) || scan.Places.InSyncFolder(f.Path));
            Assert.DoesNotContain(result.Cases, c => WinPath.IsSameOrInside(f.Path, c.Item.Path));
            Assert.DoesNotContain(result.Lines, l => l.Item.Kind is ItemKind.Folder or ItemKind.FileGroup && WinPath.IsSameOrInside(f.Path, l.Item.Path));
        }
        // Only a Smart scan has the list.
        Assert.Empty(DriveTests.Scan(Drives.Build(who, seed), ScanKind.Quick).Result.Folders);
    }

    [Fact]
    public void Every_large_folder_is_a_case_however_many_there_are()
    {
        var pc = new FakePc();
        for (var i = 0; i < 150; i++) pc.File($@"C:\Things with a rather long name number {i:000}\x.bin", (200 + i) * MB, 500);
        var model = new Picker([]);
        var r = BenchmarkTests.Run(pc, model);
        Assert.Equal((EndKind.Finished, 150, 150, 0), (r.End.Kind, r.Scan.Folders.Count, r.End.Closed, r.End.StillOpen));
        Assert.Equal(@"C:\Things with a rather long name number 149", r.Scan.Folders[0].Path);
        Assert.Equal(150, model.Asked.Distinct().Count());
        output.WriteLine($"{r.End.Tokens:N0} tokens, largest request {model.LargestRequest:N0}");
        Assert.True(model.LargestRequest <= Limits.RequestTokens);
    }

    [Fact]
    public void What_the_model_reads_of_them_names_no_owner()
    {
        var pc = new FakePc("wilhelmina");
        pc.File(pc.Profile + @"\old stuff\x.bin", 400 * MB, 500);
        pc.File(@"C:\Backup of wilhelmina\x.bin", 400 * MB, 500);
        pc.File(pc.Local + @"\Wilhelmina Tools\deep\x.bin", 400 * MB, 500);
        pc.File(pc.Folders.Documents + @"\Divorce\x.bin", 400 * MB, 500);
        var model = new Picker([]);
        BenchmarkTests.Run(pc, model);
        foreach (var secret in new[] { "wilhelmina", "Divorce", @":\" }) Assert.All(model.Texts, t => Assert.DoesNotContain(secret, t, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(model.Texts, t => t.Contains("old stuff", StringComparison.Ordinal));
    }

    /// <summary>A case once closed with the first thing staged in it, and the next part was only found by the next check.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public void A_folder_stays_open_until_all_of_it_is_decided(bool goesInCircles)
    {
        var pc = new FakePc();
        foreach (var part in new[] { "old", "older", "mine" }) pc.File($@"C:\Store\{part}\x.bin", 300 * MB, 900);
        var (n, ids) = (0, new Dictionary<string, string>());
        var results = new List<string>();
        var model = new Wild(r =>
        {
            var id = Regex.Match(r.Status, @"i_\d{4,}").Value;
            if (!r.Status.Contains("\"Store\"", StringComparison.Ordinal)) return ("keep", With("x", ("items", new[] { id }), ("explain", "It stays.")));
            if (r.Steps.Count > 0) results.Add(r.Steps[^1].Result);
            foreach (Match m in Regex.Matches(string.Join("\n", r.Steps.Select(s => s.Result)), @"(i_\d{4,}) ""(old|older)""")) ids[m.Groups[2].Value] = m.Groups[1].Value;
            return n++ switch
            {
                0 => ("look_inside", With("x", ("items", new[] { id }))),
                1 => Recycle(ids["old"], "looks_unneeded", "Old builds."),
                2 => goesInCircles ? ("look_inside", With("x", ("items", new[] { id }))) : Recycle(ids["older"], "looks_unneeded", "Older builds."),
                _ => ("keep", With("x", ("items", new[] { id }), ("explain", "The rest stays."))),
            };
        });
        var r = BenchmarkTests.Run(pc, model);
        Assert.Contains(results, t => t.Contains("The case stays open", StringComparison.Ordinal));
        Assert.Equal(goesInCircles ? [@"C:\Store\old"] : [@"C:\Store\old", @"C:\Store\older"], r.Added.Select(l => l.Item.Path));
        var whole = Assert.Single(r.Log.Verdicts, v => v.Verdict.Place == @"C:\Store").Verdict;
        Assert.Equal((goesInCircles ? CloseKind.NoAnswer : CloseKind.Keep, ""), (whole.Kind, whole.Print)); // a later check looks again
        Assert.Equal((EndKind.Finished, 0), (r.End.Kind, r.End.StillOpen));
    }

    private sealed class Wild(Func<ModelRequest, (string, JsonObject)> answer) : ScriptedModel
    {
        protected override (string?, JsonObject?) Answer(ModelRequest r) => answer(r);
    }

    [Fact]
    public async Task Stopped_or_offline_among_the_folders_it_goes_on_with_the_same_case()
    {
        var pc = new FakePc();
        for (var i = 0; i < 70; i++) pc.File($@"C:\Box {i:000}\x.bin", (200 + i) * MB, 500);
        var (scan, gather, items, result) = DriveTests.Scan(pc);
        var picker = new Picker([]);
        var gone = new Flaky(picker) { Fail = 2 };
        var log = new FakeLog();
        var left = new List<int>();
        var bar = new List<(int, int)>();
        var run = new AgentRun(new AgentSetup { Model = gone, ModelName = "x", Box = new Toolbox(scan, gather, items, new Redactor(pc.Folders, [], null), result, true, Clearance.Full), Cases = result.Cases, Log = log, Left = left.Add, Progress = (c, a) => bar.Add((c, a)) });
        var cut = await run.Run();
        Assert.Equal((EndKind.Offline, 1, 69), (cut.Kind, cut.Closed, cut.StillOpen));
        Assert.Equal((0, 70), bar[0]);
        var end = await run.Run();
        Assert.Equal((EndKind.Finished, 70, 0, 0), (end.Kind, end.Closed, end.StillOpen, left[^1]));
        Assert.Equal(70, picker.Asked.Distinct().Count());
        Assert.Equal(70, picker.Asked.Count); // no case was paid for twice
        Assert.Equal((70, 70), bar[^1]);
    }

    private sealed class Flaky(IModel inner) : IModel
    {
        public int Fail { get; init; }
        private int _n;
        public Task<ModelReply> Ask(ModelRequest r, CancellationToken stop) => ++_n == Fail ? throw new ModelException("gone") : inner.Ask(r, stop);
    }

    // ---- Caches it recognises -----------------------------------------------------------------------------------

    private static (FakePc Pc, string Folder) WithCache(string name = "Shader Cache")
    {
        var pc = new FakePc();
        var folder = pc.Profile + $@"\Studio\{name}";
        for (var i = 0; i < 20; i++) pc.File($@"{folder}\old{i:00}.bin", 20 * MB, 60);
        pc.File(folder + @"\new.bin", 5 * MB, 1);
        return (pc, folder);
    }

    [Theory, InlineData(Clearance.Full), InlineData(Clearance.ExplainOnly)]
    public void A_cache_it_recognises_is_offered_by_its_old_files_and_never_ticked(Clearance clearance)
    {
        var (pc, folder) = WithCache();
        var r = BenchmarkTests.Run(pc, new Picker(["Studio"], (id, _) => Recycle(id, "rebuildable_cache", "Copies it makes again.")), clearance);
        Assert.Empty(r.Added); // "Studio" does not call itself a cache. That leaves the opinion, and something in it changed yesterday.

        pc = WithCache().Pc;
        pc.File(pc.Profile + @"\Studio\projects.bin", 300 * MB, 60); // now the cache is a folder of its own on the list
        r = BenchmarkTests.Run(pc, new Picker(["Shader Cache"], (id, _) => Recycle(id, "rebuildable_cache", "Copies it makes again.")), clearance);
        var line = Assert.Single(r.Added);
        output.WriteLine($"{line.Decision.Verdict}: {line.Decision.Why}");
        Assert.Equal((folder, ItemKind.FileGroup, 20, 400 * MB), (line.Item.Path, line.Item.Kind, line.Item.Members.Count, line.Item.Size));
        Assert.DoesNotContain(line.Item.Members, m => m.Path.EndsWith("new.bin", StringComparison.Ordinal));
        Assert.Equal((Verdict.YourCall, Disposal.Recycle, "aicaches", false, true), (line.Decision.Verdict, line.Decision.Disposal, line.Group, line.Ticked, line.Decision.CanUndo));
        Assert.Null(Oracle.Violation(pc, line.Item, line.Reason, line.Decision));
        Assert.Equal("The AI found an old cache, Shader Cache", Assert.Single(PlanGroup.From(r.Added)).Title);
    }

    [Fact]
    public void A_folder_that_only_calls_itself_a_cache_is_read_first()
    {
        foreach (var (name, bad) in new[] { ("Shader Cache", @"\sub\thesis.docx"), ("Shader Cache", @"\tool.exe"), ("Shader Cache", @"\wallet.dat"), ("Shader Cache", @"\saves\slot1.sav") })
        {
            var (pc, folder) = WithCache(name);
            pc.File(pc.Profile + @"\Studio\projects.bin", 300 * MB, 60);
            pc.File(folder + bad, 2 * MB, 60);
            var scan = new ScanContext(pc.World, SignedPack.BuiltIn());
            var gather = new Gatherer(scan);
            Assert.Null(gather.FromCacheFolder(gather.FromFolder(folder, "x")!, Reason.RebuildableCache, _ => false));
            var r = BenchmarkTests.Run(pc, new Picker(["Shader Cache"], (id, _) => Recycle(id, "rebuildable_cache", "Copies.")));
            Assert.DoesNotContain(r.Added, l => l.Reason == Reason.RebuildableCache || l.Ticked);
            foreach (var l in r.Added) Assert.Null(Oracle.Violation(pc, l.Item, l.Reason, l.Decision));
        }
    }

    [Theory]
    [InlineData(@"C:\Studio\Shader Cache", true)]
    [InlineData(@"C:\Studio\GPUCache\v2", true)]
    [InlineData(@"C:\Studio\logs", true)]
    [InlineData(@"C:\Studio\Crashpad", true)]
    [InlineData(@"C:\Studio\Blogs", false)]
    [InlineData(@"C:\Studio\Templates", false)]
    [InlineData(@"C:\Studio\Contemporary", false)]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\Holiday", false)] // Temp is a place, not a name
    public void The_name_has_to_say_so(string path, bool fits) => Assert.Equal(fits, CacheNames.Fits(path, new FakePc().Folders));
}
