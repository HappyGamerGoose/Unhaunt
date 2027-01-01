using System.Security.Cryptography;
using System.Text;
using Cleaner.Core;

namespace Cleaner.Executor;

/// <summary>A hash of a file, or of a folder with everything in it, taken before it goes and checked when it comes back.</summary>
public static class Seal
{
    /// <summary>Beyond this, the rest of a folder is sealed by name, size and time only, or a big one would take minutes.</summary>
    private const long ReadAtMost = 1L << 30;

    public static string? Of(IFiles files, string path, CancellationToken stop = default)
    {
        if (files.Stat(path) is not { } top) return null;
        if (!top.IsFolder) return top.IsLink || top.IsCloudOnly ? null : top.Size > ReadAtMost ? $"t{top.Size}|{top.ChangedUtc.Ticks}" : Content(files, path) is { } h ? $"c{top.Size}|{h}" : null;

        var all = new List<(string Name, FileEntry Entry)>();
        var stack = new Stack<string>([path]);
        while (stack.TryPop(out var folder))
        {
            stop.ThrowIfCancellationRequested();
            if (files.List(folder) is not { } children) return null;
            foreach (var c in children)
            {
                all.Add((c.Path[path.Length..].ToUpperInvariant(), c));
                if (c is { IsFolder: true, IsLink: false }) stack.Push(c.Path);
            }
        }
        all.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        long budget = ReadAtMost;
        var lines = new string?[all.Count];
        var read = new bool[all.Count];
        for (var i = 0; i < all.Count; i++) if (!all[i].Entry.IsFolder && !all[i].Entry.IsLink && !all[i].Entry.IsCloudOnly && (budget -= all[i].Entry.Size) >= 0) read[i] = true;
        Parallel.For(0, all.Count, new ParallelOptions { MaxDegreeOfParallelism = InParallel.Workers, CancellationToken = stop }, i =>
        {
            var (name, e) = all[i];
            lines[i] = $"{name}|{(e.IsFolder ? "folder" : e.Size)}|{(e.IsLink ? "link" : e.IsFolder ? "" : read[i] ? Content(files, e.Path) ?? "?" : e.ChangedUtc.Ticks)}";
        });
        return "f" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    private static string? Content(IFiles files, string path)
    {
        try
        {
            using var s = files.Open(path);
            return s is null ? null : Convert.ToHexStringLower(SHA256.HashData(s));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
    }
}
