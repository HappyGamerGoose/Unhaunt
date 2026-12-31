using Cleaner.Core;
using Cleaner.Desk;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

public sealed partial class StartView : UserControl
{
    public event Action<ScanKind, string?>? Chosen;
    public event Action? ConnectAi;

    public StartView() => InitializeComponent();

    public void Refresh() => Shell.Run(Load);

    private async Task Load()
    {
        Explain();
        var s = Shell.Session;
        var (state, waiting, past) = await Task.Run(() => (s.State(), s.Waiting(), s.Store.SoFar()));
        Free.Text = $"{Words.Size(state.DriveFree)} free";
        Total.Text = $"of {Words.Size(state.DriveSize)} on {s.World.System.Folders.SystemDrive[..2]}";
        Fill(state.DriveSize > 0 ? 1 - (double)state.DriveFree / state.DriveSize : 0);
        Grew.Text = s.Grew ?? "";
        Grew.Visibility = Shell.Show(s.Grew is not null);
        Past.Visibility = Shell.Show(past.Cleans > 0);
        if (past.Cleans == 0) return;
        SoFar.Set(new Fact("Freed for good so far", Words.Size(past.Freed)),
            new Fact("Waiting in the Recycle Bin", waiting.Items > 0 ? Words.Size(waiting.Bytes) : "Nothing", waiting.Items > 0 ? "Empty these from the bin" : null, () => Shell.Run(async () => { if (await HistoryPage.Empty()) Refresh(); })),
            new Fact("Last clean", past.Last is { } last ? Words.Day(last) : "", "See the history", () => Shell.Window.Go("history")));
    }

    /// <summary>The share of the drive that is in use, as a bar and in figures.</summary>
    private void Fill(double used)
    {
        used = Math.Clamp(used, 0, 1);
        Used.Value = used;
        Full.Text = $"{Math.Round(used * 100):N0}% in use";
    }

    private void OnConnect(object sender, RoutedEventArgs e) => ConnectAi?.Invoke();
    private void OnKind(object sender, RoutedEventArgs e)
    {
        // The picked card wears a ring.
        if (FolderRing is null) return;
        (SmartRing.Visibility, QuickRing.Visibility, FolderRing.Visibility) = (Shell.Show(Smart.IsChecked == true), Shell.Show(IsQuick), Shell.Show(PicksFolder));
        Explain();
    }

    private bool PicksFolder => Folder?.IsChecked == true;
    private bool IsQuick => Quick?.IsChecked == true;

    /// <summary>Says before the scan whether the AI will take part in it.</summary>
    private void Explain()
    {
        if (About is null || ConnectButton is null) return;
        var m = Shell.Session.Model;
        About.Text = m.Ready ? $"{Shell.Session.Settings.Model} did not pass its entry test, so this scan uses fixed rules alone" : "No AI is connected, so this scan uses fixed rules alone";
        ConnectButton.Content = m.Ready ? "Open the AI settings" : "Connect an AI";
        // The line keeps its place, so that nothing jumps when another card is picked.
        NoAi.Opacity = !IsQuick && !m.Usable ? 1 : 0;
        ConnectButton.IsEnabled = !IsQuick && !m.Usable;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(About, ConnectButton.IsEnabled ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        ScanButton.Content = PicksFolder ? "Pick a folder" : "Scan my PC";
    }

    private void OnScan(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        if (!PicksFolder) { Chosen?.Invoke(IsQuick ? ScanKind.Quick : ScanKind.Smart, null); return; }
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(Shell.Window.AppWindow.Id);
        if (await picker.PickSingleFolderAsync() is { Path: { Length: > 0 } path }) Chosen?.Invoke(ScanKind.Folder, path);
    });
}
