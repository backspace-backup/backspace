using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Views;

/// <summary>U437: the backup's name, in its pill, stands on the same line of
/// text as the words around it, with each system's own font. German puts the
/// word after the name.</summary>
public sealed class NamedTitleViewTests
{
    [AvaloniaTheory]
    [InlineData("Edit", "local_c", "")]
    [InlineData("", "local_c", "bearbeiten")]
    [InlineData("Edit", "local_c", "now")]
    [InlineData("Settings of", "A name long enough to need a line of its own in this window", "")]
    public void The_name_stands_on_the_same_line_as_the_words(string before, string name, string after)
    {
        var view = new NamedTitleView { DataContext = new NamedTitle(before, name, after) };
        var window = new Window { Width = before == "Settings of" ? 300 : 700, Height = 200, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            TextBlock Text(string named) => view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == named);
            double Line(TextBlock text) => text.TranslatePoint(new Point(0, text.TextLayout.Baseline), window)!.Value.Y;
            var pill = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NamePill");
            Assert.True(pill.Margin.Top > 0); // centred, it stood too high
            foreach (var words in new[] { "Before", "After" }.Select(Text).Where(t => t.IsVisible))
            {
                var apart = Line(Text("BackupName")) - Line(words);
                if (before == "Settings of") Assert.True(apart > 20); // under the words, not beside them
                else Assert.InRange(apart, -0.6, 0.6);
            }
            // The name changes with the window open.
            view.DataContext = new NamedTitle(before, name);
            window.UpdateLayout();
            Assert.False(Text("After").IsVisible);
        }
        finally { window.Close(); }
    }
}
