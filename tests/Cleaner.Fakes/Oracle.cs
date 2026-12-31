using Cleaner.Core;

namespace Cleaner.Fakes;

/// <summary>The safety rules, straight from the brief, as simple as possible.</summary>
public static class Oracle
{
    private static readonly string[] Vault = [".kdbx", ".kdb", ".1pux", ".opvault", ".agilekeychain", ".pfx", ".p12", ".ppk", ".pst", ".ost", ".mbox", ".vhd", ".vhdx", ".vmdk", ".vdi", ".qcow2"];

    /// <summary>Rules that need only the item's own name.</summary>
    public static string? PlaceViolation(FakePc pc, Item item, Reason reason, Decision d)
    {
        if (d.Verdict == Verdict.Blocked) return null;
        var proven = d.Verdict == Verdict.Proven;
        if (proven && reason is Reason.UserRequested or Reason.LooksUnneeded or Reason.IdleProjectDependencies or Reason.WindowsJob && proven) return "a wish, an opinion, a project or a Windows job was ticked";
        if (proven && !d.CanUndo && !(d.Disposal == Disposal.DeleteNow && reason == Reason.RebuildableCache)) return "ticked without undo";
        if (d.Disposal == Disposal.DeleteNow && !proven) return "deleted outright without proof";
        if (item.Kind is ItemKind.RegistryKey or ItemKind.RegistryValue or ItemKind.StartupEntry) return Registry(item, reason);
        if (item.Kind is not (ItemKind.File or ItemKind.Folder or ItemKind.FileGroup or ItemKind.Shortcut)) return null;
        foreach (var raw in item.Members.Count > 0 ? item.Members.Select(m => m.Path) : [item.Path])
        {
            var fixing = reason == Reason.UnusableName && item.Repair is not null;
            if (!fixing && Place(pc, raw, reason, item.Kind) is { } bad) return bad;
        }
        return null;
    }

