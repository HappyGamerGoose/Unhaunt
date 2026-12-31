namespace Cleaner.Core;

/// <summary>Reads files. Never follows links and never opens content that is only in the cloud.</summary>
public interface IFiles
{
    Presence Exists(string path);
    FileEntry? Stat(string path);
    /// <summary>Null when the folder could not be read. That is not the same as empty.</summary>
    IReadOnlyList<FileEntry>? List(string folder);
    byte[]? ReadHead(string path, int count);
    byte[]? ReadTail(string path, int count);
    /// <summary>For hashing and archive comparison. Null when it cannot be read.</summary>
    Stream? Open(string path);
    /// <summary>The site a download came from, out of its Zone.Identifier.</summary>
    string? DownloadedFrom(string path);
    /// <summary>Found when another program has it open.</summary>
    Presence InUse(string path);
    /// <summary>True when Windows would let this user remove it and put it back without administrator rights. It only asks, and changes nothing.</summary>
    bool MayRemove(string path) => false;
    /// <summary>True when it is, or holds, something that Windows does not let this user remove. It only asks, and changes nothing.</summary>
    bool OnlyAdmins(string path) => false;
    /// <summary>The other names of the same file on its drive. Windows calls them hard links.</summary>
    IReadOnlyList<string> OtherNames(string path) => [];
}

public interface IRegistry
{
    Presence Exists(string key);
    RegKey? Open(string key);
}

public interface IPrograms
{
    /// <summary>Version details and signature. Checking a signature reads the whole file.</summary>
    ProgramIdentity? Identify(string path);
    /// <summary>Version details only, quickly. ValidSignature is always false.</summary>
    ProgramIdentity? Describe(string path);
}

/// <summary>Lists what Windows knows: apps, services, tasks, startup, processes.</summary>
public interface ISystem
{
    KnownFolders Folders { get; }
    IReadOnlyList<AppSource> AppSources();
    /// <summary>Null when one of the lists could not be read.</summary>
    IReadOnlyList<SystemEntry>? Entries(ItemKind kind);
    /// <summary>Full paths, or bare names when Windows hides the path.</summary>
    IReadOnlyList<string>? RunningPrograms();
    SystemState State();
    string? Variable(string name);
    /// <summary>Hidden, unplugged and network drives are not connected for our purposes.</summary>
    bool IsFixedDrive(string root);
    /// <summary>How much still fits in the Recycle Bin of this drive without pushing older things out. Null when unknown.</summary>
    long? BinRoom(string root);
}

public interface IGit
{
    /// <summary>True only when nothing is uncommitted, untracked, stashed or unpushed. Null when git cannot say.</summary>
    bool? IsCleanAndPushed(string projectFolder);
}

/// <summary>The whole outside world in one place, so tests can hand in a fake PC.</summary>
public sealed record World(IFiles Files, IRegistry Registry, IPrograms Programs, ISystem System, IGit Git, Func<DateTime> Now);

/// <summary>What earlier scans and tracked installs remember about who owned a place.</summary>
public interface IOwnership
{
    (string App, string? Publisher)? SeenBefore(string place);
    string? InstalledBy(string place);
}

public sealed class NoOwnership : IOwnership
{
    public (string App, string? Publisher)? SeenBefore(string place) => null;
    public string? InstalledBy(string place) => null;
}
