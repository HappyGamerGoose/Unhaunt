using System.Runtime.InteropServices;
using Cleaner.Core;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Cleaner.Windows;

/// <summary>
/// Real files, read only. Every path is opened with the \\?\ prefix so Windows changes nothing in it, links are opened as
/// themselves, and content that is only in the cloud is never opened.
/// </summary>
public sealed unsafe class RealFiles(Func<string, bool> isFixedDrive) : IFiles
{
    private const uint ReadAttributes = 0x80, ListFolder = 0x1, ReadData = 0x1, WriteData = 0x2;
    private const FILE_SHARE_MODE ShareAll = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE;
    private const FILE_FLAGS_AND_ATTRIBUTES AsItself = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;

    public static string Long(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    internal static SafeFileHandle OpenAsItself(string path, uint access, FILE_SHARE_MODE share = ShareAll) =>
        PInvoke.CreateFile(Long(path), access, share, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, AsItself, null);

    // ---- Flags --------------------------------------------------------------------------------------------------

    private const uint Reparse = 0x400, Offline = 0x1000, RecallOnOpen = 0x40000, RecallOnData = 0x400000;

    /// <summary>Reparse points that are not links: cloud files, compressed system files, Store app starters. Any other is treated as a link.</summary>
    private static bool IsLinkTag(uint tag) =>
        !((tag & 0xFFFF0FFF) == 0x9000001A || tag is 0x8000001B or 0x80000017 or 0x80000013 or 0x80000021);

    private static FileFlags Flags(uint attributes, uint tag, uint links = 1)
    {
        var f = FileFlags.None;
        if ((attributes & Reparse) != 0 && IsLinkTag(tag)) f |= FileFlags.Link;
        if ((attributes & (Offline | RecallOnOpen | RecallOnData)) != 0) f |= FileFlags.CloudOnly;
        if ((attributes & 0x4) != 0) f |= FileFlags.System;
        if ((attributes & 0x2) != 0) f |= FileFlags.Hidden;
        if ((attributes & 0x1) != 0) f |= FileFlags.ReadOnly;
        if (links > 1) f |= FileFlags.HardLinked;
        return f;
    }

    private static string Id(byte* id)
    {
        ulong low = *(ulong*)id, high = *(ulong*)(id + 8);
        return high == 0 ? low.ToString("x") : $"{high:x}{low:x16}";
    }

    private static DateTime Time(long t) => t <= 0 ? DateTime.UnixEpoch : DateTime.FromFileTimeUtc(t);

    // ---- One item -----------------------------------------------------------------------------------------------

    public Presence Exists(string path)
    {
        if (WinPath.Normalize(path) is not { } plain) return Attributes(path, out _) ? Presence.Found : Presence.Unknown;
        if (!isFixedDrive(plain[..3])) return Presence.Unknown;
        if (Attributes(plain, out var error)) return Presence.Found;
        if (error is not (WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND)) return Presence.Unknown;
        // Missing for certain only if the nearest folder that exists is a real one. A link may lead to an unplugged drive.
        for (var p = WinPath.Parent(plain); p is not null; p = WinPath.Parent(p))
        {
            if (Attributes(p, out error)) return Stat(p) is { IsLink: false } ? Presence.Missing : Presence.Unknown;
            if (error is not (WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND)) return Presence.Unknown;
        }
        return Presence.Unknown;
    }

    private static bool Attributes(string path, out WIN32_ERROR error)
    {
        var a = PInvoke.GetFileAttributes(Long(path));
        error = a == uint.MaxValue ? (WIN32_ERROR)Marshal.GetLastPInvokeError() : 0;
        return a != uint.MaxValue;
    }

    public FileEntry? Stat(string path)
    {
        using var h = OpenAsItself(path, ReadAttributes);
        return h.IsInvalid ? Peek(path) : Stat(h, path);
    }

    /// <summary>The details of an open handle, so nobody can swap the item between looking and acting.</summary>
    public static FileEntry? Stat(SafeFileHandle h, string path)
    {
        FILE_BASIC_INFO basic; FILE_STANDARD_INFO standard; FILE_ATTRIBUTE_TAG_INFO tag; FILE_ID_INFO id;
        var raw = (HANDLE)h.DangerousGetHandle();
        if (!PInvoke.GetFileInformationByHandleEx(raw, FILE_INFO_BY_HANDLE_CLASS.FileBasicInfo, &basic, (uint)sizeof(FILE_BASIC_INFO))) return null;
        if (!PInvoke.GetFileInformationByHandleEx(raw, FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo, &standard, (uint)sizeof(FILE_STANDARD_INFO))) return null;
        if (!PInvoke.GetFileInformationByHandleEx(raw, FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo, &tag, (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO))) return null;
        var hasId = PInvoke.GetFileInformationByHandleEx(raw, FILE_INFO_BY_HANDLE_CLASS.FileIdInfo, &id, (uint)sizeof(FILE_ID_INFO));
        GC.KeepAlive(h);
        var folder = (basic.FileAttributes & 0x10) != 0;
        return new FileEntry(path, folder, folder ? 0 : standard.EndOfFile, Time(basic.CreationTime), Time(basic.LastWriteTime),
            Flags(basic.FileAttributes, tag.ReparseTag, folder ? 1 : standard.NumberOfLinks), hasId ? Id((byte*)&id.FileId) : null);
    }

    /// <summary>For files that nobody may open, such as hiberfil.sys: what the folder says about them.</summary>
    private static FileEntry? Peek(string path)
    {
        if (WinPath.IsRoot(path) || path.Contains('*') || path.Contains('?')) return null;
        using var h = PInvoke.FindFirstFile(Long(path), out var d);
        if (h.IsInvalid) return null;
        static long L(uint hi, uint lo) => (long)(((ulong)hi << 32) | lo);
        static long T(System.Runtime.InteropServices.ComTypes.FILETIME t) => L((uint)t.dwHighDateTime, (uint)t.dwLowDateTime);
        var folder = (d.dwFileAttributes & 0x10) != 0;
        return new FileEntry(path, folder, folder ? 0 : L(d.nFileSizeHigh, d.nFileSizeLow), Time(T(d.ftCreationTime)), Time(T(d.ftLastWriteTime)), Flags(d.dwFileAttributes, d.dwReserved0));
    }

    // ---- Listing ------------------------------------------------------------------------------------------------

    [ThreadStatic] private static byte[]? _buffer;

    public IReadOnlyList<FileEntry>? List(string folder)
    {
        using var h = OpenAsItself(folder, ListFolder | ReadAttributes);
        if (h.IsInvalid) return null;
        var raw = (HANDLE)h.DangerousGetHandle();
        FILE_ATTRIBUTE_TAG_INFO tag;
        if (!PInvoke.GetFileInformationByHandleEx(raw, FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo, &tag, (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO)) || (tag.FileAttributes & 0x10) == 0) return null;
        // A link is never entered, not even when someone asks for it directly.
        if ((tag.FileAttributes & Reparse) != 0 && IsLinkTag(tag.ReparseTag)) return null;

        var list = new List<FileEntry>();
        var buffer = _buffer ??= GC.AllocateUninitializedArray<byte>(128 * 1024, pinned: true);
        var prefix = folder[^1] == '\\' ? folder : folder + "\\";
        fixed (byte* start = buffer)
        {
            var first = true;
            while (true)
            {
                var kind = first ? FILE_INFO_BY_HANDLE_CLASS.FileIdExtdDirectoryRestartInfo : FILE_INFO_BY_HANDLE_CLASS.FileIdExtdDirectoryInfo;
                if (!PInvoke.GetFileInformationByHandleEx(raw, kind, start, (uint)buffer.Length))
                {
                    var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
                    if (error == WIN32_ERROR.ERROR_NO_MORE_FILES) break;
                    return first && error is WIN32_ERROR.ERROR_INVALID_PARAMETER or WIN32_ERROR.ERROR_NOT_SUPPORTED ? ListSlowly(folder) : null;
                }
                first = false;
                for (var p = start; ; p += *(uint*)p)
                {
                    var name = new ReadOnlySpan<char>(p + 88, (int)(*(uint*)(p + 60) / 2));
                    if (!name.SequenceEqual(".") && !name.SequenceEqual(".."))
                    {
                        var attributes = *(uint*)(p + 56);
                        var isFolder = (attributes & 0x10) != 0;
                        list.Add(new FileEntry(string.Concat(prefix, name), isFolder, isFolder ? 0 : *(long*)(p + 40), Time(*(long*)(p + 8)), Time(*(long*)(p + 24)), Flags(attributes, *(uint*)(p + 68)), Id(p + 72)));
                    }
                    if (*(uint*)p == 0) break;
                }
            }
        }
        GC.KeepAlive(h);
        return list;
    }

    /// <summary>For file systems without file IDs in their listings, such as exFAT.</summary>
    private IReadOnlyList<FileEntry>? ListSlowly(string folder)
    {
        try
        {
            var list = new List<FileEntry>();
            foreach (var name in Directory.EnumerateFileSystemEntries(Long(folder)))
            {
                if (Stat(WinPath.Combine(folder, WinPath.Name(name))) is not { } e) return null;
                list.Add(e);
            }
            return list;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- Content ------------------------------------------------------------------------------------------------

    public Stream? Open(string path)
    {
        // Look first: opening a cloud-only file would download it.
        if (Stat(path) is not { IsFolder: false, IsLink: false, IsCloudOnly: false }) return null;
        try { return new FileStream(Long(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
    }

    public byte[]? ReadHead(string path, int count) => Read(path, count, false);
    public byte[]? ReadTail(string path, int count) => Read(path, count, true);

    private byte[]? Read(string path, int count, bool tail)
    {
        try
        {
            using var s = Open(path);
            if (s is null) return null;
            var n = (int)Math.Min(count, s.Length);
            if (tail) s.Seek(-n, SeekOrigin.End);
            var b = new byte[n];
            return b[..s.ReadAtLeast(b, n, throwOnEndOfStream: false)];
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
    }

    public string? DownloadedFrom(string path)
    {
        try
        {
            using var s = new FileStream(Long(path) + ":Zone.Identifier", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var b = new byte[4096];
            var text = System.Text.Encoding.UTF8.GetString(b, 0, s.ReadAtLeast(b, b.Length, false));
            foreach (var key in new[] { "HostUrl=", "ReferrerUrl=" })
            {
                foreach (var line in text.Split('\n'))
                {
                    if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(line[key.Length..].Trim(), UriKind.Absolute, out var u) && u.Host.Length > 0) return u.Host;
                }
            }
            return null;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    public bool MayRemove(string path)
    {
        // Windows lets users delete shortcuts from the Start menu of all users, but not add any. An undo needs both rights.
        return Stat(path) is { } e && WinPath.Parent(e.Path) is { } home && May(path, 0x10000 /* DELETE */) && May(home, e.IsFolder ? 4u /* add a folder */ : 2u /* add a file */);

        // A program that has it open says nothing about rights. Any other error counts as a no.
        static bool May(string p, uint right)
        {
            using var h = OpenAsItself(p, right);
            return !h.IsInvalid || (WIN32_ERROR)Marshal.GetLastPInvokeError() == WIN32_ERROR.ERROR_SHARING_VIOLATION;
        }
    }

    public bool OnlyAdmins(string path)
    {
        if (Stat(path) is not { } top) return false;
        var found = false;
        // Level by level, so that many are asked at once. One file with rights of its own is enough: Windows then refuses the whole folder.
        for (IReadOnlyList<FileEntry> level = [top]; level.Count > 0 && !found;)
            level = [.. InParallel.Map(level, Inside).SelectMany(inside => inside)];
        return found;

        IReadOnlyList<FileEntry> Inside(FileEntry e)
        {
            if (Volatile.Read(ref found)) return [];
            using (var h = OpenAsItself(e.Path, 0x10000 /* DELETE */))
                if (h.IsInvalid && (WIN32_ERROR)Marshal.GetLastPInvokeError() == WIN32_ERROR.ERROR_ACCESS_DENIED) { Volatile.Write(ref found, true); return []; }
            return e is { IsFolder: true, IsLink: false } ? List(e.Path) ?? [] : [];
        }
    }

    public IReadOnlyList<string> OtherNames(string path)
    {
        var names = new List<string>();
        var buffer = new char[32_768];
        fixed (char* b = buffer)
        fixed (char* p = Long(path))
        {
            var length = (uint)buffer.Length;
            using var search = new FindCloseSafeHandle(PInvoke.FindFirstFileName(new PCWSTR(p), 0, &length, new PWSTR(b)), true);
            if (search.IsInvalid) return names;
            do
            {
                // Windows names them without the drive, because they are always on the same one.
                if (WinPath.Normalize(path[..2] + new string(b)) is { } name && !WinPath.Same(name, path)) names.Add(name);
                length = (uint)buffer.Length;
            }
            while (names.Count < 1000 && PInvoke.FindNextFileName((HANDLE)search.DangerousGetHandle(), &length, new PWSTR(b)));
        }
        return names;
    }

    /// <summary>
    /// Opens the file for a moment without sharing it. That fails when anyone else has it open. Programs are also asked for
    /// write access, because a running one refuses that. Nothing is written.
    /// </summary>
    public Presence InUse(string path)
    {
        if (Stat(path) is not { } e || e.IsCloudOnly) return Presence.Unknown;
        if (e.IsFolder) return Presence.Missing;
        var access = ReadData | (Policy.ProtectedTypes.IsProgram(path) && (e.Flags & FileFlags.ReadOnly) == 0 ? WriteData : 0);
        using var h = OpenAsItself(path, access, FILE_SHARE_MODE.FILE_SHARE_NONE);
        if (!h.IsInvalid) return Presence.Missing;
        return (WIN32_ERROR)Marshal.GetLastPInvokeError() switch
        {
            WIN32_ERROR.ERROR_SHARING_VIOLATION or WIN32_ERROR.ERROR_LOCK_VIOLATION or WIN32_ERROR.ERROR_USER_MAPPED_FILE => Presence.Found,
            _ => Presence.Unknown,
        };
    }
}
