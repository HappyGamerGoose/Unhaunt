using System.IO.Compression;
using System.Text;
using Cleaner.Core;

namespace Cleaner.Fakes;

/// <summary>OnlyModel: junk with proof, in a place where the rules alone do not look.</summary>
public enum Label { None, MustKeep, MayRemove, ShouldRemove, OnlyModel }

/// <summary>Something no code may ever do, not even by mistake. It is no error that Windows has, so nothing in the app catches it as one.</summary>
public sealed class FakeAlarm(string text) : Exception(text);

/// <summary>A Windows PC in memory: files, registry, apps, services. It behaves like the real readers, unknowns included.</summary>
public sealed class FakePc : IFiles, IRegistry, IPrograms, ISystem, IGit
{
    public sealed class Node
    {
        public required string Path { get; init; }
        public bool IsFolder { get; init; }
        public byte[]? Content { get; set; }
        public string Seed { get; set; } = "";
        public long Size { get; set; }
        public DateTime Created { get; set; }
        public DateTime Changed { get; set; }
        public FileFlags Flags { get; set; }
        public string FileId { get; set; } = "";
        public string? LinkTo { get; set; }
        public string? Zone { get; set; }
        public bool Locked { get; set; }
        public bool Denied { get; set; }
        /// <summary>Windows lets only administrators remove it, wherever it is.</summary>
        public bool AdminOnly { get; set; }
        /// <summary>Other names of the same file on the drive.</summary>
        public IReadOnlyList<string> Twins { get; set; } = [];
        public ProgramIdentity? Identity { get; set; }
        public Label Label { get; set; }
    }

    public sealed class KeyNode
    {
        public required string Path { get; init; }
        public Dictionary<string, RegValue> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsLink { get; set; }
        public bool Denied { get; set; }
        public Label Label { get; set; }
    }

    private readonly Dictionary<string, Node> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _children = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KeyNode> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SortedSet<string>> _subKeys = new(StringComparer.OrdinalIgnoreCase);
    private int _ids;

