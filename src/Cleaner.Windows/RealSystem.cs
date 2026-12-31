using System.Diagnostics;
using System.Runtime.InteropServices;
using Cleaner.Core;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Threading;

namespace Cleaner.Windows;

/// <summary>What Windows knows about itself. Read only, and without administrator rights.</summary>
public sealed unsafe partial class RealSystem : ISystem
{
    private const string Current = @"\Software\Microsoft\Windows\CurrentVersion\";
    private readonly RealRegistry _registry = new();
    public KnownFolders Folders { get; }
    public RealFiles Files { get; }

    /// <param name="adjust">For tests: other places for Downloads, Temp and the rest, inside the test folder.</param>
    public RealSystem(string? ownFolder = null, Func<KnownFolders, KnownFolders>? adjust = null)
    {
        Files = new RealFiles(IsFixedDrive);
        Folders = FindFolders(ownFolder);
        if (adjust is not null) Folders = adjust(Folders);
    }

    /// <summary>The whole real PC, for the engine.</summary>
    public World World => new(Files, _registry, new RealPrograms(Files), this, new RealGit(Files, Folders), () => DateTime.UtcNow);

    // ---- Folders ------------------------------------------------------------------------------------------------

    private static string? Known(string id)
    {
        var folder = new Guid(id);
        PWSTR p;
        if (PInvoke.SHGetKnownFolderPath(&folder, 0, default, &p).Failed) return null;
        var s = p.ToString();
        Marshal.FreeCoTaskMem((IntPtr)p.Value);
        return WinPath.Normalize(s);
    }

    private static string Must(string id, string name) => Known(id) ?? throw new InvalidOperationException($"Windows did not say where its {name} folder is.");

    private KnownFolders FindFolders(string? own)
    {
        var windows = Must("F38BF404-1D43-42F2-9305-67DE0B28FC23", "Windows");
        var profile = Must("5E6C858F-0E22-4760-9AFE-EA3317B67173", "profile");
        var local = Must("F1B32785-6FBA-4FCF-9D55-7B8E7F157091", "local app data");
        var roaming = Must("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D", "app data");
        return new KnownFolders
        {
            SystemDrive = windows[..3], Windows = windows, Profile = profile, Local = local, Roaming = roaming,
            LocalLow = Must("A520A1A4-1780-4FF6-BD18-167343C5AF16", "low app data"),
            ProgramFiles = Must("6D809377-6AF0-444B-8957-A3773F02200E", "Program Files"), ProgramFilesX86 = Known("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E"),
            ProgramData = Must("62AB5D82-FDC1-4DC3-A9DD-070D1D495D97", "ProgramData"), Users = Known("0762D272-C50A-4BB0-A382-697DCD729B80") ?? WinPath.Parent(profile)!,
            Temp = LongName(Path.GetTempPath()) ?? WinPath.Combine(local, "Temp"),
            Desktop = Known("B4BFCC3A-DB2C-424C-B029-7FE99A87C641") ?? WinPath.Combine(profile, "Desktop"), Documents = Known("FDD39AD0-238F-46AF-ADB4-6C85480369C7") ?? WinPath.Combine(profile, "Documents"),
            Downloads = Known("374DE290-123F-4565-9164-39C4925E467B") ?? WinPath.Combine(profile, "Downloads"), Pictures = Known("33E28130-4E1E-4676-835A-98395C3BC3BB") ?? WinPath.Combine(profile, "Pictures"),
            Videos = Known("18989B1D-99B5-455B-841C-AB7C74E4DDFC") ?? WinPath.Combine(profile, "Videos"), Music = Known("4BD8D571-6D19-48D3-BE97-422220080E43") ?? WinPath.Combine(profile, "Music"),
            StartMenu = Known("625B53C3-AB48-4EC1-BA1F-A1EF4146FC19"), CommonStartMenu = Known("A4115719-D62E-491D-AA7C-E74B8BE3B067"), CommonDesktop = Known("C4AA340D-F20F-4863-AFEF-F87EF2E6BA25"),
            SyncFolders = FindSyncFolders(profile, local, roaming), OwnFolder = WinPath.Normalize(own),
        };
    }

