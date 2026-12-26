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
/// Backups can show them as a list, one row each, with counts, search, a
/// destination filter, sorting, and running several at once; a row opens its
/// card beneath it. The choice is remembered.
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
            Assert.Equal("Checked 3h ago", Row("documents").Health);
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
            Assert.True(last.TranslatePoint(new Point(0, last.Bounds.Height), scroller)!.Value.Y <= scroller.Bounds.Height + 0.5, $"The fifteenth row is cut off (search {Find<TextBox>("SearchBox").Bounds.Width}, destinations {Find<ComboBox>("DestinationFilter").Bounds.Width}, page {list.IsNarrow} {Find<ItemsControl>("CountsList").Bounds.Width}).");
            Assert.Single(Find<ItemsControl>("CountsList").GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Where(b => b.IsVisible)
                .Select(b => b.TranslatePoint(default, host)!.Value.Y).Distinct());
            ctx.Snapshot(host, "list", "Fifteen backups in the usual window: one row each, with the counts, search, destination filter and Select above; code-and-projects runs at 43%.");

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
            var searchWidth = Find<TextBox>("SearchBox").Bounds.Width;
            Assert.True(searchWidth >= 130, $"the search has {searchWidth} px");
            ctx.Driver.EnterText(page, "SearchBox", "wasabi");
            Assert.Equal(searchWidth, Find<TextBox>("SearchBox").Bounds.Width); // still, though fewer counts show
            Assert.Equal(["code-and-projects", "website", "databases"], Shown());
            Assert.Equal((3, 1, 1), (Count(BackupGroup.All), Count(BackupGroup.Failed), Count(BackupGroup.Running))); // of what the search leaves
            ctx.Driver.EnterText(page, "SearchBox", "office dumps");
            Assert.Equal(["databases"], Shown());
            ctx.Driver.EnterText(page, "SearchBox", "nothing like it");
            Assert.True(list.IsNoMatch);
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(host, "nothing matches", "A search nothing matches: \"No backup matches.\" with Show all.");
            ClickAt(Find<Button>("ClearSearchButton"));
            Assert.False(list.IsNoMatch);
            list.ShowAllCommand.Execute(null); ctx.Driver.Pump();
            Assert.Equal((15, ""), (list.Rows.Count, Find<TextBox>("SearchBox").Text));

            // One destination.
            Find<ComboBox>("DestinationFilter").SelectedItem = list.Destinations.Single(d => d.Name == "My Passport"); ctx.Driver.Pump();
            Assert.Equal(["documents", "photos", "office-share", "video-projects", "family-videos"], Shown());
            Find<ComboBox>("DestinationFilter").SelectedIndex = 0; ctx.Driver.Pump();

            // A column: up, down, then the backups' own order.
            var own = Shown();
            void Sort(BackupColumn column) { ClickAt(Find<BackupColumns>("Header").Children[(int)column]); }
            Sort(BackupColumn.Name);
            Assert.Equal(own.Order(StringComparer.CurrentCultureIgnoreCase), Shown());
            Assert.Equal("↑", list.Columns[0].Arrow);
            Sort(BackupColumn.Name);
            Assert.Equal(own.OrderDescending(StringComparer.CurrentCultureIgnoreCase), Shown());
            Sort(BackupColumn.Name);
            Assert.Equal(own, Shown());
            Sort(BackupColumn.LastRun);
            Assert.Equal(["code-and-projects", "notes", "website"], Shown()[..3]);
            Assert.Equal("virtual-machines", Shown()[^1]);
            Sort(BackupColumn.Health);
            Assert.Equal("databases", Shown()[0]);
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(host, "sorted by health", "Sorted by Health, the worst first: databases, whose check failed, is at the top; an arrow marks the column.");
            Sort(BackupColumn.Health); Sort(BackupColumn.Health);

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
            ctx.Driver.EnterText(page, "SearchBox", "documents");
            Assert.Equal("3 selected · 1 already running · 2 not shown", list.SelectedLabel);
            ClickAt(Find<CheckBox>("SelectAllBox"), 0.05);
            Assert.False(Find<CheckBox>("SelectAllBox").IsChecked);
            ClickAt(Find<CheckBox>("SelectAllBox"), 0.05);
            Assert.True(Find<CheckBox>("SelectAllBox").IsChecked);
            ctx.Driver.EnterText(page, "SearchBox", "");
            // The failed one is started from among the failed: it stays there.
            ToggleButtonOf(BackupGroup.Failed).IsChecked = true; ctx.Driver.Pump();
            Assert.Equal("Run 2 now", list.RunSelectedLabel);
            var before = engine.Calls.Count;
            ClickAt(Find<Button>("RunSelectedButton"));
            Assert.False(list.IsSelecting);
            await Until(() => Card("documents").IsRunning && Card("accounting").IsRunning, "both started");
            await Until(() => Card("documents").IsQueued, "documents waits for code-and-projects (same destination)");
            await ctx.Driver.PumpAsync(300);
            Assert.Equal(["accounting", "databases"], Shown());
            Assert.Equal(searchWidth, Find<TextBox>("SearchBox").Bounds.Width);
            Assert.Equal((2, 2, 1), (Count(BackupGroup.Failed), Count(BackupGroup.Running), Count(BackupGroup.Queued)));
            ctx.Snapshot(host, "a failed one runs again", "Among the failed, accounting now runs: it stays in the list, and is counted both as Failed, its last result, and as Running.");
            ToggleButtonOf(BackupGroup.All).IsChecked = true; await ctx.Driver.PumpAsync(200);
            Assert.Equal("Queued", Row("documents").LastRun);
            // Starting them moved nothing: the search gave its room to Queued.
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
            Assert.True(Find<TextBox>("SearchBox").IsFocused);
            Assert.StartsWith("photos. Last backup: 19h ago. Health: Checked 15h ago. Next run: Today", Row("photos").SpokenLabel);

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
            ctx.Snapshot(host, "smallest width", "The smallest window: health and destination leave the rows, but databases, backed up well, says that its check failed; the counts and the tools have a line each.");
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
