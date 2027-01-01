using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cleaner.Core;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Cleaner.Windows;

/// <summary>One list of what is installed, from every source. A source that exists but cannot be read counts as failed.</summary>
public sealed unsafe partial class RealSystem
{
    public IReadOnlyList<AppSource> AppSources()
    {
        (string Name, Func<List<InstalledApp>> Read)[] sources =
        [
            ("Windows", UninstallEntries), ("Windows Installer", InstallerProducts), ("Store", StoreApps), ("winget", WingetPackages), ("Steam", SteamGames),
            ("Epic", EpicGames), ("Scoop", () => Folder(Environment.GetEnvironmentVariable("SCOOP") is { Length: > 3 } s ? s + @"\apps" : Folders.Profile + @"\scoop\apps", "Scoop")),
            ("Chocolatey", () => Folder(Folders.ProgramData + @"\chocolatey\lib", "Chocolatey")),
        ];
        var results = new AppSource[sources.Length];
        Parallel.For(0, sources.Length, i =>
        {
            try { results[i] = new AppSource(sources[i].Name, false, sources[i].Read()); }
            catch (Exception x) { results[i] = new AppSource(sources[i].Name, true, [], x.Message); }
        });
        return results;
    }

    private List<InstalledApp> UninstallEntries()
    {
        var list = new List<InstalledApp>();
        foreach (var hive in new[] { "HKLM", "HKLM32", "HKCU" })
        {
            var root = hive + Current + "Uninstall";
            if (_registry.Open(root) is not { } all)
            {
                if (_registry.Exists(root) == Presence.Missing) continue; // a new user has no list of their own
                throw new UnauthorizedAccessException(root);
            }
            foreach (var name in all.SubKeys)
            {
                var key = $@"{root}\{name}";
                var k = _registry.Open(key) ?? throw new UnauthorizedAccessException(key);
                var title = k.Text("DisplayName");
                if (string.IsNullOrWhiteSpace(title)) continue;
                var installed = DateTime.TryParseExact(k.Text("InstallDate"), "yyyyMMdd", null, System.Globalization.DateTimeStyles.AssumeLocal, out var d) ? d.ToUniversalTime() : RealRegistry.Changed(key);
                list.Add(new InstalledApp
                {
                    Key = key, Name = title.Trim(), Publisher = k.Text("Publisher"), Version = k.Text("DisplayVersion"), InstallFolder = Clean(k.Text("InstallLocation")) ?? FolderOf(k.Text("DisplayIcon")),
                    UninstallCommand = k.Text("UninstallString") is { Length: > 0 } u ? u : k.Text("QuietUninstallString"), Size = (uint)(k.Value("EstimatedSize")?.Number ?? 0) * 1024L, InstalledUtc = installed,
                    Icon = k.Text("DisplayIcon"),
                    Hidden = k.Value("SystemComponent")?.Number == 1 || k.Text("ParentKeyName") is { Length: > 0 } || k.Text("ReleaseType") is "Security Update" or "Update" or "Hotfix",
                });
            }
        }
        return list;
    }

