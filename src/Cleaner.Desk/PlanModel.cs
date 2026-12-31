using Cleaner.Core;
using Cleaner.Engine;

namespace Cleaner.Desk;

/// <summary>The plan on the screen: every line, and which of them the user wants. Lines may still arrive while it is shown.</summary>
public sealed class PlanModel
{
    private readonly ISystem? _system;
    private readonly List<PlanLine> _all = [];
    private readonly Dictionary<string, bool> _ticks = new(StringComparer.Ordinal);

    /// <param name="system">Knows how much room the Recycle Bin has, for lines that come after the scan.</param>
    public PlanModel(IEnumerable<PlanLine> lines, ISystem? system = null) { foreach (var l in lines) Put(l); _system = system; Show(); }

    public IReadOnlyList<PlanLine> Lines { get; private set; } = [];
    public IReadOnlyList<PlanLine> Chosen => [.. Lines.Where(IsTicked)];
    public IReadOnlyList<PlanGroup> Groups => PlanGroup.From(Lines);

    private void Show() => Lines = [.. _system is null ? _all : BinFit.Apply(_all, _system)];

    /// <summary>
    /// A later line about the same item replaces the first. A proven folder stands for everything inside it. Inside a folder
    /// that is only a question, each part keeps its own line: whoever says no to the whole may say yes to a part, at once.
    /// </summary>
    private bool Put(PlanLine line)
    {
        if (line.Decision.Verdict == Verdict.Blocked) return false;
        if (line.Item.IsOnDisk)
        {
            if (_all.Any(l => l.Ticked && l.Item.Kind == ItemKind.Folder && WinPath.IsInside(line.Item.Path, l.Item.Path))) return false;
            if (line is { Ticked: true, Item.Kind: ItemKind.Folder }) _all.RemoveAll(l => l.Item.IsOnDisk && l.Selectable && WinPath.IsInside(l.Item.Path, line.Item.Path));
        }
        _all.RemoveAll(l => l.Item.Id == line.Item.Id);
        _all.Add(line);
        return true;
    }

    public bool Add(PlanLine line)
    {
        if (!Put(line)) return false;
        Show();
        return true;
    }

    public void Remove(PlanLine line) { _all.RemoveAll(l => l.Item.Id == line.Item.Id); Show(); }

    public bool IsTicked(PlanLine l) => l.Selectable && (_ticks.TryGetValue(l.Item.Id, out var t) ? t : l.Ticked);

    public void Tick(PlanLine l, bool on) { if (l.Selectable) _ticks[l.Item.Id] = on; }

    /// <summary>True, false, or null when only some of them are ticked.</summary>
    public bool? State(PlanGroup g)
    {
        var on = g.Lines.Count(IsTicked);
        return on == 0 ? false : on == g.Lines.Count ? true : null;
    }
}
