using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Tests.TestHelpers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Screenshots;

/// <summary>
/// Renders the 13 PNGs used on the project website + README.
///
/// Conventions enforced here:
///   • Every shot of a navigable page (Backups / Destinations / Restore /
///     Logs / Settings) is captured INSIDE the full MainWindow so the
///     sidebar is always visible — the previous shots cropped to the
///     content pane only and read as "fragments of the app" rather than
///     "the whole app".
///   • Modal dialogs (Onboarding, editors) are captured standalone
///     because that's how the user actually sees them — a modal IS the
///     whole interface while it's open.
///   • Seed data is "small but plausible": 2-3 backups, 2-3 destinations,
///     mixed status, no PII-looking strings. The same seed is reused
///     across multiple shots so the demo feels continuous.
///   • The "running" shot is data-driven: we flip the card VM's
///     IsRunning + OverallPercent directly rather than spinning up a
///     real restic run. Avalonia's layout engine doesn't care whether
///     the bytes are moving — only whether the bound values claim they
///     are — so this produces the same visual as a real run captured at
///     the same instant, with no flake risk and no 5 GB scratch file.
///
/// Output: tests/Backspace.Tests/artifacts/screenshots/<NN>-<slug>.png.
/// The accompanying `scripts/regenerate-website-screenshots.ps1` copies
/// these 13 into `docs/screenshots/` for the website.
/// </summary>
public class WebsiteScreenshotTests : IDisposable
{
    // Logs are enumerated across backup names. A shared scratch root allowed
    // an earlier test's deletion transcript to become the selected demo run.
    private readonly Backspace.Tests.TestHelpers.TempWorkspace _workspace = new("website-screenshot");

    public WebsiteScreenshotTests() => BackgroundBackupViewModel.SetupOverride = () => new AdministratorAccessOn();
    public void Dispose() { BackgroundBackupViewModel.SetupOverride = null; _workspace.Dispose(); }

    // The website shows the recommended setup: administrator access on, so
    // files in use are included. The test host is not a portable copy.
    private sealed class AdministratorAccessOn : IBackgroundBackupSetup
    {
        public Task<BackgroundBackupStatus> InspectAsync() => Task.FromResult(new BackgroundBackupStatus(BackgroundBackupState.Ready,
            "Backups also run on schedule when nobody is signed in.", true));
        public Task ApplyAsync() => Task.CompletedTask;
    }
    private static readonly string OutputDir = ResolveOutputDir();

    // Window dimensions for full-shell shots. 1280×820 mirrors a typical
    // first-run window on a 1080p display — large enough that the
    // sidebar, the page content, and any health-summary callout fit
    // without scrolling, small enough that nothing inflates beyond a
    // realistic resting size.
    private const int ShellWidth  = 1280;
    private const int ShellHeight = 820;

    // ─── 1. Backups: backup running ──────────────────────────────────

    [AvaloniaFact]
    public async Task Shot_01_Backups_Running()
    {
        await SeedDemoConfig();
        // Flip one of the seeded backups into a "running" visual state
        // so the screenshot shows the progress bar + Running indicator.
        // We mutate the card VM after construction; the layout pass
        // picks the new values up on UpdateLayout below.
        CaptureMainWindow("01-backups-running", NavItem.Backups, vm =>
        {
            var card = vm.Backups.Cards.FirstOrDefault(c => c.Name == "code-and-projects");
            if (card is not null)
            {
                var started = new DateTime(2026, 11, 7, 9, 0, 0, DateTimeKind.Utc);
                card.SetRunning(started);
                card.UtcNow = () => started.AddMinutes(2).AddSeconds(30); // "Running · 2 min", the same in every render
                card.OverallPercent = 43;
                foreach (var source in card.Sources) source.PercentComplete = 43;
                card.CurrentPhaseLabel = "";
                card.ProgressDetail = "Backing up · 5,310 of 12,408 files checked (3.9 of 9.1 GB) · 1.2 GB of new data uploaded, 31 MB/s · 3m left";
            }
        });
    }

