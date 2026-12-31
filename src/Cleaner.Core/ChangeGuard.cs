namespace Cleaner.Core;

public sealed class ChangeRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// "Protect this PC". Every function that changes a file or a registry key asks this first. Only the installed app may clean
/// for real. Every other copy, a build or a test, may change nothing but the test folder and the test key. It cannot be
/// loosened later: real cleaning needs a new instance.
/// </summary>
public sealed class ChangeGuard
{
    public const string TestFolderName = "cleaner-tests";
    public const string TestKey = @"HKCU\Software\CleanerTests";

    private readonly string _testFolder;

    /// <summary>True only in the installed app, and not in a preview run.</summary>
    public bool RealCleaning { get; }

    public string TestFolder => _testFolder;

    private ChangeGuard(string tempFolder, bool real)
    {
        var temp = WinPath.Normalize(tempFolder) ?? throw new ArgumentException("The temp folder is not a plain local path.");
        if (WinPath.Depth(temp) < 2) throw new ArgumentException("The temp folder is too close to the drive root.");
        _testFolder = WinPath.Combine(temp, TestFolderName);
        RealCleaning = real;
    }

    /// <summary>What every copy gets that is not installed, and every run with --preview or test data.</summary>
    public static ChangeGuard Preview(string tempFolder) => new(tempFolder, false);

    /// <summary>Only for the installed app and its helper, after <see cref="IsInstalled"/>, and for tests on made-up PCs.</summary>
    public static ChangeGuard Real(string tempFolder) => new(tempFolder, true);

    /// <summary>Setup puts the program into a folder "current", beside its own Update.exe. No build and no test copy lies like that.</summary>
    public static bool IsInstalled(string programFolder)
    {
        var program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder));
        return Path.GetFileName(program).Equals("current", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(program) is { } parent && File.Exists(Path.Combine(parent, "Update.exe"));
    }

    public bool AllowsPath(string? path)
    {
        var p = WinPath.Normalize(path);
        if (p is null) return false;
        return RealCleaning || WinPath.IsInside(p, _testFolder);
    }

    public bool AllowsKey(string? key)
    {
        var k = RegPath.Normalize(key);
        if (k is null) return false;
        return RealCleaning || RegPath.IsInside(k, TestKey);
    }

    /// <summary>Services, scheduled tasks, firewall rules, Windows jobs and uninstallers have no test area.</summary>
    public bool AllowsSystem => RealCleaning;

    public void DemandPath(string? path)
    {
        if (!AllowsPath(path)) throw new ChangeRefusedException("This is a preview, so this file or folder was not changed.");
    }

    public void DemandKey(string? key)
    {
        if (!AllowsKey(key)) throw new ChangeRefusedException("This is a preview, so this registry key was not changed.");
    }

    public void DemandSystem()
    {
        if (!AllowsSystem) throw new ChangeRefusedException("This is a preview, so Windows was not changed.");
    }
}
