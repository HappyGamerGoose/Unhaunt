using Cleaner.Core;

namespace Cleaner.Policy;

/// <summary>Protected places on disk. Built once per scan from the known folders and the user's "never touch" list.</summary>
public sealed class Places
{
    private readonly KnownFolders _f;
    private readonly string[] _known;
    private readonly string[] _blocked;
    private readonly string[] _never;
    private readonly string[] _browsers;
    private readonly (string Folder, string App)[] _uploads;

    public KnownFolders Folders => _f;

    public Places(KnownFolders folders, IEnumerable<string>? neverTouch = null)
    {
        _f = folders;
        _known = [.. folders.All().Append(WinPath.Combine(folders.Profile, "AppData")).Select(WinPath.Normalize).OfType<string>()];
        _never = [.. (neverTouch ?? []).Select(WinPath.Normalize).OfType<string>()];
        var root = folders.SystemDrive;
        string?[] blocked =
        [
            WinPath.Combine(folders.ProgramFiles, "Common Files"),
            WinPath.Combine(folders.ProgramFiles, "WindowsApps"),
            WinPath.Combine(folders.ProgramFiles, "ModifiableWindowsApps"),
            WinPath.Combine(folders.ProgramFiles, "Windows Defender"),
            WinPath.Combine(folders.ProgramFiles, "WindowsPowerShell"),
            folders.ProgramFilesX86 is { } x86 ? WinPath.Combine(x86, "Common Files") : null,
            WinPath.Combine(folders.ProgramData, "Microsoft"),
            WinPath.Combine(folders.ProgramData, "Package Cache"),
            WinPath.Combine(folders.ProgramData, "Packages"),
            root + "Recovery", root + "Boot", root + "EFI", root + "$WinREAgent", root + "System Volume Information",
            root + "$Recycle.Bin", root + "Windows.old", root + "$Windows.~BT", root + "$Windows.~WS", root + "$SysReset",
            root + "pagefile.sys", root + "swapfile.sys", root + "hiberfil.sys", root + "bootmgr", root + "BOOTNXT", root + "BOOTSECT.BAK",
            root + "DumpStack.log", root + "DumpStack.log.tmp", root + "MSOCache", root + "PerfLogs",
            WinPath.Combine(folders.Local, @"Microsoft\Credentials"), WinPath.Combine(folders.Local, @"Microsoft\Vault"),
            WinPath.Combine(folders.Local, @"Microsoft\Outlook"), WinPath.Combine(folders.Roaming, @"Microsoft\Credentials"),
            WinPath.Combine(folders.Roaming, @"Microsoft\Protect"), WinPath.Combine(folders.Roaming, @"Microsoft\Crypto"),
            WinPath.Combine(folders.Roaming, @"Microsoft\SystemCertificates"), WinPath.Combine(folders.Roaming, @"Microsoft\Vault"),
        ];
        _blocked = [.. blocked.OfType<string>()];
        _uploads =
        [
            (WinPath.Combine(folders.Local, @"Google\DriveFS"), "Google Drive"), (WinPath.Combine(folders.Local, "Dropbox"), "Dropbox"),
            (WinPath.Combine(folders.Local, "Box"), "Box"), (WinPath.Combine(folders.Local, "pCloud"), "pCloud"),
        ];
        _browsers =
        [
            WinPath.Combine(folders.Local, @"Google\Chrome"), WinPath.Combine(folders.Local, @"Google\Chrome Beta"), WinPath.Combine(folders.Local, @"Google\Chrome SxS"),
            WinPath.Combine(folders.Local, @"Microsoft\Edge"), WinPath.Combine(folders.Local, @"Microsoft\Edge Beta"), WinPath.Combine(folders.Local, @"Microsoft\EdgeWebView"),
            WinPath.Combine(folders.Local, "BraveSoftware"), WinPath.Combine(folders.Local, "Vivaldi"), WinPath.Combine(folders.Local, "Chromium"),
            WinPath.Combine(folders.Local, "Thorium"), WinPath.Combine(folders.Local, @"Yandex\YandexBrowser"),
            WinPath.Combine(folders.Local, "Opera Software"), WinPath.Combine(folders.Roaming, "Opera Software"),
            WinPath.Combine(folders.Local, "Mozilla"), WinPath.Combine(folders.Roaming, "Mozilla"),
            WinPath.Combine(folders.Roaming, "librewolf"), WinPath.Combine(folders.Local, "librewolf"),
            WinPath.Combine(folders.Roaming, "Waterfox"), WinPath.Combine(folders.Local, "Waterfox"),
            WinPath.Combine(folders.Roaming, "zen"), WinPath.Combine(folders.Local, "zen"),
        ];
    }

