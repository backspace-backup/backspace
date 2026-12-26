using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
/// U445: what the list says of a backup that can't run (no destination, one
/// that needs setup) and of a check that runs, in a small window too; and that
/// the small window's counts and selection fit in every language, whatever runs.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S161_BackupsListAtItsEdges : ScenarioBase
{
    protected override string ScenarioName => "S161-backups-list-at-its-edges";

    [AvaloniaFact] public async Task Run_S161() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        S159_BackupsAsAList.Seed(ctx);
        // Signed in nowhere yet, as when a script added it.
        var cloud = new Destination { Name = "Team Dropbox", Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "backups" };
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Preferences.BackupsLayout = BackupsLayout.List;
            cfg.Destinations.Add(cloud);
            cfg.Backups.Single(b => b.Name == "website").Targets.Clear();
            foreach (var name in new[] { "scans", "notes" })
            {
                var b = cfg.Backups.Single(b => b.Name == name);
                b.Targets.Clear();
                b.Targets.Add(new BackupTarget { DestinationId = cloud.Id, StorageName = "default" });
            }
        });
        // Two digits of backups without problems, as most lists of this length have.
        ServiceLocator.Config.Update(cfg =>
        {
            var to = cfg.Backups.Single(b => b.Name == "photos").Targets[0].DestinationId;
            for (var i = 1; i <= 6; i++)
            {
                var b = new Backup { Name = $"client-{i}", SourcePaths = { $"/srv/clients/{i}" }, UseVss = false, VssDisabledAcknowledged = true, SkipNotificationGraceDays = 0, Schedule = TestSchedules.DueInAnHour(),
                    LastRunStatus = BackupRunStatus.Success, LastRunStartUtc = DateTime.UtcNow.AddHours(-9), LastRunEndUtc = DateTime.UtcNow.AddHours(-8), LastSuccessUtc = DateTime.UtcNow.AddHours(-8) };
                b.Targets.Add(new BackupTarget { DestinationId = to, StorageName = "default" });
                cfg.Backups.Add(b);
            }
        });
        var chosen = ServiceLocator.Config.Current.Preferences.Language;
        try
        {
            foreach (var language in new[] { "", "de", "fr", "es", "it", "pt-BR" })
            {
                Backspace.Localization.Tr.Use(language);
                using var main = new MainWindowViewModel();
                var host = ctx.Driver.Show(new MainWindow { Width = 920, Height = 620, DataContext = main });
                try
                {
                    var (vm, list) = (main.Backups, main.Backups.List);
                    var page = host.GetVisualDescendants().OfType<BackupList>().Single();
                    T Find<T>(string name) where T : Control => page.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
                    BackupRowViewModel Row(string name) => list.Rows.Single(r => r.Name == name);
                    double TableTop() => Find<Border>("Table").TranslatePoint(default, host)!.Value.Y;
                    ToggleButton[] Counts() => Find<ItemsControl>("CountsList").GetVisualDescendants().OfType<ToggleButton>().Where(b => b.IsVisible).ToArray();
                    for (var i = 0; i < 300 && !vm.Cards.All(c => c.VerifyClass != "loading" && !c.HistoryUnread); i++) await ctx.Driver.PumpAsync(30);
                    await ctx.Driver.PumpAsync(300);
                    Assert.True(page.IsNarrow);
                    var top = TableTop();

                    // One runs, one waits its turn, one is being checked.
                    Row("photos").Card.SetRunning(); Row("photos").Card.OverallPercent = 62;
                    Row("documents").Card.SetRunning(); Row("documents").Card.SetQueuedReason("Waiting for photos");
                    Row("laptop-settings").Card.SetRunning(operation: "check");
                    await ctx.Driver.PumpAsync(300);
                    Assert.Equal(top, TableTop()); // nothing moved
                    Assert.Equal(7, Counts().Length);
                    Assert.True(list.Counts.Single(c => c.Group == BackupGroup.Healthy).Count >= 10);
                    Assert.True(Find<ItemsControl>("CountsList").Bounds.Height <= 38, $"{language}: an empty line under the counts");
                    Assert.True(Counts().Select(b => b.TranslatePoint(default, host)!.Value.Y).Distinct().Count() == 1, $"{language}: the counts need two lines");
                    Assert.True(Counts().All(b => b.TranslatePoint(new Point(b.Bounds.Width, 0), page)!.Value.X <= page.Bounds.Width + 0.5), $"{language}: a count is cut off");
                    Assert.All(Counts(), b => Assert.False(string.IsNullOrEmpty(ToolTip.GetTip(b) as string)));

                    // Three selected, two of them hidden by a search.
                    list.SelectCommand.Execute(null);
                    foreach (var name in new[] { "photos", "accounting", "mail-archive" }) Row(name).IsSelected = true;
                    list.Search = "photos"; await ctx.Driver.PumpAsync(200);
                    var said = Find<TextBlock>("ShortSelectedText");
                    var whole = new TextBlock { Text = said.Text, FontSize = said.FontSize, FontFamily = said.FontFamily, FontWeight = said.FontWeight };
                    whole.Measure(Size.Infinity);
                    Assert.True(whole.DesiredSize.Width <= said.Bounds.Width + 1, $"{language}: «{said.Text}» needs {whole.DesiredSize.Width:0} of {said.Bounds.Width:0} px");
                    list.Search = ""; await ctx.Driver.PumpAsync(200);
                    if (language is "" or "de") ctx.Snapshot(host, (language == "" ? "en" : language) + " selecting smallest", "The smallest window while selecting: everything fits, in " + (language == "" ? "English" : "German, Running and Queued as their icons") + ".");
                    list.StopSelectingCommand.Execute(null); ctx.Driver.Pump();
                    if (language != "") continue;

                    // The check says so where there is no health column.
                    Assert.Equal(("Checking", "running"), (Row("laptop-settings").LastRun, Row("laptop-settings").LastRunIcon));
                    Row("laptop-settings").Card.SetQueuedReason("Waiting"); ctx.Driver.Pump();
                    Assert.Equal(("Queued", "queued"), (Row("laptop-settings").LastRun, Row("laptop-settings").LastRunIcon));
                    Assert.Equal(("No destination", "warn", BackupGroup.Attention), (Row("website").LastRun, Row("website").LastRunTone, Row("website").Group));
                    list.SortBy(BackupColumn.LastRun); // photos, website, … first
                    await ctx.Driver.PumpAsync(300);
                    ctx.Snapshot(host, "no destination smallest", "The smallest window: website says it has no destination, laptop-settings that its check waits.");
                    list.SortBy(BackupColumn.LastRun); list.SortBy(BackupColumn.LastRun);
                    foreach (var name in new[] { "photos", "documents", "laptop-settings" }) Row(name).Card.EndQueuedWait();
                    host.Width = 1280; host.Height = 820; await ctx.Driver.PumpAsync(300);
                    Assert.Equal(("42m ago", "No destination"), (Row("website").LastRun, Row("website").Destination));
                    Assert.Equal("–", Row("website").NextRun);
                    Assert.Contains(vm.AffectedBackups, a => a.Name == "website"); // the cards' notice too

                    // Two need a destination set up. Left undone, they stay selected and say so.
                    Assert.Equal(("ok", "ok"), (Row("scans").Card.StatusClass, Row("notes").Card.StatusClass));
                    var asked = new List<string>();
                    vm.DestinationSetupOverride = id => { asked.Add(id); return Task.CompletedTask; };
                    async Task RunThree()
                    {
                        if (!list.IsSelecting) list.SelectCommand.Execute(null);
                        foreach (var name in new[] { "documents", "scans", "notes" }) Row(name).IsSelected = true;
                        await list.RunSelectedCommand.ExecuteAsync(null);
                        await ctx.Driver.PumpAsync(300);
                    }
                    await RunThree();
                    Assert.Equal([cloud.Id], asked); // once
                    Assert.True(list.IsSelecting);
                    Assert.Equal(["scans", "notes"], list.Rows.Where(r => r.IsSelected).Select(r => r.Name));
                    Assert.Equal(("Needs setup", "warn", BackupGroup.Attention), (Row("scans").LastRun, Row("scans").LastRunTone, Row("scans").Group));
                    Assert.Contains("Team Dropbox", Row("scans").LastRunTooltip);
                    ctx.Snapshot(host, "needs setup", "documents ran; scans and notes need Team Dropbox set up: they say so and stay selected. website has no destination, in orange.");
                    // Still so once documents has ended and saved its result, and when any setting is saved.
                    for (var i = 0; i < 300 && vm.Cards.Any(c => c.IsRunning); i++) await ctx.Driver.PumpAsync(30);
                    ServiceLocator.Config.Update(cfg => cfg.Backups.Single(b => b.Name == "client-1").Name = "client-one"); await ctx.Driver.PumpAsync(300);
                    Assert.All(new[] { "scans", "notes" }, n => Assert.Equal(("Needs setup", "warn", BackupGroup.Attention), (Row(n).LastRun, Row(n).LastRunTone, Row(n).Group)));
                    Assert.All(new[] { "scans", "notes" }, n => { Assert.Contains("Team Dropbox", Row(n).LastRunTooltip); Assert.Contains("Team Dropbox", Row(n).Card.LastRunLabel); });
                    // Never in a green tile on the card.
                    Assert.All(new[] { "scans", "notes" }, n => Assert.Equal(("warn", "warn", false), (Row(n).Card.StatusClass, Row(n).Card.RunIconClass, Row(n).Card.ShowRunActions)));
                    Row("scans").IsOpen = true; await ctx.Driver.PumpAsync(400);
                    ctx.Snapshot(host, "still needs setup", "documents has ended and a setting was saved: scans and notes still say that they need setup, and the opened card says why in an orange tile.");
                    Row("scans").IsOpen = false; await ctx.Driver.PumpAsync(200);
                    // Set up when asked, they all go.
                    vm.DestinationSetupOverride = id => ServiceLocator.Config.UpdateAsync(cfg =>
                    {
                        var d = cfg.Destinations.Single(d => d.Id == id);
                        (d.Kind, d.PathOrSubpath) = (DestinationKind.LocalFolder, ctx.MakeLocalDestination("team"));
                    });
                    await RunThree();
                    Assert.False(list.IsSelecting);
                    var engine = (InMemoryBackupEngine)ServiceLocator.Engine;
                    for (var i = 0; i < 300 && !(engine.Calls.Any(c => c.Contains("(scans,")) && engine.Calls.Any(c => c.Contains("(notes,"))); i++) await ctx.Driver.PumpAsync(30);
                    Assert.Contains(engine.Calls, c => c.Contains("(scans,"));
                    Assert.Contains(engine.Calls, c => c.Contains("(notes,"));
                    for (var i = 0; i < 300 && vm.Cards.Any(c => c.IsRunning); i++) await ctx.Driver.PumpAsync(30);
                    Assert.NotEqual("Needs setup", Row("scans").LastRun);
                    Assert.All(new[] { "scans", "notes" }, n => Assert.Equal("ok", Row(n).Card.StatusClass));

                    // Two conditions, each with its own backups.
                    var question = new RunConditionsWindow("client-20, client-21", false, new([ManualRunConditions.Condition.Battery, ManualRunConditions.Condition.Metered], false, ["Wasabi"])
                    {
                        Backups = 2, Others = 1,
                        BackupsWaitingFor = new Dictionary<ManualRunConditions.Condition, string> { [ManualRunConditions.Condition.Battery] = "client-20", [ManualRunConditions.Condition.Metered] = "client-21" },
                    });
                    ctx.Driver.Show(question); ctx.Driver.Pump();
                    var texts = question.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
                    Assert.Contains("client-20", texts); Assert.Contains("client-21", texts);
                    Assert.DoesNotContain("client-20, client-21", texts);
                    Assert.Contains(texts, t => t?.StartsWith("Each waits for what it needs") == true);
                    ctx.Snapshot(question, "two conditions", "Two backups wait for different things: each condition names its own.");
                    question.Close(); ctx.Driver.Pump();
                }
                finally
                {
                    foreach (var c in main.Backups.Cards.Where(c => c.IsRunning)) c.EndQueuedWait();
                    host.Close(); ctx.Driver.Pump();
                }
            }
        }
        finally
        {
            Backspace.Localization.Tr.Use(chosen);
            ServiceLocator.Config.Update(cfg => (cfg.Preferences.BackupsLayout, cfg.BackupsInSavedOrder) = (BackupsLayout.Cards, false)); // shared with the tests after this one
        }
    }
}
