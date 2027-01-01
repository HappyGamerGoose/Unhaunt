using System.Runtime.InteropServices;
using Cleaner.Core;
using Cleaner.Windows;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.UI.Shell;

namespace Cleaner.Executor;

/// <summary>
/// Changes to real files. Each item is opened as itself, its folder is held so nobody can swap it for a link, and both are
/// compared with what the scan saw. A refusal by the change guard stops the whole run.
/// </summary>
public sealed unsafe partial class RealHands(ChangeGuard guard, RealFiles files) : IHands
{
    private const uint Delete_ = 0x10000, ReadAttributes = 0x80, ListFolder = 0x1, Synchronize = 0x100000;
    private const FILE_FLAGS_AND_ATTRIBUTES AsItself = FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT;
    private const FILE_SHARE_MODE NoDelete = FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE;
    private const string Changed = "It changed after the scan";

    /// <summary>Test hook: called between the check and the change.</summary>
    internal Action<string>? BetweenCheckAndChange { get; set; }

    // ---- Store apps ---------------------------------------------------------------------------------------------

    public HandResult RemovePackage(string fullName)
    {
        guard.DemandSystem();
        try
        {
            var removal = new global::Windows.Management.Deployment.PackageManager().RemovePackageAsync(fullName);
            using var ended = new ManualResetEventSlim();
            removal.Completed = (_, _) => ended.Set();
            ended.Wait();
            if (removal.Status == global::Windows.Foundation.AsyncStatus.Completed) return HandResult.Ok();
            var why = removal.Status == global::Windows.Foundation.AsyncStatus.Error ? removal.GetResults().ErrorText : null;
            return HandResult.Fail(string.IsNullOrWhiteSpace(why) ? removal.ErrorCode?.Message ?? "Windows gave no reason" : why.Trim());
        }
        catch (Exception x) { return HandResult.Fail(x.Message.Trim()); }
    }

    // ---- Opening and comparing ----------------------------------------------------------------------------------

    private static SafeFileHandle Open(string path, uint access, FILE_SHARE_MODE share) =>
        PInvoke.CreateFile(RealFiles.Long(path), access, share, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, AsItself, null);

    /// <summary>Where a handle really is. Different from the asked path when any folder on the way is a link.</summary>
    private static bool IsAt(SafeFileHandle h, string path)
    {
        var buffer = new char[1024];
        uint n;
        fixed (char* b = buffer) n = PInvoke.GetFinalPathNameByHandle((HANDLE)h.DangerousGetHandle(), new PWSTR(b), (uint)buffer.Length, 0);
        if (n > buffer.Length)
        {
            buffer = new char[n + 1];
            fixed (char* b = buffer) n = PInvoke.GetFinalPathNameByHandle((HANDLE)h.DangerousGetHandle(), new PWSTR(b), (uint)buffer.Length, 0);
        }
        GC.KeepAlive(h);
        return n > 0 && n < buffer.Length && new string(buffer, 0, (int)n).Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Same(FileEntry now, FileEntry seen) =>
        now.IsFolder == seen.IsFolder && now.Size == seen.Size && now.ChangedUtc == seen.ChangedUtc && (seen.FileId is null || now.FileId == seen.FileId);

    /// <summary>Opens a folder so that it cannot be renamed, removed or swapped while the handle lives. Null if it is not where it says.</summary>
    internal static SafeFileHandle? Hold(string folder)
    {
        var h = Open(folder, ListFolder | ReadAttributes, NoDelete);
        if (!h.IsInvalid && RealFiles.Stat(h, folder) is { IsFolder: true, IsLink: false } && IsAt(h, folder)) return h;
        h.Dispose();
        return null;
    }

    private sealed class Held : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle?> _folders = new(StringComparer.OrdinalIgnoreCase);
        public bool Hold(string folder) => (_folders.TryGetValue(folder, out var h) ? h : _folders[folder] = RealHands.Hold(folder)) is not null;
        /// <summary>For several threads at once, after all folders are held.</summary>
        public bool Has(string folder) => _folders.GetValueOrDefault(folder) is not null;
        public void Dispose() { foreach (var h in _folders.Values) h?.Dispose(); }
    }

    private static string Folder(string path) => path.LastIndexOf('\\') is var cut and > 2 ? path[..cut] : path[..3];

