using Cleaner.Desk;
using Cleaner.Executor;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

public sealed partial class HistoryPage : UserControl, IShown
{
    public HistoryPage() { InitializeComponent(); Panes.WideChanged += OnWide; }

    public void Shown() => Shell.Run(Load, Fail);
    private void Fail(string why) => (Message.Title, Message.Message, Message.Severity, Message.IsOpen) = ("That did not work", why, InfoBarSeverity.Warning, true);

    private async Task Load()
    {
        var s = Shell.Session;
        var (rows, waiting, past) = await Task.Run(() =>
        {
            var w = s.Waiting(); // first, because it notices what was emptied or put back in File Explorer
            return (s.Store.Runs().Select(r => new RunRow(r, s.Store.Actions(r.Id))).ToList(), w, s.Store.SoFar());
        });
        var open = _run;
        List.ItemsSource = rows;
        Nothing.Visibility = Shell.Show(rows.Count == 0);
        Panes.Visibility = Shell.Show(rows.Count > 0);
        // After an undo the same clean stays open.
        List.SelectedItem = rows.FirstOrDefault(r => r.Run.Id == open && (Panes.IsWide || Panes.Inside)) ?? (Panes.IsWide ? rows.FirstOrDefault() : null);
        Numbers.Visibility = Shell.Show(rows.Count > 0 || waiting.Items > 0);
        Totals.Set(new Fact("Freed for good so far", Words.Size(past.Freed)),
            new Fact("Waiting in the Recycle Bin", waiting.Items > 0 ? Words.Size(waiting.Bytes) : "Nothing", waiting.Items > 0 ? "Empty these from the bin" : null, () => OnEmpty(this, new RoutedEventArgs())),
            new Fact("Cleans", past.Cleans.ToString("N0")));
    }

    private long? _run;

    private void OnRun(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is not RunRow r) return;
        _run = r.Run.Id;
        (RunTitle.Text, RunAbout.Text, Groups.ItemsSource) = (r.Title, r.About, r.Groups);
        UndoAll.Tag = r;
        UndoAll.Visibility = r.CanUndo;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UndoAll, r.UndoName);
        BackButton.Visibility = Shell.Show(!Panes.IsWide);
        Panes.Inside = true;
    }

    private void OnBack(object sender, RoutedEventArgs e) { Panes.Inside = false; List.SelectedItem = null; }

    private void OnWide()
    {
        BackButton.Visibility = Shell.Show(!Panes.IsWide);
        if (Panes.IsWide && List.SelectedItem is null) List.SelectedIndex = List.Items.Count > 0 ? 0 : -1;
    }

    public static string Sentence(UndoReport r)
    {
        var first = r.Restored switch { 0 => "Nothing was put back", 1 => "It is back where it was", _ => $"{r.Restored:N0} items are back where they were" };
        if (r.Beside > 0) first = $"{Words.Count(r.Restored, "item is", "items are")} back, {r.Beside:N0} of them under a new name";
        return r.Notes.Count == 0 ? first + "." : $"{first}. {string.Join(". ", r.Notes.Take(5))}{(r.Notes.Count > 5 ? $", and {r.Notes.Count - 5} more" : "")}.";
    }

    /// <summary>Always asks. Only what this app put there goes.</summary>
    public static async Task<bool> Empty()
    {
        var s = Shell.Session;
        var (items, bytes) = await Task.Run(s.Waiting);
        if (items == 0 || !await Shell.Ask("Empty these from the Recycle Bin?", $"{Words.Count(items, "item", "items")}, {Words.Size(bytes)}, that Unhaunt put there. They cannot come back after that. Everything else in the bin stays.", "Empty")) return false;
        var r = await Shell.Change(d => d.Cleaning.EmptyOurs(d.Files));
        if (r.Notes.Count > 0) await Shell.Tell("Some items are still in the bin", string.Join("\n", r.Notes.Take(20)));
        return r.Items > 0;
    }

    private void Undo(Func<Session, UndoReport> what) => Shell.Run(async () =>
    {
        IsEnabled = false;
        UndoReport r;
        try { r = await Shell.Change(what); }
        finally { IsEnabled = true; }
        (Message.Title, Message.Message, Message.Severity, Message.IsOpen) = (r.Restored > 0 ? "Undone" : "Undo did not work", Sentence(r), r.Restored > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, true);
        await Load();
    }, Fail);

    private void OnUndoRun(object sender, RoutedEventArgs e) { var r = (RunRow)((Button)sender).Tag; Undo(s => s.Cleaning.UndoRun(r.Run.Id, s.Files)); }
    private void OnUndoGroup(object sender, RoutedEventArgs e) { var g = (RunGroupRow)((Button)sender).Tag; Undo(s => s.Cleaning.UndoGroup(g.Run, g.Group, s.Files)); }
    private void OnUndoOne(object sender, RoutedEventArgs e) { var p = (PieceRow)((Button)sender).Tag; Undo(s => s.Cleaning.Undo(p.Action.Id, s.Files)); }
    private void OnEmpty(object sender, RoutedEventArgs e) => Shell.Run(async () => { if (await Empty()) await Load(); }, Fail);
}
