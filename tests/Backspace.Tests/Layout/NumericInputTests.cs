using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Backspace.Tests.Layout;

/// <summary>U348 (owner, 8 December 2026): the quiet skipped-run field took
/// letters, and its arrows could show 10.0. Number fields take digits only,
/// typed or pasted, and whole-number fields show whole numbers.</summary>
public sealed class NumericInputTests
{
    private static (Window, NumericUpDown, TextBox) Show(NumericUpDown field)
    {
        var window = new Window { Width = 300, Height = 120, Content = field };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var box = field.GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        Dispatcher.UIThread.RunJobs();
        return (window, field, box);
    }

    [AvaloniaFact]
    public void Letters_typed_or_pasted_are_refused_and_arrows_show_whole_numbers()
    {
        // As the backup editor's and onboarding's "Quiet skipped-run alerts for…".
        var (window, field, box) = Show(new NumericUpDown { Minimum = 0, Maximum = 365, Value = 9 });
        try
        {
            Assert.Equal("9", box.Text);
            box.SelectAll();
            window.KeyTextInput("a");
            window.KeyTextInput("1");
            window.KeyTextInput("x");
            window.KeyTextInput("2");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("12", box.Text);
            // Pasted (or set) text keeps only its digits.
            box.Text = "3 days";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("3", box.Text);

            field.Value = 9;
            field.Increment = 1;
            Dispatcher.UIThread.RunJobs();
            var spinner = field.GetVisualDescendants().OfType<ButtonSpinner>().First();
            spinner.RaiseEvent(new SpinEventArgs(Spinner.SpinEvent, SpinDirection.Increase));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(10m, field.Value);
            Assert.Equal("10", box.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void A_field_with_decimals_or_a_unit_keeps_them()
    {
        var (window, field, box) = Show(new NumericUpDown { Minimum = 0.01m, Maximum = 100, Value = 5, FormatString = "0.##'%'" });
        try
        {
            Assert.Equal("5%", box.Text);
            box.SelectAll();
            var separator = System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
            foreach (var c in "2" + separator + "5z") window.KeyTextInput(c.ToString());
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("2" + separator + "5", box.Text);
        }
        finally { window.Close(); }
    }
}
