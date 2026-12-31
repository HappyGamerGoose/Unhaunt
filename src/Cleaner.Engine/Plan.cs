using System.Collections.Concurrent;
using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>Hands out the short IDs the model and the interface use. Nothing else can name an item.</summary>
public sealed class ItemStore
{
    private readonly ConcurrentDictionary<string, Item> _items = new(StringComparer.Ordinal);
    private int _next;

    public Item Add(Item item)
    {
        var id = $"i_{Interlocked.Increment(ref _next):0000}";
        return _items[id] = Shown(item) with { Id = id };
    }

    public Item? Get(string id) => _items.GetValueOrDefault(id);
    public Item? ByPath(string path) => _items.Values.FirstOrDefault(i => i.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
    /// <summary>The same thing, now that more is known about it.</summary>
    public Item Update(Item item) => _items[item.Id] = Shown(item);
    /// <summary>A name that holds direction marks would read on screen as another name.</summary>
    private static Item Shown(Item i) => i with { Title = Unseen.Remove(i.Title), AppName = i.AppName is { } a ? Unseen.Remove(a) : null };
    public int Count => _items.Count;
}

/// <summary>One thing the rules could not explain.</summary>
public sealed record Case(string Id, Item Item, string Area);

public sealed record OwnedPlace(string Place, string App, string? Publisher);

public sealed record ScanResult
{
    public ScanKind Kind { get; init; }
    public string? Folder { get; init; }
    public IReadOnlyList<PlanLine> Lines { get; init; } = [];
    public IReadOnlyList<Case> Cases { get; init; } = [];
    /// <summary>Large folders nobody looked into. A Smart scan hands them to the model.</summary>
    public IReadOnlyList<FolderLine> Folders { get; init; } = [];
    /// <summary>How much there is for a model to look at.</summary>
    public int ForModel => Cases.Count + Folders.Count;
    public IReadOnlyList<string> Notes { get; init; } = [];
    public IReadOnlyList<OwnedPlace> Owned { get; init; } = [];
    public DriveMap? Map { get; init; }
    public required SystemState State { get; init; }
    /// <summary>Set when Windows predicts a drive failure. Then nothing may be cleaned.</summary>
    public bool DriveFailing { get; init; }
}

/// <summary>The lines people see: one per kind of junk, each opening into its items.</summary>
public sealed record PlanGroup(string Key, string Title, string Subtitle, IReadOnlyList<PlanLine> Lines, bool YourCall)
{
    public long Size => Item.SizeOf([.. Lines.Select(l => l.Item)]);

    public static IReadOnlyList<PlanGroup> From(IEnumerable<PlanLine> lines)
    {
        var groups = new List<PlanGroup>();
        foreach (var g in lines.Where(l => l.Decision.Verdict != Verdict.Blocked)
            .GroupBy(l => (l.Group, YourCall: l.Decision.Verdict != Verdict.Proven)))
        {
            var list = g.OrderByDescending(l => l.Item.Size).ToList();
            var (title, subtitle) = Words(g.Key.Group, list);
            if (g.Key.YourCall && list.Select(l => l.Decision.Why).Distinct().Count() == 1) subtitle = list[0].Decision.Why;
            else if (g.Key.YourCall) subtitle = "Open it to see why Unhaunt did not tick these";
            // What the model suggests is its opinion. One suggestion speaks for itself, in the model's words.
            if (g.Key.Group is "aicaches" or "suggested") subtitle = list is [{ Explain.Length: > 0 } only] ? only.Explain : "Its opinion, not proof. Open it to see why";
            groups.Add(new PlanGroup($"{g.Key.Group}|{g.Key.YourCall}", title, subtitle, list, g.Key.YourCall));
        }
        return [.. groups.OrderBy(g => g.YourCall ? 1 : 0).ThenByDescending(g => g.Size)];
    }

    private static (string, string) Words(string group, List<PlanLine> lines)
    {
        var n = lines.Count;
        string S(string one, string many) => n == 1 ? one : $"{n:N0} {many}";
        var apps = lines.Select(l => l.Item.AppName ?? l.Item.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return group switch
        {
            "leftovers" => (apps == 1 ? $"Left by {lines[0].Item.AppName ?? "a removed app"}" : $"Left by {apps} removed apps", "To the Recycle Bin"),
            "caches" => ("Caches and temp files", "Apps rebuild these"),
            "setup" => (S("An old setup file", "old setup files"), "To the Recycle Bin"),
            "duplicates" => (S("A duplicate download", "duplicate downloads"), "To the Recycle Bin"),
            "diagnostics" => ("Old crash reports and logs", "To the Recycle Bin"),
            "registry" => (S("A dead registry entry", "dead registry entries"), "Backed up first"),
            "entries" => (S("A dead shortcut or startup entry", "dead shortcuts and startup entries"), "Saved first, so undo can put them back"),
            "repairs" => (S("A broken name or shortcut", "broken names and shortcuts"), "Repaired, not removed"),
            "projects" => (n == 1 ? "Dependencies of an idle project" : $"Dependencies of {n} idle projects", "The projects can download these again"),
            "aicaches" => (n == 1 ? $"The AI found an old cache, {lines[0].Item.Title}" : $"The AI found {n:N0} old caches", "To the Recycle Bin"),
            "suggested" => (n == 1 ? $"The AI thinks {lines[0].Item.Title} can go" : $"{n:N0} things the AI thinks can go", "To the Recycle Bin"),
            "unsure" => (n == 1 ? $"Nobody knows what {lines[0].Item.Title} is for" : $"{n:N0} things nobody could explain", "Only you know whether you need them"),
            "requested" => (S("What you asked for", "things you asked for"), "To the Recycle Bin"),
            "uninstall" => (n == 1 ? $"Uninstall {lines[0].Item.Title}" : $"Uninstall {n:N0} apps", "Their own uninstallers do this"),
            "large" => (S("A large old file", "large old files"), "Looks unused, but only you know"),
            _ => (n == 1 ? lines[0].Item.Title : $"{lines[0].Item.Title} and {n - 1} more", lines[0].Decision.Why),
        };
    }
}

public static class BinFit
{
    public const string Why = "The Recycle Bin has no room for it";

    /// <summary>What the bin cannot take becomes "your call", so that nothing of the user's is pushed out. Small things first.</summary>
    public static IReadOnlyList<PlanLine> Apply(IReadOnlyList<PlanLine> lines, ISystem system)
    {
        var room = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var tooBig = new HashSet<PlanLine>(ReferenceEqualityComparer.Instance);
        foreach (var l in lines.Where(l => l.Ticked && l.Decision.Disposal == Disposal.Recycle && l.Item.Path.Length > 3).OrderBy(l => l.Item.Size))
        {
            var root = l.Item.Path[..3];
            if (!room.TryGetValue(root, out var left)) left = system.BinRoom(root) ?? 0;
            if (l.Item.Size > left) tooBig.Add(l);
            else room[root] = left - l.Item.Size;
            room.TryAdd(root, left);
        }
        return tooBig.Count == 0 ? lines : [.. lines.Select(l => tooBig.Contains(l) ? l with { Decision = l.Decision with { Verdict = Verdict.YourCall, Why = Why, Checks = [.. l.Decision.Checks, new Check(Why, false)] } } : l)];
    }
}