    /// <summary>Links Windows keeps for programs from the XP days. They all lead back into protected folders.</summary>
    private static readonly HashSet<string> OldLinks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Application Data", "Local Settings", "Documents and Settings", "My Documents", "My Pictures", "My Music", "My Videos", "All Users",
    };

    private static readonly HashSet<string> BrowserCaches = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "ShaderCache", "GrShaderCache", "GraphiteDawnCache", "DawnGraphiteCache", "DawnWebGPUCache",
        "DawnCache", "Media Cache", "cache2", "startupCache", "shader-cache", "jumpListCache", "thumbnails", "Crashpad",
    };

    private static readonly HashSet<string> BrowserData = new(StringComparer.OrdinalIgnoreCase)
    {
        "IndexedDB", "Service Worker", "Extensions", "Local Extension Settings", "Sync Extension Settings", "Local Storage", "Session Storage",
        "Sessions", "Network", "storage", "bookmarkbackups", "sessionstore-backups",
    };

    /// <summary>
    /// Why this path may never be removed for this reason, or null. Only a rule for caches or logs opens the few places
    /// where Windows and browsers mix junk with important data.
    /// </summary>
    public string? WhyProtected(string? raw, bool isFolder, Reason reason)
    {
        var path = WinPath.Normalize(raw);
        if (path is null) return "The path is not a plain local one";
        if (WinPath.IsRoot(path)) return "This is a whole drive";
        if (path.Split('\\').Any(OldLinks.Contains)) return "This is an old Windows link to another folder";
        foreach (var known in _known)
        {
            if (WinPath.IsSameOrInside(known, path)) return "Windows or this app needs this folder itself";
        }
        foreach (var never in _never)
        {
            if (WinPath.IsSameOrInside(path, never) || WinPath.IsInside(never, path)) return "You asked never to touch this folder";
        }
        if (_f.OwnFolder is { } own && WinPath.IsInside(path, own)) return "This belongs to Unhaunt itself";
        if (WinPath.IsInside(path, _f.Windows)) return "Files inside the Windows folder are only cleaned by Windows’ own tools";
        foreach (var b in _blocked)
        {
            if (WinPath.IsSameOrInside(path, b) || WinPath.IsInside(b, path)) return "Windows needs this place";
        }
        if (WinPath.IsInside(path, _f.Users) && !WinPath.IsInside(path, _f.Profile)) return "This belongs to another user of this PC";
        if (ProtectedTypes.ProtectedAnywhere(path) is { } type) return $"This is {type}";
        // It may call itself a cache, but a file changed without a connection waits in there for its upload, and nowhere else.
        foreach (var (folder, app) in _uploads)
        {
            if (WinPath.IsSameOrInside(path, folder) || WinPath.IsInside(folder, path)) return $"{app} keeps files here that may not be uploaded yet";
        }

        var byRule = reason is Reason.RebuildableCache or Reason.OldDiagnosticFile;
        // The signed rules know what they do, also where a package manager keeps its downloads.
        if (!byRule && ProtectedTypes.PartOfPackage(path) is { } package) return $"This is only a part of {package}. The rest would not work without it";
        foreach (var browser in _browsers)
        {
            if (WinPath.IsInside(browser, path)) return "This folder holds browser data";
            if (WinPath.IsSameOrInside(path, browser) && !(byRule && IsBrowserCache(path, browser))) return "This is browser data, not cache";
        }
        if (!byRule)
        {
            string[] owned = [WinPath.Combine(_f.Local, "Microsoft"), WinPath.Combine(_f.Roaming, "Microsoft"), WinPath.Combine(_f.LocalLow, "Microsoft"),
                WinPath.Combine(_f.Local, "Packages"), WinPath.Combine(_f.Local, @"Programs\Common")];
            if (owned.Any(o => WinPath.IsSameOrInside(path, o))) return "Windows and Store apps keep their data here";
        }
        return null;
    }

    private static bool IsBrowserCache(string path, string browser)
    {
        var parts = path[(browser.Length + 1)..].Split('\\');
        return parts.Any(BrowserCaches.Contains) && !parts.Any(BrowserData.Contains);
    }

    /// <summary>The first protected place a folder contains. The scanner asks this while it walks.</summary>
    public string? ProtectedInside(FileEntry entry, Reason reason)
    {
        if (ProtectedTypes.Protected(entry.Path) is { } type) return type;
        foreach (var never in _never)
        {
            if (WinPath.Same(entry.Path, never)) return "a folder you asked never to touch";
        }
        return null;
    }

    public bool InSyncFolder(string path) => _f.SyncFolders.Any(s => WinPath.IsSameOrInside(path, s));
    public bool IsPersonalPlace(string path) => _f.Personal().Any(p => WinPath.IsSameOrInside(path, p));

    /// <summary>Places where every picture and text file may be the user's own.</summary>
    public bool IsStrictPlace(string path) =>
        IsPersonalPlace(path) || WinPath.IsInside(path, _f.Downloads) || WinPath.IsInside(path, _f.Temp) || InSyncFolder(path)
        || (WinPath.IsInside(path, _f.Profile) && !WinPath.IsInside(path, WinPath.Combine(_f.Profile, "AppData")));

    public bool NeedsAdmin(string path) =>
        !WinPath.IsInside(path, _f.Profile) && !WinPath.IsInside(path, _f.Temp);
}
