using System.Collections.Concurrent;

namespace Cleaner.Tests;

/// <summary>Looking at many things at once must give what looking at one after the other gives, in the same order.</summary>
public class SpeedTests
{
    /// <summary>A plain walk on one thread: one folder after the other, the newest found first.</summary>
    private static FolderReport OneByOne(IFiles files, Places places, string folder, Reason reason, Action<FileEntry> keep)
    {
        var r = new FolderReport();
        var strict = places.IsStrictPlace(folder);
        if (files.Stat(folder) is not { } top) { r.FullyRead = false; return r; }
        r.NewestUtc = top.CreatedUtc;
        if (top.IsLink) { r.Links++; return r; }
        var stack = new Stack<(string Path, int Depth)>([(folder, 0)]);
        while (stack.TryPop(out var at))
        {
            if (files.List(at.Path) is not { } children || at.Depth > 60) { r.FullyRead = false; continue; }
            var sampled = 0;
            foreach (var e in children)
            {
                r.Content += FolderReport.Mix(e);
                void Guard(string why) { r.Protected ??= why; r.ProtectedChildren.Add(WinPath.ChildOf(e.Path, folder)!); }
                if (places.ProtectedInside(e, reason) is { } guarded) Guard(guarded);
                if (e.NewestUtc > r.NewestUtc) r.NewestUtc = e.NewestUtc;
                if (e.IsLink) { r.Links++; continue; }
                r.Personal ??= ProtectedTypes.Personal(e, strict);
                if (e.IsFolder) { r.Folders++; stack.Push((e.Path, at.Depth + 1)); continue; }
                r.Files++;
                r.Size += e.Size;
                if (sampled < 3 && r.Sample.Count < 40) { r.Sample.Add(e.Path); sampled++; }
                if (e.IsCloudOnly) r.CloudOnly = true;
                else if (ProtectedTypes.NeedsLook(e.Path) && ProtectedTypes.HoldsPrivateKey(files.ReadHead(e.Path, 65_536))) Guard($"a private key ({WinPath.Name(e.Path)})");
                if (ProtectedTypes.IsProgram(e.Path))
                {
                    if (r.Programs.Count < 40) r.Programs.Add(e.Path);
                    if (r.NewestProgramUtc is null || e.NewestUtc > r.NewestProgramUtc) r.NewestProgramUtc = e.NewestUtc;
                }
                var ext = WinPath.Extension(e.Path) is { Length: > 0 and < 12 } x ? x : "(other)";
                var (count, size) = r.Types.GetValueOrDefault(ext);
                r.Types[ext] = (count + 1, size + e.Size);
                keep(e);
            }
        }
        return r;
    }

    private static string Text(FolderReport r) => string.Join("\n", r.Fingerprint, r.FullyRead, r.CloudOnly, r.NewestProgramUtc?.Ticks, r.Protected, r.Personal, string.Join("|", r.ProtectedChildren.Order()),
        string.Join("|", r.Programs), string.Join("|", r.Sample), string.Join("|", r.Types));

    [Theory, MemberData(nameof(DriveTests.All), MemberType = typeof(DriveTests))]
    public void Every_folder_gets_the_report_that_one_thread_would_give(Person who, int seed)
    {
        var pc = Drives.Build(who, seed);
        var places = new Places(pc.Folders);
        var walker = new Walker(pc, places);
        foreach (var folder in pc.Nodes.Where(n => n.IsFolder).Select(n => n.Path).ToList())
        {
            List<string> one = [], many = [];
            var expected = OneByOne(pc, places, folder, Reason.LooksUnneeded, e => one.Add(e.Path));
            Assert.Equal(Text(expected), Text(walker.Walk(folder, keep: e => many.Add(e.Path))));
            Assert.Equal(one, many);
        }
    }

    [Theory, MemberData(nameof(DriveTests.All), MemberType = typeof(DriveTests))]
    public void The_drive_is_measured_right_and_every_scan_gives_the_same_plan(Person who, int seed)
    {
        var pc = Drives.Build(who, seed);
        var map = DriveMap.Build(pc, @"C:\", _ => false, default);
        foreach (var (folder, size) in map.Folders) Assert.Equal(size, pc.Below(folder).Where(n => n is { IsFolder: false } && (n.Flags & (FileFlags.CloudOnly | FileFlags.Link)) == 0 && !InLink(pc, n.Path)).Sum(n => n.Size));
        Assert.Contains(@"C:\", map.Folders.Keys);

        static string Plan(ScanResult r) => string.Join("\n", r.Lines.Select(l => $"{l.Item.Id} {l.Item.Kind} {l.Item.Path} {l.Item.Size} {l.Item.Files} {l.Item.Fingerprint} {l.Reason} {l.Decision.Verdict} {l.Decision.Why}")
            .Concat(r.Notes).Concat(r.Cases.Select(c => $"{c.Id} {c.Item.Id} {c.Item.Path}")).Concat(r.Folders.Select(f => f.ToString())));
        var first = Plan(DriveTests.Scan(pc).Result);
        for (var i = 0; i < 3; i++) Assert.Equal(first, Plan(DriveTests.Scan(pc).Result));
        // Also when the scan begins before the lists are there.
        var scan = new ScanContext(pc.World, SignedPack.BuiltIn(), wait: false);
        Assert.Equal(first, Plan(new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart)));
    }

    private static bool InLink(FakePc pc, string path)
    {
        for (var p = WinPath.Parent(path); p is not null; p = WinPath.Parent(p)) if (pc.Find(p)?.LinkTo is not null) return true;
        return false;
    }

    [Fact]
    public void Answers_come_in_order_and_the_first_error_counts()
    {
        var numbers = Enumerable.Range(0, 500).ToList();
        int Look(int n) { if (n % 7 == 0) Thread.Sleep(1); return n * 2; }
        int Fail(int n) { if (n % 3 == 0) Thread.Sleep(1); return n is 40 or 41 or 300 ? throw new FakeAlarm($"at {n}") : n; }
        Assert.Equal(numbers.Select(n => n * 2), InParallel.Map(numbers, Look));
        Assert.Equal(numbers.Select(n => n * 2), InParallel.InOrder(numbers, Look));
        Assert.Empty(InParallel.InOrder(new List<int>(), Look));
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal("at 40", Assert.Throws<FakeAlarm>(() => InParallel.Map(numbers, Fail)).Message);
            var got = new List<int>();
            Assert.Equal("at 40", Assert.Throws<FakeAlarm>(() => { foreach (var n in InParallel.InOrder(numbers, Fail)) got.Add(n); }).Message);
            Assert.Equal(numbers.Take(40), got);
        }
    }

    [Fact]
    public void Stop_ends_it_at_once()
    {
        using var stop = new CancellationTokenSource();
        var asked = new ConcurrentBag<int>();
        Assert.ThrowsAny<OperationCanceledException>(() => { foreach (var n in InParallel.InOrder(Enumerable.Range(0, 10_000).ToList(), n => { asked.Add(n); Thread.Sleep(1); return n; }, stop.Token)) if (n == 20) stop.Cancel(); });
        Assert.True(asked.Count < 200);
        Assert.ThrowsAny<OperationCanceledException>(() => InParallel.Map(Enumerable.Range(0, 100).ToList(), n => n, stop.Token));
        var pc = Drives.Build(Enum.GetValues<Person>()[0]);
        Assert.ThrowsAny<OperationCanceledException>(() => new Walker(pc, new Places(pc.Folders)).Walk(pc.Profile, stop: stop.Token));
    }
}
