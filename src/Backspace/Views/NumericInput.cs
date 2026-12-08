using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Backspace.Views;

/// <summary>
/// U348 (owner, 8 December 2026: "In Quiet skipped run alerts, it accepts
/// non numbers in the selector! Horrible! And if I move up or down it may
/// show 10.0"). Every number field in Backspace takes only digits (and the
/// decimal separator where its format has decimals), typed or pasted, and a
/// field without its own format shows whole numbers: 10, never 10.0.
/// </summary>
internal static class NumericInput
{
    private static bool _installed;

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        // Before the field's own text box sees the character.
        InputElement.TextInputEvent.AddClassHandler<NumericUpDown>(OnTextInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        Control.LoadedEvent.AddClassHandler<NumericUpDown>((field, _) => Prepare(field));
    }

    /// <summary>Whole numbers unless the field's own format has decimals.</summary>
    internal static bool AllowsDecimals(NumericUpDown field) => (field.FormatString ?? "").Contains('.');

    private static void Prepare(NumericUpDown field)
    {
        if (string.IsNullOrEmpty(field.FormatString))
        {
            field.FormatString = "0";
            field.ParsingNumberStyle = NumberStyles.Integer;
        }
        // Pasted text: keep only what could be typed.
        if (field.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } box && box.Tag is not "numeric")
        {
            box.Tag = "numeric";
            box.TextChanged += (_, _) =>
            {
                var text = box.Text ?? "";
                var kept = Keep(field, text);
                if (kept != text)
                {
                    var caret = Math.Min(box.CaretIndex, kept.Length);
                    box.Text = kept;
                    box.CaretIndex = caret;
                }
            };
        }
    }

    private static void OnTextInput(NumericUpDown field, TextInputEventArgs e)
    {
        if (e.Text is { Length: > 0 } text && Keep(field, text) != text) e.Handled = true;
    }

    /// <summary>The characters a number field accepts, in order.</summary>
    internal static string Keep(NumericUpDown field, string text)
    {
        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        var decimals = AllowsDecimals(field);
        var allowNegative = field.Minimum < 0;
        // A format's quoted text (the % in 0.##'%') is the field's own.
        var literal = string.Concat((field.FormatString ?? "").Split('\x27').Where((_, i) => i % 2 == 1));
        var kept = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsAsciiDigit(c)) kept.Append(c);
            else if (decimals && separator.Contains(c)) kept.Append(c);
            else if (allowNegative && c == '-') kept.Append(c);
            else if (literal.Contains(c)) kept.Append(c);
        }
        return kept.ToString();
    }
}
