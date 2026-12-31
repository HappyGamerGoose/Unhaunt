using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Policy;
using Cleaner.Windows;

namespace Cleaner.Desk;

/// <summary>From the least to the most important. Only one a day is shown, except a failing drive.</summary>
public enum NoticeKind { Cleaned, Grew, LeftBehind, DriveFull, DriveFailing }

public sealed record Notice(NoticeKind Kind, string Title, string Text);

/// <summary>What autopilot has to know after a restart.</summary>
public sealed record AutopilotMemory
{
    public DateTime LastSweep { get; init; }
    public DateTime LastLook { get; init; }
    public DateTime LastNotice { get; init; }
    public DateTime LastDriveWarning { get; init; }
    public Notice? Waiting { get; init; }
    /// <summary>The installed apps, by key. Null until the first complete list.</summary>
    public Dictionary<string, string>? Apps { get; init; }
    /// <summary>Apps that are missing from the list, and since when.</summary>
    public Dictionary<string, DateTime> Gone { get; init; } = [];
    /// <summary>What was already said, and when, so nobody hears it every day.</summary>
    public Dictionary<string, DateTime> Told { get; init; } = [];
}

/// <summary>
/// "Do this for me from now on." It cleans only files that code can prove are junk, only while nobody is there and the PC is
/// plugged in. Everything else it finds becomes at most one notification a day.
/// </summary>
public sealed class Autopilot(Session desk, IDesktop desktop, Action<Notice> show, FolderWatch? watch = null) : IDisposable
{
    public static readonly TimeSpan IdleForSweep = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan IdleForHunt = TimeSpan.FromMinutes(1), GoneForGood = TimeSpan.FromMinutes(10), Day = TimeSpan.FromHours(24), AlmostDay = TimeSpan.FromHours(20), Week = TimeSpan.FromDays(7);
    private const long WorthTelling = 100_000_000, WeeklyGrowth = 5L << 30;

    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private DateTime _appsRead;
    private AutopilotMemory _m = desk.Store.Get<AutopilotMemory>("autopilot") ?? new AutopilotMemory();

