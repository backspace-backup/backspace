using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Backspace.Views;

/// <summary>Why something couldn't be read, with the one thing to do about it
/// beside it (U367): Try again, Sign in again, Open this destination. Shown
/// only while there is a text; the button only when there is something to do.</summary>
public sealed class TroubleCallout : Border
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<TroubleCallout, string?>(nameof(Text));
    public static readonly StyledProperty<string?> ActionTextProperty = AvaloniaProperty.Register<TroubleCallout, string?>(nameof(ActionText));
    public static readonly StyledProperty<ICommand?> CommandProperty = AvaloniaProperty.Register<TroubleCallout, ICommand?>(nameof(Command));

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? ActionText { get => GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }
    public ICommand? Command { get => GetValue(CommandProperty); set => SetValue(CommandProperty, value); }

    private readonly SelectableTextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    internal Button ActionButton { get; } = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };

    protected override Type StyleKeyOverride => typeof(Border);

    public TroubleCallout()
    {
        Classes.Add("callout");
        IsVisible = false;
        _text.Classes.Add("body");
        _text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("BS.Brush.FgPrimary"));
        ActionButton.Classes.Add("ghost");
        ActionButton.IsVisible = false;
        Grid.SetColumn(ActionButton, 1);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(_text);
        grid.Children.Add(ActionButton);
        Child = grid;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) { _text.Text = Text; IsVisible = !string.IsNullOrEmpty(Text); }
        else if (change.Property == ActionTextProperty) { ActionButton.Content = ActionText; ActionButton.IsVisible = !string.IsNullOrEmpty(ActionText); }
        else if (change.Property == CommandProperty) ActionButton.Command = Command;
    }
}
