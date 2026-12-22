using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// Real interaction tests — fire pointer events at pixel coords and
/// assert both the VM state AND the visible control state. The
/// snapshot-only scenarios (S01-S25) verify rendering; these verify
/// the wiring between user click and bound state, which is where
/// most "looks fine but doesn't work" bugs live (we caught the
/// destination-row regression with this pattern after 25 snapshot
/// scenarios missed it).
///
/// Each test seeds a minimal VM, materialises the real view, fires
/// a real click via Avalonia.Headless's MouseDown/MouseUp, pumps the
/// dispatcher, and asserts.
/// </summary>
public class InteractionTests
{
    // ---- helpers ----

    private static void ResetConfig() =>
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Backups.Clear();
            cfg.Destinations.Clear();
        });

    private static void Settle(Window window, int passes = 4)
    {
        for (int i = 0; i < passes; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Point ClickAt(Window window, Visual element)
    {
        // TranslatePoint returns null (and Bounds is empty) until the
        // element is arranged. The old `?? default` silently clicked at
        // the window origin when layout hadn't settled yet — the source
        // of rare "click didn't register" flakes under session load.
        // Wait for a real position instead of guessing.
        Point? pt = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var b = element.Bounds;
            if (b.Width > 0 && b.Height > 0)
                pt = element.TranslatePoint(new Point(b.Width / 2, b.Height / 2), window);
            if (pt is not null) break;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(15);
        }
        if (pt is null)
            throw new InvalidOperationException(
                $"Element {element.GetType().Name} never got a valid window position to click.");
        window.MouseDown(pt.Value, MouseButton.Left);
        window.MouseUp(pt.Value, MouseButton.Left);
        for (int i = 0; i < 4; i++) Dispatcher.UIThread.RunJobs();
        return pt.Value;
    }

    /// <summary>Pump the dispatcher until <paramref name="condition"/>
    /// holds or the timeout lapses. Post-click state can settle a beat
    /// after the event under session load; asserting through this keeps
    /// the tests honest without being timing-brittle.</summary>
    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Dispatcher.UIThread.RunJobs();
            System.Threading.Thread.Sleep(15);
        }
        return condition();
    }

    // ---- 1: Banner attention-pill click jumps to the backup ----

    [AvaloniaFact]
    public void BannerAttentionPill_Click_FiresJumpToBackup()
    {
        ResetConfig();
        var dest = new Destination { Name = "D", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\fake" };
        var failed = new Backup
        {
            Id = "id-fail",
            Name = "Photos",
            SourcePaths = { @"D:\fake-source" },
            LastRunStatus = BackupRunStatus.Failed,
            LastRunSummary = "boom",
            LastRunEndUtc = DateTime.UtcNow.AddMinutes(-1),
        };
        failed.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(failed); });

        var listVm = new BackupsViewModel();
        string? jumpedTo = null;
        listVm.JumpToBackupRequested += id => jumpedTo = id;

        var view = new BackupsView { DataContext = listVm };
        var window = new Window { Width = 1100, Height = 760, Content = view };
        try
        {
            window.Show();
            Settle(window);

            // The attention-pill renders inside the banner — find the
            // Button with class "attention-pill". We don't simulate the
            // click via the visual tree because the pill itself can be
            // routed through the pointer pipeline cleanly.
            // The notice is rebuilt when Backspace refreshes its state (also on
            // start-up since U043), which can replace the pill between finding
            // it and clicking it. Click the pill that is current at that moment;
            // a replaced one is retried, a pill that never works still fails.
            Button pill = null!;
            var clicked = default(Point);
            for (var attempt = 0; attempt < 5 && jumpedTo != failed.Id; attempt++)
            {
                Settle(window);
                pill = view.GetVisualDescendants().OfType<Button>()
                    .First(b => b.Classes.Contains("attention-pill"));
                if (!WaitUntil(() => pill.IsEffectivelyEnabled && pill.Command is not null, 1000)) continue;
                clicked = ClickAt(window, pill);
                WaitUntil(() => jumpedTo == failed.Id, 1000);
            }

            // This has failed only late in full-suite runs; name what received the click.
            Assert.True(WaitUntil(() => jumpedTo == failed.Id),
                $"JumpToBackupRequested never fired with '{failed.Id}' (got '{jumpedTo}'). " +
                $"Hit at {clicked}: {window.InputHitTest(clicked)?.GetType().Name ?? "nothing"}; " +
                $"pills={view.GetVisualDescendants().OfType<Button>().Count(b => b.Classes.Contains("attention-pill"))}, " +
                $"enabled={pill.IsEffectivelyEnabled}, canExecute={pill.Command?.CanExecute(pill.CommandParameter)}.");
        }
        finally
        {
            window.Close();
            listVm.Dispose();
        }
    }

    // ---- 1b: PickDestination Next button enables after selection ----

    [AvaloniaFact]
    public void PickDestinationNextButton_EnablesAfterSelection()
    {
        // The Next button binds IsEnabled to SelectedDestination via
        // IsNotNull. Pin the binding propagation: setting the VM
        // property must flip the Button's IsEnabled to true. The
        // S04 snapshot suggested the button stayed disabled visually
        // even with SelectedDestination set — this test reproduces
        // that against the real layout.
        ResetConfig();
        var d1 = new Destination { Id = "a", Name = "A", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\a" };
        var d2 = new Destination { Id = "b", Name = "B", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\b" };
        var b = new Backup { Name = "T", SourcePaths = { @"D:\src" } };
        b.Targets.Add(new BackupTarget { DestinationId = d1.Id, StorageName = "p" });
        b.Targets.Add(new BackupTarget { DestinationId = d2.Id, StorageName = "s" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(d1); cfg.Destinations.Add(d2); cfg.Backups.Add(b); });

        var vm = new RestoreViewModel { SelectedBackup = b };
        vm.SourcesForBackup.Add(new SourcePickRow(b.SourcePaths[0], vm, isSelected: true));
        vm.DestinationsForBackup.Add(d1);
        vm.DestinationsForBackup.Add(d2);
        vm.DestinationPickRows.Add(new DestinationPickRow(d1));
        vm.DestinationPickRows.Add(new DestinationPickRow(d2));
        vm.CurrentStep = RestoreViewModel.Step.PickDestination;

        var view = new RestoreView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 760, Content = view };
        try
        {
            window.Show();
            Settle(window, passes: 6);

            Button FindNext() => view.GetVisualDescendants()
                .OfType<Button>()
                .Where(btn => btn.IsVisible && btn.Classes.Contains("primary"))
                .FirstOrDefault(btn =>
                {
                    var t = btn.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text).FirstOrDefault()
                          ?? (btn.Content as string ?? "");
                    return t.Contains("revision", StringComparison.OrdinalIgnoreCase);
                }) ?? throw new InvalidOperationException("No Next button found.");

            var next = FindNext();
            Assert.False(next.IsEffectivelyEnabled,
                "Next should start disabled when no destination is picked.");

            vm.SelectedDestination = d1;
            Settle(window, passes: 6);
            Assert.True(next.IsEffectivelyEnabled,
                "Next stayed disabled after SelectedDestination was set — IsNotNull binding regressed.");
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    // ---- 2: Restore PickSource checkbox toggling drives HasAnyCheckedSource ----

    [AvaloniaFact]
    public void RestorePickSource_CheckboxToggle_UpdatesHasAnyCheckedSource()
    {
        ResetConfig();
        var dest = new Destination { Name = "D", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\d" };
        var b = new Backup { Name = "Multi", SourcePaths = { @"D:\src1", @"D:\src2", @"D:\src3" } };
        b.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(b); });

        var vm = new RestoreViewModel { SelectedBackup = b };
        foreach (var s in b.SourcePaths)
            vm.SourcesForBackup.Add(new SourcePickRow(s, vm, isSelected: true));
        vm.CurrentStep = RestoreViewModel.Step.PickSource;

        var view = new RestoreView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 760, Content = view };
        try
        {
            window.Show();
            Settle(window);

            // All three start checked → HasAnyCheckedSource true.
            Assert.True(vm.HasAnyCheckedSource);

            // Find the first row's CheckBox and click it to UNCHECK.
            var checkboxes = view.GetVisualDescendants()
                .OfType<CheckBox>()
                .Where(c => c.DataContext is SourcePickRow)
                .ToList();
            Assert.Equal(3, checkboxes.Count);
            ClickAt(window, checkboxes[0]);
            Assert.True(WaitUntil(() => !((SourcePickRow)checkboxes[0].DataContext!).IsSelected),
                "First row stayed selected after its checkbox was clicked.");

            // Uncheck the rest. After all are unchecked, HasAnyCheckedSource
            // should flip false (the Next-button enable gate).
            ClickAt(window, checkboxes[1]);
            ClickAt(window, checkboxes[2]);
            Assert.True(WaitUntil(() => !vm.HasAnyCheckedSource),
                "HasAnyCheckedSource stayed true after all rows were unchecked.");
        }
        finally
        {
            window.Close();
            vm.Dispose();
        }
    }

    // ---- 3: Restore PickRevision row selection updates SelectedRevision ----

    [AvaloniaFact]
    public void RestorePickRevision_RowClick_UpdatesSelectedRevision()
    {
        ResetConfig();
        var dest = new Destination { Name = "D", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\d" };
        var b = new Backup { Name = "RevTest", SourcePaths = { @"D:\src" } };
        b.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(b); });

        var vm = new RestoreViewModel
        {
            SelectedBackup = b,
            SelectedDestination = dest,
            SelectedSourcePath = b.SourcePaths[0],
            MultiSourceMode = false,
        };
        vm.SourcesForBackup.Add(new SourcePickRow(b.SourcePaths[0], vm, isSelected: true));
        vm.DestinationsForBackup.Add(dest);
        vm.DestinationPickRows.Add(new DestinationPickRow(dest, isSelected: true));

        // Three revisions, none initially selected.
        for (int i = 3; i >= 1; i--)
            vm.Revisions.Add(new RevisionSummary(i, DateTime.UtcNow.AddDays(-(4 - i)), 100, 1024));
        vm.CurrentStep = RestoreViewModel.Step.PickRevision;

        var view = new RestoreView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 820, Content = view };
        window.Show();
        Settle(window);

        // Click the second revision (#2). The ListBox is bound to
        // Revisions; clicking should set SelectedRevision on the VM.
        var listbox = view.GetVisualDescendants().OfType<ListBox>().First();
        var rowItems = listbox.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        Assert.Equal(3, rowItems.Count);
        ClickAt(window, rowItems[1]);
        Assert.True(WaitUntil(() => vm.SelectedRevision is not null),
            "SelectedRevision never updated after the row click.");
        Assert.Equal(2, vm.SelectedRevision!.Value.Number);
        window.Close();
    }

    // ---- 4: Restore PickFiles search filter narrows the list ----

    [AvaloniaFact]
    public void RestorePickFiles_Search_FindsAcrossTheWholeTree()
    {
        ResetConfig();
        var dest = new Destination { Name = "D", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\d" };
        var b = new Backup { Name = "Filter", SourcePaths = { @"D:\src" } };
        b.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(b); });

        var vm = new RestoreViewModel
        {
            SelectedBackup = b,
            SelectedDestination = dest,
            SelectedSourcePath = b.SourcePaths[0],
            SelectedRevision = new RevisionSummary(1, DateTime.UtcNow, 0, 0),
        };
        var tree = vm.ShowTree(new[] { "Documents/notes.txt", "Documents/budget.csv", "Photos/cat.jpg", "Photos/dog.jpg" }
            .Select(p => new RevisionTreeNode(p, false, 1024, DateTime.UtcNow)));
        // The tree shows the top level: two folders, nothing searched.
        Assert.True(WaitUntil(() => tree.Rows.Count == 2));
        Assert.Equal(new[] { "Documents", "Photos" }, tree.Rows.Select(r => r.Name));
        Assert.True(tree.ShowingTree);

        tree.SearchText = "Photos";
        _ = tree.SearchNowAsync();
        // The folder named, shown closed with its two files inside.
        Assert.True(WaitUntil(() => tree.Hits.Count == 1 && tree.Found.Count == 1), "the folder");
        Assert.Equal("Photos", tree.Hits[0].Path);
        Assert.True(tree.Found[0].IsHit);
        Assert.False(tree.Found[0].IsExpanded);
        Assert.True(tree.ShowingList);

        // A name's pattern looks at names only.
        tree.SearchText = "*.csv";
        _ = tree.SearchNowAsync();
        Assert.True(WaitUntil(() => tree.Hits.Count == 1 && tree.Hits[0].Path == "Documents/budget.csv"));

        tree.SearchText = "nothing-matches-xyz";
        _ = tree.SearchNowAsync();
        Assert.True(WaitUntil(() => tree.Hits.Count == 0 && tree.SearchStatus.Contains("0 found")), tree.SearchStatus);

        tree.SearchText = "";
        Assert.True(tree.ShowingTree);
    }

    // ---- 5: Restore PickTarget radio toggle drives TargetOriginalSource ----

    [AvaloniaFact]
    public void RestorePickTarget_RadioToggle_DrivesTargetOriginalSource()
    {
        ResetConfig();
        var vm = new RestoreViewModel
        {
            SelectedSourcePath = @"D:\source",
            CustomTargetPath  = @"D:\custom-target",
            TargetOriginalSource = true,
        };
        vm.CurrentStep = RestoreViewModel.Step.PickTarget;
        var view = new RestoreView { DataContext = vm };
        var window = new Window { Width = 1100, Height = 820, Content = view };
        window.Show();
        Settle(window);

        var radios = view.GetVisualDescendants()
            .OfType<RadioButton>()
            .Where(r => r.GroupName == "target")
            .ToList();
        Assert.Equal(2, radios.Count);

        // Currently TargetOriginalSource=true, so radios[0] is checked.
        // Click the second radio (different folder).
        ClickAt(window, radios[1]);
        Assert.True(WaitUntil(() => !vm.TargetOriginalSource),
            "TargetOriginalSource stayed true after clicking 'different folder'.");

        // Toggle back.
        ClickAt(window, radios[0]);
        Assert.True(WaitUntil(() => vm.TargetOriginalSource),
            "TargetOriginalSource stayed false after clicking 'original source'.");
        window.Close();
    }

    // ---- 6: Backup-card action buttons resolve to commands ----

    [AvaloniaFact]
    public void BackupCardActions_ButtonsResolveToCommands()
    {
        ResetConfig();
        var dest = new Destination { Name = "D", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\d" };
        var b = new Backup
        {
            Name = "Hello",
            SourcePaths = { @"D:\src" },
            LastRunStatus = BackupRunStatus.Success,
            LastRunEndUtc = DateTime.UtcNow.AddHours(-1),
        };
        b.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(b); });

        var listVm = new BackupsViewModel();
        var view = new BackupsView { DataContext = listVm };
        var window = new Window { Width = 1100, Height = 760, Content = view };
        window.Show();
        Settle(window);

        // Walk the BackupCard's action strip — every button must
        // resolve to a non-null Command, otherwise the visual button
        // is a no-op (the user reported this exact silent-disable
        // pattern with Run-now earlier).
        var card = view.GetVisualDescendants().OfType<BackupCard>().First();
        var labelled = card.GetVisualDescendants()
            .OfType<Button>()
            .Select(btn => new
            {
                Button = btn,
                Label  = btn.GetVisualDescendants().OfType<TextBlock>()
                            .Select(t => t.Text).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                          ?? (btn.Content as string ?? ""),
            })
            .ToList();

        foreach (var name in new[] { "Run now", "Restore files", "Verify" })
        {
            var hit = labelled.FirstOrDefault(x => string.Equals(x.Label?.Trim(), name, StringComparison.OrdinalIgnoreCase));
            Assert.True(hit is not null, $"BackupCard is missing the '{name}' button entirely.");
            Assert.True(hit!.Button.Command is not null,
                $"'{name}' button has no bound Command — clicking it would silently no-op.");
        }
        var more = card.FindControl<Button>("MoreActionsButton")!;
        ClickAt(window, more);
        var menu = Assert.IsType<MenuFlyout>(more.Flyout);
        Assert.True(menu.IsOpen);
        var edit = Assert.Single(menu.Items.OfType<MenuItem>(), i => Equals(i.Header, "Edit backup settings"));
        Assert.Same(listVm.EditCommand, edit.Command);
        Assert.Same(card.DataContext, edit.CommandParameter);
        Assert.True(edit.IsEnabled);
        menu.Hide();
        window.Close();
    }

    // ---- 7: Onboarding "Next" button gates on having a source ----

    [AvaloniaFact]
    public void OnboardingStep1_Next_DisabledUntilSourceAdded()
    {
        ResetConfig();
        var win = new OnboardingWindow(seed: null, isFirstBackup: true) { Width = 900, Height = 760 };
        win.Show();
        Settle(win);

        // Hunt for the step-1 "Next" button. Onboarding labels its
        // forward button differently per step; on step 1 it's
        // "Next: pick a destination" (or similar).
        var primaries = win.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.Classes.Contains("primary"))
            .ToList();
        // At least one primary button exists on step 1.
        Assert.NotEmpty(primaries);

        var vm = (OnboardingViewModel)win.DataContext!;
        // No sources → forward command's CanExecute should be false
        // OR Next button should be IsEnabled=false. We assert via the
        // command path because the button might have a CanExecute
        // gate rather than IsEnabled binding.
        var nextLikely = primaries.FirstOrDefault(b =>
        {
            var label = b.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).FirstOrDefault();
            return label is not null && label.Contains("Next", StringComparison.OrdinalIgnoreCase);
        });
        if (nextLikely?.Command is { } cmd)
            Assert.False(cmd.CanExecute(nextLikely.CommandParameter),
                "Onboarding step-1 Next button should be disabled with no sources picked.");

        // After adding a source, the Next path should open.
        vm.SourceChips.Add(new SourceChipVm(@"D:\test-source"));
        Settle(win);
        if (nextLikely?.Command is { } cmd2)
            Assert.True(cmd2.CanExecute(nextLikely.CommandParameter),
                "Onboarding Next stayed disabled after a source was added.");
        win.Close();
    }

    // ---- 8: Settings accent picker actually changes the Accent property ----

    [AvaloniaFact]
    public void SettingsAccent_Selection_PersistsToConfig()
    {
        ResetConfig();
        var vm = new SettingsViewModel();
        var initial = vm.Accent;

        // Pick whichever variant differs from the current one.
        var different = vm.AvailableAccents.First(a => a != initial);
        vm.Accent = different;
        TestHelpers.SettingsSaves.Done();

        Assert.Equal(different, vm.Accent);
        Assert.Equal(different, ServiceLocator.Config.Current.Preferences.Accent);
    }

    // ---- 9: Settings language (P011): System first, saved by code ----

    [AvaloniaFact]
    public void SettingsLanguage_Selection_PersistsToConfig_and_starts_at_System()
    {
        ResetConfig();
        var vm = new SettingsViewModel();
        // Settings saved before the choice existed have no language: System.
        Assert.Equal("", vm.Language!.Code);
        Assert.Equal("System", vm.Language.Name);
        Assert.Equal(new[] { "", "en", "fr", "es", "it", "pt-BR", "de" }, vm.AvailableLanguages.Select(l => l.Code));
        Assert.Equal("Português (Brasil)", vm.AvailableLanguages.Single(l => l.Code == "pt-BR").Name);

        vm.Language = vm.AvailableLanguages.Single(l => l.Code == "fr");
        TestHelpers.SettingsSaves.Done();
        Assert.Equal("fr", ServiceLocator.Config.Current.Preferences.Language);
        // Reopened, Settings shows the saved choice.
        Assert.Equal("fr", new SettingsViewModel().Language!.Code);

        vm.Language = vm.AvailableLanguages[0];
        TestHelpers.SettingsSaves.Done();
        Assert.Equal("", ServiceLocator.Config.Current.Preferences.Language);
    }

    /// <summary>U388 (owner, 12 December 2026): "at the very least it should
    /// offer a popup to restart now (like when updating)". Another language
    /// is saved first, then a restart is offered; the language already shown,
    /// or a declined offer, restarts nothing.</summary>
    [AvaloniaFact]
    public async Task Choosing_another_language_offers_to_restart_now()
    {
        ResetConfig();
        var offered = new System.Collections.Generic.List<string>(); var restarts = 0; var accept = true;
        string? savedAtRestart = null;
        SettingsViewModel.LanguageRestartOfferOverride = name => { offered.Add(name); return Task.FromResult(accept); };
        SettingsViewModel.LanguageRestartOverride = () => { restarts++; savedAtRestart = ServiceLocator.Config.Current.Preferences.Language; return true; };
        try
        {
            var vm = new SettingsViewModel();
            var shown = vm.AvailableLanguages.Single(l => l.Code.Equals(Backspace.Localization.Tr.InUse.Name, StringComparison.OrdinalIgnoreCase));
            var other = vm.AvailableLanguages.First(l => l.Code.Length > 0 && l != shown);
            vm.Language = other;
            for (var i = 0; i < 500 && restarts == 0; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            Assert.Equal(new[] { other.Name }, offered);
            Assert.Equal(1, restarts);
            Assert.Equal(other.Code, savedAtRestart); // saved before Backspace quits

            vm.Language = shown; // the language already shown: nothing to restart for
            accept = false;
            vm.Language = other; // declined: no restart
            for (var i = 0; i < 500 && offered.Count < 2; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            await TestHelpers.SettingsSaves.DoneAsync();
            Assert.Equal(new[] { other.Name, other.Name }, offered);
            Assert.Equal(1, restarts);
            Assert.Equal(other.Code, ServiceLocator.Config.Current.Preferences.Language);
        }
        finally
        {
            SettingsViewModel.LanguageRestartOfferOverride = null; SettingsViewModel.LanguageRestartOverride = null;
            ServiceLocator.Config.Update(cfg => cfg.Preferences.Language = ""); // the next test starts at System
        }
    }

    /// <summary>U388 (owner, 13 December 2026: "If this is handled by background
    /// service, why bother the user (the restart is harmless)?"): work in this
    /// window holds the restart up; Backspace offers to restart once it ends,
    /// and does so once. Declined, or the language put back, nothing restarts.</summary>
    [AvaloniaFact]
    public async Task A_restart_held_up_by_work_in_this_window_happens_when_it_ends()
    {
        ResetConfig();
        var attempts = 0; var busyFor = 2; var waitOffers = 0; var acceptWait = true;
        SettingsViewModel.LanguageRestartOfferOverride = _ => Task.FromResult(true);
        SettingsViewModel.LanguageRestartOverride = () => ++attempts > busyFor; // false while the window's work runs
        SettingsViewModel.LanguageRestartWaitOfferOverride = () => { waitOffers++; return Task.FromResult(acceptWait); };
        SettingsViewModel.RestartWhenIdlePoll = TimeSpan.FromMilliseconds(20);
        async Task Pump(int ms) { var end = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); } }
        async Task Until(Func<bool> done) { for (var i = 0; i < 2000 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); } }
        try
        {
            var vm = new SettingsViewModel();
            var shown = vm.AvailableLanguages.Single(l => l.Code.Equals(Backspace.Localization.Tr.InUse.Name, StringComparison.OrdinalIgnoreCase));
            var other = vm.AvailableLanguages.First(l => l.Code.Length > 0 && l != shown);

            vm.Language = other;
            await Until(() => attempts > busyFor); // once the choice is saved, off this thread
            await Pump(300);
            Assert.Equal(1, waitOffers);
            Assert.Equal(busyFor + 1, attempts); // tried at once, then while busy, then restarted; no more after

            // Declined: no further attempt.
            attempts = 0; acceptWait = false; vm.Language = shown; vm.Language = other;
            await Until(() => waitOffers == 2); await Pump(300);
            Assert.Equal(2, waitOffers); Assert.Equal(1, attempts);

            // Waiting, then the language put back: nothing restarts.
            attempts = 0; busyFor = int.MaxValue; acceptWait = true; vm.Language = shown; vm.Language = other;
            await Until(() => attempts >= 2);
            Assert.True(attempts >= 2);
            vm.Language = shown;
            await TestHelpers.SettingsSaves.DoneAsync(); await Pump(100); var settled = attempts; await Pump(200);
            Assert.Equal(settled, attempts);
        }
        finally
        {
            SettingsViewModel.LanguageRestartOfferOverride = null; SettingsViewModel.LanguageRestartOverride = null;
            SettingsViewModel.LanguageRestartWaitOfferOverride = null; SettingsViewModel.RestartWhenIdlePoll = TimeSpan.FromSeconds(2);
            ServiceLocator.Config.Update(cfg => cfg.Preferences.Language = "");
        }
    }

    [Fact]
    public void Starting_in_a_chosen_language_sets_only_the_texts_language()
    {
        var (ui, format, defaultUi) = (CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture, CultureInfo.DefaultThreadCurrentUICulture);
        try
        {
            Assert.Equal("de", Backspace.Localization.Tr.Use("de").Name);
            Assert.Equal("de", CultureInfo.CurrentUICulture.Name);
            Assert.Equal(format, CultureInfo.CurrentCulture); // dates and numbers keep the computer's format
            // Empty follows the computer's language, which this test machine sets.
            Assert.Equal(Backspace.Localization.Tr.Choose(null, Backspace.Localization.Tr.Computer).Name, Backspace.Localization.Tr.Use("").Name);
        }
        finally { CultureInfo.CurrentUICulture = ui; CultureInfo.DefaultThreadCurrentUICulture = defaultUi; }
    }
}
