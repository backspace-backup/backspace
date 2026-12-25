using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Tests.Scenarios.E2E;
using Xunit;
namespace Backspace.Tests.Scenarios;

/// <summary>Temporary (24 December 2026), removed again right after: what still
/// runs on GitHub's Mac when E67 fails while its backup waits for AC power.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class ZzProbe(ITestOutputHelper output)
{
    [AvaloniaFact]
    public async Task Probe()
    {
        var said = new List<string>();
        E67_ManualRunConditions.ProbeFailure = true;
        try { await new E67_ManualRunConditions(output).Run_E67(); said.Add("no failure"); }
        catch (Exception ex) { said.Add(ex.GetType().Name + ": " + ex.Message.Split('\n')[0]); }
        finally { E67_ManualRunConditions.ProbeFailure = false; }
        said.Add("after E67: " + UiDriver.RunningWork());
        try { await new E05_EasyModeWizard(output).Run_E05(); said.Add("E05 passed"); }
        catch (Exception ex) { said.Add("E05: " + ex.Message); }
        for (var i = 0; i < 3; i++)
        {
            for (var k = 0; k < 200; k++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); await Task.Delay(50, TestContext.Current.CancellationToken); }
            said.Add($"{i}: busy={await Backspace.Views.MainWindow.HasAnyRunningOperationAsync()} {UiDriver.RunningWork()}");
        }
        Assert.Fail(string.Join("\n#### ", said));
    }
}
