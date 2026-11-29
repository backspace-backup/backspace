using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U265 (owner, 28 November 2026): "Why does it show a View logs button under
/// 9 days ago? Seems useless here. Conversely, right now my instance says
/// Backup health Restore check failed - 4h ago and there is no View logs
/// button below (which would make sense). Make sure the view logs button
/// shows up nicely where really appropriate only." A missed schedule (the
/// last backup was fine, 9 days ago) has no View logs; a run with warnings and
/// a failed run have one under Last backup; a failed restore check has one
/// under Backup health. Each comes with Retry (U281), small and in the tile's
/// own hue (U265, second round).
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S113_ViewLogsWhereItHelps : ScenarioBase
{
    protected override string ScenarioName => "S113-view-logs-where-it-helps";

    [AvaloniaFact] public async Task Run_S113() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("disk") };
        Backup Make(string name, double daysAgo, BackupRunStatus last, string summary)
        {
            var b = new Backup { Name = name, SourcePaths = { ctx.MakeSource(name, targetBytes: 4096) }, Schedule = TestSchedules.DueInAnHour(),
                CreatedUtc = now.AddDays(-60), LastSuccessUtc = last == BackupRunStatus.Failed ? now.AddDays(-3) : now.AddDays(-daysAgo),
                LastRunStatus = last, LastRunStartUtc = now.AddDays(-daysAgo).AddMinutes(-5), LastRunEndUtc = now.AddDays(-daysAgo), LastRunSummary = summary };
            b.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
            return b;
        }
        var missed = Make("local_d", 9, BackupRunStatus.Success, "27.42 MB uploaded · 150 new / 195 mod / 0 rem · in 1m 29s");
        var checkFailed = Make("local_c", 16 / 24.0, BackupRunStatus.Success, "387.14 MB uploaded · 37 new / 201 mod / 0 rem · in 9m 13s");
        checkFailed.LastVerifyUtc = now.AddHours(-4); checkFailed.LastVerifyPass = false; checkFailed.LastVerifyWasSample = true;
        checkFailed.LastVerifySummary = "Restore check (1% of files)\n«Disk»: rev 25 · 4 files could not be recovered correctly.";
        var warned = Make("photos", 0.2, BackupRunStatus.Warning, "Completed with warnings: 2 files could not be read");
        var failed = Make("music", 0.1, BackupRunStatus.Failed, "The backup could not write to the destination");
        // Warnings, then a missed schedule: the log still explains the warnings.
        var warnedLate = Make("documents", 9, BackupRunStatus.Warning, "Completed with warnings: 1 file could not be read");
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Destinations.Add(drive);
            cfg.Backups.Add(missed); cfg.Backups.Add(checkFailed); cfg.Backups.Add(warned); cfg.Backups.Add(failed); cfg.Backups.Add(warnedLate);
        });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 1650, DataContext = main });
        var backups = host.GetVisualDescendants().OfType<BackupsView>().Single();
        var vm = (BackupsViewModel)backups.DataContext!;
        await Task.WhenAll(vm.Cards.Select(c => c.CheckHistoryRead)).WaitAsync(TimeSpan.FromSeconds(10));
        await ctx.Driver.PumpAsync(300);
        BackupCard CardOf(Backup b) => backups.GetVisualDescendants().OfType<BackupCard>().Single(c => (c.DataContext as BackupCardViewModel)?.Id == b.Id);
        Control Of(Backup b, string name) => CardOf(b).GetVisualDescendants().OfType<Control>().Single(x => x.Name == name);
        bool Shown(Backup b, string name) => Of(b, name).IsEffectivelyVisible;
        // A missed schedule: orange, but no log explains it, so no actions.
        Assert.Equal("warn", vm.Cards.Single(c => c.Id == missed.Id).StatusClass);
        Assert.False(Shown(missed, "RunActions"), "A missed schedule has no log to view.");
        Assert.False(Shown(missed, "CheckActions"));
        // A failed restore check: Retry and View logs under Backup health, none under Last backup.
        Assert.True(Shown(checkFailed, "CheckRetry") && Shown(checkFailed, "CheckLogs"), "A failed check offers Retry and its log.");
        Assert.False(Shown(checkFailed, "RunActions"));
        // Warnings and failures of the run itself: Retry and View logs under Last backup.
        foreach (var b in new[] { warned, failed, warnedLate })
            Assert.True(Shown(b, "RunRetry") && Shown(b, "RunLogs"), $"{b.Name}: Retry comes with View logs.");
        Assert.False(Shown(warned, "CheckActions"));
        // U281: every View logs on a card has a Retry beside it.
        foreach (var card in backups.GetVisualDescendants().OfType<BackupCard>())
        {
            var controls = card.GetVisualDescendants().OfType<Control>().ToList();
            Assert.Equal(controls.Single(c => c.Name == "RunLogs").IsEffectivelyVisible, controls.Single(c => c.Name == "RunRetry").IsEffectivelyVisible);
            Assert.Equal(controls.Single(c => c.Name == "CheckLogs").IsEffectivelyVisible, controls.Single(c => c.Name == "CheckRetry").IsEffectivelyVisible);
        }
        // The check's Retry runs a restore check again: the check that failed.
        var checkCard = vm.Cards.Single(c => c.Id == checkFailed.Id);
        Assert.True(checkCard.CanRetryCheck);
        Assert.Equal(CheckKind.TestRestore, BackupCheckHistory.RetryFor(checkFailed, checkCard.FailedCheck!).Kind);
        Assert.Equal("Run the restore check again now.", checkCard.RetryCheckTooltip);
        // The hover says what the tile says, why, and what to do (U282).
        Assert.DoesNotContain("Retry runs it again", checkCard.VerifyDetails);
        Assert.StartsWith("Restore check (1% of files) failed 4h ago.\n«Disk»: rev 25 · 4 files could not be recovered correctly.",
            checkCard.VerifyDetails);
        ctx.Snapshot(host, "view-logs-where-it-helps",
            "local_c: Backup health 'Restore check failed' with Retry and View logs under it; local_d: missed schedule (9d ago), orange, no actions; music: failed run with Retry and View logs; photos: run with warnings with Retry and View logs.");

        // Owner, 28 November 2026: "This is not good design, please do much
        // better (colors look off, spacing not great, button too big
        // likely...)". Small (26 px), in line with the status text, in the
        // tile's own hue; legible in both themes.
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            host.RequestedThemeVariant = theme;
            Screenshots.ScreenshotDiffTests.SettleInitialTransitions(host);
            await ctx.Driver.PumpAsync(150);
            foreach (var (backup, retryName, linkName, iconOf) in new[] { (checkFailed, "CheckRetry", "CheckLogs", "CheckSummary"), (warned, "RunRetry", "RunLogs", "BackupSummary"), (failed, "RunRetry", "RunLogs", "BackupSummary") })
            {
                var retry = (Button)Of(backup, retryName);
                var link = (Button)Of(backup, linkName);
                var tileBorder = (Border)Of(backup, iconOf);
                var tile = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(tileBorder.Background).Color;
                var presenter = retry.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
                var fill = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(presenter.Background).Color;
                var retryText = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(retry.Foreground).Color;
                var linkText = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(link.Foreground).Color;
                Assert.True(Contrast(fill, tile) >= 3, $"{retryName} stands out from its tile in the {theme} theme ({Contrast(fill, tile):0.0}:1).");
                Assert.True(Contrast(retryText, fill) >= 4.5, $"{retryName}'s text reads in the {theme} theme ({Contrast(retryText, fill):0.0}:1).");
                Assert.True(Contrast(linkText, tile) >= 4.5, $"{linkName} reads on its tile in the {theme} theme ({Contrast(linkText, tile):0.0}:1).");
                Assert.True(retry.Bounds.Height <= 26 && link.Bounds.Height <= 26, $"{retryName} is {retry.Bounds.Height} px high.");
                Assert.True(retry.Bounds.Width <= 90, $"{retryName} is {retry.Bounds.Width} px wide.");
                // In line with the text of the line it explains: after its 16 px icon and 8 px gap.
                var icon = tileBorder.GetVisualDescendants().OfType<PathIcon>().First(p => p.Classes.Contains("status-icon") && p.IsEffectivelyVisible);
                var iconX = Avalonia.VisualExtensions.TranslatePoint(icon, new Avalonia.Point(0, 0), tileBorder)!.Value.X;
                var retryX = Avalonia.VisualExtensions.TranslatePoint(retry, new Avalonia.Point(0, 0), tileBorder)!.Value.X;
                Assert.Equal(iconX + 24, retryX, 0.5);
            }
            var dark = theme == Avalonia.Styling.ThemeVariant.Dark ? "-dark" : "";
            CloseUp(ctx, CardOf(checkFailed), "retry-check" + dark, $"local_c, {theme} theme: Backup health 'Restore check failed · 4h ago', then a small solid Retry and a View logs link in the tile's red, in line with the text.");
            CloseUp(ctx, CardOf(failed), "retry-run" + dark, $"music, {theme} theme: Last backup failed, with Retry and View logs in the tile's red.");
            CloseUp(ctx, CardOf(warnedLate), "retry-warn" + dark, $"documents, {theme} theme: Last backup with warnings, Retry and View logs in the tile's orange.");
        }
        ctx.Snapshot(host, "view-logs-dark",
            "The same cards in the dark theme: Retry and View logs on the orange or red tiles.");
        host.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
        Screenshots.ScreenshotDiffTests.SettleInitialTransitions(host);
        await ctx.Driver.PumpAsync(150);

        // The check's View logs opens Activity & logs.
        NavItem? went = null;
        void OnGo(NavItem item) => went = item;
        AppNavigator.Requested += OnGo;
        try { checkCard.ViewCheckLogsCommand.Execute(null); }
        finally { AppNavigator.Requested -= OnGo; }
        Assert.Equal(NavItem.Logs, went);
    }

    /// <summary>The card alone, cut from the window, for the proof.</summary>
    private static void CloseUp(ScenarioContext ctx, Control card, string label, string note)
    {
        var window = (Window)TopLevel.GetTopLevel(card)!;
        for (var i = 0; i < 4; i++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        var at = Avalonia.VisualExtensions.TranslatePoint(card, new Avalonia.Point(0, 0), window)!.Value;
        using var full = new Avalonia.Media.Imaging.RenderTargetBitmap(
            new Avalonia.PixelSize((int)Math.Ceiling(window.Bounds.Width), (int)Math.Ceiling(window.Bounds.Height)), new Avalonia.Vector(96, 96));
        full.Render(window);
        var source = new Avalonia.Rect(at.X - 6, at.Y - 6, card.Bounds.Width + 12, card.Bounds.Height + 12);
        using var crop = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize((int)source.Width, (int)source.Height), new Avalonia.Vector(96, 96));
        using (var dc = crop.CreateDrawingContext())
            dc.DrawImage(full, source, new Avalonia.Rect(0, 0, source.Width, source.Height));
        var path = System.IO.Path.Combine(ctx.ScreenshotsDir, "card-" + label + ".png");
        crop.Save(path);
        ctx.Report.RecordStep(label, path, note);
    }

    private static double Contrast(Avalonia.Media.Color a, Avalonia.Media.Color b)
    {
        static double L(Avalonia.Media.Color c)
        {
            static double C(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * C(c.R) + 0.7152 * C(c.G) + 0.0722 * C(c.B);
        }
        var (x, y) = (L(a), L(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
