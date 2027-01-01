using System.Collections.Concurrent;
using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>Folder sizes of the whole system drive, for "what grew", large files and idle projects.</summary>
public sealed record DriveMap
{
    public IReadOnlyDictionary<string, long> Folders { get; init; } = new Dictionary<string, long>();
    public IReadOnlyList<FileEntry> LargeFiles { get; init; } = [];
    public IReadOnlyList<string> DependencyFolders { get; init; } = [];
    public long Files { get; init; }
    public long Bytes { get; init; }

    private sealed class Place(string path, Place? above, int depth)
    {
        public readonly string Path = path;
        public readonly Place? Above = above;
        public readonly int Depth = depth;
        public long Size;
    }

    private const long Large = 500L * 1024 * 1024;
    private const long Worth = 100L * 1024 * 1024;

    public static DriveMap Build(IFiles files, string root, Func<string, bool> skip, CancellationToken stop, Action<long>? progress = null, int? workers = null)
    {
        var seen = new ConcurrentBag<Place>();
        var large = new ConcurrentBag<FileEntry>();
        var dependencies = new ConcurrentBag<string>();
        long count = 0, bytes = 0;
        var queue = new BlockingCollection<Place>(new ConcurrentStack<Place>()) { new(root, null, 0) };
        var open = 1;

        void Work()
        {
            foreach (var at in queue.GetConsumingEnumerable())
            {
                var folder = at.Path;
                try
                {
                    if (stop.IsCancellationRequested) continue;
                    long own = 0;
                    foreach (var e in files.List(folder) ?? [])
                    {
                        if (e.IsLink) continue;
                        if (e.IsFolder)
                        {
                            if (skip(e.Path)) continue;
                            if (DeveloperFolders.IsDependencyFolder(WinPath.Name(e.Path)) && !folder.Contains(@"\node_modules", StringComparison.OrdinalIgnoreCase)) dependencies.Add(e.Path);
                            Interlocked.Increment(ref open);
                            queue.Add(new(e.Path, at, at.Depth + 1));
                            continue;
                        }
                        if (e.IsCloudOnly) continue;
                        own += e.Size;
                        if (e.Size >= Large) large.Add(e);
                        var n = Interlocked.Increment(ref count);
                        if (n % 50_000 == 0) progress?.Invoke(n);
                    }
                    at.Size = own;
                    seen.Add(at);
                    Interlocked.Add(ref bytes, own);
                }
                finally
                {
                    if (Interlocked.Decrement(ref open) == 0) queue.CompleteAdding();
                }
            }
        }

        var threads = Enumerable.Range(0, workers ?? InParallel.Workers).Select(_ => new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal }).ToList();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        stop.ThrowIfCancellationRequested();

        // From the bottom up, so each folder hands its whole size on once.
        foreach (var at in seen.OrderByDescending(p => p.Depth)) if (at.Above is { } above) above.Size += at.Size;
        // Small, deep folders say nothing useful and would fill the database.
        var folders = seen.Where(p => p.Size > 0 && (p.Size >= Worth || WinPath.Depth(p.Path) <= 3)).ToDictionary(p => p.Path, p => p.Size, StringComparer.OrdinalIgnoreCase);
        for (var p = WinPath.Parent(root); p is not null && bytes > 0; p = WinPath.Parent(p)) folders[p] = bytes;
        return new DriveMap
        {
            Folders = folders,
            LargeFiles = [.. large.OrderByDescending(f => f.Size)], DependencyFolders = [.. dependencies.Order(StringComparer.OrdinalIgnoreCase)], Files = count, Bytes = bytes,
        };
    }
}

public sealed record GrowthLine(string Folder, string? App, long Bytes);

public static class Growth
{
    /// <summary>The deepest folders that explain what grew, so "C:\Users" never appears when one app did it.</summary>
    public static IReadOnlyList<GrowthLine> Compare(IReadOnlyDictionary<string, long> before, IReadOnlyDictionary<string, long> now, Func<string, string?> owner, long atLeast = 500L * 1024 * 1024)
    {
        var grown = now.Select(n => (Folder: n.Key, Delta: n.Value - before.GetValueOrDefault(n.Key, 0))).Where(g => g.Delta >= atLeast)
            .ToDictionary(g => g.Folder, g => g.Delta, StringComparer.OrdinalIgnoreCase);
        var lines = new List<GrowthLine>();
        foreach (var (folder, delta) in grown)
        {
            // A folder that was too small to record before may only look new. Then its parent tells the truth.
            if (!before.ContainsKey(folder) && WinPath.Depth(folder) > 3 && WinPath.Parent(folder) is { } up && grown.GetValueOrDefault(up) < delta) continue;
            var children = grown.Where(g => WinPath.Parent(g.Key) is { } p && WinPath.Same(p, folder)).Sum(g => g.Value);
            if (children >= delta * 6 / 10) continue;
            lines.Add(new GrowthLine(folder, owner(folder), delta));
        }
        return [.. lines.OrderByDescending(l => l.Bytes).Take(10)];
    }
}
