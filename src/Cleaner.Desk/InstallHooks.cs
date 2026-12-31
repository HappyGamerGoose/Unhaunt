using System.Text.RegularExpressions;
using Cleaner.Windows;

namespace Cleaner.Desk;

/// <summary>What Velopack's setup and uninstaller ask the app to do. Quick, silent, without a window.</summary>
public static partial class InstallHooks
{
    /// <summary>
    /// Running Setup again swaps the whole install folder: the old one gets a random name and is deleted at the end.
    /// History and backups are in there, so they are copied across first. If setup fails later, the old folder is whole.
    /// </summary>
    public static void KeepData(string root)
    {
        var data = Path.Combine(root, "data");
        if (Directory.Exists(data) || Path.GetDirectoryName(root) is not { } parent || !Directory.Exists(parent)) return;
        var prefix = Path.GetFileNameWithoutExtension(root);
        var old = Directory.GetDirectories(parent, prefix + ".*")
            .Where(d => RandomName().IsMatch(Path.GetExtension(d)) && File.Exists(Path.Combine(d, "data", "unhaunt.db")) && File.Exists(Path.Combine(d, "current", "Unhaunt.exe")))
            .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "data", "unhaunt.db"))).FirstOrDefault();
        if (old is null) return;
        var from = Path.Combine(old, "data");
        var part = data + ".part";
        try
        {
            Copy(from, part);
            Directory.Move(part, data);
        }
        catch (IOException) { if (!Directory.Exists(data)) Directory.Move(from, data); return; } // no room for a copy: better moved than lost
        // The helper believes only backups that belong to the administrators. A copy belongs to the user, so this folder moves as it is.
        var (admin, mine) = (Path.Combine(from, "backups", "admin"), Path.Combine(data, "backups", "admin"));
        if (!Directory.Exists(admin)) return;
        try { Directory.CreateDirectory(Path.GetDirectoryName(mine)!); Directory.Move(admin, mine); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { if (!Directory.Exists(mine)) Copy(admin, mine); } // still good as .reg files
    }

    /// <summary>The version of this program as people see it: "1.1".</summary>
    public static string Version { get; } = typeof(InstallHooks).Assembly.GetName().Version!.ToString(2);

    /// <summary>Setup writes its own form of the version after it has called the app, so every start looks once more.</summary>
    public static void ShowVersion(ITraces traces, string root)
    {
        try { traces.ShowVersion(root, Version); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    [GeneratedRegex(@"^\.[A-Za-z0-9]{16}$")]
    private static partial Regex RandomName();

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) if (Path.GetFileName(f) != "open.lock") File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(from)) if (Path.GetFileName(d) != "admin") Copy(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>Everything outside the install folder: the API key, the start entry, the right-click item and Velopack's log about this app.</summary>
    public static void TakeTraces(ITraces traces, string localAppData, string? root = null)
    {
        var logs = Path.Combine(localAppData, "velopack");
        foreach (var step in new Action[] { traces.DropKey, () => traces.StartWithWindows(null), traces.DropMenu, () => { if (root is not null) traces.DropIcon(Path.Combine(root, "current", "Unhaunt.exe")); }, () => File.Delete(Path.Combine(logs, $"velopack_{Home.PackId}.log")), () => SharedLog(logs) })
        {
            try { step(); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
    }

    /// <summary>All Velopack setups write into one log. It goes only when no other app ever used it.</summary>
    private static void SharedLog(string logs)
    {
        var shared = Path.Combine(logs, "velopack.log");
        if (Directory.GetFileSystemEntries(logs) is not [var only] || !only.Equals(shared, StringComparison.OrdinalIgnoreCase) || new FileInfo(shared).Length > 5_000_000) return;
        if (File.ReadLines(shared).Any(l => l.Contains("Package ID:", StringComparison.Ordinal) && !l.Contains(Home.PackId, StringComparison.Ordinal))) return;
        File.Delete(shared);
        Directory.Delete(logs);
    }
}
