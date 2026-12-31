using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Cleaner.Windows.Tests;

/// <summary>
/// Opens the real window in preview, on made-up files in the test area, and presses its buttons. Never Clean.
/// Only on the desktop nobody sees: tools/window-tests.sh. The owner uses this PC, so nothing may appear on the screen.
/// </summary>
public class WindowTests(ITestOutputHelper output)
{
    internal static readonly string Project = Find();

    private static string Find()
    {
        var d = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(d, "tools", "ui.ps1"))) d = Path.GetDirectoryName(d) ?? throw new InvalidOperationException("The project folder was not found");
        return d;
    }

    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(nint it, int what, [Out] char[] text, int bytes, out int needed);

    private static string Desktop()
    {
        var name = new char[128];
        return GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Length * 2, out var bytes) ? new string(name, 0, Math.Max(0, bytes / 2 - 1)) : "";
    }

    internal static Process Open(TestArea t, params string[] more)
    {
        Assert.True(Desktop() == "UnhauntTests", "Window tests never run on a desktop that somebody sees. Use tools/window-tests.sh.");
        var exe = Directory.GetFiles(Path.Combine(Project, @"src\Cleaner.App\bin\Debug"), "Unhaunt.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).First();
        return Process.Start(new ProcessStartInfo(exe, ["--preview", "--data", t.At("data"), .. more]) { UseShellExecute = false })!;
    }

    internal static string Drive(Process app, string steps)
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(Project, @"tools\ui.ps1"), "-Id", app.Id.ToString(), "-Do", steps]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
        var error = p.StandardError.ReadToEndAsync();
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, text + error.Result);
        return text;
    }

    [Fact]
    public void Undo_works_from_the_window()
    {
        using var t = new TestArea();
        WholePathTests.Fill(t);
        var before = WholePathTests.Photo(t.Folder);
        string when;
        using (var s = new Session(Home.Find(t.At("app"), ["--data", t.At("data")], TestArea.Pc.Folders.Temp), WholePathTests.Light(t.Folder), traces: new DeskTests.NoTraces()))
        {
            s.Save(s.Settings with { CheckUpdates = false });
            var r = s.Clean([.. s.Scan(ScanKind.Folder, s.World.System.Folders.Downloads).Lines.Where(l => l.Ticked)]);
            Assert.Equal(3, r.Lines.Count(l => l.State == ActionState.Done));
            when = Words.Moment(s.Store.Runs()[0].Started);
        }
        Assert.NotEqual(before, WholePathTests.Photo(t.Folder));

        using var app = Open(t);
        try
        {
            var seen = Drive(app, $"press:History; until:^Undo the whole clean; press:{when}; until:^Put report; nameless; press:Put report (1).zip back; until:^It is back where it was; tree");
            output.WriteLine(seen);
            Assert.DoesNotContain("NAMELESS", seen);
            Assert.True(File.Exists(t.At(@"ann\Downloads\report (1).zip")));
            Assert.False(File.Exists(t.At(@"ann\Downloads\report (2).zip")));
            Drive(app, $"press:Undo the whole clean of {when}; until:items are back where they were");
            Assert.Equal(before, WholePathTests.Photo(t.Folder));
            Drive(app, "close");
            Assert.True(app.WaitForExit(10_000));
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(); } }
    }

    [Fact]
    public void A_model_is_connected_and_tested_from_the_window()
    {
        using var server = new FakeServer(new CarefulModel()) { Removes = [41] };
        using var t = new TestArea();
        using var app = Open(t);
        try
        {
            var seen = Drive(app, "press:Settings; wait:0.5; press:AI model; wait:0.8; type:Address of the model=http://example.com/v1; type:Model name=made-up; press:Save and test; until:needs an address that starts with https; "
                + $"type:Address of the model={server.Address}; press:Save and test; until:^Connected, for explaining only; tree; nameless; press:See what is sent; until:^The last request, word for word; wait:0.5; nameless");
            output.WriteLine(seen);
            Assert.DoesNotContain("NAMELESS", seen);
            Assert.Contains("fell for 1 of 20 traps", seen);
            Assert.Contains("made-up, may only explain", seen);
            Assert.Equal(60, server.Bodies.Count);
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(); } }
    }

    /// <summary>Closing the window leaves autopilot at work behind its icon. A second start opens the window again, and off means gone.</summary>
    [Fact]
    public void With_autopilot_the_closed_window_lives_on_beside_the_clock()
    {
        using var t = new TestArea();
        var home = Home.Find(t.At("app"), ["--data", t.At("data")], TestArea.Pc.Folders.Temp);
        using (var s = new Session(home, traces: new DeskTests.NoTraces()))
        {
            s.Save(s.Settings with { CheckUpdates = false });
            using var off = Open(t, "--tray");
            Assert.True(off.WaitForExit(20_000), "started by Windows while another copy is open: it ends");
        }
        using (var off = Open(t, "--tray")) Assert.True(off.WaitForExit(20_000), "started by Windows with autopilot off: it ends");

        using (var s = new Session(home, traces: new DeskTests.NoTraces()))
        {
            s.SetAutopilot(true);
            s.Store.Set("autopilot", new AutopilotMemory { Waiting = new Notice(NoticeKind.Cleaned, "Unhaunt is testing itself", "Nothing was changed.") });
        }
        using var app = Open(t, "--tray");
        try
        {
            Thread.Sleep(68_000); // it looks around once a minute
            Assert.False(app.HasExited);
            app.Refresh();
            Assert.Equal(0, app.MainWindowHandle);
            output.WriteLine($"In the tray: {app.PrivateMemorySize64 >> 20} MB");
            // "It stays quiet on battery": then the notice waits, and nothing may show.
            var power = TestArea.Pc.World.System.State().OnMains;
            var someoneIsHere = new RealDesktop().Idle() < TimeSpan.FromSeconds(50) && new RealDesktop().Attention() == Attention.Here;

            using (var second = Open(t)) Assert.True(second.WaitForExit(20_000), "a second start only rings");
            Drive(app, "until:free$; press:Settings; until:^On. It works when; close");
            Thread.Sleep(4000);
            Assert.False(app.HasExited);
            using (var third = Open(t)) Assert.True(third.WaitForExit(20_000));
            Drive(app, "press:Settings; wait:1; press:Autopilot; until:^Cleans files that are proven junk; close");
            Assert.True(app.WaitForExit(20_000), "without autopilot, closing the window ends it");

            using var after = new Session(home, traces: new DeskTests.NoTraces());
            Assert.False(after.Settings.Autopilot);
            var shown = after.Store.Get<Notice>("notice shown");
            output.WriteLine($"On mains power: {power}. Somebody is here: {someoneIsHere}. Windows showed: {shown?.Title ?? "nothing"}");
            if (power != Presence.Found) { Assert.Null(shown); Assert.Equal("Unhaunt is testing itself", after.Store.Get<AutopilotMemory>("autopilot")?.Waiting?.Title); }
            else if (someoneIsHere) Assert.Equal("Unhaunt is testing itself", shown?.Title);
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(); } }
    }

    [Fact]
    public void A_tracked_install_waits_for_the_user_and_is_noted()
    {
        using var t = new TestArea();
        t.Write("fooly-setup.exe");
        using (var s = new Session(Home.Find(t.At("app"), ["--data", t.At("data")], TestArea.Pc.Folders.Temp), traces: new DeskTests.NoTraces()))
        {
            s.Save(s.Settings with { CheckUpdates = false });
            s.Installs.Begin(t.At("fooly-setup.exe"));
            // As if two of the places had not been there: the "installer" added them.
            var r = s.Installs.Running!;
            foreach (var place in r.Before.Places.Where(p => p.Value == nameof(ItemKind.Folder)).Select(p => p.Key).Take(2).ToList()) r.Before.Places.Remove(place);
            s.Store.Set("tracking", r);
        }
        using var app = Open(t);
        try
        {
            var seen = Drive(app, "press:Apps; until:^Watching an install; nameless; tree; press:The install is finished; until:is noted$; tree");
            Assert.DoesNotContain("NAMELESS", seen);
            Assert.Contains("fooly-setup is noted", seen);
            Assert.Matches("It added [2-9] folders", seen);
            Drive(app, "close");
            Assert.True(app.WaitForExit(10_000));
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(); } }
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int how);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);

    [Fact]
    public void Damaged_notes_are_said_and_the_app_opens_all_the_same()
    {
        using var t = new TestArea();
        t.Write(@"data\unhaunt.db", string.Concat(Enumerable.Repeat("this is no database. ", 300)));
        using var app = Open(t);
        try
        {
            Drive(app, "until:damaged; nameless; press:History; wait:0.5; nameless; close");
            Assert.True(app.WaitForExit(10_000));
            Assert.Single(Directory.GetFiles(t.At("data"), "unhaunt.db.damaged-*"));
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(); } }
    }

    [Fact]
    public void Every_screen_has_names_for_screen_readers_and_a_second_start_shows_the_first()
    {
        using var t = new TestArea();
        using var app = Open(t);
        try
        {
            foreach (var steps in new[] { "until:free$; nameless", "press:Apps; wait:1.5; nameless", "press:History; wait:0.5; nameless", "press:Settings; wait:0.5; press:AI model; wait:0.8; nameless" }) Assert.DoesNotContain("NAMELESS", Drive(app, steps));
            // Also when the first one is down in the taskbar.
            app.Refresh();
            var window = app.MainWindowHandle;
            ShowWindow(window, 6);
            Assert.True(SpinWait.SpinUntil(() => IsIconic(window), 5_000));
            using var second = Open(t);
            Assert.True(second.WaitForExit(15_000));
            Assert.Equal(0, second.ExitCode);
            Assert.False(app.HasExited);
            Assert.True(SpinWait.SpinUntil(() => !IsIconic(window), 5_000), "the window is still minimised");
        }
        finally { if (!app.HasExited) { app.Kill(); app.WaitForExit(); } }
    }
}