    /// <summary>How long it waits between two looks.</summary>
    public TimeSpan Every { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>One look a minute. Almost all of them end after the first few lines.</summary>
    public void Start() => _loop = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            // Whatever goes wrong in one minute, a locked database as much as a drive that went away, the next one tries again.
            try { await Task.Delay(Every, _stop.Token); Step(_stop.Token); }
            catch (Exception) { }
        }
    });

    private void Keep(AutopilotMemory m) => desk.Store.Set("autopilot", _m = m);

    /// <summary>One round. Never throws because somebody came back to the PC.</summary>
    public void Step(CancellationToken stop = default)
    {
        if (!desk.Settings.Autopilot) return;
        var now = desk.World.Now();
        if (desk.TooManyUndos(now))
        {
            desk.SetAutopilot(false, "It switched itself off, because you put things back three times in a week.");
            return;
        }
        var attention = desktop.Attention();
        if (attention == Attention.Busy) return;

        var state = desk.State();
        if (state.DriveFailing == Presence.Found)
        {
            if (attention != Attention.Here || now - _m.LastDriveWarning < Day) return;
            Keep(_m with { LastDriveWarning = now });
            show(new Notice(NoticeKind.DriveFailing, "Back up your files now", $"Windows expects drive {desk.World.System.Folders.SystemDrive[..2]} to fail. Unhaunt will not clean it any more."));
            return;
        }
        if (state.OnMains != Presence.Found) return;

        var idle = desktop.Idle();
        Deliver(now, attention, idle);
        if (desk.Working) return;

        ReadApps(now);
        var removed = _m.Gone.Where(g => now - g.Value >= GoneForGood).Select(g => g.Key).ToList();
        if (removed.Count > 0 && idle >= IdleForHunt)
        {
            WhileAway(idle, s => Look(now, state, removed, s), stop);
            return;
        }
        if (idle < IdleForSweep || state.UpdateRunning == Presence.Found) return;

        var since = now - _m.LastSweep;
        if (since >= Week || (since >= AlmostDay && watch?.Changed != false)) WhileAway(idle, s => Sweep(now, s), stop);
        else if (now - _m.LastLook >= AlmostDay || (IsFull(state) && !ToldLately("full", now))) WhileAway(idle, s => Look(now, state, [], s), stop);
    }

    /// <summary>Stops the moment somebody touches the PC or starts something in full screen. The next quiet time starts over.</summary>
    private void WhileAway(TimeSpan idle, Action<CancellationToken> work, CancellationToken stop)
    {
        using var back = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using (new Timer(_ => { try { if (desktop.Idle() < idle || desktop.Attention() == Attention.Busy) back.Cancel(); } catch (ObjectDisposedException) { } }, null, 1000, 1000))
        {
            try { work(back.Token); }
            catch (OperationCanceledException) { }
        }
    }

    // ---- The sweep ----------------------------------------------------------------------------------------------

    private void Sweep(DateTime now, CancellationToken stop)
    {
        watch?.Seen(); // what changes from here on belongs to the next sweep
        var found = desk.LookQuietly(ScanKind.Quick, stop: stop);
        var (allowed, paused) = RunLimits.ForAutopilot(found.Result.Lines.Where(l => l.Ticked && RunLimits.AutopilotMay(l)));
        stop.ThrowIfCancellationRequested();
        if (desk.State() is not { OnMains: Presence.Found, DriveFailing: not Presence.Found }) return;
        Keep(_m with { LastSweep = now });
        if (allowed.Count == 0) return;

        var r = desk.Cleaning.Run(allowed, "autopilot", null, stop);
        if (r.FreedNow + r.Waiting < WorthTelling) return;
        var rest = paused.Count == 0 ? "" : $" {Words.Size(paused.Sum(l => l.Item.Size))} more waits for you, because it was too much for one go.";
        var parts = new[] { r.FreedNow > 0 ? $"{Words.Size(r.FreedNow)} is free" : null, r.Waiting > 0 ? $"{Words.Size(r.Waiting)} is in the Recycle Bin" : null }.OfType<string>();
        Offer(r.Preview
            ? new Notice(NoticeKind.Cleaned, "Preview: autopilot changed nothing", $"It would have cleaned {Words.Size(r.FreedNow + r.Waiting)}.{rest}")
            : new Notice(NoticeKind.Cleaned, "Autopilot cleaned up", $"{string.Join(", and ", parts)}. History shows it all.{rest}"));
    }

    // ---- The look: nothing is changed here ----------------------------------------------------------------------

    private static bool IsFull(SystemState s) => s.DriveSize > 0 && s.DriveFree < s.DriveSize / 10;
    private bool ToldLately(string what, DateTime now) => _m.Told.TryGetValue(what, out var at) && now - at < Week;

    private void Look(DateTime now, SystemState state, List<string> removed, CancellationToken stop)
    {
        var names = removed.Select(k => _m.Apps!.GetValueOrDefault(k)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var n in names) desk.WasRemoved(n);
        var found = desk.LookQuietly(ScanKind.Smart, stop: stop);
        stop.ThrowIfCancellationRequested();
        var told = _m.Told.Where(t => now - t.Value < Week).ToDictionary(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            var left = found.Result.Lines.Where(l => l.Decision.Verdict != Verdict.Blocked && l.Group is "leftovers" or "registry" && found.Context.Catalog.SameApp(l.Item.AppName, name)).ToList();
            if (left.Count > 0) Offer(new Notice(NoticeKind.LeftBehind, $"{name} left something behind", $"{Words.Count(left.Count, "item", "items")}, {Words.Size(left.Sum(l => l.Item.Size))}. Click here to look at it."));
        }
        if (found.Since is { } since && now - since <= Week + Day && found.Growth.FirstOrDefault(g => g.Bytes > WeeklyGrowth && !told.ContainsKey(g.Folder)) is { } top)
        {
            told[top.Folder] = now;
            Offer(new Notice(NoticeKind.Grew, $"{top.App ?? WinPath.Name(top.Folder)} grew by {Words.Size(top.Bytes)}", $"{found.Grew ?? $"That happened since {Words.Moment(since)}"}. The folder is {top.Folder}."));
        }
        if (IsFull(state) && !told.ContainsKey("full"))
        {
            var wins = PlanGroup.From(found.Result.Lines.Where(l => l.Selectable && l.Item.Size > 0)).GroupBy(g => g.Title).Select(g => (Title: g.Key, Size: g.Sum(x => x.Size))).OrderByDescending(g => g.Size).Take(3).ToList();
            if (wins.Count > 0)
            {
                told["full"] = now;
                Offer(new Notice(NoticeKind.DriveFull, $"Drive {desk.World.System.Folders.SystemDrive[..2]} is almost full: {Words.Size(state.DriveFree)} left", $"The quickest wins: {string.Join(", ", wins.Select(w => $"{w.Title} {Words.Size(w.Size)}"))}."));
            }
        }
        Keep(_m with
        {
            LastLook = now, Told = told,
            Gone = _m.Gone.Where(g => !removed.Contains(g.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase),
            Apps = _m.Apps?.Where(a => !removed.Contains(a.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase),
        });
    }

    /// <summary>An app counts as uninstalled when it is missing for ten minutes and did not come back under another key, as updates do.</summary>
    private void ReadApps(DateTime now)
    {
        if (now - _appsRead < TimeSpan.FromMinutes(4)) return;
        _appsRead = now;
        var sources = desk.World.System.AppSources();
        if (sources.Count == 0 || sources.Any(s => s.Failed)) return;
        var here = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in sources.SelectMany(s => s.Apps).Where(a => !a.Hidden)) here.TryAdd(a.Key, a.Name);
        var catalog = new AppCatalog(sources);
        var known = _m.Apps ?? here;
        var gone = known.Where(a => !here.ContainsKey(a.Key) && catalog.FindInstalled(a.Value) is null).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var since = gone.ToDictionary(g => g.Key, g => _m.Gone.TryGetValue(g.Key, out var at) ? at : now, StringComparer.OrdinalIgnoreCase);
        var all = here.Concat(gone).ToDictionary(StringComparer.OrdinalIgnoreCase);
        if (_m.Apps is null || since.Count != _m.Gone.Count || since.Keys.Any(k => !_m.Gone.ContainsKey(k)) || all.Count != _m.Apps.Count || all.Keys.Any(k => !_m.Apps.ContainsKey(k)))
            Keep(_m with { Apps = all, Gone = since });
    }

    // ---- One notification a day ---------------------------------------------------------------------------------

    /// <summary>Waits until somebody is there to read it. A more important one takes its place.</summary>
    private void Offer(Notice n) { if (_m.Waiting is not { } w || n.Kind >= w.Kind) Keep(_m with { Waiting = n }); }

    private void Deliver(DateTime now, Attention attention, TimeSpan idle)
    {
        if (_m.Waiting is not { } n || attention != Attention.Here || idle >= IdleForHunt || now - _m.LastNotice < Day) return;
        Keep(_m with { Waiting = null, LastNotice = now });
        show(n);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(20)); } catch (AggregateException) { }
        watch?.Dispose();
    }
}
