using Cleaner.App.Views;
using Cleaner.Core;
using Cleaner.Desk;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace Cleaner.App;

public sealed partial class MainWindow : Window
{
    private readonly Dictionary<string, UserControl> _pages = [];

    public CleanPage Clean => (CleanPage)Get("clean");

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Bar);
        if (Shell.Session.Preview) Bar.Subtitle = "Preview";
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "unhaunt.ico");
        if (File.Exists(icon)) { AppWindow.SetIcon(icon); Bar.IconSource = new ImageIconSource { ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "unhaunt.png"))) }; }

        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = (int)Math.Min(1280 * scale, work.Width * 0.92), h = (int)Math.Min(820 * scale, work.Height * 0.92);
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));
        if (AppWindow.Presenter is OverlappedPresenter p) { p.PreferredMinimumWidth = (int)(500 * scale); p.PreferredMinimumHeight = (int)(560 * scale); }
        Go("clean");
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    public void Go(string tag) => Tabs.SelectedItem = Tabs.MenuItems.Concat(Tabs.FooterMenuItems).OfType<NavigationViewItem>().First(i => (string)i.Tag == tag);

    /// <summary>Settings, with the part about the AI open.</summary>
    public void ConnectAi() { Go("settings"); ((SettingsPage)Get("settings")).OpenAi(); }

    private UserControl Get(string tag)
    {
        if (_pages.TryGetValue(tag, out var page)) return page;
        return _pages[tag] = tag switch { "clean" => new CleanPage(), "apps" => new AppsPage(), "history" => new HistoryPage(), _ => new SettingsPage() };
    }

    private void OnPane(TitleBar sender, object e) => Tabs.IsPaneOpen = !Tabs.IsPaneOpen;
    /// <summary>A small window has no room to give away at its edges.</summary>
    private void OnSize(object sender, SizeChangedEventArgs e) => Page.Margin = e.NewSize.Width < 820 ? new(16, 12, 16, 16) : new(36, 24, 36, 24);

    private void OnTab(NavigationView sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (e.SelectedItem is not NavigationViewItem { Tag: string tag }) return;
        var page = Get(tag);
        Page.Content = page;
        (page as IShown)?.Shown();
    }

    // ---- Drop a file or folder anywhere: "Who put this here?" ----------------------------------------------------

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Link;
        e.DragUIOverride.Caption = "Who put this here?";
    }

    private void OnDrop(object sender, DragEventArgs e) => Shell.Run(async () =>
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        if (items.Count > 0 && items[0].Path is { Length: > 0 } path) await Who(path);
    });

    public async Task Who(string path)
    {
        var origin = await Task.Run(() => Shell.Session.Who(path));
        var folder = Directory.Exists(path);
        var text = new StackPanel { Spacing = 12 };
        text.Children.Add(new TextBlock { Text = origin.Sentence, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        text.Children.Add(new TextBlock { Text = string.Join("\n", origin.Facts), Style = (Style)Application.Current.Resources["Quiet"], IsTextSelectionEnabled = true });
        if (!folder) { await Shell.Tell(WinPath.Name(path), text); return; }
        if (await Shell.Ask(WinPath.Name(path), text, "Scan this folder", "Close")) { Go("clean"); Clean.Scan(ScanKind.Folder, path); }
    }
}

/// <summary>A page that wants to know when it comes into view.</summary>
public interface IShown { void Shown(); }
