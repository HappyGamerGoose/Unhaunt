using System.Globalization;
using System.Text;
using System.Text.Json;
using Cleaner.Core;
using Cleaner.Data;

namespace Cleaner.Executor;

public sealed record ValueBackup(string Name, int Type, byte[] Data)
{
    public static ValueBackup From(RegValue v) => new(v.Name, v.Type, v.Raw);
    public bool Same(ValueBackup? o) => o is not null && Name.Equals(o.Name, StringComparison.OrdinalIgnoreCase) && Type == o.Type && Data.AsSpan().SequenceEqual(o.Data);
}

/// <summary>One registry key with everything below it: types, raw bytes and permissions.</summary>
public sealed record KeyBackup(string Key, string? Permissions, IReadOnlyList<ValueBackup> Values, IReadOnlyList<KeyBackup> Keys)
{
    public bool Same(KeyBackup? o)
    {
        if (o is null || !RegPath.Same(Key, o.Key) || Permissions != o.Permissions || Values.Count != o.Values.Count || Keys.Count != o.Keys.Count) return false;
        var values = o.Values.ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        var keys = o.Keys.ToDictionary(k => k.Key, StringComparer.OrdinalIgnoreCase);
        return Values.All(v => v.Same(values.GetValueOrDefault(v.Name))) && Keys.All(k => k.Same(keys.GetValueOrDefault(k.Key)));
    }

    /// <summary>True when everything in here is also in the other one.</summary>
    public bool IsIn(KeyBackup? o) => o is not null && Values.All(v => o.Values.Any(v.Same)) && Keys.All(k => k.IsIn(o.Keys.FirstOrDefault(x => RegPath.Same(x.Key, k.Key))));
}

/// <summary>What undo needs, written down before the change.</summary>
public sealed record UndoInfo
{
    /// <summary>File name in the backup folder.</summary>
    public string? Backup { get; init; }
    public KeyBackup? Key { get; init; }
    public string? ValueKey { get; init; }
    public ValueBackup? Value { get; init; }
    /// <summary>A PATH entry: the part that went, and how many parts stood before it.</summary>
    public string? PathPart { get; init; }
    public int PathIndex { get; init; }
    public string? TaskXml { get; init; }
    /// <summary>The helper's own record of an administrator item, kept where only administrators can write.</summary>
    public string? Receipt { get; init; }
    public string? NewPath { get; init; }
    public byte[]? OldBytes { get; init; }
    public byte[]? NewBytes { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, Store.Json);
    public static UndoInfo? From(string? json) => json is null ? null : JsonSerializer.Deserialize<UndoInfo>(json, Store.Json);
}

/// <summary>Registry backups: JSON for the app, a .reg copy for people.</summary>
public static class Backups
{
    /// <summary>Writes both files, reads the JSON back and compares. Throws if anything differs, so nothing is removed.</summary>
    public static string Save(string folder, string name, UndoInfo info)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, name + ".json");
        Write(file, Encoding.UTF8.GetBytes(info.ToJson()));
        Write(Path.Combine(folder, name + ".reg"), [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(RegText(info))]);

        var again = UndoInfo.From(File.ReadAllText(file));
        var same = info.Key is not null ? info.Key.Same(again?.Key) : info.Value is not null && info.Value.Same(again?.Value) && info.ValueKey == again!.ValueKey;
        return same ? name + ".json" : throw new IOException("The backup did not read back the same");
    }

    /// <summary>Only the 10,000 simulated crashes switch this off: their "power cut" never reaches the real disk.</summary>
    internal static bool ReachTheDisk { get; set; } = true;

    private static void Write(string file, byte[] content)
    {
        using var s = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, ReachTheDisk ? FileOptions.WriteThrough : FileOptions.None);
        s.Write(content);
        s.Flush(ReachTheDisk);
    }

    public static UndoInfo? Load(string folder, string file)
    {
        // The name comes out of the database. It may only ever name a file in this folder.
        if (file != Path.GetFileName(file) || !file.EndsWith(".json", StringComparison.Ordinal)) return null;
        var path = Path.Combine(folder, file);
        return File.Exists(path) ? UndoInfo.From(File.ReadAllText(path)) : null;
    }

    public static string RegText(UndoInfo info)
    {
        var b = new StringBuilder("Windows Registry Editor Version 5.00\r\n");
        if (info.Key is not null) Add(info.Key);
        else if (info is { Value: { } v, ValueKey: { } k }) { b.Append($"\r\n[{Name(k)}]\r\n"); Value(v); }
        return b.ToString();

        void Add(KeyBackup key)
        {
            b.Append($"\r\n[{Name(key.Key)}]\r\n");
            foreach (var value in key.Values) Value(value);
            foreach (var sub in key.Keys) Add(sub);
        }

        void Value(ValueBackup value)
        {
            static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            b.Append(value.Name.Length == 0 ? "@" : Q(value.Name)).Append('=');
            var text = value.Type == RegValue.Sz && value.Data.Length >= 2 && value.Data.Length % 2 == 0 ? Encoding.Unicode.GetString(value.Data) : null;
            if (text is not null && text[^1] == '\0' && !text[..^1].Any(char.IsControl)) b.Append(Q(text[..^1]));
            else if (value is { Type: RegValue.Dword, Data.Length: 4 }) b.Append("dword:").Append(BitConverter.ToUInt32(value.Data).ToString("x8", CultureInfo.InvariantCulture));
            else b.Append(value.Type == RegValue.Binary ? "hex:" : $"hex({value.Type:x}):").Append(string.Join(',', value.Data.Select(x => x.ToString("x2", CultureInfo.InvariantCulture))));
            b.Append("\r\n");
        }
    }

    /// <summary>The name regedit uses. The 32-bit view is a folder of its own there.</summary>
    private static string Name(string key)
    {
        var hive = RegPath.IsMachine(key) ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
        var sub = RegPath.SubPath(key);
        if (RegPath.Is32(key) && RegPath.IsMachine(key) && sub.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase)) sub = @"SOFTWARE\WOW6432Node\" + sub[9..];
        return sub.Length == 0 ? hive : $@"{hive}\{sub}";
    }
}
