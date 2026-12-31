using System.Runtime.InteropServices;
using Cleaner.Desk;
using H.NotifyIcon.Core;

namespace Cleaner.App;

/// <summary>The icon beside the clock. It is there whenever autopilot is on, and its notifications are the app's only ones.</summary>
internal sealed partial class Tray : IDisposable
{
    private readonly TrayIconWithContextMenu _icon;
    private readonly System.Drawing.Icon _image;
    private Notice? _last;

    public Tray(Action open, Action<Notice> pressed, Action off, Action quit)
    {
        var size = GetSystemMetrics(49);
        _image = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "unhaunt.ico"), size, size);
        _icon = new TrayIconWithContextMenu(TrayIcon.CreateUniqueGuidForProcessPath("Unhaunt"))
        {
            Icon = _image.Handle,
            ToolTip = "Unhaunt, autopilot is on" + (Shell.Session.Preview ? " (preview)" : ""),
            ContextMenu = new PopupMenu
            {
                Items =
                {
                    new PopupMenuItem("Open Unhaunt", (_, _) => open()),
                    new PopupMenuSeparator(),
                    new PopupMenuItem("Switch autopilot off", (_, _) => off()),
                    new PopupMenuItem("Quit", (_, _) => quit()),
                },
            },
        };
        _icon.MessageWindow.MouseEventReceived += (_, e) =>
        {
            if (e.MouseEvent is MouseEvent.IconLeftMouseUp) open();
            else if (e.MouseEvent is MouseEvent.BalloonToolTipClicked && _last is { } n) pressed(n);
        };
        _icon.MessageWindow.KeyboardEventReceived += (_, e) => { if (e.KeyboardEvent is not KeyboardEvent.ContextMenu) open(); };
        _icon.MessageWindow.BalloonToolTipChanged += (_, e) => { if (e.IsVisible && _last is { } n) Shell.Session.Store.Set("notice shown", n); };
        // Explorer starts anew now and then, and forgets all icons.
        _icon.MessageWindow.TaskbarCreated += (_, _) => { try { _icon.TryRemove(); _icon.Create(); } catch (InvalidOperationException) { } };
        try { _icon.Create(); }
        catch { Dispose(); throw; }
    }

    public void Show(Notice n)
    {
        _last = n;
        var kind = n.Kind switch { NoticeKind.DriveFailing => NotificationIcon.Error, NoticeKind.DriveFull => NotificationIcon.Warning, _ => NotificationIcon.Info };
        // Windows cuts the title at 63 characters and the text at 255.
        _icon.ShowNotification(Cut(n.Title, 63), Cut(n.Text, 255), kind, sound: false);
    }

    private static string Cut(string s, int most) => s.Length <= most ? s : s[..(most - 1)] + "…";

    public void Dispose() { _icon.Dispose(); _image.Dispose(); }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);
}
