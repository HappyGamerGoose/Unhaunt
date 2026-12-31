using System.Security.Principal;
using System.Text;
using Cleaner.Core;
using Windows.Win32;
using Windows.Win32.UI.Shell;

namespace Cleaner.Windows;

/// <summary>Reads the Recycle Bin: where it is, how big it may get, and what lay where. Read only.</summary>
public static unsafe class RecycleBin
{
    private static readonly string Sid = WindowsIdentity.GetCurrent().User!.Value;

    public static string Folder(string root) => $@"{root[..2]}\$Recycle.Bin\{Sid}";

    /// <summary>The bin keeps two files per item: $R… is the item, $I… says where it came from.</summary>
    public static string? InfoFile(string binPath)
    {
        if (WinPath.Normalize(binPath) is not { } p || WinPath.Parent(p) is not { } folder || !WinPath.Same(folder, Folder(p))) return null;
        var name = WinPath.Name(p);
        return name.Length > 2 && name.StartsWith("$R", StringComparison.OrdinalIgnoreCase) ? WinPath.Combine(folder, "$I" + name[2..]) : null;
    }

    public static (string Original, DateTime Deleted, long Size)? ReadInfo(string infoFile)
    {
        try
        {
            using var s = new FileStream(RealFiles.Long(infoFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var b = new byte[Math.Min(s.Length, 70_000)];
            s.ReadExactly(b);
            if (b.Length < 28) return null;
            var version = BitConverter.ToInt64(b, 0);
            var name = version == 1 ? Encoding.Unicode.GetString(b, 24, Math.Min(520, b.Length - 24)) : Encoding.Unicode.GetString(b, 28, Math.Min(BitConverter.ToInt32(b, 24) * 2, b.Length - 28));
            var end = name.IndexOf('\0');
            return (end < 0 ? name : name[..end], DateTime.FromFileTimeUtc(BitConverter.ToInt64(b, 16)), BitConverter.ToInt64(b, 8));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException or OverflowException) { return null; }
    }

    /// <summary>The newest thing in the bin that came from this place, not older than <paramref name="since"/>.</summary>
    public static string? Find(IFiles files, string original, DateTime since)
    {
        var folder = Folder(original);
        string? best = null;
        var when = since;
        foreach (var e in files.List(folder) ?? [])
        {
            var name = WinPath.Name(e.Path);
            if (!name.StartsWith("$I", StringComparison.OrdinalIgnoreCase) || e.ChangedUtc < since.AddDays(-1) || ReadInfo(e.Path) is not { } info) continue;
            var item = WinPath.Combine(folder, "$R" + name[2..]);
            if (info.Deleted < when || !info.Original.Equals(original, StringComparison.OrdinalIgnoreCase) || files.Exists(item) != Presence.Found) continue;
            (best, when) = (item, info.Deleted);
        }
        return best;
    }

    /// <summary>Its size limit minus what is in it now. Null when Windows does not say, zero when the bin is switched off.</summary>
    public static long? Room(IRegistry registry, string root)
    {
        const string bin = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
        foreach (var hive in new[] { "HKCU", "HKLM" })
        {
            if (registry.Open(hive + @"\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer") is not { } policy) continue;
            if (policy.Value("NoRecycleFiles")?.Number == 1 || policy.Value("RecycleBinSize")?.Number == 0) return 0;
        }
        var buffer = new char[60];
        fixed (char* b = buffer) if (!PInvoke.GetVolumeNameForVolumeMountPoint(root, buffer)) return null;
        var volume = new string(buffer).TrimEnd('\0'); // \\?\Volume{guid}\
        var guid = volume[volume.IndexOf('{')..(volume.IndexOf('}') + 1)];
        if (registry.Open($@"{bin}\Volume\{guid}") is not { } settings) return null;
        if (settings.Value("NukeOnDelete")?.Number == 1) return 0;
        if (settings.Value("MaxCapacity")?.Number is not { } megabytes) return null;
        var info = new SHQUERYRBINFO { cbSize = (uint)sizeof(SHQUERYRBINFO) };
        if (PInvoke.SHQueryRecycleBin(root, ref info).Failed) return null;
        return Math.Max(0, (long)(uint)megabytes * 1024 * 1024 - info.i64Size);
    }
}
