using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U424 (owner, 19 December 2026: "go ahead to fix it"): what each
/// backup's runs leave is kept in run-state.json beside the settings, so
/// config.json changes only when a setting does. It was rewritten after every
/// backup, so Dropbox synced it again and the settings copy kept with the
/// backups was uploaded again each time.</summary>
public sealed class RunStateFileTests
{
    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "settings", name));

    private static string RunStatePath => RunStateFile.PathBeside(AppPaths.ConfigFile);

    private static bool SettingsHoldRuns() => ((JsonObject)JsonNode.Parse(File.ReadAllText(AppPaths.ConfigFile))!)["backups"]!.AsArray()
        .OfType<JsonObject>().Any(b => RunStateFile.Keys.Any(b.ContainsKey));

    [Fact]
    public void Settings_saved_by_1_22_keep_their_runs_which_move_beside_them()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-runs-in-settings-1.22.json"));
        var store = new ConfigStore(); store.Load();

        Assert.True(store.IsLoaded);
        var documents = store.Current.Backups.Single(b => b.Id == "b1");
        Assert.Equal(BackupRunStatus.Warning, documents.LastRunStatus);
        Assert.Equal(new DateTime(2026, 12, 17, 22, 4, 0, DateTimeKind.Utc), documents.LastSuccessUtc);
        Assert.Equal("1,204 files, 3 could not be read", documents.LastRunSummary);
        Assert.Equal(123456789, documents.SourceLastSizeBytes[@"C:\Users\chris\Documents"]);
        Assert.True(documents.LastVerifyPass);
        Assert.Equal(BackupRunStatus.Warning, documents.LastNotifiedStatus);
        // Moved: the settings no longer hold them, the file beside them does,
        // and the settings themselves are as they were.
        Assert.False(SettingsHoldRuns());
        Assert.Contains("\"lastRunSummary\"", File.ReadAllText(RunStatePath));
        Assert.Contains("\"filtersText\": \"*.tmp", File.ReadAllText(AppPaths.ConfigFile));
        Assert.Equal(7, documents.SkipNotificationGraceDays);
        // The previous save's copy keeps them as 1.22 saved them.
        Assert.Contains("\"lastRunSummary\"", File.ReadAllText(AppPaths.ConfigFile + ".bak"));

        // Read again from disk: the same.
        var again = new ConfigStore(); again.Load();
        var reread = again.Current.Backups.Single(b => b.Id == "b1");
        Assert.Equal(BackupRunStatus.Warning, reread.LastRunStatus);
        Assert.Equal(documents.LastRunEndUtc, reread.LastRunEndUtc);
        Assert.Equal(123456789, reread.SourceLastSizeBytes[@"C:\Users\chris\Documents"]);
        Assert.Equal(BackupRunStatus.NeverRun, again.Current.Backups.Single(b => b.Id == "b2").LastRunStatus);
    }

    [Fact]
    public void A_run_changes_only_the_runs_file_and_a_setting_only_the_settings()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-runs-in-settings-1.22.json"));
        var store = new ConfigStore(); store.Load();
        var settings = File.ReadAllBytes(AppPaths.ConfigFile);
        var settingsWritten = File.GetLastWriteTimeUtc(AppPaths.ConfigFile);

        var end = new DateTime(2026, 12, 19, 22, 0, 0, DateTimeKind.Utc);
        store.Update(c =>
        {
            var b = c.Backups.Single(x => x.Id == "b1");
            b.LastRunStartUtc = end.AddMinutes(-3); b.LastRunEndUtc = end; b.LastSuccessUtc = end;
            b.LastRunStatus = BackupRunStatus.Success; b.LastRunSummary = "1,210 files";
            b.SourceLastSizeBytes[@"C:\Users\chris\Documents"] = 123999999;
        });
        Assert.Equal(settings, File.ReadAllBytes(AppPaths.ConfigFile));
        Assert.Equal(settingsWritten, File.GetLastWriteTimeUtc(AppPaths.ConfigFile));
        Assert.Contains("1,210 files", File.ReadAllText(RunStatePath));

        // A setting: the settings change, the runs are kept.
        store.Update(c => c.Backups.Single(x => x.Id == "b1").KeepPolicy = "0:30");
        Assert.NotEqual(settings, File.ReadAllBytes(AppPaths.ConfigFile));
        Assert.Contains("\"keepPolicy\": \"0:30\"", File.ReadAllText(AppPaths.ConfigFile));
        Assert.False(SettingsHoldRuns());
        var reread = new ConfigStore(); reread.Load();
        Assert.Equal(end, reread.Current.Backups.Single(b => b.Id == "b1").LastSuccessUtc);
        Assert.Equal("1,210 files", reread.Current.Backups.Single(b => b.Id == "b1").LastRunSummary);
    }

    [Fact]
    public async Task A_run_saved_by_another_process_is_seen_by_the_window()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-runs-in-settings-1.22.json"));
        var window = new ConfigStore(); window.Load();
        var service = new ConfigStore(); service.Load();
        Assert.False(await window.ReloadIfChangedAsync());

        service.Update(c => c.Backups.Single(x => x.Id == "b2").LastRunStatus = BackupRunStatus.Failed);
        Assert.True(await window.ReloadIfChangedAsync());
        Assert.Equal(BackupRunStatus.Failed, window.Current.Backups.Single(b => b.Id == "b2").LastRunStatus);
        Assert.False(await window.ReloadIfChangedAsync());
    }

    [Fact]
    public void An_older_version_running_after_this_one_is_read_as_the_newest()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-runs-in-settings-1.22.json"));
        var store = new ConfigStore(); store.Load();
        // 1.22 again, which saves a newer run in the settings; the runs file
        // still holds the one before.
        var older = (JsonObject)JsonNode.Parse(Fixture("format-1-runs-in-settings-1.22.json"))!;
        var b1 = older["backups"]![0]!.AsObject();
        b1["lastRunEndUtc"] = "2026-12-20T09:00:00Z";
        b1["lastRunStatus"] = "Failed";
        File.WriteAllText(AppPaths.ConfigFile, older.ToJsonString());

        var later = new ConfigStore(); later.Load();
        Assert.Equal(BackupRunStatus.Failed, later.Current.Backups.Single(b => b.Id == "b1").LastRunStatus);
        Assert.Equal(new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc), later.Current.Backups.Single(b => b.Id == "b1").LastRunEndUtc);
        Assert.False(SettingsHoldRuns());
        Assert.Contains("\"Failed\"", File.ReadAllText(RunStatePath));
    }

    [Fact]
    public void A_damaged_runs_file_loses_only_the_runs()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-runs-in-settings-1.22.json"));
        new ConfigStore().Load();
        File.WriteAllText(RunStatePath, "{ not json");
        var store = new ConfigStore(); store.Load();
        Assert.True(store.IsLoaded);
        Assert.Equal("Documents", store.Current.Backups.Single(b => b.Id == "b1").Name);
        Assert.Equal(BackupRunStatus.NeverRun, store.Current.Backups.Single(b => b.Id == "b1").LastRunStatus);
        // The next save writes it whole again.
        store.Update(c => c.Backups.Single(x => x.Id == "b1").LastRunStatus = BackupRunStatus.Success);
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(RunStatePath)));
    }
}
