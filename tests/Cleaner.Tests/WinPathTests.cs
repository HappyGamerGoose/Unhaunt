namespace Cleaner.Tests;

public class WinPathTests
{
    [Fact]
    public void Parent_always_ends()
    {
        var r = new Random(3);
        const string letters = @"\\\\::a.?/ ";
        for (var i = 0; i < 100_000; i++)
        {
            string? p = string.Concat(Enumerable.Range(0, r.Next(0, 12)).Select(_ => letters[r.Next(letters.Length)]));
            var steps = 0;
            for (; p is not null; p = WinPath.IsRoot(p) ? null : WinPath.Parent(p)) Assert.True(++steps < 40, $"never ends: {p}");
        }
        Assert.Equal(@"C:\", WinPath.Parent(@"C:\a"));
        Assert.Null(WinPath.Parent(@"C:\"));
    }

    [Fact]
    public void Normalize_gives_one_spelling_or_refuses()
    {
        Assert.Equal(@"C:\a\b", WinPath.Normalize(@"\\?\c:/a//b\"));
        foreach (var bad in new[] { @"C:a", @"C:\a\..\b", @"C:\a.", @"C:\a ", @"C:\NUL", @"C:\con.txt", @"C:\a:b", @"\\s\c", @"\\.\C:\a", @"\\?\UNC\s\c", "", null, @"C:\a*" }) Assert.Null(WinPath.Normalize(bad));
    }
}
