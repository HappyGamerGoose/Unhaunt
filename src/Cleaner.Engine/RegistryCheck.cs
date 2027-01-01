using System.Security.Cryptography;
using System.Text;
using Cleaner.Core;
using Cleaner.Policy;

namespace Cleaner.Engine;

/// <summary>Something in the registry that points at a program.</summary>
public sealed record RegistryLink(string Key, string? ValueName, string Title, RegistryPlaces.Place Place, Presence Target, string? TargetPath, string? Note, string? Publisher);

/// <summary>Reads the few registry places the brief allows and says whether each entry's target is found, missing or unknown.</summary>
public sealed class RegistryCheck(IRegistry registry, CommandTarget targets)
{
    private const string Current = @"\Software\Microsoft\Windows\CurrentVersion\";
    private static readonly string[] Views = ["HKCU", "HKLM", "HKLM32"];

    public IReadOnlyList<RegistryLink> All()
    {
        var all = new List<string>();
        foreach (var view in Views)
        {
            string[] parents = [view + Current + "Uninstall", view + Current + "App Paths", view + @"\Software\Classes\*\shell",
                view + @"\Software\Classes\*\shellex\ContextMenuHandlers", view + @"\Software\Classes\Applications"];
            foreach (var parent in parents)
            {
                if (registry.Open(parent) is not { IsLink: false } key) continue;
                all.AddRange(key.SubKeys.Select(child => parent + "\\" + child));
            }
        }
        return [.. InParallel.Map(all, Check).OfType<RegistryLink>()];
    }

    public RegistryLink? Check(string key)
    {
        var place = RegistryPlaces.Classify(key, null);
        if (place is RegistryPlaces.Place.None or RegistryPlaces.Place.Run) return null;
        if (registry.Open(key) is not { } k) return null;
        var name = RegPath.Name(key);
        if (k.IsLink) return new RegistryLink(key, null, name, place, Presence.Unknown, null, "it is a link", null);
        try
        {
            return place switch
            {
                RegistryPlaces.Place.Uninstall => Uninstall(key, k),
                RegistryPlaces.Place.AppPath => From(targets.ResolvePath(k.Text("")), name),
                RegistryPlaces.Place.FileMenu => From(Command(key + @"\command"), k.Text("") is { Length: > 0 } t ? t : name),
                RegistryPlaces.Place.Application => From(Command(key + @"\shell\open\command"), name),
                RegistryPlaces.Place.FileHandler => From(Handler(k.Text("") is { Length: > 0 } id ? id : name), name),
                _ => null,
            };
        }
        catch (Exception)
        {
            return new RegistryLink(key, null, name, place, Presence.Unknown, null, "the check failed", null);
        }

        RegistryLink From(CommandTarget.Answer a, string title) => new(key, null, title, place, a.Presence, a.Path, a.Note, null);
    }

    /// <summary>Dead only when the uninstaller and the install folder are both gone.</summary>
    private RegistryLink Uninstall(string key, RegKey k)
    {
        var title = k.Text("DisplayName") is { Length: > 0 } n ? n : RegPath.Name(key);
        var publisher = k.Text("Publisher");
        RegistryLink Result(Presence p, string? path, string? note) => new(key, null, title, RegistryPlaces.Place.Uninstall, p, path, note, publisher);

        if (k.Value("WindowsInstaller")?.Number == 1) return Result(Presence.Unknown, null, "Windows Installer manages it");
        if (k.Value("SystemComponent")?.Number == 1) return Result(Presence.Unknown, null, "it is part of Windows or another app");
        var command = k.Text("UninstallString") ?? k.Text("QuietUninstallString");
        if (string.IsNullOrWhiteSpace(command)) return Result(Presence.Unknown, null, "it names no uninstaller");
        var uninstaller = targets.Resolve(command);
        if (uninstaller.Presence != Presence.Missing) return Result(uninstaller.Presence, uninstaller.Path, uninstaller.Note);

        var location = k.Text("InstallLocation");
        var folder = string.IsNullOrWhiteSpace(location) ? targets.ResolvePath(WinPath.Parent(uninstaller.Path!)) : targets.ResolvePath(location);
        if (folder.Presence != Presence.Missing) return Result(folder.Presence, folder.Path, folder.Note ?? "its folder still exists");
        if (k.Text("DisplayIcon") is { Length: > 0 } icon && targets.ResolvePath(icon.Split(',')[0]).Presence == Presence.Found)
            return Result(Presence.Found, icon, "its program still exists");
        return Result(Presence.Missing, uninstaller.Path, null);
    }

    private CommandTarget.Answer Command(string commandKey) =>
        registry.Open(commandKey) is { IsLink: false } c && c.Text("") is { Length: > 0 } text
            ? targets.Resolve(text) : new CommandTarget.Answer(Presence.Unknown, null, "it names no program");

    private CommandTarget.Answer Handler(string classId)
    {
        if (!classId.StartsWith('{') || !Guid.TryParse(classId, out _)) return new(Presence.Unknown, null, "its handler is not registered");
        CommandTarget.Answer? missing = null;
        foreach (var view in Views)
        {
            foreach (var server in new[] { "InprocServer32", "LocalServer32" })
            {
                if (registry.Open($@"{view}\Software\Classes\CLSID\{classId}\{server}") is not { } k) continue;
                if (k.Text("") is not { Length: > 0 } text) return new(Presence.Unknown, null, "its handler names no library");
                var a = server == "InprocServer32" ? targets.ResolvePath(text) : targets.Resolve(text);
                if (a.Presence != Presence.Missing) return a;
                missing = a;
            }
        }
        return missing ?? new(Presence.Unknown, null, "its handler is not registered");
    }

    /// <summary>A hash of a key with everything below it. Null when any part cannot be read.</summary>
    public string? Print(string key, string? valueName = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var budget = 5_000;
        if (valueName is not null)
        {
            if (registry.Open(key)?.Value(valueName) is not { } v) return null;
            Add(v);
        }
        else if (!Walk(key, 0)) return null;
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..32];

        void Add(RegValue v)
        {
            hash.AppendData(Encoding.Unicode.GetBytes(v.Name + "\0" + v.Type + "\0"));
            hash.AppendData(v.Raw);
        }

        bool Walk(string path, int depth)
        {
            if (--budget < 0 || depth > 32 || registry.Open(path) is not { } k) return false;
            if (k.IsLink) return false;
            foreach (var v in k.Values.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)) Add(v);
            foreach (var s in k.SubKeys.Order(StringComparer.OrdinalIgnoreCase))
            {
                hash.AppendData(Encoding.Unicode.GetBytes("\\" + s));
                if (!Walk(path + "\\" + s, depth + 1)) return false;
            }
            return true;
        }
    }
}
