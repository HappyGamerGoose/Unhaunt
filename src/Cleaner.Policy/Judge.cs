using Cleaner.Core;

namespace Cleaner.Policy;

/// <summary>
/// Decides what may happen to one item for one reason: protected, then proven, then rebuildable, then limits.
/// Pure: same facts in, same decision out. It has no idea who proposed the action, so a model gets no special treatment.
/// </summary>
public sealed class Judge(Places places)
{
    public Places Places => places;

    public Decision Decide(Facts f, Reason reason, DateTime nowUtc)
    {
        var checks = new List<Check>();
        try
        {
            if (WhyBlocked(f, reason, nowUtc) is { } blocked)
            {
                return new Decision { Verdict = Verdict.Blocked, Why = blocked, Checks = [new Check(blocked, false)], NeedsAdmin = NeedsAdmin(f) };
            }
            return Weigh(f, reason, nowUtc, checks);
        }
        catch (Exception)
        {
            // "If a check throws an error, the answer is not proven." Nothing that broke a check may be offered at all.
            return new Decision { Verdict = Verdict.Blocked, Why = "A check could not be finished", Checks = [new Check("A check could not be finished", false)] };
        }
    }

    /// <summary>
    /// Whether what the reason calls the item is borne out, whatever the verdict. A line stands under a heading such as
    /// "A duplicate download", and people read that as a fact. Where this says no, what is left is somebody's opinion.
    /// </summary>
    public static bool Holds(Facts f, Reason reason, DateTime nowUtc) => reason switch
    {
        Reason.RebuildableCache or Reason.OldDiagnosticFile => f.Rule is { Expired: false } rule && rule.Reason == reason,
        Reason.LeftoverOfRemovedApp => f.Leftover is { StillInstalled: null, SamePublisherInstalled: null, WorkingLink: null, AppListsComplete: true } l && Families(l) >= 2,
        Reason.DeadRegistryEntry or Reason.DeadSystemEntry => f.Dead is { Target: Presence.Missing, PlaceAllowed: true },
        Reason.ExactDuplicate => f.Duplicate is { BothInDownloads: true, FullHashesMatch: true, KeptCopyOpens: true },
        Reason.InstallerAlreadyInstalled => f.Installer is { SameProductAndVersionInstalled: true },
        Reason.ExtractedArchive => f.Archive is { EveryEntryMatches: true, Entries: > 0 },
        Reason.IdleProjectDependencies => f.Project is { Dependencies: true, LastEditUtc: { } edit } && edit <= nowUtc - Limits.IdleProjectAge,
        _ => true,
    };

    private static int Families(LeftoverFacts l) => l.Clues.Where(c => string.Equals(c.App, l.App, StringComparison.OrdinalIgnoreCase)).Select(c => c.Family).Distinct().Count();

    // ---- Protected? ---------------------------------------------------------------------------------------------

    private string? WhyBlocked(Facts f, Reason reason, DateTime now)
    {
        var item = f.Item;
        if (!Fits(item, reason)) return "This reason does not fit this kind of item";
        if (f.StillThere == Presence.Missing) return "It is no longer there";
        if (f.ChangedSinceScan) return "It changed after the scan";

        if (item.IsRegistry || item.Kind == ItemKind.StartupEntry)
        {
            if (RegistryPlaces.WhyProtected(item.Path, item.ValueName, reason) is { } why) return why;
            if (f.Dead?.IsLinkKey == true || f.IsLink) return "This key is a link to another key";
            return null;
        }
        if (item.Kind == ItemKind.PathEntry && !IsPathVariable(item)) return "This is not the PATH setting";
        if (item.Kind == ItemKind.ScheduledTask && IsWindowsTask(item.Path)) return "This is one of Windows’ own tasks";
        if (!item.IsOnDisk) return null;

        // Files and folders from here on.
        if (item.Kind != ItemKind.FileGroup || item.Members.Count == 0)
        {
            // A name Windows cannot open is judged by the place it is in and the name it would get.
            if (reason == Reason.UnusableName && WinPath.IsPlainName(item.Path[(item.Path.LastIndexOf('\\') + 1)..])) return "Windows can already open this name";
            var path = reason == Reason.UnusableName ? Renamed(item) : item.Path;
            if (item.Kind != ItemKind.Shortcut && places.WhyProtected(path, item.Kind == ItemKind.Folder, reason) is { } why) return why;
            if (item.Kind == ItemKind.Shortcut && WhyShortcutProtected(item.Path) is { } shortcut) return shortcut;
        }
        foreach (var m in item.Members)
        {
            if (places.WhyProtected(m.Path, m.IsFolder, reason) is { } why) return why;
            if (f.Rule is null && ProtectedTypes.PartOfPackage(m.Path) is { } package) return $"It contains a part of {package}";
            if (m.IsLink) return "It contains a link, and links are never followed";
        }
        if (f.IsLink) return "This is a link to another place, and links are never followed";
        if (!f.DriveHasRecycleBin) return "This drive has no Recycle Bin";
        if (f.ProtectedContent is { } inside) return $"It contains {inside}";
        if (f.InstalledOwner is { } owner) return $"It belongs to {owner}, which is installed. Uninstall the app instead";
        if (!f.FullyRead) return "Part of it could not be read, so nobody can say what is inside";

        var cache = reason == Reason.RebuildableCache;
        if (!cache && f.NewestChangeUtc > now - Limits.RecentlyChanged && f.Leftover?.UninstalledThisSession != true)
        {
            return "It was created or changed in the last 7 days";
        }
        return null;
    }

