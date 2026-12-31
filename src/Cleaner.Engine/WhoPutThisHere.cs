using Cleaner.Core;

namespace Cleaner.Engine;

public sealed record Origin(string Sentence, IReadOnlyList<string> Facts);

/// <summary>One sentence about any file or folder: signature, owning app, download source and the date it appeared.</summary>
public static class WhoPutThisHere
{
    public static Origin Explain(ScanContext scan, string raw)
    {
        if (WinPath.Normalize(raw) is not { } path || scan.World.Files.Stat(raw) is not { } e) return new Origin("This could not be opened.", []);
        var facts = new List<string>();
        var name = WinPath.Name(path);
        var when = e.CreatedUtc.ToLocalTime().ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        facts.Add($"It appeared on {when}");
        if (e.IsLink) facts.Add("It is a link to another place");
        if (e.IsCloudOnly) facts.Add("Its content is online, not on this PC");

        var id = e.IsFolder ? null : scan.World.Programs.Identify(path);
        FolderReport? report = null;
        if (e is { IsFolder: true, IsLink: false })
        {
            report = scan.Walker.Walk(path);
            id = report.Programs.Take(5).Select(scan.World.Programs.Describe).FirstOrDefault(i => i?.Product is not null);
            facts.Add($"It holds {report.Files:N0} files");
        }
        if (id is not null)
        {
            if (id.ValidSignature) facts.Add($"Signed by {id.Signer ?? id.Company}");
            if (id.Product is not null) facts.Add($"It says it is {id.Product}{(id.Company is null ? "" : $" by {id.Company}")}");
        }
        var from = e.IsFolder ? null : scan.World.Files.DownloadedFrom(path);
        if (from is not null) facts.Add($"Downloaded from {from}");

        var owner = scan.Catalog.OwnerOf(path);
        var guess = owner is null ? scan.Catalog.Apps.FirstOrDefault(a => scan.Catalog.SameApp(a.Name, name) || (id?.Product is { } p && scan.Catalog.SameApp(a.Name, p))) : null;
        if (owner is not null) facts.Add($"It lies in the folder of {owner.Name}, which is installed");
        else if (guess is not null) facts.Add($"{guess.Name} is installed");
        if (scan.WorkingLinkInto(path) is { } link && !link.StartsWith("Something", StringComparison.Ordinal)) facts.Add($"{link} uses it");
        var before = scan.Ownership.SeenBefore(path);
        if (before is not null) facts.Add($"An earlier scan recorded it as part of {before.Value.App}");
        var tracked = scan.Ownership.InstalledBy(path);
        string? inside = null;
        for (var up = WinPath.Parent(path); tracked is null && inside is null && up is not null && WinPath.Depth(up) > 2; up = WinPath.Parent(up)) inside = scan.Ownership.InstalledBy(up);
        if (tracked is not null) facts.Add($"A tracked install of {tracked} put it there");
        if (inside is not null) facts.Add($"It lies in a folder that a tracked install of {inside} made");

        var f = scan.Places.Folders;
        var leftover = report is not null && owner is null && guess is null ? new Leftovers(scan).ExamineFolder(path, report) : null;
        var sentence =
            WinPath.IsInside(path, f.Windows) || WinPath.Same(path, f.Windows) ? "This is part of Windows." :
            tracked is not null ? $"The installer of {tracked} put this here on {when}." :
            owner is not null ? $"{owner.Name} put this here, and it is still installed." :
            guess is not null ? $"This most likely belongs to {guess.Name}, which is installed." :
            inside is not null ? $"This lies in a folder that the installer of {inside} made." :
            before is not null ? $"{before.Value.App} put this here. It is no longer installed." :
            leftover is { Clues.Count: > 0, StillInstalled: null, WorkingLink: { } uses } ? $"{leftover.App} is not in the list of installed apps, but {uses} still uses this." :
            leftover is { Clues.Count: > 0, StillInstalled: null } ? $"This most likely came from {leftover.App}, which is not installed." :
            from is not null ? $"You downloaded this from {from} on {when}." :
            id?.Product is not null ? $"This is {id.Product}{(id.Company is null ? "" : $" by {id.Company}")}, and it appeared on {when}." :
            f.Personal().Any(p => WinPath.IsInside(path, p)) ? $"This is one of your own files, from {when}." :
            $"Nothing on this PC says who made this. It appeared on {when}.";
        return new Origin(sentence, facts);
    }
}
