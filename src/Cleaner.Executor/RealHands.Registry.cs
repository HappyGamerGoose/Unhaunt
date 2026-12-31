using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Cleaner.Core;
using Cleaner.Windows;
using Microsoft.Win32.SafeHandles;

namespace Cleaner.Executor;

/// <summary>Changes to the registry and to the user's own scheduled tasks.</summary>
public sealed unsafe partial class RealHands
{
    private const int Read_ = 0x20019, Write_ = 0x20006, Remove_ = 0x10000, WriteDac = 0x40000, Link = 0x8, NotFound = 2, Access = 5;

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegOpenKeyEx(nint hive, string? sub, int options, int access, out nint key);
    [LibraryImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", StringMarshalling = StringMarshalling.Utf16), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegCreateKeyEx(nint hive, string sub, int reserved, string? kind, int options, int access, nint security, out nint key, out int created);
    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteKeyExW", StringMarshalling = StringMarshalling.Utf16), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegDeleteKeyEx(SafeRegistryHandle parent, string sub, int view, int reserved);
    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteValueW", StringMarshalling = StringMarshalling.Utf16), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegDeleteValue(SafeRegistryHandle key, string name);
    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegSetValueEx(SafeRegistryHandle key, string name, int reserved, int type, byte[] data, int size);
    [LibraryImport("advapi32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegGetKeySecurity(SafeRegistryHandle key, int what, byte[]? descriptor, ref int size);
    [LibraryImport("advapi32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegSetKeySecurity(SafeRegistryHandle key, int what, byte[] descriptor);

    private static int View(string key) => RegPath.Is32(key) ? 0x200 : 0x100;
    private static nint Hive(string key) => RegPath.IsMachine(key) ? unchecked((int)0x80000002) : unchecked((int)0x80000001);

    private static SafeRegistryHandle? OpenKey(string key, int access, out int error)
    {
        error = RegOpenKeyEx(Hive(key), RegPath.SubPath(key), Link, access | View(key), out var h);
        return error == 0 ? new SafeRegistryHandle(h, true) : null;
    }

    private static string Why(int error) => error switch { NotFound => "It is no longer there", Access => "Windows did not allow it", 145 or 1020 => "Something new is in this key", _ => $"Windows answered {error}" };

    private const int Owner = 1, Group = 2, Dacl = 4;

    private static string? Permissions(SafeRegistryHandle h)
    {
        var size = 0;
        _ = RegGetKeySecurity(h, Owner | Group | Dacl, null, ref size);
        if (size is 0 or > 1 << 20) return null;
        var b = new byte[size];
        return RegGetKeySecurity(h, Owner | Group | Dacl, b, ref size) == 0 ? new RawSecurityDescriptor(b, 0).GetSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access) : null;
    }

    /// <summary>Null when any part cannot be read or is a link: what cannot be backed up is not removed.</summary>
    public KeyBackup? ReadKey(string key)
    {
        var budget = 20_000;
        return RegPath.Normalize(key) is { } k ? Read(k, 0) : null;

        KeyBackup? Read(string path, int depth)
        {
            if (--budget < 0 || depth > 64) return null;
            using var h = OpenKey(path, Read_, out _);
            if (h is null || RealRegistry.Read(h, path) is not { IsLink: false } content || Permissions(h) is not { } permissions) return null;
            var keys = new List<KeyBackup>();
            foreach (var sub in content.SubKeys)
            {
                if (Read(path + "\\" + sub, depth + 1) is not { } below) return null;
                keys.Add(below);
            }
            return new KeyBackup(path, permissions, [.. content.Values.Select(ValueBackup.From)], keys);
        }
    }

    public HandResult DeleteKey(KeyBackup expected)
    {
        guard.DemandKey(expected.Key);
        if (RegPath.SubPath(expected.Key).Split('\\').Length < 3) return HandResult.Fail("A key this high up is never removed");
        if (ReadKey(expected.Key) is not { } now) return HandResult.Skip("It is no longer there");
        if (!now.Same(expected)) return HandResult.Skip(Changed);
        BetweenCheckAndChange?.Invoke(expected.Key);
        // Only keys named in the backup are touched. A key that got something new in it cannot be deleted, by Windows' own rule.
        return Down(expected) is var e and not 0 ? HandResult.Fail(Why(e)) : HandResult.Ok();

        int Down(KeyBackup k)
        {
            foreach (var sub in k.Keys) if (Down(sub) is var e and not 0) return e;
            // Compare this one key again at the last moment.
            using (var h = OpenKey(k.Key, Read_, out var error))
            {
                if (h is null) return error;
                if (RealRegistry.Read(h, k.Key) is not { IsLink: false, SubKeys.Count: 0 } c || c.Values.Count != k.Values.Count || !k.Values.All(v => v.Same(c.Value(v.Name) is { } x ? ValueBackup.From(x) : null))) return 1020;
            }
            using var parent = OpenKey(RegPath.Parent(k.Key)!, Read_, out var parentError);
            return parent is null ? parentError : RegDeleteKeyEx(parent, RegPath.Name(k.Key), View(k.Key), 0);
        }
    }

    public HandResult RestoreKey(KeyBackup backup)
    {
        guard.DemandKey(backup.Key);
        var kept = 0;
        var error = Up(backup);
        return error != 0 ? HandResult.Fail(Why(error)) : new HandResult(HandState.Done, backup.Key, kept > 0 ? $"{kept} newer values were kept" : null);

        int Up(KeyBackup k)
        {
            var e = RegCreateKeyEx(Hive(k.Key), RegPath.SubPath(k.Key), 0, null, 0, Read_ | Write_ | WriteDac | View(k.Key), 0, out var raw, out var created);
            if (e != 0) e = RegCreateKeyEx(Hive(k.Key), RegPath.SubPath(k.Key), 0, null, 0, Read_ | Write_ | View(k.Key), 0, out raw, out created);
            if (e != 0) return e;
            using var h = new SafeRegistryHandle(raw, true);
            if (RealRegistry.Read(h, k.Key) is not { IsLink: false } now) return Access;
            foreach (var v in k.Values)
            {
                if (now.Value(v.Name) is { } there) { if (!v.Same(ValueBackup.From(there))) kept++; continue; }
                if ((e = RegSetValueEx(h, v.Name, 0, v.Type, v.Data, v.Data.Length)) != 0) return e;
            }
            foreach (var sub in k.Keys) if ((e = Up(sub)) != 0) return e;
            if (created == 1 && k.Permissions is { } wanted && Permissions(h) != wanted)
            {
                var descriptor = new RawSecurityDescriptor(wanted);
                // Without the "please" flag, Windows drops the marker that says the rules are inherited.
                if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0) descriptor.SetFlags(descriptor.ControlFlags | ControlFlags.DiscretionaryAclAutoInheritRequired);
                var b = new byte[descriptor.BinaryLength];
                descriptor.GetBinaryForm(b, 0);
                _ = RegSetKeySecurity(h, Dacl, b);
            }
            return 0;
        }
    }

    public HandResult DeleteValue(string key, ValueBackup expected)
    {
        guard.DemandKey(key);
        using var h = OpenKey(key, Read_ | Write_, out var error);
        if (h is null) return HandResult.Skip(Why(error));
        if (RealRegistry.Read(h, key) is not { IsLink: false } now || now.Value(expected.Name) is not { } v) return HandResult.Skip("It is no longer there");
        if (!expected.Same(ValueBackup.From(v))) return HandResult.Skip(Changed);
        return RegDeleteValue(h, expected.Name) is var e and not 0 ? HandResult.Fail(Why(e)) : HandResult.Ok();
    }

    public HandResult ChangeValue(string key, ValueBackup? expected, ValueBackup value)
    {
        guard.DemandKey(key);
        var e = RegCreateKeyEx(Hive(key), RegPath.SubPath(key), 0, null, 0, Read_ | Write_ | View(key), 0, out var raw, out _);
        if (e != 0) return HandResult.Fail(Why(e));
        using var h = new SafeRegistryHandle(raw, true);
        if (RealRegistry.Read(h, key) is not { IsLink: false } k) return HandResult.Fail("The key could not be read");
        var now = k.Value(value.Name) is { } v ? ValueBackup.From(v) : null;
        if (value.Same(now)) return HandResult.Ok();
        if (expected is null ? now is not null : !expected.Same(now)) return HandResult.Fail(now is null ? "It is no longer there" : "Something else changed it since, and that stays");
        if ((e = RegSetValueEx(h, value.Name, 0, value.Type, value.Data, value.Data.Length)) != 0) return HandResult.Fail(Why(e));
        if (value.Name.Equals("Path", StringComparison.OrdinalIgnoreCase)) TellPrograms();
        return HandResult.Ok();
    }

    /// <summary>Lets Explorer read PATH again, so new windows get the new value.</summary>
    private static void TellPrograms()
    {
        fixed (char* p = "Environment")
            global::Windows.Win32.PInvoke.SendMessageTimeout(new global::Windows.Win32.Foundation.HWND((void*)0xffff), 0x1A, default, new global::Windows.Win32.Foundation.LPARAM((nint)p), global::Windows.Win32.UI.WindowsAndMessaging.SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 1000, null);
    }

    // ---- Scheduled tasks ----------------------------------------------------------------------------------------

    public string? ReadTask(string path)
    {
        try
        {
            using var service = new Microsoft.Win32.TaskScheduler.TaskService();
            using var task = service.GetTask(path);
            return task?.Xml;
        }
        catch (Exception x) when (x is COMException or IOException or UnauthorizedAccessException) { return null; }
    }

    public HandResult DeleteTask(string path, string expectedXml)
    {
        guard.DemandSystem();
        try
        {
            using var service = new Microsoft.Win32.TaskScheduler.TaskService();
            using var task = service.GetTask(path);
            if (task is null) return HandResult.Skip("It is no longer there");
            if (task.Xml != expectedXml) return HandResult.Skip(Changed);
            if (task.State == Microsoft.Win32.TaskScheduler.TaskState.Running) return HandResult.Skip("It is running");
            task.Folder.DeleteTask(task.Name, false);
            return HandResult.Ok();
        }
        catch (Exception x) when (x is COMException or IOException or UnauthorizedAccessException) { return HandResult.Fail(x.Message); }
    }

    public HandResult RestoreTask(string path, string xml)
    {
        guard.DemandSystem();
        try
        {
            using var service = new Microsoft.Win32.TaskScheduler.TaskService();
            using (var there = service.GetTask(path)) if (there is not null) return HandResult.Fail("A task with this name exists again, and that stays");
            var cut = path.LastIndexOf('\\');
            using var folder = cut <= 0 ? service.RootFolder : service.GetFolder(path[..cut]) ?? service.RootFolder.CreateFolder(path[..cut]);
            using var made = folder.RegisterTask(path[(cut + 1)..], xml, Microsoft.Win32.TaskScheduler.TaskCreation.Create);
            return HandResult.Ok(path);
        }
        catch (Exception x) when (x is COMException or IOException or UnauthorizedAccessException or InvalidOperationException) { return HandResult.Fail(x.Message); }
    }
}
