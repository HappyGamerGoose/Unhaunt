using System.Buffers.Binary;
using System.Text;
using Cleaner.Core;

namespace Cleaner.Engine;

/// <summary>A driver package somebody added to Windows. Oem is the name Windows gave it, such as oem24.inf.</summary>
public sealed record DriverPackage(string Oem, string Inf, string Provider, Guid Class, DateTime Date, ulong Version, long Size);

/// <summary>
/// Finds driver packages that a newer one from the same maker replaced and that no device uses, not even an unplugged
/// one. Windows' own driver tool looks again before it removes any.
/// </summary>
public static class OldDrivers
{
    private const string Database = @"HKLM\SYSTEM\DriverDatabase\", Classes = @"HKLM\SYSTEM\CurrentControlSet\Control\Class";
    /// <summary>Extensions add to another driver, and Windows does not say in the same place which device uses them.</summary>
    private static readonly Guid Extension = new("e2f84ce7-8efa-411c-aa69-97454ca4cb57");

    /// <summary>Null when the lists cannot be read in full.</summary>
    public static IReadOnlyList<DriverPackage>? Find(IRegistry registry)
    {
        if (registry.Open(Classes) is not { } classes || registry.Open(Database + "DriverInfFiles") is not { } files) return null;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in classes.SubKeys)
        {
            if (registry.Open($@"{Classes}\{c}") is not { } devices) return null;
            foreach (var d in devices.SubKeys.Where(d => d.Length == 4 && d.All(char.IsAsciiDigit)))
            {
                if (registry.Open($@"{Classes}\{c}\{d}") is not { } device) return null;
                if (device.Text("InfPath") is { } inf) used.Add(inf);
            }
        }
        var all = new List<DriverPackage>();
        foreach (var oem in files.SubKeys.Where(IsOem))
        {
            if (registry.Open(Database + @"DriverInfFiles\" + oem)?.Value("") is not { } v) continue;
            var folders = Encoding.Unicode.GetString(v.Raw).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (folders.Length != 1 || registry.Open(Database + @"DriverPackages\" + folders[0]) is not { } p) continue;
            if (p.Value("Version")?.Raw is not { Length: >= 40 } raw || p.Text("InfName") is not { Length: > 0 } name || p.Text("Provider") is not { Length: > 0 } maker) continue;
            var size = p.Value("FileSize")?.Raw is { Length: 8 } s ? BitConverter.ToInt64(s) : p.Value("FileSize")?.Number ?? 0;
            var ticks = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(24));
            all.Add(new DriverPackage(oem, name, maker, new Guid(raw.AsSpan(8, 16)), ticks is > 0 and < 2650467743990000000 ? DateTime.FromFileTimeUtc(ticks) : default, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(32)), size));
        }
        return [.. all.Where(old => !used.Contains(old.Oem) && old.Class != Extension && all.Any(n => used.Contains(n.Oem) && n.Class == old.Class
            && n.Inf.Equals(old.Inf, StringComparison.OrdinalIgnoreCase) && n.Provider.Equals(old.Provider, StringComparison.OrdinalIgnoreCase)
            && n.Date >= old.Date && n.Version > old.Version))];
    }

    public static bool IsOem(string? name) => name is { Length: >= 8 and <= 13 } && name.StartsWith("oem", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) && name[3..^4].All(char.IsAsciiDigit);
}
