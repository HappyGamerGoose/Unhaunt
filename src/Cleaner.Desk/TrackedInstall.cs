using System.ComponentModel;
using System.Diagnostics;
using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Executor;

namespace Cleaner.Desk;

/// <summary>An installer that is being watched. Saved, because some installers restart Windows.</summary>
public sealed record Tracking(string Installer, string Name, DateTime Started, Snapshot Before);

public sealed record TrackedApp(string App, IReadOnlyList<(string Place, string Kind)> Added)
{
    public string Sentence()
    {
        int Of(string kind) => Added.Count(a => a.Kind == kind);
        var others = Added.Count - Of("Folder") - Of("RegistryKey");
        var parts = new[] { (Of("Folder"), "folder", "folders"), (Of("RegistryKey"), "registry key", "registry keys"), (others, "service, task or shortcut", "services, tasks and shortcuts") };
        return string.Join(", ", parts.Where(p => p.Item1 > 0).Select(p => Words.Count(p.Item1, p.Item2, p.Item3)));
    }
}

/// <summary>"Track an install": a snapshot, the installer the user picked, another snapshot.</summary>
public sealed class TrackedInstalls(Session desk)
{
    private const string Name = "tracking";

    public Tracking? Running => desk.Store.Get<Tracking>(Name);
    public void Stop() => desk.Store.Set<Tracking?>(Name, null);

    /// <summary>What to tell the user before anything starts.</summary>
    public (string Name, string? Signer) Describe(string installer)
    {
        var id = desk.World.Programs.Identify(installer);
        var name = id?.Product?.Trim() is { Length: > 0 } product ? product : Path.GetFileNameWithoutExtension(installer);
        return (name, id is { ValidSignature: true } ? id.Signer ?? id.Company : null);
    }

    public void Begin(string installer) => desk.Store.Set<Tracking?>(Name, new Tracking(installer, Describe(installer).Name, desk.World.Now(), Snapshot.Take(desk.World)));

    /// <summary>In preview the user starts it, because this app changes nothing then.</summary>
    public (UninstallStart How, string? Why) Start(string installer)
    {
        if (!desk.Home.Guard.AllowsSystem) return (UninstallStart.Preview, null);
        try
        {
            // Through the shell, so that Windows itself asks for administrator rights and shows its own warnings.
            Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(installer)! })?.Dispose();
            return (UninstallStart.Started, null);
        }
        catch (Win32Exception x) { return (UninstallStart.Failed, x.Message); }
    }

    /// <summary>Null when nothing is being tracked. Nothing is saved when nothing new is there.</summary>
    public TrackedApp? Finish()
    {
        if (Running is not { } t) return null;
        var after = Snapshot.Take(desk.World);
        // The saved text knows nothing about ignoring upper and lower case.
        var before = new Snapshot { Places = new(t.Before.Places, StringComparer.OrdinalIgnoreCase), Unread = new(t.Before.Unread, StringComparer.OrdinalIgnoreCase), Apps = new(t.Before.Apps, StringComparer.OrdinalIgnoreCase) };
        var app = new TrackedApp(after.NewApp(before, t.Name) ?? t.Name, after.AddedTo(before));
        if (app.Added.Count > 0) desk.Store.SaveInstall(app.App, t.Started, app.Added);
        Stop();
        return app;
    }
}
