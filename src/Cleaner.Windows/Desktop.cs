using System.Runtime.InteropServices;

namespace Cleaner.Windows;

public enum Attention
{
    /// <summary>Somebody could read a notification now.</summary>
    Here,
    /// <summary>Locked, or the screen saver runs.</summary>
    Away,
    /// <summary>A game, a full-screen program or a presentation. Also when Windows does not say.</summary>
    Busy,
}

/// <summary>What the person at this PC is doing, as far as autopilot has to know.</summary>
public interface IDesktop
{
    TimeSpan Idle();
    Attention Attention();
}

public sealed partial class RealDesktop : IDesktop
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Time; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInput info);
    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    /// <summary>Zero when Windows does not say, so nothing starts.</summary>
    public TimeSpan Idle()
    {
        var info = new LastInput { Size = 8 };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    public Attention Attention() => SHQueryUserNotificationState(out var state) != 0 ? Windows.Attention.Busy
        : state switch { 5 => Windows.Attention.Here, 1 => Windows.Attention.Away, _ => Windows.Attention.Busy };
}

/// <summary>Notices that something changed in a few folders, so that a sweep of unchanged folders can wait.</summary>
public sealed class FolderWatch : IDisposable
{
    private readonly List<FileSystemWatcher> _all = [];
    private volatile bool _changed = true;

    public FolderWatch(IEnumerable<string> folders)
    {
        foreach (var folder in folders.Where(Directory.Exists))
        {
            FileSystemWatcher? w = null;
            try
            {
                w = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
                w.Created += (_, _) => _changed = true;
                w.Renamed += (_, _) => _changed = true;
                w.Error += (_, _) => _changed = true;
                w.EnableRaisingEvents = true;
                _all.Add(w);
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { w?.Dispose(); Blind = true; }
        }
    }

    /// <summary>One of the folders cannot be watched. Then everything counts as changed.</summary>
    public bool Blind { get; }
    public bool Changed => _changed || Blind;
    public void Seen() => _changed = false;
    public void Dispose() { foreach (var w in _all) w.Dispose(); }
}
