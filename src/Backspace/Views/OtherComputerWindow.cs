using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.Views;

/// <summary>Backspace opened on a computer that isn't the one backing up
/// from its folder (U306): get files back only, or make this the computer
/// that backs up. When some backed-up folders aren't on this computer, a
/// second step asks, folder by folder, whether to back up the same folder in
/// this account instead, keep it, or stop backing it up. Closing the window
/// keeps this computer restore-only.
/// <para>Always the same question and the same two choices, whatever this
/// computer looks like (owner, 10 December 2026: no rules guessing what the
/// person wants). Only the order and one line change when this computer has
/// the other one's name: then it is most likely that computer reinstalled,
/// so Make this my computer comes first and says so. The question also says
/// when the other computer last backed up, as a plain fact.</para></summary>
internal sealed class OtherComputerWindow : Window
{
    internal enum Choice { RestoreOnly, TakeOver }

    private readonly string _other;
    private readonly IReadOnlyList<SourceRemap.Move> _moves;
    private readonly Models.AppConfig? _config;
    private readonly DateTime? _lastBackupUtc;
    private readonly bool _sameName;

    /// <summary>After Make this my computer: what each backup does with each
    /// folder that isn't on this computer.</summary>
    internal IReadOnlyList<SourceRemap.Decision> Decisions { get; private set; } = [];

