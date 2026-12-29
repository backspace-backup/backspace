using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

namespace Backspace.Views;

/// <summary>What a screen reader says for each button, box and field: the
/// text a person sees on it or beside it. A button holding an icon and a
/// text was announced by its panel's type name, and a field under its
/// caption by nothing (review, 28 December 2026, U463). A name or label set
/// in a page is left as it is.</summary>
internal static class AccessibleNames
{
    private static bool _installed;

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        Control.LoadedEvent.AddClassHandler<Button>((button, _) => NameButton(button));
        Control.LoadedEvent.AddClassHandler<TextBox>((field, _) => { if (field.TemplatedParent is null) NameField(field); });
        Control.LoadedEvent.AddClassHandler<NumericUpDown>((field, _) => NameField(field));
        Control.LoadedEvent.AddClassHandler<ComboBox>((field, _) => NameField(field));
    }

    private static bool Named(Control control)
        => !string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)) || AutomationProperties.GetLabeledBy(control) is not null;

    // Buttons, radio buttons and check boxes.
    private static void NameButton(Button button)
    {
        if (button.TemplatedParent is not null || Named(button) || button.Content is string { Length: > 0 }) return;
        // The text it holds: read when asked for, so a text that changes is followed.
        if (button.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(Says) is { } own) AutomationProperties.SetLabeledBy(button, own);
        // An icon alone: its tooltip.
        else if (ToolTip.GetTip(button) is string { Length: > 0 })
            button.Bind(AutomationProperties.NameProperty, button.GetObservable(ToolTip.TipProperty).Select(tip => tip as string));
        // A box beside its text, as in the lists of files.
        else if (button is ToggleButton && button.GetVisualParent() is Panel row
            && row.Children.Where(c => c != button).SelectMany(c => c.GetVisualDescendants().Prepend(c)).OfType<TextBlock>().FirstOrDefault(Says) is { } beside)
            AutomationProperties.SetLabeledBy(button, beside);
    }

    // A field: the caption before it, in its panel or the ones around it.
    private static void NameField(Control field)
    {
        if (Named(field)) return;
        Visual inner = field;
        for (var depth = 0; depth < 3 && inner.GetVisualParent() is { } parent; depth++, inner = parent)
        {
            if (parent is not Panel panel || inner is not Control child) continue;
            var before = panel.Children.Take(panel.Children.IndexOf(child)).Reverse();
            // Its caption, or the title of a block of texts beside it.
            if (before.Select(b => b as TextBlock ?? (b is Panel texts && !texts.GetVisualDescendants().Any(d => d is InputElement { Focusable: true })
                    ? texts.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(Says) : null))
                .FirstOrDefault(t => t is not null && Says(t)) is not { } caption) continue;
            AutomationProperties.SetLabeledBy(field, caption);
            return;
        }
        if (field is TextBox { PlaceholderText: { Length: > 0 } hint }) AutomationProperties.SetName(field, hint);
    }

    // An icon is a text too, of one symbol.
    private static bool Says(TextBlock text) => text.Text is { } said && said.Any(char.IsLetterOrDigit) && !said.Any(c => c is >= '\uE000' and <= '\uF8FF');

    private static IObservable<string?> Select(this IObservable<object?> tips, Func<object?, string?> name) => new Mapped(tips, name);
    private sealed class Mapped(IObservable<object?> source, Func<object?, string?> map) : IObservable<string?>
    {
        public IDisposable Subscribe(IObserver<string?> observer) => source.Subscribe(new To(observer, map));
        private sealed class To(IObserver<string?> observer, Func<object?, string?> map) : IObserver<object?>
        {
            public void OnCompleted() => observer.OnCompleted();
            public void OnError(Exception error) => observer.OnError(error);
            public void OnNext(object? value) => observer.OnNext(map(value));
        }
    }
}
