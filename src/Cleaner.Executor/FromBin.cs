using Cleaner.Core;

namespace Cleaner.Executor;

/// <summary>One thing out of the Recycle Bin and back to its place. The app and the administrator helper both use this.</summary>
public static class FromBin
{
    public const string ChangedMeanwhile = "Changed while in the Recycle Bin";

    /// <summary>
    /// Done: it is back, and Place says where. Why is set when it changed in the bin. Skipped: it is no longer in the bin.
    /// Failed: it is still in the bin.
    /// </summary>
    public static HandResult Restore(IHands hands, IFiles files, string path, string? binPath, string? seal)
    {
        // Undo may itself have been cut short: the thing is back, but nobody wrote that down.
        if (binPath is null || files.Exists(binPath) == Presence.Missing)
            return Names(path).Take(20).FirstOrDefault(n => seal is not null && files.Exists(n) == Presence.Found && Seal.Of(files, n) == seal) is { } back ? HandResult.Ok(back) : HandResult.Skip("It is no longer in the Recycle Bin");
        if (files.Exists(binPath) != Presence.Found) return HandResult.Fail("Windows does not say whether it is still in the Recycle Bin");
        var intact = seal is null || Seal.Of(files, binPath) == seal;
        var r = HandResult.Fail("No free name was found beside it");
        foreach (var to in Names(path).Take(20))
        {
            if (files.Exists(to) != Presence.Missing) continue;
            r = hands.MoveBack(binPath, path, to);
            if (r.Done || files.Exists(to) == Presence.Missing) break; // taken in the last moment: try the next name
        }
        return !r.Done ? HandResult.Fail(r.Why ?? "Windows did not allow it") : intact ? r : r with { Why = ChangedMeanwhile };
    }

    /// <summary>The old name first, then "name (restored)", "name (restored 2)" and so on.</summary>
    public static IEnumerable<string> Names(string path)
    {
        yield return path;
        var parent = WinPath.Parent(path)!;
        var name = WinPath.Name(path);
        var ext = WinPath.Extension(name);
        for (var i = 1; ; i++) yield return WinPath.Combine(parent, $"{name[..^ext.Length]} (restored{(i == 1 ? "" : $" {i}")}){name[^ext.Length..]}");
    }
}
