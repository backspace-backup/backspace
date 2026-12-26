using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U445: the list with fifty backups, more than fit, and in the language with
/// the longest words. Several started on battery ask one question for all of
/// them, and wait or run as answered.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S160_FiftyBackupsAsAList : ScenarioBase
{
    protected override string ScenarioName => "S160-fifty-backups-as-a-list";

    [AvaloniaFact] public async Task Run_S160() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        S159_BackupsAsAList.Seed(ctx);
        var one = ServiceLocator.Config.Current.Destinations[0];
        ServiceLocator.Config.Update(cfg =>
        {
            for (var i = 16; i <= 50; i++)
            {
                var b = new Backup
                {
                    Name = i == 16 ? "a backup whose name is much longer than its column" : $"client-{i:00}", SourcePaths = { $"/srv/clients/{i:00}" }, UseVss = false, VssDisabledAcknowledged = true,
                    AbortOnMeteredNetwork = false, SkipNotificationGraceDays = 0, Schedule = TestSchedules.DueInAnHour(), LastRunStatus = BackupRunStatus.Success,
                    LastRunStartUtc = DateTime.UtcNow.AddHours(-i / 3d), LastRunEndUtc = DateTime.UtcNow.AddHours(-i / 3d), LastSuccessUtc = DateTime.UtcNow.AddHours(-i / 3d),
                };
                b.Schedule.SkipOnBattery = true;
                b.Targets.Add(new BackupTarget { DestinationId = one.Id, StorageName = "default" });
                cfg.Backups.Add(b);
            }
            cfg.Preferences.BackupsLayout = BackupsLayout.List;
        });
        foreach (var b in ServiceLocator.Config.Current.Backups.Skip(15))
            ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = b.Id, BackupName = b.Name, StartedUtc = b.LastRunStartUtc!.Value, EndedUtc = b.LastRunEndUtc, Status = BackupRunStatus.Success, Summary = "2 MB uploaded" });
        var engine = (InMemoryBackupEngine)ServiceLocator.Engine;
        var (battery, ask, poll) = (ManualRunConditions.OnBattery, ManualRunConditions.AskOverride, ManualRunConditions.Poll);
        ManualRunConditions.Poll = TimeSpan.FromMilliseconds(50);
        var chosen = ServiceLocator.Config.Current.Preferences.Language;
        try
        {
            foreach (var language in new[] { "de", "fr", "" })
            {
                Backspace.Localization.Tr.Use(language);
                using var main = new MainWindowViewModel();
                var host = ctx.Driver.Show(new MainWindow { Width = 1280, Height = 820, DataContext = main });
                try
                {
                    var (vm, list) = (main.Backups, main.Backups.List);
                    async Task Until(Func<bool> condition, string what)
                    {
                        for (var i = 0; i < 300 && !condition(); i++) await ctx.Driver.PumpAsync(30);
                        Assert.True(condition(), what);
                    }
                    // It opens as it was left, a list.
                    Assert.True(vm.IsList);
                    await Until(() => vm.Cards.All(c => c.VerifyClass != "loading" && !c.HistoryUnread), "every history was read");
                    await ctx.Driver.PumpAsync(300);
                    Assert.Equal(50, list.Rows.Count);
                    if (language != "")
                    {
                        ctx.Snapshot(host, language, $"Fifty backups, the list in {(language == "de" ? "German" : "French")}.");
                        host.Width = 920; host.Height = 620; await ctx.Driver.PumpAsync(300);
                        ctx.Snapshot(host, language + " smallest", "The same in the smallest window.");
                        continue;
                    }
                    // Every row is there, and showing them again is quick.
                    var rows = host.GetVisualDescendants().OfType<BackupList>().Single();
                    Border[] Drawn() => rows.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("list-row") && b.IsEffectivelyVisible).ToArray();
                    await Until(() => Drawn().Length == 50, "every row is drawn");
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    vm.IsList = false; ctx.Driver.Pump(); var cards = clock.ElapsedMilliseconds;
                    clock.Restart(); vm.IsList = true; ctx.Driver.Pump();
                    Console.WriteLine($"S160: fifty cards shown in {cards} ms, fifty rows in {clock.ElapsedMilliseconds} ms");
                    clock.Restart(); list.Search = "client-49"; ctx.Driver.Pump(); var found = clock.ElapsedMilliseconds;
                    clock.Restart(); list.Search = ""; ctx.Driver.Pump(); var all = clock.ElapsedMilliseconds;
                    clock.Restart(); list.SortBy(BackupColumn.LastRun); ctx.Driver.Pump(); var sorted = clock.ElapsedMilliseconds;
                    list.SortBy(BackupColumn.LastRun); list.SortBy(BackupColumn.LastRun); ctx.Driver.Pump();
                    Console.WriteLine($"S160: one found in {found} ms, all again in {all} ms, sorted in {sorted} ms");
                    var scroller = rows.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "RowsScroller");
                    scroller.Offset = new Vector(0, scroller.Extent.Height); await ctx.Driver.PumpAsync(200);
                    scroller.Offset = new Vector(0, scroller.Extent.Height); await ctx.Driver.PumpAsync(200);
                    Assert.Contains(Drawn(), b => b.DataContext is BackupRowViewModel { Name: "client-50" });
                    ctx.Snapshot(host, "the end of fifty", "Scrolled to the last of fifty backups; the titles stay above.");

                    // Three started on battery, two of which may not run on it.
                    ManualRunConditions.OnBattery = () => true;
                    list.Search = "client";
                    Assert.Equal(35, list.Rows.Count); // one by its folder, not its name
                    list.SelectCommand.Execute(null);
                    list.SelectAllShownCommand.Execute(null);
                    Assert.Equal("35 selected", list.SelectedLabel);
                    list.SelectAllShownCommand.Execute(null);
                    Assert.False(list.CanRunSelected);
                    list.Search = "";
                    foreach (var name in new[] { "notes", "client-20", "client-21" }) list.Rows.Single(r => r.Name == name).IsSelected = true;
                    // The question itself, as it is asked.
                    var window = new RunConditionsWindow("client-20, client-21", false, new([ManualRunConditions.Condition.Battery], false, []) { Backups = 2, Others = 1 });
                    ctx.Driver.Show(window); ctx.Driver.Pump();
                    ctx.Snapshot(window, "one question for both", "Two of the backups started may not run on battery: one question for both.");
                    window.Close(); ctx.Driver.Pump();
                    var asked = new List<string>();
                    ManualRunConditions.AskOverride = (names, _, a) => { asked.Add($"{names}: {a.Backups}+{a.Others}, {string.Join('/', a.Unmet)}"); return Task.FromResult<ManualRunConditions.Decision?>(null); };
                    var before = engine.Calls.Count;
                    list.RunSelectedCommand.Execute(null); await ctx.Driver.PumpAsync(300);
                    Assert.Equal(["client-20, client-21: 2+1, Battery"], asked);
                    Assert.DoesNotContain(engine.Calls.Skip(before), c => c.Contains("(notes,")); // not now: none of them

                    Assert.Equal((true, "3 selected"), (list.IsSelecting, list.SelectedLabel)); // still chosen after "Not now"

                    // "Run when ready": the one battery doesn't hold runs, the others wait on their rows.
                    ManualRunConditions.AskOverride = (names, _, a) => { asked.Add(names); return Task.FromResult<ManualRunConditions.Decision?>(ManualRunConditions.Decision.None); };
                    list.RunSelectedCommand.Execute(null);
                    BackupRowViewModel Row(string name) => list.Rows.Single(r => r.Name == name);
                    await Until(() => Row("client-20").LastRun == "Queued" && Row("client-21").LastRun == "Queued", "both wait");
                    await Until(() => engine.Calls.Skip(before).Any(c => c.Contains("(notes,")), "notes ran");
                    Assert.Equal(2, asked.Count);
                    Assert.DoesNotContain(engine.Calls.Skip(before), c => c.Contains("(client-2"));
                    ManualRunConditions.OnBattery = () => false;
                    await Until(() => engine.Calls.Skip(before).Count(c => c.Contains("(client-2")) >= 2 && vm.Cards.All(c => !c.IsRunning), "both ran once plugged in");
                }
                finally { host.Close(); ctx.Driver.Pump(); }
            }
        }
        finally
        {
            Backspace.Localization.Tr.Use(chosen);
            ServiceLocator.Config.Update(cfg => (cfg.Preferences.BackupsLayout, cfg.BackupsInSavedOrder) = (BackupsLayout.Cards, false)); // shared with the tests after this one
            (ManualRunConditions.OnBattery, ManualRunConditions.AskOverride, ManualRunConditions.Poll) = (battery, ask, poll);
        }
    }
}
