namespace Cleaner.Tests;

/// <summary>"Startup entries, services and registry commands hold command lines, not paths." Unknown always means keep.</summary>
public class CommandTargetTests
{
    private static readonly FakePc Pc = Build();
    private static FakePc Build()
    {
        var pc = new FakePc();
        pc.File(@"C:\Program Files\Good App\good.exe", 1000);
        pc.File(@"C:\Tools\tool.exe", 1000);
        pc.File(@"C:\Tools\lib.dll", 1000);
        pc.File(@"C:\Windows\SysWOW64\only32.exe", 1000);
        pc.File(@"C:\Tools\job.ps1", 1000);
        pc.File(@"C:\Secret\x.exe", 1000);
        pc.Find(@"C:\Secret")!.Denied = true;
        return pc;
    }

    [Theory]
    // Works
    [InlineData("\"C:\\Program Files\\Good App\\good.exe\" --tray", Presence.Found)]
    [InlineData(@"C:\Program Files\Good App\good.exe --tray", Presence.Found)]
    [InlineData(@"%ProgramFiles%\Good App\good.exe", Presence.Found)]
    [InlineData(@"C:\Tools\tool", Presence.Found)]
    [InlineData(@"only32.exe", Presence.Found)]
    [InlineData(@"C:\Windows\System32\only32.exe", Presence.Found)]
    [InlineData(@"rundll32.exe C:\Tools\lib.dll,Entry", Presence.Found)]
    [InlineData("rundll32.exe \"C:\\Tools\\lib.dll\",Entry 1", Presence.Found)]
    [InlineData(@"\SystemRoot\System32\notepad.exe -x", Presence.Found)]
    [InlineData(@"\??\C:\Tools\tool.exe", Presence.Found)]
    // Gone
    [InlineData("\"C:\\Program Files\\Gone\\gone.exe\" --tray", Presence.Missing)]
    [InlineData(@"C:\Program Files\Gone\gone.exe --tray", Presence.Missing)]
    [InlineData("rundll32.exe \"C:\\Program Files\\Gone\\x.dll\",Entry", Presence.Missing)]
    [InlineData("regsvr32.exe /s \"C:\\Program Files\\Gone\\x.dll\"", Presence.Missing)]
    [InlineData("cmd.exe /c \"C:\\Program Files\\Gone\\run.bat\"", Presence.Missing)]
    [InlineData("wscript.exe \"C:\\Program Files\\Gone\\run.vbs\"", Presence.Missing)]
    // Nobody can say
    [InlineData("%EMPTY%", Presence.Unknown)] // a variable that is set to nothing
    [InlineData("%EMPTY%%EMPTY% ", Presence.Unknown)]
    [InlineData(@"\SystemRoot\System32\svchost.exe -k netsvcs", Presence.Unknown)] // runs a library that is named elsewhere
    [InlineData(@"E:\Portable\app.exe", Presence.Unknown)]
    [InlineData(@"\\server\share\app.exe", Presence.Unknown)]
    [InlineData(@"\\?\UNC\server\share\app.exe", Presence.Unknown)]
    [InlineData(@"C:\Secret\x.exe", Presence.Unknown)]
    [InlineData(@"%NOTDEFINED%\app.exe", Presence.Unknown)]
    [InlineData(@"nowhere.exe", Presence.Unknown)]
    [InlineData("shell:AppsFolder\\Microsoft.X_8wekyb3d8bbwe!App", Presence.Unknown)]
    [InlineData("https://example.com/x.exe", Presence.Unknown)]
    [InlineData("\"C:\\Program Files\\Gone\\gone.exe", Presence.Unknown)]
    [InlineData("", Presence.Unknown)]
    [InlineData("   ", Presence.Unknown)]
    [InlineData("msiexec.exe /x {11111111-1111-1111-1111-111111111111}", Presence.Unknown)]
    [InlineData("powershell.exe -EncodedCommand ZQBjAGgAbwA=", Presence.Unknown)]
    [InlineData("cmd.exe /c start something && del x", Presence.Unknown)]
    [InlineData(@"C:\Program Files\Gone\..\Good App\good.exe", Presence.Unknown)]
    public void Reads_command_lines(string command, Presence expected)
    {
        var target = new CommandTarget(Pc, Pc).Resolve(command);
        Assert.Equal(expected, target.Presence);
    }

    [Fact]
    public void No_text_ever_throws()
    {
        var target = new CommandTarget(Pc, Pc);
        string[] parts = ["\"", " ", "\\", "C:", "%", "ProgramFiles", "/c", "rundll32", "cmd", ",", ".exe", "gone", "java -jar", "\0", "é", "{", "E:\\", "..", "\\\\", "powershell -File"];
        var r = new Random(7);
        for (var i = 0; i < 50_000; i++) target.Resolve(string.Concat(Enumerable.Range(0, r.Next(0, 9)).Select(_ => parts[r.Next(parts.Length)])));
    }
}
