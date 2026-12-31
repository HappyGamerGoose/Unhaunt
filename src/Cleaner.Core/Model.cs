namespace Cleaner.Core;

[Flags]
public enum FileFlags { None = 0, Link = 1, CloudOnly = 2, System = 4, Hidden = 8, ReadOnly = 16, HardLinked = 32 }

/// <summary>What one look at a file or folder shows. Folders have size 0 here.</summary>
public sealed record FileEntry(
    string Path, bool IsFolder, long Size, DateTime CreatedUtc, DateTime ChangedUtc, FileFlags Flags = 0, string? FileId = null)
{
    public bool IsLink => (Flags & FileFlags.Link) != 0;
    public bool IsCloudOnly => (Flags & FileFlags.CloudOnly) != 0;
    public DateTime NewestUtc => CreatedUtc > ChangedUtc ? CreatedUtc : ChangedUtc;
}

public sealed record RegValue(string Name, int Type, byte[] Raw)
{
    public const int Sz = 1, ExpandSz = 2, Binary = 3, Dword = 4, MultiSz = 7;

    public string? Text => Type is Sz or ExpandSz ? System.Text.Encoding.Unicode.GetString(Raw).TrimEnd('\0') : null;
    public int? Number => Type == Dword && Raw.Length == 4 ? BitConverter.ToInt32(Raw) : null;
    public static RegValue FromText(string name, string text, int type = Sz) =>
        new(name, type, System.Text.Encoding.Unicode.GetBytes(text + '\0'));
    public static RegValue FromNumber(string name, int number) => new(name, Dword, BitConverter.GetBytes(number));
}

public sealed record RegKey(string Path, bool IsLink, IReadOnlyList<string> SubKeys, IReadOnlyList<RegValue> Values)
{
    public RegValue? Value(string name) => Values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
    public string? Text(string name) => Value(name)?.Text;
}

/// <summary>Who made a program: its signature if valid, and the version details it carries.</summary>
public sealed record ProgramIdentity(bool ValidSignature, string? Signer, string? Company, string? Product, string? Version);

public sealed record InstalledApp
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public string? Publisher { get; init; }
    public string? Version { get; init; }
    public string? InstallFolder { get; init; }
    public string? UninstallCommand { get; init; }
    /// <summary>Where its picture is, as it was written down. See Figures.Picture before opening it.</summary>
    public string? Icon { get; init; }
    public string Source { get; init; } = "Windows";
    public long Size { get; init; }
    public DateTime? InstalledUtc { get; init; }
    public DateTime? LastUsedUtc { get; init; }
    public bool Hidden { get; init; }
}

/// <summary>One list of installed apps, for example "Steam". Failed means it exists but could not be read.</summary>
public sealed record AppSource(string Name, bool Failed, IReadOnlyList<InstalledApp> Apps, string? Why = null);

/// <summary>A service, task, startup entry, shortcut, PATH entry or firewall rule: something that points at a program.</summary>
public sealed record SystemEntry
{
    public required ItemKind Kind { get; init; }
    /// <summary>Service name, task path, registry key, shortcut file, or the PATH variable's key.</summary>
    public required string Location { get; init; }
    public string? ValueName { get; init; }
    public required string Title { get; init; }
    /// <summary>The command line, or a plain path for shortcuts, PATH entries and firewall rules.</summary>
    public required string Command { get; init; }
    public bool IsCommandLine { get; init; } = true;
    public bool NeedsAdmin { get; init; }
}

public sealed record Clue(ClueFamily Family, string App, string Detail);

public sealed record RepairPlan(string NewValue, string Explain);

