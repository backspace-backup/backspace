using System;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// 4 November 2026, testing the owner's local_c: every run ended with 92
/// "unsupported file type" errors, all from Windows' app execution aliases in
/// AppData\Local\Microsoft\WindowsApps (wt.exe, winget.exe…), links the engine
/// can't store and no restore can use. Since U165 the rule is one of the
/// Essentials, ticked by default, and matches in every profile,
/// for a whole drive and for a profile folder alike.
/// </summary>
public sealed class WindowsAppsAliasTests
{
    [Theory]
    [InlineData("C:/Users/chris/AppData/Local/Microsoft/WindowsApps/wt.exe")]
    [InlineData("C:/Users/chris/AppData/Local/Microsoft/WindowsApps/app_data/claude.exe")]
    [InlineData("D:/Users/other/AppData/Local/Microsoft/WindowsApps/winget.exe")]
    public void App_execution_aliases_are_left_out_by_the_essentials(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var rules = FilterTranslator.CompileRules(RecommendedFilters.EssentialsText());
        Assert.True(FilterTranslator.Evaluate(rules, path).Excluded, path);
        // The rest of AppData stays in, and so does a copied profile deeper down.
        Assert.False(FilterTranslator.Evaluate(rules, path.Replace("Microsoft/WindowsApps", "Microsoft/Windows")).Excluded);
        Assert.False(FilterTranslator.Evaluate(rules, path.Replace(":/Users/", ":/Backups/Users/")).Excluded);
    }

    /// <summary>U415, 17 December 2026: a second computer's backup of C:\ ended with a
    /// warning for 3,972 files restic can't save ("irregular") and skipped
    /// 26,977 placeholders, all in Windows' container and Sandbox images
    /// under ProgramData\Microsoft\Windows\Containers. The Essentials leave
    /// that folder out; the rest of ProgramData stays, and a backup saved
    /// before that takes Backspace's updated rules gets it by itself.</summary>
    [Theory]
    [InlineData("C:/ProgramData/Microsoft/Windows/Containers/Layers/5740af88-ef43-451b-9259-5b7fc43c64be/Files/Windows/Fonts/StaticCache.dat")]
    [InlineData("C:/ProgramData/Microsoft/Windows/Containers/BaseImages/x/BaseLayer/Files/Windows/winhlp32.exe")]
    public void Windows_container_images_are_left_out_by_the_essentials(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var rules = FilterTranslator.CompileRules(RecommendedFilters.EssentialsText());
        Assert.True(FilterTranslator.Evaluate(rules, path).Excluded, path);
        Assert.False(FilterTranslator.Evaluate(rules, "C:/ProgramData/Microsoft/Windows/Start Menu/Programs/app.lnk").Excluded);
        Assert.False(FilterTranslator.Evaluate(rules, "C:/Users/someone/Containers/Layers/file.txt").Excluded);
        Assert.False(FilterTranslator.Evaluate(rules, "D:/Backups/ProgramData/Microsoft/Windows/Containers/Layers/file.txt").Excluded);

        // Saved before this rule, with updates taken automatically: added.
        var block = RecommendedFilters.RenderBlock(false, false, Array.Empty<RecommendedFilters.CloudSyncFolder>(), new[] { @"C:\" });
        var text = RecommendedFilters.MergeIntoFilters("", block).Replace("\r\n", "\n").Replace("\n?:/ProgramData/Microsoft/Windows/Containers/\n", "\n");
        Assert.DoesNotContain("?:/ProgramData/Microsoft/Windows/Containers/", text);
        var backup = new Backspace.Models.Backup { Name = "Laptop - C", SourcePaths = { @"C:\" }, FiltersText = text, AutoApplyRecommendations = true };
        var config = new Backspace.Models.AppConfig();
        config.Backups.Add(backup);
        Assert.Equal(new[] { "Laptop - C" }, RecommendedFilters.UpdateStored(config));
        Assert.Contains("?:/ProgramData/Microsoft/Windows/Containers/", backup.FiltersText.Split('\n'));
    }
}
