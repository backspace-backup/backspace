using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U463 (owner, 28 December 2026: "do an adversarial code review to
/// identify any remaining bugs"): one test per fault found, each failing on
/// 1.28.5, where no other test class was the place for it.</summary>
public sealed class CodeAuditTests
{
    /// <summary>"Keep every backup" (a blank policy) turned into thinning when
    /// the backup's editor was opened, and saving it removed snapshots.</summary>
    [AvaloniaFact]
    public void Keeping_every_backup_stays_when_the_editor_is_opened_and_saved()
    {
        using var workspace = new TempWorkspace("audit-keep");
        var backup = new Backup { Name = "Everything", KeepPolicy = "", SourcePaths = { workspace.Sub("source") } };
        using var editor = new BackupEditorViewModel(backup, isNew: false);
        Assert.Equal("", editor.KeepPolicy);
        editor.CommitToWorking();
        Assert.Equal("", editor.Working.KeepPolicy);
        // A new backup still comes with the usual policy.
        using var added = new BackupEditorViewModel(new Backup(), isNew: true);
        Assert.NotEqual("", added.KeepPolicy);
    }

    /// <summary>A link to a folder: a junction on Windows (no special right), a symbolic link elsewhere.</summary>
    private static void Link(string path, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(path, target); return; }
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    /// <summary>Restoring a link to a folder over itself was refused as "a
    /// folder occupies a restored file's destination".</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_to_a_folder_is_replaced_and_put_back_without_touching_what_it_leads_to(bool rollBack)
    {
        using var workspace = new TempWorkspace("audit-link");
        var (old, saved, target) = (workspace.Sub("today"), workspace.Sub("then"), workspace.Sub("target"));
        File.WriteAllText(Path.Combine(old, "a.txt"), "today's");
        var place = Path.Combine(target, "Music");
        Link(place, old);
        var staged = Path.Combine(workspace.Sub("staging"), "Music");
        Link(staged, saved);
        var restore = new RestoreOutputTransaction();
        restore.Publish(staged, place, target, overwrite: true, CancellationToken.None);
        Assert.Equal(saved, new DirectoryInfo(place).LinkTarget);
        if (rollBack) restore.Rollback(); else restore.Commit();
        Assert.Equal(rollBack ? old : saved, new DirectoryInfo(place).LinkTarget);
        Assert.Equal("today's", File.ReadAllText(Path.Combine(old, "a.txt")));
        Assert.Equal(place, Assert.Single(Directory.GetFileSystemEntries(target)));

        // A real folder in its place is still never replaced.
        var folder = Path.Combine(workspace.Sub("other"), "Music");
        Directory.CreateDirectory(folder);
        var again = Path.Combine(workspace.Sub("staging2"), "Music");
        Link(again, saved);
        Assert.Throws<IOException>(() => new RestoreOutputTransaction().Publish(again, folder, Path.GetDirectoryName(folder)!, overwrite: true, CancellationToken.None));
        Assert.True(Directory.Exists(folder));
    }

    /// <summary>A whole drive kept as a source, not connected when its folders
    /// were chosen again, came back as "X:", another folder to Windows.</summary>
    [AvaloniaFact]
    public void A_drive_that_is_not_connected_keeps_its_name_in_the_folder_picker()
    {
        PlatformTest.WindowsOnly("drive letters");
        var drive = Enumerable.Range('D', 23).Select(c => (char)c + @":\").First(d => !Directory.Exists(d));
        var picker = new SourceTreePickerViewModel([drive]);
        picker.ConfirmCommand.Execute(null);
        Assert.Equal(drive, Assert.Single(picker.Result!));
    }

    /// <summary>With thousands of lines after a backup's last lines (Verbose),
    /// the files it added could not be shown.</summary>
    [Fact]
    public void A_backups_snapshot_is_found_however_long_its_log_goes_on()
    {
        using var workspace = new TempWorkspace("audit-recap");
        var log = Path.Combine(workspace.Root, "run.log");
        File.WriteAllText(log, "[recap] Backup complete: 3 files (1 KB) checked · 1 new · took 2s · snapshot a4042f53\n"
            + string.Concat(Enumerable.Range(0, 6000).Select(i => $"[file] New · C:/folder/a rather long name for a file number {i}.txt · 1 KB uploaded\n")));
        Assert.True(new FileInfo(log).Length > 256 * 1024);
        Assert.Equal("a4042f53", RunChanges.SnapshotOf(new RunRecord(), new CellOutcome { LogPath = log }));
        File.WriteAllText(log, new string('x', 300_000));
        Assert.Null(RunChanges.SnapshotOf(new RunRecord(), new CellOutcome { LogPath = log }));
    }

    /// <summary>The size first estimated for a folder stayed for as long as
    /// Backspace was open, whatever its backups measured since.</summary>
    [Fact]
    public async Task A_size_a_backup_measured_replaces_the_earlier_estimate()
    {
        using var workspace = new TempWorkspace("audit-size");
        var folder = workspace.Sub("source");
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1000]);
        var rules = SourceSizeRules.For(new Backup { SourcePaths = { folder } }, folder);
        var probe = new SourceSizeProbe();
        Assert.Equal(1000, (await probe.GetOrComputeAsync(folder, CancellationToken.None, rules: rules)).Bytes);
        probe.UpdateCachedBytes(folder, 50_000);
        Assert.Equal(50_000, probe.TryGetCached(folder, rules)!.Value.Bytes);
        // With other rules since, that backup says nothing (U468); nor does
        // its total stand for a number of files it doesn't have.
        probe.UpdateCachedBytes(folder, 60_000, rules: rules);
        Assert.Equal(60_000, probe.TryGetCached(folder, rules)!.Value.Bytes);
        var others = new SourceSizeRules("*.bin", rules.SkipCloudOnly);
        Assert.Null(probe.TryGetCached(folder, others));
        Assert.Equal(0, (await probe.GetOrComputeAsync(folder, CancellationToken.None, rules: others)).Bytes);
        var counted = await probe.GetOrComputeAsync(folder, CancellationToken.None, rules: rules);
        Assert.Equal((1000L, 1L), (counted.Bytes, counted.FileCount));
    }

    /// <summary>Once a run's details expire, its dated copy no longer said how
    /// it ended or which check it was.</summary>
    [Fact]
    public void The_dated_copy_of_a_run_keeps_how_it_ended_and_which_check_it_was()
    {
        using var workspace = new TempWorkspace("audit-timeline");
        var logs = new LogStore(workspace.Sub("logs"));
        var run = new RunRecord { BackupId = "b", BackupName = "Docs", Kind = RunKind.Check, CheckId = "c1", CheckKind = CheckKind.DataSample, Status = BackupRunStatus.Skipped,
            StartedUtc = DateTime.UtcNow.AddMinutes(-2), EndedUtc = DateTime.UtcNow, StoppedByYou = true, CutShort = true };
        logs.AppendRun(run);
        File.Delete(logs.GetHistoryFile("b"));
        var kept = Assert.Single(logs.LoadTimelineByBackupId("b"));
        Assert.True(kept.StoppedByYou);
        Assert.True(kept.CutShort);
        Assert.Equal(("c1", CheckKind.DataSample), (kept.CheckId, kept.CheckKind));
    }

    /// <summary>Stopped while a share that doesn't answer is being asked, a
    /// backup or a check ended as failed, with an alert.</summary>
    [Theory]
    [InlineData(RunKind.Backup)]
    [InlineData(RunKind.Check)]
    public async Task Stopping_while_a_share_is_asked_is_a_stop_not_a_failure(RunKind kind)
    {
        using var workspace = new TempWorkspace("audit-share");
        var config = new ConfigStore(); config.Load();
        var secrets = new SecretsStore();
        var nas = new Destination { Name = "NAS", Kind = DestinationKind.NetworkShare, PathOrSubpath = workspace.Sub("share") };
        var backup = new Backup { Name = "To the NAS", UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false, LastSuccessUtc = DateTime.UtcNow.AddDays(-1),
            SourcePaths = { workspace.Sub("source") }, Targets = { new() { DestinationId = nas.Id } } };
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(nas); c.Notifications.OnSuccess = new(); c.Notifications.OnFailure = new(); c.Notifications.OnSkipped = new(); });
        var orchestrator = new BackupOrchestrator(config, secrets, new InMemoryBackupEngine(), new LogStore(), new HealthcheckService(config, secrets),
            new MailService(config, secrets), new NotificationService(config), new BackupProgressService())
            { MeteredOverride = () => false, NetworkAvailableOverride = () => true };
        using var stop = new CancellationTokenSource();
        using var answers = new ManualResetEventSlim();
        BackupOrchestrator.ShareProblem = _ => { stop.CancelAfter(100); answers.Wait(TimeSpan.FromSeconds(20)); return null; };
        try
        {
            var record = kind == RunKind.Backup ? await orchestrator.RunBackupAsync(backup, stop.Token) : await orchestrator.RunCheckAsync(backup, stop.Token);
            Assert.Equal(BackupRunStatus.Skipped, record.Status);
            Assert.Empty(record.Errors);
        }
        finally { answers.Set(); BackupOrchestrator.ShareProblem = null; }
    }

    /// <summary>The app and the service each note the folders they last
    /// matched: a folder removed, added back and removed again was taken as
    /// done from the first time.</summary>
    [Fact]
    public void Only_the_newest_note_says_which_folders_a_destination_holds()
    {
        var (app, service) = ("C:/a@100", "C:/a|C:/b@200");
        Assert.False(MaintenanceRecords.NewestIs([app, service], "C:/a"));
        Assert.True(MaintenanceRecords.NewestIs([app, service], "C:/a|C:/b"));
        // Saved before 1.28.6, without a time: counted, until a newer one.
        Assert.True(MaintenanceRecords.NewestIs(["C:/a"], "C:/a"));
        Assert.True(MaintenanceRecords.NewestIs(["C:/a@home"], "C:/a@home"));
        Assert.False(MaintenanceRecords.NewestIs(["C:/a", service], "C:/a"));
        Assert.False(MaintenanceRecords.NewestIs([], "C:/a"));
        var key = Guid.NewGuid().ToString("N");
        MaintenanceRecords.SourcesReconcile(key, "C:/a|C:/b");
        Assert.True(MaintenanceRecords.SourcesReconciled(key, "C:/a|C:/b"));
        Assert.False(MaintenanceRecords.SourcesReconciled(key, "C:/a"));
    }

