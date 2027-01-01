using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Executor;

namespace Cleaner.Helper;

/// <summary>
/// The helper's side of the conversation. It believes nothing it is told: it looks for the item itself, gathers every
/// fact itself and asks the same judge as the app. What the judge blocks stays, whoever asks. Dead entries must be proven.
/// Files that are only somebody's opinion may go, because the owner can tick those too, but never further than the Recycle Bin.
/// </summary>
public sealed class HelperServer(World world, Func<ScanContext> look, ChangeGuard guard, IHands hands, IAdminHands admin, Vault vault, Action<string>? log = null, Func<string, bool>? closedToUser = null)
{
    private const int MostAsks = 2000;

    private sealed record Ticket(Item Item, Reason Reason, Disposal Disposal, IReadOnlyList<HelperPiece> Pieces, string Receipt);

    private readonly Dictionary<int, Ticket> _tickets = [];
    private readonly HashSet<WindowsJobId> _ran = [];
    private readonly AdminJobs _jobs = new(world, hands, admin, vault);
    private ScanContext? _scan;
    private int _last;
    private bool _pointMade;

    /// <summary>Answers until the other side says goodbye, goes away, stays silent for too long or says something wrong.</summary>
    public async Task Serve(Stream line, TimeSpan patience, CancellationToken stop)
    {
        for (var i = 0; i < MostAsks; i++)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            wait.CancelAfter(patience);
            HelperAsk? ask;
            try { ask = await Wire.Receive<HelperAsk>(line, Wire.LongestAsk, wait.Token).ConfigureAwait(false); }
            catch (Exception x) when (x is InvalidDataException or IOException or OperationCanceledException) { log?.Invoke($"Closed: {x.Message}"); return; }
            if (ask is null || ask.Op == HelperOp.Bye) return;
            var answer = Answer(ask, stop);
            try { Wire.Send(line, answer); }
            catch (IOException) { return; }
        }
    }

    public HelperAnswer Answer(HelperAsk ask, CancellationToken stop = default)
    {
        try
        {
            return ask.Op switch
            {
                HelperOp.Check => Check(ask, stop), HelperOp.Go => Go(ask.Ticket, stop), HelperOp.Undo => Undo(ask.Receipt, ask.Places), HelperOp.Empty => Empty(ask.Receipt, ask.Places),
                _ => HelperAnswer.No("The helper does not know this"),
            };
        }
        catch (Exception x) when (x is not OutOfMemoryException)
        {
            // Whatever broke, the answer is no.
            return HelperAnswer.No(x is ChangeRefusedException or IOException or UnauthorizedAccessException ? x.Message : "The helper could not finish a check");
        }
    }

    // ---- Is it really so? ---------------------------------------------------------------------------------------

    private string? WhyNotNow()
    {
        var pc = world.System.State();
        if (pc.ManagedPc) return "This PC is managed by an organisation, so administrator items stay off";
        return pc.DriveFailing == Presence.Found ? "Windows says this drive is failing. Back up first" : null;
    }

    private HelperAnswer Check(HelperAsk ask, CancellationToken stop)
    {
        if (WhyNotNow() is { } no) return HelperAnswer.No(no);
        _scan ??= look();
        var gather = new Gatherer(_scan);
        if (Find(ask, _scan, gather) is not { } found) return HelperAnswer.No("The helper did not find this itself");
        var item = gather.Refresh(found);
        if (item.Kind == ItemKind.FileGroup && item.Members.Count == 0) return HelperAnswer.No("Everything in it changed or went after the scan");
        if (!Allowed(item)) return HelperAnswer.No("This is a preview");

        // The helper itself may do everything, so the place says whether this is its work, or Windows, asked with the user's own rights.
        if (!_scan.Judge.NeedsAdmin(item) && !(item.Kind is ItemKind.File or ItemKind.Folder && closedToUser?.Invoke(item.Path) == true)) return HelperAnswer.No("This does not need an administrator");
        var facts = gather.Gather(item, ask.Reason, justBefore: true);
        if (ask.JustRemoved && facts.Leftover is { StillInstalled: null } l) facts = facts with { Leftover = l with { UninstalledThisSession = true } };
        var d = gather.Decide(facts, ask.Reason);
        var isJob = ask.Reason == Reason.WindowsJob;
        if (d.Verdict == Verdict.Blocked || isJob && d.Checks.Any(c => !c.Passed)) return HelperAnswer.No(d.Why);
        if (d.Verdict != Verdict.Proven && ask.Reason is Reason.DeadRegistryEntry or Reason.DeadSystemEntry) return HelperAnswer.No($"No longer certain: {d.Why}");

        IReadOnlyList<FileEntry> files = item.Kind == ItemKind.WindowsJob ? _jobs.Files(item.Job!.Value) : item.Members.Count > 0 ? item.Members : item.IsOnDisk && world.Files.Stat(item.Path) is { } e ? [e] : [];
        var disposal = files.Count > 0 && isJob ? Disposal.Recycle : d.Disposal;
        long Size(FileEntry f) => !f.IsFolder ? f.Size : isJob ? gather.Report(f.Path).Size : item.Size;
        if (disposal == Disposal.Recycle && files.Sum(Size) > (world.System.BinRoom(files[0].Path[..3]) ?? 0)) return HelperAnswer.No(BinFit.Why);
        var pieces = files.Select(f => new HelperPiece(f, Size(f), disposal == Disposal.Recycle ? Seal.Of(world.Files, f.Path, stop) : null)).ToList();
        var ticket = new Ticket(item, ask.Reason, disposal, pieces, Vault.NewName());
        _tickets[++_last] = ticket;
        return new HelperAnswer { Ok = true, Ticket = _last, Disposal = disposal, Pieces = disposal is Disposal.Recycle or Disposal.DeleteNow ? pieces : [], Receipt = disposal == Disposal.DeleteNow || !d.CanUndo ? null : ticket.Receipt };
    }

    private bool Allowed(Item i) => i.IsOnDisk ? i.Members.Count > 0 ? i.Members.All(m => guard.AllowsPath(m.Path)) : guard.AllowsPath(i.Path)
        : i.IsRegistry ? guard.AllowsKey(i.Path) : guard.AllowsSystem;

    /// <summary>The item as the helper sees it. The words of the other side only say where to look.</summary>
    private static Item? Find(HelperAsk ask, ScanContext scan, Gatherer gather)
    {
        if (ask.Reason is Reason.MovedTarget or Reason.WrongExtension or Reason.UnusableName) return Mend(ask, scan, gather);
        switch (ask.Kind)
        {
            case ItemKind.WindowsJob:
                return ask.Reason == Reason.WindowsJob && ask.Job is { } id && WindowsJobs.All.FirstOrDefault(j => j.Id == id) is { } job && job.Id != WindowsJobId.PreviousWindows && job.Offer(scan, out var size)
                    ? new Item { Kind = ItemKind.WindowsJob, Path = id.Snake(), Title = job.Title, Job = id, Size = size } : null;
            case ItemKind.File:
                return WinPath.Normalize(ask.Path) is { } file && gather.FromFile(file) is { } one ? one with { Companion = ask.Companion } : null;
            case ItemKind.Folder:
                return WinPath.Normalize(ask.Path) is { } folder ? gather.FromFolder(folder) : null;
            case ItemKind.FileGroup:
                // Only files that are inside the named folder and still exactly what the owner saw.
                return WinPath.Normalize(ask.Path) is { } place && ask.Members.Count > 0 && ask.Members.All(m => WinPath.Normalize(m.Path) is { } p && WinPath.IsInside(p, place))
                    && (ask.RuleId is null || scan.Rules.Rules.Any(r => r.Id == ask.RuleId)) ? Gatherer.FromGroup(place, WinPath.Name(place), ask.Members, ask.RuleId) : null;
            case ItemKind.RegistryKey or ItemKind.RegistryValue when ask.Reason == Reason.DeadRegistryEntry:
                return scan.Registry.All().FirstOrDefault(l => RegPath.Same(l.Key, ask.Path) && string.Equals(l.ValueName, ask.ValueName, StringComparison.OrdinalIgnoreCase)) is { } link ? gather.FromRegistry(link) : null;
            case ItemKind.RegistryKey when RegPath.Normalize(ask.Path) is { } key:
                return gather.FromKey(key, RegPath.Name(key));
            case ItemKind.Service or ItemKind.ScheduledTask or ItemKind.StartupEntry or ItemKind.Shortcut or ItemKind.PathEntry or ItemKind.FirewallRule:
                return scan.World.System.Entries(ask.Kind)?.FirstOrDefault(e => e.Location.Equals(ask.Path, StringComparison.OrdinalIgnoreCase) && string.Equals(e.ValueName, ask.ValueName, StringComparison.OrdinalIgnoreCase)
                    && (ask.Command is null || e.Command == ask.Command)) is { } entry ? gather.FromEntry(entry) : null;
            default:
                return null;
        }
    }

    /// <summary>What a repair would write is worked out here again. The other side cannot suggest a name or a target.</summary>
    private static Item? Mend(HelperAsk ask, ScanContext scan, Gatherer gather)
    {
        if (ask.Reason == Reason.MovedTarget)
        {
            return scan.World.System.Entries(ItemKind.Shortcut)?.FirstOrDefault(e => e.Location.Equals(ask.Path, StringComparison.OrdinalIgnoreCase)) is { } entry && gather.FromEntry(entry) is { } link
                && Repairs.MovedTargets(scan, link) is [var target] ? link with { Repair = new RepairPlan(target, $"Point it at {target}") } : null;
        }
        // A name Windows cannot open is not a plain path, but the folder it is in must be one.
        var cut = ask.Path.LastIndexOf('\\');
        var path = ask.Reason == Reason.UnusableName && cut > 2 && WinPath.Normalize(ask.Path[..cut]) is { } folder ? folder + ask.Path[cut..] : WinPath.Normalize(ask.Path);
        if (path is null || gather.FromFile(path) is not { Kind: ItemKind.File } file) return null;
        return (ask.Reason == Reason.UnusableName ? Repairs.UsableNames(path) : Repairs.RightNames(scan, path)) is [var name] ? file with { Repair = new RepairPlan(name, $"Rename it to {name}") } : null;
    }

    // ---- Do it --------------------------------------------------------------------------------------------------

    private HelperAnswer Go(int number, CancellationToken stop)
    {
        if (!_tickets.Remove(number, out var t)) return HelperAnswer.No("The helper has not checked this");
        if (WhyNotNow() is { } no) return HelperAnswer.No(no);
        if (t.Item.Job is { } job && !_ran.Add(job)) return HelperAnswer.No("This job already ran");
        if (t.Disposal is Disposal.BackUpAndRemove or Disposal.SaveAndRemove or Disposal.RunJob && !_pointMade && guard.AllowsSystem) { _pointMade = true; admin.RestorePoint("Before Unhaunt cleaned"); }
        IReadOnlyList<HandResult> results = t.Disposal switch
        {
            Disposal.Recycle => Recycle(t, stop),
            Disposal.DeleteNow when t.Item.Kind == ItemKind.FileGroup && t.Reason == Reason.RebuildableCache => hands.Delete([.. t.Pieces.Select(p => p.Entry)], stop),
            Disposal.BackUpAndRemove or Disposal.SaveAndRemove => [Remove(t)],
            Disposal.Repair => [Repair(t)],
            Disposal.RunJob => [_jobs.Run(t.Item.Job!.Value, t.Receipt, stop)],
            _ => [HandResult.Skip("The helper does not do this")],
        };
        return new HelperAnswer { Ok = results.Any(r => r.Done), Why = results.FirstOrDefault(r => !r.Done)?.Why ?? results.FirstOrDefault()?.Why, Results = results, Receipt = t.Receipt };
    }

    /// <summary>What lies in the bin can be changed there, so what went is written down where only administrators can write.</summary>
    private IReadOnlyList<HandResult> Recycle(Ticket t, CancellationToken stop)
    {
        var pieces = t.Pieces.Select(p => new BinPiece(p.Entry.Path, p.Seal, p.Entry.FileId, hands.ReadRights(p.Entry.Path))).ToList();
        vault.Save(t.Receipt, new Receipt { Kind = t.Item.Kind, Path = t.Item.Path, Pieces = pieces });
        var results = pieces.Select(p => p.Rights is null ? HandResult.Skip("Windows does not say who may use it, so an undo would not be complete") : HandResult.Skip("Stopped before the end")).ToArray();
        foreach (var part in Enumerable.Range(0, pieces.Count).Where(i => pieces[i].Rights is not null).Chunk(200))
        {
            var did = hands.Recycle([.. part.Select(i => t.Pieces[i].Entry)], stop);
            for (var i = 0; i < part.Length; i++) results[part[i]] = did[i];
        }
        return results;
    }

    private HandResult Repair(Ticket t)
    {
        var (path, plan) = (t.Item.Path, t.Item.Repair!);
        if (world.Files.Stat(path) is not { } seen) return HandResult.Skip("It is no longer there");
        Receipt New(UndoInfo undo) => new() { Kind = t.Item.Kind, Path = path, Undo = undo };
        if (t.Reason != Reason.MovedTarget)
        {
            var to = path[..path.LastIndexOf('\\')] + "\\" + plan.NewValue;
            vault.Save(t.Receipt, New(new UndoInfo { NewPath = to }));
            return hands.Rename(seen, to);
        }
        if (seen.Size > 1 << 20 || world.Files.ReadHead(path, (int)seen.Size) is not { } old) return HandResult.Skip("The shortcut could not be read");
        vault.Save(t.Receipt, New(new UndoInfo { OldBytes = old }));
        var r = hands.Repoint(seen, plan.NewValue);
        if (r.Done && world.Files.ReadHead(path, 1 << 20) is { } changed) vault.Save(t.Receipt, New(new UndoInfo { OldBytes = old, NewBytes = changed }), again: true);
        return r;
    }

    private HandResult Remove(Ticket t)
    {
        var item = t.Item;
        void Save(Receipt r) => vault.Save(t.Receipt, r);
        Receipt New(UndoInfo? undo = null) => new() { Kind = item.Kind, Path = item.Path, Undo = undo };
        switch (item.Kind)
        {
            case ItemKind.RegistryKey when item.ValueName is null:
            {
                if (hands.ReadKey(item.Path) is not { } key) return HandResult.Skip("The key could not be read in full, so it cannot be backed up");
                Save(New(new UndoInfo { Key = key }));
                var r = hands.DeleteKey(key);
                if (r.State == HandState.Failed) hands.RestoreKey(key); // half a key is worse than a dead one
                return r;
            }
            case ItemKind.RegistryKey or ItemKind.RegistryValue or ItemKind.StartupEntry when item.ValueName is { } name:
            {
                if (hands.ReadKey(item.Path)?.Values.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } value) return HandResult.Skip("It could not be read, so it cannot be backed up");
                if (item.Entry is { } seen && new RegValue(value.Name, value.Type, value.Data).Text != seen.Command) return HandResult.Skip("It changed after the scan");
                Save(New(new UndoInfo { ValueKey = item.Path, Value = value }));
                return hands.DeleteValue(item.Path, value);
            }
            case ItemKind.PathEntry when item.Entry is { } e:
            {
                if (hands.ReadKey(item.Path)?.Values.FirstOrDefault(v => v.Name.Equals("Path", StringComparison.OrdinalIgnoreCase)) is not { } old || new RegValue(old.Name, old.Type, old.Data).Text is not { } text) return HandResult.Skip("PATH could not be read");
                if (PathParts.Without(text, e.Command) is not { } cut) return HandResult.Skip("It is no longer in PATH");
                Save(New(new UndoInfo { ValueKey = item.Path, Value = old, PathPart = cut.Part, PathIndex = cut.Index }));
                return hands.ChangeValue(item.Path, old, ValueBackup.From(RegValue.FromText(old.Name, cut.Others, old.Type)));
            }
            case ItemKind.ScheduledTask:
            {
                if (hands.ReadTask(item.Path) is not { } xml) return HandResult.Skip("The task could not be read, so it cannot be saved");
                Save(New(new UndoInfo { TaskXml = xml }));
                return hands.DeleteTask(item.Path, xml);
            }
            case ItemKind.Service:
            {
                if (hands.ReadKey(@"HKLM\SYSTEM\CurrentControlSet\Services\" + item.Path) is not { } key) return HandResult.Skip("The service could not be read in full, so it cannot be saved");
                Save(New() with { Service = key });
                return admin.DeleteService(item.Path, key);
            }
            case ItemKind.FirewallRule:
            {
                if (admin.ReadFirewallRule(item.Path) is not { } rule) return HandResult.Skip("Windows has more than one rule like this, so it stays");
                Save(New() with { Firewall = rule });
                return admin.DeleteFirewallRule(rule);
            }
            default:
                return HandResult.Skip("The helper does not do this");
        }
    }

    // ---- Put it back --------------------------------------------------------------------------------------------

    /// <summary>Only from a record that the helper wrote itself. The app's own backups are not good enough here.</summary>
    private HelperAnswer Undo(string? receipt, IReadOnlyList<HelperPlace> places)
    {
        if (vault.Load(receipt) is not { } r) return HelperAnswer.No("The helper has no safe record of this, so it puts nothing back");
        if (r.Pieces.Count > 0) return Each(r, places, Back);
        if (r.Undo is { OldBytes: not null } or { NewPath: not null }) return Unrepair(r);
        if (r.Undo is { } u && (u.Key?.Key ?? u.ValueKey) is { } key && !guard.AllowsKey(key) || r.Undo?.Key is null && r.Undo?.ValueKey is null && !guard.AllowsSystem) return HelperAnswer.No("This is a preview");
        var result = r switch
        {
            { Job: not null } => _jobs.Undo(r),
            { Service: { } service } => admin.RestoreService(r.Path, service),
            { Firewall: { } rule } => admin.RestoreFirewallRule(rule),
            { Undo: { Key: { } k } } => hands.RestoreKey(k),
            { Undo: { TaskXml: { } xml } } => hands.RestoreTask(r.Path, xml),
            { Undo: { PathPart: { } part, ValueKey: { } k, Value: { } before } p } => PathParts.PutBack(hands, k, part, p.PathIndex, before),
            { Undo: { Value: { } value, ValueKey: { } k } } => hands.ChangeValue(k, null, value),
            _ => HandResult.Fail("Its backup is empty"),
        };
        return new HelperAnswer { Ok = result.Done, Why = result.Why, Results = [result] };
    }

    private static HelperAnswer One(HandResult r) => new() { Ok = r.Done, Why = r.Why, Results = [r] };

    private HelperAnswer Unrepair(Receipt r)
    {
        if (!guard.AllowsPath(WinPath.Normalize(r.Path) ?? r.Path[..Math.Max(0, r.Path.LastIndexOf('\\'))] + @"\x")) return HelperAnswer.No("This is a preview");
        if (r.Undo is { OldBytes: { } old } u) return One(u.NewBytes is null ? HandResult.Fail("The shortcut was changed by something else") : hands.PutBack(r.Path, u.NewBytes, old));
        return One(world.Files.Stat(r.Undo!.NewPath!) is { } now ? hands.Rename(now, r.Path) : HandResult.Fail("The renamed file is gone"));
    }

    // ---- The Recycle Bin ----------------------------------------------------------------------------------------

    /// <summary>One answer for each place that was named, in the same order. Only what the receipt lists is touched.</summary>
    private static HelperAnswer Each(Receipt r, IReadOnlyList<HelperPlace> places, Func<BinPiece, string?, HandResult> work)
    {
        var mine = r.Pieces.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var results = places.Select(p =>
        {
            if (!mine.TryGetValue(p.Path, out var piece)) return HandResult.Fail("The helper has no record of this");
            try { return work(piece, p.BinPath); }
            catch (Exception x) when (x is ChangeRefusedException or IOException or UnauthorizedAccessException) { return HandResult.Fail(x.Message); }
        }).ToList();
        return new HelperAnswer { Ok = results.Any(x => x.Done), Why = results.FirstOrDefault(x => !x.Done)?.Why, Results = results };
    }

    /// <summary>The bin belongs to the user, so whatever lies there under the right name must also be the very thing that went.</summary>
    private bool IsIt(BinPiece piece, string path) => piece.FileId is not null && world.Files.Stat(path) is { IsLink: false } now && now.FileId == piece.FileId;

    private HandResult Back(BinPiece piece, string? binPath)
    {
        if (!guard.AllowsPath(piece.Path)) return HandResult.Fail("This is a preview");
        const string other = "It is not what Unhaunt put in the Recycle Bin, so it stays there";
        if (piece.Rights is not { } rights || piece.Seal is null) return HandResult.Fail("The helper’s record of it is not complete");
        if (binPath is null || world.Files.Exists(binPath) != Presence.Found) return Finish(FromBin.Restore(hands, world.Files, piece.Path, binPath, piece.Seal));

        if (!IsIt(piece, binPath)) return HandResult.Fail(other);
        // In the bin the user may do everything with it, and so may every program of the user. So it is closed first, and
        // only then compared: whatever the comparison sees is what goes back.
        if (hands.ReadRights(binPath) is not { } before) return HandResult.Fail("Windows does not say who may use it");
        HandResult Leave(string why) { hands.SetRights(binPath, piece.Path, before); return HandResult.Fail(why); }
        if (hands.CloseRights(binPath, piece.Path) is { Done: false } open) return Leave(open.Why ?? "Windows did not allow it");
        if (!IsIt(piece, binPath)) return Leave(other);
        if (Seal.Of(world.Files, binPath) != piece.Seal) return Leave("It changed while it was in the Recycle Bin. You can still put it back from there yourself");
        var r = FromBin.Restore(hands, world.Files, piece.Path, binPath, null);
        if (r is not { Done: true, Place: { } place }) return Leave(r.Why ?? "Windows did not allow it");
        // Somebody may have swapped it in the last instant.
        if (!IsIt(piece, place) && world.Files.Stat(place) is { } wrong) { hands.Recycle([wrong], default); return HandResult.Fail(other); }
        return Finish(r);

        // Also when an earlier undo was cut short between the two.
        HandResult Finish(HandResult back) => back is { Done: true, Place: { } at } && !hands.SetRights(at, piece.Path, rights).Done
            ? back with { Why = "It is back, but its access rights could not be put back. Only administrators can use it now" } : back;
    }

    private HelperAnswer Empty(string? receipt, IReadOnlyList<HelperPlace> places)
    {
        if (vault.Load(receipt) is not { Pieces.Count: > 0 } r) return HelperAnswer.No("The helper has no safe record of this, so it stays in the Recycle Bin");
        var answer = Each(r, places, (piece, bin) => !guard.AllowsPath(piece.Path) ? HandResult.Fail("This is a preview") : bin is null || !IsIt(piece, bin) ? HandResult.Fail("It is not what Unhaunt put in the Recycle Bin, so it stays there") : hands.Purge(bin, piece.Path));
        hands.BinChanged();
        return answer;
    }
}
