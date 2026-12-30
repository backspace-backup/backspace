using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class VerifierCoverageRegressionTests
{
    [Fact]
    public async Task FullVerification_CoversAllSources_ZeroLength_AndMoreThanTenFiles()
    {
        using var workspace = new TempWorkspace("verify-all-sources");
        var first = workspace.Sub("first");
        var second = workspace.Sub("second");
        for (var i = 0; i < 14; i++) File.WriteAllText(Path.Combine(first, $"file-{i}.txt"), $"original-{i}");
        File.WriteAllText(Path.Combine(second, "empty.txt"), "");
        File.WriteAllText(Path.Combine(second, "second.txt"), "second source content");
        var destination = new Destination { Name = "Verification fixture", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("storage"), Encrypted = false };
        var backup = new Backup { Name = "All sources " + Guid.NewGuid().ToString("N"), SourcePaths = { first, second }, UseVss = false, VssDisabledAcknowledged = true,
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(config => { config.Backups.Clear(); config.Destinations.Clear(); config.Backups.Add(backup); config.Destinations.Add(destination); });
        foreach (var source in backup.SourcePaths)
            await ServiceLocator.Engine.BackupPruneCheckAsync(backup, source, destination, "default", default);
        var outcome = await ServiceLocator.Verifier.VerifyAsync(backup, default);
        Assert.True(outcome.OverallPass, outcome.Summary);
        Assert.Equal(16, outcome.FilesPicked);
        Assert.All(outcome.Files, file => Assert.Equal(FileVerifyStatus.OK, file.Status));
        Assert.Contains(outcome.Files, file => file.SourcePath == second && file.Path == "empty.txt" && file.ExpectedBytes == 0);

        // Negative control: corrupt only the second source's stored bytes.
        var stored = Directory.GetFiles(destination.PathOrSubpath, "second.txt", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(stored);
        var storedStamp = File.GetLastWriteTimeUtc(stored);
        bytes[0] ^= 0x7f;
        File.WriteAllBytes(stored, bytes);
        // The fake engine derives snapshot metadata from this file. Preserve
        // it so this negative control changes stored bytes, not the snapshot date.
        File.SetLastWriteTimeUtc(stored, storedStamp);
        var corrupt = await ServiceLocator.Verifier.VerifyAsync(backup, default);
        Assert.False(corrupt.OverallPass);
        Assert.Contains(corrupt.Files, file => file.SourcePath == second && file.Status == FileVerifyStatus.BytesMismatch);
    }

    [Fact]
    public void CompletenessScan_FindsMissingUnchangedFile_ButHonorsExclusionsAndNewFiles()
    {
        using var workspace = new TempWorkspace("verify-missing");
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "omitted.txt"), "should have been included");
        File.WriteAllText(Path.Combine(source, "excluded.tmp"), "explicitly excluded");
        File.WriteAllText(Path.Combine(source, "new.txt"), "created later");
        var captured = DateTime.UtcNow.AddMinutes(1);
        File.SetLastWriteTimeUtc(Path.Combine(source, "new.txt"), captured.AddMinutes(1));
        var backup = new Backup { FiltersText = "*.tmp" };
        var missing = BackupVerifier.FindMissingSnapshotFiles(backup, source, Array.Empty<RevisionFile>(), captured, CancellationToken.None);
        var item = Assert.Single(missing);
        Assert.Equal("omitted.txt", item.Path);
        Assert.Equal(FileVerifyStatus.RestoreFailed, item.Status);
    }

    /// <summary>U463: on a Mac, a file only in iCloud is no link. The backup
    /// leaves it out on purpose, and the check called it missing; comparing
    /// one downloaded it.</summary>
    [Fact]
    public void A_file_only_in_a_Macs_cloud_is_neither_missing_nor_downloaded_to_compare()
    {
        using var workspace = new TempWorkspace("verify-dataless");
        var source = workspace.Sub("source");
        foreach (var name in new[] { "in-icloud.txt", "omitted.txt" }) File.WriteAllText(Path.Combine(source, name), "text");
        try
        {
            Backspace.Services.Platform.Unix.MacDataless.FlagsForTests = path => path.EndsWith("in-icloud.txt", StringComparison.Ordinal) ? 0x40000000u : 0u;
            var captured = DateTime.UtcNow.AddMinutes(1);
            Assert.Equal("omitted.txt", Assert.Single(BackupVerifier.FindMissingSnapshotFiles(new Backup(), source, [], captured, CancellationToken.None)).Path);
            // Kept in the backup on purpose: missing after all.
            Assert.Equal(2, BackupVerifier.FindMissingSnapshotFiles(new Backup { ExcludeCloudFiles = false }, source, [], captured, CancellationToken.None).Count);

            var restored = workspace.Sub("restored");
            FileVerifyResult Compared(string name)
            {
                File.Copy(Path.Combine(source, name), Path.Combine(restored, name));
                return BackupVerifier.VerifyOneFile(new(name, 4, File.GetLastWriteTimeUtc(Path.Combine(source, name))), source, restored, new(), compareOriginals: true);
            }
            var cloud = Compared("in-icloud.txt");
            Assert.Equal((FileVerifyStatus.OkNoCompare, true), (cloud.Status, cloud.NotCompared));
            Assert.Contains("only in the cloud", cloud.Detail);
            Assert.Equal(FileVerifyStatus.OK, Compared("omitted.txt").Status);
        }
        finally { Backspace.Services.Platform.Unix.MacDataless.FlagsForTests = null; }
    }

    /// <summary>A file moved, or a folder renamed, after the backup keeps its
    /// own dates: only the folder it went into shows the change. The owner's
    /// server (16 December 2026) reported eleven PDFs moved into a new folder,
    /// and the previous Backspace.exe an update moved aside, as left out of
    /// the backup. A file the snapshot lacks in a folder unchanged since is
    /// still reported, with today's date and size, not as in the backup.</summary>
    [Fact]
    public void CompletenessScan_LeavesOutWhatWasMovedInAfterTheBackup_ButFindsAnOmission()
    {
        using var workspace = new TempWorkspace("verify-moved");
        var source = workspace.Sub("source");
        var captured = DateTime.UtcNow.AddMinutes(-10);
        var old = captured.AddDays(-5);
        void Old(string path, bool folder = false)
        {
            if (folder) { Directory.SetLastWriteTimeUtc(path, old); Directory.SetCreationTimeUtc(path, old); }
            else { File.SetLastWriteTimeUtc(path, old); File.SetCreationTimeUtc(path, old); }
        }
        // In the snapshot, unchanged since: kept.txt is in it, omitted.txt is not.
        var docs = Directory.CreateDirectory(Path.Combine(source, "Docs")).FullName;
        File.WriteAllText(Path.Combine(docs, "kept.txt"), "kept");
        File.WriteAllText(Path.Combine(docs, "omitted.txt"), "left out");
        Old(Path.Combine(docs, "kept.txt")); Old(Path.Combine(docs, "omitted.txt"));
        // Moved into Docs/Views after the backup: the file and its folder are
        // old, Views (in the snapshot) changed when it arrived.
        var views = Directory.CreateDirectory(Path.Combine(docs, "Views")).FullName;
        File.WriteAllText(Path.Combine(views, "seen.pdf"), "in the snapshot");
        var moved = Directory.CreateDirectory(Path.Combine(views, "Dec 11")).FullName;
        File.WriteAllText(Path.Combine(moved, "Dashboard.pdf"), "moved in later");
        Old(Path.Combine(views, "seen.pdf")); Old(Path.Combine(moved, "Dashboard.pdf")); Old(moved, folder: true);
        Old(docs, folder: true); // Views is in the snapshot: Docs unchanged since
        // An update moving the running program aside: a new folder, an old file.
        var previous = Directory.CreateDirectory(Path.Combine(source, "updates", "previous")).FullName;
        File.WriteAllText(Path.Combine(previous, "Backspace.exe"), "program");
        Old(Path.Combine(previous, "Backspace.exe"));
        Old(Path.Combine(source, "updates"), folder: true);
        var snapshot = new[]
        {
            new RevisionFile("Docs/kept.txt", 4, old),
            new RevisionFile("Docs/Views/seen.pdf", 15, old),
        };
        var missing = BackupVerifier.FindMissingSnapshotFiles(new Backup(), source, snapshot, captured, CancellationToken.None);
        var item = Assert.Single(missing);
        Assert.Equal("Docs/omitted.txt", item.Path);
        Assert.True(item.NotInBackup);
        Assert.Equal(8, item.CurrentBytes);
        Assert.StartsWith("    In the backup: not there · Today's original: ", BackupVerifier.DescribeFile(item)[1]);
    }
}
