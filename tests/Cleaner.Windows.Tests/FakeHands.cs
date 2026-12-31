namespace Cleaner.Windows.Tests;

public sealed class PowerCut : Exception;

/// <summary>The same promises as the real hands, on a fake PC, with a plug that can be pulled at any step.</summary>
public sealed class FakeHands(FakePc pc) : IHands
{
    private const string Bin = @"C:\$Recycle.Bin\S-1-5-21\";
    private readonly Dictionary<string, (string Original, DateTime When)> _info = new(StringComparer.OrdinalIgnoreCase);
    private int _next;

    /// <summary>Steps left until the power goes. Null: it stays on.</summary>
    public int? Fuse { get; set; }
    public int Steps { get; private set; }
    public int Changes { get; private set; }

    public void Step()
    {
        Steps++;
        if (Fuse is { } f && (Fuse = f - 1) <= 0) { Fuse = null; throw new PowerCut(); }
    }

    private HandResult Do(Action change, string? place = null)
    {
        Step();
        change();
        Changes++;
        Step();
        return HandResult.Ok(place);
    }

    private static bool Same(FileEntry? now, FileEntry seen) => now is not null && Gatherer.Print(now) == Gatherer.Print(seen);

    public IReadOnlyList<HandResult> Recycle(IReadOnlyList<FileEntry> seen, CancellationToken stop) => [.. seen.Select(s =>
    {
        if (!Same(pc.Stat(s.Path), s)) return HandResult.Skip("changed");
        var place = $"{Bin}$R{++_next:000000}{WinPath.Extension(s.Path)}";
        return Do(() => { pc.Move(s.Path, place); _info[place] = (s.Path, pc.Now); Rights[place] = "the user's"; }, place);
    })];

    public IReadOnlyList<HandResult> Delete(IReadOnlyList<FileEntry> seen, CancellationToken stop) => [.. seen.Select(s => !Same(pc.Stat(s.Path), s) ? HandResult.Skip("changed") : Do(() => pc.Remove(s.Path)))];

    public HandResult Rename(FileEntry seen, string newPath) => !Same(pc.Stat(seen.Path), seen) ? HandResult.Skip("changed") : pc.Find(newPath) is not null ? HandResult.Skip("taken") : Do(() => pc.Move(seen.Path, newPath), newPath);

    public HandResult MoveBack(string binPath, string original, string to)
    {
        if (!_info.TryGetValue(binPath, out var i) || i.Original != original) throw new ChangeRefusedException("not ours");
        return pc.Find(to) is not null ? HandResult.Fail("taken") : Do(() => { pc.Move(binPath, to); _info.Remove(binPath); if (Rights.Remove(binPath, out var r) && r == "closed") Rights[to] = r; else Rights.Remove(to); }, to);
    }

    public string? FindInBin(string original, DateTime since) => _info.Where(i => i.Value.Original.Equals(original, StringComparison.OrdinalIgnoreCase) && i.Value.When >= since).OrderBy(i => i.Value.When).Select(i => i.Key).LastOrDefault();

    public HandResult Purge(string binPath, string original) => _info.TryGetValue(binPath, out var i) && i.Original == original ? Do(() => { pc.Remove(binPath); _info.Remove(binPath); }) : throw new ChangeRefusedException("not ours");

    /// <summary>Who may do what, for everything where that does not simply follow from its folder. Windows gives the user all rights to what is in the bin.</summary>
    public Dictionary<string, string> Rights { get; } = new(StringComparer.OrdinalIgnoreCase);
    private const string FromFolder = "from its folder";

    public AccessRights? ReadRights(string path) => pc.Find(path) is null ? null : new AccessRights([Rights.GetValueOrDefault(path, FromFolder)], 0, 0, new Dictionary<string, int>());
    public HandResult CloseRights(string binPath, string original) { Step(); if (!_info.TryGetValue(binPath, out var i) || i.Original != original) throw new ChangeRefusedException("not ours"); Rights[binPath] = "closed"; return HandResult.Ok(binPath); }
    public HandResult SetRights(string path, string original, AccessRights rights) { Step(); if (rights.Kinds[0] == FromFolder) Rights.Remove(path); else Rights[path] = rights.Kinds[0]; return HandResult.Ok(path); }

    private IRegistry Registry => pc;

