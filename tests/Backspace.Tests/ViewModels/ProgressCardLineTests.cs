using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U193 (11 November 2026) kept the card's running line to one line;
/// U324 (5 December) and U417 (19 December 2026) give a one-source backup
/// what one with several sources says: the files checked, the size read of
/// the source's (or the changes backed up, once counted), the upload's speed
/// while data is sent and the time left. The amount uploaded stays on hover.</summary>
public sealed class ProgressCardLineTests
{
    [Fact]
    public void The_owners_line_keeps_the_speed_and_drops_the_amount_uploaded()
        => Assert.Equal("122,087 of ~428,634 files checked · 1.2 of ~25 GB of changes backed up · 2.0 MB/s · 9m left",
            BackupCardViewModel.CardLine("Backing up · 122,087 of ~428,634 files checked (~164 GB) · 1.2 of ~25 GB changed files backed up · 181 MB of new data uploaded, 2.0 MB/s · 9m left"));

    /// <summary>U417: local_c while restic still counted said only "453,437
    /// files checked"; the hover had the size and the speed.</summary>
    [Fact]
    public void While_restic_counts_the_size_read_and_the_speed_show()
        => Assert.Equal("453,437 of 470,000+ files checked · 120 of ~224 GB · 2.0 MB/s",
            BackupCardViewModel.CardLine("Backing up · 453,437 of 470,000+ files checked (120 of ~224 GB) · 181 MB of new data uploaded, 2.0 MB/s"));

    [Theory]
    // Before the changes are known: the percentage goes, Scanning stays; a
    // size alone (what was read so far) stays on hover.
    [InlineData("12.5% · Scanning · 1,000 of 2,000+ files checked (3.0 GB)", "Scanning · 1,000 of 2,000+ files checked")]
    // No speed while nothing is being sent.
    [InlineData("Backing up · 10 of 20 files checked (1 of 2 GB) · 5 MB of new data uploaded", "10 of 20 files checked · 1 of 2 GB")]
    [InlineData("Backing up · 600,001 of 600,001 files checked (176 GB) · no changed files", "600,001 of 600,001 files checked · no changed files")]
    [InlineData("", "")]
    // U259: the time taken is already beside Running; a second clock went.
    [InlineData("Preparing the backup · 45s", "Preparing the backup")]
    [InlineData("Preparing the backup · 4m 5s", "Preparing the backup")]
    [InlineData("Preparing the backup · 1h 5m", "Preparing the backup")]
    // ...but not the time left, nor a count that only looks like a time.
    [InlineData("Backing up · 10 of 20 files checked (1 of 2 GB) · 10m left", "10 of 20 files checked · 1 of 2 GB · 10m left")]
    public void Other_lines(string detail, string expected) => Assert.Equal(expected, BackupCardViewModel.CardLine(detail));

    /// <summary>U396 (owner, 14 December 2026): what a resumed first backup
    /// is doing stays on hover and in the log; the card's line is the one
    /// settled in U315.</summary>
    [Fact]
    public void A_resumed_first_backup_says_what_it_confirms_on_hover_only()
    {
        var detail = "Backing up · 8.0 of ~151 GB · 5.0 MB of new data uploaded · " + BackupLiveProgress.RereadingText + " · 11h left";
        Assert.Equal("8.0 of ~151 GB · 11h left", BackupCardViewModel.CardLine(detail));
        using var card = new BackupCardViewModel(new Backspace.Models.Backup { Name = "C" }, showActions: false, showProgress: false) { ProgressDetail = detail };
        Assert.Contains("\n" + BackupLiveProgress.RereadingText + "\n", card.ProgressTooltip);
        Assert.DoesNotContain("reading again", BackupLiveProgress.RereadingText);
    }

    /// <summary>U417 (owner, 19 December 2026: "Dropbox doesn't show
    /// 'about'"): a time left is said without it, and a line an older version
    /// wrote with it is still read.</summary>
    [Fact]
    public void A_time_left_is_said_without_about_and_read_either_way()
    {
        Assert.Equal("9m left", BackupLiveProgress.TimeLeft(System.TimeSpan.FromMinutes(8.2)));
        Assert.Equal(System.TimeSpan.FromMinutes(9), BackupLiveProgress.LeftOf("x · about 9m left"));
        Assert.Equal(System.TimeSpan.FromMinutes(9), BackupLiveProgress.LeftOf("x · 9m left"));
        Assert.Null(BackupLiveProgress.LeftOf("120 files left out by a rule"));
        Assert.Null(BackupLiveProgress.LeftOf("1.5m left"));
        Assert.Null(BackupLiveProgress.LeftOf("x · left"));
    }
}
