using Cleaner.Desk;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cleaner.App;

/// <summary>What every page needs: the session, the window, and one way to ask the user something.</summary>
public static class Shell
{
    public static Session Session { get; set; } = null!;
    public static MainWindow Window { get; set; } = null!;

    public static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Runs what a click or a page started. Whatever goes wrong on the way ends in one sentence on the screen, never in a
    /// window that is suddenly gone.
    /// </summary>
    public static async void Run(Func<Task> work, Action<string>? tell = null)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception x)
        {
            Note(x);
            if (Window is null) return; // it was closed in the meantime, and nobody waits for this any more
            try { if (tell is null) Window.Clean.Tell("That did not work", x.Message, InfoBarSeverity.Warning); else tell(x.Message); }
            catch (Exception y) { Note(y); }
        }
    }

    /// <summary>What went wrong, in full, in a small file beside the database. It stays on this PC.</summary>
    public static void Note(Exception x)
    {
        try
        {
            var file = new FileInfo(Path.Combine(Session.Home.Data, "error.txt"));
            if (file is { Exists: true, Length: > 200_000 }) file.Delete();
            File.AppendAllText(file.FullName, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {InstallHooks.Version}  {x}\n\n");
        }
        catch (Exception y) when (y is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The undo or emptying that is under way. A closing window waits for it.</summary>
    public static Task Changing { get; private set; } = Task.CompletedTask;

    /// <summary>For everything besides a clean that changes this PC: autopilot and a closing window wait until it is done.</summary>
    public static async Task<T> Change<T>(Func<Session, T> work)
    {
        var s = Session;
        var task = Task.Run(() => { using var _ = s.Work(); return work(s); });
        Changing = task;
        return await task;
    }

    private static bool _asking;

    /// <summary>Windows allows one dialog at a time. While one is open, a second question counts as not answered.</summary>
    private static async Task<bool> Show(ContentDialog d)
    {
        if (_asking || Window is null) return false;
        _asking = true;
        try { d.XamlRoot = Window.Content.XamlRoot; return await d.ShowAsync() == ContentDialogResult.Primary; }
        finally { _asking = false; }
    }

    public static Task<bool> Ask(string title, object content, string yes, string no = "Cancel") =>
        Show(new ContentDialog { Title = title, Content = Wrap(content), PrimaryButtonText = yes, CloseButtonText = no, DefaultButton = ContentDialogButton.Close });

    public static Task Tell(string title, object content) =>
        Show(new ContentDialog { Title = title, Content = Wrap(content), CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close });

    private static object Wrap(object content) => content is string s ? new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } : content;

    /// <summary>Opens the folder that holds this, with the item selected. A folder is shown in its parent, never started.</summary>
    public static void ShowInExplorer(string path)
    {
        if (Core.WinPath.Normalize(path) is not { } p) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{p}\"") { UseShellExecute = false })?.Dispose();
    }
}
