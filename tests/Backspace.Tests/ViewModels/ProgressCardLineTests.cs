using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U193 (11 November 2026): the card's running line keeps the files
/// checked, the changes backed up and the time left; the size, the data
/// uploaded and its speed stay in the hover.</summary>
public sealed class ProgressCardLineTests
{
    [Fact]
    public void The_owners_line_fits_one_line_and_keeps_what_moves()
        => Assert.Equal("122,087 of ~428,634 files checked · 1.2 of ~25 GB of changes backed up · about 9m left",
            BackupCardViewModel.CardLine("Backing up · 122,087 of ~428,634 files checked (~164 GB) · 1.2 of ~25 GB changed files backed up · 181 MB of new data uploaded, 2.0 MB/s · about 9m left"));

    [Theory]
    // Before the changes are known: the percentage and the size go, Scanning stays.
    [InlineData("12.5% · Scanning · 1,000 of 2,000+ files checked (3.0 GB)", "Scanning · 1,000 of 2,000+ files checked")]
    [InlineData("Backing up · 10 of 20 files checked (1 of 2 GB) · 5 MB of new data uploaded", "10 of 20 files checked")]
    [InlineData("Backing up · 600,001 of 600,001 files checked (176 GB) · no changed files", "600,001 of 600,001 files checked · no changed files")]
    [InlineData("", "")]
    // U259: the time taken is already beside Running; a second clock went.
    [InlineData("Preparing the backup · 45s", "Preparing the backup")]
    [InlineData("Preparing the backup · 4m 5s", "Preparing the backup")]
    [InlineData("Preparing the backup · 1h 5m", "Preparing the backup")]
    // ...but not the time left, nor a count that only looks like a time.
    [InlineData("Backing up · 10 of 20 files checked (1 of 2 GB) · about 10m left", "10 of 20 files checked · about 10m left")]
    public void Other_lines(string detail, string expected) => Assert.Equal(expected, BackupCardViewModel.CardLine(detail));

    /// <summary>U396 (owner, 14 December 2026): what a resumed first backup
    /// is doing stays on hover and in the log; the card's line is the one
    /// settled in U315.</summary>
    [Fact]
    public void A_resumed_first_backup_says_what_it_confirms_on_hover_only()
    {
        var detail = "Backing up · 8.0 of ~151 GB · 5.0 MB of new data uploaded · " + BackupLiveProgress.RereadingText + " · about 11h left";
        Assert.Equal("8.0 of ~151 GB · about 11h left", BackupCardViewModel.CardLine(detail));
        using var card = new BackupCardViewModel(new Backspace.Models.Backup { Name = "C" }, showActions: false, showProgress: false) { ProgressDetail = detail };
        Assert.Contains("\n" + BackupLiveProgress.RereadingText + "\n", card.ProgressTooltip);
        Assert.DoesNotContain("reading again", BackupLiveProgress.RereadingText);
    }
}
