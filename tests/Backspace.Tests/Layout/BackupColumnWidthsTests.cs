using System.Linq;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Layout;

/// <summary>How the list of backups shares its width out (U447).</summary>
public class BackupColumnWidthsTests
{
    // name, last backup, health, destination, next run, buttons
    private static readonly double[] Whole = [180, 150, 110, 330, 170, 128];
    private static readonly double[] Least = [180, 90, 70, 330, 110, 128];

    [Theory]
    [InlineData(600)] [InlineData(780)] [InlineData(900)] [InlineData(1000)] [InlineData(1100)] [InlineData(1600)]
    public void It_uses_the_whole_width_and_never_more(double width)
    {
        var widths = BackupColumnWidths.Share(width, Whole, Least);
        Assert.Equal(width, widths.Sum(), 1);
        Assert.Equal(128, widths[5], 1); // the buttons always whole
        Assert.All(widths, w => Assert.True(w >= 0));
    }

    [Fact]
    public void With_room_every_column_has_all_it_needs_and_the_buttons_no_more()
        => Assert.All(BackupColumnWidths.Share(1400, Whole, Least).Zip(Whole), x => Assert.True(x.First >= x.Second));

    [Fact]
    public void The_longest_gives_way_first()
    {
        // 68 px short: the long destination alone, not the name nor an age.
        var widths = BackupColumnWidths.Share(1000, Whole, Least);
        Assert.Equal([180, 150, 110, 262, 170, 128], widths.Select(w => System.Math.Round(w)));
        // Then what follows a dot: how often it runs first, the last backup's age last.
        widths = BackupColumnWidths.Share(860, Whole, Least);
        Assert.Equal((180, 150), (widths[0], widths[1]));
        Assert.True(widths[4] < 170 && widths[4] >= 110);
    }

    [Fact]
    public void A_title_is_never_cut()
        => Assert.Equal(136, BackupColumnWidths.Share(654, Whole, Least, [136, 100, 80, 100, 100, 0])[0], 1);

    [Fact]
    public void A_long_sentence_gives_way_before_any_title()
    {
        // The smallest window, in French: "Contrôle de la structure pas encore exécuté" under Last backup.
        double[] titles = [152, 184, 0, 0, 176, 0];
        var widths = BackupColumnWidths.Share(620, [156, 260, 0, 0, 180, 100], [156, 260, 0, 0, 90, 100], titles);
        Assert.Equal(620, widths.Sum(), 1);
        Assert.All(widths.Zip(titles), x => Assert.True(x.First >= x.Second - 0.01));
    }

    [Fact]
    public void A_column_that_is_not_shown_takes_nothing()
    {
        var widths = BackupColumnWidths.Share(640, [150, 150, 0, 0, 170, 98], [150, 90, 0, 0, 110, 98]);
        Assert.Equal((0, 0), (widths[2], widths[3]));
        Assert.Equal(640, widths.Sum(), 1);
    }
}
