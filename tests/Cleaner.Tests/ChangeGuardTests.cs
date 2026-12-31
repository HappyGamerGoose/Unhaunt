namespace Cleaner.Tests;

/// <summary>"Protect this PC": this check exists, and passes, before any code that deletes.</summary>
public class ChangeGuardTests
{
    private const string Temp = @"C:\Users\ann\AppData\Local\Temp";

    [Theory]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\cleaner-tests\a.txt", true)]
    [InlineData(@"c:/users/ANN/appdata/local/temp/CLEANER-TESTS/deep/a.txt", true)]
    [InlineData(@"\\?\C:\Users\ann\AppData\Local\Temp\cleaner-tests\a.txt", true)]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\cleaner-tests", false)] // the folder itself stays
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\cleaner-tests-2\a.txt", false)]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\a.txt", false)]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\cleaner-tests\..\a.txt", false)]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\cleaner-tests\a.txt:stream", false)]
    [InlineData(@"C:\Users\ann\AppData\Local\Temp\cleaner-tests\a. ", false)]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume3\x", false)]
    [InlineData(@"\\server\share\cleaner-tests\a", false)]
    [InlineData(@"cleaner-tests\a", false)]
    [InlineData(@"C:\", false)]
    [InlineData(@"C:", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Preview_allows_only_the_test_folder(string? path, bool allowed)
    {
        var guard = ChangeGuard.Preview(Temp);
        Assert.Equal(allowed, guard.AllowsPath(path));
        if (!allowed) Assert.Throws<ChangeRefusedException>(() => guard.DemandPath(path));
    }

    [Theory]
    [InlineData(@"HKCU\Software\CleanerTests\a", true)]
    [InlineData(@"HKEY_CURRENT_USER\software\cleanertests\a\b", true)]
    [InlineData(@"HKCU\Software\CleanerTests", false)]
    [InlineData(@"HKCU\Software\CleanerTests2\a", false)]
    [InlineData(@"HKCU\Software", false)]
    [InlineData(@"HKLM\Software\CleanerTests\a", false)]
    [InlineData(@"HKCU\Software\CleanerTests\\a", false)]
    [InlineData(@"HKU\S-1-5-21\Software\CleanerTests\a", false)]
    [InlineData(null, false)]
    public void Preview_allows_only_the_test_key(string? key, bool allowed)
    {
        var guard = ChangeGuard.Preview(Temp);
        Assert.Equal(allowed, guard.AllowsKey(key));
        if (!allowed) Assert.Throws<ChangeRefusedException>(() => guard.DemandKey(key));
    }

    [Fact]
    public void Preview_never_allows_system_changes()
    {
        var guard = ChangeGuard.Preview(Temp);
        Assert.False(guard.AllowsSystem);
        Assert.Throws<ChangeRefusedException>(guard.DemandSystem);
    }

    [Fact]
    public void The_real_guard_allows_plain_paths_and_keys_only()
    {
        var guard = ChangeGuard.Real(Temp);
        Assert.True(guard.RealCleaning && guard.AllowsSystem);
        Assert.True(guard.AllowsPath(@"C:\Users\ann\Downloads\a.zip"));
        Assert.True(guard.AllowsKey(@"HKCU\Software\Fooly"));
        Assert.False(guard.AllowsPath(@"\\server\share\a"));
        Assert.False(guard.AllowsPath(@"\\?\GLOBALROOT\Device\HarddiskVolume3\x"));
        Assert.False(guard.AllowsPath(@"relative\a"));
        Assert.False(guard.AllowsPath(null));
        Assert.False(guard.AllowsKey(null));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Temp")]
    [InlineData(@"relative")]
    [InlineData(@"\\server\temp\x")]
    public void A_strange_temp_folder_is_refused(string temp) =>
        Assert.Throws<ArgumentException>(() => ChangeGuard.Preview(temp));

    [Fact]
    public void Random_paths_outside_the_test_folder_are_always_refused()
    {
        var guard = ChangeGuard.Preview(Temp);
        var rnd = new Random(1);
        string[] bits = ["C:", "D:", "\\", "/", "..", ".", "Users", "ann", "AppData", "Local", "Temp", "cleaner-tests", "a.txt", " ", ":", "\\\\?\\", "\0", "%TEMP%", "*"];
        for (var i = 0; i < 200_000; i++)
        {
            var path = (rnd.Next(2) == 0 ? Temp + "\\" : "") + string.Concat(Enumerable.Range(0, rnd.Next(1, 9)).Select(_ => bits[rnd.Next(bits.Length)] + (rnd.Next(2) == 0 ? "\\" : "")));
            if (!guard.AllowsPath(path)) continue;
            // Resolve it the way a naive program would, and make sure it still lands in the test folder.
            var stack = new List<string>();
            foreach (var part in path.Replace('/', '\\').Replace(@"\\?\", "").Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
                else if (part != ".") stack.Add(part);
            }
            Assert.StartsWith((Temp + @"\cleaner-tests\").ToLowerInvariant(), string.Join('\\', stack).ToLowerInvariant() + "\\");
        }
    }
}