    // ─── 2. Backups: healthy overview ────────────────────────────────

    [AvaloniaFact]
    public async Task Shot_02_Backups_Overview()
    {
        await SeedDemoConfig();
        CaptureMainWindow("02-backups-overview", NavItem.Backups);
    }

    // ─── 3. Destinations: populated ──────────────────────────────────

    [AvaloniaFact]
    public async Task Shot_03_Destinations()
    {
        await SeedDemoConfig();
        CaptureMainWindow("03-destinations", NavItem.Destinations);
    }

    // ─── 4. Restore: pick a backup (step 1) ──────────────────────────

    [AvaloniaFact]
    public async Task Shot_04_Restore_Pick()
    {
        await SeedDemoConfig();
        CaptureMainWindow("04-restore-pick", NavItem.Restore);
    }

    // ─── 5. Restore: file picker (step 5) ────────────────────────────

    [AvaloniaFact]
    public async Task Shot_05_Restore_Files()
    {
        await SeedDemoConfig();
        CaptureMainWindow("05-restore-files", NavItem.Restore, vm =>
        {
            // Synthesize a minimal tree under the file-picker step so
            // the panel has visible content. The VM exposes the step
            // enum directly; jumping past PickBackup/PickRevision is
            // OK for a screenshot because we don't fire the wizard's
            // network/disk side-effects — just paint the step's layout.
            var rvm = vm.Restore;
            var backup = vm.Backups.Cards.FirstOrDefault()?.Snapshot;
            if (backup is not null)
            {
                rvm.SelectedBackup = backup;
            }
            rvm.CurrentStep = RestoreViewModel.Step.PickFiles;
            // Populate a few placeholder files so the column isn't empty.
            // The picker binds to FileTreeRoots; if it's null/empty the
            // panel shows its loading placeholder, which is the wrong
            // story for a marketing shot. Real users see a tree mirroring
            // their snapshot — we synthesize one here.
            SeedRestoreFilePicker(rvm);
        });
    }

    // ─── 6. Logs: populated activity log ─────────────────────────────

    [AvaloniaFact]
    public async Task Shot_06_Logs()
    {
        await SeedDemoConfig();
        SeedRunRecords();
        CaptureMainWindow("06-logs", NavItem.Logs);
    }

    // ─── 7. Settings: general ────────────────────────────────────────

    [AvaloniaFact]
    public async Task Shot_07_Settings()
    {
        await SeedDemoConfig();
        CaptureMainWindow("07-settings", NavItem.Settings);
    }

    [AvaloniaFact]
    public async Task Settings_screenshot_does_not_inherit_a_previous_restore_result()
    {
        await RestoreTestIsolation.ClearCompletedAsync(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs());
        // A file restore's result: test restores aren't listed in Restores (U205).
        var backup = new Backup { Name = "Previous test" };
        var previous = ServiceLocator.ActiveRestores.Begin(backup, new RestoreRequest
        {
            Backup = backup, SourcePath = @"C:Source", Destination = new Destination { Name = "Archive" }, StorageName = "default",
            Revision = 1, TargetPath = @"C:Restored",
        });
        ServiceLocator.ActiveRestores.End(previous, RestoreTerminalStatus.Success, null);
        Assert.Contains(previous, ServiceLocator.ActiveRestores.Sessions);
        try
        {
            await Shot_07_Settings();
            Assert.Empty(ServiceLocator.ActiveRestores.Sessions);
        }
        finally
        {
            await RestoreTestIsolation.ClearCompletedAsync(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs());
        }
    }

    // ─── 8-10. Onboarding wizard (standalone dialog, 3 steps) ────────

