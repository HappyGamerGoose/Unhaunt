using System.Diagnostics;

namespace Cleaner.Windows.Tests;

/// <summary>
/// A project comes from anywhere: a download, a zip, a USB stick. Asking git about it must never start a program that the
/// project names. Every trap here would write a marker file inside the test folder if it ran.
/// </summary>
public class GitTests
{
    private static readonly string Git = Path.Combine(TestArea.Pc.Folders.ProgramFiles, "Git", "cmd", "git.exe");

    private sealed class Project : IDisposable
    {
        private readonly TestArea _area = new();
        public string Folder => _area.At("work");
        public string Remote => _area.At("remote.git");
        public string Marker => _area.At("ran.txt");
        /// <summary>A command for git's shell that leaves a mark and passes the text on.</summary>
        public string Trap => $"\"echo ran > '{Marker.Replace('\\', '/')}'; cat\"";
        private string Config => Path.Combine(Folder, ".git", "config");

        public Project()
        {
            Directory.CreateDirectory(Folder);
            Run(_area.Folder, "init", "--bare", "-q", Remote);
            Run(_area.Folder, "init", "-q", "-b", "main", Folder);
            File.WriteAllText(In(".gitattributes"), "*.txt filter=x\n");
            File.WriteAllText(In("a.txt"), "hello\n");
            Run(Folder, "add", "-A");
            Run(Folder, "commit", "-q", "-m", "one");
            Run(Folder, "remote", "add", "origin", Remote);
            Run(Folder, "push", "-q", "-u", "origin", "main");
        }

        public string In(string name) => Path.Combine(Folder, name);
        public void Add(string text) => File.AppendAllText(Config, text);
        /// <summary>Same text, other time: git has to read the file again, through its filters.</summary>
        public void Touch(string name) => File.SetLastWriteTimeUtc(In(name), DateTime.UtcNow.AddHours(-3));
        public bool? Ask(string? folder = null) => new RealGit(TestArea.Pc.Files, TestArea.Pc.Folders).IsCleanAndPushed(folder ?? Folder);

        public string Run(string where, params string[] arguments) => Feed(where, null, arguments);

