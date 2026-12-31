using System.ComponentModel;
using System.Diagnostics;
using Cleaner.Core;

namespace Cleaner.Executor;

public enum UninstallStart { Started, Removed, Declined, Preview, Failed }

/// <summary>
/// Uninstalls an app from Unhaunt's own list. A Store app Windows removes for this account. Any other app has its own
/// uninstaller started, with normal rights and no shell. Any program can write that command, so it never gets this app's
/// rights, and nothing in it is passed to cmd. One that wants administrator rights has to get them from the user:
/// Windows asks, and names the program.
/// </summary>
public static class Uninstaller
{
    private const int WantsRights = 740, SaidNo = 1223;

    public static (string Program, string Arguments)? Parse(string? command, IFiles files)
    {
        var text = Environment.ExpandEnvironmentVariables(command?.Trim() ?? "");
        if (text.Length is 0 or > 8000) return null;
        string program, rest;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end < 0) return null;
            (program, rest) = (text[1..end], text[(end + 1)..].Trim());
        }
        else
        {
            // Unquoted paths may hold spaces: take the shortest beginning that is a file.
            var at = -1;
            string? found = null;
            while ((at = text.IndexOf(' ', at + 1)) >= 0) if (Real(text[..at])) { found = text[..at]; break; }
            found ??= Real(text) ? text : null;
            if (found is null && (text.StartsWith("msiexec", StringComparison.OrdinalIgnoreCase) || text.StartsWith("winget ", StringComparison.OrdinalIgnoreCase))) found = text.Split(' ')[0];
            if (found is null) return null;
            (program, rest) = (found, text[found.Length..].Trim());
        }
        var name = Path.GetFileName(program);
        if (name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("msiexec", StringComparison.OrdinalIgnoreCase))
        {
            // Many entries say /I, which opens "change or repair". /X removes.
            var id = System.Text.RegularExpressions.Regex.Match(rest, @"\{[0-9A-Fa-f-]{36}\}");
            return id.Success ? (Path.Combine(Environment.SystemDirectory, "msiexec.exe"), $"/X{id.Value}") : null;
        }
        // What winget installed as a portable app says "winget uninstall ...", without a path. Windows' own alias is meant.
        if (program.Equals("winget", StringComparison.OrdinalIgnoreCase))
        {
            program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe");
            if (!rest.StartsWith("uninstall ", StringComparison.OrdinalIgnoreCase)) return null;
        }
        return Real(program) && WinPath.Extension(program) is ".exe" or ".com" ? (program, rest) : null;

        bool Real(string p) => WinPath.Normalize(p) is { } n && files.Stat(n) is { IsFolder: false };
    }

    /// <summary>What says why it failed, or in a preview the command that would start. May wait for the user to answer Windows.</summary>
    public static (UninstallStart How, string? What, Process? Process) Start(InstalledApp app, IFiles files, ChangeGuard guard, IHands hands, Func<ProcessStartInfo, Process?>? launch = null)
    {
        var store = app.Source == "Store";
        var parsed = store ? null : Parse(app.UninstallCommand, files);
        if (!guard.AllowsSystem) return (UninstallStart.Preview, parsed is { } p ? $"{p.Program} {p.Arguments}".Trim() : null, null);
        if (store) return hands.RemovePackage(app.Key) is { Done: false } no ? (UninstallStart.Failed, no.Why, null) : (UninstallStart.Removed, null, null);
        if (parsed is not { } run) return (UninstallStart.Failed, "Its uninstall command cannot be read, so nothing was started.", null);
        // Any program of the user can write that command. Run as administrator, it would give them all of this PC.
        if (Environment.IsPrivilegedProcess) return (UninstallStart.Failed, "Unhaunt is running as administrator, so it starts no uninstaller. Open Unhaunt the usual way and try again.", null);

        launch ??= Process.Start;
        var start = new ProcessStartInfo(run.Program, run.Arguments) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(run.Program)! };
        try
        {
            try { return (UninstallStart.Started, run.Program, launch(start)); }
            catch (Win32Exception x) when (x.NativeErrorCode == WantsRights)
            {
                // Only through the shell can Windows ask for the rights.
                start.UseShellExecute = true;
                return (UninstallStart.Started, run.Program, launch(start));
            }
        }
        catch (Win32Exception x) when (x.NativeErrorCode == SaidNo) { return (UninstallStart.Declined, null, null); }
        catch (Win32Exception x) { return (UninstallStart.Failed, x.Message, null); }
    }
}
