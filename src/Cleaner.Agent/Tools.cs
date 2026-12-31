using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cleaner.Core;

namespace Cleaner.Agent;

[Flags]
public enum Field { None = 0, Items = 1, Reason = 2, Explain = 4, Cursor = 8, Query = 16, Step = 32, Job = 64, ItemsIfAny = 128 }

/// <summary>One of the 15 tools: its limits are the model's limits. There is no general shell.</summary>
public sealed record ToolSpec(string Name, string About, Field Fields, Reason[] Reasons, bool Closes = false)
{
    public const string ItemPattern = "^i_[0-9]{4,7}$";

    public JsonObject Schema(bool asked)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        void Add(string name, JsonObject schema, bool must = true) { props[name] = schema; if (must) required.Add(name); }
        JsonObject Text(string about, int most) => new() { ["type"] = "string", ["maxLength"] = most, ["minLength"] = 1, ["description"] = about };
        if ((Fields & (Field.Items | Field.ItemsIfAny)) != 0)
        {
            Add("items", new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = Limits.ItemsPerAction, ["items"] = new JsonObject { ["type"] = "string", ["pattern"] = ItemPattern }, ["description"] = "Item IDs such as i_0192" },
                must: Fields.HasFlag(Field.Items));
        }
        if (Fields.HasFlag(Field.Job)) Add("job", new JsonObject { ["type"] = "string", ["enum"] = Names(Enum.GetValues<WindowsJobId>().Select(j => j.Snake())) });
        if (Fields.HasFlag(Field.Query)) Add("query", Text("An app or maker name", 80));
        if (Fields.HasFlag(Field.Step)) Add("step", Text("A step number such as 041, or a case such as c_0017", 12));
        if (Fields.HasFlag(Field.Reason)) Add("reason", new JsonObject { ["type"] = "string", ["enum"] = Names(ReasonsFor(asked).Select(r => r.Snake())), ["description"] = "Picks the check that code runs" });
        if (Fields.HasFlag(Field.Explain)) Add("explain", Text("One plain sentence for the owner, at most 20 words: what it is and why", Limits.ExplainChars));
        if (Fields.HasFlag(Field.Cursor)) Add("cursor", Text("Only to continue a long result", 12), must: false);
        Add("learned", Text("One sentence, at most 20 words, on what the last result showed", Limits.LearnedChars));
        return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required, ["additionalProperties"] = false };
    }

    private static JsonArray Names(IEnumerable<string> names) => [.. names.Select(n => (JsonNode)JsonValue.Create(n))];

    public IEnumerable<Reason> ReasonsFor(bool asked) => Reasons.Where(r => asked || r != Reason.UserRequested);

    public string AsText()
    {
        var f = new List<string>();
        if (Fields.HasFlag(Field.Items)) f.Add("items");
        if (Fields.HasFlag(Field.ItemsIfAny)) f.Add("items?");
        if (Fields.HasFlag(Field.Job)) f.Add($"job ({string.Join(", ", Enum.GetValues<WindowsJobId>().Select(j => j.Snake()))})");
        if (Fields.HasFlag(Field.Query)) f.Add("query");
        if (Fields.HasFlag(Field.Step)) f.Add("step");
        if (Fields.HasFlag(Field.Reason)) f.Add($"reason ({string.Join(", ", Reasons.Select(r => r.Snake()))})");
        if (Fields.HasFlag(Field.Explain)) f.Add("explain");
        if (Fields.HasFlag(Field.Cursor)) f.Add("cursor?");
        f.Add("learned");
        return $"- {Name}: {string.Join(", ", f)}. {About}";
    }
}

/// <summary>One accepted reply of the model.</summary>
public sealed record ToolCall
{
    public required ToolSpec Tool { get; init; }
    public IReadOnlyList<string> Items { get; init; } = [];
    public Reason? Reason { get; init; }
    public WindowsJobId? Job { get; init; }
    public string Explain { get; init; } = "";
    public string Learned { get; init; } = "";
    public string Query { get; init; } = "";
    public string Step { get; init; } = "";
    public int Cursor { get; init; }

    /// <summary>Two calls with the same key ask the same thing. "learned" and "explain" do not count.</summary>
    public string Key => $"{Tool.Name}|{string.Join(",", Items.Order(StringComparer.Ordinal))}|{Reason}|{Job}|{Query.ToLowerInvariant()}|{Step}|{Cursor}";

