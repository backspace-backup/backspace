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

    private static int? FormatOnDisk()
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

        Assert.Throws<SettingsMigrations.RefusedException>(() => store.Update(c => c.Logging.RetentionDays = 12));
        Assert.Equal(newer, File.ReadAllText(AppPaths.ConfigFile));
    }

    // ---- Found by the adversarial review of the migration code (U378 audit) ----

    private static string WithFormat(string json, string value)
        => json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": " + value);

    [Theory]
    [InlineData("2.5")]
    [InlineData("\"2\"")]
    [InlineData("99999999999")]
    [InlineData("null")]
    public void A_format_that_is_not_a_whole_number_is_refused_and_left_untouched(string value)
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, WithFormat(Fixture("format-1-early.json"), value));
        var before = File.ReadAllBytes(AppPaths.ConfigFile);

        var store = new ConfigStore(); store.Load();

        Assert.False(store.IsLoaded);
        Assert.Contains("doesn't understand", store.Refusal);
        Assert.Equal(before, File.ReadAllBytes(AppPaths.ConfigFile));
        // Never taken for damage: no broken copy, no fresh settings.
        Assert.Empty(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.broken.*"));
    }

    [Fact]
    public void A_setting_value_this_version_does_not_know_is_refused_not_replaced_by_the_previous_save()
    {
        using var workspace = new TempWorkspace();
        var store = new ConfigStore(); store.Load();
        store.Update(c => c.Logging.RetentionDays = 11);      // leaves a .bak to fall back on
        store.Update(c => c.Logging.RetentionDays = 12);
        // A newer version's kind of destination, same format number.
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-early.json").Replace("\"ExternalDrive\"", "\"QuantumVault\""));
        var before = File.ReadAllBytes(AppPaths.ConfigFile);
        var bak = File.ReadAllBytes(AppPaths.ConfigFile + ".bak");

        var again = new ConfigStore(); again.Load();

        Assert.False(again.IsLoaded);
        Assert.Contains("newer Backspace", again.Refusal);
        Assert.Equal(before, File.ReadAllBytes(AppPaths.ConfigFile));
        Assert.Equal(bak, File.ReadAllBytes(AppPaths.ConfigFile + ".bak"));
        Assert.Empty(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.broken.*"));
    }

    [Fact]
    public void Settings_this_version_does_not_know_are_kept_through_a_save()
    {
        using var workspace = new TempWorkspace();
        var json = Fixture("format-1-early.json")
            .Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"futureSetting\": { \"level\": 3 },")
            .Replace("\"id\": \"b1\",", "\"id\": \"b1\", \"futureOption\": true,")
            .Replace("\"id\": \"d1\",", "\"id\": \"d1\", \"futureField\": \"kept\",");
        File.WriteAllText(AppPaths.ConfigFile, json);

        var store = new ConfigStore(); store.Load();
        store.Update(c => c.Logging.RetentionDays = 9);

        var saved = (JsonObject)JsonNode.Parse(File.ReadAllText(AppPaths.ConfigFile))!;
        Assert.Equal(3, saved["futureSetting"]!["level"]!.GetValue<int>());
        Assert.True(saved["backups"]![0]!["futureOption"]!.GetValue<bool>());
        Assert.Equal("kept", saved["destinations"]![0]!["futureField"]!.GetValue<string>());
        Assert.Null(saved["unknownSettings"]);                // stored as written, not under a wrapper
    }

    [Fact]
    public void Settings_saved_with_a_byte_order_mark_load_and_reload()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllBytes(AppPaths.ConfigFile, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(Fixture("format-1-early.json"))).ToArray());
        var store = new ConfigStore(); store.Load();
        Assert.True(store.IsLoaded);

        // Edited again in a text editor that writes the mark.
        var edited = File.ReadAllText(AppPaths.ConfigFile).Replace("\"Documents\"", "\"Papers\"");
        File.WriteAllBytes(AppPaths.ConfigFile, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes(edited)).ToArray());
        Assert.True(store.ReloadIfChangedAsync().GetAwaiter().GetResult());
        Assert.Equal("Papers", Assert.Single(store.Current.Backups).Name);
        Assert.Null(store.Refusal);
    }

    [Fact]
    public void Settings_a_newer_version_saves_while_this_one_runs_are_left_alone_until_they_are_usable_again()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-early.json"));
        var store = new ConfigStore(); store.Load();
        var newer = WithFormat(File.ReadAllText(AppPaths.ConfigFile), "2").Replace("\"Documents\"", "\"Newer\"");
        File.WriteAllText(AppPaths.ConfigFile, newer);

        Assert.False(store.ReloadIfChangedAsync().GetAwaiter().GetResult());
        Assert.Contains("newer Backspace", store.Refusal);
        Assert.Equal("Documents", Assert.Single(store.Current.Backups).Name);     // last settings it could use
        Assert.Throws<SettingsMigrations.RefusedException>(() => store.Update(c => c.Logging.RetentionDays = 5));
        Assert.Equal(newer, File.ReadAllText(AppPaths.ConfigFile));

        // Saved again in this format (that version was closed and an older one opened).
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-early.json").Replace("\"Documents\"", "\"Back\""));
        Assert.True(store.ReloadIfChangedAsync().GetAwaiter().GetResult());
        Assert.Null(store.Refusal);
        Assert.Equal("Back", Assert.Single(store.Current.Backups).Name);
    }

    [Fact]
    public void Damaged_settings_whose_previous_save_is_from_a_newer_version_are_not_replaced()
    {
        using var workspace = new TempWorkspace();
        File.WriteAllText(AppPaths.ConfigFile, "{ \"schemaVersion\": 1, \"backups\": [ ");     // cut short
        File.WriteAllText(AppPaths.ConfigFile + ".bak", WithFormat(Fixture("format-1-early.json"), "2"));
        var before = File.ReadAllBytes(AppPaths.ConfigFile);
        var bak = File.ReadAllBytes(AppPaths.ConfigFile + ".bak");

        var store = new ConfigStore(); store.Load();

        Assert.False(store.IsLoaded);
        Assert.Contains("damaged", store.Refusal);
        Assert.Contains("newer Backspace", store.Refusal);
        Assert.Equal(before, File.ReadAllBytes(AppPaths.ConfigFile));
        Assert.Equal(bak, File.ReadAllBytes(AppPaths.ConfigFile + ".bak"));
        Assert.Single(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.broken.*"));   // kept for support, as before
    }

    [Fact]
    public void A_settings_copy_kept_with_the_backups_by_a_newer_version_is_refused()
    {
        var ex = Assert.Throws<SettingsMigrations.RefusedException>(() => ConfigStore.ParseRecovered(WithFormat(Fixture("format-1-early.json"), "2")));
        Assert.Contains("newer Backspace", ex.Message);
        Assert.Equal("Documents", Assert.Single(ConfigStore.ParseRecovered(Fixture("format-1-early.json")).Backups).Name);
    }

    [Fact]
    public void A_step_that_fails_refuses_the_settings_and_changes_nothing()
    {
        using var workspace = new TempWorkspace();
        using var tables = SettingsMigrations.OverrideForTests(2, 1, new Dictionary<int, Action<JsonObject>>
        {
            [1] = _ => throw new InvalidOperationException("step 1 broke"),
        });
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-early.json"));
        var before = File.ReadAllBytes(AppPaths.ConfigFile);

        var store = new ConfigStore(); store.Load();

        Assert.False(store.IsLoaded);
        Assert.Contains("couldn't bring these settings up to date", store.Refusal);
        Assert.Contains("step 1 broke", store.Refusal);
        Assert.Equal(before, File.ReadAllBytes(AppPaths.ConfigFile));
        Assert.Empty(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.format-*"));
        Assert.Empty(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.broken.*"));
    }

    [Fact]
    public void A_second_update_from_the_same_format_keeps_the_first_copy_and_adds_its_own()
    {
        using var workspace = new TempWorkspace();
        using var tables = SettingsMigrations.OverrideForTests(2, 1, new Dictionary<int, Action<JsonObject>> { [1] = _ => { } });
        var firstCopy = SettingsMigrations.CopyPath(AppPaths.ConfigFile, 1);
        File.WriteAllText(firstCopy, "first update's copy");
        File.WriteAllText(AppPaths.ConfigFile, Fixture("format-1-early.json"));
        var before = File.ReadAllBytes(AppPaths.ConfigFile);

        var store = new ConfigStore(); store.Load();

        Assert.True(store.IsLoaded);
        Assert.Equal("first update's copy", File.ReadAllText(firstCopy));
        var second = Assert.Single(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.format-1.*").Where(f => f != firstCopy));
        Assert.Equal(before, File.ReadAllBytes(second));
    }

    [Fact]
    public void The_service_runs_nothing_from_settings_this_version_refuses()
    {
        using var ws = new TempWorkspace();
        var folder = Directory.CreateDirectory(Backspace.Services.Platform.Windows.ServicePortableLayout.Config(ws.Root)).FullName;
        File.WriteAllText(Path.Combine(folder, "config.json"), WithFormat(Fixture("format-1-early.json"), "2"));
        var ex = Assert.Throws<InvalidDataException>(() => Backspace.Services.Platform.Windows.ServiceConfigurationComparison.ReadDesktop(ws.Root));
        Assert.Contains("newer Backspace", ex.Message);

        // An older format is read as brought up to date.
        File.WriteAllText(Path.Combine(folder, "config.json"), Fixture("format-1-early.json"));
        Assert.Equal("Documents", Assert.Single(Backspace.Services.Platform.Windows.ServiceConfigurationComparison.ReadDesktop(ws.Root).Backups).Name);
    }
}
