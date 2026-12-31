using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Cleaner.Core;
using Cleaner.Windows;
using Microsoft.Win32.SafeHandles;

namespace Cleaner.Executor;

/// <summary>
/// The helper's program file as it lies beside the app, checked and held before Windows is asked. What runs with
/// administrator rights is a copy of it in a safe place, checked once more there (see <see cref="Elevation"/>).
/// </summary>
public sealed class HelperFile : IDisposable
{
    public const string Name = "Unhaunt.Helper.exe";

    /// <summary>The SHA-256 of the one helper that was built together with this app. tools/pack.sh writes it in.</summary>
    public static string? BuiltIn { get; } = typeof(HelperFile).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "HelperSha256")?.Value;

    private readonly List<SafeHandle> _held;
    public string Path { get; }
    private HelperFile(string path, List<SafeHandle> held) => (Path, _held) = (path, held);

    /// <summary>The held file, or why not. It must be, byte for byte, the helper this app was built with.</summary>
    public static (HelperFile? File, string? Why) Open(string appProgram, string? sha256)
    {
        const string missing = "The administrator helper is not part of this version";
        if (sha256 is not { Length: 64 }) return (null, missing);
        var folder = System.IO.Path.GetDirectoryName(appProgram)!;
        var path = System.IO.Path.Combine(folder, Name);
        var held = new List<SafeHandle>();
        (HelperFile?, string?) No(string why) { foreach (var h in held) h.Dispose(); return (null, why); }

        if (RealHands.Hold(folder) is not { } home) return No("Unhaunt’s own folder is not where it should be");
        held.Add(home);
        SafeFileHandle file;
        try { file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return No(missing); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return No("The administrator helper could not be checked, because a program has it open"); }
        held.Add(file);
        if (RealFiles.Stat(file, path) is not { IsFolder: false, IsLink: false } || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return No("The administrator helper was replaced by a link");
        return Hash(file).Equals(sha256, StringComparison.OrdinalIgnoreCase) ? (new HelperFile(path, held), null) : No("The administrator helper is not the one that came with Unhaunt, so it was not started. Install Unhaunt again");
    }

    public static string Hash(SafeFileHandle file)
    {
        using var sum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long at = 0;
        for (int n; (n = RandomAccess.Read(file, buffer, at)) > 0; at += n) sum.AppendData(buffer, 0, n);
        return Convert.ToHexString(sum.GetHashAndReset());
    }

    public void Dispose() { foreach (var h in _held) h.Dispose(); }
}

/// <summary>The app's side of the line to the administrator helper.</summary>
public sealed partial class HelperClient : IHelper
{
    private readonly NamedPipeServerStream _line;
    private readonly HelperFile? _file;
    private readonly SafeProcessHandle? _process;

    private HelperClient(NamedPipeServerStream line, HelperFile? file, SafeProcessHandle? process) => (_line, _file, _process) = (line, file, process);

    /// <summary>Checks the helper, starts it and waits until it answers. Windows asks the user in between.</summary>
    public static (HelperClient? Helper, string? Why) Start(string appProgram, string? sha256 = null, string? place = null)
    {
        (sha256, place) = (sha256 ?? HelperFile.BuiltIn, place ?? Elevation.SafePlace);
        var (file, why) = HelperFile.Open(appProgram, sha256);
        if (file is null) return (null, why);
        var name = "unhaunt-" + Guid.NewGuid().ToString("N");
        var line = NewLine(name);
        SafeProcessHandle? process = null;
        (HelperClient?, string?) No(string reason) { line.Dispose(); file.Dispose(); process?.Dispose(); return (null, reason); }
        try
        {
            if (Elevation.Command(file.Path, sha256!, place, name, Elevation.Names()) is not { } command) return No("The administrator helper cannot be started safely from the folder Unhaunt is in");
            using (var start = Process.Start(new ProcessStartInfo(command.File, command.Arguments) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory }))
                if (start is null) return No("The administrator helper did not start");
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            line.WaitForConnectionAsync(wait.Token).GetAwaiter().GetResult();
            // The program at the other end must be the copy that Windows' command processor checked.
            if (!GetNamedPipeClientProcessId(line.SafePipeHandle, out var id)) return No("Another program answered instead of the helper");
            process = OpenProcess(QueryLimited | Synchronize, false, id);
            if (process.IsInvalid) process = OpenProcess(QueryLimited, false, id);
            if (process.IsInvalid || !WinPath.Same(PathOf(process) ?? "", System.IO.Path.Combine(place, HelperFile.Name))) return No("Another program answered instead of the helper");
            var hello = Wire.Receive<HelperAnswer>(line, Wire.LongestAnswer, wait.Token).GetAwaiter().GetResult();
            return hello is { Ok: true } ? (new HelperClient(line, file, process), null) : No(hello?.Why ?? "The administrator helper went away");
        }
        catch (Win32Exception x) when (x.NativeErrorCode == 1223) { return No("You said no to Windows’ question"); }
        catch (Exception x) when (x is Win32Exception or IOException or InvalidDataException or OperationCanceledException) { return No("The administrator helper did not answer"); }
    }

    /// <summary>A line only this user can open, for one single caller. Nobody can have made one with this name before.</summary>
    internal static NamedPipeServerStream NewLine(string name) =>
        new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance, 1 << 16, 1 << 16);

    public HelperAnswer Ask(HelperAsk ask)
    {
        try
        {
            Wire.Send(_line, ask);
            return Wire.Receive<HelperAnswer>(_line, Wire.LongestAnswer, CancellationToken.None).GetAwaiter().GetResult() ?? HelperAnswer.No("The administrator helper went away");
        }
        catch (Exception x) when (x is IOException or InvalidDataException or ObjectDisposedException or InvalidOperationException) { return HelperAnswer.No("The administrator helper went away"); }
    }

    public void Dispose()
    {
        try { if (_line.IsConnected) Wire.Send(_line, new HelperAsk { Op = HelperOp.Bye }); } catch (Exception x) when (x is IOException or InvalidOperationException) { }
        _line.Dispose();
        // Its file stays held until it is really gone.
        if (_process is not null) _ = WaitForSingleObject(_process, 5000);
        _process?.Dispose();
        _file?.Dispose();
    }

    private static unsafe string? PathOf(SafeProcessHandle process)
    {
        var length = 1024;
        var name = stackalloc char[length];
        return QueryFullProcessImageName(process, 0, name, ref length) ? new string(name, 0, length) : null;
    }

    private const int QueryLimited = 0x1000, Synchronize = 0x100000;

    [LibraryImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int id);
    [LibraryImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeProcessHandle OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);
    [LibraryImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int WaitForSingleObject(SafeProcessHandle process, int milliseconds);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, int flags, char* name, ref int size);
}