    private static string? Logo(global::Windows.ApplicationModel.Package package)
    {
        try { return package.Logo is { IsFile: true } uri ? uri.LocalPath : null; }
        catch (Exception x) when (x is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? Clean(string? folder) => string.IsNullOrWhiteSpace(folder) ? null : WinPath.Normalize(Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"').TrimEnd('\\')));

    /// <summary>Many entries give no folder, but their icon lies in it.</summary>
    private string? FolderOf(string? icon)
    {
        if (Clean(icon?.Split(',')[0]) is not { } file || WinPath.Parent(file) is not { } folder) return null;
        return WinPath.Depth(folder) >= 2 && !WinPath.IsInside(folder, Folders.Windows) && !WinPath.IsInside(folder, WinPath.Combine(Folders.ProgramData, "Package Cache")) ? folder : null;
    }

    private static List<InstalledApp> InstallerProducts()
    {
        var list = new List<InstalledApp>();
        Span<char> code = stackalloc char[39];
        for (uint i = 0; ; i++)
        {
            uint e;
            global::Windows.Win32.System.ApplicationInstallationAndServicing.MSIINSTALLCONTEXT context;
            fixed (char* c = code) e = PInvoke.MsiEnumProductsEx(default, default, 7, i, new PWSTR(c), &context, default, null);
            if (e == (uint)WIN32_ERROR.ERROR_NO_MORE_ITEMS) return list;
            if (e != 0) throw new InvalidOperationException($"Windows Installer answered {e}");
            var product = new string(code).TrimEnd('\0');
            var where = context;
            string? Info(string property)
            {
                var buffer = new char[1024];
                var size = (uint)buffer.Length - 1;
                fixed (char* b = buffer) fixed (char* p = product) fixed (char* q = property)
                    return PInvoke.MsiGetProductInfoEx(new PCWSTR(p), default, where, new PCWSTR(q), new PWSTR(b), &size) == 0 && size > 0 ? new string(buffer, 0, (int)size) : null;
            }
            if (Info("InstalledProductName") is not { } name) continue;
            list.Add(new InstalledApp { Key = product, Name = name, Publisher = Info("Publisher"), Version = Info("VersionString"), InstallFolder = Clean(Info("InstallLocation")), UninstallCommand = $"MsiExec.exe /X{product}", Source = "Windows Installer", Hidden = true });
        }
    }

    private static List<InstalledApp> StoreApps()
    {
        // Windows looks up every name in the package's own files, one after the other. Asked side by side, it answers much sooner.
        var packages = new global::Windows.Management.Deployment.PackageManager().FindPackagesForUser("").ToList();
        var list = InParallel.Map(packages, One, atLeast: 2).SelectMany(apps => apps).ToList();
        return list.Count > 0 ? list : throw new InvalidOperationException("No Store apps at all is not believable");

        static List<InstalledApp> One(global::Windows.ApplicationModel.Package p)
        {
            var list = new List<InstalledApp>();
            if (p.IsResourcePackage) return list;
            string? Try(Func<string?> f) { try { return f(); } catch (Exception) { return null; } }
            var name = Try(() => p.DisplayName);
            var id = p.Id;
            var hidden = p.IsFramework || p.SignatureKind == global::Windows.ApplicationModel.PackageSignatureKind.System;
            list.Add(new InstalledApp
            {
                Key = id.FullName, Name = string.IsNullOrWhiteSpace(name) ? id.Name : name, Publisher = Try(() => p.PublisherDisplayName), Version = $"{id.Version.Major}.{id.Version.Minor}.{id.Version.Build}.{id.Version.Revision}",
                InstallFolder = WinPath.Normalize(Try(() => p.InstalledLocation.Path)), Source = "Store", Hidden = hidden, Icon = hidden ? null : Logo(p),
            });
            // Its technical name often matches a folder better than its display name does.
            if (name is not null && id.Name.Split('.') is { Length: > 1 } parts) list.Add(list[^1] with { Name = parts[^1], Hidden = true });
            return list;
        }
    }

    /// <summary>What winget installs shows up in Windows' own list. Only its portable packages have a place of their own.</summary>
    private List<InstalledApp> WingetPackages()
    {
        var list = new List<InstalledApp>();
        foreach (var root in new[] { Folders.Local + @"\Microsoft\WinGet\Packages", Folders.ProgramFiles + @"\WinGet\Packages" })
        {
            foreach (var app in Folder(root, "winget"))
            {
                var id = app.Name.Split('_')[0]; // Publisher.App_Microsoft.Winget.Source_8wekyb3d8bbwe
                var parts = id.Split('.', 2);
                list.Add(app with { Name = parts[^1].Replace('.', ' '), Publisher = parts[0] });
            }
        }
        return list;
    }

    private List<InstalledApp> Folder(string root, string source)
    {
        if (Files.Exists(root) == Presence.Missing) return [];
        var children = Files.List(root) ?? throw new UnauthorizedAccessException(root);
        return [.. children.Where(c => c.IsFolder).Select(c => new InstalledApp { Key = c.Path, Name = WinPath.Name(c.Path), InstallFolder = c.Path, Source = source })];
    }

    private List<InstalledApp> SteamGames()
    {
        var list = new List<InstalledApp>();
        var steam = Clean(_registry.Open(@"HKCU\Software\Valve\Steam")?.Text("SteamPath")) ?? Clean(_registry.Open(@"HKLM32\SOFTWARE\Valve\Steam")?.Text("InstallPath"));
        if (steam is null || Files.Exists(steam) == Presence.Missing) return list;
        var index = steam + @"\steamapps\libraryfolders.vdf";
        if (Files.Exists(index) == Presence.Missing) return list;
        var libraries = PathField().Matches(File.ReadAllText(index)).Select(m => Clean(m.Groups[1].Value.Replace(@"\\", @"\"))).OfType<string>().Append(steam).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries)
        {
            if (Files.Exists(library) == Presence.Missing) continue;
            var apps = library + @"\steamapps";
            // An unplugged library drive hides its games, so the list is not complete then.
            foreach (var f in (Files.List(apps) ?? throw new IOException(apps)).Where(f => WinPath.Name(f.Path).StartsWith("appmanifest_", StringComparison.OrdinalIgnoreCase)))
            {
                var fields = Field().Matches(File.ReadAllText(f.Path)).GroupBy(m => m.Groups[1].Value, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Groups[2].Value, StringComparer.OrdinalIgnoreCase);
                if (!fields.TryGetValue("name", out var name)) continue;
                list.Add(new InstalledApp
                {
                    Key = fields.GetValueOrDefault("appid", f.Path), Name = name, Source = "Steam", InstallFolder = fields.TryGetValue("installdir", out var d) ? WinPath.Normalize($@"{apps}\common\{d}") : null,
                    Size = long.TryParse(fields.GetValueOrDefault("SizeOnDisk"), out var s) ? s : 0, UninstallCommand = fields.TryGetValue("appid", out var id) ? $"\"{steam}\\steam.exe\" steam://uninstall/{id}" : null,
                    LastUsedUtc = long.TryParse(fields.GetValueOrDefault("LastPlayed"), out var t) && t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime : null,
                });
            }
        }
        return list;
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")] private static partial Regex PathField();
    [GeneratedRegex("\"(\\w+)\"\\s+\"([^\"]*)\"")] private static partial Regex Field();

    private List<InstalledApp> EpicGames()
    {
        var list = new List<InstalledApp>();
        var root = Folders.ProgramData + @"\Epic\EpicGamesLauncher\Data\Manifests";
        if (Files.Exists(root) == Presence.Missing) return list;
        foreach (var f in (Files.List(root) ?? throw new IOException(root)).Where(f => WinPath.Extension(f.Path) == ".item"))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(f.Path));
            string? Get(string n) => json.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (Get("DisplayName") is { } name) list.Add(new InstalledApp { Key = Get("AppName") ?? f.Path, Name = name, Version = Get("AppVersionString"), InstallFolder = Clean(Get("InstallLocation")), Source = "Epic" });
        }
        return list;
    }
}
