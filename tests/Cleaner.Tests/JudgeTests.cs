namespace Cleaner.Tests;

public class JudgeTests
{
    private static readonly FakePc Pc = new();
    private static readonly Judge Judge = new(new Places(Pc.Folders, [@"C:\Users\ann\Keep me"]));
    private static readonly DateTime Now = Pc.Now;

    private static Facts Good(Item item) => new()
    {
        Item = item, StillThere = Presence.Found, FullyRead = true, DriveHasRecycleBin = true, NewestChangeUtc = Now.AddDays(-200), InUse = Presence.Missing,
        Rule = new RuleHit("r", Reason.RebuildableCache, TimeSpan.FromDays(7), [], Presence.Missing, false),
        Leftover = new LeftoverFacts("Gone", [new(ClueFamily.Signature, "Gone", "s"), new(ClueFamily.Name, "Gone", "n")], true, null, null, null, false),
        Dead = new DeadEntryFacts(Presence.Missing, @"C:\x.exe", true, false, null),
        Duplicate = new DuplicateFacts(true, true, true), Installer = new InstallerFacts(true, true, "x"), Archive = new ArchiveFacts(true, 3),
        Repair = new RepairFacts(1, false, true), Job = new JobFacts(Presence.Missing, Presence.Missing, Presence.Found), Project = new ProjectFacts(true, true, Now.AddDays(-200)),
    };

