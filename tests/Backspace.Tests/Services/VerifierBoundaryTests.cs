using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class VerifierBoundaryTests
{
    /// <summary>U368: names Windows rewrites are read as written, inside the
    /// folder: "nul" is the file, not the null device (whose path was taken
    /// for an escape and stopped a 1h 43m check); "notes." is not "notes".</summary>
    [Theory]
    [InlineData("scripts/nul", "a file named nul")]
    [InlineData("NUL.txt", "device name with an extension")]
    [InlineData("notes.", "the notes with a dot")]
    [InlineData("draft ", "a name ending in a space")]
    [InlineData("Saves./level.dat", "inside a folder ending in a dot")]
    [InlineData("aux/con.json", "device names as folder and file")]
    public void A_name_Windows_rewrites_is_read_as_written(string relative, string text)
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Sub("source");
        string Literal(string p) => OperatingSystem.IsWindows() ? @"\\?\" + p : p;
        var written = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Literal(Path.GetDirectoryName(written)!));
        File.WriteAllText(Literal(written), text);
        if (relative == "notes.") File.WriteAllText(Path.Combine(root, "notes"), "another file");

        var path = BackupVerifier.SafeVerificationPath(root, relative);
        Assert.Equal(text, File.ReadAllText(path));
        Assert.Equal(written, ResticEngine.WithoutLiteralPrefix(path));
        // An ordinary name keeps its ordinary path.
        Assert.Equal(Path.Combine(root, "folder", "safe.txt"), BackupVerifier.SafeVerificationPath(root, "folder/safe.txt"));
    }

    [Fact]
    public void An_entry_saved_as_a_device_is_named_and_never_restored()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Sub("source");
        string Literal(string p) => OperatingSystem.IsWindows() ? @"\\?\" + p : p;
        File.WriteAllText(Literal(Path.Combine(root, "nul")), "script output");
        var entry = new RevisionFile("nul", 0, DateTime.UtcNow) { Special = "chardev" };
        var result = BackupVerifier.SavedWithoutContents(entry, root);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(FileVerifyStatus.RestoreFailed, result.Status);
            Assert.StartsWith("The backup has no contents for this file: restic saved it as a device", result.Detail);
        }
        else Assert.Equal(FileVerifyStatus.OkNoCompare, result.Status);
        // A device that is no file today (or a real one elsewhere) is not a failure.
        var gone = BackupVerifier.SavedWithoutContents(new RevisionFile("dev/tty", 0, DateTime.UtcNow) { Special = "chardev" }, root);
        Assert.Equal(FileVerifyStatus.OkNoCompare, gone.Status);
        Assert.True(gone.NotCompared);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Offline_or_missing_second_destination_cannot_disappear_from_success_verdict(bool missing)
    {
        using var workspace = new TempWorkspace();
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "file.txt"), "unchanged bytes");
        var online = new Destination { Name = "Online", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = workspace.Sub("online"), Encrypted = false };
        var unavailable = new Destination { Name = "Unavailable", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = workspace.Sub("offline"), Encrypted = false,
            ExpectedDriveLetter = Path.GetPathRoot(workspace.Root), ExpectedVolumeLabel = "not-a-real-volume-" + Guid.NewGuid().ToString("N") };
        var backup = new Backup { Name = "All targets " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { source }, Targets = { new BackupTarget { DestinationId = online.Id, StorageName = "online" },
                new BackupTarget { DestinationId = unavailable.Id, StorageName = "unavailable" } } };
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(online); if (!missing) c.Destinations.Add(unavailable); });
        var engine = new InMemoryBackupEngine();
        await engine.BackupPruneCheckAsync(backup, source, online, "online", default);
        var secrets = new SecretsStore();
        var verifier = new BackupVerifier(config, new RestoreEngine(config, engine, secrets), new RevisionBrowser(engine, secrets), engine);
        var outcome = await verifier.VerifyAsync(backup, default);
        Assert.False(outcome.OverallPass, outcome.Summary);
        Assert.Contains("1 of 2 destinations FAILED", outcome.Summary);
        Assert.Contains("1 of 2 destinations SUCCEEDED", outcome.Summary);
        Assert.Single(outcome.Files);
        Assert.Equal(FileVerifyStatus.OK, outcome.Files[0].Status);
        Assert.NotNull(outcome.FatalError);
    }

    /// <summary>Recovered at the same place, README and readme would be one
    /// file here and neither whole (U463): checked one after the other.</summary>
    [Fact]
    public void Names_that_differ_only_in_case_are_checked_in_separate_rounds()
    {
        RevisionFile File(string path) => new(path, 1, DateTime.UtcNow);
        var rounds = BackupVerifier.NameRounds([File("a/README"), File("a/x"), File("a/readme"), File("A/Readme"), File("b/readme")]);
        Assert.Equal(["a/README a/x b/readme", "a/readme", "A/Readme"], rounds.Select(r => string.Join(' ', r.Select(f => f.Path))));
        Assert.Empty(BackupVerifier.NameRounds([]));
    }

    [Fact]
    public async Task Two_storage_targets_on_one_destination_are_both_verified_and_second_failure_is_visible()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "file.txt"), "unchanged bytes");
        var destination = new Destination { Name = "Shared drive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = workspace.Sub("repository"), Encrypted = false };
        var backup = new Backup { Name = "Storage targets " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { source }, Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "first" },
                new BackupTarget { DestinationId = destination.Id, StorageName = "second" } } };
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination); });
        var engine = DispatchProxy.Create<IBackupEngine, TerminalOverrideProxy>();
        var proxy = (TerminalOverrideProxy)(object)engine;
        proxy.Terminal = RestoreTerminalStatus.Error;
        proxy.FailureStorage = "second";
        await engine.BackupPruneCheckAsync(backup, source, destination, "first", default);
        var secrets = new SecretsStore();
        var verifier = new BackupVerifier(config, new RestoreEngine(config, engine, secrets), new RevisionBrowser(engine, secrets), engine);
        var outcome = await verifier.VerifyAsync(backup, default);
        Assert.Equal(new[] { "first", "second" }, proxy.RestoredStorageNames);
        Assert.False(outcome.OverallPass, outcome.Summary);
        Assert.Contains("1 of 2 destinations FAILED", outcome.Summary);
        Assert.Contains("1 of 2 destinations SUCCEEDED", outcome.Summary);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("folder/../../outside.txt")]
    [InlineData("/outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("\\\\server\\share\\outside.txt")]
    [InlineData("file.txt\n/other.txt")]
    public void Unsafe_snapshot_path_cannot_reach_file_verification_or_cleanup(string relative)
    {
        // Elsewhere a backslash is an ordinary character in a name.
        if (relative.StartsWith('\\')) PlatformTest.WindowsOnly("\\\\server paths");
        // And "C:" is an ordinary folder name, inside the restore.
        if (relative.StartsWith("C:", StringComparison.Ordinal)) PlatformTest.WindowsOnly("drive letters");
        // And a name may hold a line break (a Mac's "Icon\r", U463).
        if (relative.Contains('\n')) PlatformTest.WindowsOnly("names that can't hold a line break");
        using var workspace = new TempWorkspace();
        var source = workspace.Sub("source");
        var restored = workspace.Sub("restored");
        var outside = Path.Combine(workspace.Root, "outside.txt");
        File.WriteAllText(outside, "outside sentinel");
        Assert.Throws<InvalidOperationException>(() => BackupVerifier.SafeVerificationPath(restored, relative));
        Assert.Throws<InvalidOperationException>(() => BackupVerifier.VerifyOneFile(
            new RevisionFile(relative, 16, DateTime.UtcNow), source, restored, new RestoreOutcome()));
        Assert.Equal("outside sentinel", File.ReadAllText(outside));
        Assert.Equal(Path.Combine(restored, "folder", "safe.txt"),
            BackupVerifier.SafeVerificationPath(restored, "folder/safe.txt"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Linked_source_or_restore_folder_is_not_followed(bool linkInRestore)
    {
        using var workspace = new TempWorkspace();
        var source = workspace.Sub("source");
        var restored = workspace.Sub("restored");
        var outside = workspace.Sub("outside");
        var outsideFile = Path.Combine(outside, "secret.txt");
        File.WriteAllText(outsideFile, "outside sentinel");
        var ordinary = Path.Combine(linkInRestore ? source : restored, "linked");
        Directory.CreateDirectory(ordinary);
        File.WriteAllText(Path.Combine(ordinary, "secret.txt"), "outside sentinel");
        var link = Path.Combine(linkInRestore ? restored : source, "linked");
        CreateDirectoryLink(link, outside);
        try
        {
            var check = () => BackupVerifier.VerifyOneFile(
                new RevisionFile("linked/secret.txt", 16, DateTime.UtcNow.AddMinutes(1)),
                source, restored, new RestoreOutcome());
            if (linkInRestore) Assert.Throws<IOException>(check);
            else
            {
                // A linked folder among today's originals: not followed, and
                // that one file is not compared rather than failing the whole
                // check (U363).
                var result = check();
                Assert.Equal((FileVerifyStatus.OkNoCompare, true), (result.Status, result.NotCompared));
                Assert.Contains("does not follow linked folders", result.Detail);
            }
            Assert.Equal("outside sentinel", File.ReadAllText(outsideFile));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Byte_comparison_honors_cancellation_before_file_access_and_detects_equal_size_corruption()
    {
        using var workspace = new TempWorkspace();
        var first = Path.Combine(workspace.Root, "first");
        var second = Path.Combine(workspace.Root, "second");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => BackupVerifier.BytesEqual(first, second, cancelled.Token));
        File.WriteAllText(first, "same");
        File.WriteAllText(second, "same");
        Assert.True(BackupVerifier.BytesEqual(first, second));
        File.WriteAllText(second, "diff");
        Assert.False(BackupVerifier.BytesEqual(first, second));
    }

    [Theory]
    [InlineData(RestoreTerminalStatus.Error)]
    [InlineData(RestoreTerminalStatus.Warning)]
    public async Task Matching_restored_files_do_not_hide_failed_restore_terminal(RestoreTerminalStatus terminal)
    {
        using var workspace = new TempWorkspace();
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "file.txt"), "unchanged bytes");
        var destination = new Destination { Name = "Isolated verifier", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = workspace.Sub("repository"), Encrypted = false };
        var backup = new Backup { Name = "Verifier terminal " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { source }, Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        var config = new ConfigStore();
        config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination); });
        var engine = DispatchProxy.Create<IBackupEngine, TerminalOverrideProxy>();
        var proxy = (TerminalOverrideProxy)(object)engine;
        proxy.Terminal = terminal;
        await engine.BackupPruneCheckAsync(backup, source, destination, "default", default);
        var secrets = new SecretsStore();
        var verifier = new BackupVerifier(config, new RestoreEngine(config, engine, secrets),
            new RevisionBrowser(engine, secrets), engine);
        var failed = await verifier.VerifyAsync(backup, default);
        Assert.False(failed.OverallPass, failed.Summary);
        Assert.Contains(failed.Files, f => f.Status == FileVerifyStatus.RestoreFailed);
        Assert.Contains(failed.Files, f => f.Path == "file.txt" && f.Status == FileVerifyStatus.OK);
        proxy.Terminal = RestoreTerminalStatus.Success;
        var success = await verifier.VerifyAsync(backup, default);
        Assert.True(success.OverallPass, success.Summary);
        Assert.Equal(1, success.FilesOk);
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        static string Quote(string s) => "'" + s.Replace("'", "''") + "'";
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardError = true };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add("$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path " + Quote(link) +
            " -Target " + Quote(target) + " | Out-Null");
        using var child = Process.Start(info)!;
        var errors = child.StandardError.ReadToEnd();
        Assert.True(child.WaitForExit(10000), "Isolated junction creation timed out.");
        Assert.True(child.ExitCode == 0, errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Test_restore_waits_for_cleanup_or_reports_that_the_user_stopped_waiting(bool persistent)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace();
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "file.txt"), "unchanged bytes");
        var destination = new Destination { Name = "Cleanup lock fixture", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = workspace.Sub("repository"), Encrypted = false };
        var backup = new Backup { Name = "Verifier cleanup " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { source }, Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination); });
        var engine = DispatchProxy.Create<IBackupEngine, TerminalOverrideProxy>();
        var proxy = (TerminalOverrideProxy)(object)engine;
        proxy.Terminal = RestoreTerminalStatus.Success;
        await engine.BackupPruneCheckAsync(backup, source, destination, "default", default);
        var secrets = new SecretsStore();
        var verifier = new BackupVerifier(config, new RestoreEngine(config, engine, secrets), new RevisionBrowser(engine, secrets), engine);
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Every handle the test opens is closed when it ends, even if a restore
        // lands after a failed assertion; a leaked handle would keep the
        // verifier's cleanup retrying forever and hang the whole run (U041).
        var gate = new object();
        var handles = new List<FileStream>();
        var ended = false;
        FileStream? handle = null;
        string? scratch = null;
        proxy.AfterRestore = target =>
        {
            lock (gate)
            {
                if (ended) return;
                scratch = target;
                // Comparison can read the restored file, but Windows must refuse deletion.
                handle = new FileStream(Path.Combine(target, "file.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
                handles.Add(handle);
            }
            held.TrySetResult(target);
        };
        var verification = Task.Run(() => verifier.VerifyAsync(backup, default));
        // Generous limits: the notice only appears after five seconds of
        // retrying, and the full suite can slow this test several-fold.
        var limit = TimeSpan.FromSeconds(60);
        try
        {
            await held.Task.WaitAsync(limit, TestContext.Current.CancellationToken);
            await Task.Delay(250);
            Assert.False(verification.IsCompleted, "Cleanup must retry while the real Windows handle still prevents deletion.");
            if (!persistent) handle!.Dispose();
            else
            {
                var deadline = DateTime.UtcNow + limit;
                while (!FileAccessRetry.Snapshot().Any(n => n.Path == scratch) && DateTime.UtcNow < deadline)
                    await Task.Delay(50, TestContext.Current.CancellationToken);
                Assert.Single(FileAccessRetry.Snapshot(), n => n.Path == scratch).StopCommand.Execute(null);
            }
            var outcome = await verification.WaitAsync(limit, TestContext.Current.CancellationToken);
            if (persistent)
            {
                Assert.False(outcome.OverallPass, outcome.Summary);
                Assert.Contains("temporary copies could not be removed", outcome.FatalError);
                Assert.Equal("unchanged bytes", File.ReadAllText(Path.Combine(scratch!, "file.txt")));
            }
            else
            {
                Assert.True(outcome.OverallPass, outcome.Summary);
                Assert.Equal(FileVerifyStatus.OK, Assert.Single(outcome.Files).Status);
                Assert.False(Directory.Exists(scratch));
            }
            Assert.Equal("unchanged bytes", File.ReadAllText(Path.Combine(source, "file.txt")));
        }
        finally
        {
            lock (gate) { ended = true; foreach (var h in handles) h.Dispose(); }
            if (!verification.IsCompleted)
                foreach (var notice in FileAccessRetry.Snapshot().Where(n => n.Path == scratch)) notice.StopCommand.Execute(null);
            await verification.WaitAsync(limit);
            if (scratch is not null) ResticEngine.DeleteRestoreStaging(scratch);
        }
    }

    /// <summary>U463: a destination that goes out of reach part-way through a
    /// restore check (a laptop leaving its Wi-Fi) read as files that "could
    /// not be recovered correctly". It is tried again, then waits; what was
    /// checked before is said. A real error stays a failure.</summary>
    [Theory]
    [InlineData("Fatal: unable to open repository at rclone:gd:backspace: context deadline exceeded", 2, "passed")]
    [InlineData("Fatal: unable to open repository at rclone:gd:backspace: context deadline exceeded", 99, "waits")]
    [InlineData("Fatal: wrong password or no key found", 99, "failed")]
    // The network lost and damaged data among the errors: the damage counts.
    [InlineData("context deadline exceeded\nciphertext verification failed", 99, "failed")]
    public async Task A_restore_check_whose_destination_goes_out_of_reach_waits_for_it(string error, int until, string expected)
    {
        using var workspace = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var source = workspace.Sub("source");
        foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(Path.Combine(source, name), "bytes of " + name);
        var cloud = new Destination { Name = "Google Drive", Kind = DestinationKind.GoogleDrive, PathOrSubpath = "backspace-" + Guid.NewGuid().ToString("N")[..8], Encrypted = false };
        var backup = new Backup { Name = "Travel " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { source }, Targets = { new BackupTarget { DestinationId = cloud.Id } } };
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(cloud); });
        var engine = new InMemoryBackupEngine { RestoreFails = n => n == 1 || n > until ? null : error };
        await engine.BackupPruneCheckAsync(backup, source, cloud, "default", default);
        var secrets = new SecretsStore();
        var verifier = new BackupVerifier(config, new RestoreEngine(config, engine, secrets), new RevisionBrowser(engine, secrets), engine);
        var (online, batch) = (ResticEngine.NetworkAvailableForTests, BackupVerifier.MaxFilesPerBatch);
        ResticEngine.NetworkAvailableForTests = () => true;
        BackupVerifier.MaxFilesPerBatch = 1;
        try
        {
            var outcome = await verifier.VerifyAsync(backup, default);
            Assert.Equal(expected == "passed", outcome.OverallPass);
            Assert.Equal(expected == "waits", outcome.Unreachable);
            if (expected == "passed") Assert.Equal((3, 3), (outcome.FilesPicked, outcome.FilesOk));
            if (expected == "waits")
            {
                Assert.Contains("the check did not finish, and the 1 file checked before that passed. It runs again", outcome.Summary);
                Assert.Equal((1, 0), (outcome.FilesPicked, outcome.FilesFailed));
            }
            if (expected == "failed") Assert.Contains("could not be recovered correctly", outcome.Summary);
        }
        finally { (ResticEngine.NetworkAvailableForTests, BackupVerifier.MaxFilesPerBatch) = (online, batch); }
    }

    /// <summary>U463: a source folder with nothing in it failed every restore
    /// check of its backup. One whose files are missing from the backup, and a
    /// backup with no file at all, still do.</summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("a file the backup lacks", false)]
    [InlineData("every folder empty", false)]
    public async Task An_empty_folder_does_not_fail_the_restore_check(string second, bool passes)
    {
        using var workspace = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        string[] sources = [workspace.Sub("documents"), workspace.Sub("scans")];
        if (second != "every folder empty") File.WriteAllText(Path.Combine(sources[0], "file.txt"), "bytes");
        var disk = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("repository"), Encrypted = false };
        var backup = new Backup { Name = "Empty " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { sources[0], sources[1] }, Targets = { new BackupTarget { DestinationId = disk.Id } } };
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(disk); });
        var engine = new InMemoryBackupEngine();
        foreach (var source in sources) await engine.BackupPruneCheckAsync(backup, source, disk, "default", default);
        if (second == "a file the backup lacks")
        {
            var file = Path.Combine(sources[1], "old.txt");
            File.WriteAllText(file, "bytes");
            foreach (var at in new[] { file, sources[1] }) { Directory.SetCreationTimeUtc(at, DateTime.UtcNow.AddDays(-2)); Directory.SetLastWriteTimeUtc(at, DateTime.UtcNow.AddDays(-2)); }
        }
        var secrets = new SecretsStore();
        var verifier = new BackupVerifier(config, new RestoreEngine(config, engine, secrets), new RevisionBrowser(engine, secrets), engine);
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name, Options = new TestRestoreOptions(SamplePercent: 100, CompareOriginals: true) };
        var context = new TestRestoreContext(journal, Path.Combine(workspace.Root, journal.Id + ".json"),
            new ActiveRestoreSession { Id = "u463", BackupId = backup.Id, BackupName = backup.Name, DestinationName = disk.Name, TargetPath = "temporary" },
            Path.Combine(workspace.Root, "history.json"));
        foreach (var outcome in new[] { await verifier.VerifyAsync(backup, default, context), await verifier.VerifyAsync(backup, default) })
        {
            Assert.True(passes == outcome.OverallPass, outcome.Summary);
            if (second == "every folder empty") Assert.Contains("contains no files to restore", outcome.Summary);
            if (second == "a file the backup lacks") Assert.Contains("absent from this snapshot", outcome.Summary);
        }
    }

    /// <summary>U463: a destination that could not be listed before the check
    /// was paused stayed failed when it went on, though it answered by then.</summary>
    [Fact]
    public async Task A_check_that_goes_on_asks_again_a_destination_that_was_away()
    {
        using var workspace = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "file.txt"), "unchanged bytes");
        Destination Disk(string name) => new() { Name = name, Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub(name), Encrypted = false };
        Destination[] disks = [Disk("first"), Disk("second")];
        var backup = new Backup { Name = "Goes on " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { source } };
        foreach (var disk in disks) backup.Targets.Add(new() { DestinationId = disk.Id });
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.AddRange(disks); });
        var engine = new InMemoryBackupEngine();
        foreach (var disk in disks) await engine.BackupPruneCheckAsync(backup, source, disk, "default", default);
        var secrets = new SecretsStore();
        var revisions = new RevisionBrowser(engine, secrets);
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name, Options = new TestRestoreOptions(SamplePercent: 100, CompareOriginals: true) };
        TestRestoreContext Context() => new(journal, Path.Combine(workspace.Root, journal.Id + ".json"),
            new ActiveRestoreSession { Id = "u463-on", BackupId = backup.Id, BackupName = backup.Name, DestinationName = "first", TargetPath = "temporary" },
            Path.Combine(workspace.Root, "history.json"));
        await Context().PrepareAsync(backup, [(disks[0], backup.Targets[0], null), (disks[1], backup.Targets[1], "The drive is not connected.")], revisions, default);
        Assert.Equal(new[] { null, "The drive is not connected." }, journal.Cells.Select(c => c.Error));
        var chosen = journal.Cells[0];
        // Continued, both there: the first one's sample is kept, the second one is listed now.
        var outcome = await new BackupVerifier(config, new RestoreEngine(config, engine, secrets), revisions, engine).VerifyAsync(backup, default, Context());
        Assert.True(outcome.OverallPass, outcome.Summary);
        Assert.Same(chosen, journal.Cells[0]);
        Assert.Equal(2, journal.Cells.Count);
    }

    /// <summary>U463: a check of one of two drives forgot which files had had
    /// their turn on the other: samples never went round the whole backup.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_check_of_one_drive_keeps_what_was_checked_on_the_other(bool other)
    {
        using var workspace = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "file.txt"), "unchanged bytes");
        Destination Disk(string name) => new() { Name = name, Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub(name), Encrypted = false };
        Destination[] disks = [Disk("first"), Disk("second")];
        var backup = new Backup { Name = "Two drives " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { source },
            Targets = { new() { DestinationId = disks[0].Id } } };
        if (other) backup.Targets.Add(new() { DestinationId = disks[1].Id });
        ServiceLocator.Config.Update(c => { c.Backups.Add(backup); c.Destinations.AddRange(disks); });
        try
        {
            var engine = new InMemoryBackupEngine();
            await engine.BackupPruneCheckAsync(backup, source, disks[0], "default", default);
            var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name, Options = new TestRestoreOptions(SamplePercent: 100) };
            var history = Path.Combine(workspace.Root, "history.json");
            TestRestoreContext.WriteAtomic(history, new System.Collections.Generic.Dictionary<string, DateTime> { ["a file of the other drive"] = DateTime.UtcNow });
            var context = new TestRestoreContext(journal, Path.Combine(workspace.Root, journal.Id + ".json"),
                new ActiveRestoreSession { Id = "u463-two", BackupId = backup.Id, BackupName = backup.Name, DestinationName = "first", TargetPath = "temporary" }, history);
            var view = ScheduledRuns.ForTargets(backup, [Backup.TargetKey(backup.Targets[0].DestinationId, backup.Targets[0].StorageName)]);
            await context.PrepareAsync(view, [(disks[0], view.Targets[0], null)], new RevisionBrowser(engine, new SecretsStore()), default);
            Assert.Null(Assert.Single(journal.Cells).Error);
            // The backup's only drive: what is gone from it still goes.
            Assert.Equal(other, File.ReadAllText(history).Contains("a file of the other drive"));
        }
        finally { ServiceLocator.Config.Update(c => { c.Backups.RemoveAll(b => b.Id == backup.Id); c.Destinations.RemoveAll(d => disks.Contains(d) || disks.Any(x => x.Id == d.Id)); }); }
    }

    /// <summary>U463: with the first destination away, the parts listed again
    /// took the names of the files the others keep beside the record, and
    /// one's results were read as another's.</summary>
    [Fact]
    public async Task Two_parts_of_a_check_never_share_their_files_after_it_goes_on()
    {
        using var workspace = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        string Source(string n) { var s = workspace.Sub(n); File.WriteAllText(Path.Combine(s, n + ".txt"), "bytes of " + n); return s; }
        var a = Source("aaa"); var b = Source("bbb");
        Destination Disk(string name) => new() { Name = name, Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub(name), Encrypted = false };
        Destination[] disks = [Disk("first"), Disk("second")];
        var backup = new Backup { Name = "Goes on " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { a, b } };
        foreach (var disk in disks) backup.Targets.Add(new() { DestinationId = disk.Id });
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.AddRange(disks); });
        var engine = new InMemoryBackupEngine();
        foreach (var disk in disks) { foreach (var s in backup.SourcePaths) await engine.BackupPruneCheckAsync(backup, s, disk, "default", default); File.WriteAllText(Path.Combine(a, "later.txt"), "added between the two"); }
        var secrets = new SecretsStore();
        var revisions = new RevisionBrowser(engine, secrets);
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name, Options = new TestRestoreOptions(SamplePercent: 100, CompareOriginals: true) };
        var path = Path.Combine(workspace.Root, journal.Id + ".json");
        TestRestoreContext Context(TestRestoreJournal j) => new(j, path,
            new ActiveRestoreSession { Id = "r3", BackupId = backup.Id, BackupName = backup.Name, DestinationName = "first", TargetPath = "temporary" },
            Path.Combine(workspace.Root, "history.json"));
        // The FIRST destination is away.
        await Context(journal).PrepareAsync(backup, [(disks[0], backup.Targets[0], "The drive is not connected."), (disks[1], backup.Targets[1], null)], revisions, default);
        // Backspace restarts, both there: each part keeps its place, and so its files.
        var second = TestRestoreJournal.Load(path);
        await Context(second).PrepareAsync(backup, [(disks[0], backup.Targets[0], null), (disks[1], backup.Targets[1], null)], revisions, default);
        var names = string.Join(" | ", second.Cells.Select(c => c.Snapshot + ":" + c.FilesFile + "=" + string.Join(",", c.Files.Select(f => f.Path))));
        var third = TestRestoreJournal.Load(path);
        var after = string.Join(" | ", third.Cells.Select(c => c.Snapshot + ":" + c.FilesFile + "=" + string.Join(",", c.Files.Select(f => f.Path))));
        Assert.True(names == after && second.Cells.Select(c => c.FilesFile).Distinct().Count() == second.Cells.Count, "in memory: " + names + "\nread again: " + after);
    }

    /// <summary>U416, another laptop, 17 December 2026: the restore check
    /// after the backup could not list the snapshots while the Wi-Fi came
    /// back from Modern Standby ("context deadline exceeded") and was saved
    /// as Failed. A brief error is tried again; one that lasts checked
    /// nothing, so its record waits (Skipped, saying the destination could
    /// not be reached), never a failure. A real error is not tried again and
    /// stays a failure.</summary>
    [Theory]
    [InlineData("Fatal: unable to open repository at rclone:gd:backspace: error talking HTTP to rclone: context deadline exceeded (Client.Timeout exceeded while awaiting headers)", 1, "passed")]
    [InlineData("Fatal: unable to open repository at rclone:gd:backspace: error talking HTTP to rclone: context deadline exceeded (Client.Timeout exceeded while awaiting headers)", 99, "waits")]
    [InlineData("unexpected HTTP response (500): 500 Internal Server Error", 2, "passed")]
    [InlineData("Fatal: wrong password or no key found", 1, "failed")]
    public async Task A_restore_check_that_cannot_list_its_snapshots_tries_again_then_waits(string error, int failures, string expected)
    {
        using var workspace = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var source = workspace.Sub("source");
        File.WriteAllText(Path.Combine(source, "file.txt"), "unchanged bytes");
        var cloud = new Destination { Name = "Google Drive", Kind = DestinationKind.GoogleDrive, PathOrSubpath = "backspace-" + Guid.NewGuid().ToString("N")[..8], Encrypted = false };
        var backup = new Backup { Name = "Sam " + Guid.NewGuid().ToString("N"), UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { source }, Targets = { new BackupTarget { DestinationId = cloud.Id } } };
        var config = new ConfigStore(); config.Load();
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(cloud); });
        var engine = new InMemoryBackupEngine();
        await engine.BackupPruneCheckAsync(backup, source, cloud, "default", default);
        engine.ListingFails = n => n <= failures ? new InvalidOperationException("The backup engine could not list this backup's snapshots. " + error) : null;
        var secrets = new SecretsStore();
        var verifier = new BackupVerifier(config, new RestoreEngine(config, engine, secrets), new RevisionBrowser(engine, secrets), engine);
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name, Options = new TestRestoreOptions(SamplePercent: 100) };
        var context = new TestRestoreContext(journal, Path.Combine(workspace.Root, journal.Id + ".json"),
            new ActiveRestoreSession { Id = "u416", BackupId = backup.Id, BackupName = backup.Name, DestinationName = cloud.Name, TargetPath = "temporary" },
            Path.Combine(workspace.Root, "history.json"));
        var online = ResticEngine.NetworkAvailableForTests;
        ResticEngine.NetworkAvailableForTests = () => true;
        try
        {
            var outcome = await verifier.VerifyAsync(backup, default, context);
            var record = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Single(r => r.Kind == RunKind.TestRestore);
            var listings = engine.Calls.Count(c => c.StartsWith("ListSnapshots(", StringComparison.Ordinal));
            switch (expected)
            {
                case "passed":
                    Assert.True(outcome.OverallPass, outcome.Summary);
                    Assert.Equal(failures + 1, listings);
                    Assert.Equal(BackupRunStatus.Success, record.Status);
                    break;
                case "waits":
                    Assert.False(outcome.OverallPass);
                    Assert.True(outcome.Unreachable);
                    Assert.Equal(ResticEngine.BriefErrorRetryDelays.Length + 1, listings);
                    Assert.Equal(BackupRunStatus.Skipped, record.Status);
                    Assert.Equal(RunState.Waited, RunLifecycle.StateOf(record));
                    Assert.Contains("«Google Drive» could not be reached", record.Summary);
                    // Over the network it waits as a cleanup does (U414, U416).
                    Assert.Contains("runs again when the network changes, a day later at the latest, or right after the next backup there", record.Summary);
                    break;
                default:
                    Assert.False(outcome.Unreachable);
                    Assert.Equal(1, listings);
                    Assert.Equal(BackupRunStatus.Failed, record.Status);
                    break;
            }
        }
        finally { ResticEngine.NetworkAvailableForTests = online; }
    }

    public class TerminalOverrideProxy : DispatchProxy
    {
        private readonly InMemoryBackupEngine _inner = new();
        public RestoreTerminalStatus Terminal { get; set; }
        public string? FailureStorage { get; set; }
        public Action<string>? AfterRestore { get; set; }
        public List<string> RestoredStorageNames { get; } = new();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_inner, args);
            if (targetMethod.Name != nameof(IBackupEngine.RestoreFilesAsync)) return result;
            var storage = (string)args![3]!;
            RestoredStorageNames.Add(storage);
            return Override((Task<RestoreOpResult>)result!, storage, (string)args[6]!);
        }
        private async Task<RestoreOpResult> Override(Task<RestoreOpResult> task, string storage, string target)
        {
            var result = await task;
            AfterRestore?.Invoke(target);
            var terminal = FailureStorage is null || FailureStorage == storage ? Terminal : RestoreTerminalStatus.Success;
            return result with { Status = terminal, ErrorMessage = terminal == RestoreTerminalStatus.Success ? null : "Injected terminal failure after bytes landed." };
        }
    }
}
