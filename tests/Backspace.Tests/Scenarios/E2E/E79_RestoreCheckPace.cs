using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>U373: a full restore check of many small files. Each restic run
/// recovers up to 4,096 files here (16,384 in the app since U408), the next batch is recovered while the one
/// before it is compared, and the card's time left is the whole check's.
/// An 80,910-file check on OneDrive restarted restic every 1,024 files and
/// said "about 9s left" for an hour and a half.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class E79_RestoreCheckPace : BackupE2EBase
{
    public E79_RestoreCheckPace(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E79-restore-check-pace";
    [AvaloniaFact] public Task Run_E79() => Run();

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var source = Path.Combine(ctx.SourcesDir, "Project files");
        var random = new Random(79373); var bytes = new byte[24_000];
        const int count = 10_000;
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(source, "folder-" + i % 100, $"file-{i:00000}.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            random.NextBytes(bytes); File.WriteAllBytes(path, bytes.AsSpan(0, 1_000 + i * 37 % 23_000).ToArray());
        }
        var destination = new Destination { Name = "Local test archive", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ctx.MakeLocalDestination("repo"), Encrypted = true,
            StoragePasswordRef = ServiceLocator.Secrets.PutNew("e79", Guid.NewGuid().ToString("N")) };
        var backup = new Backup { Name = "Project files", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        Assert.Equal(BackupRunStatus.Success, (await ServiceLocator.Orchestrator.RunBackupAsync(backup, CancellationToken.None)).Status);
        // The backup's own limit slows the check's reads (restic's
        // --limit-download), so it lasts long enough to measure its pace.
        ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).BandwidthLimitKBps = 2000);
        backup = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);

        using var vm = new MainWindowViewModel();
        var main = ctx.Driver.Show(new MainWindow { DataContext = vm, Width = 1100, Height = 800 });
        vm.SelectedNav = NavItem.Backups; await ctx.Driver.PumpAsync(200);
        // What happened when: each restic run starting, each batch compared.
        var lines = new ConcurrentQueue<string>();
        var events = new ConcurrentQueue<(long Tick, string What)>();
        void Line(string line) { if (line.Contains("restore check batch:", StringComparison.Ordinal)) { lines.Enqueue(line); events.Enqueue((Environment.TickCount64, "compared")); } }
        void Restic(System.Collections.Generic.IReadOnlyList<string> arguments, System.Collections.Generic.IReadOnlyList<string>? includes) => events.Enqueue((Environment.TickCount64, "restic"));
        var engine = (ResticEngine)ServiceLocator.Engine;
        ServiceLocator.Engine.LineWritten += Line;
        engine.RestoreStarted += Restic;
        ActiveRestoreSession? running = null;
        var batchFiles = BackupVerifier.MaxFilesPerBatch;
        BackupVerifier.MaxFilesPerBatch = 4096;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var started = DateTime.UtcNow;
            var session = ServiceLocator.TestRestores.Start(backup, new TestRestoreOptions(Full: true, CompareOriginals: true));
            running = session;
            var card = vm.Backups.Cards.Single(c => c.Id == backup.Id);
            // The whole check's time left, once its pace is known (a minute).
            var shown = false;
            TimeSpan left = default, pace = default;
            while (session.IsRunning && !shown)
            {
                await Task.Delay(200, deadline.Token); ctx.Driver.Pump();
                if (session.CheckTimeLeft is not { } l || !Regex.IsMatch(card.RunningActivityStep, @" · (about \S+( \S+)?|under a minute) left$")) continue;
                // The whole check at its pace so far: what is left of all the
                // work, at the time the work done took. The batch's own time
                // left (the old label) is far shorter while batches remain.
                var done = session.WorkDone;
                if (done <= 0 || done >= 1) continue;
                left = l; pace = (DateTime.UtcNow - started) * ((1 - done) / done);
                shown = true;
            }
            Assert.True(shown, $"The check ended ({session.Status}) before its time left was shown; its step was: {card.RunningActivityStep}");
            Assert.InRange(left.TotalSeconds, pace.TotalSeconds / 4, pace.TotalSeconds * 4);
            main.UpdateLayout(); ctx.Driver.Pump();
            ctx.Snapshot(main, "whole-check-time-left", "A full restore check of 10,000 files under way: the card's step ends with the time the whole check still needs ("
                + card.RunningActivityStep + "), measured at its pace so far, not the seconds left in the batch being downloaded.");
            await session.Completion.WaitAsync(deadline.Token);
            var elapsed = DateTime.UtcNow - started;
            Assert.True(session.Status == RestoreTerminalStatus.Success, $"{session.Status}: {session.ErrorMessage ?? session.Detail}");
            var outcome = session.VerificationOutcome!;
            Assert.True(outcome.OverallPass, outcome.Summary);
            Assert.Equal(count, outcome.Files.Count(f => f.Status == FileVerifyStatus.OK));
            // Three restic runs for 10,000 files (was ten), each named in the log.
            var batches = lines.ToArray();
            Output.WriteLine(string.Join("\n", batches));
            Assert.Equal(new[] { 4096, 4096, 1808 }, batches.Select(l => int.Parse(Regex.Match(l, @"batch: ([\d,]+) files").Groups[1].Value.Replace(",", ""))));
            // The batches overlapped: each restic run after the first started
            // before the batch before it had been compared. One after the
            // other, each comparison would end first.
            var order = events.OrderBy(e => e.Tick).Select(e => e.What).ToArray();
            Assert.Equal(new[] { "restic", "restic", "compared", "restic", "compared", "compared" }, order);
            ctx.Report.RecordNote("Batches", $"10,000 files in three restic runs, in {elapsed.TotalSeconds:N0} s. Each restic run after the first started while the batch before it was compared: {string.Join(", ", order)}.\n" + string.Join("\n", batches));
        }
        finally
        {
            BackupVerifier.MaxFilesPerBatch = batchFiles;
            ServiceLocator.Engine.LineWritten -= Line; engine.RestoreStarted -= Restic;
            // A failed assertion must not leave the check running into the next scenario.
            if (running is { IsRunning: true })
            {
                running.Cancel();
                try { await running.Completion.WaitAsync(TimeSpan.FromMinutes(2)); } catch { }
            }
        }
    }
}
