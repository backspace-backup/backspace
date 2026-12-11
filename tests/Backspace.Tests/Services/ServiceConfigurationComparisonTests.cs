using Backspace.Models;
using Backspace.Services.Platform.Windows;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class ServiceConfigurationComparisonTests
{
    /// <summary>Settings saved with a UTF-8 byte order mark (by a text editor)
    /// load in Backspace, so the service must read them too.</summary>
    [Fact]
    public void Settings_saved_with_a_byte_order_mark_are_read()
    {
        using var ws = new Backspace.Tests.TestHelpers.TempWorkspace();
        var folder = System.IO.Directory.CreateDirectory(ServicePortableLayout.Config(ws.Root)).FullName;
        var config = new AppConfig(); config.Backups.Add(new Backup { Id = "b", Name = "with-bom" });
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(config, ServiceRunAuthorization.Json);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, "config.json"), System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Concat(new byte[] { 0xEF, 0xBB, 0xBF }, json)));
        Assert.Equal("with-bom", Assert.Single(ServiceConfigurationComparison.ReadDesktop(ws.Root).Backups).Name);
    }
    /// <summary>The owner's service log, 7 December 2026: "Scheduled backups
    /// wait until the saved settings can be read" (config.json not found) at
    /// each Settings save. Saving replaces the file and keeps config.json.bak,
    /// so for a moment there is none; the service reads it once it is back.</summary>
    [Fact]
    public void Settings_being_saved_are_read_once_the_save_puts_them_back()
    {
        using var ws = new Backspace.Tests.TestHelpers.TempWorkspace();
        var folder = System.IO.Directory.CreateDirectory(ServicePortableLayout.Config(ws.Root)).FullName;
        var config = new AppConfig(); config.Backups.Add(new Backup { Id = "b", Name = "saved" });
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(config, ServiceRunAuthorization.Json);
        var path = System.IO.Path.Combine(folder, "config.json");
        System.IO.File.WriteAllBytes(path + ".bak", json);
        var save = System.Threading.Tasks.Task.Run(async () => { await System.Threading.Tasks.Task.Delay(300); System.IO.File.WriteAllBytes(path, json); });
        Assert.Equal("saved", Assert.Single(ServiceConfigurationComparison.ReadDesktop(ws.Root).Backups).Name);
        save.Wait();

        // No save under way (no .bak): missing settings are reported at once.
        System.IO.File.Delete(path); System.IO.File.Delete(path + ".bak");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.ThrowsAny<System.IO.IOException>(() => ServiceConfigurationComparison.ReadDesktop(ws.Root));
        Assert.True(watch.Elapsed < System.TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }

    private static string SettingsFixture()
        => System.IO.File.ReadAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "Services", "Fixtures", "settings", "format-1-early.json"));

    /// <summary>U378 audit: settings this version refuses are refused by the service too.</summary>
    [Fact]
    public void The_service_runs_nothing_from_settings_this_version_refuses()
    {
        using var ws = new Backspace.Tests.TestHelpers.TempWorkspace();
        var folder = System.IO.Directory.CreateDirectory(Backspace.Services.Platform.Windows.ServicePortableLayout.Config(ws.Root)).FullName;
        System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "config.json"), SettingsFixture().Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2"));
        var ex = Assert.Throws<System.IO.InvalidDataException>(() => Backspace.Services.Platform.Windows.ServiceConfigurationComparison.ReadDesktop(ws.Root));
        Assert.Contains("newer Backspace", ex.Message);

        // An older format is read as brought up to date.
        System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "config.json"), SettingsFixture());
        Assert.Equal("Documents", Assert.Single(Backspace.Services.Platform.Windows.ServiceConfigurationComparison.ReadDesktop(ws.Root).Backups).Name);
    }
}
