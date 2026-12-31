using System.Runtime.InteropServices;

namespace Cleaner.Windows.Tests;

/// <summary>A folder and a key of its own inside the only two places tests may change. Both are gone afterwards.</summary>
public sealed class TestArea : IDisposable
{
    public static readonly RealSystem Pc = new();
    public static readonly ChangeGuard Guard = ChangeGuard.Preview(Pc.Folders.Temp);

    private readonly string _name = Guid.NewGuid().ToString("N")[..10];
    public string Folder { get; }
    public string Key { get; }
    public RealHands Hands { get; } = new(Guard, Pc.Files);
    public RealFiles Files => Pc.Files;

    public TestArea()
    {
        Assert.False(Guard.RealCleaning);
        Folder = Path.Combine(Guard.TestFolder, _name);
        Key = ChangeGuard.TestKey + "\\" + _name;
        Directory.CreateDirectory(Folder);
    }

    public string At(string below) => Path.Combine(Folder, below);

    public string Write(string below, string text = "hello", double ageDays = 60)
    {
        var p = At(below);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        Age(p, ageDays);
        return p;
    }

    public static void Age(string path, double days)
    {
        var t = DateTime.UtcNow.AddDays(-days);
        if (Directory.Exists(path)) { Directory.SetCreationTimeUtc(path, t); Directory.SetLastWriteTimeUtc(path, t); }
        else { File.SetCreationTimeUtc(path, t); File.SetLastWriteTimeUtc(path, t); }
    }

    public FileEntry Seen(string path) => Files.Stat(path)!;

    /// <summary>A junction, the kind of link anyone can make without administrator rights.</summary>
    public static void Junction(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    public Microsoft.Win32.RegistryKey Registry(string below = "") => Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegPath.SubPath(Key) + (below.Length == 0 ? "" : "\\" + below));

    public void Dispose()
    {
        Assert.True(Guard.AllowsPath(Folder) && Guard.AllowsKey(Key));
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(RegPath.SubPath(Key), false);
        Clear(Folder);
    }

    private static void Clear(string folder)
    {
        foreach (var e in Pc.Files.List(folder) ?? [])
        {
            if (!e.IsFolder) { File.SetAttributes(@"\\?\" + e.Path, FileAttributes.Normal); File.Delete(@"\\?\" + e.Path); }
            else if (e.IsLink) Directory.Delete(@"\\?\" + e.Path);
            else Clear(e.Path);
        }
        Directory.Delete(@"\\?\" + folder);
    }
}
