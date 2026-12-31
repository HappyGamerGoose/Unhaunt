using System.Security.Cryptography;
using System.Text;
using Cleaner.Core;
using Cleaner.Executor;
using Cleaner.Helper;
using Microsoft.Win32;

namespace Cleaner.AdminTest;

/// <summary>One of each thing that only an administrator can remove. All of them name programs that never existed.</summary>
public sealed class Dummies(string marker, IHands hands, IAdminHands admin)
{
    private const string Local = @"SOFTWARE\Microsoft\Windows\CurrentVersion\", Services = @"SYSTEM\CurrentControlSet\Services\", Rules = Services + @"SharedAccess\Parameters\FirewallPolicy\FirewallRules";
    private string Gone(string file) => $@"C:\Program Files\{marker}\{file}";
    public string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), marker);
    /// <summary>In the user's own folder, but with a file in it that only administrators may touch.</summary>
    public string Closed => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "." + marker);
    public string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), marker + ".lnk");
    private string Task => $@"\{marker} update";

    /// <summary>Creates them. Needs administrator rights.</summary>
    public void Make(Action<string> log)
    {
        void Try(string what, Action make) { try { make(); log("made " + what); } catch (Exception x) { log($"NOT MADE {what}: {x.GetType().Name} {x.Message}"); } }
        void Fill(string folder)
        {
            foreach (var (name, size) in new[] { (@"data\a.dat", 70_000), (@"data\b.dat", 5_000), ("readme.txt", 300) })
            {
                var p = Path.Combine(folder, name);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, RandomNumberGenerator.GetBytes(size));
                Old(p);
            }
            Directory.SetLastWriteTimeUtc(Path.Combine(folder, "data"), Then); Directory.SetCreationTimeUtc(Path.Combine(folder, "data"), Then);
            Directory.SetLastWriteTimeUtc(folder, Then); Directory.SetCreationTimeUtc(folder, Then);
        }
        Try("folder", () => Fill(Folder));
        Try("closed folder", () => Fill(Closed));
        // One file belongs to Windows itself, and one may be changed by everybody. Both must be so again after an undo.
        Try("special rights", () =>
        {
            foreach (var words in new[] { $"\"{Path.Combine(Folder, @"data\b.dat")}\" /setowner *S-1-5-18", $"\"{Path.Combine(Folder, "readme.txt")}\" /grant *S-1-5-32-545:M",
                $"\"{Path.Combine(Closed, @"data\a.dat")}\" /inheritance:r /grant *S-1-5-18:F *S-1-5-32-544:F" })
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"), words) { UseShellExecute = false, CreateNoWindow = true })!;
                p.WaitForExit();
                if (p.ExitCode != 0) throw new IOException($"icacls {p.ExitCode}");
            }
        });
        Try("uninstall entry", () =>
        {
            using var k = Registry.LocalMachine.CreateSubKey(Local + @"Uninstall\" + marker);
            k.SetValue("DisplayName", marker); k.SetValue("Publisher", marker + " Works"); k.SetValue("InstallLocation", Path.GetDirectoryName(Gone("x"))!); k.SetValue("UninstallString", $"\"{Gone("uninstall.exe")}\"");
        });
        Try("App Paths entry", () => { using var k = Registry.LocalMachine.CreateSubKey(Local + $@"App Paths\{marker}.exe"); k.SetValue(null, Gone("app.exe")); k.SetValue("Path", Path.GetDirectoryName(Gone("x"))!); });
        Try("startup entry", () => { using var k = Registry.LocalMachine.OpenSubKey(Local + "Run", true)!; k.SetValue(marker, $"\"{Gone("app.exe")}\" --quiet"); });
        Try("service", () =>
        {
            ValueBackup Text(string n, string t) => ValueBackup.From(RegValue.FromText(n, t)); ValueBackup Number(string n, int v) => ValueBackup.From(RegValue.FromNumber(n, v));
            Check(admin.RestoreService(marker, new KeyBackup(@"HKLM\" + Services + marker, null, [Text("DisplayName", marker + " service"), Text("ImagePath", $"\"{Gone("service.exe")}\""), Text("ObjectName", "LocalSystem"),
                Text("Description", "A dummy for a test. It goes again within minutes."), Number("Type", 16), Number("Start", 4), Number("ErrorControl", 0)], [])));
        });
        Try("firewall rule", () => Check(admin.RestoreFirewallRule(new FirewallBackup("new", new Dictionary<string, string?> { ["Name"] = marker + " rule", ["Description"] = "A dummy for a test", ["ApplicationName"] = Gone("app.exe"), ["LocalPorts"] = "50999" },
            new Dictionary<string, int> { ["Protocol"] = 6, ["Direction"] = 1, ["Enabled"] = 1, ["Profiles"] = 2, ["EdgeTraversal"] = 0, ["Action"] = 0 }))));
        Try("scheduled task", () => Check(hands.RestoreTask(Task, $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>A dummy for a test</Description></RegistrationInfo>
              <Principals><Principal id="Author"><UserId>{System.Security.Principal.WindowsIdentity.GetCurrent().User}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings><Enabled>true</Enabled></Settings>
              <Actions Context="Author"><Exec><Command>{Gone("update.exe")}</Command><Arguments>--check</Arguments></Exec></Actions>
            </Task>
            """)));
        Try("shortcut", () =>
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            var link = shell.CreateShortcut(Shortcut);
            link.TargetPath = Gone("app.exe");
            link.Save();
            Old(Shortcut);
        });
    }

    private static readonly DateTime Then = DateTime.UtcNow.AddDays(-400);
    private static void Old(string p) { File.SetLastWriteTimeUtc(p, Then); File.SetCreationTimeUtc(p, Then); }
    private static void Check(HandResult r) { if (!r.Done) throw new IOException(r.Why); }

    /// <summary>Whatever is left of them goes. Every place is spelled out and holds the marker.</summary>
    public void Remove(Action<string> log)
    {
        void Try(string what, Action remove) { try { remove(); } catch (Exception x) { log($"NOT REMOVED {what}: {x.GetType().Name} {x.Message}"); } }
        Try("firewall rule", () => { foreach (var id in RuleIds()) if (admin.ReadFirewallRule(id) is { } r) Check(admin.DeleteFirewallRule(r)); });
        Try("scheduled task", () => { if (hands.ReadTask(Task) is { } xml) Check(hands.DeleteTask(Task, xml)); });
        Try("service", () => { if (hands.ReadKey(@"HKLM\" + Services + marker) is { } k) Check(admin.DeleteService(marker, k)); });
        Try("startup entry", () => { using var k = Registry.LocalMachine.OpenSubKey(Local + "Run", true)!; k.DeleteValue(marker, false); });
        Try("App Paths entry", () => Registry.LocalMachine.DeleteSubKeyTree(Local + $@"App Paths\{marker}.exe", false));
        Try("uninstall entry", () => Registry.LocalMachine.DeleteSubKeyTree(Local + @"Uninstall\" + marker, false));
        Try("shortcut", () => File.Delete(Shortcut));
        foreach (var f in new[] { Folder, Closed }) Try("folder", () => { if (Directory.Exists(f)) Directory.Delete(f, true); });
    }

    private List<string> RuleIds()
    {
        using var k = Registry.LocalMachine.OpenSubKey(Rules)!;
        return [.. k.GetValueNames().Where(n => (k.GetValue(n) as string)?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true)];
    }

    /// <summary>Everything about them that must be the same after an undo.</summary>
    public Dictionary<string, string> Photo()
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var top in new[] { Folder, Closed }.Where(Directory.Exists))
            foreach (var p in Directory.EnumerateFileSystemEntries(top, "*", SearchOption.AllDirectories).Append(top))
            {
                string Look() => Directory.Exists(p) ? $"folder {Rights(new DirectoryInfo(p))}" : $"{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))[..16]} {File.GetLastWriteTimeUtc(p):s} {Rights(new FileInfo(p))}";
                // The one that is closed to this user must be closed again afterwards. The helper has compared what is in it.
                try { all["disk " + p] = Look(); } catch (UnauthorizedAccessException) { all["disk " + p] = $"closed, {new FileInfo(p).Length} bytes, {File.GetLastWriteTimeUtc(p):s}"; }
            }
        if (File.Exists(Shortcut)) all["disk " + Shortcut] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Shortcut)))[..16] + " " + Rights(new FileInfo(Shortcut));
        void Key(RegistryKey? k, string name) { if (k is null) return; foreach (var v in k.GetValueNames()) all[$"registry {name}|{v}"] = $"{k.GetValueKind(v)} {k.GetValue(v, null, RegistryValueOptions.DoNotExpandEnvironmentNames)}"; all["registry " + name] = "key"; }
        foreach (var name in new[] { Local + @"Uninstall\" + marker, Local + $@"App Paths\{marker}.exe", Services + marker }) { using var k = Registry.LocalMachine.OpenSubKey(name); Key(k, name); }
        using (var run = Registry.LocalMachine.OpenSubKey(Local + "Run")) if (run?.GetValue(marker) is { } v) all["startup"] = v.ToString()!;
        if (hands.ReadTask(Task) is { } xml) all["task"] = xml;
        using (var rules = Registry.LocalMachine.OpenSubKey(Rules)!) foreach (var id in RuleIds()) all["firewall"] = rules.GetValue(id)!.ToString()!; // Windows may give it a new number
        return all;
    }

    private static string Rights(FileInfo f) => f.GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Owner | System.Security.AccessControl.AccessControlSections.Access);
    private static string Rights(DirectoryInfo f) => f.GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Owner | System.Security.AccessControl.AccessControlSections.Access);

    public static string Difference(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        var t = new StringBuilder();
        foreach (var (k, v) in a) if (!b.TryGetValue(k, out var w)) t.AppendLine($"  missing: {k}"); else if (v != w) t.AppendLine($"  changed: {k}\n    was {v}\n    is  {w}");
        foreach (var k in b.Keys) if (!a.ContainsKey(k)) t.AppendLine($"  new: {k}");
        return t.ToString();
    }
}
