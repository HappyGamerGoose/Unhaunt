using System.Diagnostics;
using System.Text.RegularExpressions;
using Cleaner.Core;

namespace Cleaner.Windows;

/// <summary>
/// Asks git whether a project is safe elsewhere. A project can come from anywhere, and its own settings can make git start
/// programs in many ways. So git is asked only when every one of those settings is on a short list of harmless ones, when
/// all of them are in one file, and when no other project lies inside. Anything else stays unknown, which deletes less.
/// </summary>
public sealed partial class RealGit(IFiles files, KnownFolders folders) : IGit
{
    private string? _git;
    private bool _looked;

    private string? Git()
    {
        if (_looked) return _git;
        _looked = true;
        string[] usual = [folders.ProgramFiles + @"\Git\cmd\git.exe", folders.ProgramFilesX86 + @"\Git\cmd\git.exe", folders.Local + @"\Programs\Git\cmd\git.exe", folders.Profile + @"\scoop\apps\git\current\cmd\git.exe"];
        return _git = usual.FirstOrDefault(p => files.Exists(p) == Presence.Found);
    }

    public bool? IsCleanAndPushed(string project)
    {
        var own = project + @"\.git";
        if (Git() is not { } git || files.Stat(own) is not { IsFolder: true, IsLink: false }) return null;
        // Each of these brings settings from somewhere that is not looked at here.
        string[] elsewhere = [own + @"\commondir", own + @"\config.worktree", own + @"\modules", project + @"\.gitmodules"];
        if (elsewhere.Any(p => files.Exists(p) != Presence.Missing)) return null;
        if (files.Stat(own + @"\config") is not { IsFolder: false, IsLink: false, Size: <= MostSettings } settings) return null;
        if (files.ReadHead(settings.Path, MostSettings) is not { } config || !OnlyHarmless(System.Text.Encoding.UTF8.GetString(config))) return null;

        // A project inside this one has settings of its own, and status would follow them.
        if (Ask(git, project, "ls-files --stage") is not { } tracked || tracked.Split('\n').Any(l => l.StartsWith("160000 ", StringComparison.Ordinal))) return null;
        if (Ask(git, project, "remote") is not { } remotes) return null;
        if (remotes.Length == 0) return false; // the only copy
        foreach (var question in new[] { "status --porcelain=v1 --untracked-files=all --ignore-submodules=all", "stash list", "log --branches HEAD --not --remotes --oneline -1" })
        {
            if (Ask(git, project, question) is not { } answer) return null;
            if (answer.Length > 0) return false;
        }
        return true;
    }

    private const int MostSettings = 100_000;

    /// <summary>Settings by section. An empty list allows every name in that section.</summary>
    private static readonly Dictionary<string, string[]> Harmless = new(StringComparer.OrdinalIgnoreCase)
    {
        ["core"] = ["repositoryformatversion", "filemode", "bare", "logallrefupdates", "symlinks", "ignorecase", "precomposeunicode", "autocrlf", "eol", "safecrlf", "longpaths",
            "protectntfs", "protecthfs", "fscache", "quotepath", "compression", "loosecompression", "hidedotfiles", "checkstat", "trustctime", "untrackedcache", "preloadindex"],
        ["remote"] = ["url", "pushurl", "fetch", "push", "mirror", "prune", "prunetags", "tagopt", "skipdefaultupdate", "skipfetchall", "gh-resolved"],
        ["branch"] = [], ["user"] = [], ["color"] = [],
        ["push"] = ["default", "autosetupremote", "followtags"], ["pull"] = ["rebase", "ff"], ["init"] = ["defaultbranch"], ["gc"] = ["auto", "autodetach"],
        // Git LFS can be told to run programs of its own, so only what it writes by itself.
        ["lfs"] = ["repositoryformatversion", "access", "locksverify"],
    };

    /// <summary>Reads the settings file line by line, and accepts only the plain form: a section alone, or one name with its value.</summary>
    private static bool OnlyHarmless(string config)
    {
        string[]? names = null;
        var section = "";
        foreach (var raw in config.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.Trim(' ', '\t', '\r');
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line.Contains('\0')) return false;
            if (Header().Match(line) is { Success: true } h)
            {
                section = h.Groups[1].Value;
                if (!Harmless.TryGetValue(section, out names)) return false;
                if (section.Equals("lfs", StringComparison.OrdinalIgnoreCase) && h.Groups[2].Value.StartsWith("extension.", StringComparison.OrdinalIgnoreCase)) return false;
                continue;
            }
            if (names is null || Setting().Match(line) is not { Success: true } s) return false;
            if (names.Length > 0 && !names.Contains(s.Groups[1].Value, StringComparer.OrdinalIgnoreCase)) return false;
            if ((line.Length - line.TrimEnd('\\').Length) % 2 == 1) return false; // the value goes on in the next line
        }
        return true;
    }

    [GeneratedRegex(@"^\[[ \t]*([A-Za-z0-9-]+)(?:[ \t]+""((?:[^""\\]|\\.)*)"")?[ \t]*\]$")]
    private static partial Regex Header();

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9-]*)[ \t]*(?:=.*)?$")]
    private static partial Regex Setting();

    private static string? Ask(string git, string project, string question)
    {
        try
        {
            var start = new ProcessStartInfo(git) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(git)! };
            // The project's folders are named, so git never looks for another one further up.
            string[] always = ["-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "-c", "log.showSignature=false", "-c", "protocol.allow=never", "-c", "submodule.recurse=false",
                "--no-optional-locks", "--no-pager", $"--git-dir={project}\\.git", $"--work-tree={project}", "-C", project];
            foreach (var a in always.Concat(question.Split(' '))) start.ArgumentList.Add(a);
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList()) start.Environment.Remove(name);
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_NO_LAZY_FETCH"] = "1";
            using var p = Process.Start(start)!;
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15_000)) { p.Kill(true); return null; }
            return p.ExitCode == 0 ? output.GetAwaiter().GetResult().Trim() : null;
        }
        catch (Exception x) when (x is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return null; }
    }
}
