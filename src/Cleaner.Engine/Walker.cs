using Cleaner.Core;
using Cleaner.Policy;

namespace Cleaner.Engine;

/// <summary>What a full walk of one folder found. Links are counted but never entered.</summary>
public sealed record FolderReport
{
    public long Size { get; set; }
    public int Files { get; set; }
    public int Folders { get; set; }
    public int Links { get; set; }
    public bool FullyRead { get; set; } = true;
    public bool CloudOnly { get; set; }
    public DateTime NewestUtc { get; set; } = DateTime.MinValue;
    public DateTime? NewestProgramUtc { get; set; }
    public string? Protected { get; set; }
    /// <summary>The folders or files directly below the walked one that hold something protected.</summary>
    public HashSet<string> ProtectedChildren { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Personal { get; set; }
    public List<string> Programs { get; } = [];
    /// <summary>A few files of the folders inside, whatever their type, to look at more closely.</summary>
    public List<string> Sample { get; } = [];
    public Dictionary<string, (int Count, long Size)> Types { get; } = new(StringComparer.Ordinal);

    internal ulong Content { get; set; }

    /// <summary>Name, size and time of everything inside, in any order. A swapped file changes it even if the totals match.</summary>
    internal static ulong Mix(FileEntry e)
    {
        var h = 14695981039346656037UL;
        foreach (var c in e.Path) h = (h ^ char.ToUpperInvariant(c)) * 1099511628211UL;
        h = (h ^ (ulong)e.Size) * 1099511628211UL;
        h = (h ^ (ulong)(e.IsFolder ? 0 : e.ChangedUtc.Ticks)) * 1099511628211UL;
        return h ^ (h >> 29);
    }

    public string Fingerprint => $"{Files}|{Folders}|{Links}|{Size}|{NewestUtc.Ticks}|{Content:x}";
}

/// <summary>
/// Several folders are read at once, and their parts are put together in the order one thread would have met them. So the
/// answer, down to the fingerprint and the first name in every list, does not depend on which one was read first.
/// </summary>
public sealed class Walker(IFiles files, Places places)
{
    private const int MaxDepth = 60;
    private static int _helpers;

    /// <summary>One folder without what lies in its folders.</summary>
    private sealed class Part
    {
        public bool Read = true, CloudOnly;
        public int Files, Links;
        public long Size;
        public ulong Content;
        public DateTime Newest = DateTime.MinValue;
        public DateTime? NewestProgram;
        public string? Protected, Personal;
        public List<string>? Guarded;
        public List<string> Programs = [], Sample = [];
        public Dictionary<string, (int Count, long Size)> Types = new(StringComparer.Ordinal);
        public List<FileEntry>? Kept;
        public List<Place> Inside = [];
    }

    private sealed class Place(string path, int depth)
    {
        public readonly string Path = path;
        public readonly int Depth = depth;
        public readonly InParallel.Slot<Part> Slot = new();
    }

    /// <param name="keep">Files to hand back, in order, or null for totals only.</param>
    /// <param name="which">Which of them. Asked from several threads at once, so it may only look.</param>
    public FolderReport Walk(string folder, Reason reason = Reason.LooksUnneeded, Action<FileEntry>? keep = null, CancellationToken stop = default, Func<FileEntry, bool>? which = null)
    {
        var report = new FolderReport();
        var strict = places.IsStrictPlace(folder);
        if (files.Stat(folder) is not { } top) { report.FullyRead = false; return report; }
        report.NewestUtc = top.CreatedUtc;
        if (top.IsLink) { report.Links++; return report; }

        var ahead = new System.Collections.Concurrent.ConcurrentStack<Place>();
        var over = false;
        var stack = new Stack<Place>();
        stack.Push(new Place(folder, 0));
        try
        {
            while (stack.TryPop(out var at))
            {
                stop.ThrowIfCancellationRequested();
                if (at.Slot.Claim()) Look(at);
                var part = at.Slot.Wait();
                if (!part.Read) { report.FullyRead = false; continue; }
                Add(report, part);
                if (keep is not null && part.Kept is { } kept) foreach (var e in kept) keep(e);
                foreach (var p in part.Inside) stack.Push(p);
            }
        }
        finally { Volatile.Write(ref over, true); }
        return report;

        void Look(Place at)
        {
            at.Slot.Fill(() => One(at, folder, reason, strict, keep is not null, which));
            // The one that will be needed next lies on top, and one thread is always on it. Only the others are worth a helper.
            var inside = at.Slot.Found?.Inside;
            if (inside is null || inside.Count == 0 || Volatile.Read(ref over)) return;
            ahead.PushRange([.. inside]);
            for (var n = inside.Count - 1; n > 0; n--)
            {
                if (Interlocked.Increment(ref _helpers) > InParallel.Workers) { Interlocked.Decrement(ref _helpers); return; }
                _ = Task.Run(Help, CancellationToken.None);
            }
        }

        void Help()
        {
            try { while (!Volatile.Read(ref over) && !stop.IsCancellationRequested && ahead.TryPop(out var next)) if (next.Slot.Claim()) Look(next); }
            finally { Interlocked.Decrement(ref _helpers); }
        }
    }