    /// <summary>TEMP is often written in the short 8.3 form, such as C:\Users\AKSHIT~1.</summary>
    private static string? LongName(string path)
    {
        var buffer = new char[1024];
        var n = GetLongPathName(path, buffer, buffer.Length);
        return WinPath.Normalize(n > 0 && n < buffer.Length ? new string(buffer, 0, (int)n) : path);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", StringMarshalling = StringMarshalling.Utf16), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetLongPathName(string path, [Out] char[] result, int size);

    private List<string> FindSyncFolders(string profile, string local, string roaming)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p) { if (WinPath.Normalize(p) is { } n && WinPath.Depth(n) >= 1) found.Add(n); }
        foreach (var v in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }) Add(Environment.GetEnvironmentVariable(v));
        foreach (var account in _registry.Open(@"HKCU\Software\Microsoft\OneDrive\Accounts")?.SubKeys ?? []) Add(_registry.Open($@"HKCU\Software\Microsoft\OneDrive\Accounts\{account}")?.Text("UserFolder"));
        // Every cloud program that shows its state in Explorer registers its folder here.
        const string roots = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";
        foreach (var provider in _registry.Open(roots)?.SubKeys ?? [])
            foreach (var v in _registry.Open($@"{roots}\{provider}\UserSyncRoots")?.Values ?? []) Add(v.Text);
        foreach (var info in new[] { roaming + @"\Dropbox\info.json", local + @"\Dropbox\info.json" })
        {
            try
            {
                if (!File.Exists(info)) continue;
                using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(info));
                foreach (var account in json.RootElement.EnumerateObject()) if (account.Value.TryGetProperty("path", out var p)) Add(p.GetString());
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
        foreach (var usual in new[] { "OneDrive", "Dropbox", "Google Drive", "My Drive", "iCloudDrive", "Nextcloud", "MEGA", "pCloud Drive", "Box" })
            if (Directory.Exists(WinPath.Combine(profile, usual))) Add(WinPath.Combine(profile, usual));
        // A sync folder set to the whole profile would switch everything off, so only real subfolders count.
        return [.. found.Where(f => !WinPath.IsInside(profile, f) && !WinPath.Same(profile, f))];
    }

    public string? Variable(string name) => name.ToUpperInvariant() switch
    {
        "LOCALAPPDATA" => Folders.Local, "APPDATA" => Folders.Roaming, "TEMP" or "TMP" => Folders.Temp, "USERPROFILE" => Folders.Profile,
        "PROGRAMFILES" or "PROGRAMW6432" => Folders.ProgramFiles, "PROGRAMFILES(X86)" => Folders.ProgramFilesX86, "PROGRAMDATA" or "ALLUSERSPROFILE" => Folders.ProgramData,
        "SYSTEMROOT" or "WINDIR" => Folders.Windows, "SYSTEMDRIVE" => Folders.SystemDrive[..2], "LOCALLOW" => Folders.LocalLow, "DOWNLOADS" => Folders.Downloads,
        "COMMONPROGRAMFILES" or "COMMONPROGRAMW6432" => WinPath.Combine(Folders.ProgramFiles, "Common Files"),
        "COMMONPROGRAMFILES(X86)" => Folders.ProgramFilesX86 is { } x ? WinPath.Combine(x, "Common Files") : null,
        _ => OneAnswer(Environment.GetEnvironmentVariable(name), EnvironmentValue(@"HKCU\Environment", name), EnvironmentValue(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment", name)),
    };

    private string? EnvironmentValue(string key, string name) => _registry.Open(key)?.Text(name) is { Length: > 0 } v ? Environment.ExpandEnvironmentVariables(v) : null;

    /// <summary>
    /// This program may run for weeks with the variables of its first minute, and the user may have another value than Windows.
    /// Where the answers differ, nobody can say which one an entry means, so there is none.
    /// </summary>
    public static string? OneAnswer(params string?[] values)
    {
        var all = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return all is [var one] ? one : null;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<char, bool> _drives = new();

    /// <summary>A yes is remembered. A drive that is not there yet may be plugged in later.</summary>
    public bool IsFixedDrive(string root)
    {
        if (root.Length != 3 || root[1] != ':') return false;
        var d = char.ToUpperInvariant(root[0]);
        if (_drives.ContainsKey(d)) return true;
        if (PInvoke.GetDriveType($@"{d}:\") != 3 || !Directory.Exists($@"{d}:\")) return false;
        _drives[d] = true;
        return true;
    }

    public long? BinRoom(string root) => IsFixedDrive(root) ? RecycleBin.Room(_registry, root) : 0;

    // ---- State --------------------------------------------------------------------------------------------------

    public SystemState State()
    {
        long size = 0, free = 0;
        try { var d = new DriveInfo(Folders.SystemDrive); size = d.TotalSize; free = d.AvailableFreeSpace; } catch (IOException) { }
        var power = PInvoke.GetSystemPowerStatus(out var p) ? p.ACLineStatus switch { 1 => Presence.Found, 0 => Presence.Missing, _ => Presence.Unknown } : Presence.Unknown;
        return new SystemState { DriveFailing = DriveFailing(), RestartPending = RestartPending(), UpdateRunning = UpdateRunning(), OnMains = power, ManagedPc = IsManaged(), DriveSize = size, DriveFree = free };
    }

    private Presence RestartPending()
    {
        foreach (var key in new[] { @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired" })
        {
            var there = _registry.Exists(key);
            if (there != Presence.Missing) return there;
        }
        return _registry.Open(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager") is not { } session ? Presence.Unknown
            : session.Value("PendingFileRenameOperations") is { Raw.Length: > 4 } ? Presence.Found : Presence.Missing;
    }

    private Presence UpdateRunning() => RunningPrograms() is not { } all ? Presence.Unknown
        : all.Any(p => WinPath.Name(p).ToLowerInvariant() is "tiworker.exe" or "trustedinstaller.exe" or "setuphost.exe" or "wusa.exe") ? Presence.Found : Presence.Missing;

    private bool IsManaged()
    {
        if (PInvoke.NetGetJoinInformation(null, out var name, out var status) == 0)
        {
            _ = PInvoke.NetApiBufferFree(name.Value);
            if ((int)status == 3) return true; // joined to a domain
        }
        const string enrollments = @"HKLM\SOFTWARE\Microsoft\Enrollments";
        return (_registry.Open(enrollments)?.SubKeys ?? []).Any(k => _registry.Open($@"{enrollments}\{k}") is { } e && e.Text("ProviderID") is { Length: > 0 } && e.Text("UPN") is { Length: > 0 });
    }

    /// <summary>Asks the drive whether it predicts its own failure (S.M.A.R.T.). Many drives do not answer without administrator rights.</summary>
    private Presence DriveFailing()
    {
        try
        {
            using var volume = Device($@"\\.\{Folders.SystemDrive[..2]}");
            if (volume.IsInvalid) return Presence.Unknown;
            uint got;
            global::Windows.Win32.System.Ioctl.STORAGE_DEVICE_NUMBER number;
            if (!PInvoke.DeviceIoControl((HANDLE)volume.DangerousGetHandle(), PInvoke.IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, &number, (uint)sizeof(global::Windows.Win32.System.Ioctl.STORAGE_DEVICE_NUMBER), &got, null)) return Presence.Unknown;
            using var disk = Device($@"\\.\PhysicalDrive{number.DeviceNumber}");
            if (disk.IsInvalid) return Presence.Unknown;
            global::Windows.Win32.System.Ioctl.STORAGE_PREDICT_FAILURE answer;
            if (!PInvoke.DeviceIoControl((HANDLE)disk.DangerousGetHandle(), PInvoke.IOCTL_STORAGE_PREDICT_FAILURE, null, 0, &answer, (uint)sizeof(global::Windows.Win32.System.Ioctl.STORAGE_PREDICT_FAILURE), &got, null)) return Presence.Unknown;
            return answer.PredictFailure != 0 ? Presence.Found : Presence.Missing;
        }
        catch (Exception) { return Presence.Unknown; }

        static SafeFileHandle Device(string path) => PInvoke.CreateFile(path, 0, FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE, null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, 0, null);
    }

    public IReadOnlyList<string>? RunningPrograms()
    {
        try
        {
            var list = new List<string>();
            var buffer = new char[2048];
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id is 0 or 4) continue;
                    var size = (uint)buffer.Length;
                    using var h = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)p.Id);
                    var ok = false;
                    if (!h.IsInvalid) fixed (char* b = buffer) ok = PInvoke.QueryFullProcessImageName((HANDLE)h.DangerousGetHandle(), 0, new PWSTR(b), &size);
                    list.Add(ok ? new string(buffer, 0, (int)size) : p.ProcessName + ".exe");
                }
            }
            return list;
        }
        catch (Exception x) when (x is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    // ---- Things that point at programs --------------------------------------------------------------------------

    public IReadOnlyList<SystemEntry>? Entries(ItemKind kind)
    {
        try
        {
            return kind switch
            {
                ItemKind.StartupEntry => Startup(), ItemKind.Service => Services(), ItemKind.ScheduledTask => Tasks(), ItemKind.Shortcut => Shortcuts(),
                ItemKind.PathEntry => PathEntries(), ItemKind.FirewallRule => FirewallRules(), _ => [],
            };
        }
        catch (Exception) { return null; } // the caller treats "could not be read" as "something may still need it"
    }

    private List<SystemEntry> Startup()
    {
        var list = new List<SystemEntry>();
        foreach (var hive in new[] { "HKCU", "HKLM", "HKLM32" })
            foreach (var name in new[] { "Run", "RunOnce" })
            {
                var key = hive + Current + name;
                if (_registry.Open(key) is not { IsLink: false } k) continue;
                foreach (var v in k.Values.Where(v => v.Name.Length > 0 && v.Text is not null))
                    list.Add(new SystemEntry { Kind = ItemKind.StartupEntry, Location = key, ValueName = v.Name, Title = v.Name, Command = v.Text!, NeedsAdmin = hive != "HKCU" });
            }
        return list;
    }

    private List<SystemEntry>? Services()
    {
        const string root = @"HKLM\SYSTEM\CurrentControlSet\Services";
        if (_registry.Open(root) is not { } all) return null;
        var list = new List<SystemEntry>();
        foreach (var name in all.SubKeys)
        {
            if (_registry.Open($@"{root}\{name}") is not { } k || k.Text("ImagePath") is not { Length: > 0 } image || k.Value("Type")?.Number is not { } type) continue;
            var win32 = (type & 0x30) != 0;
            // A driver is never offered for removal, but one that works protects its folder.
            if (!win32 && !DriverExists(image)) continue;
            var title = k.Text("DisplayName") is { Length: > 0 } d && d[0] != '@' ? d : name;
            list.Add(new SystemEntry { Kind = ItemKind.Service, Location = name, Title = title, Command = image, IsCommandLine = win32, NeedsAdmin = true });
        }
        return list;
    }

    private bool DriverExists(string image)
    {
        var p = image.StartsWith(@"\??\", StringComparison.Ordinal) ? image[4..] : image;
        return WinPath.Normalize(p) is { } n && Files.Exists(n) == Presence.Found;
    }

    private List<SystemEntry> Tasks()
    {
        var list = new List<SystemEntry>();
        using var service = new Microsoft.Win32.TaskScheduler.TaskService();
        // The administrator helper may delete every task, so there this question says nothing about the user.
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        var elevated = new System.Security.Principal.WindowsPrincipal(me).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        void Folder(Microsoft.Win32.TaskScheduler.TaskFolder folder)
        {
            foreach (var t in folder.Tasks)
            {
                using (t)
                {
                    try
                    {
                        var programs = t.Definition.Actions.OfType<Microsoft.Win32.TaskScheduler.ExecAction>().ToList();
                        // Only a task that does one single thing can be called dead.
                        var single = programs.Count == 1 && t.Definition.Actions.Count == 1;
                        foreach (var a in programs)
                        {
                            var command = a.Path.Contains(' ') && !a.Path.StartsWith('"') ? $"\"{a.Path}\" {a.Arguments}" : $"{a.Path} {a.Arguments}";
                            if (!single && WinPath.Normalize(a.Path.Trim('"')) is { } p && Files.Exists(p) != Presence.Found) continue;
                            list.Add(new SystemEntry { Kind = ItemKind.ScheduledTask, Location = t.Path, Title = t.Name, Command = command.Trim(), NeedsAdmin = elevated || !MayDelete(t.Path) });
                        }
                    }
                    catch (Exception x) when (x is COMException or IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException) { }
                }
            }
            foreach (var sub in folder.SubFolders) using (sub) Folder(sub);
        }
        using var root = service.RootFolder;
        Folder(root);
        return list;
    }

    /// <summary>Asks for the right to delete the task's file, without deleting it.</summary>
    private bool MayDelete(string taskPath)
    {
        using var h = RealFiles.OpenAsItself(WinPath.Combine(Folders.Windows, @"System32\Tasks") + taskPath, 0x10000);
        return !h.IsInvalid;
    }

    private List<SystemEntry> Shortcuts()
    {
        var list = new List<SystemEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Folders.Desktop, Folders.CommonDesktop, Folders.StartMenu, Folders.CommonStartMenu }.OfType<string>())
        {
            var stack = new Stack<string>([root]);
            while (stack.TryPop(out var folder))
            {
                foreach (var e in Files.List(folder) ?? [])
                {
                    if (e.IsLink || e.IsCloudOnly) continue;
                    // Sub-folders of the desktop are the user's own business.
                    if (e.IsFolder) { if (!WinPath.Same(root, Folders.Desktop)) stack.Push(e.Path); continue; }
                    if (WinPath.Extension(e.Path) != ".lnk" || !seen.Add(e.Path)) continue;
                    var target = ShortcutFile.Target(e.Path);
                    list.Add(new SystemEntry
                    {
                        Kind = ItemKind.Shortcut, Location = e.Path, Title = WinPath.Name(e.Path)[..^4], Command = target ?? "", IsCommandLine = false,
                        NeedsAdmin = !WinPath.IsInside(e.Path, Folders.Profile),
                    });
                }
            }
        }
        return list;
    }

    private List<SystemEntry> PathEntries()
    {
        var list = new List<SystemEntry>();
        foreach (var key in new[] { @"HKCU\Environment", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment" })
            foreach (var part in (_registry.Open(key)?.Text("Path") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                list.Add(new SystemEntry { Kind = ItemKind.PathEntry, Location = key, ValueName = "Path", Title = part, Command = part, IsCommandLine = false, NeedsAdmin = key[..4] == "HKLM" });
        return list;
    }

    private List<SystemEntry> FirewallRules()
    {
        var list = new List<SystemEntry>();
        const string key = @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        foreach (var v in _registry.Open(key)?.Values ?? [])
        {
            var fields = (v.Text ?? "").Split('|').Select(f => f.Split('=', 2)).Where(f => f.Length == 2).ToLookup(f => f[0], f => f[1]);
            if (fields["App"].FirstOrDefault() is not { Length: > 0 } app || app.Equals("System", StringComparison.OrdinalIgnoreCase)) continue;
            var name = fields["Name"].FirstOrDefault() is { Length: > 0 } n && n[0] != '@' ? n : v.Name;
            list.Add(new SystemEntry { Kind = ItemKind.FirewallRule, Location = v.Name, Title = name, Command = app, IsCommandLine = false, NeedsAdmin = true });
        }
        return list;
    }
}

/// <summary>Reads where a shortcut points without resolving it. Resolving would search the disk and rewrite the file.</summary>
public static unsafe class ShortcutFile
{
    /// <summary>Null for shortcuts to Store apps, control panels and Windows Installer features, whose real target is hidden.</summary>
    public static string? Target(string path)
    {
        try
        {
            var link = (global::Windows.Win32.UI.Shell.IShellLinkW)new global::Windows.Win32.UI.Shell.ShellLink();
            try
            {
                ((global::Windows.Win32.System.Com.IPersistFile)link).Load(path, 0);
                ((global::Windows.Win32.UI.Shell.IShellLinkDataList)link).GetFlags(out var flags);
                if ((flags & 0x1000) != 0) return null; // advertised by Windows Installer
                var buffer = new char[2048];
                fixed (char* p = buffer) link.GetPath(new PWSTR(p), buffer.Length, null, 0x4 /* raw path */);
                var text = new string(buffer).TrimEnd('\0');
                return text.Length == 0 ? null : text;
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        catch (Exception x) when (x is COMException or IOException or UnauthorizedAccessException or InvalidCastException or ArgumentException) { return null; }
    }
}
