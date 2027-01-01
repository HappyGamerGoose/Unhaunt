using System.IO.Compression;
using System.Security.Cryptography;
using Cleaner.Core;
using Cleaner.Policy;

namespace Cleaner.Engine;

/// <summary>
/// Turns something found into an <see cref="Item"/>, and an item plus a reason into <see cref="Facts"/>. The same code
/// runs during the scan and again just before acting, so nothing is removed on old knowledge.
/// </summary>
public sealed class Gatherer(ScanContext scan)
{
    private readonly World _w = scan.World;
    private readonly Leftovers _leftovers = new(scan);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, FolderReport> _reports = new(StringComparer.OrdinalIgnoreCase);

    public ScanContext Scan => scan;

    // ---- Making items -------------------------------------------------------------------------------------------

    public static string Print(FileEntry e) => $"{e.Size}|{e.ChangedUtc.Ticks}|{e.FileId}";

    public Item? FromFile(string path, string area = "")
    {
        if (_w.Files.Stat(path) is not { IsFolder: false } e) return null;
        return new Item
        {
            Kind = WinPath.Extension(path) == ".lnk" ? ItemKind.Shortcut : ItemKind.File, Path = e.Path, Title = WinPath.Name(path), Area = area, Size = e.Size, Files = 1,
            CreatedUtc = e.CreatedUtc, ChangedUtc = e.NewestUtc, Fingerprint = Print(e),
        };
    }

    public FolderReport Report(string path, bool fresh = false)
    {
        if (!fresh && _reports.TryGetValue(path, out var known)) return known;
        return _reports[path] = scan.Walker.Walk(path);
    }

