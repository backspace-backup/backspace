using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Backspace.ViewModels;
using Backspace.Localization;

namespace Backspace.Views;

/// <summary>
/// Asked when a run you start isn't allowed by its conditions now (U226, owner:
/// "we should not conflate the metered with AC status"). Each condition not met
/// is listed on its own, with its own "anyway" choice; the main button says
/// what will happen: run now, or run as soon as what remains is met.
/// </summary>
internal sealed class RunConditionsWindow : Window
{
    private ManualRunConditions.Decision? _decision;

    internal RunConditionsWindow(string name, bool checks, ManualRunConditions.Assessment assessment)
    {
        Title = "Backspace";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("BS.Brush.BgBase");

        var heading = new TextBlock
        {
            Text = assessment.Backups > 1 ? Tr.Plural("Code_RunConditions_BackupsAreSetToWait", assessment.Backups) : checks ? Tr.Format("Code_RunConditions_TheChecksOfAreSet", name) : Tr.Format("Code_RunConditions_IsSetToWaitRight", name),
            TextWrapping = TextWrapping.Wrap,
        };
        heading.Classes.Add("card-title");
        var several = assessment.Backups > 1;
        // Which ones, on a line of their own (U445).
        var which = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = several && assessment.Unmet.Count == 1, Margin = new Thickness(0, -8, 0, 0) };
        which.Classes.Add("body");

        CheckBox? battery = null, metered = null;
        var rows = new StackPanel { Spacing = 14 };
        foreach (var condition in assessment.Unmet)
        {
            var (title, detail, anyway) = condition switch
            {
                ManualRunConditions.Condition.Battery => (Tr.Get("Code_RunConditions_RunsOnlyOnACPower"), Tr.Get("Code_RunConditions_ThisComputerIsOnBattery"), Tr.Get("Code_RunConditions_RunOnBatteryAnyway")),
                ManualRunConditions.Condition.Metered => (Tr.Get("Code_RunConditions_RunsOnlyOnAnUnmetered"),
                    Tr.Format("Code_RunConditions_ThisConnectionIsMetered", (assessment.LocalAlsoRuns
                        ? Tr.Format("Code_RunConditions_DestinationsOnThisComputerAre", Names(assessment.NetworkDestinations))
                        : ".")),
                    Tr.Get("Code_RunConditions_UseThisMeteredConnectionAnyway")),
                _ => (Tr.Get("Code_RunConditions_NeedsANetworkConnection"), Tr.Plural("Code_RunConditions_ThereIsNoneNowAnd", assessment.NetworkDestinations.Count, Names(assessment.NetworkDestinations)), null),
            };
            var icon = new PathIcon { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            icon.Classes.Add("status-icon");
            icon.Classes.Add("warn");
            var titleText = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
            titleText.Classes.Add("body");
            var detailText = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap };
            detailText.Classes.Add("helper");
            var texts = new StackPanel { Spacing = 4, Children = { titleText, detailText } };
            // Each condition with its own backups, when they wait for different things.
            if (assessment.Unmet.Count > 1 && assessment.BackupsWaitingFor is { } waiting && waiting.TryGetValue(condition, out var theirs))
            {
                var named = new TextBlock { Text = theirs, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
                named.Classes.Add("body");
                texts.Children.Insert(1, named);
            }
            if (anyway is not null)
            {
                var box = new CheckBox { Content = anyway, Margin = new Thickness(0, 4, 0, 0) };
                box.Name = condition == ManualRunConditions.Condition.Battery ? "WaiveBattery" : "WaiveMetered";
                texts.Children.Add(box);
                if (condition == ManualRunConditions.Condition.Battery) battery = box; else metered = box;
            }
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,12,*") };
            row.Children.Add(icon);
            Grid.SetColumn(texts, 2);
            row.Children.Add(texts);
            rows.Children.Add(row);
        }
        var box2 = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14), Child = rows, BorderThickness = new Thickness(1) };
        box2[!Border.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.BgSurface");
        box2[!Border.BorderBrushProperty] = new DynamicResourceExtension("BS.Brush.BorderSubtle");

        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        note.Classes.Add("helper");
        var go = new Button { Name = "RunConditionsGo", IsDefault = true };
        go.Classes.Add("primary");
        void Refresh()
        {
            var decision = Current();
            var blocking = ManualRunConditions.Blocking(assessment, decision);
            go.Content = blocking.Count == 0 ? Tr.Get("Code_RunConditions_RunNow") : Tr.Get("Code_RunConditions_RunWhenReady");
            var waived = decision.WaiveBattery || decision.WaiveMetered;
            var awaited = Tr.List(blocking.Select(ManualRunConditions.Awaited).ToArray());
            note.Text = several
                ? (blocking.Count == 0 ? Tr.Get("Code_RunConditions_TheyStartNow")
                        : blocking.Count > 1 ? Tr.Get("Code_RunConditions_EachWaits") : Tr.Format("Code_RunConditions_TheyWait", awaited))
                    + (waived ? Tr.Get("Code_RunConditions_WhatYouIgnoreForThem") : "")
                    + Tr.Get("Code_RunConditions_PausedMeanwhile")
                    + (blocking.Count > 0 && assessment.Others > 0 ? Tr.Plural("Code_RunConditions_TheOthersStart", assessment.Others) : "")
                : (blocking.Count == 0 ? Tr.Get("Code_RunConditions_ItStartsNow") : Tr.Format("Code_RunConditions_ItWaitsOnItsCard", awaited))
                    + (waived ? Tr.Get("Code_RunConditions_WhatYouIgnoreStaysIgnored") : "")
                    + Tr.Get("Code_RunConditions_AConditionThatStopsHolding");
        }
        ManualRunConditions.Decision Current() => new(battery?.IsChecked == true, metered?.IsChecked == true);
        if (battery is not null) battery.IsCheckedChanged += (_, _) => Refresh();
        if (metered is not null) metered.IsCheckedChanged += (_, _) => Refresh();
        Refresh();
        go.Click += (_, _) => { _decision = Current(); Close(); };

        var cancel = new Button { Content = Tr.Get("Code_RunConditions_NotNow"), IsCancel = true };
        cancel.Classes.Add("ghost");
        cancel.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10,
            Children = { cancel, go } };

        Content = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 24),
            Spacing = 16,
            Children = { heading, which, box2, note, buttons },
        };
    }

    private static string Names(IReadOnlyList<string> names) => names.Count == 0 ? Tr.Get("Code_RunConditions_ItsNetworkDestinations") : string.Join(", ", names.Select(n => "«" + n + "»"));

    internal async Task<ManualRunConditions.Decision?> AskAsync(Window? owner)
    {
        if (owner is not null) await ShowDialog(owner);
        else
        {
            var closed = new TaskCompletionSource();
            Closed += (_, _) => closed.TrySetResult();
            Show();
            await closed.Task;
        }
        return _decision;
    }
}
