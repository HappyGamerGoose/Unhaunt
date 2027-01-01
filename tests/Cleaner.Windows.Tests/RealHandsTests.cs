using Microsoft.Win32;

namespace Cleaner.Windows.Tests;

/// <summary>The real hands on real files, the real Recycle Bin and the real registry, inside the test area only.</summary>
public class RealHandsTests
{
    private static HandResult One(IReadOnlyList<HandResult> r) => Assert.Single(r);

    private static readonly System.Security.Principal.SecurityIdentifier Me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
    private static string Text(AccessRights? r) => System.Text.Json.JsonSerializer.Serialize(r);

    /// <summary>In the bin the user has every right. What comes back must have the rights of its folder again, or other accounts lose it.</summary>
    [Fact]
    public void What_comes_back_has_the_rights_of_its_folder_again()
    {
        using var t = new TestArea();
        t.Write(@"shared\sub\b.txt");
        var file = t.Write(@"shared\a.txt");
        var folder = new DirectoryInfo(t.At("shared"));
        var rights = folder.GetAccessControl();
        rights.AddAccessRule(new(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null), System.Security.AccessControl.FileSystemRights.ReadAndExecute,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        folder.SetAccessControl(rights);
        foreach (var path in new[] { file, t.At(@"shared\sub") })
        {
            var before = Text(t.Hands.ReadRights(path));
            Assert.Contains(";WD)", before);
            var place = Assert.Single(t.Hands.Recycle([t.Seen(path)], default)).Place!;
            Assert.DoesNotContain(";WD)", Text(t.Hands.ReadRights(place)));
            Assert.True(t.Hands.MoveBack(place, path, path).Done);
            Assert.Equal(before, Text(t.Hands.ReadRights(path)));
        }
    }

    /// <summary>The helper's way: close it in the bin, look, move it, and give everything in it exactly the rights it had.</summary>
    [Fact]
    public void Rights_are_closed_in_the_bin_and_come_back_exactly()
    {
        using var t = new TestArea();
        var hands = new RealHands(TestArea.Guard, t.Files) { Closed = $"O:{Me}D:P(A;;FA;;;{Me})" };
        var own = t.Write(@"app\own.txt");
        t.Write(@"app\plain.txt"); t.Write(@"app\plain2.txt"); t.Write(@"app\sub\deep.txt"); t.Write(@"app\alone\x.txt");
        var world = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null);
        var f = new FileInfo(own); var fr = f.GetAccessControl();
        fr.AddAccessRule(new(world, System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
        f.SetAccessControl(fr);
        var d = new DirectoryInfo(t.At(@"app\alone")); var dr = d.GetAccessControl();
        dr.SetAccessRuleProtection(true, true);
        d.SetAccessControl(dr);
        var app = t.At("app");
        var before = hands.ReadRights(app)!;
        Assert.InRange(before.Others.Count, 3, 4); // the folder itself and what differs from the rest

        var place = Assert.Single(hands.Recycle([t.Seen(app)], default)).Place!;
        // A program still has a file in it open for writing: then nobody can say what will be in it a moment later.
        using (File.Open(Path.Combine(place, @"sub\deep.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) Assert.Equal("A program has it open", hands.CloseRights(place, app).Why);
        Assert.True(hands.CloseRights(place, app).Done);
        var closed = hands.ReadRights(place)!;
        Assert.Equal(hands.Closed, Assert.Single(closed.Kinds));
        Assert.Throws<ChangeRefusedException>(() => { hands.CloseRights(place, t.At("other")); });
        Assert.Throws<ChangeRefusedException>(() => { hands.SetRights(place, t.At(@"elsewhere\app"), before); });

        Assert.True(hands.MoveBack(place, app, app).Done);
        Assert.Equal(Text(closed), Text(hands.ReadRights(app))); // nobody gets in before the end
        Assert.True(hands.SetRights(app, app, before).Done);
        Assert.Equal(Text(before), Text(hands.ReadRights(app)));
    }

    [Fact]
    public void Rights_are_never_changed_through_a_link()
    {
        using var t = new TestArea();
        var victim = t.Write(@"victim\v.txt");
        t.Write(@"app\a.txt");
        TestArea.Junction(t.At(@"app\link"), t.At("victim"));
        var (app, before) = (t.At("app"), Text(t.Hands.ReadRights(t.At("victim"))));
        var hands = new RealHands(TestArea.Guard, t.Files) { Closed = $"O:{Me}D:P(A;;FA;;;{Me})" };
        var rights = hands.ReadRights(app)!;
        var place = Assert.Single(hands.Recycle([t.Seen(app)], default)).Place!;
        Assert.True(hands.CloseRights(place, app).Done);
        Assert.Equal(before, Text(hands.ReadRights(t.At("victim"))));
        Assert.True(hands.MoveBack(place, app, app).Done);
        Assert.True(hands.SetRights(app, app, rights).Done);
        Assert.Equal(before, Text(hands.ReadRights(t.At("victim"))));
        Assert.Equal("hello", File.ReadAllText(victim));
        // And a link in the place of the whole thing is refused.
        Assert.False(hands.SetRights(t.At(@"app\link"), t.At(@"app\link"), rights).Done);
    }

    /// <summary>The Start menu of all users is such a place: a user may delete there, but not add. Then only an administrator can undo it.</summary>
    [Fact]
    public void What_could_not_be_put_back_is_not_the_users_own()
    {
        using var t = new TestArea();
        var file = t.Write(@"shared\a.lnk");
        var folder = new DirectoryInfo(Path.GetDirectoryName(file)!);
        Assert.True(t.Files.MayRemove(file));
        var no = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!, System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        var rights = folder.GetAccessControl();
        rights.AddAccessRule(no);
        folder.SetAccessControl(rights);
        Assert.False(t.Files.MayRemove(file));
        Assert.True(t.Files.MayRemove(folder.FullName)); // the folder itself lies in a place where the user may add
        rights.RemoveAccessRule(no);
        folder.SetAccessControl(rights);
        Assert.True(t.Files.MayRemove(file));
        Assert.False(t.Files.MayRemove(file + ".gone"));
    }

    /// <summary>What a program leaves that ran as administrator once: the folder is the user's, a file in it is not.</summary>
    [Fact]
    public void One_file_for_administrators_makes_the_whole_folder_theirs()
    {
        using var t = new TestArea();
        t.Write(@"models\sub\readme.txt");
        var closed = t.Write(@"models\sub\model.bin");
        var folder = t.At("models");
        TestArea.Age(folder, 60);
        Assert.False(t.Files.OnlyAdmins(folder));
        // Open in a program is something else than closed by rights.
        using (File.Open(closed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(t.Files.OnlyAdmins(folder));
            Assert.Equal("A program has it open", Assert.Single(t.Hands.Recycle([t.Seen(folder)], default)).Why);
        }
        // Not even its owner may read or remove it now, as if somebody else were the owner.
        var rights = new System.Security.AccessControl.FileSecurity();
        rights.SetSecurityDescriptorSddlForm("D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x80;;;OW)", System.Security.AccessControl.AccessControlSections.Access);
        new FileInfo(closed).SetAccessControl(rights);
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(closed));

        Assert.True(t.Files.OnlyAdmins(closed));
        Assert.True(t.Files.OnlyAdmins(folder));
        Assert.True(t.Files.MayRemove(folder)); // which is why the folder alone says nothing
        // Windows does refuse it, so this is what the user saw.
        Assert.Equal("Windows did not allow it", Assert.Single(t.Hands.Recycle([t.Seen(folder)], default)).Why);
        Assert.True(File.Exists(closed));
        Assert.False(t.Files.OnlyAdmins(t.At("gone")));
        File.Delete(closed); // the folder's own rights are enough for that
    }

    [Fact]
    public void All_names_of_a_file_are_found()
    {
        using var t = new TestArea();
        var a = t.Write(@"app\1.0\core.dll");
        Assert.Empty(t.Files.OtherNames(a));
        foreach (var other in new[] { @"app\copy.dll", @"elsewhere\with a space.dll" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(t.At(other))!);
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c mklink /H \"{t.At(other)}\" \"{a}\"") { CreateNoWindow = true, UseShellExecute = false })!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }
        Assert.Equal([t.At(@"app\copy.dll"), t.At(@"elsewhere\with a space.dll")], t.Files.OtherNames(a).Order(StringComparer.OrdinalIgnoreCase));
        Assert.True((t.Seen(a).Flags & FileFlags.HardLinked) != 0);
        Assert.Empty(t.Files.OtherNames(t.At("gone.dll")));
    }

    [Fact]
    public void A_file_goes_to_the_bin_and_comes_back_the_same()
    {
        using var t = new TestArea();
        var path = t.Write("a.txt", "precious");
        var seen = t.Seen(path);
        var seal = Seal.Of(t.Files, path);
        var r = One(t.Hands.Recycle([seen], default));
        Assert.True(r.Done, r.Why);
        Assert.False(File.Exists(path));
        Assert.StartsWith(RecycleBin.Folder(path), r.Place, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(seen.FileId, t.Files.Stat(r.Place!)!.FileId);
        Assert.Equal(seal, Seal.Of(t.Files, r.Place!));
        Assert.Equal(r.Place, t.Hands.FindInBin(path, DateTime.UtcNow.AddMinutes(-5)), ignoreCase: true);

        var info = RecycleBin.InfoFile(r.Place!)!;
        Assert.True(File.Exists(info));
        Assert.True(t.Hands.MoveBack(r.Place!, path, path).Done);
        Assert.Equal("precious", File.ReadAllText(path));
        Assert.Equal(seen, t.Seen(path));
        Assert.False(File.Exists(info) || File.Exists(r.Place));
    }

    [Fact]
    public void A_folder_comes_back_with_everything_in_it()
    {
        using var t = new TestArea();
        for (var i = 0; i < 30; i++) t.Write($@"App\sub{i % 3}\f{i}.dat", new string('x', i * 100));
        var folder = t.At("App");
        var seal = Seal.Of(t.Files, folder);
        var r = One(t.Hands.Recycle([t.Seen(folder)], default));
        Assert.True(r.Done, r.Why);
        Assert.False(Directory.Exists(folder));
        Assert.True(t.Hands.MoveBack(r.Place!, folder, folder).Done);
        Assert.Equal(seal, Seal.Of(t.Files, folder));
    }

    [Fact]
    public void Many_files_get_one_answer_each()
    {
        using var t = new TestArea();
        var seen = Enumerable.Range(0, 60).Select(i => t.Seen(t.Write($@"logs\{i}.log", $"log {i}"))).ToList();
        File.AppendAllText(seen[7].Path, "changed");
        using var busy = new FileStream(seen[9].Path, FileMode.Open, FileAccess.Read, FileShare.None);
        var r = t.Hands.Recycle(seen, default);
        for (var i = 0; i < 60; i++)
        {
            Assert.Equal(i is 7 or 9 ? HandState.Skipped : HandState.Done, r[i].State);
            Assert.Equal(i is 7 or 9, File.Exists(seen[i].Path));
            if (r[i].Done) Assert.True(t.Hands.Purge(r[i].Place!, seen[i].Path).Done);
        }
    }

    /// <summary>Two parts at once, names Windows treats in its own way, and a name that is there twice in different folders.</summary>
    [Fact]
    public void A_long_list_from_many_folders_goes_and_comes_back_whole()
    {
        using var t = new TestArea();
        string[] names = ["plain.log", "two words.log", "ünïcode – ok.log", "50% & more; [x].log", "desktop.ini", "shortcut.lnk", "no extension", ".hidden", "a.b.c.log"];
        var seen = Enumerable.Range(0, 90).Select(i => t.Seen(t.Write($@"logs {i % 10}\{names[i / 10]}", $"log {i}"))).ToList();
        var r = t.Hands.Recycle(seen, default);
        Assert.All(r, x => Assert.Equal(HandState.Done, x.State));
        Assert.Equal(90, r.Select(x => x.Place).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        for (var i = 0; i < 90; i++)
        {
            Assert.Equal(seen[i].FileId, t.Files.Stat(r[i].Place!)!.FileId);
            Assert.True(t.Hands.MoveBack(r[i].Place!, seen[i].Path, seen[i].Path).Done);
            Assert.Equal($"log {i}", File.ReadAllText(seen[i].Path));
        }
    }

    [Fact]
    public void Windows_does_not_take_the_folder_that_belongs_to_a_web_page()
    {
        using var t = new TestArea();
        var page = t.Write("page.htm");
        var picture = t.Write(@"page_files\picture.png");
        var r = One(t.Hands.Recycle([t.Seen(page)], default));
        Assert.True(r.Done);
        Assert.True(File.Exists(picture));
        Assert.True(t.Hands.Purge(r.Place!, page).Done);
        Assert.False(File.Exists(r.Place));
    }

    [Fact]
    public void A_folder_swapped_for_a_link_cancels_the_deletion()
    {
        using var t = new TestArea();
        var victim = t.Write(@"victim\a.txt", "the user's own");
        var bait = t.Write(@"bait\a.txt", "junk");
        var seen = t.Seen(bait);
        // The attacker's swap: move the folder away and put a link to the victim in its place.
        Directory.Move(t.At("bait"), t.At("bait-old"));
        TestArea.Junction(t.At("bait"), t.At("victim"));
        Assert.False(One(t.Hands.Recycle([seen], default)).Done);
        Assert.False(One(t.Hands.Delete([seen], default)).Done);
        Assert.False(t.Hands.Rename(seen, t.At(@"bait\b.txt")).Done);
        Assert.Equal("the user's own", File.ReadAllText(victim));
        // Even with details that fit the victim, the path leads through a link.
        var forged = t.Seen(victim) with { Path = bait };
        Assert.False(One(t.Hands.Recycle([forged], default)).Done);
        Assert.False(One(t.Hands.Delete([forged], default)).Done);
        Assert.True(File.Exists(victim));
    }

    [Fact]
    public void Swapping_during_the_run_fails_or_changes_nothing()
    {
        using var t = new TestArea();
        var victim = t.Write(@"victim\a.txt", "the user's own");
        var tries = 0;
        void Swap(string _)
        {
            tries++;
            Assert.NotNull(Record.Exception(() => Directory.Move(t.At("bait"), t.At("bait-old")))); // the folder is held
        }
        foreach (var how in new[] { "recycle", "rename" })
        {
            var bait = t.Write(@"bait\a.txt", "junk");
            var hands = new RealHands(TestArea.Guard, t.Files) { BetweenCheckAndChange = Swap };
            var r = how == "recycle" ? One(hands.Recycle([t.Seen(bait)], default)) : hands.Rename(t.Seen(bait), t.At(@"bait\b.txt"));
            Assert.True(r.Done, r.Why);
            if (how == "recycle") Assert.True(hands.Purge(r.Place!, bait).Done);
        }
        Assert.Equal(2, tries);

        // A delete holds the very file. The name can be swapped, but only the checked file goes.
        var junk = t.Write(@"loose\j.txt", "junk");
        var other = t.Write("other.txt", "the user's own");
        var del = new RealHands(TestArea.Guard, t.Files) { BetweenCheckAndChange = _ => Assert.NotNull(Record.Exception(() => File.Move(other, junk, true))) };
        Assert.True(One(del.Delete([t.Seen(junk)], default)).Done);
        Assert.Equal("the user's own", File.ReadAllText(other));
        Assert.True(File.Exists(victim));
    }

    [Fact]
    public void A_file_swapped_in_the_last_instant_goes_straight_back()
    {
        using var t = new TestArea();
        var junk = t.Write("j.txt", "junk");
        var swapped = false;
        var hands = new RealHands(TestArea.Guard, t.Files)
        {
            BetweenCheckAndChange = p =>
            {
                if (swapped || !p.EndsWith("j.txt", StringComparison.Ordinal)) return;
                swapped = true;
                File.Move(junk, t.At("aside.txt"));
                File.WriteAllText(junk, "the user's own");
            },
        };
        var r = One(hands.Recycle([t.Seen(junk)], default));
        Assert.True(swapped);
        Assert.Equal(HandState.Skipped, r.State);
        Assert.Equal("the user's own", File.ReadAllText(junk));
    }

    /// <summary>Windows once said yes to a folder of 550 MB and left it where it was. The app then said that it was gone for good.</summary>
    [Fact]
    public void A_yes_without_a_place_in_the_bin_is_looked_up_on_the_disk()
    {
        using var t = new TestArea();
        t.Write(@"still here\a.txt");
        var stays = t.Seen(t.At("still here"));
        var r = t.Hands.WithoutPlace(stays);
        Assert.Equal((HandState.Skipped, "Windows left it where it is. A program may be using it"), (r.State, r.Why));

        var path = t.Write("gone.txt");
        var seen = t.Seen(path);
        var place = One(t.Hands.Recycle([seen], default)).Place!;
        Assert.Equal(HandResult.Ok(place), t.Hands.WithoutPlace(seen));
        t.Write("gone.txt", "something new at its place");
        Assert.Equal(HandResult.Ok(place), t.Hands.WithoutPlace(seen));
        Assert.True(t.Hands.Purge(place, path).Done);
        Assert.Equal("Windows removed it without the Recycle Bin", t.Hands.WithoutPlace(seen).Why);
    }

    [Fact]
    public void One_item_that_does_not_fit_does_not_keep_the_others_from_going()
    {
        var asked = new List<string>();
        Dictionary<string, HandResult> Shell(IReadOnlyList<string> paths)
        {
            asked.Add(string.Concat(paths));
            var d = new Dictionary<string, HandResult>();
            foreach (var p in paths)
            {
                d[p] = p is "b" or "d" ? HandResult.Skip("too big") : HandResult.Ok("bin " + p);
                if (p is "b" or "d") break;
            }
            return d;
        }
        var all = RealHands.UntilAnswered(["a", "b", "c", "d", "e"], Shell, default);
        Assert.Equal(["abcde", "cde", "e"], asked);
        Assert.Equal(["a", "c", "e"], all.Where(x => x.Value.Done).Select(x => x.Key).Order());

        // No answer at all, or a stop: it is not tried for ever.
        asked.Clear();
        Assert.Empty(RealHands.UntilAnswered(["a", "b"], p => { asked.Add(""); return []; }, default));
        RealHands.UntilAnswered(["a", "b", "c"], Shell, new CancellationToken(true));
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public void Deleting_takes_only_what_was_seen()
    {
        using var t = new TestArea();
        var gone = t.Write("gone.tmp");
        var readOnly = t.Write("readonly.tmp");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var changed = t.Write("changed.tmp");
        var busy = t.Write("busy.tmp");
        var target = t.Write(@"docs\letter.txt");
        TestArea.Junction(t.At("link"), t.At("docs"));
        var seen = new[] { gone, readOnly, changed, busy, t.At("link"), t.At("docs") }.Select(t.Seen).ToList();
        File.AppendAllText(changed, "new");
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var r = t.Hands.Delete(seen, default);
            Assert.Equal([true, true, false, false, false, false], r.Select(x => x.Done));
        }
        Assert.False(File.Exists(gone) || File.Exists(readOnly));
        Assert.True(File.Exists(changed) && File.Exists(busy) && File.Exists(target));
    }

    [Fact]
    public void Undo_never_overwrites()
    {
        using var t = new TestArea();
        var path = t.Write("report.txt", "old");
        var r = One(t.Hands.Recycle([t.Seen(path)], default));
        File.WriteAllText(path, "new");
        Assert.False(t.Hands.MoveBack(r.Place!, path, path).Done);
        Assert.Equal("new", File.ReadAllText(path));
        var beside = Cleaning.Names(path).Skip(1).First();
        Assert.EndsWith("report (restored).txt", beside);
        Assert.True(t.Hands.MoveBack(r.Place!, path, beside).Done);
        Assert.Equal("old", File.ReadAllText(beside));
    }

    [Fact]
    public void Undo_makes_the_old_folder_again_but_not_through_a_link()
    {
        using var t = new TestArea();
        var path = t.Write(@"deep\er\a.txt", "x");
        var r = One(t.Hands.Recycle([t.Seen(path)], default));
        Directory.Delete(t.At("deep"), true);
        Directory.CreateDirectory(t.At("elsewhere"));
        TestArea.Junction(t.At("deep"), t.At("elsewhere"));
        Assert.False(t.Hands.MoveBack(r.Place!, path, path).Done);
        Assert.Empty(Directory.GetFileSystemEntries(t.At("elsewhere")));
        Directory.Delete(t.At("deep"));
        Assert.True(t.Hands.MoveBack(r.Place!, path, path).Done);
        Assert.Equal("x", File.ReadAllText(path));
    }

    [Fact]
    public void Names_Windows_cannot_open_are_repaired()
    {
        using var t = new TestArea();
        var bad = t.At("bad. ");
        File.WriteAllText(@"\\?\" + bad, "hi");
        var seen = t.Files.List(t.Folder)!.Single();
        Assert.True(t.Hands.Rename(seen, t.At("bad")).Done);
        Assert.Equal("hi", File.ReadAllText(t.At("bad")));
        var other = t.Write("taken.txt", "mine");
        Assert.False(t.Hands.Rename(t.Seen(t.At("bad")), other).Done);
        Assert.Equal("mine", File.ReadAllText(other));
    }

    [Fact]
    public void Nothing_outside_the_test_area_can_be_touched()
    {
        using var t = new TestArea();
        // A made-up file outside the test folder. It never exists, because tests write inside the test folder only.
        var outside = Path.Combine(TestArea.Pc.Folders.Temp, $"unhaunt-guard-{Guid.NewGuid():N}.txt");
        var e = new FileEntry(outside, false, 10, DateTime.UtcNow, DateTime.UtcNow);
        Assert.Throws<ChangeRefusedException>(() => t.Hands.Recycle([e], default));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.Delete([e], default));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.Rename(e, outside + "x"));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.MoveBack(outside, t.At("a"), t.At("a")));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.MoveBack(outside, outside, outside));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.Purge(outside, t.At("a")));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.Repoint(e, @"C:\x.exe"));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.PutBack(outside, [], []));
        var none = new ValueBackup("UnhauntGuard", 1, [0, 0]);
        const string key = @"HKCU\Software\UnhauntGuardCheck";
        Assert.Throws<ChangeRefusedException>(() => t.Hands.DeleteKey(new KeyBackup(key, null, [], [])));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.RestoreKey(new KeyBackup(key, null, [none], [])));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.DeleteValue(key, none));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.ChangeValue(key, null, none));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.DeleteTask(@"\UnhauntGuardCheck", ""));
        Assert.Throws<ChangeRefusedException>(() => t.Hands.RestoreTask(@"\UnhauntGuardCheck", ""));
        Assert.False(File.Exists(outside));
        Assert.Equal(Presence.Missing, TestArea.Pc.World.Registry.Exists(key));
    }

    // ---- Registry -----------------------------------------------------------------------------------------------

    private static void Fill(TestArea t)
    {
        using var k = t.Registry("App");
        k.SetValue("", "default text");
        k.SetValue("text", "C:\\a \"b\"\\");
        k.SetValue("expand", "%TEMP%\\x", RegistryValueKind.ExpandString);
        k.SetValue("many", new[] { "one", "two" }, RegistryValueKind.MultiString);
        k.SetValue("number", 42);
        k.SetValue("big", 1L << 40, RegistryValueKind.QWord);
        k.SetValue("bytes", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
        k.SetValue("empty", Array.Empty<byte>(), RegistryValueKind.Binary);
        k.SetValue("odd", new byte[] { 9 }, RegistryValueKind.None);
        using var s = t.Registry(@"App\Sub\Deeper");
        s.SetValue("x", "y");
        // A permission of its own on one key, to see it come back.
        using var p = Registry.CurrentUser.OpenSubKey(RegPath.SubPath(t.Key) + @"\App\Sub", RegistryKeyPermissionCheck.ReadWriteSubTree, System.Security.AccessControl.RegistryRights.FullControl)!;
        var security = p.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(new System.Security.Principal.SecurityIdentifier("S-1-5-32-545"), System.Security.AccessControl.RegistryRights.SetValue, System.Security.AccessControl.AccessControlType.Deny));
        p.SetAccessControl(security);
    }

    [Fact]
    public void A_key_is_backed_up_removed_and_restored_bit_for_bit()
    {
        using var t = new TestArea();
        Fill(t);
        var key = t.Key + @"\App";
        var backup = t.Hands.ReadKey(key)!;
        Assert.Equal(9, backup.Values.Count);
        var file = Backups.Save(t.At("backups"), "one", new UndoInfo { Key = backup });
        var read = Backups.Load(t.At("backups"), file)!.Key!;
        Assert.True(backup.Same(read));

        // The deny rule stops this user from writing into Sub, but not from removing it.
        Assert.True(t.Hands.DeleteKey(read) is { Done: true });
        Assert.Equal(Presence.Missing, TestArea.Pc.World.Registry.Exists(key));
        Assert.True(t.Hands.RestoreKey(read).Done);
        var again = t.Hands.ReadKey(key)!;
        Assert.True(backup.Same(again), System.Text.Json.JsonSerializer.Serialize(new { backup, again }));
    }

    [Fact]
    public void A_key_that_changed_or_got_something_new_stays()
    {
        using var t = new TestArea();
        using (var k = t.Registry(@"App\Sub")) k.SetValue("x", 1);
        var key = t.Key + @"\App";
        var backup = t.Hands.ReadKey(key)!;
        using (var k = t.Registry(@"App\Sub")) k.SetValue("x", 2);
        Assert.Equal(HandState.Skipped, t.Hands.DeleteKey(backup).State);

        backup = t.Hands.ReadKey(key)!;
        var hands = new RealHands(TestArea.Guard, t.Files) { BetweenCheckAndChange = _ => { using var k = t.Registry(@"App\New"); k.SetValue("mine", "yes"); } };
        Assert.False(hands.DeleteKey(backup).Done);
        Assert.Equal("yes", Registry.GetValue(@"HKEY_CURRENT_USER\" + RegPath.SubPath(key) + @"\New", "mine", null));
        Assert.True(hands.RestoreKey(backup).Done);
        Assert.True(backup.IsIn(hands.ReadKey(key)));
    }

    [Fact]
    public void Restoring_a_key_keeps_newer_values()
    {
        using var t = new TestArea();
        using (var k = t.Registry("App")) { k.SetValue("a", "old"); k.SetValue("b", "old"); }
        var backup = t.Hands.ReadKey(t.Key + @"\App")!;
        Assert.True(t.Hands.DeleteKey(backup).Done);
        using (var k = t.Registry("App")) k.SetValue("a", "new");
        var r = t.Hands.RestoreKey(backup);
        Assert.True(r.Done);
        Assert.Contains("1 newer", r.Why);
        using var now = t.Registry("App");
        Assert.Equal("new", now.GetValue("a"));
        Assert.Equal("old", now.GetValue("b"));
    }

    [Fact]
    public void Values_change_only_when_they_are_what_was_expected()
    {
        using var t = new TestArea();
        using (var k = t.Registry("Env")) k.SetValue("Path", @"%A%;C:\gone;C:\b", RegistryValueKind.ExpandString);
        var key = t.Key + @"\Env";
        var old = t.Hands.ReadKey(key)!.Values.Single();
        var shorter = ValueBackup.From(RegValue.FromText("Path", @"%A%;C:\b", RegValue.ExpandSz));
        Assert.True(t.Hands.ChangeValue(key, old, shorter).Done);
        Assert.False(t.Hands.ChangeValue(key, old, old with { Type = 1 }).Done);
        Assert.False(t.Hands.DeleteValue(key, old).Done);
        Assert.True(t.Hands.DeleteValue(key, shorter).Done);
        Assert.True(t.Hands.ChangeValue(key, null, old).Done);
        using var now = t.Registry("Env");
        Assert.Equal(@"%A%;C:\gone;C:\b", now.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        Assert.Equal(RegistryValueKind.ExpandString, now.GetValueKind("Path"));
    }

    [Fact]
    public void The_reg_copy_is_what_regedit_reads()
    {
        using var t = new TestArea();
        Fill(t);
        var text = Backups.RegText(new UndoInfo { Key = t.Hands.ReadKey(t.Key + @"\App")! });
        Assert.StartsWith("Windows Registry Editor Version 5.00\r\n", text);
        Assert.Contains($"[HKEY_CURRENT_USER\\{RegPath.SubPath(t.Key)}\\App\\Sub\\Deeper]", text);
        Assert.Contains("@=\"default text\"", text);
        Assert.Contains("\"text\"=\"C:\\\\a \\\"b\\\"\\\\\"", text);
        Assert.Contains("\"number\"=dword:0000002a", text);
        Assert.Contains("\"bytes\"=hex:01,02,03", text);
        Assert.Contains("\"expand\"=hex(2):25,00,54,00", text);
        Assert.Contains("\"many\"=hex(7):6f,00", text);
    }

    [Fact]
    public void A_shortcut_is_repaired_and_put_back()
    {
        using var t = new TestArea();
        var app = t.Write(@"New place\app.exe", "not really a program");
        var lnk = t.At("App.lnk");
        Lnk(lnk, t.At(@"Old place\app.exe"));
        Assert.Equal(t.At(@"Old place\app.exe"), ShortcutFile.Target(lnk), ignoreCase: true);
        var old = File.ReadAllBytes(lnk);
        Assert.True(t.Hands.Repoint(t.Seen(lnk), app).Done);
        Assert.Equal(app, ShortcutFile.Target(lnk), ignoreCase: true);
        var changed = File.ReadAllBytes(lnk);
        Assert.False(t.Hands.PutBack(lnk, old, old).Done);
        Assert.True(t.Hands.PutBack(lnk, changed, old).Done);
        Assert.Equal(old, File.ReadAllBytes(lnk));
    }

    internal static void Lnk(string path, string target)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        var s = shell.CreateShortcut(path);
        s.TargetPath = target;
        s.Save();
    }
}
