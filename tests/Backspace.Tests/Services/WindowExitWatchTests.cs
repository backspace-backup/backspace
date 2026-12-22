using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.Platform.Windows;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U433: the service says how a window that vanished ended.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowExitWatchTests
{
    private static Process Start(string command)
        => Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", command }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;

    [Fact]
    public async Task The_code_of_a_process_that_ended_abruptly_is_reported_and_a_normal_end_is_not()
    {
        var reported = new TaskCompletionSource<int>();
        using (var abrupt = Start("set /p x= & exit 5"))
        {
            WindowExitWatch.Follow((uint)abrupt.Id, code => reported.TrySetResult(code));
            abrupt.StandardInput.WriteLine();
            Assert.Equal(5, await reported.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        }

        var killed = new TaskCompletionSource<int>();
        using (var ended = Start("set /p x="))
        {
            WindowExitWatch.Follow((uint)ended.Id, code => killed.TrySetResult(code));
            ended.Kill();
            var code = await killed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("ended from outside", WindowExitWatch.Describe(code));
        }

        var normal = 0;
        using (var closed = Start("set /p x= & exit 0"))
        {
            WindowExitWatch.Follow((uint)closed.Id, _ => Interlocked.Increment(ref normal));
            closed.StandardInput.WriteLine();
            await closed.WaitForExitAsync();
            await Task.Delay(300);
        }
        Assert.Equal(0, normal);
    }

    [Theory]
    [InlineData(unchecked((int)0xC0000005), "0xC0000005", "access violation")]
    [InlineData(unchecked((int)0xCFFFFFFF), "0xCFFFFFFF", "wasn't responding")]
    [InlineData(0x40010004, "0x40010004", "shutting down")]
    [InlineData(1234, "0x000004D2", "unusual")]
    public void A_code_is_said_in_words(int code, string number, string words)
    {
        var said = WindowExitWatch.Describe(code);
        Assert.Contains(number, said);
        Assert.Contains(words, said);
    }

    [Fact]
    public void A_process_that_is_gone_is_left_alone()
    {
        using var gone = Start("exit 3");
        gone.WaitForExit();
        WindowExitWatch.Follow((uint)gone.Id, _ => Assert.Fail("Nothing to say about it."));
        WindowExitWatch.Follow(0u, _ => Assert.Fail("Nothing to say about it."));
    }
}
