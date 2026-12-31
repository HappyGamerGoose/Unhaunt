using Cleaner.Core;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Registry;

namespace Cleaner.Windows;

/// <summary>The real registry, read only, with raw bytes and types. Symbolic-link keys are opened as themselves and marked.</summary>
public sealed unsafe class RealRegistry : IRegistry
{
    private const int OpenLink = 0x8;

    internal static SafeRegistryHandle? OpenKey(string path, REG_SAM_FLAGS access, out WIN32_ERROR error)
    {
        error = WIN32_ERROR.ERROR_INVALID_NAME;
        if (RegPath.Normalize(path) is not { } key) return null;
        using var hive = new SafeRegistryHandle(new IntPtr(RegPath.IsMachine(key) ? unchecked((int)0x80000002) : unchecked((int)0x80000001)), false);
        error = PInvoke.RegOpenKeyEx(hive, RegPath.SubPath(key), OpenLink, access | (RegPath.Is32(key) ? REG_SAM_FLAGS.KEY_WOW64_32KEY : REG_SAM_FLAGS.KEY_WOW64_64KEY), out var h);
        if (error == 0) return h;
        h.Dispose();
        return null;
    }

    public Presence Exists(string key)
    {
        using var h = OpenKey(key, REG_SAM_FLAGS.KEY_QUERY_VALUE, out var error);
        return error switch { 0 => Presence.Found, WIN32_ERROR.ERROR_FILE_NOT_FOUND or WIN32_ERROR.ERROR_PATH_NOT_FOUND => Presence.Missing, _ => Presence.Unknown };
    }

    public RegKey? Open(string key)
    {
        using var h = OpenKey(key, REG_SAM_FLAGS.KEY_READ, out _);
        return h is null ? null : Read(h, key);
    }

    public static RegKey? Read(SafeRegistryHandle h, string key)
    {
        var raw = new HKEY(h.DangerousGetHandle());
        uint subs = 0, longestSub = 0, values = 0, longestName = 0, longestData = 0;
        if (PInvoke.RegQueryInfoKey(raw, default, null, null, &subs, &longestSub, null, &values, &longestName, &longestData, null, null) != 0) return null;

        var names = new List<string>((int)subs);
        var name = new char[Math.Max(longestSub, longestName) + 2];
        for (uint i = 0; ; i++)
        {
            var n = (uint)name.Length;
            WIN32_ERROR e;
            fixed (char* p = name) e = PInvoke.RegEnumKeyEx(raw, i, new PWSTR(p), &n, null, default, null, null);
            if (e == WIN32_ERROR.ERROR_NO_MORE_ITEMS) break;
            if (e != 0) return null;
            names.Add(new string(name, 0, (int)n));
        }

        var list = new List<RegValue>((int)values);
        var link = false;
        var data = new byte[longestData + 16];
        for (uint i = 0; ; i++)
        {
            uint n = (uint)name.Length, type = 0, size = (uint)data.Length;
            WIN32_ERROR e;
            fixed (char* p = name) fixed (byte* d = data) e = PInvoke.RegEnumValue(raw, i, new PWSTR(p), &n, null, &type, d, &size);
            if (e == WIN32_ERROR.ERROR_NO_MORE_ITEMS) break;
            if (e == WIN32_ERROR.ERROR_MORE_DATA && data.Length < 64 << 20) { data = new byte[size * 2 + 1024]; name = new char[17_000]; i--; continue; } // it grew meanwhile
            if (e != 0) return null;
            var value = new RegValue(new string(name, 0, (int)n), (int)type, data[..(int)size]);
            if (type == 6 && value.Name.Equals("SymbolicLinkValue", StringComparison.OrdinalIgnoreCase)) link = true;
            list.Add(value);
        }
        GC.KeepAlive(h);
        return new RegKey(key, link, names, list);
    }

    /// <summary>When the key itself last changed.</summary>
    public static DateTime? Changed(string key)
    {
        using var h = OpenKey(key, REG_SAM_FLAGS.KEY_READ, out _);
        if (h is null) return null;
        uint cch = 0;
        if (PInvoke.RegQueryInfoKey(h, default, ref cch, out _, out _, out _, out _, out _, out _, out _, out var t) != 0) return null;
        return DateTime.FromFileTimeUtc(((long)t.dwHighDateTime << 32) | (uint)t.dwLowDateTime);
    }
}
