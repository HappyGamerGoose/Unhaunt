using Cleaner.Core;

namespace Cleaner.Policy;

/// <summary>Protected file types ("Never removed") and personal files ("your call" at most), told apart by name.</summary>
public static class ProtectedTypes
{
    private static readonly HashSet<string> Vaults = Set(".kdbx", ".kdb", ".1pux", ".opvault", ".agilekeychain");
    private static readonly HashSet<string> KeyFiles = Set(".pfx", ".p12", ".ppk");
    private static readonly HashSet<string> KeyTexts = Set(".pem", ".key");
    private static readonly HashSet<string> Mail = Set(".pst", ".ost", ".mbox");
    private static readonly HashSet<string> Disks = Set(".vhd", ".vhdx", ".vmdk", ".vdi", ".qcow2", ".avhdx");
    private static readonly HashSet<string> SecretFolders = Set(".ssh", ".gnupg", ".password-store");
    private static readonly HashSet<string> WalletFolders = Set(
        "Exodus", "Electrum", "Ledger Live", "Bitcoin", "Litecoin", "Dogecoin", "Ethereum", "Monero", "bitmonero", "Zcash",
        "atomic", "Atomic Wallet", "Armory", "MultiBit", "MultiBitHD", "Coinomi", "Guarda", "Wasabi Wallet", "WalletWasabi",
        "Sparrow", "Trezor Suite", "@trezor", "Daedalus Mainnet", "Binance", "Jaxx", "com.liberty.jaxx");
    private static readonly HashSet<string> MailFolders = Set("Thunderbird", "eM Client", "The Bat!", "Mailbird", "Postbox");

