using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// A backup the engine ends with a warning keeps the reason in its run
/// record (found with U195: a backup without a shadow copy read "Warning" in
/// its history, the email and <c>--history</c> with no reason anywhere).
/// The real engine backs up; the proxy only adds the warning a shadow copy
/// refused without administrator access gives.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E81_RunWarningsKept : BackupE2EBase
{
    public E81_RunWarningsKept(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E81-run-warnings-kept";
    [AvaloniaFact] public async Task Run_E81() => await Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestHelpers.TestTime.Deadline(TimeSpan.FromMinutes(4));
        var destination = new Destination
        {
            Name = "Warning repository", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repository"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e81", Guid.NewGuid().ToString("N")),
        };
        var source = Path.Combine(ctx.SourcesDir, "documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "letter.txt"), "kept");
        var backup = new Backup
        {
            Name = "Warned backup", UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false,
            PruneSchedule = new(), CheckSchedule = new(), Checks = [],
            SourcePaths = { source },
            Targets = { new() { DestinationId = destination.Id } },
        };
        ServiceLocator.Config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination); });

        var proxy = DispatchProxy.Create<IBackupEngine, AddsAWarning>();
        ((AddsAWarning)(object)proxy).Inner = fixture.Engine;
        var orchestrator = new BackupOrchestrator(ServiceLocator.Config, ServiceLocator.Secrets, proxy, ServiceLocator.Logs,
            new HealthcheckService(ServiceLocator.Config, ServiceLocator.Secrets),
            new MailService(ServiceLocator.Config, ServiceLocator.Secrets),
            new NotificationService(ServiceLocator.Config), new BackupProgressService());

        var run = await orchestrator.RunBackupAsync(backup, deadline.Token);
        Assert.Equal(BackupRunStatus.Warning, run.Status);
        var expected = $"[{source} → {destination.Name}] {AddsAWarning.Reason}";
        Assert.Equal(expected, Assert.Single(run.Warnings));
        // Saved: the history read back says why, as --history prints it.
        var saved = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Single(r => r.Id == run.Id);
        Assert.Equal(expected, Assert.Single(saved.Warnings));
        Assert.Contains("1 warning", saved.Summary);
        // And a clean part adds none (the negative case).
        ((AddsAWarning)(object)proxy).Warn = false;
        var clean = await orchestrator.RunBackupAsync(backup, deadline.Token);
        Assert.Equal(BackupRunStatus.Success, clean.Status);
        Assert.Empty(clean.Warnings);

        ctx.Report.RecordNote("The reason is kept",
            $"A backup the engine ended with a warning: the run's status is {run.Status}, its summary reads \"{saved.Summary}\" and its saved warning reads \"{saved.Warnings[0]}\". The next, clean run has no warning.");
        ctx.Report.RecordNote("Scope of this proof",
            "Real restic backs up to a local encrypted repository; only the warning is added by the proxy, as the shadow copy policy adds it. " +
            "This does not take a real shadow copy or refuse one: VssElevationTests cover which warning applies.");
    }

    public class AddsAWarning : DispatchProxy
    {
        public const string Reason = "Files other apps had open may have been skipped (no shadow copy).";
        public IBackupEngine Inner { get; set; } = null!;
        public bool Warn { get; set; } = true;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(Inner, args);
            return method.Name == nameof(IBackupEngine.BackupPruneCheckAsync) ? WithWarning((Task<RunRecord>)result!) : result;
        }
        private async Task<RunRecord> WithWarning(Task<RunRecord> actual)
        {
            var record = await actual;
            if (Warn && record.Status == BackupRunStatus.Success)
            {
                record.Status = BackupRunStatus.Warning;
                record.Warnings.Add(Reason);
            }
            return record;
        }
    }
}
