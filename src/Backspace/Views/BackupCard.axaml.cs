using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Backspace.ViewModels;
using System.Linq;

namespace Backspace.Views;

public partial class BackupCard : UserControl
{
    // Retain the drive/root and enough context, then give the rest of the
    // available width to the final path segments. Full text remains accessible.
    public static Avalonia.Media.TextTrimming SourcePathTrimming { get; } =
        new Avalonia.Media.TextLeadingPrefixTrimming("…", 12);

    /// <summary>Opened under its row in the list of backups (U445): no name,
    /// frame or shadow of its own.</summary>
    public static readonly Avalonia.StyledProperty<bool> IsInRowProperty = Avalonia.AvaloniaProperty.Register<BackupCard, bool>(nameof(IsInRow));
    public bool IsInRow { get => GetValue(IsInRowProperty); set => SetValue(IsInRowProperty, value); }

    public BackupCard()
    {
        InitializeComponent();
    }

    private Avalonia.Threading.DispatcherTimer? _highlightTimer;

    /// <summary>Outline the card in the accent colour for a moment, so a
    /// jump from a notice pill visibly lands here (U036).</summary>
    internal void Highlight()
    {
        if (CardSurface is null) return;
        CardSurface.Classes.Add("jump-highlight");
        _highlightTimer?.Stop();
        _highlightTimer = new Avalonia.Threading.DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(1600) };
        _highlightTimer.Tick += (_, _) => { _highlightTimer?.Stop(); CardSurface.Classes.Remove("jump-highlight"); };
        _highlightTimer.Start();
    }

    internal bool IsHighlighted => CardSurface?.Classes.Contains("jump-highlight") == true;

    private void OnMoreActions(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not BackupCardViewModel card) return;
        var backups = this.GetVisualAncestors().OfType<BackupsView>().FirstOrDefault()?.DataContext as BackupsViewModel;
        if (backups is null) return;
        // Opened under its row, the order it moves in may be hidden by a sorted column.
        var menu = BackupMenu.ForCard(backups, card, ordered: !IsInRow || backups.List.SortedBy is null);
        button.Flyout = menu;
        menu.ShowAt(button);
    }
}