    private Part One(Place at, string folder, Reason reason, bool strict, bool keeps, Func<FileEntry, bool>? which)
    {
        var part = new Part();
        if (files.List(at.Path) is not { } children || at.Depth > MaxDepth) { part.Read = false; return part; }
        foreach (var entry in children)
        {
            part.Content += FolderReport.Mix(entry);
            if (places.ProtectedInside(entry, reason) is { } guarded) Guard(entry, guarded);
            if (entry.NewestUtc > part.Newest) part.Newest = entry.NewestUtc;
            if (entry.IsLink) { part.Links++; continue; }
            part.Personal ??= ProtectedTypes.Personal(entry, strict);
            if (entry.IsFolder)
            {
                part.Inside.Add(new Place(entry.Path, at.Depth + 1));
                continue;
            }
            part.Files++;
            part.Size += entry.Size;
            if (part.Sample.Count < 3) part.Sample.Add(entry.Path);
            if (entry.IsCloudOnly) part.CloudOnly = true;
            else if (ProtectedTypes.NeedsLook(entry.Path) && part.Guarded?.Contains(WinPath.ChildOf(entry.Path, folder)!, StringComparer.OrdinalIgnoreCase) != true && ProtectedTypes.HoldsPrivateKey(files.ReadHead(entry.Path, 65_536)))
                Guard(entry, $"a private key ({WinPath.Name(entry.Path)})");
            if (ProtectedTypes.IsProgram(entry.Path))
            {
                if (part.Programs.Count < 40) part.Programs.Add(entry.Path);
                if (part.NewestProgram is null || entry.NewestUtc > part.NewestProgram) part.NewestProgram = entry.NewestUtc;
            }
            var ext = WinPath.Extension(entry.Path) is { Length: > 0 and < 12 } e ? e : "(other)";
            var (count, size) = part.Types.GetValueOrDefault(ext);
            part.Types[ext] = (count + 1, size + entry.Size);
            if (keeps && which?.Invoke(entry) != false) (part.Kept ??= []).Add(entry);
        }
        return part;

        void Guard(FileEntry entry, string why)
        {
            part.Protected ??= why;
            (part.Guarded ??= []).Add(WinPath.ChildOf(entry.Path, folder)!);
        }
    }

    private static void Add(FolderReport to, Part part)
    {
        to.Content += part.Content;
        to.Files += part.Files;
        to.Folders += part.Inside.Count;
        to.Links += part.Links;
        to.Size += part.Size;
        to.CloudOnly |= part.CloudOnly;
        if (part.Newest > to.NewestUtc) to.NewestUtc = part.Newest;
        if (part.NewestProgram is { } newest && (to.NewestProgramUtc is null || newest > to.NewestProgramUtc)) to.NewestProgramUtc = newest;
        to.Protected ??= part.Protected;
        to.Personal ??= part.Personal;
        if (part.Guarded is { } guarded) to.ProtectedChildren.UnionWith(guarded);
        to.Programs.AddRange(part.Programs.Take(40 - to.Programs.Count));
        to.Sample.AddRange(part.Sample.Take(40 - to.Sample.Count));
        foreach (var (ext, (count, size)) in part.Types)
        {
            var (c, s) = to.Types.GetValueOrDefault(ext);
            to.Types[ext] = (c + count, s + size);
        }
    }
}
