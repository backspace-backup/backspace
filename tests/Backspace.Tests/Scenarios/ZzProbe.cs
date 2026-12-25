using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Tests.Scenarios.E2E;
using Xunit;
namespace Backspace.Tests.Scenarios;

/// <summary>Temporary (24 December 2026), removed again right after: whether a
/// backup whose folders disappear under it ever gets stuck on GitHub's Mac.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class ZzProbe(ITestOutputHelper output)
{
    [AvaloniaFact]
    public async Task Probe()
    {
        var said = new List<string>();
        for (var round = 1; round <= 24; round++)
        {
            E67_ManualRunConditions.ProbeFailure = true;
            var what = "no failure";
            try { await new E67_ManualRunConditions(output).Run_E67(); }
            catch (Exception ex) { what = ex.GetType().Name + ": " + ex.Message.Split('\n')[0]; }
            finally { E67_ManualRunConditions.ProbeFailure = false; }
            var clock = Stopwatch.StartNew();
            // The backup may start only now.
            var left = "nothing";
            while (clock.Elapsed.TotalSeconds < 3)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                if (left == "nothing" && await Backspace.Views.MainWindow.HasAnyRunningOperationAsync()) left = UiDriver.RunningWork();
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            while (await Backspace.Views.MainWindow.HasAnyRunningOperationAsync() && clock.Elapsed.TotalSeconds < 75)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            var stuck = await Backspace.Views.MainWindow.HasAnyRunningOperationAsync();
            said.Add($"round {round}: {what}; left running: {left.Split("; the app's log")[0]}; ended after {clock.Elapsed.TotalSeconds:0.0}s, stuck: {stuck}");
            if (!stuck) continue;
            said.Add(UiDriver.RunningWork());
            if (!OperatingSystem.IsWindows())
            {
                using var ps = Process.Start(new ProcessStartInfo("ps", "-axo pid,ppid,stat,etime,command") { RedirectStandardOutput = true })!;
                said.Add(string.Join("\n", (await ps.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken)).Split('\n').Where(l => l.Contains("restic") || l.Contains("rclone") || l.Contains("hdiutil") || l.Contains("diskutil"))));
            }
            break;
        }
        Assert.Fail(string.Join("\n#### ", said));
    }
}
