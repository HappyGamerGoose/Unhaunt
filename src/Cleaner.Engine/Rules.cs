using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>One rule: data only, never code. See rules/README.md for the YAML form.</summary>
public sealed record Rule
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>A folder. A segment of * stands for any one folder name.</summary>
    public string Match { get; init; } = "";
    /// <summary>File name pattern inside the folder, at any depth.</summary>
    public string Files { get; init; } = "*";
    /// <summary>Programs that must be closed.</summary>
    public List<string> Owner { get; init; } = [];
    public string Reason { get; init; } = "rebuildable_cache";
    public int MinAgeDays { get; init; } = 7;
    /// <summary>True for temp folders, where people open attachments: leaves out documents, photos and databases.</summary>
    public bool KeepPersonal { get; init; }
    public string Test { get; init; } = "";
    public string ReviewBy { get; init; } = "";

    [JsonIgnore] public Reason? ParsedReason => Names.ParseReason(Reason);

    public bool ExpiredAt(DateTime now) =>
        !DateTime.TryParseExact(ReviewBy, "yyyy-MM", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var month)
        || now >= month.AddMonths(1);

    public string? Problem()
    {
        if (Id.Length == 0 || !Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return "id must be letters, digits and dashes";
        if (Title.Length == 0) return "title is missing";
        if (ParsedReason is not (Core.Reason.RebuildableCache or Core.Reason.OldDiagnosticFile)) return "reason must be rebuildable_cache or old_diagnostic_file";
        if (!Match.StartsWith('%') || Match.Contains("..", StringComparison.Ordinal) || Match.Contains('/')) return "match must start with a variable such as %LOCALAPPDATA%";
        var parts = Match.Split('\\');
        if (parts.Length < 2 && !Match.Equals("%TEMP%", StringComparison.OrdinalIgnoreCase)) return "match is too wide";
        if (parts.Skip(1).Any(p => p.Length == 0 || (p != "*" && p.Contains('*')))) return "* may only stand for a whole folder name";
        if (parts.Length == 2 && parts[1] == "*") return "match is too wide";
        if (MinAgeDays is < 0 or > 3650) return "min_age_days is out of range";
        if (ParsedReason == Core.Reason.OldDiagnosticFile && MinAgeDays < 30) return "logs and crash dumps must be older than 30 days";
        if (Test.Length == 0) return "every rule ships a test case";
        return ExpiredAt(DateTime.MinValue.AddYears(1)) ? "review_by must look like 2027-12" : null;
    }
}

public sealed record Alias(string Folder, string App);

public sealed record RulePack
{
    public int Format { get; init; } = 1;
    public string Built { get; init; } = "";
    public List<Rule> Rules { get; init; } = [];
    public List<Alias> Aliases { get; init; } = [];
}

/// <summary>Packs are signed. An unsigned or changed pack is refused whole, and the scan then runs without rules.</summary>
public static class SignedPack
{
    private sealed record Envelope(string Payload, string Signature);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = false };

    /// <summary>The public half of the maker's key. It signs the rule pack and the releases.</summary>
    public static byte[] PublicKey()
    {
        using var key = new MemoryStream();
        typeof(SignedPack).Assembly.GetManifestResourceStream("rules.pub")!.CopyTo(key);
        return key.ToArray();
    }

    /// <summary>The pack that ships inside the app.</summary>
    public static RulePack BuiltIn()
    {
        var assembly = typeof(SignedPack).Assembly;
        using var text = new StreamReader(assembly.GetManifestResourceStream("rules.json")!);
        return Open(text.ReadToEnd(), PublicKey());
    }

    public static string Sign(RulePack pack, ECDsa key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(pack, Json);
        return JsonSerializer.Serialize(new Envelope(Convert.ToBase64String(payload), Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256))), Json);
    }

    public static RulePack Open(string text, byte[] publicKey)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(text, Json) ?? throw new CryptographicException("The rule pack is empty.");
        var payload = Convert.FromBase64String(envelope.Payload);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out _);
        if (!key.VerifyData(payload, Convert.FromBase64String(envelope.Signature), HashAlgorithmName.SHA256))
            throw new CryptographicException("The rule pack’s signature is not valid.");
        var pack = JsonSerializer.Deserialize<RulePack>(payload, Json) ?? throw new CryptographicException("The rule pack is empty.");
        if (pack.Format != 1) throw new CryptographicException("The rule pack is from another version.");
        // A signature proves who wrote it, not that it is sane. Unsafe rules are dropped even from a signed pack.
        return pack with { Rules = [.. pack.Rules.Where(r => r.Problem() is null)] };
    }
}