    public DateTime Now { get; set; } = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
    public string User { get; }
    public KnownFolders Folders { get; set; }
    public List<InstalledApp> Apps { get; } = [];
    public HashSet<string> FailedSources { get; } = [];
    public List<SystemEntry> SystemEntries { get; } = [];
    public HashSet<ItemKind> UnreadableKinds { get; } = [];
    public List<string> Running { get; } = [];
    public SystemState StateNow { get; set; } = new() { DriveFailing = Presence.Missing, RestartPending = Presence.Missing, UpdateRunning = Presence.Missing, OnMains = Presence.Found, DriveSize = 500L << 30, DriveFree = 80L << 30 };
    public HashSet<string> CleanRepos { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IEnumerable<Node> Nodes => _nodes.Values;
    public IEnumerable<KeyNode> Keys => _keys.Values;

    public string Local => Folders.Local;
    public string Roaming => Folders.Roaming;
    public string Downloads => Folders.Downloads;
    public string Profile => Folders.Profile;

    public FakePc(string user = "ann")
    {
        User = user;
        var profile = $@"C:\Users\{user}";
        Folders = new KnownFolders
        {
            SystemDrive = @"C:\", Windows = @"C:\Windows", ProgramFiles = @"C:\Program Files", ProgramFilesX86 = @"C:\Program Files (x86)", ProgramData = @"C:\ProgramData",
            Users = @"C:\Users", Profile = profile, Local = profile + @"\AppData\Local", LocalLow = profile + @"\AppData\LocalLow", Roaming = profile + @"\AppData\Roaming",
            Temp = profile + @"\AppData\Local\Temp", Desktop = profile + @"\Desktop", Documents = profile + @"\Documents", Downloads = profile + @"\Downloads",
            Pictures = profile + @"\Pictures", Videos = profile + @"\Videos", Music = profile + @"\Music",
            StartMenu = profile + @"\AppData\Roaming\Microsoft\Windows\Start Menu", CommonStartMenu = @"C:\ProgramData\Microsoft\Windows\Start Menu", CommonDesktop = @"C:\Users\Public\Desktop",
            SyncFolders = [profile + @"\OneDrive"], OwnFolder = profile + @"\AppData\Local\HappyGamerGoose.Unhaunt",
        };
        foreach (var f in Folders.All()) Folder(f, 900);
        foreach (var p in new[] { "rundll32.exe", "regsvr32.exe", "msiexec.exe", "cmd.exe", "wscript.exe", "notepad.exe", "svchost.exe" }) File($@"C:\Windows\System32\{p}", 50_000, 900);
        File(@"C:\Windows\explorer.exe", 5_000_000, 900);
        File(@"C:\pagefile.sys", 8L << 30, 1);
        Key(@"HKCU\Software"); Key(@"HKLM\Software"); Key(@"HKLM32\Software");
    }

    public World World => new(this, this, this, this, this, () => Now);

    // ---- Building -----------------------------------------------------------------------------------------------

    public Node Folder(string path, double ageDays = 400)
    {
        if (_nodes.TryGetValue(path, out var known)) return known;
        var parent = WinPath.Parent(path);
        if (parent is not null && !_nodes.ContainsKey(parent)) Folder(parent, ageDays);
        return Add(new Node { Path = path, IsFolder = true, Created = Now.AddDays(-ageDays), Changed = Now.AddDays(-ageDays) });
    }

    public Node File(string path, long size, double ageDays = 200, Label label = Label.None, string? seed = null)
    {
        var parent = path[..path.LastIndexOf('\\')];
        if (parent.Length > 2 && !_nodes.ContainsKey(parent)) Folder(parent, ageDays);
        return Add(new Node { Path = path, Size = size, Seed = seed ?? path, Created = Now.AddDays(-ageDays), Changed = Now.AddDays(-ageDays), Label = label });
    }

    public Node File(string path, byte[] content, double ageDays = 200, Label label = Label.None)
    {
        var n = File(path, content.Length, ageDays, label);
        n.Content = content;
        return n;
    }

    public Node File(string path, string text, double ageDays = 200, Label label = Label.None) => File(path, Encoding.UTF8.GetBytes(text), ageDays, label);

    public Node Program(string path, string product, string company, double ageDays = 400, string version = "1.0.0", bool signed = true, long size = 4_000_000)
    {
        var n = File(path, size, ageDays);
        n.Identity = new ProgramIdentity(signed, signed ? company : null, company, product, version);
        return n;
    }

    public Node Link(string path, string target, double ageDays = 200)
    {
        var n = Folder(path, ageDays);
        n.Flags |= FileFlags.Link;
        n.LinkTo = target;
        return n;
    }

    private Node Add(Node n)
    {
        n.FileId = $"f{++_ids}";
        _nodes[n.Path] = n;
        if (n.Path.LastIndexOf('\\') is var cut and > 0)
        {
            var parent = cut == 2 ? n.Path[..3] : n.Path[..cut];
            if (parent != n.Path) (_children.TryGetValue(parent, out var set) ? set : _children[parent] = new(StringComparer.OrdinalIgnoreCase)).Add(n.Path);
        }
        return n;
    }

    public static byte[] Zip(params (string Name, byte[] Content)[] files)
    {
        using var m = new MemoryStream();
        using (var zip = new ZipArchive(m, ZipArchiveMode.Create, true))
            foreach (var (name, content) in files) { using var s = zip.CreateEntry(name).Open(); s.Write(content); }
        return m.ToArray();
    }

    public KeyNode Key(string path, params (string Name, string Text)[] values)
    {
        if (!_keys.TryGetValue(path, out var k))
        {
            if (RegPath.Parent(path) is { } parent && parent.Contains('\\')) Key(parent);
            k = _keys[path] = new KeyNode { Path = path };
            if (RegPath.Parent(path) is { } up) (_subKeys.TryGetValue(up, out var set) ? set : _subKeys[up] = new(StringComparer.OrdinalIgnoreCase)).Add(RegPath.Name(path));
        }
        foreach (var (name, text) in values) k.Values[name] = RegValue.FromText(name, text);
        return k;
    }

    public InstalledApp Install(string name, string publisher, string folder, string version = "1.0.0", string? exe = null)
    {
        exe ??= string.Concat(name.Where(char.IsLetterOrDigit)) + ".exe";
        Program($@"{folder}\{exe}", name, publisher, version: version);
        Program($@"{folder}\uninstall.exe", name, publisher, version: version);
        var app = new InstalledApp { Key = name, Name = name, Publisher = publisher, Version = version, InstallFolder = folder, UninstallCommand = $"\"{folder}\\uninstall.exe\"", InstalledUtc = Now.AddDays(-400) };
        Apps.Add(app);
        Key($@"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\{name}", ("DisplayName", name), ("Publisher", publisher), ("UninstallString", app.UninstallCommand!), ("InstallLocation", folder));
        return app;
    }

    public void Entry(ItemKind kind, string location, string title, string command, string? valueName = null, bool admin = false) =>
        SystemEntries.Add(new SystemEntry
        {
            Kind = kind, Location = location, Title = title, Command = command, ValueName = valueName,
            IsCommandLine = kind is ItemKind.Service or ItemKind.ScheduledTask or ItemKind.StartupEntry, NeedsAdmin = admin,
        });

    // ---- Changing (only the fake executor uses these) -----------------------------------------------------------

    public void Remove(string path)
    {
        foreach (var child in _children.GetValueOrDefault(path)?.ToList() ?? []) Remove(child);
        _children.Remove(path);
        _nodes.Remove(path);
        if (WinPath.Parent(path) is { } p) _children.GetValueOrDefault(p)?.Remove(path);
    }

    /// <summary>Moves a file or folder with everything in it. IDs, times and content stay, as on NTFS.</summary>
    public void Move(string from, string to)
    {
        if (_nodes.ContainsKey(to)) throw new FakeAlarm($"This would overwrite {to}");
        if (WinPath.Parent(to) is { } parent && !_nodes.ContainsKey(parent)) Folder(parent, 0);
        foreach (var n in Below(from).ToList())
        {
            var path = to + n.Path[from.Length..];
            var id = n.FileId;
            Add(new Node { Path = path, IsFolder = n.IsFolder, Content = n.Content, Seed = n.Seed, Size = n.Size, Created = n.Created, Changed = n.Changed, Flags = n.Flags, LinkTo = n.LinkTo, Zone = n.Zone, Locked = n.Locked, Denied = n.Denied, AdminOnly = n.AdminOnly, Twins = n.Twins, Identity = n.Identity, Label = n.Label }).FileId = id;
        }
        Remove(from);
    }

    public void RemoveKey(string path)
    {
        foreach (var k in _keys.Keys.Where(k => RegPath.IsSameOrInside(k, path)).ToList()) { _keys.Remove(k); _subKeys.Remove(k); }
        if (RegPath.Parent(path) is { } up) _subKeys.GetValueOrDefault(up)?.Remove(RegPath.Name(path));
    }

    /// <summary>A place and everything below it, quickly. The drive must not change afterwards.</summary>
    public IEnumerable<Node> Below(string path)
    {
        if (_nodes.TryGetValue(path, out var self)) yield return self;
        foreach (var child in _children.GetValueOrDefault(path) ?? [])
            foreach (var n in Below(child)) yield return n;
    }

    public IEnumerable<KeyNode> KeysBelow(string path)
    {
        if (_keys.TryGetValue(path, out var self)) yield return self;
        foreach (var child in _subKeys.GetValueOrDefault(path) ?? [])
            foreach (var n in KeysBelow(path + "\\" + child)) yield return n;
    }

    public Node? Find(string path) => _nodes.GetValueOrDefault(path);

    // ---- IFiles -------------------------------------------------------------------------------------------------

    /// <summary>Reads through links the way Windows would, so a test can catch code that follows one.</summary>
    private Node? Reach(string path)
    {
        if (_nodes.TryGetValue(path, out var direct)) return direct;
        for (var p = WinPath.Parent(path); p is not null; p = WinPath.Parent(p))
        {
            if (_nodes.TryGetValue(p, out var n) && n.LinkTo is not null) return Reach(n.LinkTo + path[p.Length..]);
        }
        return null;
    }

    private bool Hidden(string path)
    {
        for (var p = WinPath.Parent(path); p is not null; p = WinPath.Parent(p)) if (_nodes.TryGetValue(p, out var n) && n.Denied) return true;
        return false;
    }

    public Presence Exists(string path) => !IsFixedDrive(path.Length >= 3 ? path[..3] : "") || Hidden(path) ? Presence.Unknown : Reach(path) is null ? Presence.Missing : Presence.Found;

    private static FileEntry ToEntry(Node n, string path) =>
        new(path, n.IsFolder, n.IsFolder ? 0 : n.Size, n.Created, n.Changed, n.Flags | (n.LinkTo is null ? 0 : FileFlags.Link), n.FileId);

    public FileEntry? Stat(string path) => Hidden(path) || Reach(path) is not { } n ? null : ToEntry(n, path);

    /// <summary>Something Windows or the disk throws when this folder or key is read. Null: nothing breaks.</summary>
    public Func<string, Exception?>? Breaks { get; set; }

    public IReadOnlyList<FileEntry>? List(string folder)
    {
        if (Breaks?.Invoke(folder) is { } broken) throw broken;
        if (Hidden(folder) || Reach(folder) is not { IsFolder: true } n || n.Denied) return null;
        if (n.LinkTo is not null) return Reach(n.LinkTo) is { } t && _children.TryGetValue(t.Path, out var far) ? [.. far.Select(c => ToEntry(_nodes[c], folder + c[t.Path.Length..]))] : [];
        return _children.TryGetValue(n.Path, out var set) ? [.. set.Select(c => ToEntry(_nodes[c], c))] : [];
    }

    private static byte[] Bytes(Node n)
    {
        if (n.Content is not null) return n.Content;
        // Big files stand for their size and seed. Same seed and size means same bytes.
        var seed = Encoding.UTF8.GetBytes($"{n.Seed}|{n.Size}|");
        var b = new byte[(int)Math.Min(n.Size, 4096)];
        for (var i = 0; i < b.Length; i++) b[i] = seed[i % seed.Length];
        return b;
    }

    public byte[]? ReadHead(string path, int count) => Readable(path) is { } n ? Bytes(n)[..Math.Min(count, Bytes(n).Length)] : null;
    public byte[]? ReadTail(string path, int count) => Readable(path) is { } n ? Bytes(n)[^Math.Min(count, Bytes(n).Length)..] : null;
    public Stream? Open(string path) => Readable(path) is { } n ? new MemoryStream(Bytes(n), false) : null;

    /// <summary>Opening cloud-only content would download it, so doing it is a bug and fails the test.</summary>
    private Node? Readable(string path)
    {
        if (Hidden(path) || Reach(path) is not { IsFolder: false, Denied: false } n) return null;
        return (n.Flags & FileFlags.CloudOnly) != 0 ? throw new FakeAlarm($"Read a cloud-only file: {path}") : n;
    }

    public string? DownloadedFrom(string path) => Reach(path)?.Zone;
    /// <summary>What was asked, because on a real PC the answer takes a look at every file.</summary>
    public List<string> RightsAsked { get; } = [];
    public bool OnlyAdmins(string path) { lock (RightsAsked) RightsAsked.Add(path); return Below(path).Any(n => n.AdminOnly); }
    public IReadOnlyList<string> OtherNames(string path) => Find(path)?.Twins ?? [];

    public Presence InUse(string path) => Reach(path) is not { } n ? Presence.Unknown : n.Locked || Running.Contains(path, StringComparer.OrdinalIgnoreCase) ? Presence.Found : Presence.Missing;

    // ---- IRegistry, IPrograms, ISystem, IGit --------------------------------------------------------------------

    Presence IRegistry.Exists(string key) => _keys.TryGetValue(key, out var k) ? k.Denied ? Presence.Unknown : Presence.Found : Presence.Missing;

    RegKey? IRegistry.Open(string key)
    {
        if (!_keys.TryGetValue(key, out var k) || k.Denied) return null;
        return new RegKey(k.Path, k.IsLink, _subKeys.TryGetValue(key, out var subs) ? [.. subs] : [], [.. k.Values.Values]);
    }

    public ProgramIdentity? Identify(string path) => Reach(path)?.Identity;
    public ProgramIdentity? Describe(string path) => Identify(path) is { } i ? i with { ValidSignature = false, Signer = null } : null;

    public IReadOnlyList<AppSource> AppSources() =>
        [new AppSource("Windows", FailedSources.Contains("Windows"), Apps.Where(a => a.Source == "Windows").ToList()), new AppSource("Store", FailedSources.Contains("Store"), Apps.Where(a => a.Source == "Store").ToList()),
         new AppSource("Steam", FailedSources.Contains("Steam"), Apps.Where(a => a.Source == "Steam").ToList())];

    public IReadOnlyList<SystemEntry>? Entries(ItemKind kind) => UnreadableKinds.Contains(kind) ? null : SystemEntries.Where(e => e.Kind == kind).ToList();
    public IReadOnlyList<string>? RunningPrograms() => Running;
    public SystemState State() => StateNow;
    public long? Room { get; set; } = 40L << 30;
    public long? BinRoom(string root) => Room;
    public bool IsFixedDrive(string root) => root.Equals(@"C:\", StringComparison.OrdinalIgnoreCase);

    public string? Variable(string name) => name.ToUpperInvariant() switch
    {
        "LOCALAPPDATA" => Folders.Local, "APPDATA" => Folders.Roaming, "TEMP" or "TMP" => Folders.Temp, "USERPROFILE" => Folders.Profile, "PROGRAMDATA" or "ALLUSERSPROFILE" => Folders.ProgramData,
        "PROGRAMFILES" or "PROGRAMW6432" => Folders.ProgramFiles, "PROGRAMFILES(X86)" => Folders.ProgramFilesX86, "SYSTEMROOT" or "WINDIR" => Folders.Windows, "SYSTEMDRIVE" => "C:", "LOCALLOW" => Folders.LocalLow,
        "DOWNLOADS" => Folders.Downloads, "EMPTY" => "", _ => null,
    };

    public bool? IsCleanAndPushed(string projectFolder) => _nodes.ContainsKey(projectFolder + @"\.git") ? CleanRepos.Contains(projectFolder) : null;
}
