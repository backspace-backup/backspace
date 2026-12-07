using System;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U253 (owner, 16 November 2026): App updates shows only what is new
/// since the installed version, not every earlier release's notes.</summary>
public sealed class ReleaseNotesTests
{
    private const string Notes = """
        ## What's new in 1.1.54

        - Icon baked in.

        ### From 1.1.53

        - Smooth motion.

        ### From 1.1.52

        - Green stopped tile.
        """;

    [Fact]
    public void Only_the_versions_newer_than_the_installed_one_are_shown()
    {
        var one = ReleaseNotes.Since(Notes, new Version(1, 1, 53));
        Assert.Contains("Icon baked in", one);
        Assert.DoesNotContain("From 1.1.53", one);
        Assert.DoesNotContain("Smooth motion", one);

        var two = ReleaseNotes.Since(Notes, new Version(1, 1, 52, 0));
        Assert.Contains("Icon baked in", two);
        Assert.Contains("Smooth motion", two);
        Assert.DoesNotContain("Green stopped tile", two);

        Assert.Contains("Green stopped tile", ReleaseNotes.Since(Notes, new Version(1, 0, 2)));
    }

    [Fact]
    public void Notes_without_version_headings_are_kept_whole()
        => Assert.Equal("A clearer interface and safer updates.", ReleaseNotes.Since("A clearer interface and safer updates.", new Version(1, 1, 53)));

    internal static string Published()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "RELEASE-NOTES.md"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return System.IO.File.ReadAllText(System.IO.Path.Combine(dir!.FullName, "RELEASE-NOTES.md"));
    }

    /// <summary>U311 (owner, 5 December 2026: "When i updated it didn't show
    /// the changes as usual but just a link to the full release notes"): the
    /// notes published with a release are RELEASE-NOTES.md, and App updates
    /// finds each version's changes in them.</summary>
    [Fact]
    public void The_published_notes_list_each_version_newer_than_the_installed_one()
    {
        var notes = Published();
        var top = System.Text.RegularExpressions.Regex.Match(notes, @"\A## What's new in (\d+)\.(\d+)\.(\d+)\r?\n");
        Assert.True(top.Success, "RELEASE-NOTES.md starts with this version's heading");
        var latest = new Version(int.Parse(top.Groups[1].Value), int.Parse(top.Groups[2].Value), int.Parse(top.Groups[3].Value));

        // Installed one version behind (the first "From" heading): only the latest version's changes.
        var previous = System.Text.RegularExpressions.Regex.Match(notes, @"^### From (\d+)\.(\d+)\.(\d+)", System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert.True(previous.Success);
        var oneBehind = ReleaseNotes.Since(notes, new Version(int.Parse(previous.Groups[1].Value), int.Parse(previous.Groups[2].Value), int.Parse(previous.Groups[3].Value)));
        Assert.StartsWith("## What's new in " + latest, oneBehind);
        Assert.Contains("- **", oneBehind);
        Assert.DoesNotContain("### From", oneBehind);
        // Several behind: every version since, and nothing older.
        var fromFour = ReleaseNotes.Since(notes, new Version(1, 1, 84));
        foreach (var v in new[] { "1.1.85", "1.1.86", "1.1.87" }) Assert.Contains("### From " + v, fromFour);
        Assert.DoesNotContain("### From 1.1.84", fromFour);
        Assert.Contains("Make this my computer asks folder by folder", fromFour);
        Assert.Contains("the Boot folder", fromFour);
        // What GitHub generated for 1.1.85 to 1.1.87: a link, no change listed.
        var generated = "**Full Changelog**: https://github.com/backspace-backup/backspace/compare/v1.1.86...v1.1.87";
        Assert.DoesNotContain("- **", ReleaseNotes.Since(generated, new Version(1, 1, 86)));
    }
}