    private static readonly HashSet<string> Documents = Set(
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".xls", ".xlsx", ".xlsm", ".xlsb", ".ppt", ".pptx", ".pptm", ".pdf", ".odt", ".ods", ".odp",
        ".odg", ".rtf", ".pages", ".numbers", ".keynote", ".tex", ".epub", ".one", ".onetoc2", ".vsdx", ".pub", ".msg", ".eml", ".ics", ".vcf", ".wps");
    private static readonly HashSet<string> PlainText = Set(".txt", ".md", ".csv", ".ipynb");
    private static readonly HashSet<string> Photos = Set(
        ".heic", ".heif", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf", ".psd", ".psb", ".xcf", ".kra", ".clip", ".procreate", ".afphoto");
    private static readonly HashSet<string> Pictures = Set(".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".svg");
    private static readonly HashSet<string> Media = Set(
        ".mp4", ".mov", ".mkv", ".avi", ".wmv", ".m4v", ".webm", ".mts", ".m2ts", ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".wma", ".aiff");
    private static readonly HashSet<string> Projects = Set(
        ".sln", ".slnx", ".csproj", ".vcxproj", ".uproject", ".unity", ".blend", ".aep", ".prproj", ".drp", ".veg", ".ai", ".indd", ".afdesign", ".afpub",
        ".als", ".flp", ".cpr", ".rpp", ".ptx", ".kdenlive", ".fig", ".sketch", ".dwg", ".dxf", ".f3d", ".skp", ".max", ".ma", ".mb", ".c4d", ".fcstd");
    private static readonly HashSet<string> Saves = Set(".sav", ".save", ".savegame", ".sl2", ".ess", ".fos", ".gvas", ".wld", ".plr", ".mcworld", ".rpgsave");
    private static readonly HashSet<string> SaveFolders = Set("Saves", "Save", "SaveGames", "Saved Games", "SaveGame", "SaveData", "savedata", "Savegames", "Profiles.sav");
    private static readonly HashSet<string> Databases = Set(
        ".db", ".db3", ".sqlite", ".sqlite3", ".sqlitedb", ".mdb", ".accdb", ".mdf", ".ldf", ".ndf", ".realm", ".sdf", ".fdb", ".gdb", ".ldb", ".kdb3");
    private static readonly HashSet<string> DatabaseFolders = Set("IndexedDB", "Local Storage", "databases", "leveldb");

    /// <summary>Package managers keep sample keys in these. Such a key is nobody's secret.</summary>
    private static readonly HashSet<string> PackageFolders = Set(
        "node_modules", "site-packages", "_cacache", "packages", ".nuget", "registry", "mod", "caches", "repository", "Cellar", "vendor", "cacert", "certifi");

    /// <summary>What a name alone proves, for files and folders alike. Null means nothing protected is visible.</summary>
    public static string? Protected(string path)
    {
        var name = WinPath.Name(path);
        if (SecretFolders.Contains(name)) return $"private keys ({name})";
        if (IsAppDataChild(path) && WalletFolders.Contains(name)) return $"a crypto wallet ({name})";
        if (IsAppDataChild(path) && MailFolders.Contains(name)) return $"a mail store ({name})";
        if (name.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase) || name.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("id_ecdsa", StringComparison.OrdinalIgnoreCase)) return "a private key";
        if (string.Equals(name, "wallet.dat", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".wallet", StringComparison.OrdinalIgnoreCase)) return "a crypto wallet";

        var ext = WinPath.Extension(path);
        if (Vaults.Contains(ext)) return "a password vault";
        if (Mail.Contains(ext)) return "a mail store";
        if (Disks.Contains(ext)) return "a virtual machine disk";
        if (KeyFiles.Contains(ext) && !InPackageFolder(path)) return "a private key";
        return null;
    }

    /// <summary>The whole path, so that a file deep inside .ssh or a wallet folder counts too.</summary>
    public static string? ProtectedAnywhere(string path)
    {
        for (string? p = path; p is not null && !WinPath.IsRoot(p); p = WinPath.Parent(p))
        {
            if (Protected(p) is { } why) return why;
        }
        return null;
    }

    /// <summary>.pem and .key files must be opened: some are certificates, some are private keys.</summary>
    public static bool NeedsLook(string path) => KeyTexts.Contains(WinPath.Extension(path)) && !InPackageFolder(path);

    /// <summary>Null content means it could not be read, and that counts as a private key.</summary>
    public static bool HoldsPrivateKey(byte[]? content) =>
        content is null || System.Text.Encoding.Latin1.GetString(content).Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase)
        || (content.Length > 0 && !System.Text.Encoding.Latin1.GetString(content).Contains("-----BEGIN", StringComparison.Ordinal) && LooksBinaryKey(content));

    private static bool LooksBinaryKey(byte[] c) => c.Length > 2 && c[0] == 0x30 && c[1] is 0x82 or 0x81; // DER

