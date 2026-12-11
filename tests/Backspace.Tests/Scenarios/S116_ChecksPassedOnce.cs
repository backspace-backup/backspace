using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U283 (owner, 28 November 2026: "For local_dropbox, Backup health is green
/// but the restore check hasn't run yet. Isn't it misleading? ... Neutral
/// until all checks passed once? And warning if not passed after 24h (after
/// the very first backup completed)?"; "1-3 OK. For 4, we should make the 72
/// hours configurable in settings (configurable in days, not hours)").
/// local_dropbox as it is today: its data check passed after its first
/// backup, its restore check has not run: neutral. photos, the same a day
/// later: orange, and the banner says why. music, every check passed: green.
/// Then Settings › Longest run, in days.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S116_ChecksPassedOnce : ScenarioBase
{
    protected override string ScenarioName => "S116-checks-passed-once";

    [AvaloniaFact] public async Task Run_S116() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        // Monthly checks run on the 1st: an hour from now, so on the 1st and
        // 2nd of a month the last slot is never after the checks made 20h ago
        // (at 21:00 this scenario failed on 2 December 2026).
        var checkTime = TimeSpan.FromMinutes(Math.Floor((DateTime.Now.TimeOfDay + TimeSpan.FromHours(1)).TotalMinutes % (24 * 60)));
        var drive = new Destination { Name = "My Passport", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("passport") };
        Backup Make(string name, double firstBackupHoursAgo)
        {
            var b = new Backup { Name = name, SourcePaths = { ctx.MakeSource(name, targetBytes: 4096) }, Schedule = TestSchedules.DueInAnHour(),
                CreatedUtc = now.AddDays(-25), LastRunStatus = BackupRunStatus.Success, LastRunStartUtc = now.AddHours(-firstBackupHoursAgo).AddMinutes(-63),
                LastRunEndUtc = now.AddHours(-firstBackupHoursAgo), LastSuccessUtc = now.AddHours(-firstBackupHoursAgo),
                LastRunSummary = "274.18 GB uploaded · 459336 new / 0 mod / 0 rem · in 1h 3m",
                Checks = { new BackupCheck { Kind = CheckKind.DataSample, MaximumBytes = BackupCheck.OneGiB, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly, TimeOfDay = checkTime } },
                           new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 1, MaximumBytes = BackupCheck.OneGiB, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly, TimeOfDay = checkTime } } } };
            b.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
            return b;
        }
        var fresh = Make("local_dropbox", 8.5);
        var late = Make("photos", 20);
        var done = Make("music", 20);
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(drive); cfg.Backups.Add(fresh); cfg.Backups.Add(late); cfg.Backups.Add(done); });
        foreach (var b in new[] { fresh, late, done })
        {
            var first = b.LastRunEndUtc!.Value;
            ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = b.Id, BackupName = b.Name, Kind = RunKind.Backup, StartedUtc = first.AddMinutes(-63), EndedUtc = first,
                Status = BackupRunStatus.Success, Summary = b.LastRunSummary! });
            ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = b.Id, BackupName = b.Name, Kind = RunKind.Check, CheckKind = CheckKind.DataSample,
                CheckId = b.Checks[0].Id, StartedUtc = first, EndedUtc = first.AddSeconds(39), Status = BackupRunStatus.Success, Summary = "«My Passport»: no errors were found" });
        }
        // photos: a day and more later, still no restore check (its drive was away).
        ServiceLocator.Config.Update(cfg => cfg.Backups.Single(b => b.Id == late.Id).LastRunEndUtc = now.AddHours(-20));
        // music: its restore check passed too.
        ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = done.Id, BackupName = done.Name, Kind = RunKind.Check, CheckKind = CheckKind.TestRestore,
            CheckId = done.Checks[1].Id, StartedUtc = now.AddHours(-19), EndedUtc = now.AddHours(-18.5), Status = BackupRunStatus.Success,
            Summary = "Restore check (1% of files)\n«My Passport»: rev 1 · 4,593 files recovered successfully." });
        // photos' first backup was more than a day ago.
        var photosFirst = now.AddHours(-30);
        ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = late.Id, BackupName = late.Name, Kind = RunKind.Backup, StartedUtc = photosFirst.AddMinutes(-40), EndedUtc = photosFirst,
            Status = BackupRunStatus.Success, Summary = "12.5 GB uploaded · 2104 new / 0 mod / 0 rem · in 40m" });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 1020, DataContext = main });
        var backups = host.GetVisualDescendants().OfType<BackupsView>().Single();
        var vm = (BackupsViewModel)backups.DataContext!;
        BackupCardViewModel Card(Backup b) => vm.Cards.Single(c => c.Id == b.Id);
        await Task.WhenAll(vm.Cards.Select(c => c.CheckHistoryRead)).WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 100 && vm.Cards.Any(c => c.VerifyClass == "loading"); i++) await ctx.Driver.PumpAsync(30);
        await ctx.Driver.PumpAsync(200);

        Assert.Equal(("Restore check not run yet", "never"), (Card(fresh).VerifyLabel, Card(fresh).VerifyClass));
        Assert.Equal(("Restore check not run yet", "stale"), (Card(late).VerifyLabel, Card(late).VerifyClass));
        Assert.True(Card(done).VerifyClass == "ok", Card(done).VerifyLabel + " / " + Card(done).VerifyDetails);
        Assert.Equal("1 backup needs attention", vm.HealthHeadline);

        var view = host.GetVisualDescendants().OfType<BackupCard>().Single(v => v.DataContext == Card(fresh));
        var line = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Card(fresh).VerifyLabel && t.IsEffectivelyVisible);
        ToolTip.SetIsOpen(line, true);
        await ctx.Driver.PumpAsync(300);
        ctx.Snapshot(host, "checks-passed-once",
            "local_dropbox (first backup 8h ago, data check passed, restore check not run): neutral 'Restore check not run yet', hover open. photos (first backup 30h ago, restore check still not run): orange, the banner says 1 backup needs attention. music (both checks passed): green.");
        ToolTip.SetIsOpen(line, false);

        // Settings › Longest run, in days.
        main.SelectedNav = NavItem.Settings;
        await ctx.Driver.PumpAsync(300);
        var settings = host.GetVisualDescendants().OfType<SettingsView>().Single();
        var section = settings.FindControl<Expander>("LongestRunSection")!;
        section.IsExpanded = true;
        await ctx.Driver.PumpAsync(200);
        section.BringIntoView();
        await ctx.Driver.PumpAsync(200);
        var field = settings.FindControl<NumericUpDown>("LongestRunDaysField")!;
        Assert.Equal(7m, field.Value); // the default (U372)
        Assert.Equal(365m, field.Maximum);
        ctx.Snapshot(host, "longest run default",
            "Settings › Longest run as a new setup has it: 7 days (U372), with \"7 days unless you change it\".");
        field.Value = 30;
        await ctx.Driver.PumpAsync(800);
        Assert.Equal(30, ServiceLocator.Config.Current.Limits.LongestRunDays);
        Assert.Equal(TimeSpan.FromDays(30), ServiceLocator.Config.Current.Limits.LongestRun);
        ctx.Snapshot(host, "longest-run-setting",
            "Settings › Longest run: a scheduled backup or check still running after this many days is stopped; set to 30 days.");
        ServiceLocator.Config.Update(cfg => cfg.Limits.LongestRunDays = BackupLimits.DefaultLongestRunDays);
    }
}
