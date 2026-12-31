using System.Runtime.InteropServices;
using Cleaner.Desk;
using Cleaner.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;

namespace Cleaner.App;

public static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack must run before anything else, because the installer starts the app with its own arguments.
        var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!;
        VelopackApp.Build()
            // Only what Updates has looked at is installed, and only when the app closes itself.
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => { InstallHooks.KeepData(root); InstallHooks.ShowVersion(new RealTraces(), root); })
            .OnBeforeUninstallFastCallback(_ =>
            {
                InstallHooks.TakeTraces(new RealTraces(), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), root);
                Environment.Exit(0); // or Velopack would write one more line into the log that was just deleted
            }).Run();

        var tray = args.Contains("--tray");
        Home home;
        try { home = Home.Find(AppContext.BaseDirectory, args, Path.GetTempPath()); }
        catch (ArgumentException x) { MessageBox(0, x.Message, "Unhaunt", 0x30); return 2; }
        var bell = @"Local\Unhaunt " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(home.Data.ToUpperInvariant())))[..16];
#if DEBUG
        if (Pictures.Wanted(home, args)) Shell.Session = Pictures.Session(home);
#endif
        // Another copy that is open shows its window. One that is just ending has no bell any more, so this one waits for it.
        for (var tries = 0; Shell.Session is null; tries++)
        {
            try { Shell.Session = new Session(home); }
            catch (AlreadyOpenException) { if (tray || ShowOther(bell) || tries == 100) return 0; Thread.Sleep(250); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException or System.Text.Json.JsonException)
            {
                if (!tray) MessageBox(0, $"Unhaunt cannot open its notes in {home.Data}, so it did not start.\n\n{x.Message}", "Unhaunt", 0x30);
                return 3;
            }
        }
        if (home is { Installed: true, IsTest: false }) InstallHooks.ShowVersion(Shell.Session.Traces, home.Root);
        if (tray && !Shell.Session.Settings.Autopilot)
        {
            Shell.Session.SetAutopilot(false, Shell.Session.Settings.AutopilotNote); // takes back a start entry that should not be there
            Shell.Session.Dispose();
            return 0;
        }
        App.InTray = tray;
        App.Bell = new EventWaitHandle(false, EventResetMode.AutoReset, bell);

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        return 0;
    }

    /// <summary>Asks the program that is already running to show its window.</summary>
    private static bool ShowOther(string bell)
    {
        if (!EventWaitHandle.TryOpenExisting(bell, out var there)) return false;
        AllowSetForegroundWindow(-1);
        there.Set();
        there.Dispose();
        return true;
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string title, uint kind);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int process);
}
