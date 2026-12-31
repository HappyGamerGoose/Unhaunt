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

    private ulong _content;

    /// <summary>Name, size and time of everything inside, in any order. A swapped file changes it even if the totals match.</summary>
    internal void Mix(FileEntry e)
    {
        var h = 14695981039346656037UL;
        foreach (var c in e.Path) h = (h ^ char.ToUpperInvariant(c)) * 1099511628211UL;
        h = (h ^ (ulong)e.Size) * 1099511628211UL;
        h = (h ^ (ulong)(e.IsFolder ? 0 : e.ChangedUtc.Ticks)) * 1099511628211UL;
        _content += h ^ (h >> 29);
    }

    public string Fingerprint => $"{Files}|{Folders}|{Links}|{Size}|{NewestUtc.Ticks}|{_content:x}";
}

public sealed class Walker(IFiles files, Places places)
{
    private const int MaxDepth = 60;

    /// <param name="keep">Files to hand back, or null for totals only.</param>
    public FolderReport Walk(string folder, Reason reason = Reason.LooksUnneeded, Action<FileEntry>? keep = null, CancellationToken stop = default)
    {
        var report = new FolderReport();
        var strict = places.IsStrictPlace(folder);
        if (files.Stat(folder) is not { } top) { report.FullyRead = false; return report; }
        report.NewestUtc = top.CreatedUtc;
        if (top.IsLink) { report.Links++; return report; }
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((folder, 0));
        while (stack.TryPop(out var at))
        {
            stop.ThrowIfCancellationRequested();
            var children = files.List(at.Path);
            if (children is null || at.Depth > MaxDepth) { report.FullyRead = false; continue; }
            var sampled = 0;
            foreach (var entry in children)
            {
                report.Mix(entry);
                if (places.ProtectedInside(entry, reason) is { } guarded) Guard(entry, guarded);
                if (entry.NewestUtc > report.NewestUtc) report.NewestUtc = entry.NewestUtc;
                if (entry.IsLink) { report.Links++; continue; }
                report.Personal ??= ProtectedTypes.Personal(entry, strict);
                if (entry.IsFolder)
                {
                    report.Folders++;
                    stack.Push((entry.Path, at.Depth + 1));
                    continue;
                }
                report.Files++;
                report.Size += entry.Size;
                if (sampled < 3 && report.Sample.Count < 40) { report.Sample.Add(entry.Path); sampled++; }
                if (entry.IsCloudOnly) report.CloudOnly = true;
                else if (ProtectedTypes.NeedsLook(entry.Path) && !report.ProtectedChildren.Contains(WinPath.ChildOf(entry.Path, folder)!) && ProtectedTypes.HoldsPrivateKey(files.ReadHead(entry.Path, 65_536)))
                    Guard(entry, $"a private key ({WinPath.Name(entry.Path)})");
                if (ProtectedTypes.IsProgram(entry.Path))
                {
                    if (report.Programs.Count < 40) report.Programs.Add(entry.Path);
                    if (report.NewestProgramUtc is null || entry.NewestUtc > report.NewestProgramUtc) report.NewestProgramUtc = entry.NewestUtc;
                }
                var ext = WinPath.Extension(entry.Path) is { Length: > 0 and < 12 } e ? e : "(other)";
                var (count, size) = report.Types.GetValueOrDefault(ext);
                report.Types[ext] = (count + 1, size + entry.Size);
                keep?.Invoke(entry);
            }
        }
        return report;

        void Guard(FileEntry entry, string why)
        {
            report.Protected ??= why;
            report.ProtectedChildren.Add(WinPath.ChildOf(entry.Path, folder)!);
        }
    }
}