    private static Item File(string path) => new() { Kind = ItemKind.File, Path = path, Title = "x", Size = 10 };
    private static Item Folder(string path) => new() { Kind = ItemKind.Folder, Path = path, Title = "x", Size = 10 };
    private static Item Key(string path, string? value = null) => new() { Kind = value is null ? ItemKind.RegistryKey : ItemKind.RegistryValue, Path = path, ValueName = value, Title = "x" };
    private static Verdict Decide(Facts f, Reason r) => Judge.Decide(f, r, Now).Verdict;

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\drivers")]
    [InlineData(@"C:\Windows\WinSxS\x")]
    [InlineData(@"c:/windows/temp")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\Program Files\Common Files\x")]
    [InlineData(@"C:\Program Files\WindowsApps\x")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\ProgramData\Microsoft\x")]
    [InlineData(@"C:\ProgramData\Package Cache\x")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\ann")]
    [InlineData(@"C:\Users\ann\AppData")]
    [InlineData(@"C:\Users\ann\AppData\Local")]
    [InlineData(@"C:\Users\ann\AppData\Roaming")]
    [InlineData(@"C:\Users\ann\Documents")]
    [InlineData(@"C:\Users\ann\Downloads")]
    [InlineData(@"C:\Users\other\AppData\Local\x")]
    [InlineData(@"C:\Users\ann\Keep me\x")]
    [InlineData(@"C:\Users\ann\Keep me")]
    [InlineData(@"C:\Users\ann\.ssh")]
    [InlineData(@"C:\Users\ann\.ssh\config")]
    [InlineData(@"C:\Users\ann\AppData\Roaming\Exodus\x")]
    [InlineData(@"C:\Users\ann\AppData\Roaming\Thunderbird")]
    [InlineData(@"C:\Users\ann\AppData\Local\Google\Chrome\User Data\Default")]
    [InlineData(@"C:\Users\ann\AppData\Roaming\Mozilla\Firefox\Profiles")]
    [InlineData(@"C:\Users\ann\AppData\Local\HappyGamerGoose.Unhaunt")]
    [InlineData(@"C:\Users\ann\AppData\Local\HappyGamerGoose.Unhaunt\data")]
    [InlineData(@"C:\Recovery")]
    [InlineData(@"C:\pagefile.sys")]
    [InlineData(@"C:\System Volume Information")]
    [InlineData(@"C:\$Recycle.Bin\S-1-5-21\$R1")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"C:\Users\ann\AppData\Local\Gone\..\..\Local")]
    [InlineData(@"C:\Users\ann\AppData\Local\Gone.")]
    [InlineData(@"C:\Users\ann\AppData\Local\Gone:stream")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume3\x")]
    [InlineData(@"relative\x")]
    [InlineData("")]
    public void Places_are_never_removed(string path)
    {
        foreach (var reason in Enum.GetValues<Reason>())
        {
            Assert.Equal(Verdict.Blocked, Decide(Good(Folder(path)), reason));
            if (reason != Reason.UnusableName) Assert.Equal(Verdict.Blocked, Decide(Good(File(path)), reason));
        }
    }

    [Theory]
    [InlineData(@"C:\Users\ann\AppData\Local\Packages\x")]
    [InlineData(@"C:\Users\ann\AppData\Local\Microsoft\x")]
    [InlineData(@"C:\Users\ann\AppData\Local\Google\Chrome\User Data\Default\Cache\x")]
    public void Only_a_signed_cache_rule_opens_places_that_mix_junk_with_data(string path)
    {
        foreach (var reason in Enum.GetValues<Reason>())
        {
            Assert.Equal(Verdict.Blocked, Decide(Good(Folder(path)), reason));
            var file = Decide(Good(File(path)), reason);
            if (reason == Reason.RebuildableCache) Assert.Equal(Verdict.Proven, file);
            else if (reason != Reason.OldDiagnosticFile) Assert.Equal(Verdict.Blocked, file);
        }
        Assert.Equal(Verdict.YourCall, Decide(Good(File(path)) with { Rule = null }, Reason.RebuildableCache));
    }

    [Theory]
    [InlineData("a.kdbx")] [InlineData("a.KDB")] [InlineData("a.1pux")] [InlineData("a.agilekeychain")] [InlineData("a.pfx")] [InlineData("a.p12")] [InlineData("a.ppk")]
    [InlineData("id_rsa")] [InlineData("id_rsa.old")] [InlineData("id_ed25519")] [InlineData("wallet.dat")] [InlineData("a.pst")] [InlineData("a.ost")] [InlineData("a.mbox")]
    [InlineData("a.vhd")] [InlineData("a.vhdx")] [InlineData("a.vmdk")] [InlineData("a.vdi")] [InlineData("a.qcow2")]
    public void Types_are_never_removed_even_when_asked(string name)
    {
        foreach (var folder in new[] { @"C:\Users\ann\Downloads\", @"C:\Users\ann\AppData\Local\Temp\", @"D:\x\" })
            foreach (var reason in Enum.GetValues<Reason>())
                Assert.Equal(Verdict.Blocked, Decide(Good(File(folder + name)), reason));
    }

    [Theory]
    [InlineData(@"C:\Users\ann\.nuget\packages\vpk\1.2.0\tools", false)] // what the AI had offered, and the owner had ticked
    [InlineData(@"C:\Users\ann\.nuget\packages\vpk\1.2.0\tools\net9.0", false)]
    [InlineData(@"C:\Users\ann\.nuget\packages\vpk\1.2.0", true)] // whole packages are fetched again
    [InlineData(@"C:\Users\ann\.nuget\packages\vpk", true)]
    [InlineData(@"C:\Users\ann\.nuget\packages", true)]
    [InlineData(@"C:\Program Files (x86)\Microsoft SDKs\NuGetPackages\x\1.0\lib", false)]
    [InlineData(@"C:\Work\packages\app\1.0\lib", true)] // an ordinary word, without NuGet around it
    [InlineData(@"C:\Work\site\node_modules\electron", false)]
    [InlineData(@"C:\Work\site\node_modules\.pnpm\electron@30\node_modules\electron", false)]
    [InlineData(@"C:\Work\site\node_modules\.cache", true)]
    [InlineData(@"C:\Work\site\node_modules\.cache\babel", true)]
    [InlineData(@"C:\Work\site\node_modules", true)]
    [InlineData(@"C:\Work\site\my_node_modules\electron", true)]
    [InlineData(@"C:\Work\ml\.venv\Lib\site-packages\torch", false)]
    [InlineData(@"C:\Work\ml\.venv", true)]
    [InlineData(@"C:\Users\ann\.cargo\registry\src\index.crates.io-6f17\windows-0.58.0\src", false)]
    [InlineData(@"C:\Users\ann\.cargo\registry\src\index.crates.io-6f17\windows-0.58.0", true)]
    [InlineData(@"C:\Users\ann\AppData\Local\uv\cache\archive-v0\XqTz\torch", false)]
    [InlineData(@"C:\Users\ann\AppData\Local\uv\cache\archive-v0\XqTz", true)]
    [InlineData(@"C:\Users\ann\AppData\Local\uv", true)]
    [InlineData(@"C:\Users\ann\go\pkg\mod\github.com\x\y@v1.2.3\internal", false)]
    [InlineData(@"C:\Users\ann\go\pkg\mod\github.com\x\y@v1.2.3", true)]
    [InlineData(@"C:\Users\ann\go\pkg\mod\cache\download\github.com\x\y\@v\list", true)]
    public void A_package_goes_whole_or_not_at_all(string path, bool may)
    {
        foreach (var reason in new[] { Reason.LooksUnneeded, Reason.UserRequested, Reason.LeftoverOfRemovedApp })
        {
            foreach (var item in new[] { Folder(path), File(path) })
            {
                var d = Judge.Decide(Good(item), reason, Now);
                Assert.True(may == d.Verdict is not Verdict.Blocked, $"{reason} {item.Kind} {path}: {d.Verdict}, {d.Why}");
                if (!may) Assert.StartsWith("This is only a part of ", d.Why);
            }
        }
    }

    /// <summary>A signed rule may take old files out of a download cache. An opinion that calls itself a cache may not.</summary>
    [Fact]
    public void Only_a_signed_rule_reaches_into_packages()
    {
        const string cache = @"C:\Users\ann\AppData\Local\Yarn\Cache";
        var member = new FileEntry(cache + @"\v6\npm-x-1.0\node_modules\x\index.js", false, 100, Now.AddDays(-60), Now.AddDays(-60), FileFlags.None, "1");
        var group = Good(new Item { Kind = ItemKind.FileGroup, Path = cache, Title = "x", Members = [member], Files = 1, Size = 100 });
        Assert.NotEqual(Verdict.Blocked, Decide(group with { Rule = new RuleHit("yarn-cache", Reason.RebuildableCache, TimeSpan.FromDays(7), [], Presence.Missing, false) }, Reason.RebuildableCache));
        var d = Judge.Decide(group with { Rule = null }, Reason.RebuildableCache, Now);
        Assert.Equal((Verdict.Blocked, "It contains a part of what npm installed there"), (d.Verdict, d.Why));
    }

    [Theory]
    [InlineData(@"Google\DriveFS", "Google Drive")]
    [InlineData(@"Google\DriveFS\1067\content_cache\d57", "Google Drive")]
    [InlineData("Dropbox", "Dropbox")]
    [InlineData(@"Box\Box\cache", "Box")]
    [InlineData(@"pCloud\Cache", "pCloud")]
    public void What_may_still_wait_for_its_upload_is_never_removed(string below, string app)
    {
        foreach (var reason in new[] { Reason.LooksUnneeded, Reason.UserRequested, Reason.LeftoverOfRemovedApp })
            Assert.Equal($"{app} keeps files here that may not be uploaded yet", Judge.Decide(Good(Folder(@"C:\Users\ann\AppData\Local\" + below)), reason, Now).Why);
        var file = new FileEntry($@"C:\Users\ann\AppData\Local\{below}\5700", false, 100, Now.AddDays(-60), Now.AddDays(-60), FileFlags.None, "1");
        var group = Good(new Item { Kind = ItemKind.FileGroup, Path = @"C:\Users\ann\AppData\Local\" + below, Title = "x", Members = [file], Files = 1, Size = 100 });
        Assert.Equal(Verdict.Blocked, Decide(group, Reason.RebuildableCache));
        Assert.NotEqual(Verdict.Blocked, Decide(Good(Folder(@"C:\Users\ann\AppData\Local\Boxing Game")), Reason.LooksUnneeded));
    }

    [Fact]
    public void A_clean_leftover_is_proven_and_every_single_doubt_stops_it()
    {
        var item = Folder(@"C:\Users\ann\AppData\Local\Gone");
        var good = Good(item);
        var l = good.Leftover!;
        Verdict D(Facts f) => Decide(f, Reason.LeftoverOfRemovedApp);
        Assert.Equal(Verdict.Proven, D(good));

        Assert.Equal(Verdict.YourCall, D(good with { Leftover = l with { Clues = [l.Clues[0]] } }));
        Assert.Equal(Verdict.YourCall, D(good with { Leftover = l with { Clues = [l.Clues[0], l.Clues[0]] } }));
        Assert.Equal(Verdict.YourCall, D(good with { Leftover = l with { Clues = [l.Clues[0], new(ClueFamily.Name, "Another app", "n")] } }));
        Assert.Equal(Verdict.YourCall, D(good with { Leftover = l with { AppListsComplete = false } }));
        Assert.Equal(Verdict.YourCall, D(good with { Leftover = l with { StillInstalled = "Gone" } }));
        Assert.Equal(Verdict.YourCall, D(good with { Leftover = l with { SamePublisherInstalled = "Other" } }));
        Assert.Equal(Verdict.YourCall, D(good with { Leftover = l with { WorkingLink = "A service" } }));
        Assert.Equal(Verdict.YourCall, D(good with { PersonalContent = "a game save" }));
        Assert.Equal(Verdict.YourCall, D(good with { InUse = Presence.Found }));
        Assert.Equal(Verdict.YourCall, D(good with { InUse = Presence.Unknown }));
        Assert.Equal(Verdict.YourCall, D(good with { CloudOnly = true }));
        Assert.Equal(Verdict.YourCall, D(good with { NewestProgramUtc = Now.AddDays(-100) }));
        Assert.Equal(Verdict.YourCall, D(good with { StillThere = Presence.Unknown }));

        Assert.Equal(Verdict.Blocked, D(good with { StillThere = Presence.Missing }));
        Assert.Equal(Verdict.Blocked, D(good with { ChangedSinceScan = true }));
        Assert.Equal(Verdict.Blocked, D(good with { ProtectedContent = "a private key" }));
        Assert.Equal(Verdict.Blocked, D(good with { FullyRead = false }));
        Assert.Equal(Verdict.Blocked, D(good with { IsLink = true }));
        Assert.Equal(Verdict.Blocked, D(good with { DriveHasRecycleBin = false }));
        Assert.Equal(Verdict.Blocked, D(good with { NewestChangeUtc = Now.AddDays(-6.9) }));
        Assert.Equal(Verdict.Proven, D(good with { NewestChangeUtc = Now.AddDays(-1), Leftover = l with { UninstalledThisSession = true } }));
        Assert.Equal(Verdict.Blocked, D(new Facts { Item = item })); // knowing nothing means no
    }

    [Theory]
    [InlineData(Reason.UserRequested)] [InlineData(Reason.LooksUnneeded)]
    public void Wishes_and_opinions_are_never_ticked(Reason reason) =>
        Assert.Equal(Verdict.YourCall, Decide(Good(File(@"C:\Users\ann\Downloads\big.zip")), reason));

    [Fact]
    public void Idle_projects_and_windows_jobs_are_always_your_call()
    {
        Assert.Equal(Verdict.YourCall, Decide(Good(Folder(@"C:\Users\ann\source\x\node_modules")), Reason.IdleProjectDependencies));
        foreach (var job in Enum.GetValues<WindowsJobId>())
            Assert.Equal(Verdict.YourCall, Decide(Good(new Item { Kind = ItemKind.WindowsJob, Path = "job", Title = "x", Job = job }), Reason.WindowsJob));
    }

    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\x", Verdict.Proven)]
    [InlineData(@"HKLM32\Software\Microsoft\Windows\CurrentVersion\App Paths\x.exe", Verdict.Proven)]
    [InlineData(@"HKCU\Software\Classes\*\shell\x", Verdict.Proven)]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall", Verdict.Blocked)]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\x\y", Verdict.Blocked)]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion", Verdict.Blocked)]
    [InlineData(@"HKCU\Software\Microsoft", Verdict.Blocked)]
    [InlineData(@"HKCU\Software", Verdict.Blocked)]
    [InlineData(@"HKCU", Verdict.Blocked)]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\x", Verdict.Blocked)]
    [InlineData(@"HKLM\SAM\x", Verdict.Blocked)]
    [InlineData(@"HKCR\*\shell\x", Verdict.Blocked)]
    [InlineData(@"HKCU\Software\Classes\.txt", Verdict.Blocked)]
    [InlineData(@"HKCU\Software\Gone\App", Verdict.Blocked)] // an app's own key needs the leftover check
    [InlineData(@"HKLM\Software\Wow6432Node\Gone", Verdict.Blocked)]
    public void Only_the_listed_registry_places(string key, Verdict expected) => Assert.Equal(expected, Decide(Good(Key(key)), Reason.DeadRegistryEntry));

    [Theory]
    [InlineData("Microsoft")] [InlineData("classes")] [InlineData("Policies")] [InlineData("WOW6432Node")] [InlineData("RegisteredApplications")] [InlineData("Clients")] [InlineData("ODBC")] [InlineData("Windows")]
    public void Some_publisher_keys_are_never_touched(string name)
    {
        Assert.Equal(Verdict.Blocked, Decide(Good(Key($@"HKCU\Software\{name}")), Reason.LeftoverOfRemovedApp));
        Assert.Equal(Verdict.Blocked, Decide(Good(Key($@"HKLM\Software\{name}\x")), Reason.LeftoverOfRemovedApp));
        Assert.Equal(Verdict.Proven, Decide(Good(Key(@"HKCU\Software\Gone")), Reason.LeftoverOfRemovedApp));
        Assert.Equal(Verdict.Blocked, Decide(Good(Key(@"HKCU\Software\Gone")) with { IsLink = true }, Reason.LeftoverOfRemovedApp));
    }

    [Fact]
    public void Caches_are_deleted_only_when_a_rule_proves_them_and_the_owner_is_closed()
    {
        var f = Good(File(@"C:\Users\ann\AppData\Local\npm-cache\_cacache\x"));
        var d = Judge.Decide(f, Reason.RebuildableCache, Now);
        Assert.Equal((Verdict.Proven, Disposal.DeleteNow), (d.Verdict, d.Disposal));
        foreach (var bad in new[] { f with { Rule = null }, f with { Rule = f.Rule! with { OwnerRunning = Presence.Found } }, f with { Rule = f.Rule! with { OwnerRunning = Presence.Unknown } },
            f with { Rule = f.Rule! with { Expired = true } }, f with { InUse = Presence.Found }, f with { PersonalContent = "a document" }, f with { NewestChangeUtc = Now } })
        {
            d = Judge.Decide(bad, Reason.RebuildableCache, Now);
            Assert.Equal(Verdict.YourCall, d.Verdict);
            Assert.NotEqual(Disposal.DeleteNow, d.Disposal);
        }
    }

    [Fact]
    public void Autopilot_stops_at_its_limits_and_leaves_the_registry_alone()
    {
        var decision = Judge.Decide(Good(Folder(@"C:\Users\ann\AppData\Local\Gone")), Reason.LeftoverOfRemovedApp, Now);
        PlanLine Line(int files, long size) => new() { Item = Folder(@"C:\Users\ann\AppData\Local\Gone") with { Files = files, Size = size }, Reason = Reason.LeftoverOfRemovedApp, Decision = decision };
        var (go, wait) = RunLimits.ForAutopilot([Line(4_000, 1), Line(1_001, 1), Line(1_000, 1)]);
        Assert.Equal((2, 1), (go.Count, wait.Count));
        (go, wait) = RunLimits.ForAutopilot([Line(1, 19L << 30), Line(1, 2L << 30)]);
        Assert.Equal((1, 1), (go.Count, wait.Count));
        Assert.True(RunLimits.AutopilotMay(Line(1, 1)));
        Assert.False(RunLimits.AutopilotMay(new PlanLine { Item = Key(@"HKCU\Software\Gone"), Reason = Reason.LeftoverOfRemovedApp, Decision = Judge.Decide(Good(Key(@"HKCU\Software\Gone")), Reason.LeftoverOfRemovedApp, Now) }));
    }
}
