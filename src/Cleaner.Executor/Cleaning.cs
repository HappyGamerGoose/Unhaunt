using Cleaner.Core;
using Cleaner.Data;
using Cleaner.Engine;
using Cleaner.Policy;

namespace Cleaner.Executor;

public sealed record LineReport(PlanLine Line, ActionState State, string? Note, long Bytes, bool InBin, long ActionId);

public sealed record RunReport(long RunId, bool Preview, long FreedNow, long Waiting, IReadOnlyList<LineReport> Lines, bool Stopped)
{
    /// <summary>How many entries went along because they pointed into something that this run removed.</summary>
    public int Along { get; init; }
    /// <summary>Why nothing was even tried, if there was a reason.</summary>
    public string? Why { get; init; }
    public int Skipped => Lines.Count(l => l.State is ActionState.Skipped or ActionState.Failed);
}

public sealed record UndoReport(int Restored, int Beside, IReadOnlyList<string> Notes)
{
    public static UndoReport operator +(UndoReport a, UndoReport b) => new(a.Restored + b.Restored, a.Beside + b.Beside, [.. a.Notes, .. b.Notes]);
}

/// <summary>
/// Runs a plan, takes it back, and tidies its own notes after a crash. Every change is written to the journal before it
/// happens. It re-checks each item just before acting, and does less than the plan says whenever something is different.
/// </summary>
public sealed class Cleaning(Store store, IHands hands, ChangeGuard guard, Func<ScanContext> fresh, string backupFolder, Func<(IHelper? Helper, string? Why)>? startHelper = null,
    Func<Func<PlanLine, PlanLine?>>? mine = null)
{
    private IHelper? _helper;
    private string? _noHelper;

    private const int Chunk = 400;
    private readonly Lock _one = new();

    /// <summary>In a preview, only lines inside the test area may really run.</summary>
    public bool WouldChange(IEnumerable<PlanLine> lines) => guard.RealCleaning || lines.All(l => Allowed(l.Item));

    private bool Allowed(Item i) => i.Kind switch
    {
        ItemKind.FileGroup => i.Members.Count > 0 && i.Members.All(m => guard.AllowsPath(m.Path)),
        _ when i.IsOnDisk => guard.AllowsPath(WinPath.Normalize(i.Path) is null ? WinPath.Parent(i.Path) + @"\x" : i.Path),
        _ when RegPath.Normalize(i.Path) is not null => guard.AllowsKey(i.Path),
        _ => guard.AllowsSystem,
    };

    // ---- Clean --------------------------------------------------------------------------------------------------

    public RunReport Run(IReadOnlyList<PlanLine> lines, string by = "click", Action<string>? say = null, CancellationToken stop = default)
    {
        var ticked = lines.Where(l => l.Selectable).ToList();
        if (!WouldChange(lines))
        {
            var would = ticked.Select(l => new LineReport(l, ActionState.Intended, null, ticked.Any(o => o.Item.Takes(l.Item)) ? 0 : l.Item.Size, l.Decision.Disposal == Disposal.Recycle, 0)).ToList();
            return new RunReport(0, true, would.Where(l => !l.InBin).Sum(l => l.Bytes), would.Where(l => l.InBin).Sum(l => l.Bytes), would, false);
        }
        lock (_one)
        {
            say?.Invoke("Checking everything once more");
            var scan = fresh();
            if (scan.World.System.State().DriveFailing == Presence.Found) return new RunReport(0, false, 0, 0, [], true) { Why = "Windows expects this drive to fail, so nothing was touched. Back up your files now." };
            var gather = new Gatherer(scan);
            // What points at nothing already is not this run's doing. A check offers it, and the owner decides.
            var dead = scan.Links.Where(l => l.Target == Presence.Missing).Select(Same).ToHashSet();
            var run = store.StartRun(by);
            var reports = new List<LineReport>();
            var room = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var stopped = false;
            // Administrator items first: Windows asks right after the click, and the helper leaves before everything else begins.
            // Then a folder before what lies in it. The other way round, the folder would have "changed after the scan".
            var order = lines.Select((line, at) => (line, at)).OrderBy(x => x.line is { Selectable: true, Decision.NeedsAdmin: true } ? 0 : 1)
                .ThenBy(x => ticked.Count(o => o.Item.Takes(x.line.Item))).ToList();
            var gone = new List<LineReport>();
            var place = new Dictionary<LineReport, int>(ReferenceEqualityComparer.Instance);
            try
            {
                foreach (var (line, at) in order)
                {
                    if (stop.IsCancellationRequested) { stopped = true; break; }
                    if (!line.Decision.NeedsAdmin) SendHelperHome();
                    say?.Invoke(line.Decision.NeedsAdmin && _helper is null && _noHelper is null ? "Windows asks for your permission. Unhaunt starts its helper through the Windows Command Processor" : line.Item.Title);
                    // What lay in a folder that is gone now went with it, and its size is counted there.
                    var with = line.Selectable ? gone.FirstOrDefault(g => g.Line.Item.Takes(line.Item)) : null;
                    var report = with is null ? One(run, line, by, scan, gather, room, stop) : new LineReport(line, ActionState.Done, null, 0, with.InBin, 0);
                    if (report is { State: ActionState.Done, Note: null }) gone.Add(report); // a note means part of it may still be there
                    place[report] = at;
                    reports.Add(report);
                }
            }
            finally { SendHelperHome(); }
            reports.Sort((a, b) => place[a].CompareTo(place[b]));
            var along = by == "click" && !stopped ? Follow(run, reports, lines, dead, room, say, stop) : [];
            reports.AddRange(along);
            long freed = reports.Where(r => r.State == ActionState.Done && !r.InBin).Sum(r => r.Bytes), waiting = reports.Where(r => r.State == ActionState.Done && r.InBin).Sum(r => r.Bytes);
            store.FinishRun(run, freed, waiting, stopped ? "Stopped before the end" : null);
            return new RunReport(run, false, freed, waiting, reports, stopped) { Along = along.Count(r => r.State == ActionState.Done) };
        }
    }

    private static (ItemKind, string?, string?, string?) Same(Link l) => (l.Kind, l.Entry?.Location ?? l.Registry?.Key, l.Entry?.ValueName ?? l.Registry?.ValueName, l.Entry?.Command ?? l.Path);

    /// <summary>
    /// What pointed into a file or folder that is gone now points at nothing. The next check would offer it, and the owner
    /// would have to clean a second time, so it goes now: only what such a check would have ticked, and without an administrator.
    /// </summary>
    private List<LineReport> Follow(long run, IReadOnlyList<LineReport> reports, IReadOnlyList<PlanLine> plan, HashSet<(ItemKind, string?, string?, string?)> dead, Dictionary<string, long> room, Action<string>? say, CancellationToken stop)
    {
        var done = new List<LineReport>();
        var removed = reports.Where(r => r.State == ActionState.Done && r.Line.Item.IsOnDisk && r.Line.Decision.Disposal != Disposal.Repair).Select(r => r.Line.Item).ToList();
        if (removed.Count == 0) return done;
        say?.Invoke("Looking for entries that point at what is gone");
        var scan = fresh();
        var gather = new Gatherer(scan);
        foreach (var link in scan.Links.Where(l => l.Target == Presence.Missing && l.Path is not null && !dead.Contains(Same(l))))
        {
            if (stop.IsCancellationRequested) break;
            if (WinPath.Normalize(link.Path!) is not { } target || removed.FirstOrDefault(r => WinPath.IsSameOrInside(target, r.Path)) is not { } from) continue;
            try
            {
                var reason = link.Entry is null ? Reason.DeadRegistryEntry : Reason.DeadSystemEntry;
                if ((link.Entry is { } e ? gather.FromEntry(e) : gather.FromRegistry(link.Registry!)) is not { } item) continue;
                // A line of this run has been dealt with already, whatever came of it.
                if (plan.Any(l => l.Item.Kind == item.Kind && WinPath.Same(l.Item.Path, item.Path) && l.Item.ValueName == item.ValueName && l.Item.Entry?.Command == item.Entry?.Command)) continue;
                var decision = gather.Decide(gather.Gather(item, reason), reason);
                if (decision is not { Verdict: Verdict.Proven, NeedsAdmin: false }) continue;
                var line = new PlanLine
                {
                    Item = item with { Id = $"along_{done.Count + 1}" }, Reason = reason, Decision = decision, Group = reason == Reason.DeadRegistryEntry ? "registry" : "entries",
                    Explain = $"It pointed into {from.Title}, which was cleaned",
                };
                if (mine is not null && mine()(line) is not { Decision.Verdict: Verdict.Proven }) continue;
                done.Add(One(run, line, "click", scan, gather, room, stop));
            }
            catch (Exception x) when (IsExpected(x)) { } // it stays, and the next check offers it
        }
        return done;
    }

    private LineReport One(long run, PlanLine line, string by, ScanContext scan, Gatherer gather, Dictionary<string, long> room, CancellationToken stop)
    {
        var item = gather.Refresh(line.Item);
        var entry = new JournalAction
        {
            RunId = run, Kind = item.Kind, Path = item.Path, ValueName = item.ValueName, Title = item.Title, Group = line.Group, Reason = line.Reason,
            Disposal = line.Decision.Disposal, Size = item.Size, Files = item.Files, RuleId = item.RuleId,
        };
        LineReport Skip(string why)
        {
            var (id, _) = store.Intend(entry, []);
            store.SetState(id, ActionState.Skipped, why);
            return new LineReport(line, ActionState.Skipped, why, 0, false, id);
        }

        if (!line.Selectable) return Skip(line.Decision.Why);
        if (item.Kind == ItemKind.FileGroup && item.Members.Count == 0) return Skip("Everything in it changed or went after the scan");
        Facts facts;
        Decision now;
        try
        {
            facts = gather.Gather(item, line.Reason, justBefore: true);
            now = gather.Decide(facts, line.Reason);
        }
        catch (Exception x) when (IsExpected(x)) { return Skip($"A check could not be finished: {x.Message}"); }
        if (now.Verdict == Verdict.Blocked) return Skip(now.Why);
        // What was proven must still be proven. What the user ticked on purpose may still be their call.
        if (line.Decision.Verdict == Verdict.Proven && now.Verdict != Verdict.Proven) return Skip($"No longer certain: {now.Why}");
        if (now.NeedsAdmin && !line.Decision.NeedsAdmin) return Skip("Windows now wants an administrator for this. Scan again");
        if (by == "autopilot" && !RunLimits.AutopilotMay(line with { Decision = now })) return Skip("Autopilot may not do this alone");
        entry = entry with { Disposal = now.Disposal };

        try
        {
            if (now.NeedsAdmin) return ByHelper(entry, line, item, facts.Leftover?.UninstalledThisSession == true);
            return now.Disposal switch
            {
                Disposal.Recycle => Recycle(entry, line, item, scan, room, stop),
                Disposal.DeleteNow => DeleteNow(entry, line, item, stop),
                Disposal.BackUpAndRemove => RemoveKey(entry, line, item, run),
                Disposal.SaveAndRemove => RemoveEntry(entry, line, item, scan, run),
                Disposal.Repair => Repair(entry, line, item, scan),
                Disposal.Uninstall when item.App is { } app => Uninstall(entry, line, app, scan),
                Disposal.RunJob when item.Job == WindowsJobId.PreviousWindows => OpenStoragePage(entry, line),
                _ => Skip("This is not done here"),
            };
        }
        catch (Exception x) when (IsExpected(x))
        {
            var why = x is OperationCanceledException ? "Stopped before the end" : x.Message;
            // Whatever was already written to the journal stays as it is and is labelled like after a crash.
            if (store.Unfinished().LastOrDefault(a => a.RunId == run) is not { } open) return Skip(why);
            Label(open, why);
            var a = store.Action(open.Id)!;
            return new LineReport(line, a.State, a.Note, a.State == ActionState.Done ? a.Size : 0, a.Disposal == Disposal.Recycle, a.Id);
        }
    }

    /// <summary>What Windows, the disk or the database may throw. One bad item must not end the whole run.</summary>
    private static bool IsExpected(Exception x) => x is ChangeRefusedException or IOException or UnauthorizedAccessException or System.Security.SecurityException or OperationCanceledException or InvalidOperationException
        or NotSupportedException or ArgumentException or FormatException or TimeoutException or System.Text.Json.JsonException or System.Runtime.InteropServices.ExternalException or AggregateException or NullReferenceException;

    private LineReport Recycle(JournalAction entry, PlanLine line, Item item, ScanContext scan, Dictionary<string, long> room, CancellationToken stop)
    {
        var files = scan.World.Files;
        var root = item.Path[..3];
        if (!room.TryGetValue(root, out var free)) free = room[root] = scan.World.System.BinRoom(root) ?? 0;
        if (item.Size > free) { var (skipped, _) = store.Intend(entry, []); store.SetState(skipped, ActionState.Skipped, BinFit.Why); return new(line, ActionState.Skipped, BinFit.Why, 0, false, skipped); }

        var seen = item.Members.Count > 0 ? item.Members : files.Stat(item.Path) is { } e ? [e] : [];
        var seals = new string?[seen.Count];
        Parallel.For(0, seen.Count, new ParallelOptions { MaxDegreeOfParallelism = InParallel.Workers, CancellationToken = stop }, i => seals[i] = Seal.Of(files, seen[i].Path, stop));

        var (id, pieces) = store.Intend(entry, [.. seen.Select((f, i) => new Piece(0, f.Path, null, f.IsFolder ? item.Size : f.Size, seals[i], ActionState.Intended, null, f.IsFolder))]);
        store.SetState(id, ActionState.Doing);
        var done = new List<Piece>();
        string? note = null;
        for (var at = 0; at < pieces.Count; at += Chunk)
        {
            if (stop.IsCancellationRequested) { note = "Stopped before the end"; break; }
            var part = pieces.Skip(at).Take(Chunk).ToList();
            var results = hands.Recycle([.. seen.Skip(at).Take(Chunk)], stop);
            part = [.. part.Select((p, i) => p with { BinPath = results[i].Place, State = ToState(results[i]), Note = results[i].Why })];
            store.SetPieces(part);
            done.AddRange(part.Where(p => p.State == ActionState.Done));
            note ??= part.FirstOrDefault(p => p.State != ActionState.Done)?.Note;
        }
        var size = done.Sum(p => p.Size);
        room[root] = free - size;
        return Finish(line, id, done.Count, pieces.Count, note, size, inBin: true);
    }

    private static ActionState ToState(HandResult r) => r.State switch { HandState.Done => ActionState.Done, HandState.Skipped => ActionState.Skipped, _ => ActionState.Failed };

    private LineReport Finish(PlanLine line, long id, int done, int all, string? note, long size, bool inBin)
    {
        var state = done > 0 ? ActionState.Done : ActionState.Skipped;
        if (done < all && done > 0) note = $"{all - done:N0} of {all:N0} were left alone: {note}";
        store.SetState(id, state, note, size: size, files: done);
        return new LineReport(line, state, note, size, inBin, id);
    }

    private LineReport DeleteNow(JournalAction entry, PlanLine line, Item item, CancellationToken stop)
    {
        // Only a proven group of cache files comes here, and it is written down as one line: there is nothing to undo.
        if (item.Kind != ItemKind.FileGroup || line.Reason != Reason.RebuildableCache) throw new ChangeRefusedException("Only caches are deleted at once.");
        var (id, _) = store.Intend(entry, []);
        store.SetState(id, ActionState.Doing);
        var done = 0;
        long size = 0;
        string? note = null;
        for (var at = 0; at < item.Members.Count; at += 2000)
        {
            if (stop.IsCancellationRequested) { note = "Stopped before the end"; break; }
            var part = item.Members.Skip(at).Take(2000).ToList();
            var results = hands.Delete(part, stop);
            for (var i = 0; i < part.Count; i++)
            {
                if (results[i].Done) { done++; size += part[i].Size; }
                else note ??= results[i].Why;
            }
        }
        return Finish(line, id, done, item.Members.Count, note, size, inBin: false);
    }

    private LineReport RemoveKey(JournalAction entry, PlanLine line, Item item, long run)
    {
        LineReport End(long id, HandResult r) { store.SetState(id, ToState(r), r.Why); return new LineReport(line, ToState(r), r.Why, 0, false, id); }
        var name = $"{run:000000}-{Guid.NewGuid():N}"[..20];

        if (item.ValueName is not null) return RemoveValue(entry, line, item.Path, item.ValueName, name);
        if (hands.ReadKey(item.Path) is not { } backup) return End(store.Intend(entry, []).Id, HandResult.Skip("The key could not be read in full, so it cannot be backed up"));
        var file = Backups.Save(backupFolder, name, new UndoInfo { Key = backup });
        var (id, _) = store.Intend(entry with { Undo = new UndoInfo { Backup = file }.ToJson() }, []);
        store.SetState(id, ActionState.Doing);
        var result = hands.DeleteKey(backup);
        if (result.State == HandState.Failed)
        {
            var back = hands.RestoreKey(backup); // half a key is worse than a dead one
            result = HandResult.Fail(back.Done ? $"{result.Why}. Nothing was removed" : $"{result.Why}. Part of it is gone, and the backup is kept");
        }
        return End(id, result);
    }

    private LineReport RemoveValue(JournalAction entry, PlanLine line, string key, string valueName, string name)
    {
        var value = hands.ReadKey(key)?.Values.FirstOrDefault(v => v.Name.Equals(valueName, StringComparison.OrdinalIgnoreCase));
        if (value is null) { var (gone, _) = store.Intend(entry, []); store.SetState(gone, ActionState.Skipped, "It could not be read, so it cannot be backed up"); return new(line, ActionState.Skipped, "It could not be read, so it cannot be backed up", 0, false, gone); }
        var file = Backups.Save(backupFolder, name, new UndoInfo { ValueKey = key, Value = value });
        var (id, _) = store.Intend(entry with { Undo = new UndoInfo { Backup = file }.ToJson() }, []);
        store.SetState(id, ActionState.Doing);
        var r = hands.DeleteValue(key, value);
        store.SetState(id, ToState(r), r.Why);
        return new LineReport(line, ToState(r), r.Why, 0, false, id);
    }

    private LineReport RemoveEntry(JournalAction entry, PlanLine line, Item item, ScanContext scan, long run)
    {
        var name = $"{run:000000}-{Guid.NewGuid():N}"[..20];
        LineReport End(long id, HandResult r) { store.SetState(id, ToState(r), r.Why); return new LineReport(line, ToState(r), r.Why, 0, false, id); }
        switch (item.Kind)
        {
            case ItemKind.StartupEntry when item.ValueName is not null:
                return RemoveValue(entry, line, item.Path, item.ValueName, name);
            case ItemKind.PathEntry when item.Entry is { } e:
            {
                var old = scan.World.Registry.Open(item.Path)?.Value("Path");
                if (old?.Text is not { } text) return End(store.Intend(entry, []).Id, HandResult.Skip("PATH could not be read"));
                if (PathParts.Without(text, e.Command) is not { } cut) return End(store.Intend(entry, []).Id, HandResult.Skip("It is no longer in PATH"));
                var info = new UndoInfo { ValueKey = item.Path, Value = ValueBackup.From(old), PathPart = cut.Part, PathIndex = cut.Index };
                Backups.Save(backupFolder, name, info);
                var (id, _) = store.Intend(entry with { Undo = info.ToJson() }, []);
                store.SetState(id, ActionState.Doing);
                return End(id, hands.ChangeValue(item.Path, ValueBackup.From(old), ValueBackup.From(RegValue.FromText(old.Name, cut.Others, old.Type))));
            }
            case ItemKind.ScheduledTask:
            {
                if (hands.ReadTask(item.Path) is not { } xml) return End(store.Intend(entry, []).Id, HandResult.Skip("The task could not be read, so it cannot be saved"));
                var (id, _) = store.Intend(entry with { Undo = new UndoInfo { TaskXml = xml }.ToJson() }, []);
                store.SetState(id, ActionState.Doing);
                return End(id, hands.DeleteTask(item.Path, xml));
            }
            default:
                return End(store.Intend(entry, []).Id, HandResult.Skip("Unhaunt may not change entries of this kind"));
        }
    }

    private LineReport Uninstall(JournalAction entry, PlanLine line, InstalledApp app, ScanContext scan)
    {
        var (id, _) = store.Intend(entry, []);
        store.SetState(id, ActionState.Doing);
        var (how, what, process) = Uninstaller.Start(app, scan.World.Files, guard, hands);
        process?.Dispose();
        var (state, note) = how switch
        {
            UninstallStart.Started => (ActionState.Done, "Its own uninstaller was started"),
            UninstallStart.Removed => (ActionState.Done, "Windows removed it for your account"),
            UninstallStart.Declined => (ActionState.Skipped, "Windows asked for permission and got no"),
            UninstallStart.Preview => (ActionState.Skipped, "Preview: nothing was started"),
            _ => (ActionState.Failed, what ?? "Its uninstaller did not start"),
        };
        store.SetState(id, state, note);
        return new LineReport(line, state, note, 0, false, id);
    }

    /// <summary>Windows removes its previous version itself. Unhaunt only opens the page.</summary>
    private LineReport OpenStoragePage(JournalAction entry, PlanLine line)
    {
        guard.DemandSystem();
        var (id, _) = store.Intend(entry with { Size = 0 }, []);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:storagerecommendations") { UseShellExecute = true })?.Dispose();
        store.SetState(id, ActionState.Done, "Windows’ own page is open", size: 0);
        return new LineReport(line, ActionState.Done, "Windows’ own page is open", 0, false, id);
    }

    // ---- Administrator items ------------------------------------------------------------------------------------

    /// <summary>One helper for the whole run, so Windows asks once. A no from the user or a failed check counts for the rest of the run.</summary>
    private HelperAnswer Ask(HelperAsk ask)
    {
        if (_helper is null && _noHelper is null) (_helper, _noHelper) = startHelper?.Invoke() ?? (null, NoHelper);
        return _helper?.Ask(ask) ?? HelperAnswer.No(_noHelper ?? NoHelper);
    }

    private const string NoHelper = "The administrator helper is not part of this version";

    private void SendHelperHome()
    {
        _helper?.Dispose();
        (_helper, _noHelper) = (null, null);
    }

    /// <summary>The helper looks and answers, the journal is written, and only then does the helper act.</summary>
    private LineReport ByHelper(JournalAction entry, PlanLine line, Item item, bool justRemoved)
    {
        var look = Ask(new HelperAsk { Op = HelperOp.Check, Kind = item.Kind, Path = item.Path, ValueName = item.ValueName, Command = item.Entry?.Command, Reason = line.Reason, Job = item.Job, RuleId = item.RuleId, Members = item.Members, Companion = item.Companion, JustRemoved = justRemoved });
        if (!look.Ok) { var (no, _) = store.Intend(entry, []); store.SetState(no, ActionState.Skipped, look.Why); return new(line, ActionState.Skipped, look.Why, 0, false, no); }

        // The helper says what it will do. Crash dumps are a Windows job, but they go to the bin like any file.
        var toBin = look.Disposal == Disposal.Recycle;
        entry = entry with { Disposal = look.Disposal, Undo = look.Receipt is null ? null : new UndoInfo { Receipt = look.Receipt }.ToJson() };
        var (id, pieces) = store.Intend(entry, toBin ? [.. look.Pieces.Select(p => new Piece(0, p.Entry.Path, null, p.Size, p.Seal, ActionState.Intended, null, p.Entry.IsFolder))] : []);
        store.SetState(id, ActionState.Doing);
        var did = Ask(new HelperAsk { Op = HelperOp.Go, Ticket = look.Ticket });
        if (look.Pieces.Count > 0 && did.Results.Count == look.Pieces.Count)
        {
            var done = did.Results.Select((r, i) => (r, i)).Where(x => x.r.Done).ToList();
            if (toBin) store.SetPieces([.. pieces.Select((p, i) => p with { BinPath = did.Results[i].Place, State = ToState(did.Results[i]), Note = did.Results[i].Why })]);
            return Finish(line, id, done.Count, look.Pieces.Count, did.Results.FirstOrDefault(r => !r.Done)?.Why, done.Sum(x => look.Pieces[x.i].Size), toBin);
        }
        // No answer about the pieces: Recover looks at the disk and says what is true.
        if (look.Pieces.Count > 0)
        {
            Label(store.Action(id)!, did.Why ?? "The administrator helper went away");
            var now = store.Action(id)!;
            return new(line, now.State, now.Note, now.State == ActionState.Done ? now.Size : 0, toBin, id);
        }
        var state = did.Results.Count == 1 ? ToState(did.Results[0]) : ActionState.Failed;
        var size = state == ActionState.Done && item.Kind == ItemKind.WindowsJob ? item.Size : 0;
        var note = did.Why ?? (state == ActionState.Done ? item.Repair?.Explain : null);
        store.SetState(id, state, note, size: size);
        return new LineReport(line, state, note, size, false, id);
    }

    private LineReport Repair(JournalAction entry, PlanLine line, Item item, ScanContext scan)
    {
        LineReport End(long id, HandResult r, string? note = null) { store.SetState(id, ToState(r), r.Why ?? note); return new LineReport(line, ToState(r), r.Why ?? note, 0, false, id); }
        if (item.Repair is not { } plan || scan.World.Files.Stat(item.Path) is not { } seen) return End(store.Intend(entry, []).Id, HandResult.Skip("It is no longer there"));
        if (line.Reason == Reason.MovedTarget)
        {
            if (seen.Size > 1 << 20 || scan.World.Files.ReadHead(item.Path, (int)seen.Size) is not { } old) return End(store.Intend(entry, []).Id, HandResult.Skip("The shortcut could not be read"));
            var (id, _) = store.Intend(entry with { Undo = new UndoInfo { OldBytes = old }.ToJson() }, []);
            store.SetState(id, ActionState.Doing);
            var r = hands.Repoint(seen, plan.NewValue);
            if (r.Done && scan.World.Files.ReadHead(item.Path, 1 << 20) is { } changed) store.SetState(id, ActionState.Doing, undo: new UndoInfo { OldBytes = old, NewBytes = changed }.ToJson());
            return End(id, r, plan.Explain);
        }
        var folder = item.Path[..item.Path.LastIndexOf('\\')];
        var to = folder + "\\" + plan.NewValue;
        var (rename, _) = store.Intend(entry with { Undo = new UndoInfo { NewPath = to }.ToJson() }, []);
        store.SetState(rename, ActionState.Doing);
        return End(rename, hands.Rename(seen, to), plan.Explain);
    }

    // ---- Undo ---------------------------------------------------------------------------------------------------

    public UndoReport UndoRun(long run, IFiles files) => UndoAll([.. store.Actions(run).Reverse().Where(a => a.CanUndo).Select(a => a.Id)], files);
    public UndoReport UndoGroup(long run, string group, IFiles files) => UndoAll([.. store.Actions(run).Reverse().Where(a => a.CanUndo && a.Group == group).Select(a => a.Id)], files);
    public UndoReport Undo(long action, IFiles files) => UndoAll([action], files);

    /// <summary>One helper for all of them, so Windows asks once.</summary>
    private UndoReport UndoAll(IReadOnlyList<long> actions, IFiles files)
    {
        lock (_one)
        {
            try { return actions.Aggregate(new UndoReport(0, 0, []), (sum, a) => sum + UndoOne(a, files)); }
            finally { SendHelperHome(); }
        }
    }

    private UndoReport UndoOne(long action, IFiles files)
    {
        if (store.Action(action) is not { CanUndo: true } a) return new UndoReport(0, 0, ["This cannot be undone"]);
        UndoReport report;
        try
        {
            var info = UndoInfo.From(a.Undo);
            report = a.Disposal == Disposal.Recycle ? UndoRecycle(a, files, info?.Receipt)
                : info?.Receipt is { } receipt ? UndoByHelper(a, receipt)
                : a.Disposal == Disposal.Repair ? UndoRepair(a, files, info) : UndoRegistry(a, info);
        }
        catch (Exception x) when (IsExpected(x))
        {
            report = new UndoReport(0, 0, [$"{a.Title}: {x.Message}"]);
        }
        if (report.Restored > 0) store.NoteUndo(a.RuleId ?? a.Group);
        return report;
    }

    private UndoReport UndoByHelper(JournalAction a, string receipt)
    {
        var back = Ask(new HelperAsk { Op = HelperOp.Undo, Receipt = receipt });
        if (back.Ok) store.SetState(a.Id, ActionState.Undone, back.Why ?? "Put back");
        return new UndoReport(back.Ok ? 1 : 0, 0, back.Why is null ? [] : [$"{a.Title}: {back.Why}"]);
    }

    private UndoReport UndoRecycle(JournalAction a, IFiles files, string? receipt)
    {
        var notes = new List<string>();
        int restored = 0, beside = 0;
        var pieces = store.Pieces(a.Id).Where(p => p.State == ActionState.Done).ToList();
        // What an administrator took away goes back into a place where only administrators may write.
        IReadOnlyList<HandResult> asked = [];
        if (receipt is not null)
        {
            var answer = Ask(new HelperAsk { Op = HelperOp.Undo, Receipt = receipt, Places = [.. pieces.Select(p => new HelperPlace(p.Path, p.BinPath))] });
            if (answer.Results.Count != pieces.Count) return new UndoReport(0, 0, [$"{a.Title}: {answer.Why ?? "The administrator helper went away"}"]);
            asked = answer.Results;
        }
        for (var i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            var name = WinPath.Name(p.Path);
            var r = receipt is not null ? asked[i] : FromBin.Restore(hands, files, p.Path, p.BinPath, p.Print);
            if (r.State == HandState.Skipped) { notes.Add($"{name} is no longer in the Recycle Bin"); store.SetPieces([p with { State = ActionState.Emptied }]); continue; }
            if (!r.Done) { notes.Add($"{name}: {r.Why}"); continue; }
            restored++;
            if (!WinPath.Same(r.Place!, p.Path)) { beside++; notes.Add($"{name} came back as {WinPath.Name(r.Place!)}, because its old place is taken"); }
            if (r.Why is not null) notes.Add($"{name} is back, but it changed while it was in the Recycle Bin");
            store.SetPieces([p with { State = ActionState.Undone, Path = r.Place!, BinPath = null, Note = r.Why }]);
        }
        Settle(a.Id, notes.Count > 0 ? string.Join(". ", notes.Take(3)) : null);
        return new UndoReport(restored, beside, notes);
    }

    /// <summary>The old name first, then "name (restored)", "name (restored 2)" and so on.</summary>
    public static IEnumerable<string> Names(string path) => FromBin.Names(path);

    private UndoReport UndoRepair(JournalAction a, IFiles files, UndoInfo? info)
    {
        HandResult r;
        if (info is null) r = HandResult.Fail("Its backup is gone");
        else if (info.OldBytes is not null) r = info.NewBytes is null ? HandResult.Fail("The shortcut was changed by something else") : hands.PutBack(a.Path, info.NewBytes, info.OldBytes);
        else if (files.Stat(info.NewPath!) is not { } now) r = HandResult.Fail("The renamed file is gone");
        else r = hands.Rename(now, a.Path);
        if (r.Done) store.SetState(a.Id, ActionState.Undone, "Put back");
        return r.Done ? new UndoReport(1, 0, []) : new UndoReport(0, 0, [$"{a.Title}: {r.Why}"]);
    }

    private UndoReport UndoRegistry(JournalAction a, UndoInfo? info)
    {
        if (info?.Backup is { } file) info = Backups.Load(backupFolder, file);
        var r = info switch
        {
            null => HandResult.Fail("Its backup is gone"),
            { Key: { } key } => hands.RestoreKey(key),
            { TaskXml: { } xml } => hands.RestoreTask(a.Path, xml),
            { PathPart: { } part, ValueKey: { } key } => PathParts.PutBack(hands, key, part, info.PathIndex, info.Value!),
            { Value: { } value, ValueKey: { } key } => hands.ChangeValue(key, null, value),
            _ => HandResult.Fail("Its backup is empty"),
        };
        if (r.Done) store.SetState(a.Id, ActionState.Undone, r.Why ?? "Put back");
        return new UndoReport(r.Done ? 1 : 0, 0, r.Why is null ? [] : [$"{a.Title}: {r.Why}"]);
    }

    // ---- After a crash ------------------------------------------------------------------------------------------

    /// <summary>Compares unfinished journal entries with the disk and labels them. It changes nothing but the journal.</summary>
    public IReadOnlyList<JournalAction> Recover(IFiles files)
    {
        _files = files;
        lock (_one)
        {
            var open = store.Unfinished();
            foreach (var a in open) Label(a, "The PC or the app stopped in the middle");
            // Also a run that stopped between two items: every item is labelled, but nobody wrote down the end.
            foreach (var run in open.Select(a => a.RunId).Concat(store.OpenRuns()).Distinct())
            {
                var all = store.Actions(run).Where(a => a.State == ActionState.Done).ToList();
                store.FinishRun(run, all.Where(a => a.Disposal != Disposal.Recycle).Sum(a => a.Size), all.Where(a => a.Disposal == Disposal.Recycle).Sum(a => a.Size), "Stopped in the middle. Nothing was deleted afterwards");
            }
            return [.. open.Select(a => store.Action(a.Id)!)];
        }
    }

    private IFiles? _files;

    private void Label(JournalAction a, string why)
    {
        var files = _files ?? fresh().World.Files;
        if (a.State == ActionState.Intended) { store.SetState(a.Id, ActionState.Skipped, $"{why}. It was not touched"); return; }
        switch (a.Disposal)
        {
            case Disposal.Recycle:
            {
                var pieces = new List<Piece>();
                foreach (var p in store.Pieces(a.Id))
                {
                    if (p.State != ActionState.Intended) { pieces.Add(p); continue; }
                    var bin = files.Exists(p.Path) == Presence.Found ? null : hands.FindInBin(p.Path, a.Changed.AddMinutes(-1));
                    pieces.Add(files.Exists(p.Path) == Presence.Found ? p with { State = ActionState.Skipped, Note = "Not touched" }
                        : bin is not null ? p with { State = ActionState.Done, BinPath = bin } : p with { State = ActionState.Failed, Note = "Not at its place and not in the Recycle Bin" });
                }
                store.SetPieces(pieces);
                var done = pieces.Where(p => p.State == ActionState.Done).ToList();
                store.SetState(a.Id, done.Count > 0 ? ActionState.Done : pieces.Any(p => p.State == ActionState.Failed) ? ActionState.Failed : ActionState.Skipped,
                    done.Count > 0 ? $"{why}. {done.Count:N0} of {pieces.Count:N0} went to the Recycle Bin" : $"{why}. Nothing went to the Recycle Bin", size: done.Sum(p => p.Size), files: done.Count);
                break;
            }
            case Disposal.DeleteNow:
                store.SetState(a.Id, ActionState.Failed, $"{why}. Some of these cache files were already deleted, the rest is still there");
                break;
            case Disposal.Repair:
            {
                var info = UndoInfo.From(a.Undo);
                if (info?.NewPath is { } to) store.SetState(a.Id, files.Exists(a.Path) == Presence.Missing && files.Exists(to) == Presence.Found ? ActionState.Done : ActionState.Skipped, why);
                else if (info?.OldBytes is { } old && files.ReadHead(a.Path, 1 << 20) is { } now && !now.AsSpan().SequenceEqual(old)) store.SetState(a.Id, ActionState.Done, why, (info with { NewBytes = now }).ToJson());
                else store.SetState(a.Id, ActionState.Skipped, $"{why}. It was not touched");
                break;
            }
            case Disposal.RunJob when a.Undo is null:
                store.SetState(a.Id, ActionState.Failed, $"{why}. Windows’ own tool may not have finished");
                break;
            default:
                store.SetState(a.Id, StillThere(a) ? ActionState.Skipped : ActionState.Done, StillThere(a) ? $"{why}. It was not touched" : $"{why}. Undo puts back what is missing");
                break;
        }
    }

    /// <summary>True only when every bit of it is still in place. A key that lost a part counts as removed, so undo stays possible.</summary>
    private bool StillThere(JournalAction a)
    {
        var info = UndoInfo.From(a.Undo);
        if (info?.Backup is { } file) info = Backups.Load(backupFolder, file);
        return info switch
        {
            { Receipt: not null } => false, // only the helper knows, and undo puts back nothing that is still there
            { Key: { } key } => key.IsIn(hands.ReadKey(key.Key)),
            { TaskXml: not null } => hands.ReadTask(a.Path) is not null,
            { PathPart: { } part, ValueKey: { } key } => hands.ReadKey(key)?.Values.FirstOrDefault(v => v.Name.Equals("Path", StringComparison.OrdinalIgnoreCase)) is { } v && (new RegValue(v.Name, v.Type, v.Data).Text ?? "").Split(';').Contains(part, StringComparer.OrdinalIgnoreCase),
            { Value: { } value, ValueKey: { } key } => hands.ReadKey(key)?.Values.Any(value.Same) == true,
            _ => true,
        };
    }

    // ---- The bin ------------------------------------------------------------------------------------------------

    /// <summary>Once nothing of it is in the bin any more, the whole action is over.</summary>
    private void Settle(long action, string? note = null)
    {
        var all = store.Pieces(action);
        if (all.Any(p => p.State == ActionState.Done)) return;
        int back = all.Count(p => p.State == ActionState.Undone), gone = all.Count(p => p.State == ActionState.Emptied);
        store.SetState(action, back > 0 ? ActionState.Undone : ActionState.Emptied, note ?? (back == 0 ? "Emptied from the Recycle Bin" : gone == 0 ? "Put back" : $"{back:N0} put back, {gone:N0} emptied from the Recycle Bin"));
    }

    /// <summary>
    /// The owner may empty the bin or put things back in File Explorer. Then there is nothing left to undo here, and what was
    /// emptied counts as freed. Something put back keeps the day it was made. What an app made anew at the same place is younger.
    /// </summary>
    private void Notice(IFiles files)
    {
        foreach (var group in store.InBin().GroupBy(x => x.Action))
        {
            var gone = InBin(group.Select(x => x.Piece), files, Presence.Missing);
            if (gone.Count == 0 || store.Action(group.Key) is not { } a) continue;
            bool Back(Piece p) => files.Stat(p.Path) is { } now && now.IsFolder == p.IsFolder && now.CreatedUtc < a.Changed;
            // An undo by the helper may have been cut short before the access rights were back. Undo finishes that.
            if (UndoInfo.From(a.Undo)?.Receipt is not null) gone.RemoveAll(Back);
            var now = gone.Select(p => p with { State = Back(p) ? ActionState.Undone : ActionState.Emptied, BinPath = null }).ToList();
            if (now.Count == 0) continue;
            store.SetPieces(now);
            if (now.Any(p => p.State == ActionState.Undone)) store.NoteUndo(a.RuleId ?? a.Group);
            Settle(a.Id);
        }
    }

    private static List<Piece> InBin(IEnumerable<Piece> pieces, IFiles files, Presence wanted)
    {
        var all = pieces.ToList();
        var there = InParallel.Map(all, p => files.Exists(p.BinPath!));
        return [.. all.Where((_, i) => there[i] == wanted)];
    }

    /// <summary>How much of the bin is this app's own.</summary>
    public (int Items, long Bytes) Waiting(IFiles files)
    {
        // While a clean or an undo is under way, its notes are not finished. The next look catches up.
        if (_one.TryEnter()) try { Notice(files); } finally { _one.Exit(); }
        var there = InBin(store.InBin().Select(x => x.Piece), files, Presence.Found);
        return (there.Count, there.Sum(p => p.Size));
    }

    /// <summary>Empties only what this app put in the bin. The interface asks for a yes first.</summary>
    public (int Items, long Bytes, IReadOnlyList<string> Notes) EmptyOurs(IFiles files, CancellationToken stop = default)
    {
        lock (_one)
        {
            int items = 0;
            long bytes = 0;
            var notes = new List<string>();
            Notice(files);
            try
            {
                foreach (var group in store.InBin().GroupBy(x => x.Action))
                {
                    // Folders that came from an administrator's place still refuse the user, even in the user's own bin.
                    var receipt = UndoInfo.From(store.Action(group.Key)?.Undo)?.Receipt;
                    var refused = new List<(Piece Piece, string? Why)>();
                    void Gone(IReadOnlyList<Piece> gone) { items += gone.Count; bytes += gone.Sum(p => p.Size); if (gone.Count > 0) store.SetPieces([.. gone.Select(p => p with { State = ActionState.Emptied, BinPath = null })]); }
                    // Null: it was not touched, because it is gone already or the owner pressed Stop.
                    HandResult? Purge(Piece p)
                    {
                        if (stop.IsCancellationRequested || files.Exists(p.BinPath!) == Presence.Missing) return null;
                        try { return hands.Purge(p.BinPath!, p.Path); }
                        catch (Exception x) when (IsExpected(x)) { return HandResult.Fail(x.Message); }
                    }
                    // Written down in parts. Should the PC stop in between, the next look finds the rest of a part gone from the bin.
                    foreach (var part in group.Select(x => x.Piece).Chunk(200))
                    {
                        if (stop.IsCancellationRequested) return (items, bytes, notes);
                        var did = InParallel.Map(part, Purge, atLeast: hands.ManyAtOnce ? 4 : int.MaxValue);
                        Gone([.. part.Where((_, i) => did[i] is { Done: true })]);
                        for (var i = 0; i < part.Length; i++) if (did[i] is { Done: false } r) refused.Add((part[i], r.Why));
                    }
                    if (stop.IsCancellationRequested) return (items, bytes, notes);
                    if (receipt is not null && refused.Count > 0)
                    {
                        var answer = Ask(new HelperAsk { Op = HelperOp.Empty, Receipt = receipt, Places = [.. refused.Select(x => new HelperPlace(x.Piece.Path, x.Piece.BinPath))] });
                        for (var i = 0; i < refused.Count; i++)
                        {
                            var r = answer.Results.Count == refused.Count ? answer.Results[i] : HandResult.Fail(answer.Why ?? "The administrator helper went away");
                            if (r.Done) Gone([refused[i].Piece]);
                            refused[i] = (refused[i].Piece, r.Done ? null : r.Why ?? refused[i].Why);
                        }
                        refused.RemoveAll(x => x.Why is null);
                    }
                    notes.AddRange(refused.Select(x => $"{WinPath.Name(x.Piece.Path)}: {x.Why}"));
                    Settle(group.Key);
                }
            }
            finally { SendHelperHome(); if (items > 0) hands.BinChanged(); }
            return (items, bytes, notes);
        }
    }

    /// <summary>History, undo details and backups older than 90 days.</summary>
    public void DropOld()
    {
        foreach (var undo in store.DropOld())
        {
            try
            {
                var info = UndoInfo.From(undo);
                if (info?.Backup is { } file && file == Path.GetFileName(file)) foreach (var f in new[] { file, Path.ChangeExtension(file, ".reg") }) File.Delete(Path.Combine(backupFolder, f));
                if (info?.Receipt is { } receipt && IsName(receipt)) DropReceipt(receipt);
            }
            catch (Exception x) when (IsExpected(x)) { } // an old file that stays does no harm, and the app must open
        }
    }

    private static bool IsName(string text) => text.Length == 32 && text.All(char.IsAsciiHexDigitLower);

    /// <summary>The helper's own record of an old administrator item, with the drivers it saved. The user may remove these.</summary>
    private void DropReceipt(string name)
    {
        var folder = Path.Combine(backupFolder, "admin");
        var file = Path.Combine(folder, name + ".json");
        if (!File.Exists(file) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
        using (var record = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file)))
            if (record.RootElement.TryGetProperty("Drivers", out var drivers) && drivers.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var d in drivers.EnumerateArray().Select(d => d.GetString()).OfType<string>().Where(IsName))
                    if (Path.Combine(folder, d) is var saved && Directory.Exists(saved) && (File.GetAttributes(saved) & FileAttributes.ReparsePoint) == 0) Directory.Delete(saved, recursive: true);
        File.Delete(Path.ChangeExtension(file, ".reg"));
        File.Delete(file);
    }
}

/// <summary>One part of PATH out, and in again.</summary>
public static class PathParts
{
    public static (string Part, int Index, string Others)? Without(string path, string part)
    {
        var parts = path.Split(';').ToList();
        var index = parts.FindIndex(p => p.Trim().Equals(part, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        var old = parts[index];
        parts.RemoveAt(index);
        return (old, index, string.Join(';', parts));
    }

    /// <summary>PATH may have changed since, so only the missing part goes back in.</summary>
    public static HandResult PutBack(IHands hands, string key, string part, int index, ValueBackup before)
    {
        var now = hands.ReadKey(key)?.Values.FirstOrDefault(v => v.Name.Equals("Path", StringComparison.OrdinalIgnoreCase));
        if (now is null) return hands.ChangeValue(key, null, before);
        var parts = (new RegValue(now.Name, now.Type, now.Data).Text ?? "").Split(';').ToList();
        if (parts.Contains(part, StringComparer.OrdinalIgnoreCase)) return HandResult.Ok();
        parts.Insert(Math.Min(index, parts.Count), part);
        return hands.ChangeValue(key, now, ValueBackup.From(RegValue.FromText(now.Name, string.Join(';', parts), now.Type)));
    }
}