#if WINDOWS
    /// <summary>The program a scheduled backup runs in keeps its unsent ping in
    /// the service's own folder, where nobody looked.</summary>
    [Fact]
    public async Task The_service_sends_the_pings_its_workers_and_the_window_kept()
    {
        using var workspace = new TempWorkspace("audit-pings");
        var data = Backspace.Services.Platform.Windows.SystemService.DataDirectoryFor(workspace.Root);
        Directory.CreateDirectory(data);
        var folders = Backspace.Services.Platform.Windows.SystemBackupService.PingFolders(workspace.Root, data);
        Assert.False(await HealthcheckService.SendWaitingOfAsync(folders));
        foreach (var folder in folders)
        {
            var kept = new PendingPings(Path.Combine(folder, PendingPings.FileName));
            // Just tried, so nothing is sent by this test: it still waits.
            var ping = new PendingPings.Ping { Address = Guid.NewGuid().ToString(), SinceUtc = DateTime.UtcNow, TriedUtc = DateTime.UtcNow };
            kept.Keep(ping);
            Assert.True(await HealthcheckService.SendWaitingOfAsync(folders));
            kept.Done(ping);
            Assert.False(await HealthcheckService.SendWaitingOfAsync(folders));
        }
    }
#endif

    /// <summary>"120" typed as the days to keep logs passes through 1 and 12,
    /// each saved, and each removed the older logs.</summary>
    [AvaloniaFact]
    public void A_number_of_days_applies_once_it_is_typed_whole()
    {
        var applied = new List<int?>();
        var field = new Avalonia.Controls.NumericUpDown { Minimum = 1, Maximum = 365 };
        Backspace.Views.TypedNumber.SetValue(field, 90);
        field.PropertyChanged += (_, e) => { if (e.Property == Backspace.Views.TypedNumber.ValueProperty) applied.Add((int?)e.NewValue); };
        var other = new Avalonia.Controls.TextBox();
        var window = new Avalonia.Controls.Window { Width = 300, Height = 200, Content = new Avalonia.Controls.StackPanel { Children = { field, other } } };
        window.Show();
        try
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var box = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(field).OfType<Avalonia.Controls.TextBox>().First();
            void Type(string text)
            {
                box.Focus(); box.SelectAll();
                foreach (var c in text) { Avalonia.Headless.HeadlessWindowExtensions.KeyTextInput(window, c.ToString()); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            }
            Type("120");
            Assert.Empty(applied);
            other.Focus();
            Assert.Equal([120], applied);
            Type("45");
            Avalonia.Headless.HeadlessWindowExtensions.KeyPress(window, Avalonia.Input.Key.Enter, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Enter, null);
            Assert.Equal([120, 45], applied);
            // The arrows apply at once; leaving without typing changes nothing.
            field.Value = 46;
            Assert.Equal([120, 45, 46], applied);
            other.Focus();
            Assert.Equal(3, applied.Count);
            // The page closed with a number just typed: it counts.
            Type("30");
            window.Content = null;
            Assert.Equal([120, 45, 46, 30], applied);
        }
        finally { window.Close(); }
    }

    /// <summary>computer.json held by Dropbox as Backspace first started on
    /// another computer read as "no computer named yet": it took the backups
    /// over without asking.</summary>
    [Fact]
    public async Task A_folder_another_computer_backs_up_from_is_never_taken_as_nobodys()
    {
        using var workspace = new TempWorkspace("audit-claim");
        var folder = workspace.Sub("Backspace.config");
        var before = Environment.GetEnvironmentVariable(ComputerClaim.TestVariable);
        Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "one|First");
        try
        {
            Assert.Null(ComputerClaim.Read(folder)); // none yet
            ComputerClaim.ClaimHere(folder);
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "two|Second");
            var held = new FileStream(ComputerClaim.PathOf(folder), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var asked = Task.Run(() => ComputerClaim.OtherComputer(folder));
            await Task.Delay(700);
            Assert.False(asked.IsCompleted); // waited for
            held.Dispose();
            Assert.Equal("First", await asked);
        }
        finally { Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, before); }
    }

    /// <summary>Just written, and held by Dropbox at once: known without
    /// reading it back. Not known yet: the window goes on, and is told.</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task The_window_never_waits_for_the_computer_file()
    {
        using var workspace = new TempWorkspace("audit-claim-window");
        var root = Environment.GetEnvironmentVariable("BACKSPACE_CONFIG_ROOT");
        var before = Environment.GetEnvironmentVariable(ComputerClaim.TestVariable);
        Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", workspace.Sub("one"));
        Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "one|First");
        var told = 0;
        void Told() => Interlocked.Increment(ref told);
        ComputerClaim.Changed += Told;
        try
        {
            ComputerClaim.ClaimHere();
            FileStream Hold() => new(ComputerClaim.PathOf(), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using (Hold())
            {
                Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "two|Second");
                Assert.Equal("First", await Task.Run(() => ComputerClaim.OtherComputer()).WaitAsync(TimeSpan.FromSeconds(5)));
            }
            // Another folder, never read here.
            var saved = File.ReadAllText(ComputerClaim.PathOf());
            Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", workspace.Sub("two"));
            File.WriteAllText(ComputerClaim.PathOf(), saved);
            told = 0;
            using (Hold()) { Assert.Null(ComputerClaim.OtherComputer()); Assert.Equal(0, told); }
            for (var i = 0; i < 100 && Volatile.Read(ref told) == 0; i++) await Task.Delay(100);
            Assert.True(told > 0);
            Assert.Equal("First", ComputerClaim.OtherComputer());
        }
        finally
        {
            ComputerClaim.Changed -= Told;
            Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", root);
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, before);
        }
    }

    /// <summary>After a long time without a backup the cleanup waits three
    /// days, for a clock that was wrong; with a drive connected every five
    /// weeks it waited every time, and never ran.</summary>
    [Fact]
    public void A_drive_connected_every_five_weeks_is_cleaned_up_and_a_year_is_still_a_long_time()
    {
        var (plan, day) = ("audit-" + Guid.NewGuid().ToString("N"), TimeSpan.FromDays(1));
        var at = DateTime.UtcNow.AddDays(-2000);
        List<bool> held = [];
        bool BackUp(double days)
        {
            at = at.AddDays(days);
            MaintenanceRecords.BackupFinished(plan, at, null);
            return MaintenanceRecords.AwayBefore(plan, at.AddMinutes(1), day) is not null;
        }
        // Two backups each time, a day apart, as on a daily schedule.
        for (var visit = 0; visit < 6; visit++) { held.Add(BackUp(35)); held.Add(BackUp(1)); }
        Assert.Equal(new[] { false, false, true, true, false, false, false, false, false, false, false, false }, held);
        // The clock a year ahead, then right again: nothing waits any more, and the next time ahead waits too.
        Assert.True(BackUp(365));
        Assert.False(BackUp(-364));
        Assert.True(BackUp(365));
    }

    /// <summary>A failure the window could not send went out after the
    /// service had sent a newer success: "down" for a backup that ran.</summary>
    [Fact]
    public void A_newer_ping_forgets_the_one_kept_by_the_window_and_by_the_service()
    {
        var address = Guid.NewGuid().ToString();
        var folders = MaintenanceRecords.Files().Select(f => Path.GetDirectoryName(f)!).ToList();
        foreach (var folder in folders)
            new PendingPings(Path.Combine(folder, PendingPings.FileName)).Keep(new() { Address = address, Suffix = "/fail", SinceUtc = DateTime.UtcNow, TriedUtc = DateTime.UtcNow });
        PendingPings.ForgetEverywhere(address);
        foreach (var folder in folders) Assert.False(new PendingPings(Path.Combine(folder, PendingPings.FileName)).Waits(address));
    }

    /// <summary>Two backups whose names make the same folder name were mounted
    /// in one folder: opening the second closed the first.</summary>
    [Fact]
    public void Two_backups_mounted_at_once_have_a_folder_each()
    {
        var root = Path.GetTempPath();
        var first = Backspace.Services.Platform.Unix.UnixSnapshotMountRegistry.FreeFolder(root, "photos/raw", []);
        Assert.Equal(Path.Combine(root, "photos-raw"), first);
        var second = Backspace.Services.Platform.Unix.UnixSnapshotMountRegistry.FreeFolder(root, "photos-raw", [first]);
        Assert.Equal(Path.Combine(root, "photos-raw (2)"), second);
        Assert.Equal(Path.Combine(root, "photos-raw (3)"), Backspace.Services.Platform.Unix.UnixSnapshotMountRegistry.FreeFolder(root, "photos:raw", [first, second]));
    }
}