    public KeyBackup? ReadKey(string key) => pc.Breaks?.Invoke(key) is { } broken ? throw broken : Registry.Open(key) is not { IsLink: false } k ? null
        : new KeyBackup(key, "D:", [.. k.Values.Select(ValueBackup.From)], [.. k.SubKeys.Select(s => ReadKey(key + "\\" + s)!)]);

    public HandResult DeleteKey(KeyBackup expected)
    {
        if (!expected.Same(ReadKey(expected.Key))) return HandResult.Skip("changed");
        foreach (var sub in expected.Keys) DeleteKey(sub);
        return Do(() => pc.RemoveKey(expected.Key));
    }

    public HandResult RestoreKey(KeyBackup backup)
    {
        Do(() => pc.Key(backup.Key));
        foreach (var v in backup.Values) if (Registry.Open(backup.Key)!.Value(v.Name) is null) Do(() => pc.Key(backup.Key).Values[v.Name] = new RegValue(v.Name, v.Type, v.Data));
        foreach (var sub in backup.Keys) RestoreKey(sub);
        return HandResult.Ok();
    }

    public HandResult DeleteValue(string key, ValueBackup expected) =>
        Registry.Open(key)?.Value(expected.Name) is { } v && expected.Same(ValueBackup.From(v)) ? Do(() => { pc.Key(key).Values.Remove(expected.Name); Mirror(key, expected, false); }) : HandResult.Skip("changed");

    public HandResult ChangeValue(string key, ValueBackup? expected, ValueBackup value)
    {
        var now = Registry.Open(key)?.Value(value.Name) is { } v ? ValueBackup.From(v) : null;
        if (value.Same(now)) return HandResult.Ok();
        if (expected is null ? now is not null : !expected.Same(now)) return HandResult.Fail("changed");
        return Do(() => { pc.Key(key).Values[value.Name] = new RegValue(value.Name, value.Type, value.Data); Mirror(key, value, true); });
    }

    /// <summary>The fake keeps startup entries and PATH in a list as well.</summary>
    private void Mirror(string key, ValueBackup v, bool there)
    {
        if (v.Name == "Path")
        {
            pc.SystemEntries.RemoveAll(e => e.Kind == ItemKind.PathEntry && e.Location == key);
            foreach (var part in new RegValue(v.Name, v.Type, v.Data).Text!.Split(';')) pc.Entry(ItemKind.PathEntry, key, part, part, "Path");
        }
        else if (!there) pc.SystemEntries.RemoveAll(e => e.Location == key && e.ValueName == v.Name);
        else if (key.EndsWith("Run", StringComparison.Ordinal)) pc.Entry(ItemKind.StartupEntry, key, v.Name, new RegValue(v.Name, v.Type, v.Data).Text!, v.Name);
    }

    public HandResult Repoint(FileEntry seen, string newTarget) => !Same(pc.Stat(seen.Path), seen) ? HandResult.Skip("changed") : Do(() => Write(seen.Path, "link to " + newTarget), seen.Path);
    public HandResult PutBack(string path, byte[] expected, byte[] content) => pc.Find(path)?.Content?.AsSpan().SequenceEqual(expected) == true ? Do(() => { pc.Find(path)!.Content = content; pc.Find(path)!.Size = content.Length; }) : HandResult.Fail("changed");
    private void Write(string path, string text) { var n = pc.Find(path)!; n.Content = System.Text.Encoding.UTF8.GetBytes(text); n.Size = n.Content.Length; n.Changed = pc.Now; }

    public List<string> RemovedPackages { get; } = [];
    public string? PackageRefusal { get; set; }
    public HandResult RemovePackage(string fullName)
    {
        if (PackageRefusal is { } why) return HandResult.Fail(why);
        RemovedPackages.Add(fullName);
        return HandResult.Ok();
    }

    public Dictionary<string, string> TaskXml { get; } = [];
    public string? ReadTask(string path) => TaskXml.GetValueOrDefault(path);
    public HandResult DeleteTask(string path, string expectedXml) => Do(() => { TaskXml.Remove(path); pc.SystemEntries.RemoveAll(e => e.Location == path); });
    public HandResult RestoreTask(string path, string xml) => TaskXml.ContainsKey(path) ? HandResult.Fail("taken") : Do(() => { TaskXml[path] = xml; pc.Entry(ItemKind.ScheduledTask, path, WinPath.Name(path), xml); });
}
