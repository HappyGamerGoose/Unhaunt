using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Executor;

namespace Cleaner.Helper;

public enum AdminTool { ComponentCleanup, SharingCache, DriverExport, DriverRemove, DriverAdd, HibernateOff, HibernateOn }

/// <summary>A firewall rule as Windows describes it. Values are text or whole numbers.</summary>
public sealed record FirewallBackup(string Id, IReadOnlyDictionary<string, string?> Texts, IReadOnlyDictionary<string, int> Numbers);

/// <summary>The few things only an administrator can do, beside files and registry keys.</summary>
public interface IAdminHands
{
    /// <summary>Runs one of Windows' own tools with its fixed arguments. Returns its exit code.</summary>
    int Run(AdminTool tool, string? driver = null, string? folder = null);
    bool? IsRunning(string service);
    HandResult Stop(string service);
    HandResult Start(string service);
    HandResult DeleteService(string name, KeyBackup backup);
    HandResult RestoreService(string name, KeyBackup backup);
    FirewallBackup? ReadFirewallRule(string id);
    HandResult DeleteFirewallRule(FirewallBackup expected);
    HandResult RestoreFirewallRule(FirewallBackup backup);
    /// <summary>A bonus. System Restore is often off, and undo never depends on it.</summary>
    void RestorePoint(string text);
}

public static class AdminTools
{
    /// <summary>The whole table. Nothing outside it can be started, and only two places hold anything that is not fixed.</summary>
    public static (string File, string[] Arguments) Command(AdminTool tool, string system, string? driver = null, string? folder = null)
    {
        if (tool is AdminTool.DriverExport or AdminTool.DriverRemove && !OldDrivers.IsOem(driver)) throw new ChangeRefusedException("That is not the name of an added driver package.");
        if (tool is AdminTool.DriverExport or AdminTool.DriverAdd && WinPath.Normalize(folder) is null) throw new ChangeRefusedException("That is not a folder for saved drivers.");
        string At(string name) => Path.Combine(system, name);
        return tool switch
        {
            AdminTool.ComponentCleanup => (At("dism.exe"), ["/Online", "/Cleanup-Image", "/StartComponentCleanup"]),
            AdminTool.SharingCache => (At(@"WindowsPowerShell\v1.0\powershell.exe"), ["-NoProfile", "-NonInteractive", "-Command", "Delete-DeliveryOptimizationCache -Force"]),
            AdminTool.DriverExport => (At("pnputil.exe"), ["/export-driver", driver!, folder!]),
            AdminTool.DriverRemove => (At("pnputil.exe"), ["/delete-driver", driver!]),
            AdminTool.DriverAdd => (At("pnputil.exe"), ["/add-driver", Path.Combine(folder!, "*.inf"), "/subdirs", "/install"]),
            AdminTool.HibernateOff => (At("powercfg.exe"), ["/hibernate", "off"]),
            AdminTool.HibernateOn => (At("powercfg.exe"), ["/hibernate", "on"]),
            _ => throw new ChangeRefusedException("There is no such tool."),
        };
    }
}

public sealed partial class RealAdminHands(ChangeGuard guard, IHands hands) : IAdminHands
{
    // ---- Windows' own tools -------------------------------------------------------------------------------------

