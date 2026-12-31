using System.Security.Cryptography;
using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Fakes;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cleaner.RulePacker;

public sealed class Fixture
{
    public string Path { get; set; } = "";
    public double AgeDays { get; set; }
    public string Expect { get; set; } = "";
}

public sealed class AliasYaml { public string Folder { get; set; } = ""; public string App { get; set; } = ""; }

public static class RuleSource
{
    private static readonly IDeserializer Yaml = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build();

    public static RulePack Load(string folder) => new()
    {
        Built = DateTime.UtcNow.ToString("yyyy-MM-dd"),
        Rules = [.. Directory.GetFiles(folder, "*.yaml").Where(f => System.IO.Path.GetFileName(f) != "aliases.yaml").Order(StringComparer.Ordinal).Select(f => Yaml.Deserialize<Rule>(File.ReadAllText(f)))],
        Aliases = [.. Yaml.Deserialize<List<AliasYaml>>(File.ReadAllText(System.IO.Path.Combine(folder, "aliases.yaml"))).Select(a => new Alias(a.Folder, a.App))],
    };

    /// <summary>Runs a rule's own test case on a fake PC. Returns what went wrong, or null.</summary>
    public static string? Test(Rule rule, string folder)
    {
        if (rule.Problem() is { } problem) return $"{rule.Id}: {problem}";
        var file = System.IO.Path.Combine(folder, rule.Test + ".yaml");
        if (!File.Exists(file)) return $"{rule.Id}: its test case {rule.Test} does not exist";
        var fixtures = Yaml.Deserialize<List<Fixture>>(File.ReadAllText(file));
        if (!fixtures.Any(f => f.Expect == "goes") || !fixtures.Any(f => f.Expect == "stays")) return $"{rule.Id}: the test needs files that go and files that stay";

        var pc = new FakePc();
        var paths = new Dictionary<string, string>();
        foreach (var f in fixtures)
        {
            var parts = f.Path.Split('%');
            var path = pc.Variable(parts[1]) + parts[2];
            pc.File(path, 40_000, f.AgeDays);
            paths[path] = f.Expect;
        }
        var scan = new ScanContext(pc.World, new RulePack { Rules = [rule] });
        var result = new Scanner(scan, new Gatherer(scan), new ItemStore()).Run(ScanKind.Quick);
        var goes = result.Lines.Where(l => l.Ticked).SelectMany(l => l.Item.Members).Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, expect) in paths)
        {
            if (goes.Contains(path) != (expect == "goes")) return $"{rule.Id}: {path} should be one that {expect}";
        }
        return null;
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        var root = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
        var rules = System.IO.Path.Combine(root, "rules");
        var pack = RuleSource.Load(rules);
        var problems = pack.Rules.Select(r => RuleSource.Test(r, rules)).OfType<string>().ToList();
        if (pack.Rules.GroupBy(r => r.Id).Any(g => g.Count() > 1)) problems.Add("Two rules share one id");
        foreach (var p in problems) Console.Error.WriteLine(p);
        if (problems.Count > 0) return 1;

        var keyFile = System.IO.Path.Combine(root, ".tools", "keys", "rules-private.pem");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(keyFile)) key.ImportFromPem(File.ReadAllText(keyFile));
        else { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(keyFile)!); File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem()); Console.WriteLine("Made a new signing key in .tools/keys. Keep a copy somewhere safe."); }

        var output = System.IO.Path.Combine(root, "src", "Cleaner.Engine", "Packs");
        Directory.CreateDirectory(output);
        File.WriteAllText(System.IO.Path.Combine(output, "rules.json"), SignedPack.Sign(pack, key));
        File.WriteAllBytes(System.IO.Path.Combine(output, "rules.pub"), key.ExportSubjectPublicKeyInfo());
        Console.WriteLine($"{pack.Rules.Count} rules and {pack.Aliases.Count} aliases tested and signed.");
        return 0;
    }
}