    /// <summary>Walks several folders at once, so that the questions asked afterwards are quick.</summary>
    public void Prepare(IReadOnlyCollection<string> folders, Action<string>? each, CancellationToken stop) =>
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(folders, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = stop }, f =>
        {
            each?.Invoke(f);
            var r = Report(f);
            foreach (var p in r.Programs.Take(12)) _w.Programs.Describe(p);
        });

    public Item? FromFolder(string path, string area = "")
    {
        if (_w.Files.Stat(path) is not { IsFolder: true } e) return null;
        var r = Report(path);
        return new Item
        {
            Kind = ItemKind.Folder, Path = e.Path, Title = WinPath.Name(path), Area = area, Size = r.Size, Files = r.Files,
            CreatedUtc = e.CreatedUtc, ChangedUtc = r.NewestUtc, Fingerprint = r.Fingerprint,
        };
    }

    public static Item FromGroup(string folder, string title, IReadOnlyList<FileEntry> members, string? ruleId) => new()
    {
        Kind = ItemKind.FileGroup, Path = folder, Title = title, Area = "Caches", Members = members, RuleId = ruleId,
        Size = members.Sum(m => m.Size), Files = members.Count,
        CreatedUtc = members.Count == 0 ? default : members.Min(m => m.CreatedUtc), ChangedUtc = members.Count == 0 ? default : members.Max(m => m.NewestUtc),
    };

    /// <summary>Files that a program holds open, or that changed since the walk, are simply not part of a group.</summary>
    public List<FileEntry> Ready(List<FileEntry> members, CancellationToken stop = default) =>
        Those(members, m => _w.Files.Stat(m.Path) is { IsLink: false } now && Print(now) == Print(m) && (m.ChangedUtc < scan.Now - TimeSpan.FromDays(30) || _w.Files.InUse(m.Path) == Presence.Missing), stop);

    private static List<FileEntry> Those(IReadOnlyList<FileEntry> members, Func<FileEntry, bool> fit, CancellationToken stop = default)
    {
        var fits = InParallel.Map(members, fit, stop);
        return [.. members.Where((_, i) => fits[i])];
    }

    /// <summary>
    /// The old files of a cache or log folder no signed rule knows, or null. It must call itself one, and hold no program, nothing
    /// personal, nothing protected and nothing unreadable. The recent files stay: 7 days for caches, 30 for logs.
    /// </summary>
    public Item? FromCacheFolder(Item folder, Reason reason, Func<string, bool> taken)
    {
        if (!CacheNames.Fits(folder.Path, scan.Places.Folders) || scan.Places.WhyProtected(folder.Path, true, Reason.LooksUnneeded) is not null) return null;
        var before = scan.Now - (reason == Reason.OldDiagnosticFile ? Limits.DiagnosticAge : Limits.RecentlyChanged);
        var old = new List<FileEntry>();
        var r = scan.Walker.Walk(folder.Path, Reason.LooksUnneeded, e => { if (!taken(e.Path)) old.Add(e); },
            which: e => e.NewestUtc <= before && ProtectedTypes.PartOfPackage(e.Path) is null);
        if (!r.FullyRead || r.CloudOnly || r.Links > 0 || r.Protected is not null || r.Personal is not null || r.NewestProgramUtc is not null) return null;
        if (Ready(old) is not { Count: > 0 } ready) return null;
        return folder with
        {
            Kind = ItemKind.FileGroup, Members = ready, Fingerprint = "", Size = ready.Sum(m => m.Size), Files = ready.Count,
            CreatedUtc = ready.Min(m => m.CreatedUtc), ChangedUtc = ready.Max(m => m.NewestUtc),
        };
    }

    public Item? FromRegistry(RegistryLink link) => scan.Registry.Print(link.Key, link.ValueName) is not { } print ? null : new Item
    {
        Kind = link.ValueName is null ? ItemKind.RegistryKey : ItemKind.RegistryValue, Path = link.Key, ValueName = link.ValueName,
        Title = link.Title, Area = "Registry", Fingerprint = print, AppName = link.Title,
    };

    public Item? FromKey(string key, string title) => scan.Registry.Print(key) is not { } print ? null : new Item
    {
        Kind = ItemKind.RegistryKey, Path = key, Title = title, Area = "Registry", Fingerprint = print,
    };

    public Item? FromEntry(SystemEntry e)
    {
        if (e.Kind == ItemKind.Shortcut) return FromFile(e.Location, "Shortcuts") is { } s ? s with { Kind = ItemKind.Shortcut, Title = e.Title, Entry = e } : null;
        return new Item
        {
            Kind = e.Kind, Path = e.Location, ValueName = e.ValueName, Title = e.Title, Area = "Startup and services", Entry = e, Fingerprint = e.Command,
        };
    }

    // ---- Gathering facts ----------------------------------------------------------------------------------------

    /// <summary>The members of a group that are still exactly what the scan saw.</summary>
    public Item Refresh(Item item)
    {
        if (item.Kind != ItemKind.FileGroup) return item;
        var still = Those(item.Members, m => _w.Files.Stat(m.Path) is { } now && !now.IsLink && Print(now) == Print(m));
        return item with { Members = still, Files = still.Count, Size = still.Sum(m => m.Size) };
    }

    public Facts Gather(Item item, Reason reason, bool justBefore = false)
    {
        var facts = item.Kind switch
        {
            ItemKind.File => File(item),
            ItemKind.Folder => Folder(item, justBefore),
            ItemKind.FileGroup => Group(item),
            ItemKind.Shortcut => File(item),
            ItemKind.RegistryKey or ItemKind.RegistryValue => Registry(item),
            ItemKind.WindowsJob or ItemKind.InstalledApp => new Facts { Item = item, StillThere = Presence.Found, FullyRead = true },
            _ => Entry(item, justBefore),
        };
        if (item.IsOnDisk && !facts.IsLink && ThroughLink(item)) facts = facts with { IsLink = true };
        if (item.IsOnDisk && scan.Judge.NeedsAdmin(item))
        {
            facts = facts with { OwnRights = item.Members.Count > 0 ? InParallel.Map(item.Members, m => _w.Files.MayRemove(m.Path)).All(may => may) : _w.Files.MayRemove(item.Path) };
            // Only a signed rule knows which files inside an installed app are junk.
            if (reason is not (Reason.RebuildableCache or Reason.OldDiagnosticFile) || RuleFor(item) is not { } rule || rule.Reason != reason) facts = facts with { InstalledOwner = scan.Catalog.OwnerOf(item.Path)?.Name };
        }
        return reason switch
        {
            Reason.RebuildableCache or Reason.OldDiagnosticFile => facts with { Rule = RuleFor(item) },
            Reason.LeftoverOfRemovedApp => facts with { Leftover = LeftoverOf(item) },
            Reason.DeadRegistryEntry or Reason.DeadSystemEntry => facts with { Dead = Dead(item) },
            Reason.ExactDuplicate => facts with { Duplicate = Duplicate(item) },
            Reason.InstallerAlreadyInstalled => facts with { Installer = Installer(item) },
            Reason.ExtractedArchive => facts with { Archive = Archive(item) },
            Reason.MovedTarget or Reason.WrongExtension or Reason.UnusableName => facts with { Repair = Repairable(item, reason) },
            Reason.WindowsJob => facts with { Job = Job() },
            Reason.IdleProjectDependencies => facts with { Project = Project(item) },
            _ => facts,
        };
    }

    /// <summary>
    /// The judge's answer. What could go is looked at once more, file by file: some of it may be closed to everyone but
    /// administrators, or be part of an installed app at the same time. For everything a scan walks past, that would take too long.
    /// </summary>
    /// <param name="shown">False when only the verdict counts and nobody gets to see or clean it: then the rights are not looked at.</param>
    public Decision Decide(Facts facts, Reason reason, bool shown = true)
    {
        var d = scan.Judge.Decide(facts, reason, scan.Now);
        if (d.Verdict == Verdict.Blocked || facts.Item is not { Kind: ItemKind.File or ItemKind.Folder, Repair: null } item) return d;
        var more = facts with { InstalledOwner = facts.InstalledOwner ?? SharedWith(item), AdminInside = shown && !d.NeedsAdmin && _w.Files.OnlyAdmins(item.Path) };
        if (more != facts) d = scan.Judge.Decide(more, reason, scan.Now);
        // Not for a file group: only some of what lies in its folder goes.
        return shown && d.Verdict != Verdict.Blocked && item.Kind is ItemKind.File or ItemKind.Folder && Along(item) is { } along ? d with { Checks = [.. d.Checks, new Check(along, true)] } : d;
    }

    /// <summary>
    /// What points into this and would point at nothing once it is gone. The clean takes such entries along, where that needs
    /// no administrator, and the owner reads so under the line before. Null when there are none.
    /// </summary>
    private string? Along(Item item)
    {
        var into = scan.Pointing.Where(x => x.Link.Target != Presence.Missing && WinPath.IsSameOrInside(x.Path, item.Path)).Select(x => x.Link).Where(l => (l.Entry is { } e ? e.Kind is ItemKind.PathEntry or ItemKind.StartupEntry or ItemKind.Shortcut or ItemKind.ScheduledTask && FromEntry(e) is { } entry && !scan.Judge.NeedsAdmin(entry)
                : FromRegistry(l.Registry!) is { } key && !scan.Judge.NeedsAdmin(key) && RegistryPlaces.WhyProtected(key.Path, key.ValueName, Reason.DeadRegistryEntry) is null)).ToList();
        return into.Count == 0 ? null : into is [var one] ? $"The {one.KindName} “{one.Title}” points into it and is removed with it" : $"{into.Count:N0} entries that point into it are removed with it";
    }

    /// <summary>
    /// One file can have several names on a drive. Edge keeps its programs and language files in several folders that way:
    /// removing one of them frees nothing, and it is no leftover, whatever its name looks like. Programs are looked at, and a
    /// few files of each folder.
    /// </summary>
    private string? SharedWith(Item item)
    {
        var report = item.Kind == ItemKind.Folder ? Report(item.Path) : null;
        foreach (var p in report is null ? [item.Path] : report.Programs.Union(report.Sample, StringComparer.OrdinalIgnoreCase))
        {
            if (_w.Files.Stat(p) is not { } e || (e.Flags & FileFlags.HardLinked) == 0) continue;
            foreach (var name in _w.Files.OtherNames(p))
                if (!WinPath.IsSameOrInside(name, item.Path) && scan.Catalog.OwnerOf(name) is { } app) return app.Name;
        }
        return null;
    }

    /// <summary>True when any folder on the way is a link, because then the path ends somewhere else.</summary>
    private bool ThroughLink(Item item)
    {
        var paths = item.Members.Count == 0 ? [item.Path] : item.Members.Select(m => WinPath.Parent(m.Path)).OfType<string>().Append(item.Path).Distinct(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = new List<(string Path, bool Asked)>();
        foreach (var path in paths)
            for (var p = path; p is not null && !WinPath.IsRoot(p) && known.Add(p); p = WinPath.Parent(p)) all.Add((p, p == path));
        return InParallel.Map(all, a => _w.Files.Stat(a.Path) is { } e ? e.IsLink : !a.Asked).Any(link => link);
    }

    private bool HasBin(string path) => path.Length > 3 && WinPath.Normalize(path[..3]) is { } root && _w.System.IsFixedDrive(root);

    private Facts File(Item item)
    {
        if (_w.Files.Stat(item.Path) is not { IsFolder: false } e) return Gone(item, _w.Files.Exists(item.Path));
        var protectedType = ProtectedTypes.Protected(e.Path)
            ?? (!e.IsCloudOnly && ProtectedTypes.NeedsLook(e.Path) && ProtectedTypes.HoldsPrivateKey(_w.Files.ReadHead(e.Path, 65_536)) ? "a private key" : null);
        return new Facts
        {
            Item = item, StillThere = Presence.Found, FullyRead = true, IsLink = e.IsLink, CloudOnly = e.IsCloudOnly, DriveHasRecycleBin = HasBin(e.Path),
            ProtectedContent = protectedType,
            PersonalContent = item.Kind == ItemKind.Shortcut ? null : ProtectedTypes.Personal(e, scan.Places.IsStrictPlace(e.Path)),
            NewestChangeUtc = e.NewestUtc, InUse = e.IsCloudOnly ? Presence.Unknown : _w.Files.InUse(e.Path),
            ChangedSinceScan = item.Fingerprint.Length > 0 && item.Fingerprint != Print(e),
        };
    }

    private Facts Folder(Item item, bool fresh)
    {
        if (_w.Files.Stat(item.Path) is not { IsFolder: true } e) return Gone(item, _w.Files.Exists(item.Path));
        var r = Report(item.Path, fresh);
        var use = Presence.Missing;
        if (scan.Running.Any(p => WinPath.Normalize(p) is { } n && WinPath.IsInside(n, item.Path))) use = Presence.Found;
        else foreach (var p in r.Programs)
        {
            use = _w.Files.InUse(p);
            if (use != Presence.Missing) break;
        }
        return new Facts
        {
            Item = item, StillThere = Presence.Found, FullyRead = r.FullyRead, IsLink = e.IsLink, CloudOnly = r.CloudOnly, DriveHasRecycleBin = HasBin(item.Path),
            ProtectedContent = r.Protected, PersonalContent = r.Personal, NewestChangeUtc = r.NewestUtc, NewestProgramUtc = r.NewestProgramUtc, InUse = use,
            ChangedSinceScan = item.Fingerprint.Length > 0 && item.Fingerprint != r.Fingerprint,
        };
    }

    private Facts Group(Item item)
    {
        var strict = scan.Places.IsStrictPlace(item.Path);
        string? guarded = null, personal = null;
        var newest = DateTime.MinValue;
        var changed = item.Members.Count == 0;
        var cloud = false;
        var use = Presence.Missing;
        var seen = InParallel.Map(item.Members, m => _w.Files.Stat(m.Path) is not { } now || now.IsLink || now.IsFolder || Print(now) != Print(m) ? default
            : (Now: now, Guarded: ProtectedTypes.Protected(now.Path)
                ?? (ProtectedTypes.NeedsLook(now.Path) && ProtectedTypes.HoldsPrivateKey(_w.Files.ReadHead(now.Path, 65_536)) ? "a private key" : null),
                Personal: ProtectedTypes.Personal(now, strict)));
        foreach (var (now, secret, own) in seen)
        {
            if (now is null) { changed = true; break; }
            guarded ??= secret;
            personal ??= own;
            cloud |= now.IsCloudOnly;
            if (now.NewestUtc > newest) newest = now.NewestUtc;
        }
        // Owners must be closed anyway, and every file is opened once more when it goes. A sample is enough to spot a busy folder.
        foreach (var one in InParallel.Map([.. item.Members.OrderByDescending(m => m.ChangedUtc).Take(200)], m => _w.Files.InUse(m.Path)))
        {
            use = one;
            if (use != Presence.Missing) break;
        }
        return new Facts
        {
            Item = item, StillThere = Presence.Found, FullyRead = true, CloudOnly = cloud, DriveHasRecycleBin = HasBin(item.Path), ProtectedContent = guarded,
            PersonalContent = personal, NewestChangeUtc = newest, InUse = use, ChangedSinceScan = changed,
        };
    }

    private Facts Registry(Item item)
    {
        var there = item.ValueName is null ? _w.Registry.Exists(item.Path) : _w.Registry.Open(item.Path)?.Value(item.ValueName) is null ? _w.Registry.Exists(item.Path) == Presence.Unknown ? Presence.Unknown : Presence.Missing : Presence.Found;
        var print = there == Presence.Found ? scan.Registry.Print(item.Path, item.ValueName) : null;
        return new Facts
        {
            Item = item, StillThere = there, FullyRead = print is not null, IsLink = _w.Registry.Open(item.Path)?.IsLink ?? false,
            ChangedSinceScan = there == Presence.Found && item.Fingerprint.Length > 0 && print != item.Fingerprint,
        };
    }

    private Facts Entry(Item item, bool fresh)
    {
        var there = Presence.Unknown;
        var changed = false;
        if (item.Kind == ItemKind.StartupEntry && _w.Registry.Open(item.Path) is { } key)
        {
            var value = key.Value(item.ValueName ?? "");
            there = value is null ? Presence.Missing : Presence.Found;
            changed = value is not null && value.Text != item.Entry?.Command;
        }
        else
        {
            var entries = fresh ? _w.System.Entries(item.Kind) : [.. scan.Links.Where(l => l.Entry?.Kind == item.Kind).Select(l => l.Entry!)];
            var match = entries?.FirstOrDefault(e => e.Location.Equals(item.Path, StringComparison.OrdinalIgnoreCase)
                && (item.Kind != ItemKind.PathEntry || e.Command.Equals(item.Entry?.Command, StringComparison.OrdinalIgnoreCase)));
            there = entries is null ? Presence.Unknown : match is null ? Presence.Missing : Presence.Found;
            changed = match is not null && match.Command != item.Entry?.Command;
        }
        return new Facts { Item = item, StillThere = there, FullyRead = true, ChangedSinceScan = changed };
    }

    private static Facts Gone(Item item, Presence p) => new() { Item = item, StillThere = p == Presence.Found ? Presence.Unknown : p };

    // ---- One check per reason -----------------------------------------------------------------------------------

    private RuleHit? RuleFor(Item item)
    {
        var rule = scan.Rules.Rules.FirstOrDefault(r => r.Id == item.RuleId);
        if (rule?.ParsedReason is not { } reason) return null;
        // The members must really lie where the rule says. An item cannot borrow another rule's name.
        var folders = RuleFolders.Expand(rule, scan).ToList();
        var names = rule.Files.Split('|');
        if (item.Members.Count == 0 || !item.Members.All(m => folders.Any(f => WinPath.IsInside(m.Path, f)) && RuleFolders.NameFits(WinPath.Name(m.Path), names))) return null;
        return new RuleHit(rule.Id, reason, TimeSpan.FromDays(rule.MinAgeDays), rule.Owner, rule.Owner.Count == 0 ? Presence.Missing : scan.IsRunning(rule.Owner), rule.ExpiredAt(scan.Now));
    }

    private LeftoverFacts? LeftoverOf(Item item)
    {
        if (item.Kind == ItemKind.Folder) return _leftovers.ExamineFolder(item.Path, Report(item.Path));
        if (item.Kind == ItemKind.RegistryKey) return _leftovers.ExamineKey(item.Path);
        return null;
    }

    private DeadEntryFacts Dead(Item item)
    {
        if (item.IsRegistry)
        {
            var link = item.ValueName is null ? scan.Registry.Check(item.Path) : null;
            return new DeadEntryFacts(link?.Target ?? Presence.Unknown, link?.TargetPath, link is not null, _w.Registry.Open(item.Path)?.IsLink ?? false, link?.Note);
        }
        if (item.Entry is null) return new DeadEntryFacts(Presence.Unknown, null, false, false, "the entry is not understood");
        var l = scan.ToLink(item.Entry);
        return new DeadEntryFacts(l.Target, l.Path, true, false, l.Note);
    }

    private DuplicateFacts Duplicate(Item item)
    {
        var downloads = scan.Places.Folders.Downloads;
        if (item.Companion is not { } kept || WinPath.Same(kept, item.Path)) return new DuplicateFacts(false, false, false);
        var both = WinPath.IsInside(item.Path, downloads) && WinPath.IsInside(kept, downloads);
        if (_w.Files.Stat(item.Path) is not { IsFolder: false, IsLink: false, IsCloudOnly: false }) return new DuplicateFacts(both, false, false);
        if (_w.Files.Stat(kept) is not { IsFolder: false, IsLink: false, IsCloudOnly: false } other || other.Size != item.Size) return new DuplicateFacts(both, false, false);
        // Two names for the same file on disk are not two copies.
        if (other.FileId is not null && other.FileId == _w.Files.Stat(item.Path)?.FileId) return new DuplicateFacts(both, false, true);
        var a = Hash(item.Path);
        var b = Hash(kept);
        return new DuplicateFacts(both, a is not null && a == b, b is not null);
    }

    public string? Hash(string path)
    {
        try
        {
            using var s = _w.Files.Open(path);
            return s is null ? null : Convert.ToHexStringLower(SHA256.HashData(s));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private InstallerFacts Installer(Item item)
    {
        var id = _w.Programs.Identify(item.Path);
        if (id is not { ValidSignature: true, Product: { Length: > 0 } product, Version: { Length: > 0 } version }) return new InstallerFacts(id?.ValidSignature ?? false, false, null);
        var app = scan.Catalog.Apps.FirstOrDefault(a => scan.Catalog.SameApp(a.Name, product) && SameVersion(a.Version, version));
        return new InstallerFacts(true, app is not null, app?.Name);
    }

    internal static bool SameVersion(string? a, string? b)
    {
        static string Trim(string? v)
        {
            var parts = (v ?? "").Trim().TrimStart('v').Split('.', ',').Select(p => p.Trim().TrimStart('0')).ToList();
            while (parts.Count > 0 && parts[^1].Length == 0) parts.RemoveAt(parts.Count - 1);
            return string.Join('.', parts);
        }
        var x = Trim(a);
        return x.Length > 0 && x == Trim(b);
    }

    /// <summary>Compared without unpacking: the archive's own list against the files beside it.</summary>
    private ArchiveFacts Archive(Item item)
    {
        if (WinPath.Extension(item.Path) != ".zip" || item.Companion is not { } folder) return new ArchiveFacts(false, 0);
        if (_w.Files.Stat(item.Path) is not { IsFolder: false, IsLink: false, IsCloudOnly: false }) return new ArchiveFacts(false, 0);
        try
        {
            using var stream = _w.Files.Open(item.Path);
            if (stream is null) return new ArchiveFacts(false, 0);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            if (zip.Entries.Count is 0 or > 20_000) return new ArchiveFacts(false, zip.Entries.Count);
            var count = 0;
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith('/')) continue;
                if (WinPath.Normalize(WinPath.Combine(folder, e.FullName.Replace('/', '\\'))) is not { } path || !WinPath.IsInside(path, folder)) return new ArchiveFacts(false, count);
                if (_w.Files.Stat(path) is not { IsFolder: false, IsLink: false, IsCloudOnly: false } f || f.Size != e.Length || Crc(path) != e.Crc32) return new ArchiveFacts(false, count);
                count++;
            }
            return new ArchiveFacts(count > 0, count);
        }
        catch (Exception x) when (x is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ArchiveFacts(false, 0);
        }
    }

    private uint? Crc(string path)
    {
        using var s = _w.Files.Open(path);
        if (s is null) return null;
        var crc = 0xFFFFFFFFu;
        var buffer = new byte[81_920];
        for (int n; (n = s.Read(buffer)) > 0;)
        {
            for (var i = 0; i < n; i++) crc = CrcTable[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    })];

    private RepairFacts? Repairable(Item item, Reason reason)
    {
        if (item.Repair is not { } plan) return null;
        var answers = reason switch
        {
            Reason.MovedTarget => Repairs.MovedTargets(scan, item),
            Reason.WrongExtension => Repairs.RightNames(scan, item.Path),
            _ => Repairs.UsableNames(item.Path),
        };
        var one = answers.Count == 1 && string.Equals(answers[0], plan.NewValue, StringComparison.OrdinalIgnoreCase);
        if (reason == Reason.MovedTarget) return new RepairFacts(one ? 1 : answers.Count, false, true); // the shortcut keeps its name, and its target was a program before
        var path = WinPath.Parent(item.Path) is { } parent ? WinPath.Combine(parent, plan.NewValue) : "";
        var runs = ProtectedTypes.CanRunCode(path) || WinPath.Normalize(path) is null || WinPath.Extension(path) != WinPath.Extension(plan.NewValue);
        return new RepairFacts(one ? 1 : answers.Count, runs, _w.Files.Exists(path) == Presence.Missing);
    }

    private JobFacts Job()
    {
        var s = _w.System.State();
        return new JobFacts(s.RestartPending, s.UpdateRunning, s.OnMains);
    }

    private ProjectFacts? Project(Item item)
    {
        if (WinPath.Parent(item.Path) is not { } root) return null;
        var top = _w.Files.List(root);
        if (top is null) return null;
        string[] locks = ["package-lock.json", "yarn.lock", "pnpm-lock.yaml", "bun.lockb", "bun.lock", "Cargo.lock", "poetry.lock", "uv.lock", "Pipfile.lock", "requirements.txt"];
        DateTime? edit = null;
        foreach (var e in top.Where(e => !WinPath.Same(e.Path, item.Path) && !e.IsLink && !DeveloperFolders.IsDependencyFolder(WinPath.Name(e.Path))))
        {
            var newest = e.IsFolder ? Report(e.Path).NewestUtc : e.ChangedUtc;
            if (edit is null || newest > edit) edit = newest;
        }
        return new ProjectFacts(top.Any(e => locks.Contains(WinPath.Name(e.Path), StringComparer.OrdinalIgnoreCase)), _w.Git.IsCleanAndPushed(root), edit,
            DeveloperFolders.IsDependencies(item.Path, root, top, scan.Places.Folders));
    }
}

