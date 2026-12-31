using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

// Runs a program, and everything it starts, on a Windows desktop of its own that is never shown.
// No window, focus change or notification of a test can reach the screen of whoever is using this PC.
// Usage: Stage <seconds at most> <program> [arguments]

if (args.Length < 2 || !int.TryParse(args[0], out var seconds)) { Console.Error.WriteLine("Stage <seconds at most> <program> [arguments]"); return 2; }

const string name = "UnhauntTests";
const uint all = 0x01FF, killWithUs = 0x2000, suspended = 0x4, unicode = 0x400;
var desktop = CreateDesktopW(name, 0, 0, 0, all, 0);
if (desktop == 0) throw new Win32Exception();

// Everything started here ends with this program, also when it is stopped from outside.
var job = CreateJobObjectW(0, null);
var limits = new JobLimits { Flags = killWithUs };
if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>())) throw new Win32Exception();

var line = new StringBuilder(string.Join(' ', args.Skip(1).Select(a => a.Length > 0 && !a.Any(c => c is ' ' or '\t' or '"' or ';') ? a : "\"" + a.Replace("\"", "\\\"") + (a.EndsWith('\\') ? "\\" : "") + "\"")));
var start = new Startup { Size = Marshal.SizeOf<Startup>(), Desktop = name, Flags = 0x100, In = GetStdHandle(-10), Out = GetStdHandle(-11), Error = GetStdHandle(-12) };
if (!CreateProcessW(null, line, 0, 0, true, suspended | unicode, 0, null, ref start, out var p)) throw new Win32Exception();
if (!AssignProcessToJobObject(job, p.Process)) throw new Win32Exception();
ResumeThread(p.Thread);
if (WaitForSingleObject(p.Process, (uint)seconds * 1000) != 0) { Console.Error.WriteLine($"Stopped after {seconds} seconds."); TerminateJobObject(job, 1); return 1; }
GetExitCodeProcess(p.Process, out var code);
if (code != 0) Console.Error.WriteLine($"It ended with 0x{code:X8}.");
return code == 0 ? 0 : 1; // a shell shows large codes wrongly

[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateJobObjectW(nint security, string? name);
[DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(nint job, int kind, ref JobLimits limits, int size);
[DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(nint job, nint process);
[DllImport("kernel32.dll")] static extern bool TerminateJobObject(nint job, uint code);
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcessW(string? program, StringBuilder line, nint a, nint b, bool inherit, uint flags, nint environment, string? folder, ref Startup start, out Started started);
[DllImport("kernel32.dll")] static extern uint ResumeThread(nint thread);
[DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint handle, uint milliseconds);
[DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process, out uint code);
[DllImport("kernel32.dll")] static extern nint GetStdHandle(int which);

[StructLayout(LayoutKind.Sequential)]
struct JobLimits
{
    public long ProcessTime, JobTime; public uint Flags; public nuint MinSet, MaxSet; public uint Processes; public nuint Affinity; public uint Priority, Scheduling;
    public ulong R1, R2, R3, R4, R5, R6; public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
}
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
struct Startup
{
    public int Size; public string? Reserved; public string? Desktop; public string? Title; public int X, Y, W, H, CharsX, CharsY, Fill, Flags; public short Show, Reserved2; public nint Reserved3, In, Out, Error;
}
[StructLayout(LayoutKind.Sequential)]
struct Started { public nint Process, Thread; public int ProcessId, ThreadId; }
