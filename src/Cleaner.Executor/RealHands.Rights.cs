using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Cleaner.Core;
using Cleaner.Windows;
using Microsoft.Win32.SafeHandles;
using Windows.Win32.Storage.FileSystem;

namespace Cleaner.Executor;

/// <summary>
/// Who may do what with a file, or a folder and everything in it, exactly as Windows writes it down. Most things in a folder
/// have the same rights, so only the exceptions are listed by name. The thing itself has the name "".
/// </summary>
public sealed record AccessRights(IReadOnlyList<string> Kinds, int File, int Folder, IReadOnlyDictionary<string, int> Others)
{
    public string Of(string below, bool folder) => Kinds[Others.TryGetValue(below, out var own) ? own : folder ? Folder : File];
}

/// <summary>
/// The Recycle Bin belongs to the user, and Windows gives the user every right to what goes in. On the way back a file of the
/// user gets the rights of its folder again, as in Explorer. What an administrator took away gets exactly what it had.
/// </summary>
public sealed unsafe partial class RealHands
{
    private const uint ReadControl = 0x20000, WriteRights = 0x40000, WriteOwner = 0x80000;
    private const int OwnerAndAccess = 1 | 4;
    private const AccessControlSections OwnerAndAccessSections = AccessControlSections.Owner | AccessControlSections.Access;

    /// <summary>What something in the bin gets while it is checked: administrators and Windows itself, nobody else.</summary>
    internal string Closed { get; init; } = "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";

