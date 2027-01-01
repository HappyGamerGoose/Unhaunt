using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Windows;

// The same engine as the app, with JSON output. It can only look: this program holds no code that changes anything.
var command = args.FirstOrDefault() ?? "help";
var json = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var watch = Stopwatch.StartNew();
Console.OutputEncoding = System.Text.Encoding.UTF8;

switch (command)
{
    case "scan":
    {
        var kind = args.ElementAtOrDefault(1) switch { "quick" => ScanKind.Quick, "folder" => ScanKind.Folder, _ => ScanKind.Smart };
        var system = new RealSystem();
        double first = 0;
        var scan = new ScanContext(system.World, SignedPack.BuiltIn(), wait: false);
        var mapped = watch.Elapsed.TotalSeconds;
        var items = new ItemStore();
        var steps = args.Contains("--steps");
        var result = new Scanner(scan, new Gatherer(scan), items, p => { if (steps) Console.Error.WriteLine($"{watch.Elapsed.TotalSeconds:0.0} {p.Step}"); }, _ => { if (first == 0) first = watch.Elapsed.TotalSeconds; }).Run(kind, args.ElementAtOrDefault(2));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            kind = kind.Snake(), folder = result.Folder, driveFailing = result.DriveFailing, notes = result.Notes,
            groups = PlanGroup.From(result.Lines).Select(g => new { title = g.Title, about = g.Subtitle, ticked = !g.YourCall, bytes = g.Size, lines = g.Lines.Select(l => new { id = l.Item.Id, kind = l.Item.Kind.Snake(), path = l.Item.Path, value = l.Item.ValueName, reason = l.Reason.Snake(), verdict = l.Decision.Verdict.Snake(), admin = l.Decision.NeedsAdmin, why = l.Decision.Why, files = l.Item.Files, bytes = l.Item.Size, checks = l.Decision.Checks.Select(c => $"{(c.Passed ? "yes" : "no")}: {c.Text}") }) }),
            folders = result.Folders,
            cases = result.Cases.Select(c => new { id = c.Id, item = c.Item.Id, path = c.Item.Path, area = c.Area, bytes = c.Item.Size }),
            apps = scan.Catalog.Apps.GroupBy(a => a.Source).ToDictionary(g => g.Key, g => g.Count()), failedSources = scan.Catalog.FailedSources, unreadable = scan.UnreadableKinds.Select(k => k.Snake()), state = result.State,
            seconds = new { map = Math.Round(mapped, 1), firstResult = Math.Round(first, 1), all = Math.Round(watch.Elapsed.TotalSeconds, 1) }, files = result.Map?.Files, memoryMb = Process.GetCurrentProcess().PeakWorkingSet64 >> 20,
        }, json));
        return 0;
    }
    case "who":
    {
        var system = new RealSystem();
        var o = WhoPutThisHere.Explain(new ScanContext(system.World, SignedPack.BuiltIn()), args[1]);
        Console.WriteLine(JsonSerializer.Serialize(o, json));
        return 0;
    }
    case "key":
    {
        var key = new RealSystem().World.Registry.Open(args[1]);
        Console.WriteLine(key is null ? "not readable" : JsonSerializer.Serialize(new { key.IsLink, key.SubKeys, values = key.Values.Select(v => new { v.Name, v.Type, v.Text, size = v.Raw.Length }) }, json));
        return 0;
    }
    case "apps":
        Console.WriteLine(JsonSerializer.Serialize(new RealSystem().AppSources().Select(s => new { s.Name, s.Failed, s.Why, apps = s.Apps.Select(a => new { a.Name, a.Publisher, a.Version, a.InstallFolder, a.Hidden }) }), json));
        return 0;
    case "folders":
        Console.WriteLine(JsonSerializer.Serialize(new RealSystem().Folders, json));
        return 0;
    default:
        Console.WriteLine("cleaner scan [smart|quick|folder <path>]   Look, and print the plan as JSON\ncleaner who <path>                        Say who put it there\ncleaner apps                              List installed apps\ncleaner folders                           List the folders Windows reports");
        return command == "help" ? 0 : 2;
}
