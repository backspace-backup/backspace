using System;
using System.IO;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U463: what Windows makes of a name with a colon.</summary>
public sealed class HiddenStreamsTests
{
    [Fact]
    public void A_files_hidden_streams_are_found_and_removed_and_its_contents_stay()
    {
#if WINDOWS
        using var ws = new TempWorkspace();
        var plain = Path.Combine(ws.Root, "plain.txt");
        var file = Path.Combine(ws.Root, "Meeting 10");
        File.WriteAllText(plain, "plain");
        File.WriteAllText(file, "a real file");
        File.WriteAllText(file + ":30.txt", "minutes");
        File.WriteAllText(file + ":45.txt", "");
        Assert.Empty(Backspace.Services.Platform.Windows.HiddenStreams.Of(plain));
        Assert.Empty(Backspace.Services.Platform.Windows.HiddenStreams.Of(ws.Root));
        Assert.Empty(Backspace.Services.Platform.Windows.HiddenStreams.Of(Path.Combine(ws.Root, "missing")));
        Assert.Equal(["30.txt", "45.txt"], Backspace.Services.Platform.Windows.HiddenStreams.Of(file));
        Backspace.Services.Platform.Windows.HiddenStreams.Delete(file, "30.txt");
        Assert.Equal(["45.txt"], Backspace.Services.Platform.Windows.HiddenStreams.Of(file));
        Assert.Equal("a real file", File.ReadAllText(file));
#else
        Assert.Skip("Windows only.");
#endif
    }
}