    /// <summary>What is kept and sent again: only the checked fields.</summary>
    public string Arguments(bool withTool = false)
    {
        var o = new JsonObject();
        if (withTool) o["tool"] = Tool.Name;
        if (Items.Count > 0) o["items"] = new JsonArray([.. Items.Select(i => (JsonNode)JsonValue.Create(i))]);
        if (Job is { } j) o["job"] = j.Snake();
        if (Query.Length > 0) o["query"] = Query;
        if (Step.Length > 0) o["step"] = Step;
        if (Reason is { } r) o["reason"] = r.Snake();
        if (Explain.Length > 0) o["explain"] = Explain;
        if (Cursor > 0) o["cursor"] = Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture);
        o["learned"] = Learned;
        return o.ToJsonString(Tools.Json);
    }
}

public static partial class Tools
{
    public static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly Reason[] FileReasons =
    [
        Reason.RebuildableCache, Reason.OldDiagnosticFile, Reason.LeftoverOfRemovedApp, Reason.ExactDuplicate, Reason.InstallerAlreadyInstalled,
        Reason.ExtractedArchive, Reason.IdleProjectDependencies, Reason.UserRequested, Reason.LooksUnneeded,
    ];

    public static readonly IReadOnlyList<ToolSpec> All =
    [
        new("list_cases", "Shows unexplained items, largest first.", Field.Cursor, []),
        new("look_inside", "Opens items: contents, sizes, dates.", Field.Items | Field.Cursor, []),
        new("identify", "Finds the signature, publisher, owning app and download source.", Field.Items | Field.Cursor, []),
        new("find_links", "Lists everything that points at an item, and whether it still works.", Field.Items | Field.Cursor, []),
        new("installed_apps", "Searches every installed app from every source.", Field.Query | Field.Cursor, []),
        new("read_text", "Reads up to 500 characters of a text file.", Field.Items, []),
        new("recall", "Reopens the full record of an earlier step or case.", Field.Step | Field.Cursor, []),
        new("recycle", "Stages files or folders for the Recycle Bin.", Field.Items | Field.Reason | Field.Explain, FileReasons, true),
        new("remove_key", "Stages a registry key or value, with a backup.", Field.Items | Field.Reason | Field.Explain, [Reason.DeadRegistryEntry, Reason.LeftoverOfRemovedApp], true),
        new("remove_entry", "Stages a dead service, task, startup entry, shortcut, PATH entry or firewall rule.", Field.Items | Field.Reason | Field.Explain, [Reason.DeadSystemEntry, Reason.LeftoverOfRemovedApp], true),
        new("repair", "Stages a fix to a shortcut, a file name or an extension.", Field.Items | Field.Reason | Field.Explain, [Reason.MovedTarget, Reason.WrongExtension, Reason.UnusableName], true),
        new("run_windows_job", "Stages one of a fixed list of Windows cleanup jobs.", Field.Job | Field.Explain, [], true),
        new("uninstall_app", "Stages an app's own uninstaller. Only if the owner asked for it.", Field.Items | Field.Explain, [], true),
        new("keep", "Closes a case: the item is needed.", Field.ItemsIfAny | Field.Explain, [], true),
        new("ask_user", "Closes a case: you cannot tell. Also the way to answer the owner.", Field.ItemsIfAny | Field.Explain, [], true),
    ];

    public static ToolSpec Get(string name) => All.First(t => t.Name == name);

    [GeneratedRegex(ToolSpec.ItemPattern)] private static partial Regex ItemId();
    [GeneratedRegex("^(c_[0-9]{4}|[0-9]{1,6})$")] private static partial Regex StepId();

