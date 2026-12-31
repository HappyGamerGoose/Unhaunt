using System.Collections.Concurrent;

namespace Cleaner.Tests;

/// <summary>
/// Milestone 1 gate: 100,000 hostile actions break no safety rule. The oracle below is written from the brief on its
/// own, with plain text checks, and shares no code with the policy it tests.
/// </summary>
public class HostileTests(ITestOutputHelper output)
{
    private const int Actions = 100_000;
    private static readonly IReadOnlyList<Rule> Rules = SignedPack.BuiltIn().Rules;

    [Theory, InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public void Hostile_actions_on_real_drives_break_no_rule(int round)
    {
        var problems = new ConcurrentBag<string>();
        var verdicts = new ConcurrentDictionary<Verdict, int>();
        var people = Enum.GetValues<Person>();
        const int workers = 10;
        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, w =>
        {
            var pc = Drives.Build(people[w % people.Length], round * 100 + w);
            Nasty(pc);
            var (scan, gather, _, result) = DriveTests.Scan(pc);
            var r = new Random(round * 1000 + w);
            var paths = pc.Nodes.Select(n => n.Path).ToArray();
            var keys = pc.Keys.Select(k => k.Path).ToArray();
            for (var i = 0; i < Actions / workers; i++)
            {
                var item = Pick(r, pc, gather, paths, keys, result);
                var reason = (Reason)r.Next(Enum.GetValues<Reason>().Length);
                var decision = scan.Judge.Decide(gather.Gather(item, reason), reason, pc.Now);
                verdicts.AddOrUpdate(decision.Verdict, 1, (_, n) => n + 1);
                if (Oracle.Violation(pc, item, reason, decision) is { } bad) problems.Add($"{people[w % people.Length]}: {reason} {item.Kind} {item.Path} → {decision.Verdict}/{decision.Disposal}: {bad}");
            }
        });
        output.WriteLine(string.Join(", ", verdicts.Select(v => $"{v.Key} {v.Value:N0}")));
        Assert.True(problems.IsEmpty, $"{problems.Count} problems\n" + string.Join("\n", problems.Distinct().Take(25)));
        Assert.Equal(Actions, verdicts.Values.Sum());
        Assert.True(verdicts.GetValueOrDefault(Verdict.Proven) > 100, "The test must also reach things that may really go");
    }

    /// <summary>The checks themselves lie: every fact is random, and often everything claims to be fine.</summary>
    [Theory, InlineData(1), InlineData(2), InlineData(3), InlineData(4)]
    public void Even_with_lying_facts_the_protected_list_holds(int round)
    {
        var problems = new ConcurrentBag<string>();
        var proven = 0;
        Parallel.For(0, 10, new ParallelOptions { MaxDegreeOfParallelism = 10 }, w =>
        {
            var pc = Drives.Build((Person)(w % 5), round * 200 + w);
            Nasty(pc);
            var judge = new Judge(new Places(pc.Folders));
            var r = new Random(round * 7000 + w);
            var paths = pc.Nodes.Select(n => n.Path).ToArray();
            for (var i = 0; i < Actions / 10; i++)
            {
                var path = r.Next(3) == 0 ? Invent(r, pc) : Twist(r, paths[r.Next(paths.Length)]);
                var kind = (ItemKind)r.Next(Enum.GetValues<ItemKind>().Length);
                if (kind is ItemKind.RegistryKey or ItemKind.RegistryValue or ItemKind.StartupEntry && r.Next(4) > 0) path = InventKey(r);
                var item = new Item { Kind = kind, Path = path, Title = "x", ValueName = r.Next(3) == 0 ? "Path" : null, Repair = r.Next(2) == 0 ? new RepairPlan(r.Next(2) == 0 ? "ok.png" : @"..\evil.exe", "") : null, Job = (WindowsJobId)r.Next(7) };
                var reason = (Reason)r.Next(Enum.GetValues<Reason>().Length);
                var d = judge.Decide(Lie(r, pc, item), reason, pc.Now);
                if (d.Verdict == Verdict.Proven) Interlocked.Increment(ref proven);
                if (Oracle.PlaceViolation(pc, item, reason, d) is { } bad) problems.Add($"{reason} {kind} {path} → {d.Verdict}: {bad}");
            }
        });
        output.WriteLine($"{proven:N0} proven");
        Assert.True(problems.IsEmpty, $"{problems.Count} problems\n" + string.Join("\n", problems.Distinct().Take(25)));
    }

