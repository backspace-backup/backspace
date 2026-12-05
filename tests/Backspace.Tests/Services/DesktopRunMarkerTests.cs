using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Backspace.Tests.Services;

/// <summary>U312 (5 December 2026): a backup started from the window and cut
/// short by a restart is resumed, and a run you started isn't stopped by a
/// brief switch to battery.</summary>
public sealed class DesktopRunMarkerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "backspace-runs-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string MarkerFile(string id) => Path.Combine(DesktopRunMarker.Directory(_root), id + ".json");

    [Fact]
    public void A_run_that_ends_leaves_nothing_to_resume()
    {
        using (DesktopRunMarker.Begin(_root, "docs"))
        {
            Assert.True(File.Exists(MarkerFile("docs")));
            // Still running in this process: not abandoned.
            Assert.Empty(DesktopRunMarker.Abandoned(_root));
        }
        Assert.False(File.Exists(MarkerFile("docs")));
        Assert.Empty(DesktopRunMarker.Abandoned(_root));
    }

    [Fact]
    public void A_run_cut_short_by_quit_keeps_its_mark()
    {
        DesktopRunMarker.Begin(_root, "docs", keep: () => true).Dispose();
        Assert.True(File.Exists(MarkerFile("docs")));
        // This process still runs, so it isn't resumed while it does.
        Assert.Empty(DesktopRunMarker.Abandoned(_root));
    }

    [Fact]
    public void A_mark_left_by_a_process_that_is_gone_is_abandoned_until_claimed()
    {
        Directory.CreateDirectory(DesktopRunMarker.Directory(_root));
        using var self = Process.GetCurrentProcess();
        var now = DateTime.UtcNow;
        // Its number now belongs to another process (started at another time).
        File.WriteAllText(MarkerFile("reused"), JsonSerializer.Serialize(new { ProcessId = self.Id, ProcessStartedUtc = self.StartTime.ToUniversalTime().AddHours(-3), StartedUtc = now }));
        // No such process any more.
        File.WriteAllText(MarkerFile("gone"), JsonSerializer.Serialize(new { ProcessId = int.MaxValue - 1, ProcessStartedUtc = now, StartedUtc = now }));
        // Written half-way when the power went.
        File.WriteAllText(MarkerFile("torn"), "{\"ProcessId\":");
        // This very process: still running.
        File.WriteAllText(MarkerFile("alive"), JsonSerializer.Serialize(new { ProcessId = self.Id, ProcessStartedUtc = self.StartTime.ToUniversalTime(), StartedUtc = now }));

        var abandoned = DesktopRunMarker.Abandoned(_root);
        Assert.Equal(new[] { "gone", "reused", "torn" }, abandoned.OrderBy(x => x));
        foreach (var id in abandoned) DesktopRunMarker.Claim(_root, id);
        Assert.Empty(DesktopRunMarker.Abandoned(_root));
        Assert.True(File.Exists(MarkerFile("alive")));
    }

    /// <summary>U316: the background service marks a run of a backup without a
    /// schedule that it couldn't finish; the window resumes it. Quit, a clean
    /// stop, clears the note that a resume is under way, so it resumes again.</summary>
    [Fact]
    public void A_run_the_service_could_not_finish_is_abandoned_and_quit_clears_the_resume_note()
    {
        DesktopRunMarker.Abandon(_root, "off");
        Assert.Equal(new[] { "off" }, DesktopRunMarker.Abandoned(_root));
        DesktopRunMarker.Claim(_root, "off");

        DesktopRunMarker.MarkResuming(_root, "off");
        Assert.True(DesktopRunMarker.WasResuming(_root, "off"));
        DesktopRunMarker.Begin(_root, "off", keep: () => true).Dispose(); // Quit
        Assert.False(DesktopRunMarker.WasResuming(_root, "off"));
        Assert.True(File.Exists(MarkerFile("off")));

        DesktopRunMarker.MarkResuming(_root, "off");
        DesktopRunMarker.Finished(_root, "off");
        Assert.False(DesktopRunMarker.WasResuming(_root, "off"));
    }

    [Fact]
    public async Task A_brief_switch_to_battery_does_not_stop_a_run_you_started()
    {
        var battery = true;
        var carriedOn = new TaskCompletionSource();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var watch = ManualRunConditions.UntilOnBatteryAsync(() => carriedOn.TrySetResult(), stop.Token, () => battery, TimeSpan.FromSeconds(2));
        await Task.Delay(200);
        battery = false; // plugged in again within the grace
        await carriedOn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(watch.IsCompleted, "The run was stopped by a brief switch to battery.");
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);

        // On battery for all of the grace: the watch ends, so the run stops.
        battery = true;
        var clock = Stopwatch.StartNew();
        await ManualRunConditions.UntilOnBatteryAsync(() => Assert.Fail("Power never came back."), CancellationToken.None, () => battery, TimeSpan.FromMilliseconds(400))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(380), $"Stopped after {clock.Elapsed}, before the grace was over.");
    }
}
