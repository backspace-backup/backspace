using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U355 with the real engine: a backup to a folder leaves the encrypted
/// settings copy beside the backup storage, restic keeps working with it
/// there (a second backup, then a restore), and the copy opens with the
/// backups' own password (not the saved-passwords one), the saved passwords
/// riding along sealed with theirs. The same copy also goes through the bundled
/// rclone, as for Google Drive, Dropbox, OneDrive and S3: written, found by
/// the search (never inside a storage's own folders) and read back.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E75_SettingsCopyWithTheBackups : BackupE2EBase
{
    public E75_SettingsCopyWithTheBackups(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E75-settings-copy-with-the-backups";

    [AvaloniaFact] public async Task Run_E75() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var vaultPath = ServiceLocator.Secrets.FilePath;
        var suiteVault = File.ReadAllBytes(vaultPath);
        try
        {
            ServiceLocator.Secrets.ChangePassword("correct horse battery");
            var source = ctx.MakeSource("documents", targetBytes: 200_000);
            var storage = ctx.MakeLocalDestination("storage");
            var storagePassword = $"e75-{Guid.NewGuid():N}";
            var dest = new Destination
            {
                Name = "Local storage", Kind = DestinationKind.LocalFolder, PathOrSubpath = storage, Encrypted = true,
                StoragePasswordRef = ServiceLocator.Secrets.PutNew("e75", storagePassword),
            };
            var backup = new Backup
            {
                Name = "Documents (E75)", UseVss = false, VssDisabledAcknowledged = true,
                PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(), Threads = 2,
                SourcePaths = { source },
                Targets = { new BackupTarget { DestinationId = dest.Id, StorageName = "default" } },
            };
            ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });
            SettingsRecoveryCopyWriter.ForgetForTests();

            var first = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id), CancellationToken.None);
            Assert.True(first.Status is BackupRunStatus.Success or BackupRunStatus.Warning, first.Summary);
            var copyPath = Path.Combine(storage, SettingsRecoveryCopy.FileNameFor(SettingsRecoveryCopy.SettingsId()));
            Assert.True(File.Exists(copyPath), "No settings copy beside the storage after the backup.");
            Assert.True(File.Exists(Path.Combine(storage, "config")));
            Assert.True(SettingsRecoveryCopy.Peek(File.ReadAllBytes(copyPath)).NeedsBackupsPassword);
            var opened = SettingsRecoveryCopy.Open(File.ReadAllBytes(copyPath), storagePassword);
            Assert.NotNull(opened);
            Assert.Contains("Documents (E75)", opened!.Contents.ConfigJson);
            Assert.Null(SettingsRecoveryCopy.Open(File.ReadAllBytes(copyPath), "correct horse battery"));
            Assert.Null(SettingsRecoveryCopy.Open(File.ReadAllBytes(copyPath), "wrong"));
            Assert.True(SettingsRecovery.OpensSavedPasswords(opened, "correct horse battery"));
            var copyAfterFirst = File.ReadAllBytes(copyPath);
            var settingsAfterFirst = File.ReadAllBytes(AppPaths.ConfigFile);

            // Restic doesn't mind the file at its root: another backup, then a restore.
            File.WriteAllText(Path.Combine(source, "added after the copy.txt"), "new");
            var second = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id), CancellationToken.None);
            Assert.True(second.Status is BackupRunStatus.Success or BackupRunStatus.Warning, second.Summary);
            // U424: the run's result went beside the settings, which did not
            // change, so the copy was not uploaded again. Remembered on disk:
            // on Windows each backup runs in a new worker.
            Assert.Equal(settingsAfterFirst, File.ReadAllBytes(AppPaths.ConfigFile));
            Assert.Equal(copyAfterFirst, File.ReadAllBytes(copyPath));
            Assert.NotNull(SettingsRecoveryCopyWriter.WrittenTo(dest.Id));
            var restored = ctx.MakeRestoreTarget("restored");
            var outcome = await RestoreEverythingAsync(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id), source, dest, "default", restored, CancellationToken.None);
            Assert.Equal(0, outcome.FailedCount);
            AssertBytesEqual(source, restored, ctx);
            // A setting changed: written. Unchanged: not. Changed there since
            // (here, the first copy put back): written again.
            ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).KeepPolicy = "0:30");
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Written, await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, CancellationToken.None));
            Assert.Contains("0:30", SettingsRecoveryCopy.Open(File.ReadAllBytes(copyPath), storagePassword)!.Contents.ConfigJson);
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Unchanged, await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, CancellationToken.None));
            File.WriteAllBytes(copyPath, copyAfterFirst);
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Written, await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, CancellationToken.None));
            Assert.Contains("0:30", SettingsRecoveryCopy.Open(File.ReadAllBytes(copyPath), storagePassword)!.Contents.ConfigJson);
            ctx.Report.RecordNote("Folder", $"Two real backups and a full restore with {Path.GetFileName(copyPath)} beside the storage's config; the copy opened with the backups' password, not with the saved-passwords one or a wrong one; the saved passwords inside opened with theirs.");

            // Through rclone, as for cloud storage: a local remote stands in for it.
            var cloud = Directory.CreateDirectory(Path.Combine(ctx.RootDir, "cloud")).FullName;
            var conf = Path.Combine(ctx.RootDir, "rclone.conf");
            File.WriteAllText(conf, "[fixture]\ntype = local\n");
            var place = new SettingsRecoveryPlace("cloud", RcloneTarget: "fixture:" + cloud.Replace('\\', '/') + "/backspace-5e1f2a3b",
                Environment: new System.Collections.Generic.Dictionary<string, string> { ["RCLONE_CONFIG"] = conf });
            var bytes = File.ReadAllBytes(copyPath);
            var name = Path.GetFileName(copyPath);
            Assert.Null(await SettingsRecoveryStorage.ReadAsync(place, name, CancellationToken.None));
            await SettingsRecoveryStorage.WriteAsync(place, name, bytes, CancellationToken.None);
            Assert.Equal(bytes, await SettingsRecoveryStorage.ReadAsync(place, name, CancellationToken.None));
            // A storage's own folders are never searched.
            Directory.CreateDirectory(Path.Combine(cloud, "backspace-5e1f2a3b", "data", "00"));
            File.WriteAllBytes(Path.Combine(cloud, "backspace-5e1f2a3b", "data", "00", SettingsRecoveryCopy.FileNameFor(VaultFile.NewId())), bytes);
            var root = new SettingsRecoveryPlace("cloud", RcloneTarget: "fixture:" + cloud.Replace('\\', '/'), Environment: place.Environment);
            Assert.Equal(["backspace-5e1f2a3b/" + name], await SettingsRecoveryStorage.FindAsync(root, CancellationToken.None));
            var found = Assert.Single(await SettingsRecovery.FindAsync(root, CancellationToken.None));
            Assert.NotNull(SettingsRecoveryCopy.Open(found.Bytes, storagePassword));
            // A place that doesn't exist yet holds nothing (not an error).
            var missing = new SettingsRecoveryPlace("cloud", RcloneTarget: "fixture:" + cloud.Replace('\\', '/') + "/nothing-here", Environment: place.Environment);
            Assert.Empty(await SettingsRecoveryStorage.FindAsync(missing, CancellationToken.None));
            ctx.Report.RecordNote("rclone", "Written, read back, found by the search (the copy planted in data/00 ignored) and opened through the bundled rclone.");
        }
        finally
        {
            File.WriteAllBytes(vaultPath, suiteVault);
            ServiceLocator.Secrets.Refresh();
        }
    }
}
