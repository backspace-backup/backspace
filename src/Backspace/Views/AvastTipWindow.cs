using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Backspace.Services;

namespace Backspace.Views;

/// <summary>Shown once when Avast or AVG is installed (U347): why it holds
/// Backspace up at each start, and how to add the exception, with the path
/// ready to copy.</summary>
internal sealed class AvastTipWindow : Window
{
    private readonly TextBlock _copied;

    /// <summary>The path the person pastes into the exception.</summary>
    internal string PathText { get; }

    internal AvastTipWindow(string product, string path)
    {
        PathText = path;
        Title = "Backspace";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("BS.Brush.BgBase");

        var title = new TextBlock { Text = $"{product} may hold Backspace up each time it opens", TextWrapping = TextWrapping.Wrap };
        title.Classes.Add("card-title");
        var why = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"{product} checks programs few of its users have run (CyberCapture) before letting them start, and each Backspace "
                + "release is new to it. That can delay Backspace, or open it a second time in its sandbox. Adding Backspace to "
                + $"{product}'s exceptions stops this:",
        };
        why.Classes.Add("body");

        var steps = new StackPanel { Spacing = 6 };
        var i = 1;
        foreach (var step in AvastTip.Steps(product))
        {
            var line = new TextBlock { Text = $"{i++}. {step}", TextWrapping = TextWrapping.Wrap };
            line.Classes.Add("body");
            steps.Children.Add(line);
        }

        var pathBox = new TextBox { Text = path, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        var copy = new Button { Content = "Copy path", VerticalAlignment = VerticalAlignment.Center };
        copy.Classes.Add("ghost");
        _copied = new TextBlock { Text = "Copied.", FontSize = 12, IsVisible = false };
        _copied[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgSecondary");
        copy.Click += async (_, _) =>
        {
            try
            {
                if (GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(path);
                    _copied.IsVisible = true;
                }
            }
            catch (Exception ex) { AppLogger.For<AvastTipWindow>().Debug(ex, "Copying the path failed"); }
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(copy, 1);
        row.Children.Add(pathBox);
        row.Children.Add(copy);

        var note = new TextBlock { Text = "Shown once. Backspace can't add the exception itself: antivirus programs only let you do that.", FontSize = 12, TextWrapping = TextWrapping.Wrap };
        note[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgSecondary");
        var done = new Button { Content = "Done", IsDefault = true, IsCancel = true };
        done.Classes.Add("primary");
        done.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 24),
            Spacing = 16,
            Children =
            {
                new StackPanel { Spacing = 6, Children = { title, why } },
                steps,
                new StackPanel { Spacing = 4, Children = { row, _copied } },
                note,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { done } },
            },
        };
    }
}
