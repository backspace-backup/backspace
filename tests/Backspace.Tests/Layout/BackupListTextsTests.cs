using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Backspace.Localization;
using Xunit;

namespace Backspace.Tests.Layout;

/// <summary>What a row of the backups list says fits its column in the smallest
/// window, in every language: only the age after the dot may give way (U445).</summary>
public class BackupListTextsTests
{
    /// <summary>The room for the text of "Last backup" at 920 px.</summary>
    private const double Room = 124;

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    [InlineData("it")]
    [InlineData("pt-BR")]
    public void What_a_row_says_fits_in_the_smallest_window(string language)
    {
        try
        {
            Tr.Use(language);
            Assert.True(Application.Current!.TryFindResource("BS.Font.Body", out var font));
            var tooLong = new List<string>();
            foreach (var key in new[] { "CheckFailed", "CheckIncomplete", "CheckOverdue", "Failed", "Incomplete", "Warnings", "Skipped", "Stopped", "Overdue" })
            {
                var said = Tr.Get("Code_BackupList_" + key).Split(" · ")[0];
                var text = new TextBlock { Text = said, FontFamily = (FontFamily)font!, FontSize = 13, FontWeight = FontWeight.SemiBold };
                text.Measure(Size.Infinity);
                Assert.True(text.DesiredSize.Width > 10, key);
                if (text.DesiredSize.Width > Room) tooLong.Add($"{said}: {text.DesiredSize.Width:0} px");
            }
            Assert.True(tooLong.Count == 0, string.Join("; ", tooLong));
        }
        finally { Tr.Use(""); }
    }
}