    private static string Renamed(Item item) => item.Path.LastIndexOf('\\') is var cut and > 2 ? item.Path[..cut] + "\\" + item.Repair!.NewValue : "";

    /// <summary>Shortcuts live on the desktop and in the Start menu, where the folder rules would refuse everything.</summary>
    private string? WhyShortcutProtected(string raw)
    {
        var path = WinPath.Normalize(raw);
        if (path is null || WinPath.Extension(path) != ".lnk") return "This is not a shortcut";
        var f = places.Folders;
        string?[] homes = [f.Desktop, f.CommonDesktop, f.StartMenu, f.CommonStartMenu, WinPath.Combine(f.Roaming, @"Microsoft\Internet Explorer\Quick Launch")];
        return homes.OfType<string>().Any(h => WinPath.IsInside(path, h)) ? null : "This shortcut is not on the desktop or in the Start menu";
    }

    private static bool IsPathVariable(Item item) =>
        string.Equals(item.ValueName, "Path", StringComparison.OrdinalIgnoreCase)
        && (string.Equals(item.Path, @"HKCU\Environment", StringComparison.OrdinalIgnoreCase)
            || string.Equals(item.Path, @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment", StringComparison.OrdinalIgnoreCase));

    private static bool IsWindowsTask(string path) =>
        !path.StartsWith('\\') || path.Contains("..", StringComparison.Ordinal) || path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);

    private static bool Fits(Item item, Reason reason) => reason switch
    {
        Reason.RebuildableCache or Reason.OldDiagnosticFile => item.Kind is ItemKind.FileGroup or ItemKind.File,
        Reason.ExactDuplicate or Reason.InstallerAlreadyInstalled or Reason.ExtractedArchive => item.Kind == ItemKind.File,
        Reason.IdleProjectDependencies => item.Kind == ItemKind.Folder,
        Reason.LeftoverOfRemovedApp => item.Kind is ItemKind.File or ItemKind.Folder or ItemKind.RegistryKey or ItemKind.RegistryValue || item.IsEntry,
        Reason.DeadRegistryEntry => item.IsRegistry,
        Reason.DeadSystemEntry => item.IsEntry,
        Reason.MovedTarget => item.Kind == ItemKind.Shortcut && item.Repair is not null,
        Reason.WrongExtension or Reason.UnusableName => item.Kind == ItemKind.File && item.Repair is not null,
        Reason.WindowsJob => item is { Kind: ItemKind.WindowsJob, Job: not null },
        Reason.UserRequested => item.Kind is ItemKind.File or ItemKind.Folder or ItemKind.FileGroup or ItemKind.InstalledApp,
        Reason.LooksUnneeded => item.Kind is ItemKind.File or ItemKind.Folder or ItemKind.FileGroup,
        _ => false,
    };

    // ---- Reason proven? -----------------------------------------------------------------------------------------

    private Decision Weigh(Facts f, Reason reason, DateTime now, List<Check> checks)
    {
        var item = f.Item;
        // Each check has two texts, because a failed one is also the reason that people read under the line.
        bool Test(string yes, string no, bool passed) { checks.Add(new Check(passed ? yes : no, passed)); return passed; }

        var proven = reason switch
        {
            Reason.RebuildableCache => ProveRule(f, reason, now, Test),
            Reason.OldDiagnosticFile => ProveRule(f, reason, now, Test)
                & Test("Older than 30 days", "It is not 30 days old yet", f.NewestChangeUtc <= now - Limits.DiagnosticAge),
            Reason.LeftoverOfRemovedApp => ProveLeftover(f, Test),
            Reason.DeadRegistryEntry or Reason.DeadSystemEntry => ProveDead(f, reason, Test),
            Reason.ExactDuplicate => (f.Duplicate is not null)
                & Test("Both copies are in Downloads", "The two copies are not both in Downloads", f.Duplicate?.BothInDownloads == true)
                & Test("Every byte is the same", "The two files are not the same", f.Duplicate?.FullHashesMatch == true)
                & Test("The copy that stays opens", "The copy that would stay could not be read", f.Duplicate?.KeptCopyOpens == true),
            Reason.InstallerAlreadyInstalled => Test("The setup file has a valid signature", "The setup file has no valid signature", f.Installer?.ValidSignature == true)
                & Test($"The same product and version is installed{(f.Installer?.App is { } app ? $" ({app})" : "")}", "This product and version is not installed", f.Installer?.SameProductAndVersionInstalled == true),
            Reason.ExtractedArchive => Test("Every file in it exists beside it with the same size and checksum", "Not every file in it lies unpacked beside it",
                f.Archive is { EveryEntryMatches: true, Entries: > 0 }),
            Reason.MovedTarget or Reason.WrongExtension or Reason.UnusableName => Test("Exactly one correct answer exists", "There is more than one possible answer, or none", f.Repair?.CorrectAnswers == 1)
                & Test("It cannot make a file able to run code", "The new name could make it a program", f.Repair?.CouldBecomeRunnable == false)
                & Test("The new name is free", "Another file already has the new name", f.Repair?.TargetFree == true),
            Reason.WindowsJob => ProveJob(item.Job, f.Job, Test),
            Reason.IdleProjectDependencies => Test("A lockfile can rebuild it", "No lockfile says how to rebuild it", f.Project?.HasLockfile == true)
                & Test("Everything is committed and pushed", "Not everything is known to be committed and pushed", f.Project?.GitCleanAndPushed == true)
                & Test("Nobody edited the project for 90 days", "The project was edited in the last 90 days", f.Project?.LastEditUtc is { } edit && edit <= now - Limits.IdleProjectAge),
            _ => Test("", reason == Reason.UserRequested ? "You asked for this. Nothing else was proven" : "This is an opinion, not proof", false),
        };

        // What turns even a proven item into "your call".
        var disposal = DisposalFor(item, reason);
        if (item.IsOnDisk && item.Kind != ItemKind.Shortcut && !IsRepair(reason))
        {
            if (!Test("Holds no documents, photos, saves, projects or databases", $"Contains {f.PersonalContent}", f.PersonalContent is null)) proven = false;
            if (!Test(NoSync, Syncs, !places.InSyncFolder(item.Path) && !f.CloudOnly)) proven = false;
            if (!Test("No program has it open", f.InUse == Presence.Found ? "A program has it open" : "Windows does not say whether a program has it open", f.InUse == Presence.Missing)) proven = false;
        }
        if (item.Kind == ItemKind.Folder && reason != Reason.IdleProjectDependencies && f.NewestProgramUtc is { } program && program > now - Limits.PortableProgramAge)
        {
            proven = false;
            checks.Add(new Check("Holds a program changed in the last 180 days, so it could be a portable app", false));
        }
        if (IsRepair(reason) && (places.InSyncFolder(item.Path) || f.CloudOnly)) proven = Test(NoSync, Syncs, false);
        if (f.StillThere != Presence.Found) proven = Test("It is still there", "Nobody can say whether it is still there", false);

        // The registry and the entries of the whole PC are no place for opinions: proven, or not at all.
        var blind = !proven && NeedsAdmin(f) && !item.IsOnDisk && item.Kind is not (ItemKind.WindowsJob or ItemKind.InstalledApp);

        var undo = CanUndo(item, disposal);
        if (reason == Reason.IdleProjectDependencies) proven = false; // always "your call"
        if (reason == Reason.WindowsJob) proven = false; // "never ticked for you"
        if (!undo && disposal != Disposal.DeleteNow) proven = false;
        if (disposal == Disposal.DeleteNow && !proven) disposal = Disposal.Recycle; // never delete outright what is not proven
        if (disposal == Disposal.Recycle) undo = true;

        return new Decision
        {
            Verdict = proven ? Verdict.Proven : blind ? Verdict.Blocked : Verdict.YourCall,
            Disposal = disposal,
            Checks = checks,
            Why = proven ? Proof(reason) : checks.FirstOrDefault(c => !c.Passed)?.Text ?? OnlyYouKnow(reason, item),
            NeedsAdmin = NeedsAdmin(f),
            CanUndo = undo,
        };
    }

    private const string NoSync = "Is not in a folder that syncs to other devices", Syncs = "It is in a folder that syncs, so it would go from your other devices too";

    private static bool ProveRule(Facts f, Reason reason, DateTime now, Func<string, string, bool, bool> test)
    {
        // Without a rule there is no owner to ask about and no age to compare.
        if (f.Rule is not { } rule) return test("", "No signed rule knows this place", false);
        return test($"The rule “{rule.Id}” knows this place", $"The rule “{rule.Id}” does not cover this", rule.Reason == reason && !rule.Expired)
            & test("The app that owns it is closed", rule.OwnerRunning == Presence.Found ? "The app that owns it is open" : "Nobody can say whether the app that owns it is open", rule.OwnerRunning == Presence.Missing)
            & test($"Nothing in it changed in the last {Days(rule.MinAge)}", $"It changed in the last {Days(rule.MinAge)}", f.NewestChangeUtc <= now - rule.MinAge);
    }

    private static string Days(TimeSpan t) => t.TotalDays == 1 ? "day" : $"{t.TotalDays:0} days";

    /// <summary>
    /// Windows' tools for old updates and drivers must not meet an update or a restart, and the two slow ones not an empty battery.
    /// Crash dumps only move to the Recycle Bin and hibernation is one switch, so nothing speaks against those at any time.
    /// </summary>
    private static bool ProveJob(WindowsJobId? job, JobFacts? f, Func<string, string, bool, bool> test)
    {
        if (job is WindowsJobId.CrashDumps or WindowsJobId.Hibernation or WindowsJobId.PreviousWindows) return true;
        return test("No restart is pending", "Windows waits for a restart. Restart the PC first", f?.RestartPending == Presence.Missing)
            & test("No update is running", "Windows is installing an update right now", f?.UpdateRunning == Presence.Missing)
            & (job is not (WindowsJobId.OldUpdateComponents or WindowsJobId.OldDrivers) || test("The PC is plugged in", "The PC runs on battery. Plug it in first", f?.OnMains == Presence.Found));
    }

    private static bool ProveLeftover(Facts f, Func<string, string, bool, bool> test)
    {
        var l = f.Leftover;
        if (l is null) return test("", "Nothing ties it to a removed app", false);
        var families = Families(l);
        foreach (var clue in l.Clues) test(clue.Detail, clue.Detail, true);
        return test($"Two kinds of evidence tie it to {l.App}", $"Only one kind of evidence ties it to {l.App}", families >= 2)
            & test("Every list of installed apps could be read", "Not every list of installed apps could be read", l.AppListsComplete)
            & test($"{l.App} is in no list of installed apps", $"{l.StillInstalled} is still installed", l.StillInstalled is null)
            & test("No other app from the same maker needs it", $"{l.SamePublisherInstalled}, from the same maker, is still installed", l.SamePublisherInstalled is null)
            & test("Nothing that works points at it", $"{l.WorkingLink} still uses it", l.WorkingLink is null);
    }

    private static bool ProveDead(Facts f, Reason reason, Func<string, string, bool, bool> test)
    {
        var d = f.Dead;
        var target = d?.TargetText is { Length: > 0 } t ? t : "Its target";
        return test($"{target} does not exist", d?.Target == Presence.Found ? $"{target} exists, so this entry works" : $"{target} could not be checked{(d?.Note is { } n ? $": {n}" : "")}", d?.Target == Presence.Missing)
            & test(reason == Reason.DeadRegistryEntry ? "It is in one of the few registry places Unhaunt may change" : "It is a kind of entry Unhaunt may change", "Unhaunt may not change entries of this kind", d?.PlaceAllowed == true);
    }

    // ---- What happens to it -------------------------------------------------------------------------------------

    private static bool IsRepair(Reason r) => r is Reason.MovedTarget or Reason.WrongExtension or Reason.UnusableName;

    private static Disposal DisposalFor(Item item, Reason reason) => item.Kind switch
    {
        ItemKind.WindowsJob => Disposal.RunJob,
        ItemKind.InstalledApp => Disposal.Uninstall,
        _ when IsRepair(reason) => Disposal.Repair,
        ItemKind.RegistryKey or ItemKind.RegistryValue => Disposal.BackUpAndRemove,
        ItemKind.Shortcut => Disposal.Recycle,
        _ when item.IsEntry => Disposal.SaveAndRemove,
        _ when reason == Reason.RebuildableCache => Disposal.DeleteNow,
        _ => Disposal.Recycle,
    };

    private static bool CanUndo(Item item, Disposal d) => d switch
    {
        Disposal.DeleteNow or Disposal.Uninstall => false,
        Disposal.RunJob => item.Job is WindowsJobId.CrashDumps or WindowsJobId.OldDrivers or WindowsJobId.Hibernation,
        _ => true,
    };

    private bool NeedsAdmin(Facts f) => f.AdminInside || !f.OwnRights && NeedsAdmin(f.Item);

    /// <summary>Whether it lies where usually only administrators may change things.</summary>
    public bool NeedsAdmin(Item item)
    {
        if (item.Kind == ItemKind.WindowsJob) return item.Job != WindowsJobId.PreviousWindows;
        if (item.Kind is ItemKind.Service or ItemKind.FirewallRule) return true;
        if (item.Entry is { NeedsAdmin: true }) return true;
        if (item.Kind == ItemKind.InstalledApp) return false;
        if (RegPath.Normalize(item.Path) is { } key) return RegPath.IsMachine(key);
        if (item.Kind == ItemKind.ScheduledTask) return false;
        if (item.Members.Count > 0) return item.Members.Any(m => WinPath.Normalize(m.Path) is not { } p || places.NeedsAdmin(p));
        return WinPath.Normalize(item.Kind == ItemKind.File && item.Repair is not null ? Renamed(item) : item.Path) is not { } path || places.NeedsAdmin(path);
    }

    private static string Proof(Reason reason) => reason switch
    {
        Reason.RebuildableCache => "Apps rebuild this when they need it",
        Reason.OldDiagnosticFile => "An old crash report or log",
        Reason.LeftoverOfRemovedApp => "Its app is no longer installed",
        Reason.DeadRegistryEntry or Reason.DeadSystemEntry => "It points at something that no longer exists",
        Reason.ExactDuplicate => "An identical copy stays in Downloads",
        Reason.InstallerAlreadyInstalled => "This version is already installed",
        Reason.ExtractedArchive => "Its files are already unpacked beside it",
        _ => "Exactly one correct answer exists",
    };

    private static string OnlyYouKnow(Reason reason, Item item) => reason switch
    {
        Reason.IdleProjectDependencies => "The project can download these again, but only you know if you still need it",
        Reason.WindowsJob when item.Job == WindowsJobId.Hibernation => "This also turns off Fast Startup",
        Reason.WindowsJob when item.Job == WindowsJobId.PreviousWindows => "Windows decides on its own Storage page",
        Reason.WindowsJob when item.Job is WindowsJobId.DownloadedUpdateFiles or WindowsJobId.UpdateSharingCache => "Windows’ own job. It downloads what it needs again",
        Reason.WindowsJob when item.Job is WindowsJobId.CrashDumps or WindowsJobId.OldDrivers => "Windows’ own job. Unhaunt never ticks these",
        _ => "This cannot be undone",
    };
}

/// <summary>How much one run without a click may recycle. Beyond it, the run pauses and asks.</summary>
public static class RunLimits
{
    public static (List<PlanLine> Allowed, List<PlanLine> Paused) ForAutopilot(IEnumerable<PlanLine> lines)
    {
        var allowed = new List<PlanLine>();
        var paused = new List<PlanLine>();
        long files = 0, bytes = 0;
        foreach (var line in lines)
        {
            var count = Math.Max(1, line.Item.Files);
            if (files + count > Limits.AutopilotMaxFiles || bytes + line.Item.Size > Limits.AutopilotMaxBytes) { paused.Add(line); continue; }
            files += count;
            bytes += line.Item.Size;
            allowed.Add(line);
        }
        return (allowed, paused);
    }

    /// <summary>Autopilot cleans files only, never the registry, administrator items or anything without undo.</summary>
    public static bool AutopilotMay(PlanLine line) =>
        line is { Decision.Verdict: Verdict.Proven, Decision.NeedsAdmin: false }
        && line.Item.Kind is ItemKind.File or ItemKind.Folder or ItemKind.FileGroup
        && line.Decision.Disposal is Disposal.DeleteNow or Disposal.Recycle
        && line.Decision.Verdict == Verdict.Proven && !line.Decision.NeedsAdmin;
}