    /// <summary>The guard only understands names Windows can open. For the others it checks the folder they are in.</summary>
    private void Demand(string path) => guard.DemandPath(WinPath.Normalize(path) ?? (WinPath.Normalize(Folder(path)) is { } f ? WinPath.Combine(f, "x") : null));

    private static string Why() => (WIN32_ERROR)Marshal.GetLastPInvokeError() switch
    {
        WIN32_ERROR.ERROR_SHARING_VIOLATION or WIN32_ERROR.ERROR_LOCK_VIOLATION or WIN32_ERROR.ERROR_USER_MAPPED_FILE => "A program has it open",
        WIN32_ERROR.ERROR_ACCESS_DENIED => "Windows did not allow it",
        WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND => "It is no longer there",
        WIN32_ERROR.ERROR_ALREADY_EXISTS or WIN32_ERROR.ERROR_FILE_EXISTS => "The place is taken",
        var e => $"Windows answered {e}",
    };

    // ---- Recycle ------------------------------------------------------------------------------------------------

    public IReadOnlyList<HandResult> Recycle(IReadOnlyList<FileEntry> seen, CancellationToken stop)
    {
        foreach (var s in seen) Demand(s.Path);
        var results = new HandResult[seen.Count];
        using var held = new Held();
        foreach (var folder in seen.Select(s => Folder(s.Path)).Distinct(StringComparer.OrdinalIgnoreCase)) held.Hold(folder);
        var wrong = InParallel.Map(seen, s =>
        {
            if (WinPath.Normalize(s.Path) is null || s.Path.Length >= 259) return HandResult.Skip("The Recycle Bin cannot take a name this long");
            if (!held.Has(Folder(s.Path))) return HandResult.Skip("Its folder is not where it was");
            using var h = Open(s.Path, ReadAttributes, NoDelete | FILE_SHARE_MODE.FILE_SHARE_DELETE);
            if (h.IsInvalid) return HandResult.Skip(Why());
            return RealFiles.Stat(h, s.Path) is not { IsLink: false, IsCloudOnly: false } now || !Same(now, s) || !IsAt(h, s.Path) ? HandResult.Skip(Changed) : null;
        });
        var queue = new List<int>();
        for (var i = 0; i < seen.Count; i++) if (wrong[i] is { } why) results[i] = why; else queue.Add(i);
        if (queue.Count == 0) return results;

        foreach (var i in queue) BetweenCheckAndChange?.Invoke(seen[i].Path);
        var moved = UntilAnswered([.. queue.Select(i => seen[i].Path)], paths => SideBySide(paths, stop), stop);
        var places = InParallel.Map(queue, i => moved.TryGetValue(seen[i].Path, out var a) && a is { Done: true, Place: { } place } ? files.Stat(place)?.FileId : null);
        var at = 0;
        foreach (var i in queue)
        {
            var s = seen[i];
            var id = places[at++];
            if (!moved.TryGetValue(s.Path, out var answer)) { results[i] = HandResult.Skip("Windows did not get to it"); continue; }
            if (ReferenceEquals(answer, NoPlace)) { answer = WithoutPlace(s); id = answer.Done ? files.Stat(answer.Place!)?.FileId : null; }
            if (!answer.Done) { results[i] = answer; continue; }
            // The bin must hold the very thing the scan saw. If somebody swapped it in the last instant, it goes straight back.
            if (s.FileId is not null && id is not null && id != s.FileId)
            {
                var back = MoveBack(answer.Place!, s.Path, s.Path);
                results[i] = back.Done ? HandResult.Skip(Changed) : new HandResult(HandState.Done, answer.Place, Changed);
                continue;
            }
            results[i] = answer;
        }
        return results;
    }

    /// <summary>Windows said yes, but not where in the bin it is now.</summary>
    private static readonly HandResult NoPlace = HandResult.Fail("Windows removed it without the Recycle Bin");

    /// <summary>Windows also says yes when it left something alone. So the disk is asked what became of it.</summary>
    internal HandResult WithoutPlace(FileEntry seen)
    {
        if (files.Stat(seen.Path) is { } now && (seen.FileId is null || now.FileId == seen.FileId)) return HandResult.Skip("Windows left it where it is. A program may be using it");
        return FindInBin(seen.Path, DateTime.UtcNow.AddMinutes(-10)) is { } place ? HandResult.Ok(place) : NoPlace;
    }

