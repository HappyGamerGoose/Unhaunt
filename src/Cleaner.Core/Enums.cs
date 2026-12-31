using System.Text;

namespace Cleaner.Core;

/// <summary>Every check for a file, program or key returns one of three answers. Unknown always means keep.</summary>
public enum Presence { Unknown = 0, Found, Missing }

public enum ItemKind
{
    File, Folder, FileGroup,
    RegistryKey, RegistryValue,
    Service, ScheduledTask, StartupEntry, Shortcut, PathEntry, FirewallRule,
    WindowsJob, InstalledApp,
}

/// <summary>Why something may go. The reason picks the check that must pass.</summary>
public enum Reason
{
    RebuildableCache, OldDiagnosticFile, LeftoverOfRemovedApp, DeadRegistryEntry, DeadSystemEntry,
    ExactDuplicate, InstallerAlreadyInstalled, ExtractedArchive, MovedTarget, WrongExtension, UnusableName,
    WindowsJob, IdleProjectDependencies, UserRequested, LooksUnneeded,
}

/// <summary>Proven: ticked in the plan. YourCall: shown unticked. Blocked: never offered.</summary>
public enum Verdict { Blocked = 0, YourCall, Proven }

public enum Disposal { None = 0, DeleteNow, Recycle, BackUpAndRemove, SaveAndRemove, Repair, RunJob, Uninstall }

/// <summary>Families of evidence. Two different ones must point to the same app.</summary>
public enum ClueFamily { Signature, Link, Snapshot, Installer, Name }

public enum WindowsJobId
{
    OldUpdateComponents, DownloadedUpdateFiles, UpdateSharingCache, PreviousWindows, OldDrivers, CrashDumps, Hibernation,
}

public enum ScanKind { Smart, Quick, Folder }

public static class Names
{
    /// <summary>LeftoverOfRemovedApp becomes leftover_of_removed_app, the spelling the model uses.</summary>
    public static string Snake(this Enum value)
    {
        var s = value.ToString();
        var b = new StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsUpper(s[i]) && i > 0) b.Append('_');
            b.Append(char.ToLowerInvariant(s[i]));
        }
        return b.ToString();
    }

    private static readonly Dictionary<string, Reason> Reasons =
        Enum.GetValues<Reason>().ToDictionary(r => r.Snake(), StringComparer.Ordinal);

    /// <summary>Exact spelling only. Anything else, numbers included, is refused.</summary>
    public static Reason? ParseReason(string? text) =>
        text is not null && Reasons.TryGetValue(text, out var r) ? r : null;
}