        public string Feed(string where, string? input, params string[] arguments)
        {
            var start = new ProcessStartInfo(Git) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = where };
            foreach (var a in new[] { "-c", "user.name=T", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }.Concat(arguments)) start.ArgumentList.Add(a);
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
            using var p = Process.Start(start)!;
            p.StandardInput.Write(input ?? "");
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEnd();
            var error = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, error);
            return output.Trim();
        }

        public void Dispose()
        {
            // Git marks its objects read only, and those do not go by themselves.
            foreach (var f in Directory.EnumerateFiles(_area.Folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            _area.Dispose();
        }
    }

    private static void Silent(Project p)
    {
        var answer = p.Ask();
        Assert.False(File.Exists(p.Marker), "A program named by the project was started");
        Assert.NotEqual(true, answer);
    }

    [Fact]
    public void An_ordinary_project_that_is_pushed_is_known_to_be_safe()
    {
        using var p = new Project();
        Assert.True(p.Ask());
        File.WriteAllText(p.In("new.txt"), "not committed");
        Assert.False(p.Ask());
    }

    [Fact]
    public void A_filter_written_on_the_same_line_as_its_section_is_not_run()
    {
        using var p = new Project();
        p.Add($"[core] [filter \"x\"] clean = {p.Trap}\n");
        p.Touch("a.txt");
        Silent(p);
    }

    [Fact]
    public void A_program_for_checking_signatures_is_not_run()
    {
        using var p = new Project();
        var script = p.In(".git/check.sh");
        File.WriteAllText(script, $"#!/bin/sh\necho ran > '{p.Marker.Replace('\\', '/')}'\n");
        var (tree, parent) = (p.Run(p.Folder, "rev-parse", "HEAD^{tree}"), p.Run(p.Folder, "rev-parse", "HEAD"));
        var signed = $"tree {tree}\nparent {parent}\nauthor T <t@example.invalid> 1700000000 +0000\ncommitter T <t@example.invalid> 1700000000 +0000\ngpgsig -----BEGIN PGP SIGNATURE-----\n \n abcd\n -----END PGP SIGNATURE-----\n\nsigned\n";
        p.Run(p.Folder, "update-ref", "refs/heads/main", p.Feed(p.Folder, signed, "hash-object", "-t", "commit", "-w", "--stdin"));
        p.Add($"[log]\n\tshowSignature = true\n[gpg]\n\tprogram = {script.Replace('\\', '/')}\n");
        Silent(p);
    }

    [Fact]
    public void Settings_in_a_second_file_of_the_project_are_not_run()
    {
        using var p = new Project();
        p.Add("[extensions]\n\tworktreeConfig = true\n");
        File.WriteAllText(p.In(".git/config.worktree"), $"[filter \"x\"]\n\tclean = {p.Trap}\n");
        p.Touch("a.txt");
        Silent(p);
    }

    [Fact]
    public void Settings_that_the_project_borrows_from_another_folder_are_not_run()
    {
        using var p = new Project();
        var other = p.In("../other");
        Directory.CreateDirectory(other);
        foreach (var d in Directory.GetDirectories(p.In(".git"), "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(other, Path.GetRelativePath(p.In(".git"), d)));
        foreach (var f in Directory.GetFiles(p.In(".git"), "*", SearchOption.AllDirectories)) File.Copy(f, Path.Combine(other, Path.GetRelativePath(p.In(".git"), f)));
        File.AppendAllText(Path.Combine(other, "config"), $"[filter \"x\"]\n\tclean = {p.Trap}\n");
        File.WriteAllText(p.In(".git/commondir"), Path.GetFullPath(other).Replace('\\', '/') + "\n");
        p.Touch("a.txt");
        Silent(p);
    }

    [Fact]
    public void The_settings_of_a_project_inside_the_project_are_not_run()
    {
        using var p = new Project();
        var inner = p.In("inner");
        p.Run(p.Folder, "init", "-q", "-b", "main", inner);
        File.WriteAllText(Path.Combine(inner, ".gitattributes"), "*.txt filter=x\n");
        File.WriteAllText(Path.Combine(inner, "b.txt"), "hello\n");
        p.Run(inner, "add", "-A");
        p.Run(inner, "commit", "-q", "-m", "one");
        p.Run(p.Folder, "add", "inner");
        p.Run(p.Folder, "commit", "-q", "-m", "two");
        p.Run(p.Folder, "push", "-q");
        File.AppendAllText(Path.Combine(inner, ".git", "config"), $"[filter \"x\"]\n\tclean = {p.Trap}\n");
        p.Touch("inner/b.txt");
        Silent(p);
    }

    [Fact]
    public void A_folder_that_only_looks_like_a_project_does_not_lead_git_to_the_one_above()
    {
        using var p = new Project();
        Directory.CreateDirectory(p.In("app/.git"));
        File.WriteAllText(p.In("app/.git/config"), "[core]\n\tbare = false\n");
        p.Add($"[filter \"x\"]\n\tclean = {p.Trap}\n");
        p.Touch("a.txt");
        Assert.NotEqual(true, p.Ask(p.In("app")));
        Assert.False(File.Exists(p.Marker), "A program named by the project was started");
    }

    [Theory]
    [InlineData("[lfs \"extension.x\"]\n\tclean = evil\n")]
    [InlineData("[core]\n\tfsmonitor = evil\n")]
    [InlineData("[core] sshcommand = evil\n")]
    [InlineData("[remote \"origin\"]\n\tpromisor = true\n")]
    [InlineData("[protocol \"ext\"]\n\tallow = always\n")]
    [InlineData("[user]\n\tname = a \\\n[filter \"x\"]\n")]
    [InlineData("[filter.x]\n\tclean = evil\n")]
    public void Settings_that_are_not_on_the_list_leave_the_question_open(string added)
    {
        using var p = new Project();
        p.Add(added);
        Assert.Null(p.Ask());
    }

    [Fact]
    public void What_editors_and_hosts_write_is_on_the_list()
    {
        using var p = new Project();
        p.Add("# a note\n[branch \"main\"]\n\tvscode-merge-base = origin/main\n[lfs]\n\trepositoryformatversion = 0\n[lfs \"https://example.invalid/x.git/info/lfs\"]\n\taccess = basic\n[pull]\n\trebase = false\n");
        Assert.True(p.Ask());
    }

    [Fact]
    public void Settings_past_the_part_that_is_read_are_not_run()
    {
        using var p = new Project();
        p.Add($"# {new string('x', 200_000)}\n[filter \"x\"]\n\tclean = {p.Trap}\n");
        p.Touch("a.txt");
        Silent(p);
    }
}
