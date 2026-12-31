using System.Text;
using Cleaner.Core;

namespace Cleaner.Windows;

/// <summary>When the user last started a program. Windows keeps this list per user, with the names shifted by 13 letters.</summary>
public static class LastUse
{
    private const string Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    public static IReadOnlyDictionary<string, DateTime> Read(IRegistry registry, KnownFolders f)
    {
        var used = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        (string Id, string? Folder)[] known =
        [
            ("{6D809377-6AF0-444B-8957-A3773F02200E}", f.ProgramFiles), ("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", f.ProgramFilesX86), ("{F38BF404-1D43-42F2-9305-67DE0B28FC23}", f.Windows),
            ("{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}", f.Local), ("{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}", f.Roaming), ("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", f.Windows + @"\System32"),
        ];
        foreach (var list in registry.Open(Key)?.SubKeys ?? [])
        {
            foreach (var v in registry.Open($@"{Key}\{list}\Count")?.Values ?? [])
            {
                if (v.Raw.Length < 68) continue;
                var ticks = BitConverter.ToInt64(v.Raw, 60);
                if (ticks <= 0 || ticks > DateTime.MaxValue.ToFileTimeUtc()) continue;
                var name = Shift(v.Name);
                foreach (var (id, folder) in known)
                    if (folder is not null && name.StartsWith(id, StringComparison.OrdinalIgnoreCase)) name = folder + name[id.Length..];
                var when = DateTime.FromFileTimeUtc(ticks);
                if (!used.TryGetValue(name, out var old) || old < when) used[name] = when;
            }
        }
        return used;
    }

    private static string Shift(string s)
    {
        var b = new StringBuilder(s.Length);
        foreach (var c in s) b.Append(c switch { >= 'a' and <= 'z' => (char)((c - 'a' + 13) % 26 + 'a'), >= 'A' and <= 'Z' => (char)((c - 'A' + 13) % 26 + 'A'), _ => c });
        return b.ToString();
    }
}
