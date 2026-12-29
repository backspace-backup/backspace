using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U191 and U192 (11 November 2026). The card's More menu looks like a macOS
/// menu: a rounded panel, compact rows, an inset rounded highlight in the
/// accent colour, disabled items clearly faded. While the backup runs, More
/// still opens (U360): Edit shows the settings read-only and only Remove
/// backup waits for the run, greyed out with the reason on hover.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S100_MoreMenu : ScenarioBase
{
    protected override string ScenarioName => "S100-more-menu";

    [AvaloniaFact] public async Task Run_S100() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
        var backup = new Backup { Name = "local_d", SourcePaths = { ctx.MakeSource("d", targetBytes: 4096) },
            LastRunStatus = BackupRunStatus.Success, LastRunEndUtc = DateTime.UtcNow.AddHours(-1) };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 820, DataContext = main });
        await ctx.Driver.PumpAsync(200);
        var cardView = host.GetVisualDescendants().OfType<BackupCard>().Single();
        var card = (BackupCardViewModel)cardView.DataContext!;
        var more = cardView.FindControl<Button>("MoreActionsButton")!;
        Assert.True(more.IsEnabled);
        Assert.Equal("Edit settings, change the order or remove this backup.", ToolTip.GetTip(more));

        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            host.RequestedThemeVariant = theme;
            Screenshots.ScreenshotDiffTests.SettleInitialTransitions(host);
            more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ctx.Driver.Pump();
            var menu = Assert.IsType<MenuFlyout>(more.Flyout);
            Assert.True(menu.IsOpen);
            var items = menu.Items.OfType<MenuItem>().ToArray();
            var presenter = items[0].FindAncestorOfType<MenuFlyoutPresenter>()!;
            Assert.NotNull(presenter);
            Assert.Equal(new object[] { "Edit backup settings", "Move up", "Move down", "Remove backup…" }, items.Select(i => i.Header).ToArray());
            Assert.True(items[0].IsEnabled);
            Assert.True(items[3].IsEnabled);
            // The only backup has nowhere to move (U304).
            Assert.False(items[1].IsEnabled);
            Assert.False(items[2].IsEnabled);
            Assert.Equal(new CornerRadius(10), presenter.CornerRadius);

            // Hover the first row: the rounded accent highlight with text that reads on it.
            var popupRoot = TopLevel.GetTopLevel(presenter)!;
            var first = items[0];
            popupRoot.MouseMove(first.TranslatePoint(new Point(first.Bounds.Width / 2, first.Bounds.Height / 2), popupRoot)!.Value);
            for (var i = 0; i < 20 && !first.IsPointerOver; i++) { await Task.Delay(16); ctx.Driver.Pump(); }
            Assert.True(first.IsPointerOver);
            // The accent's own text colour: dark on a light accent in the dark theme (U463).
            Assert.True(host.TryFindResource("BS.Brush.OnAccent", theme, out var onAccent));
            Assert.Equal(Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(onAccent).Color, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(first.Foreground).Color);
            SnapshotPopup(ctx, popupRoot, $"more menu, first item hovered, {theme}",
                $"{theme} theme: a rounded panel with a hairline border, Edit backup settings, Move up and Move down (greyed out: the only backup), Remove backup…, with thin separators; the hovered \"Edit backup settings\" row has an inset rounded highlight in the accent colour with text that reads on it.");
            menu.Hide();
            ctx.Driver.Pump();
        }

        // A disabled item fades clearly: shown in the log console's menu style
        // by the same theme, checked here on the item itself.
        var disabled = new MenuItem { Header = "Disabled", IsEnabled = false };
        var probe = new MenuFlyout { Items = { disabled } };
        probe.ShowAt(more);
        ctx.Driver.Pump();
        Assert.Equal(0.35, disabled.Opacity, 2);
        probe.Hide();
        ctx.Driver.Pump();

        // While the backup runs, More still opens (U360): its settings open
        // read-only, the order can change, and only Remove waits for the run.
        host.RequestedThemeVariant = ThemeVariant.Light;
        card.SetRunning(DateTime.UtcNow.AddMinutes(-3));
        ctx.Driver.Pump();
        Assert.True(more.IsEnabled);
        Assert.Equal("Its settings open read-only while it runs; removing it waits until it has ended.", ToolTip.GetTip(more));
        var at = more.TranslatePoint(new Point(more.Bounds.Width / 2, more.Bounds.Height / 2), host)!.Value;
        host.MouseDown(at, Avalonia.Input.MouseButton.Left);
        host.MouseUp(at, Avalonia.Input.MouseButton.Left);
        ctx.Driver.Pump();
        var running = Assert.IsType<MenuFlyout>(more.Flyout);
        Assert.True(running.IsOpen);
        var runningItems = running.Items.OfType<MenuItem>().ToArray();
        Assert.True(runningItems[0].IsEnabled);
        Assert.Equal(card.EditTooltip, ToolTip.GetTip(runningItems[0]));
        Assert.StartsWith("While it runs, its settings open read-only.", card.EditTooltip);
        Assert.False(runningItems[3].IsEnabled);
        Assert.True(ToolTip.GetShowOnDisabled(runningItems[3]));
        Assert.Equal("Removing this backup waits until it is no longer running: stop it first (Stop button above).", ToolTip.GetTip(runningItems[3]));
        SnapshotPopup(ctx, TopLevel.GetTopLevel(runningItems[0].FindAncestorOfType<MenuFlyoutPresenter>()!)!, "more menu while running",
            "The backup is running: More opens; Edit backup settings is available (its settings open read-only), Remove backup… is greyed out until the run has ended.");
        running.Hide();
        ctx.Driver.Pump();
        host.Close();
    }

    private static void SnapshotPopup(ScenarioContext ctx, TopLevel root, string label, string note)
    {
        for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); root.UpdateLayout(); }
        var size = new PixelSize(Math.Max(1, (int)Math.Ceiling(root.Bounds.Width)), Math.Max(1, (int)Math.Ceiling(root.Bounds.Height)));
        var safe = new string(label.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
        var path = Path.Combine(ctx.ScreenshotsDir, "popup-" + safe + ".png");
        using (var bmp = new RenderTargetBitmap(size, new Vector(96, 96)))
        {
            bmp.Render(root);
            bmp.Save(path);
        }
        ctx.Report.RecordStep(label, path, note);
    }
}
