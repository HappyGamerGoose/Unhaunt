using Cleaner.Core;
using Cleaner.Windows;

namespace Cleaner.Desk;

/// <summary>
/// Where the app keeps its database and backups, and whether it may really clean. Installed, that is the folder "data"
/// beside "current", so an update does not touch it and the uninstaller takes it along.
/// </summary>
public sealed class Home
{
    public const string PackId = "HappyGamerGoose.Unhaunt";

    public string Data { get; }
    public string Backups => Path.Combine(Data, "backups");
    public string Database => Path.Combine(Data, "unhaunt.db");
    /// <summary>The whole install folder, or the program's own folder when it is not installed.</summary>
    public string Root { get; }
    public bool Installed { get; }
    /// <summary>A data folder inside the test area. Such a run never cleans for real.</summary>
    public bool IsTest { get; }
    public ChangeGuard Guard { get; }

    private Home(string root, string data, bool installed, bool test, ChangeGuard guard) => (Root, Data, Installed, IsTest, Guard) = (root, data, installed, test, guard);

    public static Home Find(string programFolder, IReadOnlyList<string> arguments, string temp)
    {
        var program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder));
        var installed = ChangeGuard.IsInstalled(program);
        var root = installed ? Path.GetDirectoryName(program)! : program;
        var data = Path.Combine(root, "data");
        var locked = ChangeGuard.Preview(temp);

        var at = arguments.ToList().IndexOf("--data");
        if (at >= 0)
        {
            if (at + 1 >= arguments.Count || WinPath.Normalize(arguments[at + 1]) is not { } wanted || !WinPath.IsInside(wanted, locked.TestFolder))
                throw new ArgumentException($"--data is only for tests and must lie inside {locked.TestFolder}.");
            return new Home(root, wanted, installed, true, locked);
        }
        // The owner presses Clean, and it cleans. A build that is not installed only ever shows what would happen.
        return new Home(root, data, installed, false, installed && !arguments.Contains("--preview") ? ChangeGuard.Real(temp) : locked);
    }
}
