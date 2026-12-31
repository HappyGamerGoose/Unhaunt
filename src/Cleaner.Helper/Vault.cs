using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cleaner.Core;
using Cleaner.Executor;

namespace Cleaner.Helper;

/// <summary>One thing that went to the Recycle Bin: where it was, its checksum, the number Windows knows it by, and who could do what with it.</summary>
public sealed record BinPiece(string Path, string? Seal, string? FileId, AccessRights? Rights);

/// <summary>What the helper needs to put an administrator item back.</summary>
public sealed record Receipt
{
    public required ItemKind Kind { get; init; }
    public required string Path { get; init; }
    public UndoInfo? Undo { get; init; }
    public KeyBackup? Service { get; init; }
    public FirewallBackup? Firewall { get; init; }
    public WindowsJobId? Job { get; init; }
    public IReadOnlyList<BinPiece> Pieces { get; init; } = [];
    /// <summary>Folders in the vault, one for each driver package that was saved.</summary>
    public IReadOnlyList<string> Drivers { get; init; } = [];
}

/// <summary>
/// The helper's own notes. The app's backup folder belongs to the user, so any program of that user could write a "backup"
/// there and have an administrator put it into the registry. Here every file and folder belongs to the administrators and
/// nobody else may write to it, and undo believes only such files. The user may read and delete them, so that
/// uninstalling the app leaves nothing behind.
/// </summary>
public sealed partial class Vault(string backups, SecurityIdentifier user, IReadOnlyList<SecurityIdentifier>? trusted = null)
{
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null), System_ = new(WellKnownSidType.LocalSystemSid, null);
    private readonly IReadOnlyList<SecurityIdentifier> _trusted = trusted ?? [Admins, System_];
    private readonly string _folder = System.IO.Path.Combine(backups, "admin");

    private const FileSystemRights Writes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")] private static partial Regex Name();

    private T Rights<T>(T security) where T : FileSystemSecurity
    {
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(_trusted[0]);
        var folder = security is DirectorySecurity;
        var down = folder ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        foreach (var t in _trusted) security.AddAccessRule(new FileSystemAccessRule(t, FileSystemRights.FullControl, down, PropagationFlags.None, AccessControlType.Allow));
        if (!_trusted.Contains(user))
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ReadAndExecute | FileSystemRights.Delete | (folder ? FileSystemRights.DeleteSubdirectoriesAndFiles : 0), down, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private bool IsOurs(FileSystemSecurity s)
    {
        if (s.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !_trusted.Contains(owner)) return false;
        foreach (FileSystemAccessRule r in s.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (r.AccessControlType == AccessControlType.Allow && !_trusted.Contains((SecurityIdentifier)r.IdentityReference) && (r.FileSystemRights & Writes) != 0) return false;
        return true;
    }

    /// <summary>Holds the folder so nobody can swap it, and makes sure it is not a link and really the administrators' own.</summary>
    private T? Inside<T>(bool make, Func<T?> work) where T : class
    {
        if (make && !Directory.Exists(backups)) Directory.CreateDirectory(backups);
        using var above = RealHands.Hold(backups);
        if (above is null) return null;
        if (make && !Directory.Exists(_folder)) Rights(new DirectorySecurity()).CreateDirectory(_folder);
        using var held = RealHands.Hold(_folder);
        return held is not null && IsOurs(new DirectoryInfo(_folder).GetAccessControl()) ? work() : null;
    }

    public static string NewName() => Guid.NewGuid().ToString("N");

    /// <summary><paramref name="again"/>: the helper itself wrote this record a moment ago and now knows more.</summary>
    public void Save(string name, Receipt receipt, bool again = false)
    {
        if (!Name().IsMatch(name)) throw new IOException("That is no name for a backup");
        var body = JsonSerializer.SerializeToUtf8Bytes(receipt, Cleaner.Data.Store.Json);
        var done = Inside(true, () =>
        {
            Write(name + ".json", body, again);
            if (receipt.Undo is { } u && (u.Key ?? (object?)u.Value) is not null) Write(name + ".reg", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Backups.RegText(u))]);
            return Read(name) is { } back && JsonSerializer.SerializeToUtf8Bytes(back, Cleaner.Data.Store.Json).AsSpan().SequenceEqual(body) ? "same" : null;
        });
        if (done is null) throw new IOException("The backup could not be written safely, so nothing was changed");
    }

    private void Write(string file, byte[] body, bool again = false)
    {
        if (again)
        {
            // Whole or not at all: the first record stays until the second one is on the disk.
            Write(file + ".new", body);
            File.Move(System.IO.Path.Combine(_folder, file + ".new"), System.IO.Path.Combine(_folder, file), overwrite: true);
            return;
        }
        using var s = new FileInfo(System.IO.Path.Combine(_folder, file)).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions, FileShare.None, 4096, FileOptions.WriteThrough, Rights(new FileSecurity()));
        s.Write(body);
        s.Flush(true);
    }

    private Receipt? Read(string name)
    {
        var path = System.IO.Path.Combine(_folder, name + ".json");
        if (!File.Exists(path)) return null;
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (s.Length > 256 << 20 || (File.GetAttributes(s.SafeFileHandle) & FileAttributes.ReparsePoint) != 0 || !IsOurs(s.GetAccessControl())) return null;
        return JsonSerializer.Deserialize<Receipt>(s, Cleaner.Data.Store.Json);
    }

    public Receipt? Load(string? name) => name is not null && Name().IsMatch(name) && Directory.Exists(backups) ? Inside(false, () => Read(name)) : null;

    /// <summary>An empty folder that only administrators can write to, for saved driver packages.</summary>
    public string NewFolder()
    {
        var path = System.IO.Path.Combine(_folder, NewName());
        return Inside(true, () => { Rights(new DirectorySecurity()).CreateDirectory(path); return path; }) ?? throw new IOException("The backup folder is not safe to use, so nothing was changed");
    }

    /// <summary>A driver folder named in a receipt, if it is still what the helper made.</summary>
    public string? Folder(string name) => !Name().IsMatch(name) ? null : Inside(false, () =>
    {
        var path = System.IO.Path.Combine(_folder, name);
        return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && IsOurs(new DirectoryInfo(path).GetAccessControl()) ? path : null;
    });
}
