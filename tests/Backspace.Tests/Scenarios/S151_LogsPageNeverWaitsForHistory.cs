using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U420 (owner, 18 December 2026): "in Activity &amp; logs, when I
/// pick local_c the app freezes. Like it is trying to load all the runs." The
/// window was held for 616 s. Picking a backup whose runs can't be read yet
/// (here another program holds its history file) leaves the window
/// responding: the page says it is loading, then lists the runs and opens
/// the newest once they are in.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S151_LogsPageNeverWaitsForHistory : ScenarioBase
{
    protected override string ScenarioName => "S151-logs-page-never-waits-for-history";
    [AvaloniaFact] public async Task Run_S151() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var other = new Backup { Name = "local_d" };
        var backup = new Backup { Name = "local_c" };
        ServiceLocator.Config.Update(c => { c.Backups.Add(other); c.Backups.Add(backup); });
        string Log(string name, string text) { var path = Path.Combine(ctx.RootDir, name); File.WriteAllText(path, text); return path; }
        var older = new RunRecord { BackupId = backup.Id, BackupName = backup.Name, StartedUtc = DateTime.UtcNow.AddHours(-3), EndedUtc = DateTime.UtcNow.AddHours(-3).AddMinutes(30),
            Status = BackupRunStatus.Success, LogPath = Log("older.log", "Backup finished successfully.\nThe older run.") };
        var newest = new RunRecord { BackupId = backup.Id, BackupName = backup.Name, StartedUtc = DateTime.UtcNow.AddHours(-1), EndedUtc = DateTime.UtcNow.AddMinutes(-30),
            Status = BackupRunStatus.Success, LogPath = Log("newest.log", "Backup finished successfully.\nThe newest run.") };
        ServiceLocator.Logs.AppendRun(older); ServiceLocator.Logs.AppendRun(newest);

        // Another program holds local_c's history file: reading it waits.
        var lockPath = Path.GetFullPath(ServiceLocator.Logs.GetHistoryFile(backup.Id)) + ".lock";
        // Views of earlier scenarios still open may be reading it as the runs
        // above are added: taken once they let go.
        FileStream? taken = null;
        for (var tries = 0; taken is null; tries++)
        {
            try { taken = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (tries < 200) { await Task.Delay(50); }
        }
        var held = taken;
        // Should the window still wait, it fails here rather than hanging.
        _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
        try
        {
            using var vm = new LogsViewModel();
            var view = new LogsView { DataContext = vm };
            var window = ctx.Driver.Show(new Window { Width = 1024, Height = 700, Content = view, Title = "Backspace — Activity & logs" });
            vm.SelectedBackup = other.Name;
            await ctx.Driver.PumpAsync(200);

            var picked = Stopwatch.StartNew();
            vm.SelectedBackup = backup.Name;
            var tookMs = picked.ElapsedMilliseconds;
            await ctx.Driver.PumpAsync(300);
            // Before: the window waited for the read as long as it took.
            Assert.True(tookMs < 2_000, $"Picking local_c held the window for {tookMs} ms.");
            // Views of earlier scenarios still open in this process may have
            // read local_c's history already; the page then lists that copy
            // at once. Otherwise it says it is loading.
            if (vm.History.Count == 0)
            {
                Assert.True(vm.LoadingHistory, "The page did not say it was loading local_c's runs.");
                Assert.False(vm.HasNoHistoryForSelected); // not "No runs yet" while loading
                Assert.True(view.FindControl<TextBlock>("LoadingRuns")!.IsVisible);
                ctx.Snapshot(window, "loading", "local_c picked while its history file is held by another program: the page says \"Loading…\" and the window keeps responding.");
            }
            else ctx.Report.RecordNote("Copy", "Another view had read local_c's history already: listed at once.");

            held.Dispose();
            Assert.True(ctx.Driver.WaitFor(() => vm.History.Count == 2, 15_000), "local_c's runs never came in.");
            await ctx.Driver.PumpAsync(300);
            Assert.False(vm.LoadingHistory);
            Assert.Equal(newest.Id, vm.SelectedRun?.Id); // the newest opens, as when listed at once
            for (var n = 0; n < 50 && !vm.DisplayText.Contains("newest run"); n++) await ctx.Driver.PumpAsync(20);
            Assert.Contains("The newest run.", vm.DisplayText);
            ctx.Snapshot(window, "loaded", "Once the history file is free: both runs listed and the newest run's log shown.");
            window.Close();
        }
        finally { held.Dispose(); }
    }
}
