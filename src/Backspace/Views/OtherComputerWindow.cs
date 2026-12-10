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
/// second step asks, folder by folder, whether to back up the same folder in
/// this account instead, keep it, or stop backing it up. Closing the window
/// keeps this computer restore-only.
/// <para>When this computer has the other one's name and every backed-up
/// folder is here, it is most likely that computer with its system
/// reinstalled and its files put back (owner, 10 December 2026): the question
/// says so and offers carrying on first. When the other computer backed up
/// lately, the question says when, so a computer still in use isn't
/// replaced by mistake.</para></summary>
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
        string? thisComputer = null, DateTime? nowUtc = null)
    {
        _other = otherComputer;
        _moves = missingFolders;
        _config = config;
        _lastBackupUtc = LastBackup(config);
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

    /// <summary>When the computer that backs up last finished a backup.</summary>
    private static DateTime? LastBackup(Models.AppConfig? config)
        => config?.Backups.Select(b => b.LastRunEndUtc).Where(t => t is not null).Max();

    /// <summary>Most likely the same computer, its system reinstalled and its
    /// files put back.</summary>
    internal bool LooksReinstalled => _sameName && _moves.Count == 0;

    private string LastBackupLine()
        => _lastBackupUtc is { } last ? $"{_other} last backed up {HumanFormat.Ago(last, _now)}." : $"{_other} hasn't finished a backup yet.";

    private void ShowChoice()
    {
        var takeOver = Option("Icon.Backup", LooksReinstalled ? "Yes, carry on backing up from here" : "Make this my computer",
            LooksReinstalled
                ? "Backups continue from this computer, adding to the same history."
                : $"Backups run from here from now on, and {_other} stops backing up. For a computer that replaces it, or the same one after reinstalling its system.",
            () =>
            {
                if (_moves.Count > 0) ShowFolders(); else Close(Choice.TakeOver);
            });
        takeOver.Name = "TakeOverOption";
        var restore = Option("Icon.Restore", LooksReinstalled ? "No, only get files back here" : "Get my files back",
            LooksReinstalled
                ? $"For another computer: nothing is backed up from it, and {_other} carries on."
                : "Restore from your backups. Nothing is backed up from this computer. For a borrowed or second computer.",
            () => { Close(Choice.RestoreOnly); });
        restore.Name = "RestoreOnlyOption";
        var head = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 6) };
        if (LooksReinstalled)
        {
            head.Children.Add(Text($"Is this {_other}, with its system reinstalled?", "card-title"));
            head.Children.Add(Text($"Backspace was set up on {_other}, and every folder it backs up is on this computer. "
                + "A reinstalled system counts as a new computer, so Backspace asks once.", "body"));
            head.Children.Add(Quiet(LastBackupLine()));
        }
        else
        {
            head.Children.Add(Text("This isn't the computer that backs up", "card-title"));
            head.Children.Add(Text($"Backspace backs up from {_other}. Your backups are safe.", "body"));
            var recent = _lastBackupUtc is { } last && _now - last < TimeSpan.FromDays(2);
            head.Children.Add(Quiet(LastBackupLine() + (recent ? $" If {_other} is still in use, choose Get my files back." : "")));
        }
        var options = new StackPanel { Spacing = 12, Children = { head } };
        if (LooksReinstalled) { options.Children.Add(takeOver); options.Children.Add(restore); }
        else { options.Children.Add(restore); options.Children.Add(takeOver); }
        options.Margin = new Thickness(32, 28, 32, 28);
        Content = options;
    }

    /// <summary>After Make this my computer, when backups don't run here
    /// while nobody is signed in: that belongs to the computer, not to the
    /// Backspace folder, so a new or reinstalled one doesn't have it yet.</summary>
    internal void ShowBackgroundOffer(Action setUp, Action later)
    {
        var title = Text("This computer backs up from now on", "card-title");
        var why = Text("Backups run on schedule while you're signed in.", "body");
        var more = Quiet($"If {_other} also backed up when nobody was signed in, set that up here too: it belongs to each computer, "
            + "not to the Backspace folder.");
        var setUpButton = new Button { Content = "Set it up", Name = "SetUpBackground" };
        setUpButton.Classes.Add("primary");
        setUpButton.Click += (_, _) => setUp();
        var laterButton = new Button { Content = "Not now", Name = "BackgroundLater" };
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
        var title = Text(_moves.Count == 1 ? "A folder isn't on this computer" : "Some folders aren't on this computer", "card-title");
        var why = Text(_moves.Count == 1 ? "Choose what its backup does with it." : "Choose what each backup does with them.", "body");
        var list = new StackPanel { Spacing = 10 };
        _choices.Clear();
        for (var i = 0; i < _moves.Count; i++)
            list.Children.Add(FolderCard(_moves[i], "folder" + i));
        var scroller = new ScrollViewer { Content = list, MaxHeight = 440, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };

        var problem = Quiet("", 12.5);
        problem[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("BS.Brush.Danger");
        problem.IsVisible = false;
        problem.Name = "EmptiedBackup";

        var back = new Button { Content = "Back" };
        back.Classes.Add("ghost");
        back.Click += (_, _) => { ShowChoice(); };
        var go = new Button { Content = "Make this my computer", IsDefault = true };
        go.Classes.Add("primary");
        go.Click += (_, _) =>
        {
            var decisions = CurrentDecisions();
            if (_config is not null && SourceRemap.Emptied(_config, decisions) is [var emptied, ..])
            {
                problem.Text = $"«{emptied}» would have no folder left. Keep one of its folders, or remove the backup later in Backups.";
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
            ? $"In «{move.BackupName}». Not on this computer: on a drive that isn't connected, perhaps."
            : $"In «{move.BackupName}». Not on this computer.", 12);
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
            Add(SourceRemap.Choice.UseFound, $"Back up {found} instead",
                "The same folder in this account: the backup carries on from it.");
        Add(SourceRemap.Choice.Keep, "Keep it in the backup",
            "Backed up again when it's back. Until then, each backup reports it missing.");
        Add(SourceRemap.Choice.Stop, "Stop backing it up",
            "What was already backed up can still be restored.");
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