public static class DeveloperFolders
{
    /// <summary>The dependency folder and the file that must sit beside it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["node_modules"] = "package.json", ["target"] = "Cargo.toml", [".venv"] = "",
    };

    public static bool IsDependencyFolder(string name) => Known.ContainsKey(name);

    /// <summary>
    /// The downloaded parts of a project somebody works on. Editors, assistants and other tools keep the same kind of folder in
    /// folders whose names start with a dot, or in AppData. Those belong to the tool, which may not work without them.
    /// </summary>
    /// <param name="beside">What lies in the project's folder.</param>
    public static bool IsDependencies(string path, string project, IReadOnlyList<FileEntry> beside, KnownFolders folders) =>
        Known.TryGetValue(WinPath.Name(path), out var marker)
        && (marker.Length == 0 || beside.Any(e => !e.IsFolder && WinPath.Name(e.Path).Equals(marker, StringComparison.OrdinalIgnoreCase)))
        && !project.Split('\\').Any(part => part.StartsWith('.'))
        && !WinPath.IsSameOrInside(project, WinPath.Combine(folders.Profile, "AppData"));
}

public static class RuleFolders
{
    /// <summary>The real folders a rule means on this PC. Links are not followed on the way.</summary>
    public static IEnumerable<string> Expand(Rule rule, ScanContext scan)
    {
        var parts = rule.Match.Split('\\');
        if (scan.Targets.Expand(parts[0]) is not { } start || WinPath.Normalize(start) is not { } root) return [];
        IEnumerable<string> at = [root];
        foreach (var part in parts.Skip(1))
        {
            at = part == "*"
                ? at.SelectMany(p => (scan.World.Files.List(p) ?? []).Where(e => e is { IsFolder: true, IsLink: false }).Select(e => e.Path)).ToList()
                : at.Select(p => WinPath.Combine(p, part)).Where(p => scan.World.Files.Stat(p) is { IsFolder: true, IsLink: false }).ToList();
        }
        return at.ToList();
    }

    public static bool NameFits(string name, string pattern) => NameFits(name, pattern.Split('|'));

    public static bool NameFits(string name, string[] patterns) =>
        patterns.Any(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));
}
