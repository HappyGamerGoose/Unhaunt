using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Desk;
using Cleaner.Executor;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

public sealed partial class ResultView : UserControl
{
    public event Action? Done;
    private RunReport? _report;
    private bool _loading;

    public ResultView() => InitializeComponent();

    public void Load(RunReport r)
    {
        _report = r;
        var done = r.Lines.Count(l => l.State is ActionState.Done or ActionState.Intended);
        (Heading.Text, Waiting.Text) = Words.Result(r);
        Waiting.Visibility = Shell.Show(Waiting.Text.Length > 0);
        (Undone.Text, Undone.Visibility) = ("", Visibility.Collapsed);
        UndoButton.Visibility = Shell.Show(!r.Preview && r.Lines.Any(l => l.State == ActionState.Done && l.Line.Decision.CanUndo));
        EmptyButton.Visibility = Shell.Show(!r.Preview && r.Waiting > 0);
        var left = r.Lines.Where(l => l.Note is not null && l.State != ActionState.Intended).ToList();
        // A repaired shortcut or a started uninstaller has a note too, and was not left alone.
        LeftTitle.Text = r.Preview ? "It would clean" : left.Count == 0 ? "" : left.All(l => l.State is ActionState.Skipped or ActionState.Failed) ? "Left alone" : "Worth knowing";
        ResultRow[] rows = [.. Figures.Outcome(r).Select(o => new ResultRow(o.Title, o.Names, o.Amount))];
        Left.ItemsSource = rows;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Left, LeftTitle.Text);
        LeftPart.Visibility = Shell.Show(rows.Length > 0);
        _loading = true;
        Auto.IsOn = Shell.Session.Settings.Autopilot;
        AutoPart.Visibility = Shell.Show(!r.Preview && done > 0);
        _loading = false;
        DoneButton.Focus(FocusState.Programmatic);
        Shell.Run(Count);
    }

    /// <summary>The figures of this clean, and what is free on the drive now.</summary>
    private async Task Count()
    {
        var r = _report!;
        var s = Shell.Session;
        var state = await Task.Run(s.State);
        var free = new Fact($"Free on {s.World.System.Folders.SystemDrive[..2]} now", Words.Size(state.DriveFree));
        if (r.Preview) Totals.Set(new Fact("Would be freed at once", Words.Size(r.FreedNow)), new Fact("Would move to the Recycle Bin", Words.Size(r.Waiting)), free);
        else Totals.Set(new Fact("Cleaned", Words.Count(r.Lines.Count(l => l.State == ActionState.Done), "item", "items")), new Fact("Moved to the Recycle Bin", r.Waiting > 0 ? Words.Size(r.Waiting) : "Nothing"), free);
    }

    private void Say(string text) => (Undone.Text, Undone.Visibility) = (text, Visibility.Visible);

    private void OnUndo(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        UndoButton.IsEnabled = EmptyButton.IsEnabled = false;
        var run = _report!.RunId;
        try { Say(HistoryPage.Sentence(await Shell.Change(s => s.Cleaning.UndoRun(run, s.Files)))); }
        finally { UndoButton.IsEnabled = EmptyButton.IsEnabled = true; }
        await Recount();
        await Count();
    }, Say);

    private void OnEmpty(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        if (!await HistoryPage.Empty()) return;
        await Recount();
        Waiting.Text = EmptyButton.Visibility == Visibility.Visible ? "Part of it is still in the Recycle Bin." : "What Unhaunt put in the Recycle Bin is gone for good. Everything else in it is still there.";
        Waiting.Visibility = Visibility.Visible;
        await Count();
    }, Say);

    /// <summary>What can still be undone or emptied. Registry entries can come back also after the bin was emptied.</summary>
    private async Task Recount()
    {
        var (s, run) = (Shell.Session, _report!.RunId);
        var (undo, waiting) = await Task.Run(() => (s.Store.Actions(run).Any(a => a.CanUndo), s.Waiting().Items > 0));
        (UndoButton.Visibility, EmptyButton.Visibility) = (Shell.Show(undo), Shell.Show(waiting));
    }

    private void OnAuto(object sender, RoutedEventArgs e) { if (!_loading) SettingsPage.SetAutopilot(Auto.IsOn); }
    private void OnDone(object sender, RoutedEventArgs e) => Done?.Invoke();
}
