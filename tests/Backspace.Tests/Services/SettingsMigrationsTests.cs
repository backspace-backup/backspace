using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>Settings saved by other versions (U378): older ones are copied,
/// then brought up to date step by step; newer ones, and ones too old to
/// update, are refused and left byte for byte as they were.</summary>
public sealed class SettingsMigrationsTests
{
    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "settings", name));

    private static int FormatOnDisk()
        => SettingsMigrations.FormatOf((JsonObject)JsonNode.Parse(File.ReadAllText(AppPaths.ConfigFile))!);

    [Fact]
    public void Settings_saved_by_an_early_release_load_and_are_converted_once()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-early.json"));
        var store = new ConfigStore(); store.Load();

        Assert.True(store.IsLoaded);
        Assert.Null(store.Refusal);
        var backup = Assert.Single(store.Current.Backups);
        Assert.Equal("Documents", backup.Name);
        Assert.Equal("d1", Assert.Single(backup.Targets).DestinationId);
        Assert.Contains("\n*.tmp\n", backup.FiltersText);                // Duplicacy rule became a restic one
        Assert.Contains("# was: e:", backup.FiltersText);              // the old line kept as a note only
        Assert.False(store.Current.Notifications.OnSuccess.Toast);     // toasts were off
        Assert.True(store.Current.Notifications.OnFailure.Toast);      // failures broke through
        Assert.True(store.Current.Notifications.OnFailure.Email);      // mail on failure kept
        Assert.Null(store.Current.Notifications.ToastsEnabled);
        Assert.Equal(1, FormatOnDisk());
        // Same format: no copy is made.
        Assert.False(File.Exists(SettingsMigrations.CopyPath(AppPaths.ConfigFile, 1)));
    }

    [Fact]
    public void Settings_from_a_newer_version_are_refused_and_left_untouched()
    {
        using var workspace = new TempWorkspace();
        var newer = Fixture("format-1-early.json").Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2");
        File.WriteAllText(AppPaths.ConfigFile, newer);
        var before = File.ReadAllBytes(AppPaths.ConfigFile);

        var store = new ConfigStore(); store.Load();

        Assert.False(store.IsLoaded);
        Assert.Contains("newer Backspace", store.Refusal);
        Assert.Contains("left untouched", store.Refusal);
        Assert.Throws<InvalidOperationException>(() => store.Update(c => c.Logging.RetentionDays = 7));
        Assert.Equal(before, File.ReadAllBytes(AppPaths.ConfigFile));
        Assert.Empty(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.format-*"));
        Assert.Empty(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.broken.*"));
    }

    [Fact]
    public void A_newer_format_names_the_release_that_writes_it()
    {
        using var tables = SettingsMigrations.OverrideForTests(2, 1, new Dictionary<int, Action<JsonObject>> { [1] = _ => { } },
            firstReleaseWriting: new Dictionary<int, string> { [3] = "2.4.0" });
        Assert.Contains("Backspace 2.4.0 or later", SettingsMigrations.Refusal(3));
        Assert.Null(SettingsMigrations.Refusal(2));
        Assert.Null(SettingsMigrations.Refusal(1));
    }

    [Fact]
    public void Settings_too_old_to_update_name_the_release_to_install_first()
    {
        using var workspace = new TempWorkspace();
        using var tables = SettingsMigrations.OverrideForTests(5, 3,
            new Dictionary<int, Action<JsonObject>> { [3] = _ => { }, [4] = _ => { } },
            lastReleaseReading: new Dictionary<int, string> { [1] = "1.9.0", [2] = "2.3.0" });
        var old = Fixture("format-1-early.json").Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2");
        File.WriteAllText(AppPaths.ConfigFile, old);
        var before = File.ReadAllBytes(AppPaths.ConfigFile);

        var store = new ConfigStore(); store.Load();

        Assert.False(store.IsLoaded);
        Assert.Contains("Install Backspace 2.3.0 first", store.Refusal);
        Assert.Contains(SettingsMigrations.ReleasesUrl, store.Refusal);
        Assert.Equal(before, File.ReadAllBytes(AppPaths.ConfigFile));
        // Format 1 is sent to its own bridge, which then leads on to 2.3.0's.
        Assert.Contains("Install Backspace 1.9.0 first", SettingsMigrations.Refusal(1));
        Assert.Null(SettingsMigrations.Refusal(3));
    }

    [Fact]
    public void Older_settings_are_copied_then_brought_up_to_date_step_by_step()
    {
        using var workspace = new TempWorkspace();
        var ran = new List<int>();
        using var tables = SettingsMigrations.OverrideForTests(3, 1, new Dictionary<int, Action<JsonObject>>
        {
            // 1 → 2: a setting renamed; 2 → 3: a value changed meaning.
            [1] = root => { ran.Add(1); var b = root["backups"]![0]!.AsObject(); b["name"] = b["oldName"]!.GetValue<string>(); b.Remove("oldName"); },
            [2] = root => { ran.Add(2); root["backups"]![0]!["threads"] = 4; },
        });
        var original = Fixture("format-1-early.json").Replace("\"name\": \"Documents\"", "\"oldName\": \"Papers\"");
        File.WriteAllText(AppPaths.ConfigFile, original);
        var before = File.ReadAllBytes(AppPaths.ConfigFile);

        var store = new ConfigStore(); store.Load();

        Assert.True(store.IsLoaded);
        Assert.Equal(new[] { 1, 2 }, ran);
        var backup = Assert.Single(store.Current.Backups);
        Assert.Equal("Papers", backup.Name);
        Assert.Equal(4, backup.Threads);
        Assert.Equal(3, FormatOnDisk());
        Assert.Equal(before, File.ReadAllBytes(SettingsMigrations.CopyPath(AppPaths.ConfigFile, 1)));

        // Loading again runs no step and keeps the first copy.
        ran.Clear();
        var again = new ConfigStore(); again.Load();
        Assert.Empty(ran);
        Assert.Equal("Papers", Assert.Single(again.Current.Backups).Name);
        Assert.Equal(before, File.ReadAllBytes(SettingsMigrations.CopyPath(AppPaths.ConfigFile, 1)));

        // A save keeps the new format.
        again.Update(c => c.Logging.RetentionDays = 9);
        Assert.Equal(3, FormatOnDisk());
    }

    [Fact]
    public void A_save_never_writes_back_over_settings_a_newer_version_saved_meanwhile()
    {
        using var workspace = new TempWorkspace();
        var store = new ConfigStore(); store.Load();
        store.Update(c => c.Logging.RetentionDays = 11);
        var newer = File.ReadAllText(AppPaths.ConfigFile).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2");
        File.WriteAllText(AppPaths.ConfigFile, newer);

        Assert.Throws<InvalidOperationException>(() => store.Update(c => c.Logging.RetentionDays = 12));
        Assert.Equal(newer, File.ReadAllText(AppPaths.ConfigFile));
    }
}
