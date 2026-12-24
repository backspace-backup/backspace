using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U442 (GitHub issue #2, 24 December 2026): "Backspace can't write
/// there" for folders the person can write to. What is asked is what a restore
/// uses, in the folder each item goes to.</summary>
public sealed class RestoreAccessTests
{
    [Fact]
    public void A_folder_that_gives_Modify_is_open()
    {
        PlatformTest.WindowsOnly("Windows' folder rights");
        using var ws = new TempWorkspace("u442-modify");
        var folder = FolderWithRights.Modifiable(Path.Combine(ws.Root, "restoretest"));
        // The reporter's folder: no right to delete whatever is in it, which was asked for.
        Assert.False(RestoreAccess.Allows(folder, 0x40 /* FILE_DELETE_CHILD */));
        Assert.Null(RestoreAccess.Closed(folder));
        Assert.Null(RestoreAccess.Closed(Path.Combine(folder, "not", "yet", "there")));
        File.WriteAllText(Path.Combine(folder, "there.txt"), "old");
        Assert.Null(RestoreAccess.Closed(folder, ["there.txt", "new.txt", "Letters/one.txt"], folder: false));
        // Held by another program: waited for later, not a refusal.
        using (new FileStream(Path.Combine(folder, "there.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(RestoreAccess.Closed(folder, ["there.txt"]));

        var closed = FolderWithRights.ReadOnly(Path.Combine(ws.Root, "look only"));
        Assert.Equal(closed, RestoreAccess.Closed(closed));
        Assert.Equal(closed, RestoreAccess.Closed(Path.Combine(closed, "new")));
        Assert.Equal(closed, RestoreAccess.Closed(closed, ["a.txt"]));
    }

    [Fact]
    public void On_a_drive_like_C_each_item_s_own_folder_counts()
    {
        PlatformTest.WindowsOnly("Windows' folder rights");
        using var ws = new TempWorkspace("u442-drive");
        var drive = FolderWithRights.LikeSystemDrive(Path.Combine(ws.Root, "drive"));
        var me = FolderWithRights.Own(Path.Combine(drive, "me"));
        var system = FolderWithRights.ReadOnly(Path.Combine(drive, "system"));
        File.WriteAllText(Path.Combine(me, "notes.txt"), "now");

        // Everything, or a file at its top: no file may be added there.
        Assert.Equal(drive, RestoreAccess.Closed(drive));
        Assert.Equal(drive, RestoreAccess.Closed(drive, ["boot.ini"], folder: false));
        // A file or folder of the person's, and a folder that was deleted.
        Assert.Null(RestoreAccess.Closed(drive, ["me/notes.txt"], folder: false));
        Assert.Null(RestoreAccess.Closed(drive, ["me"], folder: true));
        Assert.Null(RestoreAccess.Closed(drive, ["Data"], folder: true));
        Assert.Null(RestoreAccess.Closed(drive, ["me/notes.txt", "Data/a.txt"]));
        // A new folder of its own, named by hand.
        Assert.Null(RestoreAccess.Closed(Path.Combine(drive, "restoretest")));
        // Beside those, what is closed is named.
        Assert.Equal(system, RestoreAccess.Closed(drive, ["me/notes.txt", "system/driver.sys"]));

        // Where the temporary copies go: with the files, only when the top is closed.
        Assert.Equal(me, RestoreAccess.WorkingFolder(drive, ["me/notes.txt"]));
        Assert.Equal(me, RestoreAccess.WorkingFolder(drive, ["me"]));
        Assert.Equal(me, RestoreAccess.WorkingFolder(drive, ["me/Letters/one.txt", "me/notes.txt"]));
        Assert.Equal(drive, RestoreAccess.WorkingFolder(drive, ["me/notes.txt", "Data/a.txt"]));
        Assert.Equal(drive, RestoreAccess.WorkingFolder(drive, [""]));
        Assert.Equal(me, RestoreAccess.WorkingFolder(me, ["Letters/one.txt"]));
    }

    [Fact]
    public void A_file_that_may_not_be_replaced_is_known_before_starting()
    {
        PlatformTest.WindowsOnly("Windows' folder rights");
        using var ws = new TempWorkspace("u442-file");
        var shared = FolderWithRights.Shared(Path.Combine(ws.Root, "shared"));
        using var theirs = FolderWithRights.SomeoneElsesFile(Path.Combine(shared, "fixed.txt"), "stays");
        Assert.Null(RestoreAccess.Closed(shared));
        Assert.Null(RestoreAccess.Closed(shared, ["new.txt"], folder: false));
        Assert.Equal(shared, RestoreAccess.Closed(shared, ["fixed.txt"], folder: false));
        Assert.Null(RestoreAccess.Closed(shared, ["fixed.txt"], folder: false, replaces: false));
    }

    [Fact]
    public void On_macOS_and_Linux_a_folder_the_account_may_not_change_is_known_before_starting()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") Assert.Skip("Unix folder modes, as an ordinary account");
        using var ws = new TempWorkspace("u442-unix");
        var closed = Path.Combine(ws.Root, "look only");
        Directory.CreateDirectory(closed, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Assert.Equal(closed, RestoreAccess.Closed(closed));
        Assert.Equal(closed, RestoreAccess.Closed(Path.Combine(closed, "new", "folder")));
        Assert.Null(RestoreAccess.Closed(ws.Sub("mine")));
        Assert.Equal(closed, RestoreAccess.Closed(ws.Root, ["mine/a.txt", "look only/b.txt"]));
    }

    [Fact]
    public async Task Files_are_restored_and_replaced_where_the_account_has_Modify()
    {
        PlatformTest.WindowsOnly("Windows' folder rights");
        await using var rig = new ResticRig("u442-restore", source =>
        {
            Directory.CreateDirectory(Path.Combine(source, "Letters"));
            File.WriteAllText(Path.Combine(source, "notes.txt"), "backed up");
            File.WriteAllText(Path.Combine(source, "Letters", "one.txt"), "letter one");
        });
        await rig.BackUpAsync();
        var target = FolderWithRights.Modifiable(Path.Combine(rig.Workspace.Root, "restoretest"));
        File.WriteAllText(Path.Combine(target, "notes.txt"), "older, to be replaced");

        // As the window restores to another folder, and to the original place.
        foreach (var folderPermissions in new[] { true, false })
        {
            var result = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, [""], target, null,
                TestContext.Current.CancellationToken, folderPermissions: folderPermissions);
            Assert.True(result.Status == RestoreTerminalStatus.Success, result.ErrorMessage);
            Assert.Equal("backed up", File.ReadAllText(Path.Combine(target, "notes.txt")));
            Assert.Equal("letter one", File.ReadAllText(Path.Combine(target, "Letters", "one.txt")));
            Assert.Equal(new[] { "Letters", "notes.txt" }, Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName).Order());
        }
    }

    [Fact]
    public async Task A_file_goes_back_to_its_place_on_a_drive_like_C_with_its_folder_s_permissions()
    {
        PlatformTest.WindowsOnly("Windows' folder rights");
        await using var rig = new ResticRig("u442-in-place", source =>
        {
            Directory.CreateDirectory(Path.Combine(source, "me", "Letters"));
            File.WriteAllText(Path.Combine(source, "me", "notes.txt"), "backed up");
            File.WriteAllText(Path.Combine(source, "me", "Letters", "one.txt"), "letter one");
            File.WriteAllText(Path.Combine(source, "top.txt"), "at the top");
        });
        await rig.BackUpAsync();
        var drive = FolderWithRights.LikeSystemDrive(Path.Combine(rig.Workspace.Root, "drive"));
        var me = FolderWithRights.Own(Path.Combine(drive, "me"));
        File.WriteAllText(Path.Combine(me, "notes.txt"), "changed since");
        string? staging = null;
        Task<RestoreOpResult> Restore(string item) => rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, [item], drive, null,
            TestContext.Current.CancellationToken, onStaging: s => staging = s ?? staging, folderPermissions: true);

        foreach (var item in new[] { "me/notes.txt", "me/Letters", "me" })
        {
            var result = await Restore(item);
            Assert.True(result.Status == RestoreTerminalStatus.Success, item + ": " + result.ErrorMessage);
            Assert.StartsWith(Path.Combine(me, item == "me/Letters" && Directory.Exists(Path.Combine(me, "Letters")) ? "" : ".backspace-restore-"), staging);
        }
        Assert.Equal("backed up", File.ReadAllText(Path.Combine(me, "notes.txt")));
        Assert.Equal("letter one", File.ReadAllText(Path.Combine(me, "Letters", "one.txt")));
        // The person's own folder's permissions, not those everyone has under C:\.
        Assert.Equal(Rights(File.Create(Path.Combine(me, "made here.txt"))), Rights(File.OpenRead(Path.Combine(me, "notes.txt"))));
        Assert.Equal(new[] { "Letters", "made here.txt", "notes.txt" }, Directory.EnumerateFileSystemEntries(me).Select(Path.GetFileName).Order());

        // A file at the top can't go back: said, with nothing left behind,
        // instead of waiting without end for a program to let go of it.
        var refused = await Restore("top.txt");
        Assert.Equal(RestoreTerminalStatus.Error, refused.Status);
        Assert.Equal($"Windows doesn't let your account add files to {drive}. Restore to another folder.", refused.ErrorMessage);
        Assert.Equal(new[] { "me" }, Directory.EnumerateFileSystemEntries(drive).Select(Path.GetFileName));

        // One that may not be replaced: the original stays as it was.
        var shared = FolderWithRights.Shared(Path.Combine(rig.Workspace.Root, "shared"));
        using var theirs = FolderWithRights.SomeoneElsesFile(Path.Combine(shared, "top.txt"), "stays");
        refused = await rig.Engine.RestoreFilesAsync(rig.Backup, rig.Source, rig.Destination, "default", 1, ["top.txt"], shared, null,
            TestContext.Current.CancellationToken, folderPermissions: true);
        Assert.Equal(RestoreTerminalStatus.Error, refused.Status);
        Assert.StartsWith($"Windows doesn't let your account move or replace {Path.Combine(shared, "top.txt")}.", refused.ErrorMessage);
        theirs.Position = 0;
        Assert.Equal("stays", new StreamReader(theirs, leaveOpen: true).ReadToEnd());
        Assert.Equal(new[] { "top.txt" }, Directory.EnumerateFileSystemEntries(shared).Select(Path.GetFileName));
    }

    private static string Rights(FileStream file)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using (file) return file.GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
    }
}
