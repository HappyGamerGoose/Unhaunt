using System.Reflection;
using System.Runtime.ExceptionServices;
using Cleaner.Core;
using Cleaner.Executor;
using Cleaner.Helper;

namespace Cleaner.AdminTest;

/// <summary>
/// Stands in front of the real hands. Every change must name this test's own marker, or it is refused before the real code
/// hears of it. Windows' own tools, its services and restore points are out of reach altogether.
/// </summary>
public class OnlyDummies : DispatchProxy
{
    private object _real = null!;
    private string _marker = "";
    private Action<string> _log = _ => { };

    private static readonly HashSet<string> Reads = ["FindInBin", "ReadKey", "ReadTask", "IsRunning", "ReadFirewallRule", "ReadRights"];

    public static T Around<T>(T real, string marker, Action<string> log) where T : class
    {
        if (marker.Length < 20) throw new ArgumentException("A marker must be one of a kind", nameof(marker));
        var p = Create<T, OnlyDummies>();
        var me = (OnlyDummies)(object)p;
        (me._real, me._marker, me._log) = (real, marker, log);
        return p;
    }

    private bool Ours(string? text) => text?.Contains(_marker, StringComparison.OrdinalIgnoreCase) == true;

    private bool Allowed(string method, object?[] a) => method switch
    {
        "Recycle" or "Delete" => ((IReadOnlyList<FileEntry>)a[0]!).All(f => Ours(f.Path)),
        "Rename" => Ours(((FileEntry)a[0]!).Path) && Ours((string)a[1]!),
        "Repoint" => Ours(((FileEntry)a[0]!).Path),
        "MoveBack" => Ours((string)a[1]!) && Ours((string)a[2]!),
        "Purge" or "CloseRights" or "SetRights" => Ours((string)a[1]!),
        "DeleteKey" or "RestoreKey" => Ours(((KeyBackup)a[0]!).Key),
        "DeleteValue" => Ours(((ValueBackup)a[1]!).Name),
        "ChangeValue" => Ours(((ValueBackup)a[2]!).Name),
        "PutBack" or "DeleteTask" or "RestoreTask" => Ours((string)a[0]!),
        "DeleteService" or "RestoreService" => Ours((string)a[0]!) && Ours(((KeyBackup)a[1]!).Key),
        "DeleteFirewallRule" or "RestoreFirewallRule" => Ours(((FirewallBackup)a[0]!).Texts.GetValueOrDefault("Name")),
        _ => false,
    };

    protected override object? Invoke(MethodInfo? method, object?[]? arguments)
    {
        var a = arguments ?? [];
        if (method!.Name == "RestorePoint") { _log("restore point: left out in this test"); return null; }
        if (!Reads.Contains(method.Name))
        {
            if (!Allowed(method.Name, a)) { _log($"REFUSED {method.Name}"); throw new ChangeRefusedException($"This test may not do {method.Name} here"); }
            _log(method.Name);
        }
        try { return method.Invoke(_real, a); }
        catch (TargetInvocationException x) when (x.InnerException is { } why) { ExceptionDispatchInfo.Throw(why); throw; }
    }
}
