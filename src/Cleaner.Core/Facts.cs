namespace Cleaner.Core;

public sealed record RuleHit(string Id, Reason Reason, TimeSpan MinAge, IReadOnlyList<string> Owners, Presence OwnerRunning, bool Expired);

public sealed record LeftoverFacts(
    string App, IReadOnlyList<Clue> Clues, bool AppListsComplete, string? StillInstalled, string? SamePublisherInstalled,
    string? WorkingLink, bool UninstalledThisSession);

public sealed record DeadEntryFacts(Presence Target, string? TargetText, bool PlaceAllowed, bool IsLinkKey, string? Note);

public sealed record DuplicateFacts(bool BothInDownloads, bool FullHashesMatch, bool KeptCopyOpens);
public sealed record InstallerFacts(bool ValidSignature, bool SameProductAndVersionInstalled, string? App);
public sealed record ArchiveFacts(bool EveryEntryMatches, int Entries);
public sealed record RepairFacts(int CorrectAnswers, bool CouldBecomeRunnable, bool TargetFree);
public sealed record JobFacts(Presence RestartPending, Presence UpdateRunning, Presence OnMains);
/// <param name="Dependencies">The folder is a project's downloaded parts: a known name, with the project's file beside it, and no part of a tool.</param>
public sealed record ProjectFacts(bool HasLockfile, bool? GitCleanAndPushed, DateTime? LastEditUtc, bool Dependencies = false);

/// <summary>
/// Everything code found out about one item. Gathered by the engine, judged by the policy, so the policy can stay a set
/// of pure functions. Every default is the answer that keeps the item.
/// </summary>
public sealed record Facts
{
    public required Item Item { get; init; }
    public Presence StillThere { get; init; }
    /// <summary>False when any part of it could not be read.</summary>
    public bool FullyRead { get; init; }
    public bool IsLink { get; init; }
    public bool CloudOnly { get; init; }
    public bool DriveHasRecycleBin { get; init; }
    /// <summary>The first protected thing inside, at any depth.</summary>
    public string? ProtectedContent { get; init; }
    /// <summary>The first document, photo, save, project or database inside.</summary>
    public string? PersonalContent { get; init; }
    public DateTime NewestChangeUtc { get; init; } = DateTime.MaxValue;
    public DateTime? NewestProgramUtc { get; init; }
    public Presence InUse { get; init; }
    /// <summary>It lies outside the user's own folders, but Windows lets the user remove it all the same, as on a second drive.</summary>
    public bool OwnRights { get; init; }
    public bool ChangedSinceScan { get; init; }
    /// <summary>An installed app whose own folder this is, for places outside the user's folders, or whose files these are too.</summary>
    public string? InstalledOwner { get; init; }
    /// <summary>Wherever it is, something in it may only be removed by an administrator.</summary>
    public bool AdminInside { get; init; }

    public RuleHit? Rule { get; init; }
    public LeftoverFacts? Leftover { get; init; }
    public DeadEntryFacts? Dead { get; init; }
    public DuplicateFacts? Duplicate { get; init; }
    public InstallerFacts? Installer { get; init; }
    public ArchiveFacts? Archive { get; init; }
    public RepairFacts? Repair { get; init; }
    public JobFacts? Job { get; init; }
    public ProjectFacts? Project { get; init; }
}

/// <summary>One thing that was checked, shown to the user as proof.</summary>
public sealed record Check(string Text, bool Passed);

public sealed record Decision
{
    public required Verdict Verdict { get; init; }
    public Disposal Disposal { get; init; }
    /// <summary>One plain sentence: why it is ticked, unticked or blocked.</summary>
    public required string Why { get; init; }
    public IReadOnlyList<Check> Checks { get; init; } = [];
    public bool NeedsAdmin { get; init; }
    public bool CanUndo { get; init; }
}

/// <summary>One line of the plan.</summary>
public sealed record PlanLine
{
    public required Item Item { get; init; }
    public required Reason Reason { get; init; }
    public required Decision Decision { get; init; }
    public string Explain { get; init; } = "";
    public string Group { get; init; } = "";
    /// <summary>"rules", "engine" or "model".</summary>
    public string FoundBy { get; init; } = "rules";

    public bool Ticked => Decision.Verdict == Verdict.Proven;
    public bool Selectable => Decision.Verdict != Verdict.Blocked;
}
