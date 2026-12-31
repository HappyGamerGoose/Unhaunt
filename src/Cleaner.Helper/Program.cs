using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Cleaner.Core;
using Cleaner.Engine;
using Cleaner.Executor;
using Cleaner.Windows;

namespace Cleaner.Helper;

/// <summary>
/// Exists only while a deep clean runs. The app starts it, Windows asks the user, and it leaves when the app is done,
/// closes, or says nothing for five minutes. Exit code 3 means that it refused to work.
/// </summary>
public static partial class Program
{
    [GeneratedRegex(@"\Aunhaunt-[0-9a-f]{32}\z")] private static partial Regex LineName();
    [LibraryImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(int where);

    public static async Task<int> Main(string[] arguments)
    {
        SetDefaultDllDirectories(0x800); // libraries from the Windows folder only
        if (arguments is not [var name] || !LineName().IsMatch(name)) return 3;
        using var line = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try { await line.ConnectAsync(5000); }
        catch (Exception x) when (x is TimeoutException or IOException or UnauthorizedAccessException) { return 3; }

        var end = new Microsoft.Win32.SafeHandles.SafeFileHandle(line.SafePipeHandle.DangerousGetHandle(), false);
        var caller = Caller.Look(end);
        if (Caller.WhyNot(caller) is { } no)
        {
            try { Wire.Send(line, HelperAnswer.No(no)); line.WaitForPipeDrain(); } catch (IOException) { }
            return 3;
        }

        // Everything below is worked out again from Windows itself, not from what the app says.
        // The helper runs as a copy somewhere else, so where Unhaunt lies comes from Windows' word about the caller.
        var app = Path.GetDirectoryName(caller.AppPath!)!;
        var root = Path.GetDirectoryName(app)!;
        var system = new RealSystem(root);
        var world = system.World;
        var data = Path.Combine(root, "data");
        var guard = ChangeGuard.IsInstalled(app) ? ChangeGuard.Real(system.Folders.Temp) : ChangeGuard.Preview(system.Folders.Temp);
        var hands = new RealHands(guard, (RealFiles)world.Files);
        var server = new HelperServer(world, () => new ScanContext(world, SignedPack.BuiltIn()), guard, hands, new RealAdminHands(guard, hands),
            new Vault(Path.Combine(data, "backups"), WindowsIdentity.GetCurrent().User!), closedToUser: Caller.AsUser(end, world.Files.OnlyAdmins));
        Wire.Send(line, new HelperAnswer { Ok = true });
        await server.Serve(line, TimeSpan.FromMinutes(5), default);
        return 0;
    }
}
