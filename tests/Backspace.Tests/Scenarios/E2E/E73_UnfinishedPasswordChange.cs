using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U292 (owner, 2 December 2026, "all go" for the password fix), with the
/// bundled restic. A storage password change that stopped after the
/// repository changed left the destination with the old password: every run
/// failed with "wrong password", and a restart did not help. Here the
/// repository has the new password while the destination still holds the
/// old one and the vault the copy of the new one, as after such a stop. The
/// next backup tries the copy, saves it as the password and succeeds. A copy
/// that does not open the repository changes nothing; a refused change
/// leaves no copy behind.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E73_UnfinishedPasswordChange : BackupE2EBase
{
    public E73_UnfinishedPasswordChange(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E73-unfinished-password-change";
    [AvaloniaFact] public async Task Run_E73() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        var source = ctx.MakeSource("docs", seed: 73, targetBytes: 100_000);
        var oldPassword = "old-" + Guid.NewGuid().ToString("N");
        var newPassword = "new-" + Guid.NewGuid().ToString("N");
        var reference = ServiceLocator.Secrets.PutNew("e73", oldPassword);
        var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repository"),
            Encrypted = true, StoragePasswordRef = reference };
        var backup = new Backup { Name = "Docs", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct)).Status);

        // A refused change (wrong current password) leaves no copy.
        var (refused, _) = await fixture.Engine.ChangeStoragePasswordAsync(destination, "default", "wrong-" + oldPassword, newPassword, ct);
        Assert.NotEqual(0, refused);
        Assert.False(ServiceLocator.Secrets.TryGet(reference + ResticEngine.PendingPasswordSuffix, out _));
        Assert.Equal(oldPassword, ServiceLocator.Secrets.Get(reference));

        // The change went through in the repository, then stopped before saving.
        var (changed, output) = await fixture.Engine.ChangeStoragePasswordAsync(destination, "default", oldPassword, newPassword, ct);
        Assert.True(changed == 0, output);
        ServiceLocator.Secrets.Set(reference, oldPassword);
        // Which one opens it now, as the destination's window asks (U463).
        Assert.True(await fixture.Engine.OpensWithAsync(destination, newPassword));
        Assert.False(await fixture.Engine.OpensWithAsync(destination, oldPassword));
        ServiceLocator.Secrets.Set(reference + ResticEngine.PendingPasswordSuffix, newPassword);

        // A copy that doesn't open it is left alone and changes nothing.
        ServiceLocator.Secrets.Set(reference + ResticEngine.PendingPasswordSuffix, "not-it");
        // The repository has the new password: the old one is refused, as before.
        await Assert.ThrowsAsync<EngineAuthFailedException>(() => fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct));
        Assert.Equal(oldPassword, ServiceLocator.Secrets.Get(reference));
        Assert.True(ServiceLocator.Secrets.TryGet(reference + ResticEngine.PendingPasswordSuffix, out var kept) && kept == "not-it");

        // Changed again with no backup in between (U463): with a copy that
        // opens nothing, both passwords are kept and nothing changes.
        var third = "third-" + Guid.NewGuid().ToString("N");
        var (stuck, why) = await fixture.Engine.ChangeStoragePasswordAsync(destination, "default", oldPassword, third, ct);
        Assert.Equal(1, stuck);
        Assert.Contains("both passwords are kept", why);
        Assert.Equal((oldPassword, "not-it"), (ServiceLocator.Secrets.Get(reference), ServiceLocator.Secrets.Get(reference + ResticEngine.PendingPasswordSuffix)));
        // With the right copy, the person still typing the old password: the
        // unfinished change is completed first, then this one. The copy, the
        // only password that opens the repository, was written over and lost.
        ServiceLocator.Secrets.Set(reference + ResticEngine.PendingPasswordSuffix, newPassword);
        var (again, said) = await fixture.Engine.ChangeStoragePasswordAsync(destination, "default", oldPassword, third, ct);
        Assert.True(again == 0, said);
        Assert.Equal(third, ServiceLocator.Secrets.Get(reference));
        Assert.False(ServiceLocator.Secrets.TryGet(reference + ResticEngine.PendingPasswordSuffix, out _));
        Assert.Equal(BackupRunStatus.Success, (await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct)).Status);
        // And back, for what follows.
        Assert.Equal(0, (await fixture.Engine.ChangeStoragePasswordAsync(destination, "default", third, newPassword, ct)).exitCode);
        ServiceLocator.Secrets.Set(reference, oldPassword);

        // The right copy: the next backup succeeds and keeps it as the password.
        ServiceLocator.Secrets.Set(reference + ResticEngine.PendingPasswordSuffix, newPassword);
        var recovered = await fixture.Engine.BackupPruneCheckAsync(backup, source, destination, "default", ct);
        Assert.True(recovered.Status == BackupRunStatus.Success, recovered.Summary);
        Assert.Equal(newPassword, ServiceLocator.Secrets.Get(reference));
        Assert.False(ServiceLocator.Secrets.TryGet(reference + ResticEngine.PendingPasswordSuffix, out _));
        ctx.Report.RecordNote("Unfinished password change",
            "With the repository on the new password and the destination still holding the old one: a wrong copy changed nothing (the backup failed as before); the right copy made the next backup succeed and became the destination's password. A refused change left no copy.");
    }
}
