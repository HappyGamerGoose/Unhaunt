using Cleaner.Core;
using Cleaner.Desk;
using Cleaner.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;
using Velopack.Sources;

namespace Cleaner.App;

public partial class App : Application
{
    /// <summary>The only address besides the user's model, and only after a yes.</summary>
    private const string Releases = "https://github.com/HappyGamerGoose/Unhaunt";

    /// <summary>Started by Windows: autopilot and its icon, no window.</summary>
    public static bool InTray { get; set; }
    /// <summary>A second start of the program rings here instead of opening twice.</summary>
    public static EventWaitHandle? Bell { get; set; }

    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private Tray? _tray;
    private Autopilot? _autopilot;
    private bool _quitting;
    private static (UpdateManager Manager, VelopackAsset Release)? _update;

    public App()
    {
        InitializeComponent();
        if (TestLook("--dark")) RequestedTheme = ApplicationTheme.Dark;
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        // The last net. One broken picture or row must not take a plan or a clean with it. If it goes on and on, the window is beyond help.
        UnhandledException += (_, e) =>
        {
            Shell.Note(e.Exception);
            _broken = [.. _broken.Where(t => DateTime.UtcNow - t < TimeSpan.FromSeconds(10)), DateTime.UtcNow];
            e.Handled = _broken.Length < 5;
        };
    }

    private DateTime[] _broken = [];

    /// <summary>Ways to look at the window that only a copy with test data knows.</summary>
    public static bool TestLook(string argument) => Shell.Session.Home.IsTest && Environment.GetCommandLineArgs().Contains(argument);

