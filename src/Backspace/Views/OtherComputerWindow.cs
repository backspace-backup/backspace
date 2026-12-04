using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Backspace.Services;

namespace Backspace.Views;

/// <summary>Backspace opened on a computer that isn't the one backing up
/// from its folder (U306): get files back only, or make this the computer
/// that backs up. When some backed-up folders aren't on this computer, a
/// second step offers the same folders in this account. Closing the window
/// keeps this computer restore-only.</summary>
internal sealed class OtherComputerWindow : Window
{
    internal enum Choice { RestoreOnly, TakeOver }

    private readonly string _other;
    private readonly IReadOnlyList<SourceRemap.Move> _moves;

    /// <summary>After Make this my computer: whether to use the folders found in this account.</summary>
    internal bool UseFoldersFound { get; private set; }

    internal OtherComputerWindow(string otherComputer, IReadOnlyList<SourceRemap.Move> missingFolders, bool takeOverOnly = false)
    {
        _other = otherComputer;
        _moves = missingFolders;
        Title = "Backspace";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("BS.Brush.BgBase");
        if (takeOverOnly && _moves.Count > 0) ShowFolders();
        else ShowChoice();
    }

    private static TextBlock Text(string text, string? cls = null, double? size = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (cls is not null) t.Classes.Add(cls);
        if (size is { } s) t.FontSize = s;
        return t;
    }

    private static TextBlock Quiet(string text, double size = 12.5)
    {
        var t = Text(text, size: size);
        t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgSecondary");
        return t;
    }

    private Button Option(string icon, string title, string detail, Action click)
    {
        var glyph = new PathIcon { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        glyph[!PathIcon.DataProperty] = new DynamicResourceExtension(icon);
        glyph[!ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Accent");
        var name = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        name[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgPrimary");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
        var words = new StackPanel { Spacing = 3, Children = { name, Quiet(detail) } };
        Grid.SetColumn(words, 1);
        row.Children.Add(glyph);
        row.Children.Add(words);
        var button = new Button
        {
            Content = row,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(16, 14),
            CornerRadius = new CornerRadius(10),
        };
        button.Classes.Add("ghost");
        button[!Button.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.AccentTint");
        button.Click += (_, _) => click();
        return button;
    }

    private void ShowChoice()
    {
        var title = Text("This isn't the computer that backs up", "card-title");
        var why = Text($"Backspace backs up from {_other}. Your backups are safe.", "body");
        Content = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 28),
            Spacing = 12,
            Children =
            {
                new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 6), Children = { title, why } },
                Option("Icon.Restore", "Get my files back",
                    "Restore from your backups. Nothing is backed up from this computer.",
                    () => { Close(Choice.RestoreOnly); }),
                Option("Icon.Backup", "Make this my computer",
                    $"Backups run from here from now on, instead of {_other}.",
                    () =>
                    {

                        if (_moves.Count > 0) ShowFolders(); else Close(Choice.TakeOver);
                    }),
            },
        };
    }

    private void ShowFolders()
    {
        var found = _moves.Where(m => m.To is not null).ToList();
        var missing = _moves.Where(m => m.To is null).ToList();
        var title = Text(found.Count > 0 ? "Use the same folders here?" : "Some folders aren't on this computer", "card-title");
        var why = Text(found.Count > 0
            ? "These folders aren't on this computer, but the same ones are in this account."
            : "Their backups say so when they run. You can choose other folders in each backup.", "body");
        var list = new StackPanel { Spacing = 8 };
        foreach (var move in found)
            list.Children.Add(Row(move.BackupName, move.To!, "instead of " + move.From));
        foreach (var move in missing)
            list.Children.Add(Row(move.BackupName, move.From, "not on this computer"));
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12), Child = list };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.AccentTint");

        var back = new Button { Content = "Back" };
        back.Classes.Add("ghost");
        back.Click += (_, _) => { ShowChoice(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Children = { back } };
        if (found.Count > 0)
        {
            var keep = new Button { Content = "Keep them as they are" };
            keep.Classes.Add("ghost");
            keep.Click += (_, _) => { UseFoldersFound = false; Close(Choice.TakeOver); };
            buttons.Children.Add(keep);
        }
        var go = new Button { Content = found.Count > 0 ? "Use these folders" : "Make this my computer", IsDefault = true };
        go.Classes.Add("primary");
        go.Click += (_, _) => { UseFoldersFound = found.Count > 0; Close(Choice.TakeOver); };
        buttons.Children.Add(go);

        Content = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 24),
            Spacing = 16,
            Children = { new StackPanel { Spacing = 6, Children = { title, why } }, card, buttons },
        };
    }

    private static Control Row(string backup, string folder, string note)
    {
        var icon = new PathIcon { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        icon[!PathIcon.DataProperty] = new DynamicResourceExtension("Icon.Folder");
        icon[!ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Accent");
        var path = new TextBlock { Text = folder, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.PrefixCharacterEllipsis };
        path[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgPrimary");
        ToolTip.SetTip(path, folder);
        var words = new StackPanel { Spacing = 1, Children = { path, Quiet(backup + " · " + note, 12) } };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        Grid.SetColumn(words, 1);
        row.Children.Add(icon);
        row.Children.Add(words);
        return row;
    }

    /// <summary>The choice; closing the window keeps this computer restore-only.</summary>
    internal async System.Threading.Tasks.Task<Choice> AskAsync(Window owner)
    {
        var result = await ShowDialog<Choice?>(owner);
        return result ?? Choice.RestoreOnly;
    }
}
