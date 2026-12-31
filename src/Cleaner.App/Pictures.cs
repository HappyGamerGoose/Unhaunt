#if DEBUG
using System.Runtime.InteropServices.WindowsRuntime;
using Cleaner.Agent;
using Cleaner.App.Views;
using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Desk;
using Cleaner.Engine;
using Cleaner.Executor;
using Cleaner.Fakes;
using Cleaner.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace Cleaner.App
{
    /// <summary>
    /// Draws every page of the real window into picture files, filled from a made-up PC. Only in debug builds, only for test
    /// copies, and meant for the desktop nobody sees (tools/pictures.sh). It never cleans anything.
    /// </summary>
    internal static class Pictures
    {
        public static bool Wanted(Home home, string[] args) => home.IsTest && args.Contains("--pictures");

        /// <summary>Pictures for the README: the window as the installed app shows it, without the marks of a test copy.</summary>
        private static bool Shop => Environment.GetCommandLineArgs().Contains("--shop");

        public static Session Session(Home home)
        {
            var pc = Drives.Build(Person.Gamer);
            foreach (var (name, maker, days, size) in new[] { ("Discord", "Discord Inc.", 2, 620), ("Spotify", "Spotify AB", 1, 410), ("OBS Studio", "OBS Project", 40, 560), ("Blender", "Blender Foundation", 210, 1100), ("Audacity", "Audacity Team", 400, 80),
                ("Notepad++ (64-bit x64)", "Notepad++ Team", 12, 20), ("Paint.NET", "dotPDN LLC", 95, 120), ("Epic Games Launcher", "Epic Games, Inc.", 30, 1400), ("HandBrake", "HandBrake Team", 260, 160), ("A program with a very long name that nobody would ever read to its end", "A maker with a long name of its own GmbH & Co. KG", 700, 90) }.Where(a => !Shop || !a.Item1.StartsWith("A program")))
            {
                var app = pc.Install(name, maker, $@"C:\Program Files\{name}", "1.0", "app.exe");
                var picture = name.StartsWith("Disc") ? @"%SystemRoot%\explorer.exe" : name.StartsWith("Spot") ? @"%SystemRoot%\regedit.exe,0" : name.StartsWith("Note") ? @"%SystemRoot%\System32\cmd.exe" : name.StartsWith("Blen") ? @"%SystemRoot%\System32\mmc.exe" : null;
                pc.Apps[pc.Apps.IndexOf(app)] = app with { LastUsedUtc = pc.Now.AddDays(-days), Icon = picture };
                pc.File($@"C:\Program Files\{name}\data.bin", (long)size << 20, days);
            }
            var s = new Session(home, pc.World, new RealHands(home.Guard, (RealFiles)new RealSystem(home.Root).World.Files));
            if (s.Store.Runs().Count == 0) History(s.Store);
            return s;
        }

        private static void History(Store store)
        {
            void Run(string by, params (string Title, string Group, Disposal How, long Size, ActionState State, string? Note)[] what)
            {
                var run = store.StartRun(by);
                foreach (var w in what)
                {
                    var (id, pieces) = store.Intend(new JournalAction { RunId = run, Kind = ItemKind.File, Path = @"C:\Users\gamer\Downloads\" + w.Title, Title = w.Title, Group = w.Group, Reason = Reason.LeftoverOfRemovedApp, Disposal = w.How, Size = w.Size, Files = 1 }, [new Piece(0, @"C:\Users\gamer\Downloads\" + w.Title, null, w.Size, null, ActionState.Intended, null, false)]);
                    store.SetPieces([.. pieces.Select(p => p with { BinPath = w.How == Disposal.Recycle ? @"C:\$Recycle.Bin\x\" + w.Title : null, State = w.State })]);
                    store.SetState(id, w.State, w.Note);
                }
                store.FinishRun(run, what.Where(w => w.How == Disposal.DeleteNow).Sum(w => w.Size), what.Where(w => w.How == Disposal.Recycle && w.State == ActionState.Done).Sum(w => w.Size));
            }
            const long mb = 1 << 20;
            Run("window", ("Browser caches", "caches", Disposal.DeleteNow, 740 * mb, ActionState.Done, null), ("wallpapers (1).zip", "duplicates", Disposal.Recycle, 90 * mb, ActionState.Undone, null));
            Run("autopilot", ("Caches and temp files", "caches", Disposal.DeleteNow, 2100 * mb, ActionState.Done, null), ("vlc-3.0.21-win64.exe", "setup", Disposal.Recycle, 40 * mb, ActionState.Done, null));
            Run("window", ("Caches and temp files", "caches", Disposal.DeleteNow, 3200 * mb, ActionState.Done, null), ("Zoom Rooms Lite", "leftovers", Disposal.Recycle, 300 * mb, ActionState.Done, null), ("ExamGuard", "leftovers", Disposal.Recycle, 90 * mb, ActionState.Done, null),
                ("MiKTeX archive (1).iso", "duplicates", Disposal.Recycle, 700 * mb, ActionState.Done, null), ("slides (1).pptx", "duplicates", Disposal.Recycle, 14 * mb, ActionState.Skipped, "Another program has it open"),
                ("Zoom Rooms Lite", "registry", Disposal.BackUpAndRemove, 0, ActionState.Done, null), ("ExamGuard", "registry", Disposal.BackUpAndRemove, 0, ActionState.Done, null), ("Zoom Rooms Lite.lnk", "entries", Disposal.SaveAndRemove, 0, ActionState.Done, null));
        }

        public static async Task All(MainWindow window, string folder, string wanted)
        {
            var root = (FrameworkElement)window.Content;
            var s = Shell.Session;
            var dark = App.TestLook("--dark");
            var result = await Task.Run(() => s.Scan(ScanKind.Smart));
            foreach (var (size, w, h) in new[] { ("full", 1536, 864), ("normal", 1270, 780), ("small", 500, 560), ("huge", 2400, 1300) })
            {
                if (size != wanted) continue;
                window.AppWindow.ResizeClient(new SizeInt32((int)(w * root.XamlRoot.RasterizationScale), (int)(h * root.XamlRoot.RasterizationScale)));
                async Task Take(string name)
                {
                    await Task.Delay(750);
                    if (Shop) { window.AsInstalled(); window.Clean.AsInstalled(); await Task.Delay(100); }
                    await Draw(root, folder, $"{(dark ? "dark-" : "")}{size}-{name}");
                }

                s.Save(s.Settings with { Address = "", Model = "", CheckUpdates = Shop ? false : null });
                window.Go("clean");
                var clean = window.Clean;
                clean.Look(p => p.ShowStart());
                await Take("1-start");
                clean.Look(p => p.PlayBusy()); // it never ends, so closing the window at the end is also a test
                await Take("2-busy");
                clean.Look(p => p.PlayPlan(result, null));
                await Take("3-plan");
                s.Save(s.Settings with { Address = "http://localhost:1/v1", Model = "made-up-model", CheckUpdates = false });
                s.Store.SaveTest(s.Settings.Address, s.Settings.Model, new Store.ModelTest(s.World.Now(), 60, 0, 0, nameof(Clearance.Full), null));
                clean.Look(p => p.PlayPlan(result, "Checking who owns “BsgLauncherOld”"));
                await Take("4-plan-ai");
                clean.Look(p => p.PlayProof(result));
                await Take("5-proof");
                clean.Look(p => p.PlayResult(result, true));
                await Take("6-preview");
                clean.Look(p => p.PlayResult(result, false));
                await Take("7-result");
                window.Go("apps");
                await Task.Delay(500);
                await Take("8-apps");
                window.Go("history");
                await Take("9-history");
                window.Go("settings");
                await Take("10-settings");
                window.ConnectAi();
                await Take("11-settings-ai");
                clean.Look(p => p.ShowStart("C: lost 18 GB this week, 11 GB of it to Docker"));
                window.Go("clean");
                await Take("12-start-ai");
            }
        }

        /// <summary>Presses the X in the middle of a made-up clean. It must end first. The note stays, and fails the run, if it does not.</summary>
        public static void CloseDuringClean(MainWindow window, string errors)
        {
            window.Clean.Look(p => p.PlayClean(stop =>
            {
                File.WriteAllText(errors, "The window closed before the clean had ended\n");
                PostMessage(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x0010, 0, 0);
                if (!stop.WaitHandle.WaitOne(5000)) File.AppendAllText(errors, "The clean was not asked to stop\n");
                else { Thread.Sleep(700); File.Delete(errors); }
                return new RunReport(0, false, 0, 0, [], true);
            }));
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(nint window, uint message, nint a, nint b);

        private static async Task Draw(FrameworkElement root, string folder, string name)
        {
            var b = new RenderTargetBitmap();
            await b.RenderAsync(root);
            var pixels = (await b.GetPixelsAsync()).ToArray();
            // Mica is drawn by Windows behind the window. Its plain colour stands in for it.
            var back = root.ActualTheme == ElementTheme.Dark ? 0x20 : 0xF3;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var rest = 255 - pixels[i + 3];
                for (var c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, pixels[i + c] + back * rest / 255);
                pixels[i + 3] = 255;
            }
            Directory.CreateDirectory(folder);
            using var picture = new System.Drawing.Bitmap(b.PixelWidth, b.PixelHeight, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var data = picture.LockBits(new(0, 0, b.PixelWidth, b.PixelHeight), System.Drawing.Imaging.ImageLockMode.WriteOnly, picture.PixelFormat);
            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            picture.UnlockBits(data);
            picture.Save(Path.Combine(folder, name + ".png"));
            foreach (var cut in Cut(root)) Console.WriteLine($"{name}: {cut}");
        }

        /// <summary>Controls that stick out of the window, and single-line texts that got no room.</summary>
        private static IEnumerable<string> Cut(FrameworkElement root)
        {
            var todo = new Stack<DependencyObject>([root]);
            while (todo.Count > 0)
            {
                var e = todo.Pop();
                if (e is UIElement { Visibility: Visibility.Collapsed }) continue;
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(e); i++) todo.Push(VisualTreeHelper.GetChild(e, i));
                if (e is not FrameworkElement { ActualWidth: > 0 } f || f is not (Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or TextBlock or TextBox or ToggleSwitch)) continue;
                var at = f.TransformToVisual(root).TransformPoint(new(0, 0));
                var words = f is TextBlock t ? t.Text : f is ContentControl { Content: string c } ? c : f.Name;
                if (at.X < -1 || at.X + f.ActualWidth > root.ActualWidth + 1) yield return $"sticks out: {f.GetType().Name} {words}";
                if (f is TextBlock { IsTextTrimmed: true }) yield return $"shortened: {words}";
            }
        }
    }
}

namespace Cleaner.App
{
    public sealed partial class MainWindow
    {
        internal void AsInstalled() => Bar.Subtitle = "";
    }
}

namespace Cleaner.App.Views
{
    public sealed partial class CleanPage
    {
        internal void Look(Action<CleanPage> show) { Message.IsOpen = false; Updates.Visibility = Shell.Show(S.Settings.CheckUpdates is null); show(this); }
        internal void ShowStart(string grew) { ShowStart(); _start.Grown(grew); }
        internal void PlayBusy() { View.Content = _busy; _busy.Begin("Scanning"); _busy.Say("Checking who owns TslGame", "3.2 GB found so far"); _busy.Find("Skyforge Legends", 6L << 30); _busy.Find("Chrome cache", 420L << 20); _busy.Find("vlc-3.0.21-win64.exe", 40L << 20); }
        internal void AsInstalled() => _plan.AsInstalled();
        internal void PlayPlan(ScanResult r, string? ai) { ShowPlan(r); _plan.Agent(ai); if (ai is not null) _plan.Progress(3, 14); }
        internal void PlayProof(ScanResult r) { PlayPlan(r, null); _plan.Say("The AI went through 86 folders and looked closely at 9. It added 4 things to this plan, 2.3 GB."); _plan.PlayOpen(); }

        internal void PlayClean(Func<CancellationToken, RunReport> clean) => _ = Carry(clean);

        internal void PlayResult(ScanResult r, bool preview)
        {
            var lines = r.Lines.Where(l => l.Ticked).Select((l, n) => preview ? new LineReport(l, ActionState.Intended, null, l.Item.Size, l.Decision.Disposal == Disposal.Recycle, n)
                : n % 5 == 2 ? new LineReport(l, ActionState.Skipped, "Another program has it open", 0, false, n) : new LineReport(l, ActionState.Done, null, l.Item.Size, l.Decision.Disposal == Disposal.Recycle, n)).ToList();
            _result.Load(new RunReport(0, preview, 3_200_000_000, 7_100_000_000, lines, false));
            View.Content = _result;
        }
    }

    public sealed partial class StartView
    {
        internal async void Grown(string text) { await Task.Delay(300); (Grew.Text, Grew.Visibility) = (text, Visibility.Visible); }
    }

    public sealed partial class PlanView
    {
        internal void AsInstalled() { PreviewBar.Visibility = Visibility.Collapsed; ShowHints(); }

        internal async void PlayOpen()
        {
            Panes.Inside = true;
            await Task.Delay(200);
            Proof.PlayOpen();
        }
    }

    public sealed partial class ProofView
    {
        internal void PlayOpen() { if ((List.ContainerFromIndex(0) as ListViewItem)?.ContentTemplateRoot is Expander e) e.IsExpanded = true; }
    }
}
#endif
