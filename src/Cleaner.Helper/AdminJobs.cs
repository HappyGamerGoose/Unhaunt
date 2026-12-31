using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Executor;

namespace Cleaner.Helper;

/// <summary>Windows' own clean-up jobs, exactly as the brief lists them.</summary>
public sealed class AdminJobs(World world, IHands hands, IAdminHands admin, Vault vault)
{
    private const string Failed = "Windows’ own tool reported a problem";

    /// <summary>What a job sends to the Recycle Bin. Only crash dumps do.</summary>
    public IReadOnlyList<FileEntry> Files(WindowsJobId job)
    {
        if (job != WindowsJobId.CrashDumps) return [];
        var windows = world.System.Folders.Windows;
        var found = new List<FileEntry>();
        if (world.Files.Stat(WinPath.Combine(windows, "MEMORY.DMP")) is { IsFolder: false, IsLink: false } dump) found.Add(dump);
        foreach (var name in new[] { "Minidump", "LiveKernelReports" })
            if (world.Files.Stat(WinPath.Combine(windows, name)) is { IsFolder: true, IsLink: false } folder) found.AddRange((world.Files.List(folder.Path) ?? []).Where(e => !e.IsLink));
        return found;
    }

    public HandResult Run(WindowsJobId job, string receipt, CancellationToken stop)
    {
        switch (job)
        {
            case WindowsJobId.OldUpdateComponents:
                return Ran(admin.Run(AdminTool.ComponentCleanup));
            case WindowsJobId.UpdateSharingCache:
                return Ran(admin.Run(AdminTool.SharingCache));
            case WindowsJobId.Hibernation:
                vault.Save(receipt, new Receipt { Kind = ItemKind.WindowsJob, Path = job.Snake(), Job = job });
                return Ran(admin.Run(AdminTool.HibernateOff));
            case WindowsJobId.DownloadedUpdateFiles:
                return EmptyDownloads(stop);
            case WindowsJobId.OldDrivers:
                return Drivers(receipt);
            default:
                return HandResult.Skip("The helper does not do this");
        }
    }

    /// <summary>3010 means "done, and a restart finishes it".</summary>
    private static HandResult Ran(int code) => code switch { 0 => HandResult.Ok(), 3010 => new HandResult(HandState.Done, null, "A restart finishes it"), _ => HandResult.Fail($"{Failed} ({code:x})") };

    private HandResult EmptyDownloads(CancellationToken stop)
    {
        string[] services = ["wuauserv", "bits"];
        var folder = WinPath.Combine(world.System.Folders.Windows, @"SoftwareDistribution\Download");
        try
        {
            foreach (var s in services) if (admin.Stop(s) is { Done: false } no) return HandResult.Skip(no.Why ?? "Windows Update could not be paused");
            if (world.Files.Stat(folder) is not { IsFolder: true, IsLink: false }) return HandResult.Skip("Its folder could not be read");
            // Files only, and never through a link. Windows makes and removes the empty folders itself.
            var files = new List<FileEntry>();
            var stack = new Stack<string>([folder]);
            while (stack.TryPop(out var at))
                foreach (var e in world.Files.List(at) ?? [])
                    if (e is { IsFolder: true, IsLink: false }) stack.Push(e.Path);
                    else if (!e.IsLink) files.Add(e);
            var results = hands.Delete(files, stop);
            var left = results.Count(r => !r.Done);
            return left == results.Count && left > 0 ? HandResult.Fail(results[0].Why ?? "Nothing could be removed") : new HandResult(HandState.Done, null, left > 0 ? $"{left} parts were left alone" : null);
        }
        finally
        {
            // Always, even after an error, and each one even if the other fails.
            foreach (var s in services) try { if (!admin.Start(s).Done) admin.Start(s); } catch (Exception x) when (x is IOException or ChangeRefusedException) { }
        }
    }

    private HandResult Drivers(string receipt)
    {
        if (OldDrivers.Find(world.Registry) is not { Count: > 0 } old) return HandResult.Skip("No driver is out of use any more");
        var saved = new List<(DriverPackage Driver, string Folder)>();
        foreach (var d in old)
        {
            var folder = vault.NewFolder();
            if (admin.Run(AdminTool.DriverExport, d.Oem, folder) == 0 && Directory.EnumerateFiles(folder, "*.inf", SearchOption.AllDirectories).Any()) saved.Add((d, folder));
        }
        if (saved.Count == 0) return HandResult.Skip("The drivers could not be saved first, so they stay");
        vault.Save(receipt, new Receipt { Kind = ItemKind.WindowsJob, Path = WindowsJobId.OldDrivers.Snake(), Job = WindowsJobId.OldDrivers, Drivers = [.. saved.Select(s => Path.GetFileName(s.Folder))] });
        // Without /force, Windows itself refuses a driver that a device still uses.
        var gone = saved.Count(s => admin.Run(AdminTool.DriverRemove, s.Driver.Oem) is 0 or 3010);
        return gone == 0 ? HandResult.Skip("Windows says they are still in use") : new HandResult(HandState.Done, null, gone < old.Count ? $"{old.Count - gone} of {old.Count} stay, because Windows still wants them" : null);
    }

    public HandResult Undo(Receipt r)
    {
        switch (r.Job)
        {
            case WindowsJobId.Hibernation:
                return Ran(admin.Run(AdminTool.HibernateOn));
            case WindowsJobId.OldDrivers:
                var folders = r.Drivers.Select(vault.Folder).OfType<string>().ToList();
                var back = folders.Count(f => admin.Run(AdminTool.DriverAdd, folder: f) is 0 or 259 or 3010); // 259: it is there already
                return back == r.Drivers.Count && back > 0 ? HandResult.Ok() : HandResult.Fail($"{r.Drivers.Count - back} of {r.Drivers.Count} saved drivers could not be added again");
            default:
                return HandResult.Fail("This job cannot be undone");
        }
    }
}
