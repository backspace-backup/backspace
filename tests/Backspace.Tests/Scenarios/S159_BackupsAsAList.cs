using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U445, GitHub issue 3: someone with 15 to 50 backups scrolls through cards.
/// Backups can show them as a list, one row each, with counts, sorting,
/// search and filters under the column titles (U449), and running several at
/// once; a row opens its card beneath it. The choice is remembered.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S159_BackupsAsAList : ScenarioBase
{
    protected override string ScenarioName => "S159-backups-as-a-list";

    [AvaloniaFact] public async Task Run_S159() => await Run();

    /// <summary>Fifteen backups in the states a list has to tell apart.</summary>
    internal static List<Backup> Seed(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        Destination At(string name, DestinationKind kind) => new() { Name = name, Kind = kind, PathOrSubpath = ctx.MakeLocalDestination(name.Replace(' ', '-').ToLowerInvariant()) };
        var (dropbox, wasabi, google, nas, passport) = (At("Dropbox", DestinationKind.LocalFolder), At("Wasabi", DestinationKind.LocalFolder), At("Google Drive", DestinationKind.LocalFolder),
            At("Office NAS", DestinationKind.LocalFolder), At("My Passport", DestinationKind.ExternalDrive));
        var backups = new List<Backup>();
        var runs = new List<RunRecord>();
        void Add(string name, BackupRunStatus last, double hoursAgo, string summary, double? checkedHoursAgo, Destination[] to, string source, Action<BackupSchedule>? schedule = null,
            BackupRunStatus check = BackupRunStatus.Success)
        {
            var ended = now.AddHours(-hoursAgo);
            var b = new Backup
            {
                Name = name, SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false, SkipNotificationGraceDays = 0,
                Schedule = TestSchedules.DueInAnHour(), CreatedUtc = now.AddDays(-90), LastRunStatus = last, LastRunSummary = summary,
                LastRunStartUtc = last == BackupRunStatus.NeverRun ? null : ended.AddMinutes(-6), LastRunEndUtc = last == BackupRunStatus.NeverRun ? null : ended,
                LastSuccessUtc = last == BackupRunStatus.NeverRun ? null : last == BackupRunStatus.Success ? ended : ended.AddDays(-1),
            };
            schedule?.Invoke(b.Schedule);
            b.Schedule.SkipOnBattery = false;
            if (checkedHoursAgo is not null) 
            {
                var weekly = TestSchedules.DueInAnHour(); Weekly(weekly);
                b.Checks.Add(new BackupCheck { Kind = CheckKind.Structure, Schedule = weekly });
            }
            foreach (var d in to) b.Targets.Add(new BackupTarget { DestinationId = d.Id, StorageName = "default" });
            backups.Add(b);
            if (last != BackupRunStatus.NeverRun)
                runs.Add(new RunRecord { BackupId = b.Id, BackupName = name, StartedUtc = ended.AddMinutes(-6), EndedUtc = ended, Status = last, Summary = summary });
            if (checkedHoursAgo is { } c)
                runs.Add(new RunRecord { BackupId = b.Id, BackupName = name, Kind = RunKind.Check, CheckKind = CheckKind.Structure, StartedUtc = now.AddHours(-c - 0.1), EndedUtc = now.AddHours(-c),
                    Status = check, Summary = check == BackupRunStatus.Success ? "No errors were found." : "1 damaged piece of stored data." });
        }
        void Weekly(BackupSchedule s) { s.Frequency = ScheduleFrequency.Weekly; s.WeeklyDaysBitmask = 1 << (int)DateTime.Now.AddDays(2).DayOfWeek; }
        void Hourly(BackupSchedule s) { s.Frequency = ScheduleFrequency.Hourly; s.HourlyInterval = 4; }
        const string ok = "27.42 MB uploaded · 150 new / 195 mod / 0 rem · in 6m";
        var root = OperatingSystem.IsWindows() ? @"D:\Files\" : "/srv/files/";
        Add("code-and-projects", BackupRunStatus.Success, 20, ok, 19, [dropbox, wasabi], ctx.MakeSource("projects", targetBytes: 20_000));
        Add("documents", BackupRunStatus.Success, 2, ok, 3, [dropbox, passport], ctx.MakeSource("documents", targetBytes: 20_000));
        Add("photos", BackupRunStatus.Success, 19, ok, 15, [google, passport], ctx.MakeSource("photos", targetBytes: 20_000));
        Add("music-library", BackupRunStatus.Warning, 5, "3 warnings · 12 MB uploaded · in 2m", 12, [nas], root + "Music");
        Add("accounting", BackupRunStatus.Failed, 1, "The destination is full", 18, [nas], root + "Accounting");
        Add("office-share", BackupRunStatus.Skipped, 23, "The drive is not plugged in", 14, [passport], root + "Shared");
        Add("website", BackupRunStatus.Success, 0.7, ok, 22, [wasabi], root + "Sites", Hourly);
        Add("mail-archive", BackupRunStatus.Success, 20, ok, 5, [dropbox, nas], root + "Mail");
        Add("databases", BackupRunStatus.Success, 3, ok, 23, [wasabi, nas], root + "Dumps", check: BackupRunStatus.Failed);
        Add("video-projects", BackupRunStatus.Success, 144, ok, null, [passport], root + "Video");
        backups[^1].Enabled = false;
        Add("laptop-settings", BackupRunStatus.Success, 18, ok, 17, [google], root + "Settings");
        Add("scans", BackupRunStatus.Success, 30, ok, 29, [dropbox], root + "Scans", Weekly);
        Add("family-videos", BackupRunStatus.Success, 50, ok, 49, [google, passport], root + "Family", Weekly);
        Add("notes", BackupRunStatus.Success, 0.4, ok, 7, [dropbox], root + "Notes", Hourly);
        Add("virtual-machines", BackupRunStatus.NeverRun, 0, "", null, [nas], root + "VMs", Weekly);
        backups[^1].CreatedUtc = now.AddHours(-2);
        ServiceLocator.Config.Update(cfg =>
        {
            foreach (var d in new[] { dropbox, wasabi, google, nas, passport }) cfg.Destinations.Add(d);
            foreach (var b in backups) cfg.Backups.Add(b);
            cfg.BackupsInSavedOrder = true;
        });
        foreach (var r in runs) ServiceLocator.Logs.AppendRun(r);
        return backups;
    }

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        Seed(ctx);
        var engine = (InMemoryBackupEngine)ServiceLocator.Engine;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.HoldBackup = (_, ct) => release.Task.WaitAsync(ct);
        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1280, Height = 820, DataContext = main });
        var page = host.GetVisualDescendants().OfType<BackupsView>().Single();
        var vm = main.Backups;
        var list = vm.List;
        try
        {
            async Task Until(Func<bool> condition, string what)
            {
                for (var i = 0; i < 300 && !condition(); i++) await ctx.Driver.PumpAsync(30);
                Assert.True(condition(), what);
            }
            T Find<T>(string name) where T : Control => page.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
            void ClickAt(Visual target, double x = 0.5)
            {
                var at = target.TranslatePoint(new Point(target.Bounds.Width * x, target.Bounds.Height / 2), host)!.Value;
                host.MouseMove(at); host.MouseDown(at, MouseButton.Left); host.MouseUp(at, MouseButton.Left); ctx.Driver.Pump();
            }
            Border Line(string name) => page.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("list-row") && b.IsEffectivelyVisible && b.DataContext is BackupRowViewModel r && r.Name == name);
            BackupRowViewModel Row(string name) => list.Rows.Single(r => r.Name == name);
            BackupCardViewModel Card(string name) => vm.Cards.Single(c => c.Name == name);
            string[] Shown() => list.Rows.Select(r => r.Name).ToArray();
            var listView = Find<BackupList>("BackupsList");
            Button Title(BackupColumn c) => (Button)Find<BackupColumns>("Header").Children[(int)c];
            // A click on a column title, and what it opens.
            async Task<BackupColumnMenu> Open(BackupColumn c)
            {
                ClickAt(Title(c)); await ctx.Driver.PumpAsync(250);
                Assert.True(listView.OpenMenu is not null, $"{c}'s title opened nothing");
                var (at, corner) = (listView.OpenMenu!.TranslatePoint(default, host)!.Value, Title(c).TranslatePoint(new Point(Title(c).Bounds.Width, Title(c).Bounds.Height), host)!.Value);
                Assert.True(c == BackupColumn.Name ? at.X >= corner.X : at.Y >= corner.Y - 1, $"{c}'s menu covers its title");
                Assert.True(at.Y + listView.OpenMenu.Bounds.Height <= host.Height, $"{c}'s menu goes on below the window");
                // The names stay in view while you search them.
                if (c == BackupColumn.Name && !list.IsNoMatch)
                    foreach (var shown in Find<StackPanel>("RowsList").GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.DataContext is BackupRowViewModel r && t.Text == r.Name))
                        Assert.True(shown.TranslatePoint(new Point(shown.Bounds.Width, 0), host)!.Value.X <= at.X, $"the search covers {shown.Text}");
                return listView.OpenMenu!;
            }
            async Task CloseMenu() { listView.OpenMenu?.Close!(); await ctx.Driver.PumpAsync(150); Assert.Null(listView.OpenMenu); }
            Avalonia.Controls.Primitives.ToggleButton Choice(BackupColumnMenu menu, string label) => menu.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .Single(b => b.IsEffectivelyVisible && b.DataContext is BackupFilterOption o && o.Label == label);
            string[] Choices(BackupColumnMenu menu) => menu.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .Where(b => b.IsEffectivelyVisible && b.DataContext is BackupFilterOption).Select(b => ((BackupFilterOption)b.DataContext!).Label).ToArray();
            int Count(BackupGroup g) => list.Counts.Single(c => c.Group == g).Count;

            await Until(() => vm.Cards.All(c => c.VerifyClass != "loading" && !c.HistoryUnread), "every history was read");
            await ctx.Driver.PumpAsync(200);

            // Cards first, as before; the list holds nothing until asked for.
            Assert.True(vm.IsCards);
            Assert.Empty(list.Rows);
            Assert.False(Find<BackupList>("BackupsList").IsEffectivelyVisible);
            ctx.Snapshot(host, "cards with the switch", "Backups as cards, as before, with the Cards | List switch beside Add a backup.");

            ClickAt(Find<RadioButton>("ListChoice"));
            Assert.True(vm.IsList);
            await Until(() => ServiceLocator.Config.Current.Preferences.BackupsLayout == BackupsLayout.List, "the choice was saved");
            var run = vm.RunNowCommand.ExecuteAsync(vm.Cards.Single(c => c.Name == "code-and-projects"));
            await Until(() => Row("code-and-projects").Card.IsActuallyRunning, "code-and-projects runs");
            // Again if the run's own first report, 0%, came after it (GitHub's Mac).
            for (var i = 0; i < 20 && (i == 0 || Row("code-and-projects").Card.OverallPercent != 43.6); i++)
            {
                Row("code-and-projects").Card.OverallPercent = 43.6;
                await ctx.Driver.PumpAsync(300);
            }

            Assert.Equal(15, list.Rows.Count);
            Assert.True(Count(BackupGroup.Attention) == 2, string.Join("; ", list.Rows.Select(r => $"{r.Name}: {r.Group}, {r.LastRun}, {r.Health}")));
            Assert.Equal((15, 2, 2, 1, 1, 10), (Count(BackupGroup.All), Count(BackupGroup.Failed), Count(BackupGroup.Attention), Count(BackupGroup.Running), Count(BackupGroup.NotRunYet), Count(BackupGroup.Healthy)));
            Assert.Equal("Running · 43%", Row("code-and-projects").LastRun);
            Assert.Equal("2h ago", Row("documents").LastRun);
            Assert.Equal("3h ago", Row("documents").Health);
            Assert.Equal(("Dropbox", "+1"), (Row("documents").Destination, Row("documents").MoreDestinations));
            Assert.Equal("Warnings · 5h ago", Row("music-library").LastRun);
            Assert.Equal("Failed · 1h ago", Row("accounting").LastRun);
            Assert.Contains("The destination is full", Row("accounting").LastRunTooltip);
            Assert.Equal("Skipped · 23h ago", Row("office-share").LastRun);
            Assert.Equal("Failed · 23h ago", Row("databases").Health);
            Assert.Equal(("Manual only", ""), (Row("video-projects").NextRun, Row("video-projects").NextRunPeriod));
            Assert.Equal("No checks set up", Row("video-projects").Health);
            Assert.Equal("Never run", Row("virtual-machines").LastRun);
            Assert.EndsWith("Daily", Row("documents").NextRunPeriod);
            // All fifteen fit in the usual window, none cut by its edge.
            var last = Line("virtual-machines");
            var scroller = Find<ScrollViewer>("RowsScroller");
            Assert.True(last.TranslatePoint(new Point(0, last.Bounds.Height), scroller)!.Value.Y <= scroller.Bounds.Height + 0.5, $"The fifteenth row is cut off.");
            // Select shares the counts' line (U448).
            Assert.Equal(Find<Button>("SelectButton").TranslatePoint(default, host)!.Value.Y, Find<ItemsControl>("CountsList").TranslatePoint(default, host)!.Value.Y, 1.0);
            Assert.Single(Find<ItemsControl>("CountsList").GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Where(b => b.IsVisible)
                .Select(b => b.TranslatePoint(default, host)!.Value.Y).Distinct());
            ctx.Snapshot(host, "list", "Fifteen backups in the usual window: one row each, with the counts and Select above; code-and-projects runs at 43%.");

            var tableTop = Find<Border>("Table").TranslatePoint(default, host)!.Value.Y;

            // A click on a row opens its card beneath it; on another, that one instead.
            ClickAt(Line("accounting"), 0.45);
            Assert.True(Row("accounting").IsOpen);
            await ctx.Driver.PumpAsync(250);
            var opened = page.GetVisualDescendants().OfType<BackupCard>().Single(c => c.IsEffectivelyVisible);
            Assert.True(opened.IsInRow);
            object? Arrow(string name) => Line(name).GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First().GetVisualDescendants().OfType<PathIcon>().First().Data;
            Assert.NotNull(Arrow("documents"));
            Assert.NotSame(Arrow("documents"), Arrow("accounting"));
            Assert.Same(host.FindResource("Icon.ChevronDown"), Arrow("accounting"));
            Assert.False(opened.FindControl<TextBlock>("BackupName")!.IsEffectivelyVisible);
            Assert.True(opened.FindControl<Button>("RowActivityButton")!.IsEffectivelyVisible);
            Assert.True(opened.FindControl<Button>("RunRetry")!.IsEffectivelyVisible);
            ctx.Snapshot(host, "row opened", "accounting opened under its row: the same status bands, sources, destinations and buttons as its card, with Retry and View logs under the failure.");
            ClickAt(Line("documents"), 0.45);
            Assert.Equal(["documents"], list.Rows.Where(r => r.IsOpen).Select(r => r.Name));
            ClickAt(Line("documents"), 0.05); // on its name, a button of its own
            Assert.DoesNotContain(list.Rows, r => r.IsOpen);

            // The counts filter; the chosen one clicked again shows all.
            ToggleButtonOf(BackupGroup.Failed).IsChecked = true; ctx.Driver.Pump();
            Assert.Equal(["accounting", "databases"], Shown());
            Assert.False(vm.Cards.Any(c => c.Name == "accounting" && c.IsRunning));
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(host, "failed only", "The Failed count chosen: only the backup whose run failed and the one whose check failed.");
            ToggleButtonOf(BackupGroup.Failed).IsChecked = false; ctx.Driver.Pump();
            Assert.Equal(15, list.Rows.Count);
            Assert.True(ToggleButtonOf(BackupGroup.All).IsChecked);

            // Search: names, destinations and folders, every word.
            var menu = await Open(BackupColumn.Name);
            ctx.Driver.EnterText(menu, "SearchBox", "wasabi"); await ctx.Driver.PumpAsync(150);
            Assert.Equal("3 of 15 shown", menu.FindControl<TextBlock>("ShownText")!.Text);
            ctx.Snapshot(host, "searching", "A click on Backup opens its menu beside the names: the search, which finds names, destinations and folders, and sorting. The list follows as you type.");
            Assert.Equal(["code-and-projects", "website", "databases"], Shown());
            Assert.Equal((3, 1, 1), (Count(BackupGroup.All), Count(BackupGroup.Failed), Count(BackupGroup.Running))); // of what the search leaves
            ctx.Driver.EnterText(menu, "SearchBox", "office dumps");
            Assert.Equal(["databases"], Shown());
            ctx.Driver.EnterText(menu, "SearchBox", "nothing like it");
            Assert.True(list.IsNoMatch);
            await CloseMenu();
            Assert.True(Title(BackupColumn.Name).IsEffectivelyVisible); // the titles stay: they say what hides the backups
            Assert.True(list.Columns[0].IsFiltered);
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(host, "nothing matches", "A search nothing matches: \"No backup matches.\" with Show all, under the titles; Backup's is tinted, and Clear filters is beside Select.");
            ClickAt(Find<Button>("ClearFiltersButton"));
            Assert.Equal((15, "", false), (list.Rows.Count, list.Search, list.HasFilters));
            Assert.False(Find<Button>("ClearFiltersButton").IsVisible);

            // Destinations: any of those picked, with how many backups each has.
            menu = await Open(BackupColumn.Destination);
            Assert.Equal(["Dropbox", "Google Drive", "My Passport", "Office NAS", "Wasabi"], Choices(menu));
            ClickAt(Choice(menu, "My Passport")); await ctx.Driver.PumpAsync(100);
            Assert.Equal(["documents", "photos", "office-share", "video-projects", "family-videos"], Shown());
            ClickAt(Choice(menu, "Wasabi")); await ctx.Driver.PumpAsync(200);
            Assert.Equal(["code-and-projects", "documents", "photos", "office-share", "website", "databases", "video-projects", "family-videos"], Shown());
            Assert.Equal((3, 5), (((BackupFilterOption)Choice(menu, "Wasabi").DataContext!).Count, ((BackupFilterOption)Choice(menu, "My Passport").DataContext!).Count));
            Assert.Equal("Shows only: My Passport, Wasabi", list.Columns[3].Tip);
            ctx.Snapshot(host, "destinations picked", "Destination's menu: a tile for each destination with its icon and how many backups it has; My Passport and Wasabi are picked, and the list behind shows the backups in either.");
            // With another column: only what is in both; each says how many it would show.
            await CloseMenu();
            menu = await Open(BackupColumn.LastRun);
            Assert.Equal(["Failed", "Warnings", "Skipped", "Never run", "Successful", "Last 24 hours", "Last 7 days"], Choices(menu));
            Assert.Equal((0, 1), (((BackupFilterOption)Choice(menu, "Failed").DataContext!).Count, ((BackupFilterOption)Choice(menu, "Skipped").DataContext!).Count));
            ClickAt(Choice(menu, "Skipped")); await ctx.Driver.PumpAsync(200);
            Assert.Equal(["office-share"], Shown());
            ctx.Snapshot(host, "last backup filtered", "Last backup's menu: sorting, how it ended with the icons of the rows, and when. Skipped is ticked: of the backups on My Passport and Wasabi, only office-share was.");
            ClickAt(Choice(menu, "Skipped")); ClickAt(Choice(menu, "Last 24 hours")); await ctx.Driver.PumpAsync(100);
            Assert.DoesNotContain("video-projects", Shown());
            ClickAt(Choice(menu, "Last 7 days")); await ctx.Driver.PumpAsync(100); // one of them at a time
            Assert.Contains("video-projects", Shown());
            Assert.False(((BackupFilterOption)Choice(menu, "Last 24 hours").DataContext!).IsOn);
            // Clear filter clears this column's only.
            ClickAt(menu.FindControl<Button>("ClearColumnButton")!); await ctx.Driver.PumpAsync(100);
            Assert.Equal((8, false, true), (list.Rows.Count, list.Columns[1].IsFiltered, list.Columns[3].IsFiltered));
            // Escape closes it, and only it.
            host.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); await ctx.Driver.PumpAsync(150);
            Assert.Null(listView.OpenMenu);
            Assert.Equal(8, list.Rows.Count);
            ClickAt(Find<Button>("ClearFiltersButton")); await ctx.Driver.PumpAsync(100);
            Assert.Equal(15, list.Rows.Count);
            menu = await Open(BackupColumn.Health);
            Assert.Equal(["Failed", "No checks set up", "Passed", "Last 24 hours"], Choices(menu).Take(4));
            ClickAt(Choice(menu, "No checks set up")); await ctx.Driver.PumpAsync(100);
            Assert.Equal(["video-projects", "virtual-machines"], Shown());
            ctx.Snapshot(host, "health filtered", "Health's menu: what the checks say and when the last one was; the two backups without checks.");
            await CloseMenu(); list.ClearFiltersCommand.Execute(null);
            menu = await Open(BackupColumn.NextRun);
            Assert.Contains("Manual only", Choices(menu));
            Assert.Contains("Weekly", Choices(menu));
            ClickAt(Choice(menu, "Weekly")); await ctx.Driver.PumpAsync(100);
            Assert.Equal(["scans", "family-videos", "virtual-machines"], Shown());
            ctx.Snapshot(host, "next run filtered", "Next run's menu: when, and how often in the rows' own words; the weekly ones.");
            await CloseMenu(); list.ClearFiltersCommand.Execute(null); ctx.Driver.Pump();

            // A column: up, down, then the backups' own order.
            var own = Shown();
            async Task Sort(BackupColumn column, string which) { var m = await Open(column); ClickAt(m.FindControl<Avalonia.Controls.Primitives.ToggleButton>(which)!); await CloseMenu(); }
            await Sort(BackupColumn.Name, "SortFirst");
            Assert.Equal(own.Order(StringComparer.CurrentCultureIgnoreCase), Shown());
            Assert.Equal("↑", list.Columns[0].Arrow);
            await Sort(BackupColumn.Name, "SortLast");
            Assert.Equal(own.OrderDescending(StringComparer.CurrentCultureIgnoreCase), Shown());
            await Sort(BackupColumn.Name, "SortLast");
            Assert.Equal(own, Shown());
            await Sort(BackupColumn.LastRun, "SortFirst");
            Assert.Equal(["code-and-projects", "notes", "website"], Shown()[..3]);
            Assert.Equal("virtual-machines", Shown()[^1]);
            await Sort(BackupColumn.Health, "SortFirst");
            Assert.Equal("databases", Shown()[0]);
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(host, "sorted by health", "Sorted by Health, the worst first: databases, whose check failed, is at the top; an arrow marks the column.");
            await Sort(BackupColumn.Health, "SortFirst");
            Assert.Equal(own, Shown());

            // Several at once: a click on a row ticks it.
            ClickAt(Find<Button>("SelectButton"));
            Assert.True(list.IsSelecting);
            Assert.False(Find<Button>("RunSelectedButton").IsEffectivelyEnabled);
            ClickAt(Line("documents"), 0.45); ClickAt(Line("accounting"), 0.45); ClickAt(Line("code-and-projects"), 0.45);
            Assert.Equal("3 selected · 1 already running", list.SelectedLabel);
            Assert.Null(Find<CheckBox>("SelectAllBox").IsChecked); // half ticked
            Assert.Equal("Run 2 now", list.RunSelectedLabel); // the one running is left out
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(host, "selecting", "Three rows ticked: \"3 selected · 1 already running\" and \"Run 2 now\"; the counts and the search stay.");
            // A search hides a ticked row; it stays ticked.
            list.Search = "documents"; ctx.Driver.Pump();
            Assert.Equal("3 selected · 1 already running · 2 not shown", list.SelectedLabel);
            ClickAt(Find<CheckBox>("SelectAllBox"), 0.05);
            Assert.False(Find<CheckBox>("SelectAllBox").IsChecked);
            ClickAt(Find<CheckBox>("SelectAllBox"), 0.05);
            Assert.True(Find<CheckBox>("SelectAllBox").IsChecked);
            list.Search = ""; ctx.Driver.Pump();
            // The failed one is started from among the failed: it stays there.
            ToggleButtonOf(BackupGroup.Failed).IsChecked = true; ctx.Driver.Pump();
            Assert.Equal("Run 2 now", list.RunSelectedLabel);
            var before = engine.Calls.Count;
            ClickAt(Find<Button>("RunSelectedButton"));
            // Once they are asked to start, which reads what is saved first.
            await Until(() => !list.IsSelecting, "selecting ended once they started");
            await Until(() => Card("documents").IsRunning && Card("accounting").IsRunning, "both started");
            await Until(() => Card("documents").IsQueued, "documents waits for code-and-projects (same destination)");
            await ctx.Driver.PumpAsync(300);
            Assert.Equal(["accounting", "databases"], Shown());
            Assert.Equal((2, 2, 1), (Count(BackupGroup.Failed), Count(BackupGroup.Running), Count(BackupGroup.Queued)));
            ctx.Snapshot(host, "a failed one runs again", "Among the failed, accounting now runs: it stays in the list, and is counted both as Failed, its last result, and as Running.");
            ToggleButtonOf(BackupGroup.All).IsChecked = true; await ctx.Driver.PumpAsync(200);
            Assert.Equal("Queued", Row("documents").LastRun);
            // Starting them moved nothing.
            Assert.Equal(tableTop, Find<Border>("Table").TranslatePoint(default, host)!.Value.Y);
            ctx.Snapshot(host, "two more started", "documents waits its turn (\"Queued\" with a clock: it shares Dropbox with code-and-projects) and accounting runs: Running 2, Queued 1.");

            // The keyboard: down and up between rows, on the same button.
            var name = Line("photos").GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.IsEffectivelyVisible);
            name.Focus(NavigationMethod.Tab);
            host.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); await ctx.Driver.PumpAsync(60);
            Assert.Equal("music-library", ((host.FocusManager!.GetFocusedElement() as Control)?.DataContext as BackupRowViewModel)?.Name);
            host.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None); host.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None); ctx.Driver.Pump();
            Assert.True(Row("music-library").IsOpen);
            host.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); ctx.Driver.Pump();
            Assert.False(Row("music-library").IsOpen);
            host.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None); ctx.Driver.Pump();
            string? FocusedName() => host.FocusManager!.GetFocusedElement() is Control c ? Avalonia.Automation.AutomationProperties.GetName(c) : null;
            string? FocusedRow() => ((host.FocusManager!.GetFocusedElement() as Control)?.DataContext as BackupRowViewModel)?.Name;
            Assert.Equal("virtual-machines", FocusedRow());
            host.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); ctx.Driver.Pump();
            Assert.Equal("Run virtual-machines now", Avalonia.Automation.AutomationProperties.GetName((Control)host.FocusManager!.GetFocusedElement()!));
            // Up past rows where that button is off: documents is queued, so its
            // Restore files is; code-and-projects runs.
            Button Named(string label) => page.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(b) == label);
            Named("Restore files from photos").Focus(NavigationMethod.Tab);
            host.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None); ctx.Driver.Pump();
            Assert.Equal("documents", FocusedRow());
            host.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); ctx.Driver.Pump();
            Assert.Equal("Restore files from photos", FocusedName()); // the button it kept to
            // The rings of the focus, on a count, a name and a button.
            foreach (var dark in new[] { false, true })
            {
                var light = host.RequestedThemeVariant;
                if (dark) host.RequestedThemeVariant = ThemeVariant.Dark;
                foreach (var (what, target) in new (string, Control)[] { ("count", ToggleButtonOf(BackupGroup.Attention)), ("name", Line("photos").GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First(b => b.IsEffectivelyVisible)), ("button", Named("Restore files from photos")) })
                {
                    target.Focus(NavigationMethod.Tab); await ctx.Driver.PumpAsync(150);
                    ctx.Snapshot(host, $"focus on a {what}{(dark ? " dark" : "")}", $"Reached by keyboard: a {what} with its ring.");
                }
                host.RequestedThemeVariant = light;
            }
            Row("virtual-machines"); Named("Run virtual-machines now").Focus(NavigationMethod.Tab); ctx.Driver.Pump();
            // Tab goes along the row, then out of the list: not through fifteen rows.
            for (var i = 0; i < 6 && FocusedRow() is not null; i++) { host.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None); ctx.Driver.Pump(); }
            Assert.Null(FocusedRow());
            host.KeyPressQwerty(PhysicalKey.F, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control); ctx.Driver.Pump();
            await ctx.Driver.PumpAsync(200);
            Assert.True(listView.OpenMenu!.FindControl<TextBox>("SearchBox")!.IsFocused);
            await CloseMenu();
            Assert.True(Title(BackupColumn.Name).IsFocused);
            // Due in an hour: tomorrow, late in the evening (GitHub, 23:37 on 28 December 2026).
            Assert.Matches(@"^photos\. Last backup: 19h ago\. Health: Checked 15h ago\. Next run: (Today|Tomorrow)", Row("photos").SpokenLabel);

            // Run now makes way for Stop, which takes the focus on.
            Named("Run virtual-machines now").Focus(NavigationMethod.Tab);
            Card("virtual-machines").SetRunning(); await ctx.Driver.PumpAsync(150);
            Assert.Equal("Stop virtual-machines", FocusedName());
            Card("virtual-machines").EndQueuedWait(); await ctx.Driver.PumpAsync(150);
            Assert.Equal("Run virtual-machines now", FocusedName());

            // A card opened far down comes into view; one opened under another
            // that closes stays where it was clicked.
            var scroll = Find<ScrollViewer>("RowsScroller");
            double Top(string n) => Line(n).TranslatePoint(default, scroll)!.Value.Y;
            ClickAt(Line("virtual-machines"), 0.45); await ctx.Driver.PumpAsync(150);
            Assert.True(Top("virtual-machines") >= 0 && Line("virtual-machines").GetVisualParent<Control>()!.Bounds.Height + Top("virtual-machines") <= scroll.Viewport.Height + 1, "the last row's card is in view");
            ctx.Snapshot(host, "the last row opened", "The last row opened: its card is scrolled into view.");
            scroll.Offset = default; ctx.Driver.Pump();
            ClickAt(Line("photos"), 0.45); await ctx.Driver.PumpAsync(100);
            var was = Top("music-library");
            ClickAt(Line("music-library"), 0.45); await ctx.Driver.PumpAsync(150);
            Assert.True(Top("music-library") >= 0 && Top("music-library") <= was + 0.5);
            host.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); ctx.Driver.Pump(); // from anywhere on the page
            Assert.DoesNotContain(list.Rows, r => r.IsOpen);
            scroll.Offset = default; ctx.Driver.Pump();
            // More.
            var more = Line("photos").GetVisualDescendants().OfType<Button>().Last(b => b.IsEffectivelyVisible);
            ClickAt(more); await ctx.Driver.PumpAsync(300);
            var items = ((MenuFlyout)more.Flyout!).Items.OfType<MenuItem>().Select(i => (string)i.Header!).ToList();
            Assert.Equal(["Edit backup settings", "Activity"], items[..2]);
            Assert.Equal(["Verify", "Move up", "Move down", "Remove backup…"], items[^4..]);
            ctx.Snapshot(host, "more", "A row's More: edit, activity, mount, verify, move up and down, remove.");
            more.Flyout.Hide(); ctx.Driver.Pump();

            // The smallest window.
            host.Width = 920; host.Height = 620; await ctx.Driver.PumpAsync(300);
            Assert.True(Find<BackupList>("BackupsList").IsNarrow);
            Assert.Equal(("Check failed · 23h ago", "fail"), (Row("databases").LastRun, Row("databases").LastRunTone));
            Assert.Equal("20h ago", Row("mail-archive").LastRun);
            ctx.Snapshot(host, "smallest width", "The smallest window: health and destination leave the rows, but databases, backed up well, says that its check failed; Select is still on the counts' line.");
            menu = await Open(BackupColumn.LastRun); // the health filter has moved here
            Assert.Contains("No checks set up", Choices(menu));
            ctx.Snapshot(host, "last backup menu smallest", "The smallest window: Last backup's menu also filters by health, which has no column here.");
            await CloseMenu();
            menu = await Open(BackupColumn.Name);
            Assert.Contains("Office NAS", Choices(menu));
            ctx.Snapshot(host, "name menu smallest", "The smallest window: Backup's menu has the search and the destinations.");
            await CloseMenu();
            host.Width = 1280; host.Height = 820; await ctx.Driver.PumpAsync(200);

            ThemeVariant? theme = host.RequestedThemeVariant;
            host.RequestedThemeVariant = ThemeVariant.Dark;
            ClickAt(Line("music-library"), 0.45); await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(host, "dark", "Dark: the list with music-library opened.");
            host.RequestedThemeVariant = theme;

            release.SetResult();
            await Until(() => vm.Cards.All(c => !c.IsRunning), "all ended");
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(engine.Calls.Skip(before), c => c.Contains("(documents,"));
            Assert.Contains(engine.Calls.Skip(before), c => c.Contains("(accounting,"));

            // Remembered: another window starts with the list.
            using var next = new BackupsViewModel();
            Assert.True(next.IsList);
            Assert.Equal(15, next.List.Rows.Count);

            // Back to cards: the list lets go of its rows.
            ClickAt(Find<RadioButton>("CardsChoice"));
            Assert.True(vm.IsCards);
            Assert.Empty(list.Rows);
            await ctx.Driver.PumpAsync(200);
            Assert.True(Find<Border>("HealthNotice").IsEffectivelyVisible);

            Avalonia.Controls.Primitives.ToggleButton ToggleButtonOf(BackupGroup g) => Find<ItemsControl>("CountsList").GetVisualDescendants()
                .OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(b => b.DataContext is BackupCount c && c.Group == g);
        }
        finally
        {
            ServiceLocator.Config.Update(cfg => (cfg.Preferences.BackupsLayout, cfg.BackupsInSavedOrder) = (BackupsLayout.Cards, false)); // shared with the tests after this one
            release.TrySetResult();
            engine.HoldBackup = null;
            ctx.Driver.WaitFor(() => vm.Cards.All(c => !c.IsRunning), 20000);
        }
    }
}