    private static new App Current => (App)Application.Current;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Shell.Session.AutopilotChanged += () => _ui.TryEnqueue(Follow);
        if (Bell is { } bell) _ringing = ThreadPool.RegisterWaitForSingleObject(bell, (_, _) => _ui.TryEnqueue(Open), null, Timeout.Infinite, executeOnlyOnce: false);
        Follow();
        if (!InTray) Open();
        else { _ = Task.Run(async () => { await Task.Delay(5000); if (Shell.Window is null) { Session.GiveBack(); Trim(); } }); CheckOnceADay(); }
#if DEBUG
        if (TestLook("--pictures")) _ = Draw();
        async Task Draw()
        {
            var errors = Path.Combine(Shell.Session.Home.Data, "error.txt");
            UnhandledException += (_, e) => File.AppendAllText(errors, $"{e.Message}\n{e.Exception}\n");
            var arguments = Environment.GetCommandLineArgs().SkipWhile(a => a != "--pictures").ToList();
            try { await Task.Delay(1500); await Pictures.All(Shell.Window, arguments[1], arguments[2]); }
            catch (Exception x) { File.AppendAllText(errors, x.ToString()); Quit(); return; }
            Pictures.CloseDuringClean(Shell.Window, errors);
        }
#endif
    }

    // ---- Window, icon, autopilot --------------------------------------------------------------------------------

    /// <summary>Opens the window, or brings it to the front.</summary>
    private void Open()
    {
        if (_quitting) return;
        if (Shell.Window is null)
        {
            Shell.Window = new MainWindow();
            Shell.Window.AppWindow.Closing += (w, e) =>
            {
                // Work that is under way goes on behind the icon. An idle window is closed for good and gives its memory back.
                if (_quitting) return;
                if (Shell.Session.Settings.Autopilot && Shell.Session.Working) { e.Cancel = true; w.Hide(); }
                else if (Shell.Window.Clean.EndCleanFirst(() => Shell.Window?.Close())) e.Cancel = true;
                else if (!Shell.Changing.IsCompleted) { e.Cancel = true; _ = Shell.Changing.ContinueWith(_ => _ui.TryEnqueue(() => Shell.Window?.Close()), TaskScheduler.Default); }
            };
            Shell.Window.Closed += (_, _) =>
            {
                Shell.Window = null!;
                if (_quitting || !Shell.Session.Settings.Autopilot || _update is not null) Quit();
                else _ = Task.Run(async () => { await Task.Delay(2000); if (!Shell.Session.Working && Shell.Window is null) { Shell.Session.Forget(); Trim(); } });
            };
        }
        Shell.Window.AppWindow.Show();
        if (Shell.Window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } small) small.Restore();
        Shell.Window.Activate();
        CheckOnceADay();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(Shell.Window));
    }

    /// <summary>Beside the clock the app only waits. What it does not touch while waiting need not stay in memory.</summary>
    private static void Trim() => EmptyWorkingSet(-1);

    /// <summary>The icon and the loop are there exactly as long as the switch is on.</summary>
    private void Follow()
    {
        if (_quitting) return;
        if (!Shell.Session.Settings.Autopilot)
        {
            Rest();
            if (Shell.Window is null && InTray) Quit();
            return;
        }
        if (_autopilot is not null) return;
        var f = Shell.Session.World.System.Folders;
        _autopilot = new Autopilot(Shell.Session, new RealDesktop(), n => _ui.TryEnqueue(() => _tray?.Show(n)), new FolderWatch([f.Downloads, f.Desktop, f.Temp]));
        _autopilot.Start();
        Shell.Run(PutIcon, _ => { });
    }

    /// <summary>Right after somebody signs in, the taskbar may not be there yet, and Windows refuses the icon. Autopilot works without it.</summary>
    private async Task PutIcon()
    {
        for (var tries = 0; tries < 40 && _autopilot is not null && _tray is null && !_quitting; tries++)
        {
            try { _tray = new Tray(Open, Pressed, () => Shell.Session.SetAutopilot(false), Quit); return; }
            catch (Exception x) when (x is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException) { if (tries == 0) Shell.Note(x); }
            await Task.Delay(15_000);
        }
    }

    private void Rest()
    {
        // Its loop may be the one that asked for this, so the window does not wait for it.
        var (autopilot, tray) = (_autopilot, _tray);
        (_autopilot, _tray) = (null, null);
        tray?.Dispose();
        _resting = Task.Run(() => autopilot?.Dispose());
    }

    private Task _resting = Task.CompletedTask;
    private RegisteredWaitHandle? _ringing;

    /// <summary>A click on a notification opens what it talked about.</summary>
    private void Pressed(Notice n)
    {
        Open();
        if (n.Kind == NoticeKind.Cleaned) { Shell.Window.Go("history"); return; }
        if (n.Kind == NoticeKind.DriveFailing) return;
        Shell.Window.Go("clean");
        Shell.Window.Clean.Scan(ScanKind.Smart, null);
    }

    private void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        // From here on nobody answers the bell. A new start waits for the end of this one instead.
        _ringing?.Unregister(null);
        Bell?.Dispose();
        Rest();
        Shell.Window?.Close();
        _resting.Wait(TimeSpan.FromSeconds(20));
        Shell.Session.Dispose();
        if (_update is var (m, release)) m.WaitExitThenApplyUpdates(release, silent: true, restart: Shell.Session.Settings.Autopilot, restartArgs: ["--tray"]);
        // Everything is saved. Exit() would let the window's timers and waiting work run on for a moment, and they would touch a window that is gone.
        Environment.Exit(0);
    }

    // ---- Updates ------------------------------------------------------------------------------------------------

    public static async Task<(string Title, string Text)> CheckForUpdates()
    {
        try
        {
            var m = Updates.Manager(new GithubSource(Releases, null, false));
            if (!m.IsInstalled) return ("This copy was not installed", "Only an installed Unhaunt can update itself.");
            var (answer, release) = await Updates.Fetch(m, Velopack.Locators.VelopackLocator.Current.PackagesDir!, Engine.SignedPack.PublicKey());
            if (answer == UpdateAnswer.UpToDate) return ("Unhaunt is up to date", "");
            if (release is null) return ("An update was not accepted", "What the download page offers is not signed by Unhaunt’s maker, so it was not installed.");
            _update = (m, release);
            return ($"Version {release.Version.Major}.{release.Version.Minor} is ready", "It is installed when you close Unhaunt.");
        }
        catch (Exception x) { return ("The update check did not get an answer", x.Message); }
    }

    /// <summary>Only after a yes to the one question of the first start.</summary>
    private static void CheckOnceADay() => Shell.Run(async () =>
    {
        var s = Shell.Session;
        if (s.Settings.CheckUpdates != true || !s.Home.Installed || s.Home.IsTest || s.World.Now() - s.Store.Get<DateTime>("update check") < TimeSpan.FromHours(20)) return;
        s.Store.Set("update check", s.World.Now());
        await CheckForUpdates();
    }, _ => { });

    /// <summary>Velopack's own uninstaller deletes the whole install folder. The app must be closed for that.</summary>
    public static void UninstallSelf()
    {
        var home = Shell.Session.Home;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(home.Root, "Update.exe"), "--uninstall") { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() })?.Dispose();
        _update = null;
        Current.Quit();
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool EmptyWorkingSet(nint process);
    [System.Runtime.InteropServices.LibraryImport("user32.dll")] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}
