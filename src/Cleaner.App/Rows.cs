using System.ComponentModel;
using System.Runtime.CompilerServices;
using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Desk;
using Cleaner.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Cleaner.App;

public abstract class Row : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One line of the plan. Its box speaks for everything inside.</summary>
public sealed partial class GroupRow(PlanGroup group, PlanModel plan, Action changed) : Row
{
    public PlanGroup Group => group;
    public string Title => group.Title;
    public string Glyph => group.Lines[0].Group switch
    {
        "leftovers" => "\uE8B7", "caches" => "\uE72C", "setup" => "\uE896", "duplicates" => "\uE8C8", "diagnostics" => "\uE9D9", "registry" => "\uE8FD", "entries" => "\uE71B", "repairs" => "\uE90F",
        "projects" => "\uE943", "large" => "\uE7C3", "requested" => "\uE8BD", "aicaches" or "suggested" => "\uE99A", "unsure" => "\uE897", "uninstall" => "\uE74D", _ => "\uE770",
    };
    public string Subtitle => group.Subtitle;
    public string Amount => Words.Amount(group.Lines[0].Group, [.. group.Lines.Select(l => l.Item)]);
    public bool CanTick => group.Lines.Any(l => l.Selectable);
    private string Named => Amount.Length > 0 ? $"{Title}, {Amount}" : Title;
    public string TickName => $"{Named}. {Subtitle}";
    public string OpenName => $"{Named}. Open the proof";
    /// <summary>Its details are the ones on the right.</summary>
    public bool IsShown { get; set { if (field == value) return; field = value; Changed(nameof(Shown)); } }
    public Visibility Shown => Shell.Show(IsShown);
    /// <summary>Single items may have been ticked on the proof page.</summary>
    public void Again() => Changed(nameof(Ticked));

    public bool? Ticked
    {
        get => plan.State(group);
        set
        {
            if (value == plan.State(group)) return;
            foreach (var l in group.Lines) plan.Tick(l, value == true);
            Changed();
            changed();
        }
    }
}

public sealed record CheckRow(string Text, bool Passed)
{
    public string PassedGlyph => Passed ? "\uE73E" : "";
    public string FailedGlyph => Passed ? "" : "\uE711";
    public string Name => Passed ? $"Yes: {Text}" : $"No: {Text}";
}

/// <summary>One item with its proof.</summary>
public sealed partial class ItemRow(PlanLine line, PlanModel plan, Action changed) : Row
{
    public PlanLine Line => line;
    public bool Open { get; set; }
    /// <summary>The whole group may have been ticked in the plan.</summary>
    public void Again() => Changed(nameof(Ticked));
    public string Title => line.Item.Title;
    public string Explain => line.Explain.Length > 0 && line.Explain != line.Item.Title ? line.FoundBy == "model" ? $"The AI says: {line.Explain}" : line.Explain : line.Decision.Why;
    public string Why => line.Decision.Why;
    public string Amount => line.Item.Size > 0 ? Words.Size(line.Item.Size) : "";
    public string Place => Unseen.Remove(line.Item.ValueName is { } v ? $"{line.Item.Path}, value “{v}”" : line.Item.Entry is { Kind: ItemKind.PathEntry } e ? e.Command : line.Item.Path);
    public bool CanTick => line.Selectable;
    public string TickName => $"{Title}, {Amount}";
    public string Facts
    {
        get
        {
            var i = line.Item;
            var parts = new List<string>();
            if (i.AppName is not null) parts.Add($"Belonged to {i.AppName}");
            if (i.Files > 1) parts.Add(Words.Count(i.Files, "file", "files"));
            if (i.ChangedUtc > DateTime.UnixEpoch) parts.Add($"last changed {Words.Day(i.ChangedUtc)}");
            parts.Add(line.Decision.Disposal switch
            {
                Disposal.DeleteNow => "deleted at once, because apps rebuild it", Disposal.Recycle => "goes to the Recycle Bin", Disposal.BackUpAndRemove or Disposal.SaveAndRemove => "saved first, then removed",
                Disposal.Repair => line.Item.Repair?.Explain ?? "repaired", Disposal.RunJob => "done with Windows’ own tool", _ => "nothing is done",
            });
            if (line.Decision.NeedsAdmin) parts.Add("needs administrator rights");
            if (line.FoundBy == "model") parts.Add("found by the AI, checked by Unhaunt");
            var s = string.Join(", ", parts);
            return char.ToUpper(s[0]) + s[1..] + ".";
        }
    }
    public IReadOnlyList<CheckRow> Checks => [.. line.Decision.Checks.Select(c => new CheckRow(c.Text, c.Passed))];
    public string Members => line.Item.Members.Count == 0 ? "" : "The largest: " + string.Join(", ", line.Item.Members.OrderByDescending(m => m.Size).Take(6).Select(m => $"{Unseen.Remove(WinPath.Name(m.Path))} ({Words.Size(m.Size)})"));
    public Visibility HasMembers => Shell.Show(line.Item.Members.Count > 0);
    public Visibility IsFile => Shell.Show(line.Item.IsOnDisk);