    [AvaloniaFact]
    public async Task Shot_08_Onboarding_Sources()
    {
        await SeedDemoConfig();
        var window = new OnboardingWindow(seed: null, isFirstBackup: true)
        {
            Width = 880, Height = 700,
        };
        // Step 1 with a couple of source chips already populated so the
        // chip area isn't empty.
        if (window.DataContext is OnboardingViewModel ovm)
        {
            ovm.SourceChips.Add(new SourceChipVm(@"C:\Users\me\Documents"));
            ovm.SourceChips.Add(new SourceChipVm(@"C:\Users\me\Pictures"));
        }
        CaptureWindow(window, "08-onboarding-sources");
    }

    [AvaloniaFact]
    public async Task Shot_09_Onboarding_Destination()
    {
        await SeedDemoConfig();
        var window = new OnboardingWindow(seed: null, isFirstBackup: true)
        {
            Width = 880, Height = 700,
        };
        if (window.DataContext is OnboardingViewModel ovm)
        {
            ovm.SourceChips.Add(new SourceChipVm(@"C:\Users\me\Documents"));
            ovm.CurrentStep = 2;
        }
        CaptureWindow(window, "09-onboarding-destination");
    }

    [AvaloniaFact]
    public async Task Shot_10_Onboarding_Schedule()
    {
        await SeedDemoConfig();
        var window = new OnboardingWindow(seed: null, isFirstBackup: true)
        {
            Width = 880, Height = 700,
        };
        if (window.DataContext is OnboardingViewModel ovm)
        {
            ovm.SourceChips.Add(new SourceChipVm(@"C:\Users\me\Documents"));
            ovm.CurrentStep = 3;
        }
        CaptureWindow(window, "10-onboarding-schedule");
    }

    // ─── 11. Destination editor (Dropbox / cloud variant) ────────────

    [AvaloniaFact]
    public async Task Shot_11_Destination_Editor_Dropbox()
    {
        await SeedDemoConfig();
        var vm = new DestinationEditorViewModel(
            new Destination { Kind = DestinationKind.DropboxAppScoped, Encrypted = true },
            isNew: false);
        var window = new DestinationEditorWindow
        {
            DataContext = vm, Width = 820, Height = 760,
        };
        CaptureWindow(window, "11-destination-editor-dropbox");
    }

    // ─── 11b. Destination editor (Local / external-drive variant) ───
    // Sibling of the Dropbox shot above. The tutorial branches at the
    // "pick a destination" step into local vs cloud; both branches need
    // their own visual so a reader landing on the website can see what
    // the simpler "just point at a folder" flow looks like compared to
    // the OAuth flow.

    [AvaloniaFact]
    public async Task Shot_11b_Destination_Editor_Local()
    {
        await SeedDemoConfig();
        var vm = new DestinationEditorViewModel(
            new Destination
            {
                Kind = DestinationKind.ExternalDrive,
                Name = "My Passport (external)",
                PathOrSubpath = @"M:\Backup\Backspace",
                Encrypted = true,
                ExpectedDriveLetter = "M:",
                ExpectedVolumeLabel = "My Passport",
            },
            isNew: false);
        var window = new DestinationEditorWindow
        {
            DataContext = vm, Width = 820, Height = 760,
        };
        CaptureWindow(window, "11b-destination-editor-local");
    }

    // ─── 12. Backup editor (advanced) ────────────────────────────────

    [AvaloniaFact]
    public async Task Shot_12_Backup_Editor()
    {
        await SeedDemoConfig();
        var cfg = ServiceLocator.Config.Current;
        var b = new Backup { Name = "documents", SourcePaths = { @"C:\Users\me\Documents" } };
        if (cfg.Destinations.Count >= 2)
        {
            b.Targets.Add(new BackupTarget { DestinationId = cfg.Destinations[0].Id, StorageName = "default" });
            b.Targets.Add(new BackupTarget { DestinationId = cfg.Destinations[1].Id, StorageName = "default" });
        }
        // The heading of a real edit: the name in a pill (U437).
        var vm = new BackupEditorViewModel(b, isNew: false) { Header = NamedTitle.For("Code_BackupEditor_EditName", b.Name) };
        var window = new BackupEditorWindow
        {
            DataContext = vm, Width = 1020, Height = 820,
        };
        CaptureWindow(window, "12-backup-editor");
    }

