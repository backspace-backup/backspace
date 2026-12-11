using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U378: settings this version can't use. Saved by a newer
/// Backspace, or by one too old to update, they are left untouched and the
/// only window says why and which version to install.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S143_SettingsFromAnotherVersion : ScenarioBase
{
    protected override string ScenarioName => "S143-settings-from-another-version";

    [AvaloniaFact] public async Task Run_S143() => await Run();

    protected override Task RunAsync(ScenarioContext ctx)
    {
        var saved = File.ReadAllText(AppPaths.ConfigFile);
        try
        {
            // Saved by a newer version.
            var newer = (JsonObject)JsonNode.Parse(saved)!;
            newer[SettingsMigrations.FormatProperty] = SettingsMigrations.Current + 1;
            File.WriteAllText(AppPaths.ConfigFile, newer.ToJsonString());
            var before = File.ReadAllBytes(AppPaths.ConfigFile);
            var store = new ConfigStore(); store.Load();
            Assert.False(store.IsLoaded);
            Assert.NotNull(store.Refusal);
            var window = App.SettingsRefusalWindow(store.Refusal!);
            window.Width = 600; window.Height = 380;
            ctx.Driver.Show(window);
            ctx.Snapshot(window, "settings from a newer version",
                "Backspace can't open these settings: saved by a newer Backspace; install that version again from the releases page; settings left untouched; only an OK button.");
            window.Close();
            Assert.Equal(before, File.ReadAllBytes(AppPaths.ConfigFile));

            // Too old to update: names the release to install first.
            using (SettingsMigrations.OverrideForTests(4, 3, new Dictionary<int, Action<JsonObject>> { [3] = _ => { } },
                lastReleaseReading: new Dictionary<int, string> { [1] = "1.9.0", [2] = "2.3.0" }))
            {
                var old = (JsonObject)JsonNode.Parse(saved)!;
                old[SettingsMigrations.FormatProperty] = 2;
                File.WriteAllText(AppPaths.ConfigFile, old.ToJsonString());
                var oldStore = new ConfigStore(); oldStore.Load();
                Assert.Contains("Install Backspace 2.3.0 first", oldStore.Refusal);
                var oldWindow = App.SettingsRefusalWindow(oldStore.Refusal!);
                oldWindow.Width = 600; oldWindow.Height = 380;
                ctx.Driver.Show(oldWindow);
                ctx.Snapshot(oldWindow, "settings too old to update",
                    "Sample formats: settings saved by a Backspace too old to update; install Backspace 2.3.0 first, then this version again; settings left untouched.");
                oldWindow.Close();
            }
        }
        finally { File.WriteAllText(AppPaths.ConfigFile, saved); }
        return Task.CompletedTask;
    }
}
