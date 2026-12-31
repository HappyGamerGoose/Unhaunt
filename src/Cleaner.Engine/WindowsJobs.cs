using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>The fixed list of Windows clean-up jobs, and when each is worth offering. Running them is the helper's work.</summary>
public sealed record WindowsJobInfo(WindowsJobId Id, string Title, string Explain, long AtLeast, Func<ScanContext, long?> Measure)
{
    /// <summary>A size that cannot be measured without administrator rights is shown as unknown (0), not guessed.</summary>
    public bool Offer(ScanContext scan, out long size)
    {
        var measured = Measure(scan);
        size = measured ?? 0;
        return measured is not null && measured >= AtLeast;
    }
}

public static class WindowsJobs
{
    private const long Mb = 1024 * 1024;

    public static readonly IReadOnlyList<WindowsJobInfo> All =
    [
        new(WindowsJobId.OldUpdateComponents, "Old Windows update parts", "Windows removes parts of old updates itself. Cannot be undone", 0, _ => 0),
        new(WindowsJobId.DownloadedUpdateFiles, "Downloaded update files", "Windows downloads them again if it needs them", 200 * Mb, s => Size(s, @"SoftwareDistribution\Download")),
        new(WindowsJobId.UpdateSharingCache, "Update sharing cache", "Copies of updates kept to share with other PCs", 200 * Mb, s => Size(s, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization")),
        new(WindowsJobId.PreviousWindows, "Previous Windows version", "Opens Windows’ own Storage page. Unhaunt does not delete it", 0,
            s => s.World.Files.Exists(s.Places.Folders.SystemDrive + "Windows.old") == Presence.Found ? 0 : null),
        new(WindowsJobId.OldDrivers, "Old driver packages", "Replaced by newer ones, and no device uses them. Saved first, so undo can add them again", 1,
            s => OldDrivers.Find(s.World.Registry) is { Count: > 0 } old ? Math.Max(1, old.Sum(d => d.Size)) : null),
        new(WindowsJobId.CrashDumps, "Windows crash dumps", "Reports Windows wrote when it crashed", 1,
            s => (Size(s, "Minidump") ?? 0) + (Size(s, "LiveKernelReports") ?? 0) + (s.World.Files.Stat(WinPath.Combine(s.Places.Folders.Windows, "MEMORY.DMP"))?.Size ?? 0)),
        new(WindowsJobId.Hibernation, "Hibernation file", "Turns hibernation off, and Fast Startup with it. Undo turns it on again", 1000 * Mb,
            s => s.World.Files.Stat(s.Places.Folders.SystemDrive + "hiberfil.sys")?.Size),
    ];

    private static long? Size(ScanContext s, string below)
    {
        var path = WinPath.Combine(s.Places.Folders.Windows, below);
        if (s.World.Files.Stat(path) is not { IsFolder: true } || s.World.Files.List(path) is null) return null;
        return s.Walker.Walk(path).Size;
    }
}
