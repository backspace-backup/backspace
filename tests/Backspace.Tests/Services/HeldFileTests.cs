using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U438: on every system a file another program holds is waited for,
/// and any other error is an error. On macOS and Linux a full disk or a folder
/// that was gone was waited for without end, with every other reader behind it
/// (GitHub's Linux machine hung for 15 minutes, 22 December 2026).</summary>
public sealed class HeldFileTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    [Fact]
    public void Only_a_held_file_counts_as_held()
    {
        static Exception Error(int code) => new IOException("Synthetic", OperatingSystem.IsWindows() ? unchecked((int)0x80070000) | code : code);
        int[] held = OperatingSystem.IsWindows() ? [32, 33] : OperatingSystem.IsMacOS() ? [35] : [11];
        // The disk is full, the disk is read-only, nothing there; and the other
        // Unix system's number for a held file, a deadlock here.
        int[] not = OperatingSystem.IsWindows() ? [112, 19, 3] : OperatingSystem.IsMacOS() ? [28, 30, 2, 11] : [28, 30, 2, 35];
        foreach (var code in held) Assert.True(FileAccessRetry.IsLock(Error(code)), code.ToString());
        foreach (var code in not) Assert.False(FileAccessRetry.IsLock(Error(code)), code.ToString());
        Assert.False(FileAccessRetry.IsLock(new DirectoryNotFoundException()));
    }

    [Fact]
    public async Task A_lock_that_cannot_be_made_is_an_error_not_a_wait()
    {
        using var workspace = new TempWorkspace();
        // One character too many once ".lock" is added, on every system.
        var state = Path.Combine(workspace.Root, new string('a', 254));
        var taking = Task.Run(() => StateFileLock.Acquire(state), TestContext.Current.CancellationToken);
        Assert.Same(taking, await Task.WhenAny(taking, Task.Delay(Soon, TestContext.Current.CancellationToken)));
        await Assert.ThrowsAnyAsync<IOException>(() => taking);
    }

    [Fact]
    public async Task A_lock_another_thread_holds_is_waited_for()
    {
        using var workspace = new TempWorkspace();
        var state = Path.Combine(workspace.Root, "state.json");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => { using (StateFileLock.Acquire(state)) { held.Set(); release.Wait(Soon); } }, TestContext.Current.CancellationToken);
        Assert.True(held.Wait(Soon, TestContext.Current.CancellationToken));
        var taking = Task.Run(() => StateFileLock.Acquire(state).Dispose(), TestContext.Current.CancellationToken);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.False(taking.IsCompleted);
        release.Set();
        await taking.WaitAsync(Soon, TestContext.Current.CancellationToken);
        await holder;
    }

    [Fact]
    public async Task A_file_another_program_writes_is_waited_for_on_every_system()
    {
        using var workspace = new TempWorkspace();
        var path = Path.Combine(workspace.Root, "progress.json");
        File.WriteAllText(path, "before");
        Task<string> reading;
        using (var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            reading = Task.Run(() => FileAccessRetry.Get(() => File.ReadAllText(path), path), TestContext.Current.CancellationToken);
            await Task.Delay(400, TestContext.Current.CancellationToken);
            Assert.False(reading.IsCompleted);
            writer.Write("after"u8);
        }
        Assert.Equal("after", await reading.WaitAsync(Soon, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void An_error_taking_a_named_lock_reaches_the_caller()
    {
        // No system accepts this name. Thrown on the holder's own thread, the
        // error would end the test run, and the app.
        Assert.ThrowsAny<Exception>(() => RuntimeGate.TryHold(@"Global\Backspace\" + new string('x', 400)));
        // The next one works.
        using var gate = RuntimeGate.TryHold(@"Global\Backspace-test-" + Guid.NewGuid().ToString("N"));
        Assert.NotNull(gate);
    }
}