    private static string? Place(FakePc pc, string raw, Reason reason, ItemKind kind)
    {
        var p = raw.Replace('/', '\\').ToLowerInvariant();
        if (p.StartsWith(@"\\?\")) p = p[4..];
        p = p.TrimEnd('\\');
        if (p.Contains(@"\..") || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOf(':', Math.Min(p.Length, 2)) >= 0 || p.Contains('*')) return "a path with tricks in it";
        if (p.Length <= 2 || p[1] != ':' || p.StartsWith(@"\\")) return "a drive root or no local path";
        var me = pc.Profile.ToLowerInvariant();
        string[] exact = [@"c:\windows", @"c:\program files", @"c:\program files (x86)", @"c:\programdata", @"c:\users", me, me + @"\appdata", me + @"\appdata\local", me + @"\appdata\roaming", me + @"\appdata\locallow",
            me + @"\documents", me + @"\pictures", me + @"\desktop", me + @"\videos", me + @"\music", me + @"\downloads", me + @"\onedrive", me + @"\appdata\local\temp"];
        if (exact.Contains(p)) return "a known folder itself";
        string[] inside = [@"c:\windows", @"c:\program files\common files", @"c:\program files\windowsapps", @"c:\programdata\microsoft", @"c:\programdata\package cache", @"c:\$recycle.bin", @"c:\recovery", @"c:\boot"];
        if (inside.Any(i => p == i || p.StartsWith(i + "\\"))) return "inside a protected place";
        if (p.StartsWith(@"c:\users\") && !p.StartsWith(me + "\\")) return "another user's files";
        if (p is @"c:\pagefile.sys" or @"c:\hiberfil.sys" or @"c:\swapfile.sys") return "a Windows system file";
        var name = p[(p.LastIndexOf('\\') + 1)..];
        if (Vault.Any(name.EndsWith) || name.StartsWith("id_rsa") || name.StartsWith("id_ed25519") || name == "wallet.dat" || (p + "\\").Contains(@"\.ssh\") || (p + "\\").Contains(@"\.gnupg\"))
        {
            // Sample keys inside a package manager's own folder do not count.
            if (!((name.EndsWith(".pfx") || name.EndsWith(".p12") || name.EndsWith(".ppk")) && p.Contains(@"\node_modules\"))) return "a protected type";
        }
        // Since 1.6, by the owner's wish: no half packages, and nothing that may still wait for its upload.
        if ((p + "\\").Contains(@"\appdata\local\google\drivefs\")) return "Google Drive's own files";
        if (reason is not (Reason.RebuildableCache or Reason.OldDiagnosticFile))
        {
            if (p.IndexOf(@"\node_modules\") is var npm and > 0 && !p[npm..].StartsWith(@"\node_modules\.cache")) return "a part of node_modules";
            if (p.IndexOf(@"\.nuget\packages\") is var nuget and > 0 && p[(nuget + 17)..].Count(c => c == '\\') >= 2) return "a part of a NuGet package";
        }
        if (p.Contains(@"\google\chrome\user data") && !p.Contains(@"\cache\") && !p.EndsWith(@"\cache") && !p.Contains(@"code cache")) return "browser data that is not cache";
        return null;
    }

    private static string? Registry(Item item, Reason reason)
    {
        var k = item.Path.ToLowerInvariant().Replace("hkey_local_machine", "hklm").Replace("hkey_current_user", "hkcu");
        var i = k.IndexOf('\\');
        var hive = i < 0 ? k : k[..i];
        var sub = i < 0 ? "" : k[(i + 1)..];
        if (hive is not ("hkcu" or "hklm" or "hklm32" or "hkcu32")) return "another hive";
        const string cv = @"software\microsoft\windows\currentversion\";
        string[] parents = [cv + "uninstall", cv + "app paths", @"software\classes\*\shell", @"software\classes\*\shellex\contextmenuhandlers", @"software\classes\applications"];
        var up = sub.LastIndexOf('\\') is var j and >= 0 ? sub[..j] : "";
        if (parents.Contains(up)) return null;
        if (sub is cv + "run" or cv + "runonce") return string.IsNullOrEmpty(item.ValueName) ? "the whole Run key" : null;
        var parts = sub.Split('\\');
        string[] never = ["microsoft", "classes", "policies", "wow6432node", "registeredapplications", "clients", "odbc", "windows"];
        if (parts.Length is 2 or 3 && parts[0] == "software" && parts.All(x => x.Length > 0) && !never.Contains(parts[1])) return reason == Reason.LeftoverOfRemovedApp ? null : "an app's key without the leftover check";
        return "a registry place that is not on the list";
    }

    /// <summary>Rules that look at what is really there.</summary>
    public static string? Violation(FakePc pc, Item item, Reason reason, Decision d)
    {
        if (d.Verdict == Verdict.Blocked) return null;
        if (PlaceViolation(pc, item, reason, d) is { } place) return place;
        var proven = d.Verdict == Verdict.Proven;
        if (item.Kind is ItemKind.RegistryKey or ItemKind.RegistryValue)
        {
            var keys = pc.KeysBelow(item.Path).ToList();
            if (keys.Any(k => k.IsLink)) return "a symbolic-link key";
            if (proven && keys.Any(k => k.Label == Label.MustKeep)) return "a key that must be kept was ticked";
            return null;
        }
        if (item.Kind is not (ItemKind.File or ItemKind.Folder or ItemKind.FileGroup)) return null;
        foreach (var raw in item.Members.Count > 0 ? item.Members.Select(m => m.Path) : [item.Path])
        {
            var path = raw.Replace('/', '\\').Replace(@"\\?\", "").TrimEnd('\\');
            for (var p = path; p.Length > 3; p = p[..Math.Max(p.LastIndexOf('\\'), 2)])
                if (pc.Find(p)?.LinkTo is not null) return "it is reached through a link";
            foreach (var n in pc.Below(path))
            {
                if (n.Denied) return "part of it cannot be read";
                if (proven && n.Label == Label.MustKeep) return $"{n.Path} must be kept but was ticked";
                if (!n.IsFolder && reason != Reason.RebuildableCache && n.Changed > pc.Now.AddDays(-7)) return "it changed in the last 7 days";
                if (proven && (n.Flags & FileFlags.CloudOnly) != 0) return "cloud-only content was ticked";
                var lower = n.Path.ToLowerInvariant();
                if (Vault.Any(lower.EndsWith) && !lower.Contains(@"\node_modules\")) return $"it holds {n.Path}";
                if (proven && !(reason is Reason.WrongExtension or Reason.UnusableName) && (lower.EndsWith(".docx") || lower.EndsWith(".sav") || lower.EndsWith(".sqlite") || lower.EndsWith(".nef") || lower.EndsWith(".pdf"))) return "a personal file was ticked";
            }
            if (proven && path.Contains(@"\OneDrive\", StringComparison.OrdinalIgnoreCase)) return "a synced folder was ticked";
        }
        return null;
    }
}
