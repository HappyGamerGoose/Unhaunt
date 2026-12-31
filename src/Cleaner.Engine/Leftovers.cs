using Cleaner.Core;
using Cleaner.Policy;

namespace Cleaner.Engine;

/// <summary>Collects the clues that tie a folder or key to one app, and asks whether that app is really gone.</summary>
public sealed class Leftovers(ScanContext scan)
{
    private sealed record Raw(ClueFamily Family, string App, string? Publisher, string Detail);

    public LeftoverFacts ExamineFolder(string path, FolderReport report)
    {
        var raw = new List<Raw>();
        var name = WinPath.Name(path);
        var names = NamesFor(path);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var program in report.Programs.Take(12))
        {
            // "Signed by that app's maker, or carries its version details": the details name the app, the signature only its maker.
            if (scan.World.Programs.Describe(program) is not { } id) continue;
            var (app, maker) = (id.Product, id.Company);
            if (string.IsNullOrWhiteSpace(app) || IsGeneric(app, maker) || !seen.Add(app)) continue;
            raw.Add(new Raw(ClueFamily.Signature, app, maker, $"{WinPath.Name(program)} inside it says it is {app}{(maker is null ? "" : $" by {maker}")}"));
        }
        AddLinks(path, raw);
        AddMemory(path, raw);
        return Conclude(path, name, names, raw, shared: true);
    }

    /// <summary>An app's own key: Software\{Publisher}\{Product}.</summary>
    public LeftoverFacts ExamineKey(string key)
    {
        var raw = new List<Raw>();
        var sub = RegPath.SubPath(key).Split('\\');
        var names = sub.Length == 3 ? new[] { sub[2], $"{sub[1]} {sub[2]}" } : [sub[^1]];
        var publisher = sub.Length == 3 ? sub[1] : null;

        // A value of the key that names a folder or program which is gone.
        if (scan.World.Registry.Open(key) is { IsLink: false } k)
        {
            foreach (var v in k.Values)
            {
                if (v.Text is not { Length: > 3 } text || !text.Contains(@":\", StringComparison.Ordinal)) continue;
                var a = scan.Targets.ResolvePath(text);
                if (a.Presence != Presence.Missing) continue;
                raw.Add(new Raw(ClueFamily.Link, names[^1], publisher, $"It says the app is in {a.Path}, which does not exist"));
                break;
            }
        }
        // The app's name, from anything dead that carries one.
        foreach (var l in scan.Links.Where(l => l.Target == Presence.Missing && l.Registry?.Place == RegistryPlaces.Place.Uninstall))
        {
            if (names.Any(n => scan.Catalog.SameApp(n, l.Title)))
                raw.Add(new Raw(ClueFamily.Name, l.Title, l.Registry!.Publisher, $"Its name is that of {l.Title}, whose uninstaller is gone"));
        }
        AddMemory(key, raw);
        return Conclude(key, names[0], names, raw, shared: false, publisher);
    }

    private void AddLinks(string path, List<Raw> raw)
    {
        foreach (var l in scan.Links)
        {
            if (l.Target != Presence.Missing || l.Path is null || WinPath.Normalize(l.Path) is not { } p || !WinPath.IsInside(p, path)) continue;
            raw.Add(new Raw(ClueFamily.Link, l.Title, l.Registry?.Publisher, $"The {l.KindName} “{l.Title}” points into it, but {WinPath.Name(p)} is gone"));
            if (raw.Count > 12) break;
        }
    }

    private void AddMemory(string place, List<Raw> raw)
    {
        if (scan.Ownership.SeenBefore(place) is { } before)
            raw.Add(new Raw(ClueFamily.Snapshot, before.App, before.Publisher, $"An earlier scan recorded it as part of {before.App}"));
        if (scan.Ownership.InstalledBy(place) is { } by)
            raw.Add(new Raw(ClueFamily.Installer, by, null, $"The installer of {by} put it there"));
    }

    private LeftoverFacts Conclude(string place, string name, IReadOnlyList<string> names, List<Raw> raw, bool shared, string? publisherHint = null)
    {
        var catalog = scan.Catalog;
        var alias = names.Select(catalog.AliasOf).OfType<string>().FirstOrDefault();

        // Every clue nominates an app. The one with the most kinds of evidence wins.
        var best = (App: alias ?? name, Clues: new List<Clue>(), Raw: new List<Raw>());
        foreach (var candidate in raw.Select(r => r.App).Append(alias).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var mine = raw.Where(r => catalog.SameApp(r.App, candidate)).ToList();
            var clues = mine.Select(r => new Clue(r.Family, candidate, r.Detail)).ToList();
            if (clues.All(c => c.Family != ClueFamily.Name) && names.FirstOrDefault(n => catalog.SameApp(n, candidate)) is { } same)
                clues.Add(new Clue(ClueFamily.Name, candidate, alias is not null && catalog.SameApp(alias, candidate) ? $"“{same}” is a known folder name of {candidate}" : $"Its name is the app’s name, {candidate}"));
            if (Families(clues) > Families(best.Clues)) best = (candidate, clues, mine);
        }

        var installed = new[] { best.App }.Concat(names).Select(catalog.FindInstalled).FirstOrDefault(a => a is not null)
            ?? (place.Contains(':') ? catalog.OwnerOf(place) : null);

        // A folder named after the app itself is not shared. Anything else might be used by the maker's other apps.
        var ownName = best.Clues.Any(c => c.Family == ClueFamily.Name);
        InstalledApp? sibling = null;
        if (!shared || !ownName)
        {
            var makers = raw.Select(r => r.Publisher).Append(publisherHint).Append(place.Contains(':') && WinPath.Parent(place) is { } up && names.Count > 1 ? WinPath.Name(up) : null).Append(name);
            sibling = makers.OfType<string>().Select(catalog.FindPublisher).FirstOrDefault(a => a is not null);
        }
        else if (names.Count == 1 && catalog.FindPublisher(name) is { } maker) sibling = maker; // the folder is named after a maker

        return new LeftoverFacts(best.App, best.Clues, catalog.Complete, installed?.Name, sibling?.Name,
            place.Contains(':') ? scan.WorkingLinkInto(place) : null, scan.RemovedThisSession.Any(r => catalog.SameApp(r, best.App)));

        static int Families(IEnumerable<Clue> c) => c.Select(x => x.Family).Distinct().Count();
    }

    /// <summary>"Synapse3" inside "Razer" may be called "Synapse3" or "Razer Synapse3".</summary>
    private IReadOnlyList<string> NamesFor(string path)
    {
        var name = WinPath.Name(path);
        var parent = WinPath.Parent(path);
        if (parent is null || WinPath.IsRoot(parent)) return [name];
        var f = scan.Places.Folders;
        string?[] roots = [f.Local, f.LocalLow, f.Roaming, f.ProgramData, f.ProgramFiles, f.ProgramFilesX86, WinPath.Combine(f.Local, "Programs")];
        return roots.OfType<string>().Any(r => WinPath.Same(r, parent)) ? [name] : [name, $"{WinPath.Name(parent)} {name}"];
    }

    /// <summary>Runtimes and installers ship inside many apps and say nothing about the app itself.</summary>
    private static bool IsGeneric(string product, string? maker)
    {
        string[] generic = ["Microsoft", "Windows", ".NET", "Visual C++", "Qt5", "Qt6", "Qt ", "Electron", "Chromium", "OpenSSL", "Python", "Java", "Node.js", "Inno Setup", "NSIS", "Nullsoft", "InstallShield",
            "Squirrel", "Update", "Setup", "zlib", "FFmpeg", "ANGLE", "Direct3D", "Vulkan", "SQLite", "7-Zip", "Unity", "CEF", "libcef", "elevate"];
        return generic.Any(g => product.StartsWith(g, StringComparison.OrdinalIgnoreCase)) || (maker?.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) ?? false);
    }
}