    internal OtherComputerWindow(string otherComputer, IReadOnlyList<SourceRemap.Move> missingFolders, Models.AppConfig? config = null, bool takeOverOnly = false,
        string? thisComputer = null, DateTime? nowUtc = null, DateTime? lastBackupUtc = null)
    {
        _other = otherComputer;
        _moves = missingFolders;
        _config = config;
        _lastBackupUtc = lastBackupUtc ?? LastBackup(config);
        _sameName = string.Equals((thisComputer ?? ComputerClaim.ThisName()).Trim(), otherComputer.Trim(), StringComparison.OrdinalIgnoreCase);
        _now = nowUtc ?? DateTime.UtcNow;
        Title = "Backspace";
        Width = 560;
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

    private readonly DateTime _now;

    /// <summary>When the computer that backs up last finished a backup, as
    /// the settings alone say (<see cref="EarlierComputers.LastBackup"/> also reads the history).</summary>
    private static DateTime? LastBackup(Models.AppConfig? config)
        => config?.Backups.Select(b => b.LastRunEndUtc).Where(t => t is not null).Max();

    /// <summary>This computer has the other one's name: most likely the same
    /// computer, its system reinstalled.</summary>
    internal bool SameName => _sameName;

    private string LastBackupLine()
        => _lastBackupUtc is { } last ? Tr.Format("Code_OtherComputer_LastBackedUp", _other, Tr.Shown(HumanFormat.Ago(last, _now))) : Tr.Format("Code_OtherComputer_HasntFinishedABackupYet", _other);

    private void ShowChoice()
    {
        var takeOver = Option("Icon.Backup", Tr.Get("Code_OtherComputer_MakeThisMyComputer"),
            Tr.Format("Code_OtherComputer_BackupsRunFromHereFrom", _other, EarlierComputers.KeepMonths, _other),
            () =>
            {
                if (_moves.Count > 0) ShowFolders(); else Close(Choice.TakeOver);
            });
        takeOver.Name = "TakeOverOption";
        var restore = Option("Icon.Restore", Tr.Get("Code_OtherComputer_GetMyFilesBack"),
            Tr.Format("Code_OtherComputer_RestoreFromYourBackupsNothing", _other),
            () => { Close(Choice.RestoreOnly); });
        restore.Name = "RestoreOnlyOption";
        var head = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 6) };
        head.Children.Add(Text(Tr.Format("Code_OtherComputer_BackspaceWasSetUpOn", _other), "card-title"));
        head.Children.Add(Text(Tr.Get("Code_OtherComputer_YourBackupsAreSafeChoose"), "body"));
        head.Children.Add(Quiet(LastBackupLine()));
        var options = new StackPanel { Spacing = 12, Children = { head } };
        if (_sameName)
        {
            var likely = Quiet(Tr.Format("Code_OtherComputer_ThisComputerIsAlsoCalled", _other));
            likely.Name = "SameNameHint";
            head.Children.Add(likely);
            options.Children.Add(takeOver); options.Children.Add(restore);
        }
        else { options.Children.Add(restore); options.Children.Add(takeOver); }
        options.Margin = new Thickness(32, 28, 32, 28);
        Content = options;
    }

    /// <summary>After Make this my computer, when backups don't run here
    /// while nobody is signed in: that belongs to the computer, not to the
    /// Backspace folder, so a new or reinstalled one doesn't have it yet.</summary>
    internal void ShowBackgroundOffer(Action setUp, Action later)
    {
        var title = Text(Tr.Get("Code_OtherComputer_ThisComputerBacksUpFrom"), "card-title");
        var why = Text(Tr.Get("Code_OtherComputer_BackupsRunOnScheduleWhile"), "body");
        var more = Quiet(Tr.Format("Code_OtherComputer_IfAlsoBackedUpWhen", _other));
        var setUpButton = new Button { Content = Tr.Get("Code_OtherComputer_SetItUp"), Name = "SetUpBackground" };
        setUpButton.Classes.Add("primary");
        setUpButton.Click += (_, _) => setUp();
        var laterButton = new Button { Content = Tr.Get("Code_OtherComputer_NotNow"), Name = "BackgroundLater" };
        laterButton.Classes.Add("ghost");
        laterButton.Click += (_, _) => later();
        Content = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 24),
            Spacing = 12,
            Children =
            {
                new StackPanel { Spacing = 6, Children = { title, why, more } },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Children = { laterButton, setUpButton } },
            },
        };
    }

    /// <summary>One card per folder that isn't on this computer, with its
    /// choices (owner, 5 December 2026: say clearly what Backspace will do,
    /// and decide folder by folder).</summary>
    private void ShowFolders()
    {
        var title = Text(Tr.Plural("Code_OtherComputer_SomeFoldersArentOnThis", _moves.Count), "card-title");
        var why = Text(Tr.Plural("Code_OtherComputer_ChooseWhatEachBackupDoes", _moves.Count), "body");
        var list = new StackPanel { Spacing = 10 };
        _choices.Clear();
        for (var i = 0; i < _moves.Count; i++)
            list.Children.Add(FolderCard(_moves[i], "folder" + i));
        var scroller = new ScrollViewer { Content = list, MaxHeight = 440, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };

        var problem = Quiet("", 12.5);
        problem[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Danger");
        problem.IsVisible = false;
        problem.Name = "EmptiedBackup";

        var back = new Button { Content = Tr.Get("Code_OtherComputer_Back") };
        back.Classes.Add("ghost");
        back.Click += (_, _) => { ShowChoice(); };
        var go = new Button { Content = Tr.Get("Code_OtherComputer_MakeThisMyComputer"), IsDefault = true };
        go.Classes.Add("primary");
        go.Click += (_, _) =>
        {
            var decisions = CurrentDecisions();
            if (_config is not null && SourceRemap.Emptied(_config, decisions) is [var emptied, ..])
            {
                problem.Text = Tr.Format("Code_OtherComputer_WouldHaveNoFolderLeft", emptied);
                problem.IsVisible = true;
                return;
            }
            Decisions = decisions;
            Close(Choice.TakeOver);
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Children = { back, go } };

        Content = new StackPanel
        {
            Margin = new Thickness(32, 28, 32, 24),
            Spacing = 16,
            Children = { new StackPanel { Spacing = 6, Children = { title, why } }, scroller, problem, buttons },
        };
    }

    private readonly List<(SourceRemap.Move Move, Func<SourceRemap.Choice> Chosen)> _choices = [];

    private IReadOnlyList<SourceRemap.Decision> CurrentDecisions()
        => _choices.Select(c => new SourceRemap.Decision(c.Move, c.Chosen())).ToList();

    private Control FolderCard(SourceRemap.Move move, string group)
    {
        var icon = new PathIcon { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        icon[!PathIcon.DataProperty] = new DynamicResourceExtension("Icon.Folder");
        icon[!ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgSecondary");
        var path = new TextBlock { Text = move.From, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.PrefixCharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        path[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.FgPrimary");
        ToolTip.SetTip(path, move.From);
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        Grid.SetColumn(path, 1);
        head.Children.Add(icon);
        head.Children.Add(path);
        var where = Quiet(move.To is null
            ? Tr.Format("Code_OtherComputer_InNotOnThisComputer", move.BackupName)
            : Tr.Format("Code_OtherComputer_InNotOnThisComputer2", move.BackupName), 12);
        where.Margin = new Thickness(24, 0, 0, 0); // Under the folder's name.

        var options = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        var radios = new List<(RadioButton Button, SourceRemap.Choice Choice)>();
        void Add(SourceRemap.Choice choice, string label, string detail)
        {
            var radio = new RadioButton
            {
                GroupName = group,
                IsChecked = choice == SourceRemap.Suggested(move),
                Content = new StackPanel { Spacing = 1, Children = { Text(label, "body"), Quiet(detail, 12) } },
            };
            radios.Add((radio, choice));
            options.Children.Add(radio);
        }
        if (move.To is { } found)
            Add(SourceRemap.Choice.UseFound, Tr.Format("Code_OtherComputer_BackUpInstead", found),
                Tr.Format("Code_OtherComputer_TheSameFolderInThis", _other, EarlierComputers.KeepMonths));
        Add(SourceRemap.Choice.Keep, Tr.Get("Code_OtherComputer_KeepItInTheBackup"),
            Tr.Get("Code_OtherComputer_BackedUpAgainWhenIts"));
        Add(SourceRemap.Choice.Stop, Tr.Get("Code_OtherComputer_StopBackingItUp"),
            Tr.Format("Code_OtherComputer_WhatWasAlreadyBackedUp", EarlierComputers.KeepMonths));
        _choices.Add((move, () => radios.First(r => r.Button.IsChecked == true).Choice));

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12),
            Child = new StackPanel { Spacing = 2, Children = { head, where, options } },
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("BS.Brush.AccentTint");
        return card;
    }

    /// <summary>The choice; closing the window keeps this computer restore-only.</summary>
    internal async System.Threading.Tasks.Task<Choice> AskAsync(Window owner)
    {
        var result = await ShowDialog<Choice?>(owner);
        return result ?? Choice.RestoreOnly;
    }
}