    // ─── seed helpers ────────────────────────────────────────────────

    /// <summary>
    /// Lays down a plausible demo configuration used across most shots:
    /// 2 destinations + 3 backups with mixed status. Names are kept
    /// generic on purpose (no real usernames or paths beyond the
    /// canonical `C:\Users\me\…`) so the screenshots don't pin to one
    /// person's workstation.
    /// </summary>
    private static async Task SeedDemoConfig()
    {
        await RestoreTestIsolation.ClearCompletedAsync(() => Avalonia.Threading.Dispatcher.UIThread.RunJobs());
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Backups.Clear();
            cfg.Destinations.Clear();
            cfg.Preferences = new() { Accent = AccentColor.Ocean };
            // Alphabetical, as an earlier test may have saved a moved order (U304).
            cfg.BackupsInSavedOrder = false;
            cfg.Logging = new();

            cfg.Destinations.Add(new Destination
            {
                Name = "Dropbox — personal",
                Kind = DestinationKind.DropboxAppScoped,
                PathOrSubpath = "primary-store",
                Encrypted = true,
            });
            cfg.Destinations.Add(new Destination
            {
                Name = "My Passport (external)",
                Kind = DestinationKind.ExternalDrive,
                PathOrSubpath = @"M:\Backup\Backspace",
                Encrypted = true,
                ExpectedDriveLetter = "M:",
                ExpectedVolumeLabel = "My Passport",
            });
            cfg.Destinations.Add(new Destination
            {
                Name = "Wasabi (cold copy)",
                Kind = DestinationKind.S3Compatible,
                S3Region = "us-east-1",
                S3Endpoint = "s3.wasabisys.com",
                S3Bucket = "me-backups",
                PathOrSubpath = "main",
                Encrypted = true,
            });

            var dropboxId  = cfg.Destinations[0].Id;
            var externalId = cfg.Destinations[1].Id;
            var s3Id       = cfg.Destinations[2].Id;

            cfg.Backups.Add(new Backup
            {
                Name = "documents",
                SourcePaths = { @"C:\Users\me\Documents", @"C:\Users\me\Pictures" },
                LastRunStatus = BackupRunStatus.Success,
                LastRunSummary = "284,510 files · 142.1 GB",
                LastRunEndUtc = NotMissed(2),
                Targets =
                {
                    new BackupTarget { DestinationId = dropboxId,  StorageName = "default" },
                    new BackupTarget { DestinationId = externalId, StorageName = "default" },
                },
                Threads = 4,
                UseVss  = true,
                KeepPolicy = "0:365 30:90 7:30 1:7",
                // PruneSchedule null = inline prune (model default).
                Checks =
                {
                    // After each backup, checked after the last one: the same
                    // health whatever the day and hour of the screenshots.
                    new BackupCheck { Kind = CheckKind.DataSample },
                    new BackupCheck { Kind = CheckKind.TestRestore },
                },
            });
            cfg.Backups.Add(new Backup
            {
                Name = "code-and-projects",
                SourcePaths = { @"C:\Users\me\Projects" },
                LastRunStatus = BackupRunStatus.Success,
                LastRunSummary = "12,408 files · 9.1 GB",
                LastRunEndUtc = NotMissed(19),
                Targets =
                {
                    new BackupTarget { DestinationId = dropboxId, StorageName = "default" },
                    new BackupTarget { DestinationId = s3Id,      StorageName = "default" },
                },
                Threads = 8,
                UseVss  = true,
                KeepPolicy = "0:365 30:90 7:30 1:7",
                // After each backup, and checked after the last one: never overdue,
                // whatever the day and hour the screenshots are taken (a weekly
                // check read "overdue" or "passed" depending on the clock).
                Checks = { new BackupCheck { Kind = CheckKind.Structure } },
            });
            cfg.Backups.Add(new Backup
            {
                Name = "music-library",
                SourcePaths = { @"D:\Music" },
                LastRunStatus = BackupRunStatus.Warning,
                LastRunSummary = "2 warnings (skipped: access denied)",
                LastRunEndUtc = DateTime.UtcNow.AddDays(-1).AddHours(-3),
                Targets =
                {
                    new BackupTarget { DestinationId = externalId, StorageName = "default" },
                },
                Threads = 2,
                UseVss  = true,
                KeepPolicy = "0:730 30:180 7:60",
            });
        });
        SeedCheckHistory();
    }

    /// <summary>A successful run this many hours ago, or just after the daily
    /// 20:00 run it would otherwise have missed: a missed run turns the tile
    /// orange (U265), so "19h ago" made code-and-projects orange or green
    /// depending on the hour the screenshots were taken.</summary>
    private static DateTime NotMissed(double hoursAgo)
    {
        var now = DateTime.UtcNow;
        var end = now.AddHours(-hoursAgo);
        return new BackupSchedule().MissedSlotUtc(end, now) is { } slot ? slot.AddMinutes(1) : end;
    }

    /// <summary>Recent passed checks for the demo backups, so their cards
    /// show their health as a real setup would (U237).</summary>
    private static void SeedCheckHistory()
    {
        var cfg = ServiceLocator.Config.Current;
        var now = DateTime.UtcNow;
        void Check(string backupName, CheckKind kind, CheckDepth depth, double daysAgo, string summary)
        {
            var backup = cfg.Backups.Single(b => b.Name == backupName);
            var check = backup.Checks.First(c => c.Kind == kind);
            var ended = now.AddDays(-daysAgo);
            var record = new RunRecord
            {
                BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Check, CheckId = check.Id, CheckKind = kind,
                StartedUtc = ended.AddMinutes(-8), EndedUtc = ended, Status = BackupRunStatus.Success, Summary = summary,
            };
            foreach (var target in backup.Targets)
            {
                var dest = cfg.Destinations.First(d => d.Id == target.DestinationId);
                record.Checks.Add(new BackupCheckResult { Depth = depth, Status = BackupRunStatus.Success, EndedUtc = ended,
                    TargetKey = target.DestinationId + "/" + target.StorageName, DestinationName = dest.Name, Summary = summary });
            }
            ServiceLocator.Logs.AppendRun(record);
        }
        Check("documents", CheckKind.TestRestore, CheckDepth.RestoreSample, 0.16, "Restore check (1% of files, at most 1 GiB) passed in 6m 12s.");
        Check("documents", CheckKind.DataSample, CheckDepth.SavedDataSample, 0.15, "Data check (1 GiB sample) passed in 8m 8s.");
        Check("code-and-projects", CheckKind.Structure, CheckDepth.RepositoryStructure, 0.85, "Structure check passed in 1m 40s.");
    }

    /// <summary>
    /// Add a handful of activity-log RunRecords so the Logs view has
    /// something to render. Real users accumulate hundreds; a half-dozen
    /// is enough to demonstrate the column layout (badge / backup / when /
    /// summary / actions) without sprawling beyond the visible area.
    /// </summary>
    private static void SeedRunRecords()
    {
        var store = ServiceLocator.Logs;
        var now = DateTime.UtcNow;
        // Seed real transcript files as well as history records: selecting
        // a completed sample run should never produce a blank console.
        var transcriptDir = Path.Combine(Path.GetTempPath(), "backspace-website-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(transcriptDir);
        void AppendSample(RunRecord record)
        {
            record.BackupId = ServiceLocator.Config.Current.Backups.Single(b => b.Name == record.BackupName).Id;
            record.LogPath = Path.Combine(transcriptDir, record.Id + ".log");
            // The format a real run log has (U176): header block, stamped
            // engine lines with section markers, outcome block.
            var t = record.StartedUtc;
            var dest = "Dropbox - Backspace";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("--- Backspace cell log ---").AppendLine($"backup        : {record.BackupName}")
              .AppendLine($"source        : C:\\Users\\sam\\{record.BackupName}").AppendLine($"destination   : {dest} (Dropbox)")
              .AppendLine("storage-name  : default").AppendLine($"started (UTC) : {t:o}").AppendLine();
            void L(int s, string line) => sb.AppendLine(global::Backspace.Services.LogLineStamp.Stamp(line, t.AddSeconds(s)));
            L(0, global::Backspace.Services.LogSection.Line(record.BackupName, "backup", dest));
            L(0, $"[orchestrator] attempt 1 starting at {t:o}");
            L(1, $"[setup] Previous backup to «{dest}»: {t.AddDays(-1).ToLocalTime():yyyy-MM-dd HH:mm}, snapshot 7ee22f0f. Only changes are sent.");
            L(1, "[setup] 41 exclusion rules loaded; files kept only in the cloud are skipped.");
            L(1, "[setup] Shadow copy on: open and locked files are read from a snapshot of the drive.");
            // The same totals and time as the run's own summary.
            for (var i = 0; i < 8; i++)
                L(5 + i * 60, System.FormattableString.Invariant(
                    $"[progress] {i * 12.5:0.0}% · Backing up · {i * 1_551:N0} of ~12,408 files checked (~9.1 GB) · {i * 126} MB of new data uploaded, 2.1 MB/s · {8 - i} min left"));
            if (record.Status == BackupRunStatus.Warning)
            {
                L(330, "[restic] 20:05:30.000Z\twarn\tbackup finished: exit code 3 (some source data could not be read) after 5m 30s");
                L(330, @"[skip] Couldn't read C:\Users\sam\Music\iTunes Library.itl: access denied");
                L(330, "[restic] {\"item\":\"C:\\\\Users\\\\sam\\\\Music\\\\iTunes Library.itl\",\"during\":\"archival\",\"message\":\"access denied\"}");
            }
            L(492, $"[recap] Backup complete: {record.Summary} · snapshot 4bd48ee6");
            L(493, "[backspace] 3 online-only files skipped: kept only in the cloud, not downloaded and not in this backup");
            L(500, global::Backspace.Services.LogSection.Line(record.BackupName, "cleanup", dest));
            L(520, "[cleanup] 1 old backup removed · 212 MB freed in the storage");
            sb.AppendLine().AppendLine("--- cell outcome ---").AppendLine($"status        : {record.Status}").AppendLine("attempts      : 1")
              .AppendLine($"summary       : Backup result: STATUS_{record.Status.ToString().ToUpperInvariant()}.")
              .AppendLine($"ended (UTC)   : {record.EndedUtc:o}");
            File.WriteAllText(record.LogPath, sb.ToString());
            store.AppendRun(record);
        }
            AppendSample(new RunRecord
            {
                BackupName = "documents",
                Status = BackupRunStatus.Success,
                StartedUtc = now.AddHours(-2).AddMinutes(-22),
                EndedUtc   = now.AddHours(-2),
                Summary  = "284,510 files · 142.1 GB · 21m 09s",
                Kind     = RunKind.Backup,
            });
            AppendSample(new RunRecord
            {
                BackupName = "code-and-projects",
                Status = BackupRunStatus.Success,
                StartedUtc = now.AddHours(-19).AddMinutes(-9),
                EndedUtc   = now.AddHours(-19),
                Summary  = "12,408 files · 9.1 GB · 8m 12s",
                Kind     = RunKind.Backup,
            });
            AppendSample(new RunRecord
            {
                BackupName = "music-library",
                Status = BackupRunStatus.Warning,
                StartedUtc = now.AddDays(-1).AddHours(-3).AddMinutes(-4),
                EndedUtc   = now.AddDays(-1).AddHours(-3),
                Summary  = "2 warnings (skipped: access denied)",
                Kind     = RunKind.Backup,
            });
            AppendSample(new RunRecord
            {
                BackupName = "documents",
                Status = BackupRunStatus.Success,
                StartedUtc = now.AddDays(-1).AddHours(-2).AddMinutes(-6),
                EndedUtc   = now.AddDays(-1).AddHours(-2),
                Summary  = "12,402 files · 8.7 GB · 5m 41s",
                Kind     = RunKind.Backup,
            });
            AppendSample(new RunRecord
            {
                BackupName = "code-and-projects",
                Status = BackupRunStatus.Success,
                StartedUtc = now.AddDays(-2).AddHours(-19).AddMinutes(-19),
                EndedUtc   = now.AddDays(-2).AddHours(-19),
                Summary  = "284,201 files · 141.9 GB · 19m 47s",
                Kind     = RunKind.Backup,
            });
    }

    /// <summary>
    /// Populate the restore wizard's PickFiles list so the panel renders
    /// real-looking rows instead of the "0 files selected" empty box.
    /// Uses the public AllFiles/FilteredFiles collections exposed by
    /// <see cref="RestoreViewModel"/>; both are bound by the view so the
    /// painted result matches what a real snapshot listing produces.
    /// </summary>
    private static void SeedRestoreFilePicker(RestoreViewModel rvm)
    {
        // A short, plausible list of files under the Documents source —
        // mixed types and sizes so the row layout (icon / path / size /
        // modified) shows variation.
        var now = DateTime.UtcNow;
        var samples = new[]
        {
            new RevisionFile(@"Documents/Letters/2026-tax-return.pdf",       814_212,         now.AddHours(-4)),
            new RevisionFile(@"Documents/Letters/lease-signed.pdf",          1_117_403,       now.AddDays(-3)),
            new RevisionFile(@"Documents/Photos/2026/01-trip/IMG_2143.jpg",  4_812_004,       now.AddDays(-7)),
            new RevisionFile(@"Documents/Photos/2026/01-trip/IMG_2151.jpg",  5_321_874,       now.AddDays(-7)),
            new RevisionFile(@"Documents/Photos/2026/01-trip/IMG_2168.jpg",  4_944_018,       now.AddDays(-7)),
            new RevisionFile(@"Documents/Projects/website/index.html",       17_402,          now.AddDays(-1)),
            new RevisionFile(@"Documents/Projects/website/styles.css",       8_201,           now.AddDays(-1)),
            new RevisionFile(@"Documents/Projects/website/scripts/app.js",   42_018,          now.AddDays(-2)),
            new RevisionFile(@"Documents/notes/ideas.md",                    3_204,           now.AddHours(-22)),
            new RevisionFile(@"Documents/notes/reading-list.md",             1_876,           now.AddDays(-5)),
            new RevisionFile(@"Documents/work/Q1-plan.docx",                 132_410,         now.AddDays(-2)),
            new RevisionFile(@"Documents/work/proposal-final.docx",          218_004,         now.AddDays(-9)),
        };
        // Shown as the revision's tree (U405): Letters open and ticked,
        // one photo ticked in its folder.
        var tree = rvm.ShowTree(samples.Select(f => new RevisionTreeNode(f.Path, false, f.SizeBytes, f.ModifiedUtc)));
        Assert.True(tree.RevealAsync("Documents/Letters/lease-signed.pdf").IsCompletedSuccessfully);
        Assert.True(tree.RevealAsync("Documents/Photos/2026/01-trip/IMG_2143.jpg").IsCompletedSuccessfully);
        tree.Ticks.SetMany(new[] { "Documents/Letters", "Documents/Photos/2026/01-trip/IMG_2143.jpg" }, true);
        tree.SelectedRow = null;
        rvm.TotalFiles = samples.Length;
        Assert.Equal(3, rvm.SelectedFilesCount);
        Assert.Equal(samples[0].SizeBytes + samples[1].SizeBytes + samples[2].SizeBytes, rvm.SelectedFilesBytes);
    }

    // ─── rendering plumbing ──────────────────────────────────────────

    /// <summary>
    /// Builds the full main shell, points its nav at <paramref name="nav"/>,
    /// runs an optional VM mutator, then snapshots the window to PNG.
    /// </summary>
    private static void CaptureMainWindow(
        string name,
        NavItem nav,
        Action<MainWindowViewModel>? mutate = null)
    {
        var vm = new MainWindowViewModel();
        vm.SelectedNav = nav; // also flips CurrentPage

        // Force the Backups page to refresh so its Cards are constructed
        // from the seed data we wrote before this call. The VM listens
        // for Config.Changed, but the change happens before the VM
        // subscribed (during the seed update), so an explicit refresh
        // is needed for the first paint.
        vm.Backups.Refresh();

        // Apply the per-shot mutator AFTER refresh so e.g. a SetRunning()
        // call lands on the freshly-constructed card.
        mutate?.Invoke(vm);

        var window = new MainWindow
        {
            DataContext = vm,
            Width  = ShellWidth,
            Height = ShellHeight,
        };
        CaptureWindow(window, name);
    }

    private static void CaptureWindow(Window window, string name)
    {
        (Avalonia.Application.Current as App)?.ApplyAccentFromConfig(); // as the app does when it starts (U446)
        window.Show();
        try
        {
            // Two layout passes — Avalonia's headless host occasionally
            // settles a binding only on the second pass when a property
            // changes during the first pass (running-state Override).
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            ScreenshotDiffTests.SettleInitialTransitions(window);
            ScreenshotDiffTests.FreezeDemoScheduleLabels(window);

            if (window.DataContext is MainWindowViewModel { SelectedNav: NavItem.Logs } main)
            {
                var deadline = DateTime.UtcNow.AddSeconds(4 * TestHelpers.TestTime.Slowness);
                while (!main.Logs.DisplayText.Contains("[recap] Backup complete") && DateTime.UtcNow < deadline)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    System.Threading.Thread.Sleep(10);
                }
                Assert.True(main.Logs.DisplayText.Contains("[recap] Backup complete"), $"The log was not shown: backup {main.Logs.SelectedBackup}, history {(main.Logs.LoadingHistory ? "still read" : main.Logs.History.Count + " runs")}, run {main.Logs.SelectedRun?.Id ?? "none"}, text \"{main.Logs.DisplayText}\".");
                window.UpdateLayout();
            }

            Directory.CreateDirectory(OutputDir);
            var path = Path.Combine(OutputDir, $"{name}.png");

            var size = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(window.Bounds.Width)),
                Math.Max(1, (int)Math.Ceiling(window.Bounds.Height)));
            using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
            bitmap.Render(window);
            ScreenshotDiffTests.SaveAndVerify(bitmap, path);
        }
        finally
        {
            // Failure-safe: a render/save throw must not leak the window
            // into the shared session. Closing also disposes the shell's
            // VM via MainWindow.OnClosed (tests set App.QuitRequested so
            // the hide-to-tray branch can't cancel the close).
            window.Close();
            (window.DataContext as IDisposable)?.Dispose();
        }
    }

    private static string ResolveOutputDir()
    {
        var asmDir = Path.GetDirectoryName(typeof(WebsiteScreenshotTests).Assembly.Location)!;
        var dir = new DirectoryInfo(asmDir);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Backspace.Tests.csproj")))
            dir = dir.Parent;
        var root = dir?.FullName ?? asmDir;
        return Path.Combine(root, "artifacts", "screenshots");
    }
}
