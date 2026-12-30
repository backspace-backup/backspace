using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U435 (owner, 20 December 2026): "when no backup or check is running, it
/// should use almost no RAM. And if window is not showing up, it should also
/// free up all related RAM." Closing the window to the tray let go of the
/// native window but kept everything the window had shown (its pages, lists
/// and logs) for the life of the process. Now that goes too once nothing runs
/// in the window, and the memory no longer used goes back to the system.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S154_ClosedWindowGivesMemoryBack : ScenarioBase
{
    protected override string ScenarioName => "S154-closed-window-gives-memory-back";
    [AvaloniaFact] public async Task Run_S154() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var previousQuit = App.QuitRequested; App.QuitRequested = false;
        ServiceLocator.Config.Update(c => { c.Preferences.MinimizeToTrayOnClose = true; c.Preferences.ShowTrayIcon = true; });
        var busy = true;
        using var host = new TrayWindowHost(_ => { }, busy: () => busy);
        try
        {
            // Not through the driver, which keeps every window it shows.
            var (held, window) = OpenAndClose(host);
            Assert.Null(host.Window);
            Assert.True(host.HoldsState);

            // A restore, backup, check or mount the window runs keeps it: dropping it would stop them.
            Assert.False(host.ReleaseWhenIdle());
            Assert.True(host.HoldsState);
            Assert.True(Alive(held));

            // Nothing runs: it goes, and nothing else keeps it alive.
            busy = false;
            Assert.True(host.ReleaseWhenIdle());
            Assert.False(host.HoldsState);
            Assert.False(host.ReleaseWhenIdle());
            await ctx.Driver.PumpAsync(50);
            for (var attempt = 0; attempt < 10 && (Alive(held) || Alive(window)); attempt++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers();
                await ctx.Driver.PumpAsync(20);
            }
            Assert.False(Alive(held), "The closed window's state is still referenced after it was released.");
            Assert.False(Alive(window), "The closed window is still referenced.");

            // Opening again starts afresh, on Backups.
            host.Show();
            var second = host.Window!;
            await ctx.Driver.PumpAsync(150);
            var model = Assert.IsType<MainWindowViewModel>(second.DataContext);
            Assert.Equal(NavItem.Backups, model.SelectedNav);
            ctx.Snapshot(second, "reopened after its state was released",
                "The window closed to the tray gave up everything it had shown; opened again, it starts on Backups as after a start at sign-in.");
            // An open window is never released.
            Assert.False(host.ReleaseWhenIdle());

            // The memory itself goes back to the system.
            // Up to three times: in the whole suite, work left by other tests can
            // take memory at the same moment (GitHub's Windows machine, 26 December 2026).
            var (unusedBefore, unusedAfter, before, after) = Relieve();
            for (var again = 0; again < 2 && unusedBefore - unusedAfter < 128L * 1024 * 1024; again++)
            {
                await ctx.Driver.PumpAsync(500);
                (unusedBefore, unusedAfter, before, after) = Relieve();
            }
            ctx.Report.RecordNote("Memory given back",
                $"The .NET heap kept {unusedBefore / (1024 * 1024)} MB it no longer used after 256 MB of finished work, and {unusedAfter / (1024 * 1024)} MB once given back; " +
                $"process memory in RAM {before / (1024 * 1024)} MB before, {after / (1024 * 1024)} MB after.");
            Assert.True(unusedBefore - unusedAfter >= 128L * 1024 * 1024,
                $"Unused {unusedBefore / (1024 * 1024)} MB before and {unusedAfter / (1024 * 1024)} MB after; committed now {GC.GetGCMemoryInfo().TotalCommittedBytes / (1024 * 1024)} MB.");
            if (OperatingSystem.IsWindows()) Assert.True(after < before, $"In RAM {before} before, {after} after.");
        }
        finally
        {
            App.QuitRequested = true; host.Window?.Close();
            App.QuitRequested = previousQuit;
        }
    }

    /// <summary>Opens the window, visits the pages that hold the most, closes
    /// it to the tray, and returns weak references to it and its state (no
    /// strong one stays on the caller's stack).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<MainWindowViewModel>, WeakReference<MainWindow>) OpenAndClose(TrayWindowHost host)
    {
        host.Show();
        var window = host.Window!;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var model = (MainWindowViewModel)window.DataContext!;
        foreach (var page in new[] { NavItem.Logs, NavItem.Restore, NavItem.Settings, NavItem.Backups })
        {
            model.SelectedNav = page;
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        window.Close();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(window.WasClosedToTray);
        return (new WeakReference<MainWindowViewModel>(model), new WeakReference<MainWindow>(window));
    }

    /// <summary>256 MB of work, touched, then finished: what a backup's lists
    /// and logs leave behind. Measured is the memory the heap keeps and doesn't
    /// use, as each full collection itself left it: in the whole suite, other
    /// tests' work goes on meanwhile, and a small collection of theirs right
    /// after gave its own figures (GitHub, 30 December 2026).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long, long, long, long) Relieve()
    {
        var blocks = new List<byte[]>();
        for (var i = 0; i < 256; i++) { var block = new byte[1024 * 1024]; Array.Fill(block, (byte)(i + 1)); blocks.Add(block); }
        var before = MemoryRelief.InUse();
        blocks.Clear();
        GC.Collect();
        var unusedBefore = Unused();
        var (_, after) = MemoryRelief.Release("test");
        return (unusedBefore, Unused(), before, after);
        static long Unused() { var heap = GC.GetGCMemoryInfo(GCKind.FullBlocking); return heap.TotalCommittedBytes - (heap.HeapSizeBytes - heap.FragmentedBytes); }
    }

    /// <summary>Asked in a frame of its own: the target read into a hidden
    /// local of the test's own frame would keep it alive until the test ends.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Alive<T>(WeakReference<T> reference) where T : class => reference.TryGetTarget(out _);
}
