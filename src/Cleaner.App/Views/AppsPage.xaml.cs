using Cleaner.Core;
using Cleaner.Desk;
using Cleaner.Executor;
using Cleaner.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

public sealed partial class AppsPage : UserControl, IShown
{
    private List<AppRow> _all = [];
    private bool _loading, _again;

    public AppsPage()
    {
        InitializeComponent();
        Fit(true);
        SizeChanged += (_, e) => Fit(e.NewSize.Width >= 780);
    }

    private bool? _wide;

    /// <summary>A table with columns where there is room, two lines for each app where there is not.</summary>
    private void Fit(bool wide)
    {
        if (_wide == wide) return;
        _wide = wide;
        List.ItemTemplate = (DataTemplate)Resources[wide ? "WideRow" : "NarrowRow"];
        Columns.Visibility = Shell.Show(wide);
        Grid.SetRow(Bar, wide ? 0 : 1);
        Grid.SetColumn(Bar, wide ? 1 : 0);
        Grid.SetColumnSpan(Bar, wide ? 1 : 2);
        Bar.Margin = new(0, wide ? 0 : 12, 0, 0);
        Bar.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        SearchColumn.Width = wide ? new(320) : new(1, GridUnitType.Star);
    }

    public void Shown()
    {
        Leftovers();
        Watching();
        Shell.Run(Load, Fail);
    }

    private void Fail(string why) => Tell("That did not work", why, InfoBarSeverity.Warning);

    /// <summary>Reads the list each time the page comes up, because apps come and go. Sizes are measured again only when it changed.</summary>
    private async Task Load()
    {
        if (_loading) { _again = true; return; }
        _loading = true;
        try
        {
            var s = Shell.Session;
            var apps = await Task.Run(s.Apps);
            if (_all.Count > 0 && _all.Select(r => r.Line.App.Key).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(apps.Select(a => a.App.Key))) return;
            _all = [.. apps.Select(a => new AppRow(a))];
            Filter();
            _ = ShowIcons(_all);
            var rows = _all.ToLookup(r => r.Line.App.Key, StringComparer.OrdinalIgnoreCase);
            await Task.Run(() => AppList.Measure(apps, s.Files, s.Store.Owned(), a => DispatcherQueue.TryEnqueue(() => { foreach (var r in rows[a.App.Key]) r.Line = a; }), default));
            DispatcherQueue.TryEnqueue(() => { if (Order.SelectedIndex == 1) Filter(); else Total(); });
        }
        finally { _loading = false; }
        if (!_again) return;
        _again = false;
        await Load();
    }

    /// <summary>One after another, so that the list is there at once and the pictures follow.</summary>
    private static async Task ShowIcons(IReadOnlyList<AppRow> rows)
    {
        foreach (var row in rows)
            if (await Task.Run(() => Figures.Picture(row.Line.App.Icon)) is { } path) row.Icon = await Icons.Load(path);
    }

    /// <summary>How many are listed, and how much room they take together.</summary>
    private void Total()
    {
        var shown = List.ItemsSource as List<AppRow> ?? [];
        var bytes = shown.Sum(r => r.Line.Size ?? 0);
        Many.Text = Words.Count(shown.Count, "app", "apps") + (bytes > 0 ? $"  ·  {Words.Size(bytes)}" : "");
    }

