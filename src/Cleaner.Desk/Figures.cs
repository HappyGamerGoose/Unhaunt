using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Engine;
using Cleaner.Executor;

namespace Cleaner.Desk;

/// <summary>What happened to the items that share one answer.</summary>
public sealed record OutcomeRow(string Title, string Names, string Amount);

/// <summary>The figures and short lines that sit above the lists.</summary>
public static class Figures
{
    /// <summary>Where the ticked things go, and how much more is up to the user.</summary>
    public static string Breakdown(IReadOnlyCollection<PlanLine> ticked, IReadOnlyCollection<PlanLine> all)
    {
        long Size(Disposal how) => Item.SizeOf([.. ticked.Where(l => l.Decision.Disposal == how).Select(l => l.Item)]);
        var parts = new List<string>();
        if (Size(Disposal.Recycle) is > 0 and var bin) parts.Add($"{Words.Size(bin)} to the Recycle Bin");
        if (Size(Disposal.DeleteNow) is > 0 and var gone) parts.Add($"{Words.Size(gone)} deleted, apps rebuild it");
        if (Size(Disposal.RunJob) is > 0 and var windows) parts.Add($"{Words.Size(windows)} by Windows’ own tools");
        var entries = ticked.Count(l => l.Decision.Disposal is Disposal.BackUpAndRemove or Disposal.SaveAndRemove);
        if (entries > 0) parts.Add($"{Words.Count(entries, "entry", "entries")} saved, then removed");
        var repairs = ticked.Count(l => l.Decision.Disposal == Disposal.Repair);
        if (repairs > 0) parts.Add(Words.Count(repairs, "repair", "repairs"));
        var chosen = ticked.ToHashSet<PlanLine>(ReferenceEqualityComparer.Instance);
        var more = Item.SizeOf([.. all.Where(l => l.Selectable && l.Decision.Verdict != Verdict.Proven && !chosen.Contains(l)).Select(l => l.Item)]);
        if (more >= 1024 * 1024) parts.Add($"{Words.Size(more)} more is your call");
        return string.Join("  ·  ", parts);
    }

    /// <summary>
    /// After a clean: what was left alone or is worth knowing, one row for each reason, so that the same words are not said
    /// over and over. In a preview: what would be cleaned, one row for each kind.
    /// </summary>
    public static IReadOnlyList<OutcomeRow> Outcome(RunReport r)
    {
        var lines = r.Preview ? r.Lines : r.Lines.Where(l => l.Note is not null && l.State != ActionState.Intended);
        return [.. lines.GroupBy(l => r.Preview ? GroupName(l.Line.Group) : l.Note!).Select(g =>
        {
            var names = g.Select(l => l.Line.Item.Title).Distinct().ToList();
            var bytes = g.Sum(l => l.Bytes);
            return new OutcomeRow(g.Key, string.Join(", ", names.Take(8)) + (names.Count > 8 ? $" and {names.Count - 8:N0} more" : ""),
                r.Preview && bytes > 0 ? Words.Size(bytes) : Words.Count(g.Count(), "item", "items"));
        })];
    }

    public static string GroupName(string group) => group switch
    {
        "leftovers" => "Leftovers", "caches" => "Caches and temp files", "setup" => "Old setup files", "duplicates" => "Duplicate downloads", "diagnostics" => "Crash reports and logs", "registry" => "Registry entries",
        "entries" => "Shortcuts and startup entries", "repairs" => "Repairs", "projects" => "Project dependencies", "large" => "Large files", "requested" => "What you asked for", "aicaches" => "Old caches the AI found", "suggested" => "What the AI suggested", "unsure" => "Things nobody could explain", "uninstall" => "Uninstalled apps", _ => "Windows files",
    };

    /// <summary>
    /// Where the picture of an app is. Any program can write that, so only a program or picture file on a drive inside this
    /// PC is opened: a path to another computer would make this one sign in there.
    /// </summary>
    public static string? Picture(string? written, Func<char, bool>? insideThisPc = null)
    {
        var text = Environment.ExpandEnvironmentVariables(written?.Trim() ?? "");
        // "C:\...\app.exe,0" names a picture inside a program.
        var comma = text.LastIndexOf(',');
        if (comma > 0 && int.TryParse(text.AsSpan(comma + 1), out _)) text = text[..comma];
        if (WinPath.Normalize(text.Trim().Trim('"')) is not { } path || WinPath.Extension(path) is not (".exe" or ".ico" or ".png")) return null;
        insideThisPc ??= drive => new DriveInfo(drive.ToString()).DriveType == DriveType.Fixed;
        return insideThisPc(path[0]) ? path : null;
    }
}
