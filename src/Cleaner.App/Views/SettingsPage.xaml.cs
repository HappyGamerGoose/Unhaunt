using Cleaner.Agent;
using Cleaner.Core;
using Cleaner.Desk;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App.Views;

public sealed partial class SettingsPage : UserControl, IShown
{
    private bool _loading;

    public static readonly DependencyProperty FieldProperty = DependencyProperty.Register(nameof(Field), typeof(double), typeof(SettingsPage), new(300.0));
    /// <summary>How wide the fields for the AI are: an address needs room, a small window has none.</summary>
    public double Field { get => (double)GetValue(FieldProperty); set => SetValue(FieldProperty, value); }

    public SettingsPage()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Field = Math.Clamp(e.NewSize.Width * 0.4, 260, 480);
    }

    private static Session S => Shell.Session;

    public void Shown()
    {
        _loading = true;
        Address.Text = S.Settings.Address;
        ModelName.Text = S.Settings.Model;
        Key.Password = S.Settings.Address.Length > 0 ? S.Traces.Key(S.Settings.Address) ?? "" : "";
        SendText.IsOn = S.Settings.SendText;
        Auto.IsOn = S.Settings.Autopilot;
        AutoCard.Description = AutoText();
        Updates.IsOn = S.Settings.CheckUpdates == true;
        UpdateCard.Description = $"Version {InstallHooks.Version}";
        UninstallButton.IsEnabled = S.Home.Installed;
        Folders();
        if (TestButton.IsEnabled) ModelState.Text = State();
        UsedCard.Description = S.Store.LastAgent() is { } last ? $"{last.Tokens:N0} in the last run, {Words.Moment(last.When)}" : "None yet";
        _loading = false;
    }

    private void Tell(string title, string text, InfoBarSeverity severity = InfoBarSeverity.Informational) => (Message.Title, Message.Message, Message.Severity, Message.IsOpen) = (title, text, severity, true);

    private void Fail(string why) => Tell("That did not work", why, InfoBarSeverity.Warning);

    public void OpenAi() => ModelPart.IsExpanded = true;

    // ---- Model --------------------------------------------------------------------------------------------------

    private static string State() => !S.Settings.HasModel ? "Not connected" : $"{S.Settings.Model}, " + S.Model.Cleared switch
    {
        Clearance.Full => "may use every tool", Clearance.ExplainOnly => "may only explain", Clearance.Nothing => "did not pass its test", _ => "not tested yet",
    };

    /// <summary>The key on the screen belongs to the server it was saved for. Another server must not get it by accident.</summary>
    private void OnAddress(object sender, RoutedEventArgs e)
    {
        if (Key.Password.Length == 0 || ModelDesk.SameServer(Address.Text, S.Settings.Address) || Key.Password != S.Traces.Key(S.Settings.Address)) return;
        Key.Password = "";
    }

    private void OnTest(object sender, RoutedEventArgs e) => Shell.Run(Test, Fail);

    private async Task Test()
    {
        Message.IsOpen = false;
        if (S.Model.Save(Address.Text, ModelName.Text, Key.Password) is { } bad) { Tell("Not saved", bad, InfoBarSeverity.Warning); return; }
        TestButton.IsEnabled = false;
        ModelState.Text = "Connecting";
        try
        {
            var (clearance, text) = await Task.Run(() => S.Model.Test(n => DispatcherQueue.TryEnqueue(() => ModelState.Text = $"Testing, {n} of 60 samples")));
            Tell(clearance switch { Clearance.Full => "Connected", Clearance.ExplainOnly => "Connected, for explaining only", _ => "This model cannot be used" }, text,
                clearance == Clearance.Full ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (ModelException x) { Tell("No connection", x.Message, InfoBarSeverity.Error); }
        finally
        {
            TestButton.IsEnabled = true;
            // Runs behind the last progress line, which may still be waiting.
            DispatcherQueue.TryEnqueue(() => ModelState.Text = State());
        }
    }

    private void OnSent(object sender, RoutedEventArgs e) => Shell.Run(ShowSent, Fail);

    private static async Task ShowSent()
    {
        var sent = S.Model.LastSent;
        if (sent.Length == 0) { await Shell.Tell("The last request", "Nothing was sent to a model since Unhaunt was opened."); return; }
        var box = new TextBox { Text = sent, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MaxHeight = 420, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), FontSize = 12 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, "The last request, word for word");
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        await Shell.Tell("The last request, word for word", box);
    }

    private void OnSendText(object sender, RoutedEventArgs e) { if (!_loading) S.Save(S.Settings with { SendText = SendText.IsOn }); }

    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        S.Traces.DropKey();
        S.Save(S.Settings with { Address = "", Model = "" });
        Shown();
    }

    // ---- Autopilot ----------------------------------------------------------------------------------------------

    public static void SetAutopilot(bool on) => S.SetAutopilot(on);

    private void OnAuto(object sender, RoutedEventArgs e) { if (_loading) return; SetAutopilot(Auto.IsOn); AutoCard.Description = AutoText(); }

    private const string AutoAbout = "Cleans files that are proven junk while you are away. Never the registry, and always with undo or a rebuild";
    private static string AutoText() => S.Settings.AutopilotNote ?? (S.Settings.Autopilot ? "On. It works when nobody used this PC for ten minutes and it is plugged in. Closing the window leaves it on, with an icon beside the clock" : AutoAbout);

    // ---- Never touch --------------------------------------------------------------------------------------------

    private void Folders()
    {
        NeverPart.Items.Clear();
        foreach (var folder in S.Settings.NeverTouch) Add(folder, () => S.Save(S.Settings with { NeverTouch = [.. S.Settings.NeverTouch.Where(f => f != folder)] }));
        foreach (var (place, words) in S.Store.Keeps()) Add(WinPath.Normalize(place) is null && words.StartsWith("Keep ", StringComparison.Ordinal) ? words[5..] : place, () => S.Store.Unkeep(place));

        void Add(string text, Action remove)
        {
            var b = new Button { Content = "Remove" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, $"Remove {text} from this list");
            b.Click += (_, _) => { remove(); Folders(); };
            NeverPart.Items.Add(new SettingsCard { Header = text, Content = b });
        }
    }

    private void OnAddFolder(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(Shell.Window.AppWindow.Id);
        if (await picker.PickSingleFolderAsync() is not { Path: { Length: > 0 } path } || WinPath.Normalize(path) is not { } folder || S.Settings.NeverTouch.Contains(folder, StringComparer.OrdinalIgnoreCase)) return;
        S.Save(S.Settings with { NeverTouch = [.. S.Settings.NeverTouch, folder] });
        Folders();
        NeverPart.IsExpanded = true;
    }, Fail);

    // ---- Updates and uninstall ----------------------------------------------------------------------------------

    private void OnUpdates(object sender, RoutedEventArgs e) { if (!_loading) S.Save(S.Settings with { CheckUpdates = Updates.IsOn }); }

    private void OnCheck(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        CheckButton.IsEnabled = false;
        var (title, text) = await App.CheckForUpdates();
        Tell(title, text);
        CheckButton.IsEnabled = true;
    }, Fail);

    private void OnUninstall(object sender, RoutedEventArgs e) => Shell.Run(async () =>
    {
        if (S.Working) { Tell("Unhaunt is still at work", "Let the scan or the clean end first, or stop it.", InfoBarSeverity.Warning); return; }
        var there = S.BackupFiles.Count > 0;
        var save = new CheckBox { Content = "Save the registry backups to Documents first", IsChecked = true, Visibility = Shell.Show(there) };
        var text = new StackPanel { Spacing = 12, Children = { new TextBlock { Text = "This removes the app, its settings, history and backups. Undo goes with them. Files in the Recycle Bin stay there.", TextWrapping = TextWrapping.Wrap }, save } };
        if (!await Shell.Ask("Uninstall Unhaunt?", text, "Uninstall")) return;
        if (there && save.IsChecked == true) S.SaveBackups(S.World.System.Folders.Documents);
        App.UninstallSelf();
    }, why => Tell("Unhaunt was not uninstalled", why, InfoBarSeverity.Warning));
}