/// <summary>Something the scanner found. The model and the interface refer to it only by <see cref="Id"/>.</summary>
public sealed record Item
{
    public string Id { get; init; } = "";
    public required ItemKind Kind { get; init; }
    /// <summary>File path, registry key, or the entry's location.</summary>
    public required string Path { get; init; }
    public string? ValueName { get; init; }
    public required string Title { get; init; }
    public string Area { get; init; } = "";
    public long Size { get; init; }
    public int Files { get; init; }
    public DateTime CreatedUtc { get; init; }
    public DateTime ChangedUtc { get; init; }
    /// <summary>What the scan saw. Any difference just before acting cancels the action.</summary>
    public string Fingerprint { get; init; } = "";
    /// <summary>The exact files of a group. A group never means "whatever is in this folder later".</summary>
    public IReadOnlyList<FileEntry> Members { get; init; } = [];
    public SystemEntry? Entry { get; init; }
    public RepairPlan? Repair { get; init; }
    public WindowsJobId? Job { get; init; }
    public InstalledApp? App { get; init; }
    /// <summary>The copy that stays (duplicates) or the folder with the unpacked files (archives).</summary>
    public string? Companion { get; init; }
    public string? RuleId { get; init; }
    /// <summary>The app this belonged to, as far as the scan can tell.</summary>
    public string? AppName { get; init; }

    public bool IsOnDisk => Kind is ItemKind.File or ItemKind.Folder or ItemKind.FileGroup or ItemKind.Shortcut;
    public bool IsRegistry => Kind is ItemKind.RegistryKey or ItemKind.RegistryValue;
    public bool IsEntry => Kind is ItemKind.Service or ItemKind.ScheduledTask or ItemKind.StartupEntry or ItemKind.Shortcut
        or ItemKind.PathEntry or ItemKind.FirewallRule;

    /// <summary>Whether taking this away takes the other with it, because that one lies inside.</summary>
    public bool Takes(Item other) => Kind switch
    {
        ItemKind.Folder when other.Kind == ItemKind.FileGroup => other.Members.Count > 0 && other.Members.All(m => WinPath.IsInside(m.Path, Path)),
        ItemKind.Folder => other.IsOnDisk && WinPath.IsInside(other.Path, Path),
        ItemKind.RegistryKey when other.Kind == ItemKind.RegistryValue => RegPath.IsSameOrInside(other.Path, Path),
        ItemKind.RegistryKey => other.IsRegistry && RegPath.IsInside(other.Path, Path),
        _ => false,
    };

    /// <summary>What these take up together. A list can hold a folder and a part of it, and the part counts once.</summary>
    public static long SizeOf(IReadOnlyCollection<Item> items) => items.Where(i => !items.Any(o => o.Takes(i))).Sum(i => i.Size);
}

/// <summary>Where Windows keeps things on this PC. Found by known-folder IDs, never by translated names.</summary>
public sealed record KnownFolders
{
    public required string SystemDrive { get; init; }
    public required string Windows { get; init; }
    public required string ProgramFiles { get; init; }
    public string? ProgramFilesX86 { get; init; }
    public required string ProgramData { get; init; }
    public required string Users { get; init; }
    public required string Profile { get; init; }
    public required string Local { get; init; }
    public required string LocalLow { get; init; }
    public required string Roaming { get; init; }
    public required string Temp { get; init; }
    public required string Desktop { get; init; }
    public required string Documents { get; init; }
    public required string Downloads { get; init; }
    public required string Pictures { get; init; }
    public required string Videos { get; init; }
    public required string Music { get; init; }
    public string? StartMenu { get; init; }
    public string? CommonStartMenu { get; init; }
    public string? CommonDesktop { get; init; }
    /// <summary>OneDrive, Dropbox and Google Drive folders. A deletion there reaches every device.</summary>
    public IReadOnlyList<string> SyncFolders { get; init; } = [];
    /// <summary>This program's own folder.</summary>
    public string? OwnFolder { get; init; }

    public IEnumerable<string> All()
    {
        string?[] all = [Windows, ProgramFiles, ProgramFilesX86, ProgramData, Users, Profile, Local, LocalLow, Roaming, Temp,
            Desktop, Documents, Downloads, Pictures, Videos, Music, StartMenu, CommonStartMenu, CommonDesktop, OwnFolder];
        return all.OfType<string>().Concat(SyncFolders);
    }

    public IEnumerable<string> Personal() => [Documents, Pictures, Desktop, Videos, Music];
}

public sealed record SystemState
{
    /// <summary>Found: Windows predicts a drive failure. Unknown is normal without administrator rights.</summary>
    public Presence DriveFailing { get; init; }
    public Presence RestartPending { get; init; }
    public Presence UpdateRunning { get; init; }
    public Presence OnMains { get; init; }
    public bool ManagedPc { get; init; }
    public long DriveSize { get; init; }
    public long DriveFree { get; init; }
}
