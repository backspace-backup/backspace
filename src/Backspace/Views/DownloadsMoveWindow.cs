using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Backspace.Services.Platform.Windows;

namespace Backspace.Views;

/// <summary>Asked once when Backspace first opens from the Downloads folder
/// (U301): move it to its own folder, or keep it where it is. The folder is
/// shown as a card the person can change in place; closing the window counts
/// as keeping it. Owner, 4 December 2026: short, and understood at a glance.</summary>
internal sealed class DownloadsMoveWindow : Window
{
    internal enum Choice { Keep, Move }
    private Choice _choice = Choice.Keep;
    private readonly TextBlock _place;
    private readonly TextBlock _path;
    private readonly TextBlock _error;

    /// <summary>Where Backspace moves to when the person chooses Move.</summary>
    internal string Target { get; private set; }

    /// <summary>Tests only: answers the folder picker instead of a person.</summary>
    internal Func<string?>? PickFolderForTests { get; set; }

    internal DownloadsMoveWindow(string recommended)
    {
        Target = recommended;
        Title = "Backspace";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("BS.Brush.BgBase");

        var title = new TextBlock { Text = "Move Backspace out of Downloads?", TextWrapping = TextWrapping.Wrap };
        title.Classes.Add("card-title");
        var why = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Downloads often gets cleaned out, and Backspace keeps your settings right beside it. It's safer in a folder of its own.",
        };
        why.Classes.Add("body");

        var icon = new PathIcon { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        icon[!PathIcon.DataProperty] = new DynamicResourceExtension("Icon.Folder");
        icon[!ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Accent");
        _place = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _place[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgPrimary");
        _path = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.PrefixCharacterEllipsis };
        _path[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgSecondary");
        var change = new Button { Content = "Change…", VerticalAlignment = VerticalAlignment.Center };
        change.Classes.Add("ghost");
        change.Click += async (_, _) => await ChangeAsync();

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 14 };
        var names = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _place, _path } };
        Grid.SetColumn(names, 1);
        Grid.SetColumn(change, 2);
        row.Children.Add(icon);
        row.Children.Add(names);
        row.Children.Add(change);
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14), Child = row };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.AccentTint");

        _error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _error[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Danger");
        var note = new TextBlock { Text = "Only Backspace moves. You won't be asked again.", FontSize = 12 };
        note[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgSecondary");

        var keep = new Button { Content = "Keep it here", IsCancel = true };
        keep.Classes.Add("ghost");
        keep.Click += (_, _) => { _choice = Choice.Keep; Close(_choice); };
        var move = new Button { Content = "Move Backspace", IsDefault = true };
        move.Classes.Add("primary");
        move.Click += (_, _) => { _choice = Choice.Move; Close(_choice); };

        Content = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 24),
            Spacing = 16,
            Children =
            {
                new StackPanel { Spacing = 6, Children = { title, why } },
                card,
                _error,
                note,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10,
                    Children = { keep, move } },
            },
        };
        Show(recommended);
    }

    private void Show(string folder)
    {
        Target = folder;
        _place.Text = Friendly(folder);
        _path.Text = folder;
        ToolTip.SetTip(_path, folder);
    }

    private async System.Threading.Tasks.Task ChangeAsync()
    {
        string? chosen;
        if (PickFolderForTests is not null) chosen = PickFolderForTests();
        else
        {
            var picks = await StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = "Choose where Backspace lives",
                AllowMultiple = false,
            });
            chosen = picks.Count == 0 ? null : Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picks[0]);
        }
        if (chosen is null) return;
        if (DownloadsRelocation.TargetFor(chosen) is not { } target)
        {
            _error.Text = "That folder is in Downloads too. Choose another one.";
            _error.IsVisible = true;
            return;
        }
        _error.IsVisible = false;
        Show(target);
    }

    /// <summary>"Documents › Backspace" for a folder in Documents; the
    /// folder's own name otherwise.</summary>
    internal static string Friendly(string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd('\\');
        var documents = DownloadsRelocation.Documents();
        if (!string.IsNullOrEmpty(documents))
        {
            var d = Path.GetFullPath(documents).TrimEnd('\\');
            if (full.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase))
                return "Documents › " + full[(d.Length + 1)..].Replace("\\", " › ");
        }
        var name = Path.GetFileName(full);
        return string.IsNullOrEmpty(name) ? full : name;
    }
}
