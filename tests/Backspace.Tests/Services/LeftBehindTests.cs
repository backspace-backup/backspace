using System;
using System.IO;
using System.Linq;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U463: what a Backspace ended by force (a crash, a power loss, a
/// restart) left goes the next time one starts, and nothing else does.</summary>
public sealed class LeftBehindTests
{
    /// <summary>Several GB of readable copies stayed for good: the sweep kept
    /// every folder a batch was still arriving in.</summary>
    [Fact]
    public void The_files_of_a_restore_check_that_was_ended_go_at_once_and_a_running_ones_stay()
    {
        string Run(string name)
        {
            var folder = Path.Combine(BackupVerifier.VerifyRoot, name + "-" + Guid.NewGuid().ToString("N"));
            var staging = Path.Combine(folder, RestoreStaging.Prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "letter.txt"), "private");
            File.WriteAllText(Path.Combine(folder, BackupVerifier.HeartbeatFileName), "a moment ago");
            return folder;
        }
        var (ended, running, starting) = (Run("ended"), Run("running"), Run("starting"));
        try
        {
            File.WriteAllText(Path.Combine(ended, ".owner.lock"), "");
            using (new FileStream(Path.Combine(running, ".owner.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                BackupVerifier.SweepStaleScratchDirs();
                Assert.False(Directory.Exists(ended));
                Assert.True(File.Exists(Path.Combine(Directory.EnumerateDirectories(running).Single(), "letter.txt")));
                // Made a moment ago, its lock comes right after.
                Assert.True(Directory.Exists(starting));
            }
        }
        finally { foreach (var folder in new[] { ended, running, starting }) if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void The_temporary_folder_of_a_restore_that_was_cut_short_goes_and_no_other()
    {
        using var workspace = new TempWorkspace("cut-short");
        var (notes, target) = (workspace.Sub("notes"), workspace.Sub("Documents"));
        string Folder(string name)
        {
            var folder = Path.Combine(target, name);
            Directory.CreateDirectory(Path.Combine(folder, "sub"));
            File.WriteAllText(Path.Combine(folder, "sub", "file.txt"), "x");
            return folder;
        }
        string Staging() => Folder(RestoreStaging.Prefix + Guid.NewGuid().ToString("N"));
        // A note as a crash leaves it: written, and nobody holds it.
        void Crashed(string path) => File.WriteAllText(Path.Combine(notes, Guid.NewGuid().ToString("N") + ".txt"), path);

        var (cut, going, unnoted) = (Staging(), Staging(), Staging());
        var (own, undo) = (Folder("Letters"), Folder(".backspace-undo-" + Guid.NewGuid().ToString("N")));
        var away = Path.Combine(workspace.Root, "unplugged", RestoreStaging.Prefix + Guid.NewGuid().ToString("N"));
        Crashed(cut); Crashed(own); Crashed(undo); Crashed(target); Crashed("Documents"); Crashed(""); Crashed(away);
        using (new RestoreStaging(going, notes))
        {
            RestoreStaging.RemoveLeftovers(notes);
            Assert.False(Directory.Exists(cut));
            foreach (var folder in new[] { going, unnoted, own, undo }) Assert.True(File.Exists(Path.Combine(folder, "sub", "file.txt")), folder);
            // Those left: the running restore's, and the one whose folder is away.
            Assert.Equal(2, Directory.GetFiles(notes).Length);
            Directory.Delete(going, true); // as the restore does at its end
        }
        Assert.Equal(away, File.ReadAllText(Assert.Single(Directory.GetFiles(notes))));

        // Its drive is back.
        Directory.CreateDirectory(away);
        RestoreStaging.RemoveLeftovers(notes);
        Assert.False(Directory.Exists(away));
        Assert.Empty(Directory.GetFiles(notes));

        // One a restore could not remove itself is tried again too.
        var stuck = Staging();
        new RestoreStaging(stuck, notes).Dispose();
        RestoreStaging.RemoveLeftovers(notes);
        Assert.False(Directory.Exists(stuck));
    }

    [Fact]
    public void Old_check_caches_and_half_read_listings_go_and_everything_else_stays()
    {
        using var workspace = new TempWorkspace("caches");
        var temp = workspace.Sub("temp");
        var old = DateTime.UtcNow.AddDays(-3);
        string Cache(string name, bool aged)
        {
            var folder = Path.Combine(temp, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "index"), "x");
            if (aged) Directory.SetLastWriteTimeUtc(folder, old);
            return folder;
        }
        var (left, running, other) = (Cache("restic-check-cache-123", true), Cache("restic-check-cache-456", false), Cache("restic-notes", true));
        LeftBehind.RemoveCheckCaches(temp);
        Assert.Equal((false, true, true), (Directory.Exists(left), Directory.Exists(running), Directory.Exists(other)));

        string Part(string name, bool aged, string kind = "data")
        {
            var folder = Path.Combine(workspace.Sub("restic"), new string('a', 64), kind, "ab");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, name);
            File.WriteAllText(file, "x");
            if (aged) File.SetLastWriteTimeUtc(file, old);
            return file;
        }
        var (half, now, pack) = (Part("tmp-81723", true), Part("tmp-9", false), Part("ab" + new string('0', 62), true));
        var index = Part("tmp-55", true, "index");
        LeftBehind.RemoveHalfRead(Path.Combine(workspace.Root, "restic"));
        Assert.False(File.Exists(index));
        Assert.Equal((false, true, true), (File.Exists(half), File.Exists(now), File.Exists(pack)));
    }
}