    /// <summary>One item that does not fit in the bin ends the whole operation. The others are no worse for it, so they get another.</summary>
    internal static Dictionary<string, HandResult> UntilAnswered(IReadOnlyList<string> paths, Func<IReadOnlyList<string>, Dictionary<string, HandResult>> shell, CancellationToken stop)
    {
        var all = shell(paths);
        while (!stop.IsCancellationRequested)
        {
            var left = paths.Where(p => !all.ContainsKey(p)).ToList();
            if (left.Count == 0 || left.Count == paths.Count) break;
            paths = left;
            foreach (var (path, answer) in shell(left)) all.TryAdd(path, answer);
        }
        return all;
    }

    /// <summary>Windows computes for some milliseconds on each file, on one thread. So a long list goes in two parts at once. More would only wait for each other.</summary>
    private static Dictionary<string, HandResult> SideBySide(IReadOnlyList<string> paths, CancellationToken stop)
    {
        const int parts = 2;
        if (paths.Count < 24) return Shell(paths, stop);
        var results = new Dictionary<string, HandResult>[parts];
        Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = parts }, n =>
            results[n] = Shell([.. paths.Skip(n * paths.Count / parts).Take((n + 1) * paths.Count / parts - n * paths.Count / parts)], stop));
        foreach (var (path, answer) in results[1]) results[0].TryAdd(path, answer);
        return results[0];
    }

    private static Dictionary<string, HandResult> Shell(IReadOnlyList<string> paths, CancellationToken stop)
    {
        var results = new Dictionary<string, HandResult>(StringComparer.OrdinalIgnoreCase);
        Exception? error = null;
        // The shell's file operations need a thread of their own kind.
        var thread = new Thread(() =>
        {
            try
            {
                var op = (IFileOperation)new FileOperation();
                try
                {
                    // WANTNUKEWARNING and the sink together make sure nothing is destroyed instead of recycled.
                    // NO_CONNECTED_ELEMENTS: without it, Windows also takes "page_files" when "page.htm" goes.
                    op.SetOperationFlags(FILEOPERATION_FLAGS.FOF_NOCONFIRMATION | FILEOPERATION_FLAGS.FOF_SILENT | FILEOPERATION_FLAGS.FOF_NOERRORUI
                        | FILEOPERATION_FLAGS.FOF_WANTNUKEWARNING | FILEOPERATION_FLAGS.FOFX_RECYCLEONDELETE | FILEOPERATION_FLAGS.FOF_NO_CONNECTED_ELEMENTS);
                    var sink = new Sink(results, stop);
                    IShellItem? folder = null;
                    var at = "";
                    foreach (var path in paths)
                    {
                        // To find a whole path, Windows starts at the desktop each time. Most files lie in the folder of the one before.
                        if (!at.Equals(at = Folder(path), StringComparison.OrdinalIgnoreCase)) folder = Find(at);
                        var item = folder is null ? null : Find(WinPath.Name(path), folder);
                        // Whatever the short way finds must be the very path that was asked for. Otherwise the long way is taken.
                        if (item is null || !path.Equals(Sink.NameOf(item), StringComparison.OrdinalIgnoreCase)) item = Find(path);
                        if (item is null) { results[path] = HandResult.Skip("Windows could not open it"); continue; }
                        op.DeleteItem(item, sink);
                    }
                    try { op.PerformOperations(); }
                    catch (COMException) { } // per-item answers are in the sink
                }
                finally { Marshal.FinalReleaseComObject(op); }
            }
            catch (Exception x) { error = x; }
        }) { IsBackground = true, Name = "Recycle" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) foreach (var p in paths) results.TryAdd(p, HandResult.Fail(error.Message));
        return results;
    }

    /// <summary>A whole path, or a name inside a folder that was found before.</summary>
    private static IShellItem? Find(string name, IShellItem? folder = null)
    {
        var kind = typeof(IShellItem).GUID;
        object item;
        HRESULT found;
        fixed (char* p = name) found = folder is null ? PInvoke.SHCreateItemFromParsingName(new PCWSTR(p), null, &kind, out item) : PInvoke.SHCreateItemFromRelativeName(folder, new PCWSTR(p), null, &kind, out item);
        return found.Failed ? null : (IShellItem)item;
    }

    private sealed class Sink(Dictionary<string, HandResult> results, CancellationToken stop) : IFileOperationProgressSink
    {
        private const int Abort = unchecked((int)0x80004004);
        private const uint RecycleIfPossible = 0x80;

        public static string? NameOf(IShellItem? item)
        {
            if (item is null) return null;
            PWSTR name;
            try { item.GetDisplayName(SIGDN.SIGDN_DESKTOPABSOLUTEPARSING, &name); } catch (COMException) { return null; }
            var s = name.ToString();
            Marshal.FreeCoTaskMem((IntPtr)name.Value);
            return s;
        }

        public void PreDeleteItem(uint flags, IShellItem item)
        {
            if (stop.IsCancellationRequested) throw new COMException("Stopped", Abort);
            // Without this flag Windows is about to destroy the item, because the bin cannot take it.
            if ((flags & RecycleIfPossible) != 0) return;
            if (NameOf(item) is { } path) results[path] = HandResult.Skip("It does not fit in the Recycle Bin");
            throw new COMException("Would be destroyed", Abort);
        }

        public void PostDeleteItem(uint flags, IShellItem item, HRESULT result, IShellItem created)
        {
            if (NameOf(item) is not { } path || results.ContainsKey(path)) return;
            var place = NameOf(created);
            results[path] = result.Failed ? HandResult.Skip(result.Value switch
                {
                    _ when result == HRESULT.COPYENGINE_E_SHARING_VIOLATION_SRC || result == HRESULT.COPYENGINE_E_SHARING_VIOLATION_DEST => "A program has it open",
                    _ when result == HRESULT.COPYENGINE_E_ACCESS_DENIED_SRC || result == HRESULT.COPYENGINE_E_ACCESS_DENIED_DEST => "Windows did not allow it",
                    unchecked((int)0x80070020) => "A program has it open",
                    unchecked((int)0x80070005) => "Windows did not allow it",
                    _ => $"Windows answered {result.Value:x}",
                })
                : place is null ? NoPlace : HandResult.Ok(place);
        }

        public void StartOperations() { }
        public void FinishOperations(HRESULT hrResult) { }
        public void PreRenameItem(uint dwFlags, IShellItem psiItem, PCWSTR pszNewName) { }
        public void PostRenameItem(uint dwFlags, IShellItem psiItem, PCWSTR pszNewName, HRESULT hrRename, IShellItem psiNewlyCreated) { }
        public void PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, PCWSTR pszNewName) { }
        public void PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, PCWSTR pszNewName, HRESULT hrMove, IShellItem psiNewlyCreated) { }
        public void PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, PCWSTR pszNewName) { }
        public void PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, PCWSTR pszNewName, HRESULT hrCopy, IShellItem psiNewlyCreated) { }
        public void PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, PCWSTR pszNewName) { }
        public void PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, PCWSTR pszNewName, PCWSTR pszTemplateName, uint dwFileAttributes, HRESULT hrNew, IShellItem psiNewItem) { }
        public void UpdateProgress(uint iWorkTotal, uint iWorkSoFar) { }
        public void ResetTimer() { }
        public void PauseTimer() { }
        public void ResumeTimer() { }
    }

    // ---- Delete for good, rename --------------------------------------------------------------------------------

    public IReadOnlyList<HandResult> Delete(IReadOnlyList<FileEntry> seen, CancellationToken stop)
    {
        foreach (var s in seen) Demand(s.Path);
        var results = new HandResult[seen.Count];
        Parallel.For(0, seen.Count, new ParallelOptions { MaxDegreeOfParallelism = InParallel.Workers }, i =>
        {
            results[i] = stop.IsCancellationRequested ? HandResult.Skip("Stopped before the end") : DeleteOne(seen[i]);
        });
        return results;
    }

    /// <summary>One handle does it all: it is the file that was compared, whatever happens to the path meanwhile.</summary>
    private HandResult DeleteOne(FileEntry s)
    {
        if (s.IsFolder) return HandResult.Skip("Only files are deleted at once");
        using var h = Open(s.Path, Delete_ | ReadAttributes, FILE_SHARE_MODE.FILE_SHARE_NONE);
        if (h.IsInvalid) return HandResult.Skip(Why());
        if (RealFiles.Stat(h, s.Path) is not { IsLink: false } now || !Same(now, s) || !IsAt(h, s.Path)) return HandResult.Skip(Changed);
        BetweenCheckAndChange?.Invoke(s.Path);
        return Remove(h) ? HandResult.Ok() : HandResult.Skip(Why());
    }

    private static bool Remove(SafeFileHandle h)
    {
        var raw = (HANDLE)h.DangerousGetHandle();
        var ex = new FILE_DISPOSITION_INFO_EX { Flags = (FILE_DISPOSITION_INFO_EX_FLAGS)(0x1 | 0x2 | 0x10) }; // delete, at once, also when read-only
        if (PInvoke.SetFileInformationByHandle(raw, FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfoEx, &ex, (uint)sizeof(FILE_DISPOSITION_INFO_EX))) return true;
        if ((WIN32_ERROR)Marshal.GetLastPInvokeError() is not (WIN32_ERROR.ERROR_INVALID_PARAMETER or WIN32_ERROR.ERROR_NOT_SUPPORTED or WIN32_ERROR.ERROR_INVALID_FUNCTION)) return false;
        var old = new FILE_DISPOSITION_INFO { DeleteFile = true };
        return PInvoke.SetFileInformationByHandle(raw, FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfo, &old, (uint)sizeof(FILE_DISPOSITION_INFO));
    }

    /// <summary>Renames an open item. Windows itself refuses if the new name exists.</summary>
    private static bool MoveTo(SafeFileHandle h, string to)
    {
        var name = RealFiles.Long(to);
        var buffer = new byte[20 + name.Length * 2 + 2]; // flags 0..8, folder handle 8..16, length 16..20, name
        BitConverter.TryWriteBytes(buffer.AsSpan(16), name.Length * 2);
        MemoryMarshal.AsBytes(name.AsSpan()).CopyTo(buffer.AsSpan(20));
        fixed (byte* b = buffer) return PInvoke.SetFileInformationByHandle((HANDLE)h.DangerousGetHandle(), FILE_INFO_BY_HANDLE_CLASS.FileRenameInfo, b, (uint)buffer.Length);
    }

    public HandResult Rename(FileEntry seen, string newPath)
    {
        Demand(seen.Path);
        Demand(newPath);
        if (!Folder(seen.Path).Equals(Folder(newPath), StringComparison.OrdinalIgnoreCase)) return HandResult.Fail("A repair may not move a file");
        using var held = new Held();
        if (!held.Hold(Folder(seen.Path))) return HandResult.Skip("Its folder is not where it was");
        using var h = Open(seen.Path, Delete_ | ReadAttributes | Synchronize, NoDelete);
        if (h.IsInvalid) return HandResult.Skip(Why());
        if (RealFiles.Stat(h, seen.Path) is not { IsLink: false, IsFolder: false } now || !Same(now, seen)) return HandResult.Skip(Changed);
        BetweenCheckAndChange?.Invoke(seen.Path);
        return MoveTo(h, newPath) ? HandResult.Ok(newPath) : HandResult.Skip(Why());
    }

    // ---- Out of the bin -----------------------------------------------------------------------------------------

    /// <summary>Only something that the bin itself says came from <paramref name="original"/>, and only if the guard allows that place.</summary>
    private string DemandFromBin(string binPath, string original)
    {
        guard.DemandPath(original);
        if (RecycleBin.InfoFile(binPath) is not { } info || RecycleBin.ReadInfo(info) is not { } i || !i.Original.Equals(original, StringComparison.OrdinalIgnoreCase))
            throw new ChangeRefusedException("The Recycle Bin does not say this came from there, so it was left alone.");
        return info;
    }

    public HandResult MoveBack(string binPath, string original, string to)
    {
        guard.DemandPath(to);
        var info = DemandFromBin(binPath, original);
        if (!WinPath.Same(Folder(original), Folder(to))) return HandResult.Fail("It can only go back to where it was");
        if (!MakeFolder(Folder(to))) return HandResult.Fail("Its old folder is gone and could not be made again");
        using var held = new Held();
        if (!held.Hold(Folder(to))) return HandResult.Fail("Its old folder is now a link");
        using (var h = Open(binPath, Delete_ | ReadAttributes | Synchronize, NoDelete | FILE_SHARE_MODE.FILE_SHARE_DELETE))
        {
            if (h.IsInvalid) return HandResult.Fail(Why());
            BetweenCheckAndChange?.Invoke(binPath);
            if (!MoveTo(h, to)) return HandResult.Fail(Why());
        }
        using (var h = Open(info, Delete_ | ReadAttributes, NoDelete | FILE_SHARE_MODE.FILE_SHARE_DELETE)) if (!h.IsInvalid) Remove(h);
        Inherit(to, files.Stat(to) is { IsFolder: true });
        Refresh(to);
        return HandResult.Ok(to);
    }

    private bool MakeFolder(string folder)
    {
        if (files.Stat(folder) is { } e) return e is { IsFolder: true, IsLink: false };
        if (WinPath.Depth(folder) < 2 || !MakeFolder(Folder(folder))) return false;
        guard.DemandPath(folder);
        try { Directory.CreateDirectory(RealFiles.Long(folder)); return true; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return false; }
    }

    [LibraryImport("shell32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void SHUpdateRecycleBinIcon();

    private static void Refresh(string path)
    {
        fixed (char* p = Folder(path)) PInvoke.SHChangeNotify(SHCNE_ID.SHCNE_UPDATEDIR, SHCNF_FLAGS.SHCNF_PATHW, p, null);
        SHUpdateRecycleBinIcon();
    }

    public string? FindInBin(string original, DateTime since) => RecycleBin.Find(files, original, since);

    public HandResult Purge(string binPath, string original)
    {
        var info = DemandFromBin(binPath, original);
        if (!Tree(binPath, 0)) return HandResult.Fail(Why());
        using (var h = Open(info, Delete_ | ReadAttributes, NoDelete | FILE_SHARE_MODE.FILE_SHARE_DELETE)) if (!h.IsInvalid) Remove(h);
        return HandResult.Ok();
    }

    public bool ManyAtOnce => true;
    public void BinChanged() => SHUpdateRecycleBinIcon();

    /// <summary>Deletes what is inside, then itself. A link is removed as a link, and what it points at is never seen.</summary>
    private bool Tree(string path, int depth)
    {
        if (depth > 100 || files.Stat(path) is not { } e) return false;
        if (e is { IsFolder: true, IsLink: false })
        {
            if (files.List(path) is not { } children) return false;
            foreach (var c in children) if (!Tree(c.Path, depth + 1)) return false;
        }
        using var h = Open(path, Delete_ | ReadAttributes, NoDelete | FILE_SHARE_MODE.FILE_SHARE_DELETE);
        return !h.IsInvalid && IsAt(h, path) && Remove(h);
    }

    // ---- Shortcuts ----------------------------------------------------------------------------------------------

    public HandResult Repoint(FileEntry seen, string newTarget)
    {
        guard.DemandPath(seen.Path);
        if (WinPath.Extension(seen.Path) != ".lnk") return HandResult.Fail("This is not a shortcut");
        using var held = new Held();
        if (!held.Hold(Folder(seen.Path))) return HandResult.Skip("Its folder is not where it was");
        if (files.Stat(seen.Path) is not { IsLink: false } now || !Same(now, seen)) return HandResult.Skip(Changed);
        try
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                var file = (global::Windows.Win32.System.Com.IPersistFile)link;
                file.Load(seen.Path, global::Windows.Win32.System.Com.STGM.STGM_READWRITE);
                link.SetPath(newTarget);
                link.SetWorkingDirectory(Folder(newTarget));
                file.Save(seen.Path, true);
            }
            finally { Marshal.FinalReleaseComObject(link); }
            return HandResult.Ok(seen.Path);
        }
        catch (Exception x) when (x is COMException or IOException or UnauthorizedAccessException) { return HandResult.Fail(x.Message); }
    }

    public HandResult PutBack(string path, byte[] expected, byte[] content)
    {
        guard.DemandPath(path);
        if (WinPath.Extension(path) != ".lnk") return HandResult.Fail("This is not a shortcut");
        using var held = new Held();
        if (!held.Hold(Folder(path))) return HandResult.Skip("Its folder is not where it was");
        if (files.Stat(path) is not { IsLink: false, IsFolder: false }) return HandResult.Fail("The shortcut is gone");
        try
        {
            using var s = new FileStream(RealFiles.Long(path), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var now = new byte[Math.Min(s.Length, expected.Length + 1)];
            s.ReadExactly(now);
            if (!now.AsSpan().SequenceEqual(expected)) return HandResult.Fail("Something else changed the shortcut since");
            s.Position = 0;
            s.Write(content);
            s.SetLength(content.Length);
            s.Flush(true);
            return HandResult.Ok(path);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return HandResult.Fail(x.Message); }
    }
}
