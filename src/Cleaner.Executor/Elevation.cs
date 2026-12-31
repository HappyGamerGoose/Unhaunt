using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Cleaner.Executor;

/// <summary>
/// How the helper gets administrator rights. A program obeys what lies around it before its own first line runs: the user's
/// variables, one of which even names a library to load, and files beside it. Windows libraries are taken from the program's
/// own folder first, and .NET reads a settings file there that can name a library too. The app lies in a folder that every
/// program of the user can write to, so with administrator rights either would hand them the PC. So Windows' own command
/// processor starts first. It empties those variables, copies the helper alone into a folder only administrators can write
/// to, checks the copy and starts that.
/// </summary>
public static partial class Elevation
{
    /// <summary>Zero switches off debuggers, profilers and tracing in .NET.</summary>
    private const string Closed = "DOTNET_EnableDiagnostics";
    private const int LongestCommand = 8000; // cmd takes 8191

    private static readonly string[] Prefixes = ["DOTNET_", "COMPlus_", "CORECLR_", "COR_", "COREHOST_", "HOST_", "CLR_", "__COMPAT_LAYER"];

    /// <summary>Emptied every time, whether somebody set them or not.</summary>
    private static readonly string[] Always =
    [
        "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "CORECLR_PROFILER_PATH", "CORECLR_PROFILER_PATH_32", "CORECLR_PROFILER_PATH_64", "CORECLR_PROFILER_PATH_ARM64",
        "CORECLR_ENABLE_NOTIFICATION_PROFILERS", "CORECLR_NOTIFICATION_PROFILERS", "CORECLR_NOTIFICATION_PROFILERS_32", "CORECLR_NOTIFICATION_PROFILERS_64", "CORECLR_NOTIFICATION_PROFILERS_ARM64",
        "COR_ENABLE_PROFILING", "COR_PROFILER", "COR_PROFILER_PATH", "COR_PROFILER_PATH_32", "COR_PROFILER_PATH_64",
        "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_BUNDLE_EXTRACT_BASE_DIR", "DOTNET_GCName", "DOTNET_GCPath", "DOTNET_AltJit", "DOTNET_AltJitName",
        "DOTNET_JitStdOutFile", "DOTNET_JitPath", "DOTNET_DiagnosticPorts", "DOTNET_EnableEventPipe", "DOTNET_EventPipeOutputPath", "DOTNET_DbgEnableMiniDump", "DOTNET_DbgMiniDumpName", "DOTNET_StressLog", "DOTNET_StressLogFilename",
        "COMPlus_GCName", "COMPlus_GCPath", "COMPlus_AltJit", "COMPlus_AltJitName", "COMPlus_JitStdOutFile", "COMPlus_EnableEventPipe", "COMPlus_EventPipeOutputPath", "COMPlus_DbgEnableMiniDump", "COMPlus_DbgMiniDumpName",
        "COREHOST_TRACE", "COREHOST_TRACEFILE", "COREHOST_TRACE_VERBOSITY", "DOTNET_HOST_TRACE", "DOTNET_HOST_TRACEFILE", "CLR_ICU_LOCALE_OVERRIDE", "__COMPAT_LAYER",
    ];

    [GeneratedRegex(@"\A[A-Za-z0-9_]{1,200}\z")] private static partial Regex Plain();

    /// <summary>Whether .NET or Windows' loader would read a variable of this name. They only ever read plain names.</summary>
    public static bool Matters(string name) => Plain().IsMatch(name) && !name.Equals(Closed, StringComparison.OrdinalIgnoreCase) && Prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every name that could reach a program which Windows starts for this user.</summary>
    public static IReadOnlyList<string> Names()
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void From(RegistryKey root, string path, bool below = false)
        {
            using var key = root.OpenSubKey(path);
            if (key is null) return;
            all.UnionWith(key.GetValueNames());
            if (below) foreach (var sub in key.GetSubKeyNames()) From(root, path + "\\" + sub);
        }
        From(Registry.CurrentUser, "Environment");
        From(Registry.CurrentUser, "Volatile Environment", below: true); // one more for every session
        From(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
        all.UnionWith(Environment.GetEnvironmentVariables().Keys.Cast<string>());
        return [.. all.Where(Matters)];
    }

    /// <summary>Where the checked copy of the helper runs. Below Program Files only administrators can write.</summary>
    public static string SafePlace => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unhaunt helper");

    /// <summary>
    /// The program and its arguments, or null when they cannot be written down safely. The helper is copied into
    /// <paramref name="place"/>, started there only when the copy has this checksum, and removed when it has ended.
    /// </summary>
    public static (string File, string Arguments)? Command(string program, string sha256, string place, string line, IEnumerable<string> names)
    {
        if (!Writable(program) || !Writable(place) || sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit)) return null;
        var copy = Path.Combine(place, HelperFile.Name);
        var sum = copy + ".sum";
        string Tool(string name) => Path.Combine(Environment.SystemDirectory, name);
        // No pipe anywhere: cmd would start whatever the user's ComSpec names for it.
        var run = $"(if not exist \"{place}\\\" mkdir \"{place}\")&"
            + $"copy /b /y \"{program}\" \"{copy}\">nul&&\"{Tool("certutil.exe")}\" -hashfile \"{copy}\" SHA256>\"{sum}\""
            + $"&&\"{Tool("findstr.exe")}\" /i /x /c:\"{sha256}\" \"{sum}\">nul&&\"{copy}\" {line}"
            + $"&del /f /q \"{copy}\" \"{sum}\" 2>nul&rmdir \"{place}\" 2>nul";
        return Wrap(run, names);
    }

    /// <summary>The same start where the program already lies, for tests of what the variables may not do.</summary>
    public static (string File, string Arguments)? InPlace(string program, string line, IEnumerable<string> names) =>
        Writable(program) ? Wrap($"\"{program}\" {line}", names) : null;

    private static bool Writable(string path) => path.AsSpan().IndexOfAny('%', '"') < 0;

    /// <summary>What Windows would say about itself. The user's variables can say otherwise, and an administrator program must not listen.</summary>
    private static IEnumerable<(string Name, string Value)> Windows()
    {
        var system = Environment.SystemDirectory;
        var windows = Path.GetDirectoryName(system)!;
        yield return ("SystemRoot", windows);
        yield return ("windir", windows);
        yield return ("SystemDrive", Path.GetPathRoot(system)!.TrimEnd('\\'));
        yield return ("ProgramData", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        yield return ("ComSpec", Path.Combine(system, "cmd.exe"));
        // A library that is found nowhere else is looked for along the path.
        yield return ("Path", $@"{system};{windows};{system}\Wbem");
        yield return ("PSModulePath", system + @"\WindowsPowerShell\v1.0\Modules");
    }

    private static (string File, string Arguments)? Wrap(string run, IEnumerable<string> names)
    {
        // No AutoRun commands, no delayed expansion, and only the outermost quotes are taken off.
        var b = new StringBuilder("/d /e:on /v:off /s /c \"");
        foreach (var n in Always.Concat(names.Where(Matters)).Distinct(StringComparer.OrdinalIgnoreCase)) b.Append($"set \"{n}=\"&");
        foreach (var (name, value) in Windows()) { if (!Writable(value)) return null; b.Append($"set \"{name}={value}\"&"); }
        b.Append($"set \"{Closed}=0\"&{run}\"");
        return b.Length > LongestCommand ? null : (Path.Combine(Environment.SystemDirectory, "cmd.exe"), b.ToString());
    }
}
