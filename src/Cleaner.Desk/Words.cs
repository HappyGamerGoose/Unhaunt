using System.Globalization;
using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Engine;
using Cleaner.Executor;

namespace Cleaner.Desk;

/// <summary>Sizes, counts and dates the way Windows shows them.</summary>
public static class Words
{
    public static string Size(long bytes)
    {
        if (bytes < 1024) return bytes == 1 ? "1 byte" : $"{bytes} bytes";
        double n = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var u = -1;
        while (n >= 1000 && u < units.Length - 1) { n /= 1024; u++; }
        return n >= 100 || u <= 0 ? $"{Math.Round(n):0} {units[Math.Max(u, 0)]}" : $"{n.ToString("0.#", CultureInfo.CurrentCulture)} {units[u]}";
    }

    public static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n.ToString("N0", CultureInfo.CurrentCulture)} {many}";
    public static string Day(DateTime utc) => utc.ToLocalTime().ToString("d MMMM yyyy", CultureInfo.CurrentCulture);
    public static string Moment(DateTime utc) => utc.ToLocalTime().ToString("d MMMM yyyy, HH:mm", CultureInfo.CurrentCulture);

    /// <summary>"6.1 GB", or "41 keys" where a size would say nothing.</summary>
    public static string Amount(string group, IReadOnlyCollection<Item> items)
    {
        var size = Item.SizeOf(items);
        return group switch
        {
            "registry" => Count(items.Count, "key", "keys"),
            "entries" => Count(items.Count, "entry", "entries"),
            "repairs" => Count(items.Count, "item", "items"),
            _ => size > 0 ? Size(size) : "",
        };
    }

    /// <summary>What lies inside another ticked line is in that line's size already.</summary>
    private static long Total(IReadOnlyCollection<PlanLine> lines) => Item.SizeOf([.. lines.Select(l => l.Item)]);

    /// <summary>"Clean 18.4 GB", or "Clean 4 items" when nothing on the list has a size.</summary>
    public static string CleanButton(IReadOnlyCollection<PlanLine> ticked)
    {
        var size = Total(ticked);
        return ticked.Count == 0 ? "Nothing is ticked" : size >= 1024 * 1024 ? $"Clean {Size(size)}" : $"Clean {Count(ticked.Count, "item", "items")}";
    }

    /// <summary>What the user should know before Windows' own question comes up. Null when nothing ticked needs it.</summary>
    public static string? AdminHint(IReadOnlyCollection<PlanLine> ticked)
    {
        var n = ticked.Count(l => l.Decision.NeedsAdmin);
        return n == 0 ? null : $"{Count(n, "ticked item needs", "ticked items need")} administrator rights. Windows’ question names the “Windows Command Processor”, which starts Unhaunt’s helper. If you say no, only {(n == 1 ? "this one stays" : "these stay")}.";
    }

    public static string Title(IReadOnlyCollection<PlanLine> ticked)
    {
        var size = Total(ticked);
        return ticked.Count == 0 ? "Nothing worth cleaning" : size >= 1024 * 1024 ? $"{Size(size)} can go" : $"{Count(ticked.Count, "small thing", "small things")} can go";
    }

    /// <summary>"The AI looked at 120 places. It added 4 things to this plan, 2.3 GB."</summary>
    /// <param name="added">What is on the screen because of it. Small things that are not asked do not count.</param>
    public static string AiDid(int closely, IReadOnlyCollection<PlanLine> added)
    {
        var did = $"looked at {Count(closely, "place", "places")}";
        return added.Count == 0 ? $"The AI {did}. It found nothing to add to this plan." : $"The AI {did}. It added {Count(added.Count, "thing", "things")} to this plan, {Size(Total(added))}.";
    }

    /// <summary>What a clean came to: the heading, and everything that has to be said below it.</summary>
    public static (string Heading, string Text) Result(RunReport r)
    {
        if (r.Preview) return ("Preview: nothing was changed", $"A real clean would free {Size(r.FreedNow)} at once and move {Size(r.Waiting)} to the Recycle Bin. This copy is not the installed one, or was started with --preview, so it only shows it.");
        var done = r.Lines.Count(l => l.State == ActionState.Done);
        string?[] text =
        [
            r.Why,
            r.Waiting > 0 ? $"{Size(r.Waiting)} waits in the Recycle Bin. That space returns when the bin is emptied." : null,
            r.Along > 0 ? $"{Count(r.Along, "entry that pointed", "entries that pointed")} at what was removed went with it." : null,
            r.Stopped && r.Why is null ? "It was stopped before the end." : null,
        ];
        return (done == 0 ? "Nothing was cleaned" : r.FreedNow > 0 ? $"{Size(r.FreedNow)} freed now" : $"{Count(done, "item", "items")} cleaned", string.Join(' ', text.OfType<string>()));
    }

    /// <summary>"C: lost 18 GB this week, 11 GB of it to Docker". Null when nothing worth telling happened.</summary>
    public static string? Grew(string drive, DateTime before, DateTime now, long total, IReadOnlyList<GrowthLine> lines)
    {
        const long worth = 1L << 30;
        if (total < worth || lines.Count == 0) return null;
        var days = (now - before).TotalDays;
        var period = days is > 5.5 and < 8.5 ? "this week" : $"since {before.ToLocalTime().ToString("d MMMM", CultureInfo.CurrentCulture)}";
        var top = lines[0];
        return $"{drive[..2]} lost {Size(total)} {period}, {Size(Math.Min(top.Bytes, total))} of it to {top.App ?? WinPath.Name(top.Folder)}";
    }
}
