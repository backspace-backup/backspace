using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>One window per configuration: a second Backspace hands its
/// arguments to the first and ends.</summary>
public sealed class SingleInstanceTests
{
    [Fact]
    public void The_running_copy_is_found_and_receives_what_the_second_was_started_with()
    {
        using var ws = new TempWorkspace("single-instance");
        Assert.False(SingleInstanceCoordinator.IsRunning(ws.ConfigRoot));
        using (var first = new SingleInstanceCoordinator())
        {
            var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            first.SecondInstanceForwarded += args => received.TrySetResult(args);
            Assert.True(first.TryAcquireMutex());
            first.StartServer();
            Assert.True(SingleInstanceCoordinator.IsRunning(ws.ConfigRoot));
            Assert.True(SingleInstanceCoordinator.Forward(ws.ConfigRoot, ["--restore-prompt", "a file"]));
            Assert.Equal(["--restore-prompt", "a file"], received.Task.WaitAsync(TimeSpan.FromSeconds(20) * TestTime.Slowness, TestContext.Current.CancellationToken).GetAwaiter().GetResult());
            // Another folder's copy is another Backspace.
            Assert.False(SingleInstanceCoordinator.IsRunning(Path.Combine(ws.Root, "elsewhere")));
        }
        Assert.False(SingleInstanceCoordinator.IsRunning(ws.ConfigRoot));
    }

    /// <summary>macOS and Linux (U438): the start at sign-in, a terminal and a
    /// file manager's menu each run in a session of their own. A real second
    /// Backspace started from another session hands over and ends; before, it
    /// opened a second window on the same settings.</summary>
    [Fact]
    public async Task A_second_copy_started_from_another_session_hands_over()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("On Windows a session is a whole sign-in; the other test covers it.");
        using var ws = new TempWorkspace("single-session");
        using var first = new SingleInstanceCoordinator();
        var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.SecondInstanceForwarded += args => received.TrySetResult(args);
        Assert.True(first.TryAcquireMutex());
        first.StartServer();

        var start = new ProcessStartInfo("perl") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-e", "use POSIX; POSIX::setsid() != -1 or die 'setsid'; exec @ARGV or die 'exec'", "dotnet",
            typeof(SingleInstanceCoordinator).Assembly.Location, "--restore-prompt", ws.Root })
            start.ArgumentList.Add(arg);
        start.Environment["BACKSPACE_CONFIG_ROOT"] = ws.ConfigRoot;
        using var second = Process.Start(start)!;
        var output = second.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = second.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try { await second.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60) * TestTime.Slowness, TestContext.Current.CancellationToken); }
        catch (TimeoutException) { second.Kill(entireProcessTree: true); Assert.Fail("The second Backspace kept running: " + await output + await error); }
        Assert.True(second.ExitCode == 0, await output + await error);
        Assert.Equal(["--restore-prompt", ws.Root], await received.Task.WaitAsync(TimeSpan.FromSeconds(20) * TestTime.Slowness, TestContext.Current.CancellationToken));
    }
}
