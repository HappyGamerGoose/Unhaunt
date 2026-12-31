using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Cleaner.Windows;

/// <summary>The three things the app may leave outside its own folder. Each is made on one click and removed with one call.</summary>
public interface ITraces
{
    string? Key(string address);
    void SaveKey(string address, string key);
    void DropKey();
    bool StartsWithWindows { get; }
    void StartWithWindows(string? program);
    void DropMenu();
    /// <summary>What Windows noted about this program's icon beside the clock.</summary>
    void DropIcon(string program);
    /// <summary>What Windows' list of installed apps says about the copy in this folder. Setup writes three numbers there.</summary>
    void ShowVersion(string root, string version);
}

/// <param name="test">A copy that works on test data never reads, replaces or removes the owner's key.</param>
public sealed partial class RealTraces(bool test = false) : ITraces
{
    private readonly string _keyName = test ? KeyName + " (test)" : KeyName;

    /// <summary>One name only, so the uninstaller can remove it with one call and without the database.</summary>
    public const string KeyName = "Unhaunt model key";
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunName = "Unhaunt";
    /// <summary>1.0 has no switch that makes this. The uninstaller removes it all the same.</summary>
    public const string MenuKey = @"Software\Classes\*\shell\Unhaunt";

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type;
        public nint TargetName, Comment;
        public long LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist, AttributeCount;
        public nint Attributes, TargetAlias, UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out nint credential);
    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(in Credential credential, uint flags);
    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, uint type, uint flags);
    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(nint credential);

    /// <summary>The key belongs to one address. Another address never gets it.</summary>
    public unsafe string? Key(string address)
    {
        if (!CredRead(_keyName, 1, 0, out var p)) return null;
        try
        {
            var c = (Credential*)p;
            if (!string.Equals(Marshal.PtrToStringUni(c->UserName), address, StringComparison.OrdinalIgnoreCase)) return null;
            return c->BlobSize == 0 ? null : Encoding.Unicode.GetString((byte*)c->Blob, (int)c->BlobSize);
        }
        finally { CredFree(p); }
    }

    public void SaveKey(string address, string key)
    {
        if (key.Length == 0) { DropKey(); return; }
        nint name = Marshal.StringToHGlobalUni(_keyName), user = Marshal.StringToHGlobalUni(address), blob = Marshal.StringToHGlobalUni(key);
        try
        {
            var c = new Credential { Type = 1, TargetName = name, UserName = user, Blob = blob, BlobSize = (uint)key.Length * 2, Persist = 2 };
            if (!CredWrite(c, 0)) throw new IOException($"Windows Credential Manager did not take the key: {Marshal.GetLastPInvokeErrorMessage()}");
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(blob);
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(user);
        }
    }

    public void DropKey() => CredDelete(_keyName, 1, 0);

    public bool StartsWithWindows { get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunName) is string; } }

    public void StartWithWindows(string? program)
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (program is null) k?.DeleteValue(RunName, throwOnMissingValue: false);
        else k?.SetValue(RunName, $"\"{program}\" --tray");
    }

    public const string IconKey = @"Control Panel\NotifyIconSettings";

    public void DropIcon(string program)
    {
        using var all = Registry.CurrentUser.OpenSubKey(IconKey, writable: true);
        foreach (var name in all?.GetSubKeyNames() ?? [])
        {
            using (var k = all!.OpenSubKey(name)) if (k?.GetValue("ExecutablePath") is not string path || !path.Equals(program, StringComparison.OrdinalIgnoreCase)) continue;
            all.DeleteSubKey(name, throwOnMissingSubKey: false);
        }
    }

    public const string AppKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\HappyGamerGoose.Unhaunt";

    public void ShowVersion(string root, string version) => ShowVersion(AppKey, root, version);

    /// <summary>Corrects the one text in the entry that Setup made for this very folder. It never makes an entry.</summary>
    public static bool ShowVersion(string key, string root, string version)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key, writable: true);
        if (k?.GetValue("DisplayVersion") is not string now || now == version) return false;
        if (k.GetValue("InstallLocation") is not string place || !place.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
        k.SetValue("DisplayVersion", version);
        return true;
    }

    public void DropMenu() => Registry.CurrentUser.DeleteSubKeyTree(MenuKey, throwOnMissingSubKey: false);
}
