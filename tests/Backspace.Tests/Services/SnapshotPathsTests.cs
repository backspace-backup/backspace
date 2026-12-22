using System;
using System.IO;
using System.Linq;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U438: on macOS and Linux a backslash is an ordinary character in a file's
/// name (systemd writes <c>dev-disk-by\x2duuid.swap</c>). Backspace took it for
/// a folder separator there, so such a file was backed up, but a restore asked
/// restic for another path and a restore check called it lost.
/// </summary>
public sealed class SnapshotPathsTests
{
    private const string Name = "dev-disk-by\\x2duuid.swap";
    private static bool Windows => OperatingSystem.IsWindows();

    [Fact]
    public void A_backslash_separates_folders_on_Windows_only()
    {
        Assert.Equal(Windows ? "units/dev-disk-by/x2duuid.swap" : "units/" + Name, SnapshotPaths.Slashes("units/" + Name));
        Assert.Equal(Windows ? "units/dev-disk-by/x2duuid.swap" : "units/" + Name, ResticEngine.NormalizeRestoreRelativePath("/units/" + Name));
        // A path from settings written on Windows means the same anywhere.
        Assert.Equal("C/Users/me/Documents", ResticEngine.SourcePathToSnapshotPrefix(@"C:\Users\me\Documents"));
        Assert.Equal("server/share/dir", ResticEngine.SourcePathToSnapshotPrefix(@"\\server\share\dir"));
        Assert.Equal(Windows ? "home/me/odd/folder" : "home/me/odd\\folder", ResticEngine.SourcePathToSnapshotPrefix("/home/me/odd\\folder/"));
    }

    [Fact]
    public void A_restore_asks_restic_for_exactly_that_name()
    {
        // Go's filepath.Match escapes with a backslash, except on Windows,
        // where such a name can't exist.
        if (Windows) Assert.Equal("/units/a", ResticEngine.ResticIncludeLine("units/a"));
        else Assert.Equal("/units/dev-disk-by\\\\x2duuid.swap", ResticEngine.ResticIncludeLine("units/" + Name));
    }

    [Fact]
    public void Leaving_the_folder_restored_into_is_still_refused()
    {
        Assert.ThrowsAny<InvalidOperationException>(() => ResticEngine.NormalizeRestoreRelativePath("a/../../b"));
        if (Windows) Assert.ThrowsAny<InvalidOperationException>(() => ResticEngine.NormalizeRestoreRelativePath("a\\..\\..\\b"));
        // Elsewhere that is one odd name, inside the folder.
        else Assert.Equal("a\\..\\..\\b", ResticEngine.NormalizeRestoreRelativePath("a\\..\\..\\b"));
    }

    [Fact]
    public void A_file_so_named_on_disk_keeps_its_name_below_its_source()
    {
        Assert.SkipWhen(Windows, "macOS and Linux only: a name with a backslash");
        using var workspace = new TempWorkspace("backslash");
        var source = workspace.Sub("source");
        var file = Path.Combine(source, "units", Name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "swap");
        Assert.Equal("units/" + Name, TreeWalk.Relative(source, file));
        Assert.Equal("units/" + Name, ResticEngine.RelativeLiteral(source, file));
        Assert.Equal("units/" + Name, ItemVersionsViewModel.Relative(source, file));
        Assert.Equal(file, ResticEngine.JoinLiteral(source, "units/" + Name));
        Assert.Equal(file, BackupVerifier.SafeVerificationPath(source, "units/" + Name));
        // The rule that keeps it, and nothing beside it, as Simulate reads it.
        var rule = BackupEditorViewModel.KeepRule(file);
        var rules = FilterTranslator.CompileRules("*.swap\n" + rule + "\n");
        Assert.False(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(file)).Excluded);
        Assert.True(FilterTranslator.Evaluate(rules, FilterTranslator.ResticPath(Path.Combine(source, "units", "other.swap"))).Excluded);
    }
}
