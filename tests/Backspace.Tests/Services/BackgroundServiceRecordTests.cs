using System;
using System.IO;
using System.Text.Json;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>The note that this computer had the background service (U434): its
/// loss is explained, and only when it was really lost.</summary>
public sealed class BackgroundServiceRecordTests : IDisposable
{
    private readonly TempWorkspace _temp = new("service-record");
    private readonly string? _computer = Environment.GetEnvironmentVariable(ComputerClaim.TestVariable);
    private string Config => _temp.ConfigRoot;

    public BackgroundServiceRecordTests()
    {
        Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "laptop|LAPTOP");
        BackgroundServiceRecord.SystemVersionForTest = "26100";
    }

    public void Dispose()
    {
        BackgroundServiceRecord.SystemVersionForTest = null;
        Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, _computer);
        _temp.Dispose();
    }

    [Fact]
    public void Never_set_up_here_is_not_a_loss()
    {
        Assert.Null(BackgroundServiceRecord.WhyLost(Config));
        Assert.False(BackgroundServiceRecord.ShouldAnnounce(Config));
    }

    [Fact]
    public void An_upgrade_that_removed_it_is_named_and_said_once()
    {
        BackgroundServiceRecord.Seen(Config);
        BackgroundServiceRecord.SystemVersionForTest = "26300";
        var why = BackgroundServiceRecord.WhyLost(Config);
        Assert.StartsWith("Upgrading " + BackgroundServiceRecord.SystemName + " removed Backspace's background service.", why);
        Assert.True(BackgroundServiceRecord.ShouldAnnounce(Config));
        Assert.False(BackgroundServiceRecord.ShouldAnnounce(Config)); // once
        Assert.Equal(why, BackgroundServiceRecord.WhyLost(Config));   // and still explained in the window

        // Set up again: the next loss is a new one.
        BackgroundServiceRecord.Seen(Config);
        BackgroundServiceRecord.SystemVersionForTest = "27000";
        Assert.True(BackgroundServiceRecord.ShouldAnnounce(Config));
    }

    [Fact]
    public void Gone_without_an_upgrade_blames_no_upgrade()
    {
        BackgroundServiceRecord.Seen(Config);
        Assert.Equal(BackgroundServiceRecord.Gone, BackgroundServiceRecord.WhyLost(Config));
    }

    [Fact]
    public void Removed_by_the_person_is_not_a_loss()
    {
        BackgroundServiceRecord.Seen(Config);
        BackgroundServiceRecord.Forget(Config);
        Assert.Null(BackgroundServiceRecord.WhyLost(Config));
        BackgroundServiceRecord.Forget(Config); // nothing left to remove
    }

    [Fact]
    public void Another_computer_with_the_same_folder_never_had_it()
    {
        BackgroundServiceRecord.Seen(Config);
        Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "desktop|DESKTOP");
        BackgroundServiceRecord.SystemVersionForTest = "26300";
        Assert.Null(BackgroundServiceRecord.WhyLost(Config));
        Assert.False(BackgroundServiceRecord.ShouldAnnounce(Config));
    }

    [Fact]
    public void An_unchanged_state_writes_nothing()
    {
        BackgroundServiceRecord.Seen(Config);
        var path = Path.Combine(Config, BackgroundServiceRecord.FileName);
        var before = File.ReadAllText(path);
        BackgroundServiceRecord.Seen(Config);
        Assert.Equal(before, File.ReadAllText(path)); // its time would have changed
        // The upgrade it came through is noted.
        BackgroundServiceRecord.SystemVersionForTest = "26300";
        BackgroundServiceRecord.Seen(Config);
        using var note = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("26300", note.RootElement.GetProperty("system").GetString());
        Assert.Equal(BackgroundServiceRecord.Gone, BackgroundServiceRecord.WhyLost(Config));
    }

    [Fact]
    public void A_damaged_note_is_ignored()
    {
        File.WriteAllText(Path.Combine(Config, BackgroundServiceRecord.FileName), "{ not json");
        Assert.Null(BackgroundServiceRecord.WhyLost(Config));
        BackgroundServiceRecord.Seen(Config);
        Assert.Equal(BackgroundServiceRecord.Gone, BackgroundServiceRecord.WhyLost(Config));
    }

    [Fact]
    public void This_system_has_a_version()
    {
        BackgroundServiceRecord.SystemVersionForTest = null;
        Assert.NotEqual("", BackgroundServiceRecord.SystemVersion());
        Assert.Equal(BackgroundServiceRecord.SystemVersion(), BackgroundServiceRecord.SystemVersion());
    }
}