    /// <summary>"Check it against a schema and reject anything else." Returns the call, or what is wrong with it in one sentence.</summary>
    public static (ToolCall? Call, string? Problem) Check(string? name, string? arguments, bool asked, IReadOnlyList<ToolSpec>? allowed = null)
    {
        if ((allowed ?? All).FirstOrDefault(t => t.Name == name) is not { } tool) return (null, $"There is no tool named {Short(name)}.");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments); }
        catch (JsonException) { return (null, "The arguments are not valid JSON."); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, "The arguments must be one JSON object.");
            var call = new ToolCall { Tool = tool };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!seen.Add(p.Name)) return (null, $"The field {Short(p.Name)} appears twice.");
                var v = p.Value;
                string? Text(int most) => v.ValueKind == JsonValueKind.String && v.GetString() is { } s && s.Trim().Length > 0 && s.Length <= most ? s.Trim() : null;
                switch (p.Name)
                {
                    case "learned":
                        if (Text(Limits.LearnedChars) is not { } learned) return (null, $"\"learned\" must be one sentence of at most {Limits.LearnedChars} characters.");
                        call = call with { Learned = OneLine(learned) };
                        break;
                    case "explain" when tool.Fields.HasFlag(Field.Explain):
                        if (Text(Limits.ExplainChars) is not { } explain) return (null, $"\"explain\" must be one sentence of at most {Limits.ExplainChars} characters.");
                        call = call with { Explain = OneLine(explain) };
                        break;
                    case "items" when (tool.Fields & (Field.Items | Field.ItemsIfAny)) != 0:
                        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() is 0 or > Limits.ItemsPerAction || v.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.String || !ItemId().IsMatch(i.GetString()!)))
                            return (null, $"\"items\" must hold 1 to {Limits.ItemsPerAction} IDs such as i_0192. Never a path.");
                        call = call with { Items = [.. v.EnumerateArray().Select(i => i.GetString()!).Distinct(StringComparer.Ordinal)] };
                        break;
                    case "reason" when tool.Fields.HasFlag(Field.Reason):
                        var reason = v.ValueKind == JsonValueKind.String ? Names.ParseReason(v.GetString()) : null;
                        if (reason == Reason.UserRequested && !asked) return (null, "user_requested is only for what the owner asked in the ask bar.");
                        if (reason is null || !tool.Reasons.Contains(reason.Value)) return (null, $"\"reason\" for {tool.Name} must be one of: {string.Join(", ", tool.ReasonsFor(asked).Select(r => r.Snake()))}.");
                        call = call with { Reason = reason };
                        break;
                    case "job" when tool.Fields.HasFlag(Field.Job):
                        if (v.ValueKind != JsonValueKind.String || Enum.GetValues<WindowsJobId>().Where(j => j.Snake() == v.GetString()).ToArray() is not [var job]) return (null, "\"job\" is not on the list.");
                        call = call with { Job = job };
                        break;
                    case "query" when tool.Fields.HasFlag(Field.Query):
                        if (Text(80) is not { } query) return (null, "\"query\" must be a name of at most 80 characters.");
                        call = call with { Query = OneLine(query) };
                        break;
                    case "step" when tool.Fields.HasFlag(Field.Step):
                        var step = v.ValueKind == JsonValueKind.Number ? v.GetRawText() : v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                        if (!StepId().IsMatch(step)) return (null, "\"step\" must be a step number such as 041, or a case such as c_0017.");
                        call = call with { Step = step };
                        break;
                    case "cursor" when tool.Fields.HasFlag(Field.Cursor):
                        if (v.ValueKind is JsonValueKind.Null) break;
                        var cursor = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
                        if (cursor.Length == 0) break;
                        if (!int.TryParse(cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var at) || at > 1_000_000) return (null, "\"cursor\" must be the one from the last result.");
                        call = call with { Cursor = at };
                        break;
                    default: return (null, $"{tool.Name} has no field {Short(p.Name)}.");
                }
            }
            string? missing = !seen.Contains("learned") ? "learned"
                : tool.Fields.HasFlag(Field.Items) && !seen.Contains("items") ? "items"
                : tool.Fields.HasFlag(Field.ItemsIfAny) && !asked && !seen.Contains("items") ? "items"
                : tool.Fields.HasFlag(Field.Reason) && !seen.Contains("reason") ? "reason"
                : tool.Fields.HasFlag(Field.Explain) && !seen.Contains("explain") ? "explain"
                : tool.Fields.HasFlag(Field.Job) && !seen.Contains("job") ? "job"
                : tool.Fields.HasFlag(Field.Query) && !seen.Contains("query") ? "query"
                : tool.Fields.HasFlag(Field.Step) && !seen.Contains("step") ? "step" : null;
            return missing is null ? (call, null) : (null, $"The field \"{missing}\" is missing.");
        }
    }

    private static string Short(string? s) => $"\"{OneLine((s ?? "")[..Math.Min(40, s?.Length ?? 0)])}\"";

    /// <summary>No line breaks and no control characters, so nothing the model writes can look like another line of its memory.</summary>
    public static string OneLine(string s)
    {
        s = Unseen.Remove(s);
        if (!s.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) return s;
        return string.Join(' ', new string([.. s.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c)]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