    public AccessRights? ReadRights(string path)
    {
        var kinds = new List<string>();
        var number = new Dictionary<string, int>();
        var all = new List<(string Below, bool Folder, int Kind)>();
        var stack = new Stack<string>([path]);
        while (stack.TryPop(out var p))
        {
            bool open;
            using (var h = Open(p, ReadControl | ReadAttributes, NoDelete | FILE_SHARE_MODE.FILE_SHARE_DELETE))
            {
                if (h.IsInvalid || RealFiles.Stat(h, p) is not { } e || Get(h) is not { } rights) return null;
                if (!number.TryGetValue(rights, out var kind)) { number[rights] = kind = kinds.Count; kinds.Add(rights); }
                all.Add((p[path.Length..], e.IsFolder, kind));
                open = e is { IsFolder: true, IsLink: false };
            }
            if (!open) continue;
            if (files.List(p) is not { } children) return null;
            foreach (var c in children) stack.Push(c.Path);
        }
        int Usual(bool folder) => all.Where(a => a.Folder == folder && a.Below.Length > 0).GroupBy(a => a.Kind).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 0;
        var (file, dir) = (Usual(false), Usual(true));
        return new AccessRights(kinds, file, dir, all.Where(a => a.Below.Length == 0 || a.Kind != (a.Folder ? dir : file)).ToDictionary(a => a.Below, a => a.Kind, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// From here on nobody but an administrator can change it, and nobody still has it open for a change. Folders are closed
    /// before anyone looks into them, so nothing can be slipped in behind this.
    /// </summary>
    public HandResult CloseRights(string binPath, string original)
    {
        DemandFromBin(binPath, original);
        using var top = Open(binPath, ListFolder | ReadAttributes | WriteRights | WriteOwner, FILE_SHARE_MODE.FILE_SHARE_READ);
        if (top.IsInvalid) return HandResult.Fail(Why());
        if (RealFiles.Stat(top, binPath) is not { IsLink: false } e || !IsAt(top, binPath)) return HandResult.Fail(Changed);
        if (!Set(top, Closed)) return HandResult.Fail(Why());
        var stack = new Stack<string>(e.IsFolder ? [binPath] : []);
        while (stack.TryPop(out var folder))
        {
            if (files.List(folder) is not { } children) return HandResult.Fail(Why());
            foreach (var c in children)
            {
                using var h = Open(c.Path, ListFolder | ReadAttributes | WriteRights | WriteOwner, FILE_SHARE_MODE.FILE_SHARE_READ);
                if (h.IsInvalid || RealFiles.Stat(h, c.Path) is not { } now || !Set(h, Closed)) return HandResult.Fail(Why());
                if (now is { IsFolder: true, IsLink: false }) stack.Push(c.Path);
            }
        }
        return HandResult.Ok(binPath);
    }

    /// <summary>From the inside out, so that everything is still closed to others while this works.</summary>
    public HandResult SetRights(string path, string original, AccessRights rights)
    {
        if (WinPath.Same(Folder(path), Folder(original))) guard.DemandPath(path); else DemandFromBin(path, original);
        using var top = Open(path, ListFolder | ReadAttributes | WriteRights | WriteOwner, NoDelete);
        if (top.IsInvalid) return HandResult.Fail(Why());
        if (RealFiles.Stat(top, path) is not { IsLink: false } e || !IsAt(top, path)) return HandResult.Fail(Changed);
        var inside = new List<FileEntry>();
        var stack = new Stack<string>(e.IsFolder ? [path] : []);
        while (stack.TryPop(out var folder))
        {
            if (files.List(folder) is not { } children) return HandResult.Fail(Why());
            inside.AddRange(children);
            foreach (var c in children) if (c is { IsFolder: true, IsLink: false }) stack.Push(c.Path);
        }
        using var others = new OwnerPrivilege(); // Windows itself or another account may own it
        for (var i = inside.Count - 1; i >= 0; i--)
        {
            using var h = Open(inside[i].Path, ReadAttributes | WriteRights | WriteOwner, NoDelete);
            if (h.IsInvalid || !Set(h, rights.Of(inside[i].Path[path.Length..], inside[i].IsFolder))) return HandResult.Fail(Why());
        }
        return Set(top, rights.Of("", e.IsFolder)) ? HandResult.Ok(path) : HandResult.Fail(Why());
    }

    /// <summary>As when Explorer restores something: what it had from its folder comes from there again, what it had of its own stays.</summary>
    private static void Inherit(string path, bool folder)
    {
        try
        {
            FileSystemInfo item = folder ? new DirectoryInfo(RealFiles.Long(path)) : new FileInfo(RealFiles.Long(path));
            FileSystemSecurity rights = item is DirectoryInfo d ? d.GetAccessControl(AccessControlSections.Access) : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);
            if (rights.AreAccessRulesProtected) return;
            rights.SetAccessRuleProtection(false, false);
            if (item is DirectoryInfo to) to.SetAccessControl((DirectorySecurity)rights); else ((FileInfo)item).SetAccessControl((FileSecurity)rights);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException) { } // it is back, and that is what counts
    }

    private static string? Get(SafeFileHandle h)
    {
        _ = GetKernelObjectSecurity(h, OwnerAndAccess, null, 0, out var size);
        if (size == 0) return null;
        var raw = new byte[size];
        return GetKernelObjectSecurity(h, OwnerAndAccess, raw, size, out _) ? new RawSecurityDescriptor(raw, 0).GetSddlForm(OwnerAndAccessSections) : null;
    }

    private static bool Set(SafeFileHandle h, string sddl)
    {
        var rights = new RawSecurityDescriptor(sddl);
        // Without the second flag, Windows drops the first: "these came from the folder above".
        if ((rights.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0) rights.SetFlags(rights.ControlFlags | ControlFlags.DiscretionaryAclAutoInheritRequired);
        var raw = new byte[rights.BinaryLength];
        rights.GetBinaryForm(raw, 0);
        return SetKernelObjectSecurity(h, OwnerAndAccess, raw);
    }

    /// <summary>Lets an administrator name somebody else as the owner. Only for as long as it is needed. Without administrator rights it does nothing.</summary>
    private sealed class OwnerPrivilege : IDisposable
    {
        public OwnerPrivilege() => Switch(true);
        public void Dispose() => Switch(false);

        private static void Switch(bool on)
        {
            if (!LookupPrivilegeValue(null, "SeRestorePrivilege", out var id) || !OpenProcessToken(-1, 0x28, out var token)) return;
            var change = new TokenPrivilege { Count = 1, Id = id, Attributes = on ? 2 : 0 };
            _ = AdjustTokenPrivileges(token, false, change, 0, 0, 0);
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivilege { public int Count; public long Id; public int Attributes; }

    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetKernelObjectSecurity(SafeFileHandle h, int what, [Out] byte[]? rights, int size, out int needed);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeFileHandle h, int what, byte[] rights);
    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValue(string? machine, string name, out long id);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, int access, out nint token);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(nint token, [MarshalAs(UnmanagedType.Bool)] bool none, in TokenPrivilege change, int size, nint before, nint needed);
    [LibraryImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