    /// <summary>What removed apps left behind, as far as the last scan knows.</summary>
    private void Leftovers()
    {
        var left = Shell.Session.Last?.Lines.Where(l => l.Group == "leftovers").ToList();
        var apps = left?.Select(l => l.Item.AppName ?? l.Item.Title).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        LeftTitle.Text = left is null ? "What did removed apps leave behind?" : apps.Count == 0 ? "The last scan found nothing left by removed apps" : $"{Words.Count(apps.Count, "app you removed", "apps you removed")} left {Words.Size(left.Sum(l => l.Item.Size))} behind";
        LeftAbout.Text = left is null ? "A Smart scan finds out" : apps.Count == 0 ? "Scan again" : string.Join(", ", apps.Take(6)) + (apps.Count > 6 ? " and more" : "") + ". Open the plan";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Left, $"{LeftTitle.Text}. {LeftAbout.Text}");
    }

    private void OnLeft(object sender, RoutedEventArgs e)
    {
        var there = Shell.Session.Last?.Lines.Any(l => l.Group == "leftovers") == true;
        Shell.Window.Go("clean");
        if (!there) Shell.Window.Clean.Scan(ScanKind.Smart, null);
    }

    private void Filter()
    {
        var words = Search.Text.Trim();
        var rows = _all.Where(r => words.Length == 0 || r.Name.Contains(words, StringComparison.CurrentCultureIgnoreCase) || r.About.Contains(words, StringComparison.CurrentCultureIgnoreCase));
        var shown = (Order.SelectedIndex switch { 1 => rows.OrderByDescending(r => r.Line.Size ?? 0), 2 => rows.OrderBy(r => r.Line.LastUsed ?? DateTime.MaxValue), _ => rows }).ToList();
        List.ItemsSource = shown;
        Total();
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => Filter();
    private void OnOrder(object sender, SelectionChangedEventArgs e) { if (List is not null) Filter(); }

    private void Tell(string title, string text, InfoBarSeverity severity = InfoBarSeverity.Informational) => (Message.Title, Message.Message, Message.Severity, Message.IsOpen) = (title, text, severity, true);

    private void OnUninstall(object sender, RoutedEventArgs e) { var app = ((AppRow)((Button)sender).Tag).Line.App; Shell.Run(() => Uninstall(app), Fail); }

    private async Task Uninstall(InstalledApp app)
    {
        var s = Shell.Session;
        var store = app.Source == "Store";
        var question = store ? "Windows removes it for your account, with its settings and data, and closes it if it is open. Unhaunt cannot undo this."
            : "Its own uninstaller starts. If it needs administrator rights, Windows asks you first. Unhaunt cannot undo what it does.";
        if (!await Shell.Ask($"Uninstall {app.Name}?", question, "Uninstall")) return;
        if (store) Tell($"Uninstalling {app.Name}", "This takes a few seconds.");
        // Off the window's thread: a removal takes a while, and Windows' question waits for an answer.
        var (how, what, process) = await Task.Run(() => Uninstaller.Start(app, s.Files, s.Home.Guard, s.Hands));
        switch (how)
        {
            case UninstallStart.Preview: Tell("Preview: nothing was changed", store ? "Windows would remove it for your account." : what is null ? "Its uninstall command cannot be read." : $"It would start {what}"); return;
            case UninstallStart.Declined: Tell($"{app.Name} is still installed", "Windows asked for permission and got no."); return;
            case UninstallStart.Failed: Tell(store ? "Windows did not remove it" : "The uninstaller did not start", what ?? "", InfoBarSeverity.Warning); return;
            case UninstallStart.Started: Tell($"The uninstaller of {app.Name} is running", "The list updates when it has finished."); break;
        }
        // Many uninstallers hand over to a copy of themselves, so the list of apps decides, not the process.
        var gone = await Task.Run(async () =>
        {
            process?.Dispose();
            for (var i = 0; i < 200 && Shell.Window is not null; i++) { await Task.Delay(3000); if (!s.IsInstalled(app)) return true; }
            return false;
        });
        if (!gone) return;
        s.WasRemoved(app);
        if (Shell.Window is null) return; // closed in the meantime
        await Load();
        Tell($"{app.Name} is uninstalled", "A Smart scan now shows what it left behind.", InfoBarSeverity.Success);
    }

    // ---- Track an install ---------------------------------------------------------------------------------------

    private void Watching()
    {
        var t = Shell.Session.Installs.Running;
        Tracking.IsOpen = t is not null;
        Track.IsEnabled = t is null;
        Tracking.Message = t is null ? "" : $"{t.Name}. Unhaunt noted what was there before. Finish the installer, then come back here.";
    }

    private void OnTrack(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        var s = Shell.Session;
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(Shell.Window.AppWindow.Id);
        picker.FileTypeFilter.Add(".exe");
        picker.FileTypeFilter.Add(".msi");
        if (await picker.PickSingleFileAsync() is not { Path: { Length: > 0 } path }) return;
        var (name, signer) = await Task.Run(() => s.Installs.Describe(path));
        var from = signer is null ? "It has no valid signature. Go on only if you trust the place it came from." : $"It is signed by {signer}.";
        var how = s.Home.Guard.AllowsSystem ? "Unhaunt notes what is on this PC, starts the installer, and notes it again when you say it is finished. Later it knows exactly what that installer added."
            : "Preview: Unhaunt starts nothing. It notes what is on this PC now, and you start the installer yourself.";
        if (!await Shell.Ask($"Track the install of {name}?", $"{from}\n\n{how}", s.Home.Guard.AllowsSystem ? "Start the installer" : "Note what is there")) return;
        Track.IsEnabled = false;
        Tell("Noting what is there now", "This takes a few seconds.");
        try { await Task.Run(() => s.Installs.Begin(path)); }
        catch { Watching(); throw; }
        Message.IsOpen = false;
        var (start, why) = s.Installs.Start(path);
        if (start == UninstallStart.Failed) { s.Installs.Stop(); Tell("The installer did not start", why ?? "", InfoBarSeverity.Warning); }
        Watching();
    }, Fail);

    private void OnTrackDone(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        var s = Shell.Session;
        TrackDone.IsEnabled = false;
        TrackedApp? app;
        try { app = await Task.Run(s.Installs.Finish); }
        finally { TrackDone.IsEnabled = true; }
        Watching();
        if (app is null) return;
        if (app.Added.Count == 0) { Tell("Nothing new was found", "The installer added no app folders, registry keys, services, tasks or shortcuts."); return; }
        await Load();
        Tell($"{app.App} is noted", $"It added {app.Sentence()}. After you uninstall it, a Smart scan looks at exactly these places.", InfoBarSeverity.Success);
    }, Fail);

    private void OnTrackStop(object sender, RoutedEventArgs e) { Shell.Session.Installs.Stop(); Watching(); }
}
