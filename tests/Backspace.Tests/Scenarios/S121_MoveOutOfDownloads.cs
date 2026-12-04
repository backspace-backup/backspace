using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Services.Platform.Windows;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U301 (owner, 4 December 2026): Backspace opened from the Downloads folder
/// offers once to move itself (to Documents\Backspace, or to
/// %LOCALAPPDATA%\Programs\Backspace when Documents is synced), to a folder
/// the person chooses, or to stay. A stand-in profile replaces the account's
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
            Assert.False(DownloadsRelocation.InDownloads(profile + @"\Downloads2", DownloadsRelocation.Downloads()));
            Assert.False(DownloadsRelocation.InDownloads(Path.Combine(profile, "Documents"), DownloadsRelocation.Downloads()));
            // Asked only once.
            Assert.True(DownloadsRelocation.ShouldOffer(downloads, answered: false));
            Assert.False(DownloadsRelocation.ShouldOffer(downloads, answered: true));
            Assert.False(DownloadsRelocation.ShouldOffer(Path.Combine(profile, "Documents"), answered: false));

            // The recommendation: Documents\Backspace, or the per-account
            // programs folder when Documents is synced.
            var (plain, none) = DownloadsRelocation.Recommended(_ => false);
            Assert.Equal(Path.Combine(profile, "Documents", "Backspace"), plain);
            Assert.Null(none);
            var (synced, why) = DownloadsRelocation.Recommended(_ => true);
            Assert.Equal(Path.Combine(profile, "AppData", "Local", "Programs", "Backspace"), synced);
            Assert.NotNull(why);

            // A chosen folder: as it is when empty, a Backspace folder inside
            // it otherwise; never Downloads.
            var empty = Directory.CreateDirectory(Path.Combine(ctx.RootDir, "Apps")).FullName;
            Assert.Equal(empty, DownloadsRelocation.TargetFor(empty));
            File.WriteAllText(Path.Combine(empty, "other.txt"), "x");
            Assert.Equal(Path.Combine(empty, "Backspace"), DownloadsRelocation.TargetFor(empty));
            Assert.Null(DownloadsRelocation.TargetFor(Path.Combine(downloads, "Sub")));

            var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
            var window = new DownloadsMoveWindow(Path.Combine(downloads, "Backspace-1.2"), plain, null);
            var answer = window.ShowDialog<DownloadsMoveWindow.Choice>(owner);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "move out of downloads",
                "\"Move Backspace out of Downloads?\" naming where it runs and the recommended Documents\\Backspace, with Keep it here, Choose another folder… and Move it there.");
            window.Close();
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(DownloadsMoveWindow.Choice.Keep, await answer); // Closing counts as keeping it.

            window = new DownloadsMoveWindow(Path.Combine(downloads, "Backspace-1.2"), synced, why);
            answer = window.ShowDialog<DownloadsMoveWindow.Choice>(owner);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "documents synced",
                "The same question when Documents is synced to the cloud: the recommendation is the Programs\\Backspace folder in the account's local app data, with the reason under it.");
            Assert.True(ctx.Driver.ClickButton(window, "Move it there"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(DownloadsMoveWindow.Choice.Move, await answer);
            owner.Close();
        }
        finally { Environment.SetEnvironmentVariable(DownloadsRelocation.ProfileVariable, previous); }
    }
}
