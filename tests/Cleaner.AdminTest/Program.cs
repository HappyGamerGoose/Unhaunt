using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Engine;
using Cleaner.Executor;
using Cleaner.Helper;
using Cleaner.Windows;

namespace Cleaner.AdminTest;

/// <summary>
/// Three programs in one file, told apart by how they are started:
/// "drive": the app's side, without administrator rights. "prepare": makes the dummies, waits, and takes them away again.
/// One line name: the administrator helper, with the real server and the real hands behind <see cref="OnlyDummies"/>.
/// The folder they lie in is named admin-(id), and every dummy is named UnhauntTest-(id).
/// </summary>
public static partial class Program
{
    // The helper's copy runs from a folder of this run's own name below Program Files. Not the plain marker: the dummies
    // call that folder gone.
    [GeneratedRegex(@"\\(?:cleaner-tests\\admin-|UnhauntTest-)([0-9a-f]{12})(?:-helper|-shipped)?\\")] private static partial Regex Place();

    private static readonly string Me = Environment.ProcessPath!;
    private static readonly Match At = Place().Match(Me);
    private static readonly string Marker = "UnhauntTest-" + At.Groups[1].Value;
    /// <summary>The test's folder. The helper learns it from the caller, as the real one does.</summary>
    private static string Home = Me[..Math.Max(0, At.Index + At.Length - 1)];
    private static string SafePlace => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Marker + "-helper");

    public static async Task<int> Main(string[] arguments)
    {
        if (!At.Success) { Console.WriteLine("Start this with tools/admin-test.sh"); return 2; }
        return arguments switch
        {
            ["drive"] => Drive(true),
            ["look"] => Drive(false),
            ["prepare"] => await Prepare(),
            [var line] when line.StartsWith("unhaunt-", StringComparison.Ordinal) => await Help(line),
            _ => 2,
        };
    }

    private static Action<string> Log(string file)
    {
        var path = Path.Combine(Home, file);
        return t => { lock (Marker) File.AppendAllText(path, t + Environment.NewLine); };
    }

    private static (IHands Hands, IAdminHands Admin, RealSystem System) Hands(Action<string> log)
    {
        var system = new RealSystem(Home);
        var guard = ChangeGuard.Real(system.Folders.Temp);
        var hands = OnlyDummies.Around<IHands>(new RealHands(guard, (RealFiles)system.World.Files), Marker, log);
        return (hands, OnlyDummies.Around<IAdminHands>(new RealAdminHands(guard, hands), Marker, log), system);
    }

    // ---- The administrator helper -------------------------------------------------------------------------------

    /// <summary>The same steps as the real one's Main, with careful hands.</summary>
    private static async Task<int> Help(string name)
    {
        using var line = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await line.ConnectAsync(5000);
        var end = new Microsoft.Win32.SafeHandles.SafeFileHandle(line.SafePipeHandle.DangerousGetHandle(), false);
        var caller = Caller.Look(end);
        if (Place().Match(caller.AppPath ?? "") is not { Success: true } at) return 3;
        Home = caller.AppPath![..(at.Index + at.Length - 1)];
        var log = Log("helper.txt");
        if (Caller.WhyNot(caller) is { } no)
        {
            log("Refused the caller: " + no);
            Wire.Send(line, HelperAnswer.No(no));
            line.WaitForPipeDrain();
            return 3;
        }
        var (hands, admin, system) = Hands(log);
        var world = system.World;
        var server = new HelperServer(world, () => new ScanContext(world, SignedPack.BuiltIn()), ChangeGuard.Real(system.Folders.Temp), hands, admin, new Vault(Path.Combine(Home, "data", "backups"), WindowsIdentity.GetCurrent().User!), log, Caller.AsUser(end, world.Files.OnlyAdmins));
        Wire.Send(line, new HelperAnswer { Ok = true });
        await server.Serve(line, TimeSpan.FromMinutes(2), default);
        log("The helper went home");
        return 0;
    }

    // ---- Making the dummies -------------------------------------------------------------------------------------

    private static async Task<int> Prepare()
    {
        var log = Log("prepare.txt");
        var (hands, admin, _) = Hands(_ => { });
        var dummies = new Dummies(Marker, hands, admin);
        try
        {
            dummies.Make(log);
            File.WriteAllText(Path.Combine(Home, "ready"), "");
            await Shipped(log, dummies.Folder);
            log("shipped helper checked");
            for (var i = 0; i < 1800 && !File.Exists(Path.Combine(Home, "done")); i++) await Task.Delay(200); // six minutes at most
        }
        catch (Exception x) { log($"FAILED {x}"); }
        finally
        {
            dummies.Remove(log);
            var left = dummies.Photo();
            log(left.Count == 0 ? "NOTHING LEFT" : "LEFT BEHIND:\n" + string.Join("\n", left.Keys));
        }
        return 0;
    }

    /// <summary>The helper that goes into the installer, with administrator rights. It is a preview here, so it must look and then refuse.</summary>
    private static async Task Shipped(Action<string> log, string folder)
    {
        var program = Path.Combine(Path.GetDirectoryName(Me)!, HelperFile.Name);
        if (!File.Exists(program)) { log("SHIPPED: not there"); return; }
        var watch = Stopwatch.StartNew();
        var name = "unhaunt-" + Guid.NewGuid().ToString("N");
        using var line = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string sum;
        using (var held = File.OpenHandle(program)) sum = HelperFile.Hash(held);
        var (file, words) = Elevation.Command(program, sum, SafePlace + "-shipped", name, Elevation.Names())!.Value;
        using var p = Process.Start(new ProcessStartInfo(file, words) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory });
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await line.WaitForConnectionAsync(wait.Token);
        var hello = await Wire.Receive<HelperAnswer>(line, Wire.LongestAnswer, wait.Token);
        log($"SHIPPED: hello {hello?.Ok} {hello?.Why} after {watch.ElapsedMilliseconds} ms");
        Wire.Send(line, new HelperAsk { Op = HelperOp.Check, Kind = ItemKind.Folder, Path = folder, Reason = Reason.LeftoverOfRemovedApp });
        var answer = await Wire.Receive<HelperAnswer>(line, Wire.LongestAnswer, wait.Token);
        log($"SHIPPED: check says {answer?.Ok} '{answer?.Why}' after {watch.ElapsedMilliseconds} ms");
        Wire.Send(line, new HelperAsk { Op = HelperOp.Bye });
    }

    // ---- The app's side -----------------------------------------------------------------------------------------

    /// <summary>One helper for the whole test, so that Windows asks only once for it.</summary>
    private sealed class Shared(IHelper real) : IHelper
    {
        public HelperAnswer Ask(HelperAsk ask) => real.Ask(ask);
        public void Dispose() { }
    }

    private static int _failed;
    private static void Expect(bool good, string what) { if (!good) _failed++; Console.WriteLine($"{(good ? "PASSED" : "FAILED")}: {what}"); }

    private static int Drive(bool real)
    {
        using var me = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) { Console.WriteLine("This part must run without administrator rights"); return 2; }
        var log = Log("app.txt");
        var (hands, admin, system) = Hands(log);
        var dummies = new Dummies(Marker, hands, admin);
        Process? prepare = null;
        if (real)
        {
            try { prepare = Process.Start(new ProcessStartInfo(Path.Combine(Home, "shipped", "current", "Unhaunt.exe"), "prepare") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }); }
            catch (Win32Exception x) when (x.NativeErrorCode == 1223) { Console.WriteLine("The owner said no to Windows' question"); return 4; }
            for (var i = 0; i < 300 && !File.Exists(Path.Combine(Home, "ready")); i++) Thread.Sleep(200);
        }
        try { Test(system, hands, dummies, real); }
        catch (Exception x) { Expect(false, x.ToString()); }
        finally
        {
            File.WriteAllText(Path.Combine(Home, "done"), "");
            prepare?.WaitForExit(60_000);
            Tidy(system);
        }
        if (real)
        {
            Console.WriteLine("---- the part with administrator rights");
            Console.WriteLine(File.ReadAllText(Path.Combine(Home, "prepare.txt")));
            Expect(dummies.Photo().Count == 0, "no dummy is left on the PC");
        }
        return _failed == 0 ? 0 : 1;
    }

    [GeneratedRegex(@"UnhauntTest-[0-9a-f]{12}")] private static partial Regex AnyMarker();

    /// <summary>Dummies of this or an earlier run that a failure left in the user's own bin.</summary>
    private static void Tidy(RealSystem system)
    {
        using var me = WindowsIdentity.GetCurrent();
        foreach (var info in Directory.GetFiles($@"C:\$Recycle.Bin\{me.User}", "$I*"))
        {
            if (RecycleBin.ReadInfo(info) is not { } i || AnyMarker().Match(i.Original) is not { Success: true } marker) continue;
            var place = Path.Combine(Path.GetDirectoryName(info)!, "$R" + Path.GetFileName(info)[2..]);
            if (Directory.Exists(place + "-away"))
            {
                if (File.Exists(Path.Combine(place, "planted.txt"))) File.Delete(Path.Combine(place, "planted.txt"));
                if (Directory.Exists(place)) Directory.Delete(place);
                Directory.Move(place + "-away", place);
            }
            var hands = OnlyDummies.Around<IHands>(new RealHands(ChangeGuard.Real(system.Folders.Temp), (RealFiles)system.World.Files), marker.Value, _ => { });
            var r = hands.Purge(place, i.Original);
            Console.WriteLine($"Tidied out of the bin: {i.Original} {r.State} {r.Why}");
        }
    }

    private static List<PlanLine> Scan(RealSystem system)
    {
        var watch = Stopwatch.StartNew();
        var scan = new ScanContext(system.World, SignedPack.BuiltIn());
        var lines = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Smart).Lines;
        Console.WriteLine($"Scan: {lines.Count} lines in {watch.Elapsed.TotalSeconds:0.0} s");
        return [.. lines.Where(l => $"{l.Item.Path}|{l.Item.ValueName}|{l.Item.Title}|{l.Item.Entry?.Command}".Contains(Marker, StringComparison.OrdinalIgnoreCase))];
    }

    private static void Test(RealSystem system, IHands hands, Dummies dummies, bool real)
    {
        // Both of Windows' questions come right at the start, one after the other. The app itself asks when the first item needs it.
        var watch = Stopwatch.StartNew();
        HelperClient? one = null;
        string? why = null;
        if (real)
        {
            using var sum = File.OpenHandle(Path.Combine(Path.GetDirectoryName(Me)!, HelperFile.Name));
            (one, why) = HelperClient.Start(Me, HelperFile.Hash(sum), SafePlace);
            Expect(one is not null, $"the helper started: {why ?? "yes"}, {watch.Elapsed.TotalSeconds:0.0} s with the click");
        }
        try { Test(system, hands, dummies, one); }
        finally { one?.Dispose(); }
    }

    private static void Test(RealSystem system, IHands hands, Dummies dummies, HelperClient? one)
    {
        var before = dummies.Photo();
        Console.WriteLine($"{before.Count} things to compare");
        var lines = Scan(system);
        foreach (var l in lines) Console.WriteLine($"  {l.Item.Kind} {l.Item.Path} {l.Item.ValueName}: {l.Decision.Verdict}, {l.Decision.Disposal}, administrator {l.Decision.NeedsAdmin}. {l.Decision.Why}");
        if (one is null) return;
        // What the AI would suggest: a folder the rules alone cannot prove. The owner ticks it.
        var scan = new ScanContext(system.World, SignedPack.BuiltIn());
        var gather = new Gatherer(scan);
        foreach (var path in new[] { dummies.Folder, dummies.Closed })
        {
            if (lines.Any(l => WinPath.Same(l.Item.Path, path)) || gather.FromFolder(path) is not { } folder) continue;
            var item = new ItemStore().Add(folder);
            var decision = gather.Decide(gather.Gather(item, Reason.LooksUnneeded), Reason.LooksUnneeded);
            Console.WriteLine($"  Folder by hand: {decision.Verdict}, administrator {decision.NeedsAdmin}. {decision.Why}");
            lines.Add(new PlanLine { Item = item, Reason = Reason.LooksUnneeded, Group = "suggested", Decision = decision });
        }
        Expect(lines.Any(l => WinPath.Same(l.Item.Path, dummies.Closed) && l.Decision.NeedsAdmin && l.Selectable), "a folder in the user's own place, with a file for administrators, is offered as theirs");
        ItemKind[] kinds = [ItemKind.Folder, ItemKind.RegistryKey, ItemKind.StartupEntry, ItemKind.Service, ItemKind.FirewallRule, ItemKind.ScheduledTask, ItemKind.Shortcut];
        foreach (var k in kinds) Expect(lines.Any(l => l.Item.Kind == k && l.Decision.NeedsAdmin && l.Selectable), $"the scan offers the dummy {k}");
        lines = [.. lines.Where(l => l.Selectable)];

        var later = TimeSpan.Zero;
        using var store = new Store(null, () => DateTime.UtcNow + later);
        var cleaning = new Cleaning(store, hands, ChangeGuard.Real(system.Folders.Temp), () => new ScanContext(system.World, SignedPack.BuiltIn()), Path.Combine(Home, "data", "backups"), () => (new Shared(one), null));
        RunReport Clean(IReadOnlyList<PlanLine> some, string what)
        {
            var r = cleaning.Run(some);
            foreach (var l in r.Lines) Expect(l.State == ActionState.Done, $"{what}: {l.Line.Item.Kind} {l.Line.Item.Path} is {l.State} {l.Note}");
            return r;
        }
        var first = Clean(lines, "clean");
        var after = dummies.Photo();
        Expect(after.Count == 0, "everything is gone" + (after.Count == 0 ? "" : ", except\n  " + string.Join("\n  ", after.Keys)));

        var undo = cleaning.UndoRun(first.RunId, system.World.Files);
        Expect(undo.Notes.Count == 0, $"undo put back {undo.Restored} things {string.Join(". ", undo.Notes)}");
        var difference = Dummies.Difference(before, dummies.Photo());
        Expect(difference.Length == 0, "everything is as it was" + (difference.Length == 0 ? "" : ", except\n" + difference));

        var onDisk = lines.Where(l => l.Item.Kind is ItemKind.Folder or ItemKind.Shortcut).ToList();
        Clean(onDisk, "clean again");
        var places = store.InBin().Select(x => x.Piece.BinPath!).ToList();
        Expect(places.Count > 0 && places.All(p => File.Exists(p) || Directory.Exists(p)), $"{places.Count} pieces are in the Recycle Bin");
        // The bin belongs to the user, so a program of theirs can put something else in there under the same name.
        var (action, piece) = store.InBin().First(x => WinPath.Same(x.Piece.Path, dummies.Folder));
        Directory.Move(piece.BinPath!, piece.BinPath + "-away");
        Directory.CreateDirectory(piece.BinPath!);
        File.WriteAllText(Path.Combine(piece.BinPath!, "planted.txt"), "planted");
        var swapped = one.Ask(new HelperAsk { Op = HelperOp.Undo, Receipt = UndoInfo.From(store.Action(action)!.Undo)!.Receipt, Places = [new HelperPlace(piece.Path, piece.BinPath)] });
        Expect(!swapped.Ok && !Directory.Exists(dummies.Folder), $"something planted in the bin is not carried into ProgramData: {swapped.Why ?? swapped.Results.FirstOrDefault()?.Why}");
        File.Delete(Path.Combine(piece.BinPath!, "planted.txt"));
        Directory.Delete(piece.BinPath!);
        Directory.Move(piece.BinPath + "-away", piece.BinPath!);

        var (items, _, notes) = cleaning.EmptyOurs(system.World.Files);
        Expect(items == places.Count && notes.Count == 0 && !places.Any(p => File.Exists(p) || Directory.Exists(p)), $"emptied {items} of them from the bin for good {string.Join(". ", notes)}");
        var pcItself = one.Ask(new HelperAsk { Op = HelperOp.Undo, Receipt = "0123456789abcdef0123456789abcdef" });
        Expect(!pcItself.Ok, $"a made-up receipt is refused: {pcItself.Why}");

        var records = Path.Combine(Home, "data", "backups", "admin");
        var kept = Directory.GetFileSystemEntries(records).Length;
        later = TimeSpan.FromDays(91);
        cleaning.DropOld();
        Expect(kept > 0 && Directory.GetFileSystemEntries(records).Length == 0, $"the helper's {kept} records can be removed without administrator rights after 90 days");
    }
}
