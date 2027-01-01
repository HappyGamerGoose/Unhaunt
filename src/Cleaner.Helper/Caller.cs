using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Cleaner.Core;
using Cleaner.Executor;
using Cleaner.Windows;
using Microsoft.Win32.SafeHandles;

namespace Cleaner.Helper;

/// <summary>What Windows says about the program at the other end of the line. Nothing in here comes from the other side.</summary>
public sealed record CallerFacts
{
    /// <summary>Which process holds the other end of the line.</summary>
    public int? OtherEnd { get; init; }
    public string? AppPath { get; init; }
    /// <summary>The file at that path is the very file the process runs, not one put there afterwards.</summary>
    public bool RunsThatFile { get; init; }
    public DateTime? AppStarted { get; init; }
    public string? AppUser { get; init; }
    public string? AppSigner { get; init; }
    public required string MyPath { get; init; }
    /// <summary>Where only administrators can write, so nothing lies beside the helper that somebody planted.</summary>
    public string ProtectedFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public required DateTime Started { get; init; }
    public required string User { get; init; }
    public string? Signer { get; init; }
    public bool Elevated { get; init; }
    /// <summary>A variable that .NET obeys and that should have been emptied before the start.</summary>
    public string? Variable { get; init; }
}

public static partial class Caller
{
    public const string App = "Unhaunt.exe";

    /// <summary>Null when the helper may work for this caller. Every answer that is missing counts as a no.</summary>
    public static string? WhyNot(CallerFacts f)
    {
        if (!f.Elevated) return "The helper was started without administrator rights";
        if (!WinPath.IsInside(f.MyPath, f.ProtectedFolder)) return "The helper was started from a folder that other programs can write to";
        if (f.Variable is not null) return $"The setting {f.Variable} could change the helper, so it does not work";
        if (f.OtherEnd is null || f.AppPath is null || f.AppStarted is null) return "Nobody knows who started the helper";
        if (f.AppStarted > f.Started) return "The program that started the helper is gone, and another one has its place";
        if (!f.RunsThatFile || !Path.GetFileName(f.AppPath).Equals(App, StringComparison.OrdinalIgnoreCase)) return "The helper was not started by Unhaunt";
        // Only a signature that Windows trusts counts as one. If one of them has it, the other must too, and by the same maker.
        if (f.AppSigner != f.Signer) return "The program that started the helper is not signed by the same maker";
        // Another account has another Recycle Bin, another registry and other apps.
        return f.AppUser != f.User ? "The administrator account is not the account that scanned" : null;
    }

    public static CallerFacts Look(SafeFileHandle line)
    {
        using var me = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var path = Environment.ProcessPath!;
        var facts = new CallerFacts
        {
            MyPath = path, Started = me.StartTime.ToUniversalTime(), User = identity.User!.Value, Elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
            Signer = SignerOf(path), Variable = Environment.GetEnvironmentVariables().Keys.Cast<string>().FirstOrDefault(Elevation.Matters),
        };
        return GetNamedPipeServerProcessId(line, out var end) ? Describe(facts, end) : facts;
    }

    /// <summary>
    /// Asks something with the rights of the program at the other end, which has none of an administrator. When Windows does
    /// not hand them out, the answer is no.
    /// </summary>
    public static Func<string, bool> AsUser(SafeFileHandle line, Func<string, bool> ask)
    {
        const int duplicateImpersonateAndQuery = 0xE;
        if (!GetNamedPipeServerProcessId(line, out var id)) return _ => false;
        using var p = OpenProcess(0x400, false, id);
        if (p.IsInvalid || !OpenProcessToken(p, duplicateImpersonateAndQuery, out var rights)) return _ => false;
        return path => WindowsIdentity.RunImpersonated(rights, () => ask(path));
    }

    /// <summary>Adds what Windows knows about one process.</summary>
    public static CallerFacts Describe(CallerFacts facts, int id)
    {
        const int query = 0x400; // the comparison with its file needs more than the "limited" right
        using var p = OpenProcess(query, false, id);
        if (p.IsInvalid) return facts with { OtherEnd = id };
        var path = PathOf(p);
        return facts with
        {
            OtherEnd = id, AppPath = path, RunsThatFile = path is not null && Runs(p, path), AppSigner = path is null ? null : SignerOf(path), AppUser = UserOf(p),
            AppStarted = GetProcessTimes(p, out var started, out _, out _, out _) ? DateTime.FromFileTimeUtc(started) : null,
        };
    }

    private static string? SignerOf(string path) => RealPrograms.Signer(path, out var valid) is { } s && valid ? s : null;

    /// <summary>
    /// A program can be started from the app's place and then trade places with the real file. Windows can tell whether a
    /// file is the one a process was made from.
    /// </summary>
    private static bool Runs(SafeProcessHandle process, string path)
    {
        using var file = CreateFile(path, 0x100020, 1, 0, 3, 0, 0); // execute and synchronize
        if (file.IsInvalid) return false;
        var raw = file.DangerousGetHandle();
        return NtQueryInformationProcess(process, 44, ref raw, IntPtr.Size, out _) == 0;
    }

    private static unsafe string? PathOf(SafeProcessHandle process)
    {
        var length = 1024;
        var name = stackalloc char[length];
        return QueryFullProcessImageName(process, 0, name, ref length) ? new string(name, 0, length) : null;
    }

    private static string? UserOf(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, 8, out var token)) return null;
        using (token)
        {
            try { using var i = new WindowsIdentity(token.DangerousGetHandle()); return i.User?.Value; }
            catch (Exception x) when (x is ArgumentException or UnauthorizedAccessException) { return null; }
        }
    }

    [LibraryImport("ntdll.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int NtQueryInformationProcess(SafeProcessHandle process, int what, ref nint info, int size, out int needed);
    [LibraryImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafeFileHandle pipe, out int id);
    [LibraryImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeProcessHandle OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, int flags, char* name, ref int size);
    [LibraryImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long created, out long exit, out long kernel, out long user);
    [LibraryImport("advapi32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFile(string name, int access, int share, nint security, int how, int flags, nint template);
}