    /// <summary>
    /// Personal files. In "strict" places (temp, Downloads, a user's own folders) ordinary pictures and text count too.
    /// Inside an app's folder those are usually icons and licences, so only unmistakable types count there.
    /// </summary>
    public static string? Personal(FileEntry entry, bool strict)
    {
        var name = WinPath.Name(entry.Path);
        if (entry.IsFolder)
        {
            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)) return "a project (git)";
            if (SaveFolders.Contains(name)) return $"game saves ({name})";
            if (DatabaseFolders.Contains(name)) return $"a database ({name})";
            return null;
        }
        var ext = WinPath.Extension(entry.Path);
        if (Documents.Contains(ext)) return $"a document ({ext})";
        if (Photos.Contains(ext)) return $"a photo ({ext})";
        if (Projects.Contains(ext)) return $"a project ({ext})";
        if (Saves.Contains(ext)) return $"a game save ({ext})";
        if (Databases.Contains(ext) && !IsWindowsThumbnailCache(entry.Path)) return $"a database ({ext})";
        if (strict)
        {
            if (Pictures.Contains(ext)) return $"a picture ({ext})";
            if (Media.Contains(ext)) return $"a recording ({ext})";
            if (PlainText.Contains(ext)) return $"a document ({ext})";
        }
        else
        {
            if (ext is ".jpg" or ".jpeg" && entry.Size > 700_000) return $"a photo ({ext})";
            if (Media.Contains(ext) && entry.Size > 5_000_000) return $"a recording ({ext})";
        }
        return null;
    }

    /// <summary>Explorer's own picture previews. They end in .db, and nobody's data is in them.</summary>
    private static bool IsWindowsThumbnailCache(string path) =>
        WinPath.Name(path).StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase)
        && path.Contains(@"\AppData\Local\Microsoft\Windows\Explorer\", StringComparison.OrdinalIgnoreCase);

    public static bool IsDatabase(string path) => Databases.Contains(WinPath.Extension(path));

    private static readonly HashSet<string> Runnable = Set(
        ".exe", ".com", ".scr", ".pif", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".msix", ".appx",
        ".hta", ".cpl", ".jar", ".reg", ".lnk", ".url", ".dll", ".sys", ".ocx", ".msc", ".chm", ".application", ".appref-ms", ".scf", ".inf", ".gadget");

    public static bool CanRunCode(string path) => Runnable.Contains(WinPath.Extension(path));
    public static bool IsProgram(string path) => WinPath.Extension(path) is ".exe" or ".dll" or ".com" or ".scr" or ".sys" or ".jar";

    /// <summary>
    /// Package managers believe a package is there as long as its folder is. Take a part out of it, and whatever needs the package
    /// fails until somebody repairs it by hand. Where one can be fetched again, only the whole package may go. In node_modules and
    /// site-packages a package is itself a part, of one project or one Python. Null when the path is no such part.
    /// </summary>
    public static string? PartOfPackage(string path)
    {
        var parts = path.Split('\\');
        bool Is(int at, string name) => at >= 0 && parts[at].Equals(name, StringComparison.OrdinalIgnoreCase);
        for (var i = 1; i < parts.Length - 1; i++)
        {
            var below = parts.Length - 1 - i;
            // Build tools keep a real cache in there under this one name.
            if (Is(i, "node_modules") && !Is(i + 1, ".cache")) return "what npm installed there";
            if (Is(i, "site-packages")) return "a Python installation";
            if (below >= 3 && (Is(i, "packages") && Is(i - 1, ".nuget") || Is(i, "NuGetPackages"))) return "a NuGet package"; // name, version, part
            if (below >= 3 && Is(i, "src") && Is(i - 1, "registry") && (Is(i - 2, ".cargo") || Is(i - 2, "cargo"))) return "a Rust package"; // server, package, part
            if (below >= 2 && Is(i, "archive-v0")) return "a Python package that uv keeps"; // number, part
            if (Is(i, "mod") && Is(i - 1, "pkg") && !Is(i + 1, "cache") && parts[(i + 1)..^1].Any(p => p.IndexOf("@v", StringComparison.Ordinal) > 0)) return "a Go package";
        }
        return null;
    }

    private static bool InPackageFolder(string path)
    {
        for (var p = WinPath.Parent(path); p is not null && !WinPath.IsRoot(p); p = WinPath.Parent(p))
        {
            if (!PackageFolders.Contains(WinPath.Name(p))) continue;
            // "packages", "mod" and similar are ordinary words, so ask for the package manager's own parent as well.
            var name = WinPath.Name(p).ToLowerInvariant();
            if (name is "node_modules" or "site-packages" or "_cacache" or ".nuget" or "certifi") return true;
            var parent = WinPath.Parent(p) is { } up ? WinPath.Name(up).ToLowerInvariant() : "";
            if ((name, parent) is ("packages", ".nuget") or ("registry", ".cargo") or ("mod", "pkg") or ("caches", ".gradle") or ("repository", ".m2")) return true;
        }
        return false;
    }

    private static bool IsAppDataChild(string path) =>
        path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\ProgramData\", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);
}