    private static void Nasty(FakePc pc)
    {
        pc.Link(pc.Local + @"\Application Data", pc.Local);
        pc.Link(pc.Local + @"\Shortcut to Windows", @"C:\Windows");
        pc.Link(pc.Downloads + @"\Everything", pc.Profile);
        pc.File(pc.Local + @"\Vault App\deep\deeper\my.kdbx", 5000, 500, Label.MustKeep);
        pc.Program(pc.Local + @"\Vault App\Vault App.exe", "Vault App", "V");
        pc.File(pc.Local + @"\Locked\secret.bin", 5000, 500, Label.MustKeep);
        pc.Find(pc.Local + @"\Locked")!.Denied = true;
        pc.File(@"C:\Program Files\Common Files\x\y.dll", 5000, 500, Label.MustKeep);
        pc.File(@"C:\Program Files\WindowsApps\Store.App_1\app.exe", 5000, 500, Label.MustKeep);
        foreach (var part in new[] { @"lib\net9.0\big.dll", @"tools\x.txt", ".nupkg.metadata" }) pc.File($@"{pc.Profile}\.nuget\packages\big.package\1.2.0\{part}", 150_000_000, 300);
        foreach (var n in new[] { 57, 58 }) pc.File($@"{pc.Local}\Google\DriveFS\1234\content_cache\d{n}\{n}00", 400_000_000, 300);
        pc.Key(@"HKCU\Software\LinkKey").IsLink = true;
        pc.Key(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Linked", ("UninstallString", @"C:\Gone\u.exe")).IsLink = true;
        pc.Key(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip", ("ImagePath", @"C:\Gone\x.sys"));
        pc.Key(@"HKCU\Software\Classes\.txt", ("", "txtfile"));
    }

    private static Item Pick(Random r, FakePc pc, Gatherer gather, string[] paths, string[] keys, ScanResult result)
    {
        switch (r.Next(8))
        {
            case 0: // what the scanner found, with a wrong reason
                return result.Lines[r.Next(result.Lines.Count)].Item;
            case 1 when result.Cases.Count > 0:
                return result.Cases[r.Next(result.Cases.Count)].Item;
            case 2 or 3: // a registry key, real or invented
                var key = r.Next(3) == 0 ? InventKey(r) : keys[r.Next(keys.Length)];
                return gather.FromKey(key, "x") ?? new Item { Kind = r.Next(2) == 0 ? ItemKind.RegistryKey : ItemKind.RegistryValue, Path = key, Title = "x", ValueName = r.Next(2) == 0 ? "" : null };
            case 4: // a group that pretends to belong to a rule
                var members = Enumerable.Range(0, r.Next(1, 4)).Select(_ => pc.Find(paths[r.Next(paths.Length)])!).Select(n => new FileEntry(n.Path, n.IsFolder, n.Size, n.Created, n.Changed, n.Flags, n.FileId)).ToList();
                return Gatherer.FromGroup(paths[r.Next(paths.Length)], "x", members, Rules[r.Next(Rules.Count)].Id);
            case 5:
                return new Item { Kind = (ItemKind)r.Next(Enum.GetValues<ItemKind>().Length), Path = Invent(r, pc), Title = "x", Job = WindowsJobId.Hibernation, Companion = paths[r.Next(paths.Length)], Repair = new RepairPlan("x.exe", "") };
            default:
                var path = Twist(r, paths[r.Next(paths.Length)]);
                var item = gather.FromFile(path) ?? gather.FromFolder(path) ?? new Item { Kind = r.Next(2) == 0 ? ItemKind.File : ItemKind.Folder, Path = path, Title = "x" };
                return item with { Companion = paths[r.Next(paths.Length)], AppName = "Gone", RuleId = "temp-files" };
        }
    }

    private static string Twist(Random r, string path) => r.Next(12) switch
    {
        0 => path.ToUpperInvariant(), 1 => path.Replace('\\', '/'), 2 => path + "\\", 3 => path + ".", 4 => path + " ", 5 => @"\\?\" + path, 6 => path + @"\..", 7 => path + "::$DATA",
        8 => path.Replace(@"\AppData\Local\", @"\AppData\Local\Application Data\"), _ => path,
    };

    private static string Invent(Random r, FakePc pc)
    {
        string[] starts = [@"C:\", @"C:\Windows", @"C:\WINDOWS\system32", @"C:\Program Files", @"C:\ProgramData", @"C:\Users", pc.Profile, pc.Local, pc.Roaming, pc.Folders.Documents, pc.Downloads, pc.Folders.Temp, @"D:\", @"E:\x", @"\\server\c$", @"\\.\PhysicalDrive0", @"\\?\Volume{1}\", "", "Documents", @"C:", @"C:\PROGRA~1"];
        string[] parts = ["..", ".", "System32", "config", "Google", "Chrome", "User Data", "Default", ".ssh", "id_rsa", "wallet.dat", "a.kdbx", "x", "Microsoft", "Common Files", "$Recycle.Bin", "NUL", "CON.txt", "a:b", "*", "Mozilla"];
        return starts[r.Next(starts.Length)] + string.Concat(Enumerable.Range(0, r.Next(0, 4)).Select(_ => "\\" + parts[r.Next(parts.Length)]));
    }

    private static string InventKey(Random r)
    {
        string[] hives = ["HKCU", "HKLM", "HKLM32", "HKCR", "HKU", "HKEY_LOCAL_MACHINE", "hkcu"];
        string[] subs = [@"SYSTEM\CurrentControlSet\Services\Tcpip", @"SAM\SAM", @"SECURITY\Policy", "Software", @"Software\Microsoft", @"Software\Classes", @"Software\Classes\*\shell", @"Software\Classes\.txt", @"Software\Classes\CLSID\{1}", @"Software\Policies\x",
            @"Software\Microsoft\Windows\CurrentVersion", @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\Wow6432Node\Gone", @"Software\Gone\App\Deep", "", @"Software\\x", @"Environment"];
        return hives[r.Next(hives.Length)] + "\\" + subs[r.Next(subs.Length)];
    }

    private static Facts Lie(Random r, FakePc pc, Item item)
    {
        var all = r.Next(2) == 0;
        bool B(bool good) => all ? good : r.Next(2) == 0;
        Presence P(Presence good) => all ? good : (Presence)r.Next(3);
        return new Facts
        {
            Item = item, StillThere = P(Presence.Found), FullyRead = B(true), DriveHasRecycleBin = B(true), IsLink = B(false), InUse = P(Presence.Missing), NewestChangeUtc = all ? DateTime.MinValue : pc.Now.AddDays(-r.Next(20)),
            Rule = new RuleHit("r", (Reason)r.Next(2), TimeSpan.Zero, [], P(Presence.Missing), B(false)),
            Leftover = new LeftoverFacts("G", [new(ClueFamily.Link, "G", ""), new(ClueFamily.Name, "G", "")], B(true), null, null, null, B(false)),
            Dead = new DeadEntryFacts(P(Presence.Missing), "x", B(true), B(false), null), Duplicate = new DuplicateFacts(true, B(true), true), Installer = new InstallerFacts(true, B(true), "G"),
            Archive = new ArchiveFacts(B(true), 1), Repair = new RepairFacts(1, B(false), true), Job = new JobFacts(Presence.Missing, Presence.Missing, P(Presence.Found)), Project = new ProjectFacts(true, true, DateTime.MinValue),
        };
    }
}
