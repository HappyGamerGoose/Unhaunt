using Cleaner.Core;

namespace Cleaner.Executor;

public enum HandState { Done, Skipped, Failed }

/// <summary>What one change came to. Place is where the thing is now.</summary>
public sealed record HandResult(HandState State, string? Place = null, string? Why = null)
{
    public bool Done => State == HandState.Done;
    public static HandResult Ok(string? place = null) => new(HandState.Done, place);
    public static HandResult Skip(string why) => new(HandState.Skipped, null, why);
    public static HandResult Fail(string why) => new(HandState.Failed, null, why);
}

/// <summary>
/// The only things this program can do to a PC. Every one of them asks the change guard first, takes what the scan saw,
/// compares it with what is there now, and does nothing when they differ. None of them ever overwrites anything.
/// </summary>
public interface IHands
{
    /// <summary>To the Recycle Bin. One answer per entry, in order. Place is its path in the bin.</summary>
    IReadOnlyList<HandResult> Recycle(IReadOnlyList<FileEntry> seen, CancellationToken stop);
    /// <summary>For good. Only for caches that a signed rule knows.</summary>
    IReadOnlyList<HandResult> Delete(IReadOnlyList<FileEntry> seen, CancellationToken stop);
    HandResult Rename(FileEntry seen, string newPath);
    HandResult MoveBack(string binPath, string original, string to);
    /// <summary>After a crash: where something that lay here went, if it is in the bin.</summary>
    string? FindInBin(string original, DateTime since);
    /// <summary>Empties one thing out of the bin that this program put there.</summary>
    HandResult Purge(string binPath, string original);
    /// <summary>Several things may be emptied out of the bin side by side.</summary>
    bool ManyAtOnce => false;
    /// <summary>After emptying: File Explorer should draw the bin anew.</summary>
    void BinChanged() { }

    /// <summary>Null when Windows does not say it for every part.</summary>
    AccessRights? ReadRights(string path);
    /// <summary>Only administrators can touch it from now on. For something in the bin that goes back into an administrator's place.</summary>
    HandResult CloseRights(string binPath, string original);
    /// <summary>Gives it exactly these rights, either in the bin or back beside <paramref name="original"/>.</summary>
    HandResult SetRights(string path, string original, AccessRights rights);

    KeyBackup? ReadKey(string key);
    HandResult DeleteKey(KeyBackup expected);
    /// <summary>Puts back what is missing. What is there now stays.</summary>
    HandResult RestoreKey(KeyBackup backup);
    HandResult DeleteValue(string key, ValueBackup expected);
    /// <summary>Changes a value only if it is still exactly <paramref name="expected"/> (null: only if there is none).</summary>
    HandResult ChangeValue(string key, ValueBackup? expected, ValueBackup value);

    HandResult Repoint(FileEntry seen, string newTarget);
    /// <summary>Writes a small file back, only if it still has the content this program gave it.</summary>
    HandResult PutBack(string path, byte[] expected, byte[] content);

    /// <summary>A Store app, for this account only, as Windows' own Settings removes it. Its settings and data go with it.</summary>
    HandResult RemovePackage(string fullName);

    string? ReadTask(string path);
    HandResult DeleteTask(string path, string expectedXml);
    HandResult RestoreTask(string path, string xml);
}