    public int Run(AdminTool tool, string? driver = null, string? folder = null)
    {
        guard.DemandSystem();
        var (file, arguments) = AdminTools.Command(tool, Environment.SystemDirectory, driver, folder);
        var info = new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        // The user's own variables stay outside: a tool with administrator rights must not load what they name.
        var keep = new[] { "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" };
        foreach (var name in info.Environment.Keys.Where(k => !keep.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) info.Environment.Remove(name);
        var windows = Path.GetDirectoryName(Environment.SystemDirectory)!;
        (info.Environment["SystemRoot"], info.Environment["windir"], info.Environment["Path"]) = (windows, windows, $@"{Environment.SystemDirectory};{windows};{Environment.SystemDirectory}\Wbem");
        (info.Environment["SystemDrive"], info.Environment["ProgramData"], info.Environment["ComSpec"]) =
            (Path.GetPathRoot(windows)!.TrimEnd('\\'), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        info.Environment["TEMP"] = info.Environment["TMP"] = windows + @"\Temp";
        info.Environment["PSModulePath"] = Environment.SystemDirectory + @"\WindowsPowerShell\v1.0\Modules";
        using var p = Process.Start(info) ?? throw new IOException("Windows’ own tool did not start");
        p.WaitForExit();
        return p.ExitCode;
    }

    // ---- Services -----------------------------------------------------------------------------------------------

    private const int Connect = 1, Create = 2, Query = 4, StartRight = 0x10, StopRight = 0x20, Delete = 0x10000, ChangeConfig = 2;
    private const int Stopped = 1, StopPending = 3, Running = 4;

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenSCManager(string? machine, string? database, int access);
    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenService(nint manager, string name, int access);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateService(nint manager, string name, string? display, int access, int type, int start, int error, string path, string? group, nint tag, string? needs, string? account, string? password);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteService(nint service);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint handle);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(nint service, int control, out Status status);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatus(nint service, out Status status);
    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartService(nint service, int count, nint arguments);

    [StructLayout(LayoutKind.Sequential)]
    private struct Status { public int Type, State, Accepts, Exit, ServiceExit, Point, Wait; }

    private static string Why() => new Win32Exception(Marshal.GetLastPInvokeError()).Message;

    private static T With<T>(string name, int access, Func<nint, T> work, Func<T> no)
    {
        var manager = OpenSCManager(null, null, Connect);
        if (manager == 0) return no();
        try
        {
            var service = OpenService(manager, name, access);
            if (service == 0) return no();
            try { return work(service); } finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private static bool Wait(nint service, int state)
    {
        for (var i = 0; i < 120; i++)
        {
            if (!QueryServiceStatus(service, out var s)) return false;
            if (s.State == state) return true;
            Thread.Sleep(250);
        }
        return false;
    }

    public bool? IsRunning(string service) => With<bool?>(service, Query, s => QueryServiceStatus(s, out var now) ? now.State != Stopped : null, () => null);

    public HandResult Stop(string service)
    {
        guard.DemandSystem();
        return With(service, Query | StopRight, s => QueryServiceStatus(s, out var now) && now.State == Stopped || (now.State == StopPending || ControlService(s, 1, out _)) && Wait(s, Stopped)
            ? HandResult.Ok() : HandResult.Fail("Windows Update could not be paused"), () => HandResult.Fail(Why()));
    }

    public HandResult Start(string service)
    {
        guard.DemandSystem();
        return With(service, Query | StartRight, s => QueryServiceStatus(s, out var now) && now.State == Running || StartService(s, 0, 0) || Marshal.GetLastPInvokeError() == 1056
            ? HandResult.Ok() : HandResult.Fail(Why()), () => HandResult.Fail(Why()));
    }

    /// <summary>Accounts that need no password. A service with another one could not be made again, so it stays.</summary>
    private static bool CanComeBack(KeyBackup k) => Text(k, "ObjectName") is null or "" or "LocalSystem" || Text(k, "ObjectName") is { } a
        && (a.StartsWith(@"NT AUTHORITY\", StringComparison.OrdinalIgnoreCase) || a.StartsWith(@"NT SERVICE\", StringComparison.OrdinalIgnoreCase));

    private static string? Text(KeyBackup k, string name) => k.Values.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } v ? new RegValue(v.Name, v.Type, v.Data).Text : null;
    private static int? Number(KeyBackup k, string name) => k.Values.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } v ? new RegValue(v.Name, v.Type, v.Data).Number : null;

    public HandResult DeleteService(string name, KeyBackup backup)
    {
        guard.DemandSystem();
        if (Number(backup, "Type") is not { } type || (type & 0x30) == 0 || (type & 0x0F) != 0) return HandResult.Skip("Drivers are never removed");
        if (!CanComeBack(backup)) return HandResult.Skip("It runs under an account of its own, so it could not be put back");
        if (!backup.Same(hands.ReadKey(backup.Key))) return HandResult.Skip("It changed after the scan");
        return With(name, Query | Delete, s => !QueryServiceStatus(s, out var now) || now.State != Stopped ? HandResult.Skip("It is running")
            : DeleteService(s) ? HandResult.Ok() : HandResult.Fail(Why()), () => HandResult.Skip(Why()));
    }

    public HandResult RestoreService(string name, KeyBackup backup)
    {
        guard.DemandSystem();
        if (Number(backup, "Type") is not { } type || Number(backup, "Start") is not { } start || Text(backup, "ImagePath") is not { } path) return HandResult.Fail("Its backup is not complete");
        var manager = OpenSCManager(null, null, Connect | Create);
        if (manager == 0) return HandResult.Fail(Why());
        try
        {
            var needs = backup.Values.FirstOrDefault(v => v.Name.Equals("DependOnService", StringComparison.OrdinalIgnoreCase)) is { } d ? System.Text.Encoding.Unicode.GetString(d.Data).TrimEnd('\0') + "\0\0" : null;
            var made = CreateService(manager, name, Text(backup, "DisplayName"), Query | ChangeConfig, type, start, Number(backup, "ErrorControl") ?? 1, path, Text(backup, "Group"), 0, needs, Text(backup, "ObjectName"), null);
            if (made == 0) return HandResult.Fail(Marshal.GetLastPInvokeError() == 1073 ? "A service with this name exists again, and that stays" : Why());
            CloseServiceHandle(made);
        }
        finally { CloseServiceHandle(manager); }
        return hands.RestoreKey(backup); // whatever Windows did not write itself: description, recovery options, parameters
    }

    // ---- Firewall -----------------------------------------------------------------------------------------------

    private static readonly string[] Texts = ["Name", "Description", "ApplicationName", "serviceName", "LocalPorts", "RemotePorts", "LocalAddresses", "RemoteAddresses", "IcmpTypesAndCodes", "InterfaceTypes", "Grouping"];
    private static readonly string[] Numbers = ["Protocol", "Direction", "Enabled", "Profiles", "EdgeTraversal", "Action"];

    private static dynamic Policy() => Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;
    private static object? Get(object rule, string name) => rule.GetType().InvokeMember(name, System.Reflection.BindingFlags.GetProperty, null, rule, null);
    private static void Set(object rule, string name, object? value) => rule.GetType().InvokeMember(name, System.Reflection.BindingFlags.SetProperty, null, rule, [value]);

    private static FirewallBackup Read(object rule, string id) => new(id, Texts.ToDictionary(t => t, t => Get(rule, t) as string), Numbers.ToDictionary(n => n, n => Convert.ToInt32(Get(rule, n))));

    /// <summary>Windows gives its rules no number here, so a rule counts only if exactly one looks like the entry in the registry.</summary>
    private static object? FindRule(FirewallBackup wanted)
    {
        object? found = null;
        foreach (object rule in Policy().Rules)
        {
            // Every question to Windows takes time and there are hundreds of rules, so the name comes first.
            if (Get(rule, "Name") as string != wanted.Texts.GetValueOrDefault("Name")) continue;
            var r = Read(rule, wanted.Id);
            if (!wanted.Texts.All(t => (r.Texts[t.Key] ?? "") == (t.Value ?? "")) || !wanted.Numbers.All(n => r.Numbers[n.Key] == n.Value)) continue;
            if (found is not null) return null;
            found = rule;
        }
        return found;
    }

    public FirewallBackup? ReadFirewallRule(string id)
    {
        if (hands.ReadKey(@"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules")?.Values.FirstOrDefault(v => v.Name.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } value) return null;
        var fields = (new RegValue(value.Name, value.Type, value.Data).Text ?? "").Split('|').Select(f => f.Split('=', 2)).Where(f => f.Length == 2).ToLookup(f => f[0], f => f[1]);
        if (fields["Name"].FirstOrDefault() is not { Length: > 0 } name || name[0] == '@' || fields["App"].FirstOrDefault() is not { } app) return null;
        try
        {
            FirewallBackup? only = null;
            foreach (object rule in Policy().Rules)
            {
                if (Get(rule, "Name") as string != name) continue;
                var r = Read(rule, id);
                if (!string.Equals(Environment.ExpandEnvironmentVariables(r.Texts["ApplicationName"] ?? ""), Environment.ExpandEnvironmentVariables(app), StringComparison.OrdinalIgnoreCase)) continue;
                if (r.Numbers["Direction"] != (fields["Dir"].FirstOrDefault() == "Out" ? 2 : 1) || r.Numbers["Action"] != (fields["Action"].FirstOrDefault() == "Allow" ? 1 : 0)) continue;
                if (fields["Protocol"].FirstOrDefault() is { } p && r.Numbers["Protocol"].ToString() != p) continue;
                if (only is not null) return null;
                only = r;
            }
            return only;
        }
        catch (Exception x) when (x is COMException or System.Reflection.TargetInvocationException or InvalidCastException or UnauthorizedAccessException) { return null; }
    }

    public HandResult DeleteFirewallRule(FirewallBackup expected)
    {
        guard.DemandSystem();
        try
        {
            if (FindRule(expected) is not { } rule) return HandResult.Skip("It changed after the scan");
            // Windows removes rules by name, and names repeat. A name of its own first, so that only this one goes.
            var alone = "Unhaunt " + Guid.NewGuid().ToString("N");
            Set(rule, "Name", alone);
            try { Policy().Rules.Remove(alone); }
            catch { Set(rule, "Name", expected.Texts["Name"]); throw; }
            return HandResult.Ok();
        }
        catch (Exception x) when (x is COMException or System.Reflection.TargetInvocationException or InvalidCastException or UnauthorizedAccessException) { return HandResult.Fail((x.InnerException ?? x).Message); }
    }

    public HandResult RestoreFirewallRule(FirewallBackup backup)
    {
        guard.DemandSystem();
        try
        {
            if (FindRule(backup) is not null) return HandResult.Ok();
            var rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true)!)!;
            // The protocol comes before the ports, or Windows refuses the ports.
            foreach (var n in Numbers) if (n is not "EdgeTraversal") Set(rule, n, n == "Enabled" ? backup.Numbers[n] != 0 : backup.Numbers[n]);
            foreach (var t in Texts) if (backup.Texts.GetValueOrDefault(t) is { Length: > 0 } text) Set(rule, t, text);
            Set(rule, "EdgeTraversal", backup.Numbers["EdgeTraversal"] != 0);
            Policy().Rules.Add((dynamic)rule);
            return HandResult.Ok();
        }
        catch (Exception x) when (x is COMException or System.Reflection.TargetInvocationException or InvalidCastException or UnauthorizedAccessException) { return HandResult.Fail((x.InnerException ?? x).Message); }
    }

    // ---- Restore point ------------------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct PointInfo { public int Event, Type; public long Number; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Text; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PointStatus { public int Status; public long Number; }

#pragma warning disable SYSLIB1054 // the fixed-size text in the structure needs the older kind of import
    [DllImport("srclient.dll", CharSet = CharSet.Unicode, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SRSetRestorePointW(ref PointInfo info, out PointStatus status);
#pragma warning restore SYSLIB1054

    public void RestorePoint(string text)
    {
        guard.DemandSystem();
        try { var info = new PointInfo { Event = 100, Type = 1, Text = text }; SRSetRestorePointW(ref info, out _); }
        catch (Exception x) when (x is DllNotFoundException or EntryPointNotFoundException) { } // some Windows editions have none
    }
}
