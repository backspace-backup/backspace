using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// UUID validation lives on the BackupEditor VM so a typo in the
/// Healthchecks.io UUID gets caught at Save time instead of producing
/// silent ping failures every run. The shape check is enough — we don't
/// hit the network from tests.
/// </summary>
public class BackupEditorHealthcheckTests
{
    [Fact]
    public void ValidateForm_acceptsBlankUuid()
    {
        ResetConfig();
        using var vm = NewVmWithRequiredsFilled();
        vm.HealthcheckId = "";
        Assert.True(vm.ValidateForm());
        Assert.Null(vm.HealthcheckIdError);
    }

    [Fact]
    public void ValidateForm_acceptsValidUuid()
    {
        ResetConfig();
        using var vm = NewVmWithRequiredsFilled();
        vm.HealthcheckId = "11111111-2222-3333-4444-555555555555";
        Assert.True(vm.ValidateForm());
        Assert.Null(vm.HealthcheckIdError);
    }

    [Fact]
    public void ValidateForm_rejectsMalformedUuid_andSurfacesPerFieldError()
    {
        ResetConfig();
        using var vm = NewVmWithRequiredsFilled();
        vm.HealthcheckId = "not-a-uuid";

        Assert.False(vm.ValidateForm());
        Assert.NotNull(vm.HealthcheckIdError);
        Assert.True(vm.HasAnyError);
    }

    /// <summary>U438: midnight was taken for "no time set": a backup or cleanup
    /// at 00:00 showed 20:00 or 03:00 when its settings were opened, and saving
    /// anything there moved it.</summary>
    [Fact]
    public void A_backup_and_a_cleanup_at_midnight_stay_at_midnight()
    {
        ResetConfig();
        var destination = new Destination { Kind = DestinationKind.LocalFolder, PathOrSubpath = @"C:\dest", Name = "L" };
        ServiceLocator.Config.Update(c => c.Destinations.Add(destination));
        var backup = new Backup
        {
            Name = "At midnight", SourcePaths = { @"C:\src" }, UseVss = false, VssDisabledAcknowledged = true,
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = System.TimeSpan.Zero },
            PruneSchedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, TimeOfDay = System.TimeSpan.Zero },
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } },
        };
        using var vm = new BackupEditorViewModel(backup, isNew: false);
        Assert.Equal(System.TimeSpan.Zero, vm.TimeOfDay);
        Assert.Equal(System.TimeSpan.Zero, vm.PruneTimeOfDay);
        var saved = vm.Save();
        Assert.NotNull(saved);
        Assert.Equal(System.TimeSpan.Zero, saved.Schedule.TimeOfDay);
        Assert.Equal(System.TimeSpan.Zero, saved.PruneSchedule!.TimeOfDay);
    }

    /// <summary>U463: with the key removed from Settings (or no network), a
    /// backup that has its check couldn't be saved at all, not even its time.
    /// An ID typed now is still verified first.</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async System.Threading.Tasks.Task A_backup_keeps_its_check_and_can_be_changed_without_the_key()
    {
        ResetConfig();
        var destination = new Destination { Kind = DestinationKind.LocalFolder, PathOrSubpath = @"C:\dest", Name = "L" };
        const string uuid = "11111111-2222-3333-4444-555555555555", ping = "https://hc-ping.com/11111111-2222-3333-4444-555555555555";
        var backup = new Backup
        {
            Name = "With a check", SourcePaths = { @"C:\src" }, UseVss = false, VssDisabledAcknowledged = true, HealthcheckId = uuid, HealthcheckPingUrl = ping,
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = System.TimeSpan.FromHours(20) },
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } },
        };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); c.Monitoring.HealthchecksApiKeyRef = null; });
        try
        {
            using var vm = new BackupEditorViewModel(backup, isNew: false);
            vm.TimeOfDay = System.TimeSpan.FromHours(7);
            var saved = await vm.SaveAsync(default);
            Assert.True(saved is not null, vm.SummaryError);
            Assert.Equal((System.TimeSpan.FromHours(7), uuid, ping), (saved.Schedule.TimeOfDay, saved.HealthcheckId, saved.HealthcheckPingUrl));

            using var other = new BackupEditorViewModel(backup, isNew: false);
            other.HealthcheckId = "99999999-2222-3333-4444-555555555555";
            Assert.Null(await other.SaveAsync(default));
            Assert.NotNull(other.HealthcheckIdError);
        }
        finally { ServiceLocator.Config.Update(c => { c.Backups.RemoveAll(b => b.Id == backup.Id); c.Destinations.RemoveAll(d => d.Id == destination.Id); }); }
    }

    /// <summary>U438: on Linux, Photos and photos are two folders. Saving a
    /// backup of both kept only the first.</summary>
    [Fact]
    public void Two_sources_differing_only_by_case_are_two_on_Linux_and_one_elsewhere()
    {
        ResetConfig();
        using var vm = NewVmWithRequiredsFilled();
        vm.Name = "Case";
        vm.SourcePaths.Clear();
        vm.SourcePaths.Add("/home/bob/Photos");
        vm.SourcePaths.Add("/home/bob/photos");
        Assert.Equal(System.OperatingSystem.IsLinux() ? 2 : 1, vm.Save()!.SourcePaths.Count);
    }

    private static BackupEditorViewModel NewVmWithRequiredsFilled()
    {
        var vm = new BackupEditorViewModel(new Backup(), isNew: true);
        vm.SourcePaths.Add(@"C:\src");
        // Avoid TargetsError by attaching one — won't be used in validate-only.
        vm.Targets.Add(new TargetRow(
            new Destination { Kind = DestinationKind.LocalFolder, PathOrSubpath = @"C:\dest", Name = "L" },
            "default", null));
        return vm;
    }

    private static void ResetConfig()
    {
        // ServiceLocator is initialized once globally for the test run by
        // the harness fixtures; here we just make sure the in-memory
        // backups list won't trip the "name unique" check. No-op if
        // already empty.
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Backups.Clear();
            cfg.Destinations.Clear();
        });
    }
}