    public bool Ticked
    {
        get => plan.IsTicked(line);
        set { if (value == plan.IsTicked(line)) return; plan.Tick(line, value); Changed(); changed(); }
    }
}

public sealed partial class AppRow(AppLine line) : Row
{
    public ImageSource? Icon { get; set { field = value; Changed(); Changed(nameof(NoIcon)); } }
    public Visibility NoIcon => Shell.Show(Icon is null);
    private AppLine _line = line;
    public AppLine Line { get => _line; set { _line = value; Changed(nameof(Size)); } }
    public string Name => Unseen.Remove(_line.App.Name);
    public string About => string.Join(", ", new[] { _line.App.Publisher, _line.App.Source is "Windows" ? null : _line.App.Source, _line.LastUsed is { } u ? $"last used {Words.Day(u)}" : null }.OfType<string>().Where(s => s.Length > 0));
    public string Maker => string.Join(", ", new[] { _line.App.Publisher, _line.App.Source is "Windows" ? null : _line.App.Source }.OfType<string>().Where(s => s.Length > 0));
    public string LastUsed => _line.LastUsed is { } u ? Words.Day(u) : "";
    public string Size => _line.Size is > 0 and var s ? Words.Size(s) : "";
    public bool CanUninstall => _line.CanUninstall;
    public string UninstallName => $"Uninstall {Name}";
}

/// <summary>One line under a finished clean.</summary>
public sealed record ResultRow(string Title, string Names, string Amount)
{
    public string Name => string.Join(", ", new[] { Title, Names, Amount }.Where(s => s.Length > 0));
}

public sealed class PieceRow(JournalAction action)
{
    public JournalAction Action => action;
    public string Title => Unseen.Remove(action.Title);
    public string About => string.Join(". ", new[] { State(action), action.Note }.OfType<string>().Where((s, i) => s.Length > 0 && (i == 0 || !State(action).StartsWith(s, StringComparison.Ordinal))));
    public string Place => Unseen.Remove(action.Path);
    public Visibility CanUndo => Shell.Show(action.CanUndo);
    public string UndoName => $"Put {Title} back";

    private static string State(JournalAction a) => a.State switch
    {
        ActionState.Done => a.Disposal switch { Disposal.Recycle => $"{Words.Size(a.Size)} in the Recycle Bin", Disposal.DeleteNow => $"{Words.Size(a.Size)} deleted, apps rebuild it", Disposal.Repair => "Repaired", Disposal.RunJob => "Done by Windows", Disposal.Uninstall => "Handed to its uninstaller", _ => "Removed, backup kept" },
        ActionState.Undone => "Put back", ActionState.Emptied => "Emptied from the Recycle Bin, so it cannot come back", ActionState.Skipped => "Left alone", ActionState.Failed => "Did not work", _ => "Not finished",
    };
}

public sealed class RunGroupRow(long run, string group, IReadOnlyList<JournalAction> actions)
{
    public long Run => run;
    public string Group => group;
    public string Title => $"{Figures.GroupName(group)}, {Words.Count(actions.Count, "item", "items")}";
    public IReadOnlyList<PieceRow> Pieces => [.. actions.Take(500).Select(a => new PieceRow(a))];
    public Visibility CanUndo => Shell.Show(actions.Any(a => a.CanUndo));
    public string UndoName => $"Put back: {Title}";
    /// <summary>A long list waits until somebody opens it.</summary>
    public bool Open => actions.Count <= 40;
}

public sealed class RunRow(JournalRun run, IReadOnlyList<JournalAction> actions)
{
    public JournalRun Run => run;
    public string Glyph => run.By == "autopilot" ? "\uE945" : "\uEA99";
    public string Title => Words.Moment(run.Started);
    public string About
    {
        get
        {
            var parts = new List<string>();
            if (run.By == "autopilot") parts.Add("by autopilot");
            if (run.FreedNow > 0) parts.Add($"{Words.Size(run.FreedNow)} freed");
            if (run.Waiting > 0) parts.Add($"{Words.Size(run.Waiting)} to the Recycle Bin");
            var registry = actions.Count(a => a.State is ActionState.Done or ActionState.Undone && a.Disposal is Disposal.BackUpAndRemove or Disposal.SaveAndRemove);
            if (registry > 0) parts.Add(Words.Count(registry, "entry", "entries") + " removed");
            var undone = actions.Count(a => a.State == ActionState.Undone);
            if (undone > 0) parts.Add($"{undone:N0} put back");
            if (run.Note is not null) parts.Add(run.Note);
            var s = parts.Count == 0 ? "nothing was changed" : string.Join(", ", parts);
            return char.ToUpper(s[0]) + s[1..];
        }
    }
    public IReadOnlyList<RunGroupRow> Groups => [.. actions.GroupBy(a => a.Group).Select(g => new RunGroupRow(run.Id, g.Key, [.. g]))];
    public Visibility CanUndo => Shell.Show(actions.Any(a => a.CanUndo));
    public string UndoName => $"Undo the whole clean of {Title}";
}
