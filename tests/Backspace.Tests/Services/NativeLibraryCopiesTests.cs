using System;
using System.IO;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U438: the libraries earlier versions unpacked go, never this
/// build's own, a recently used one, or anything .NET didn't put there.</summary>
public sealed class NativeLibraryCopiesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-unpacked-").FullName;
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private string Copy(string id, int daysOld, params string[] files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, ".net", "Backspace", id)).FullName;
        foreach (var file in files) File.WriteAllText(Path.Combine(folder, file), "x");
        Directory.SetLastWriteTimeUtc(folder, Now.AddDays(-daysOld));
        return folder;
    }

    [Fact]
    public void Only_libraries_no_version_has_used_for_a_month_are_removed()
    {
        var own = Copy("rmRNQnujX--x", 90, "libSkiaSharp.dll");
        var old = Copy("26T4MDKtc258", 31, "libSkiaSharp.dll", "libHarfBuzzSharp.so", "libAvaloniaNative.dylib");
        var recent = Copy("G1MUfo-rFRHs", 29, "libSkiaSharp.dll");
        var withSomethingElse = Copy("3uKmBCUTYn4m", 90, "libSkiaSharp.dll", "notes.txt");
        var otherName = Copy("my own folder", 90, "libSkiaSharp.dll");

        NativeLibraryCopies.RemoveUnused(own, Now);

        Assert.False(Directory.Exists(old));
        Assert.True(File.Exists(Path.Combine(own, "libSkiaSharp.dll")));
        Assert.Equal(Now, Directory.GetLastWriteTimeUtc(own));
        Assert.True(File.Exists(Path.Combine(recent, "libSkiaSharp.dll")));
        Assert.True(File.Exists(Path.Combine(withSomethingElse, "libSkiaSharp.dll")));
        Assert.True(File.Exists(Path.Combine(otherName, "libSkiaSharp.dll")));
    }

    [Fact]
    public void This_builds_folder_is_the_unpacked_one_and_nothing_else()
    {
        var own = Path.Combine(_root, ".net", "Backspace", "rmRNQnujX--x");
        var app = Path.Combine(_root, "Programs", "Backspace");
        Assert.Equal(own, NativeLibraryCopies.Own(string.Join(Path.PathSeparator, app + Path.DirectorySeparatorChar, own + Path.DirectorySeparatorChar)));
        Assert.Null(NativeLibraryCopies.Own(app + Path.DirectorySeparatorChar));
        // Twelve letters elsewhere are somebody's folder.
        Assert.Null(NativeLibraryCopies.Own(Path.Combine(_root, "Programs", "Backspace", "Applications")));
        Assert.Null(NativeLibraryCopies.Own(null));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
