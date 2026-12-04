using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Services;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U301 (owner, 4 December 2026): Backspace opened from the Downloads folder
/// offers once to move itself (to Documents\Backspace, or to a folder the
/// person chooses in place), or to stay. A stand-in profile replaces the account's
/// folders, so the person's own Downloads is never touched.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S121_MoveOutOfDownloads : ScenarioBase
{
    protected override string ScenarioName => "S121-move-out-of-downloads";

    [AvaloniaFact] public async Task Run_S121() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var profile = Path.Combine(ctx.RootDir, "profile");
        var downloads = Path.Combine(profile, "Downloads");
        Directory.CreateDirectory(Path.Combine(downloads, "Backspace-1.2"));
        Directory.CreateDirectory(Path.Combine(profile, "Documents"));
        var previous = Environment.GetEnvironmentVariable(DownloadsRelocation.ProfileVariable);
        Environment.SetEnvironmentVariable(DownloadsRelocation.ProfileVariable, profile);
        try
        {
            // Where Backspace counts as "in Downloads".
            Assert.True(DownloadsRelocation.InDownloads(downloads, DownloadsRelocation.Downloads()));
            Assert.True(DownloadsRelocation.InDownloads(Path.Combine(downloads, "Backspace-1.2"), DownloadsRelocation.Downloads()));
            Assert.False(DownloadsRelocation.InDownloads(profile + Path.DirectorySeparatorChar + "Downloads2", DownloadsRelocation.Downloads()));
            Assert.False(DownloadsRelocation.InDownloads(Path.Combine(profile, "Documents"), DownloadsRelocation.Downloads()));
            // Asked only once.
            Assert.True(DownloadsRelocation.ShouldOffer(downloads, answered: false));
            Assert.False(DownloadsRelocation.ShouldOffer(downloads, answered: true));
            Assert.False(DownloadsRelocation.ShouldOffer(Path.Combine(profile, "Documents"), answered: false));

            // The recommendation: Documents\Backspace, synced or not (owner,
            // 4 December 2026: a synced copy of the settings is a good thing).
            var recommended = DownloadsRelocation.Recommended();
            Assert.Equal(Path.Combine(profile, "Documents", "Backspace"), recommended);
            Assert.Equal("Documents › Backspace", DownloadsMoveWindow.Friendly(recommended));

            // A chosen folder: as it is when empty, a Backspace folder inside
            // it otherwise; never Downloads.
            var empty = Directory.CreateDirectory(Path.Combine(ctx.RootDir, "Apps")).FullName;
            Assert.Equal(empty, DownloadsRelocation.TargetFor(empty));
            File.WriteAllText(Path.Combine(empty, "other.txt"), "x");
            Assert.Equal(Path.Combine(empty, "Backspace"), DownloadsRelocation.TargetFor(empty));
            Assert.Null(DownloadsRelocation.TargetFor(Path.Combine(downloads, "Sub")));

            var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
            var window = new DownloadsMoveWindow(recommended);
            var answer = window.ShowDialog<DownloadsMoveWindow.Choice>(owner);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "move out of downloads",
                "\"Move Backspace out of Downloads?\", one sentence why, a card with a folder icon reading Documents › Backspace (full path under it) and Change…, \"Only Backspace moves. You won't be asked again.\", then Keep it here and Move Backspace.");
            window.Close();
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(DownloadsMoveWindow.Choice.Keep, await answer); // Closing counts as keeping it.

            // Change… in place: a folder in Downloads is refused on the spot,
            // another folder replaces the card.
            window = new DownloadsMoveWindow(recommended);
            answer = window.ShowDialog<DownloadsMoveWindow.Choice>(owner);
            await ctx.Driver.PumpAsync(200);
            window.PickFolderForTests = () => Path.Combine(downloads, "Sub");
            Assert.True(ctx.Driver.ClickButton(window, "Change…"));
            await ctx.Driver.PumpAsync(200);
            Assert.Equal(recommended, window.Target);
            window.PickFolderForTests = () => empty;
            Assert.True(ctx.Driver.ClickButton(window, "Change…"));
            await ctx.Driver.PumpAsync(300);
            Assert.Equal(Path.Combine(empty, "Backspace"), window.Target);
            ctx.Snapshot(window, "another folder chosen",
                "The card now reads Backspace with the chosen Apps\\Backspace path under it (a Backspace folder inside the chosen one, because it was not empty).");
            Assert.True(ctx.Driver.ClickButton(window, "Move Backspace"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(DownloadsMoveWindow.Choice.Move, await answer);
            Assert.Equal(Path.Combine(empty, "Backspace"), window.Target);
            owner.Close();
        }
        finally { Environment.SetEnvironmentVariable(DownloadsRelocation.ProfileVariable, previous); }
    }
}
