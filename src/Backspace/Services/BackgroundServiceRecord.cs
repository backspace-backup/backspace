using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Backspace.Services;

/// <summary>
/// Remembers that this computer had Backspace's background service, so that its
/// loss is explained instead of looking like a first setup (U434). On 19
/// December 2026 Windows' upgrade from 24H2 to 26H2 put the services of other
/// programs back and left Backspace's out; Backspace then asked for administrator
/// approval as if it never had it, and the owner thought something was wrong.
/// The note is Backspace.config/background-service.json. It names the computer by
/// <see cref="ComputerClaim"/>'s fingerprint, because the folder may be synced or
/// carried to another one, where the service was never set up.
/// </summary>
internal static class BackgroundServiceRecord
{
    internal const string FileName = "background-service.json";

    internal sealed record Note(
        [property: JsonPropertyName("computer")] string Computer,
        [property: JsonPropertyName("system")] string System,
        [property: JsonPropertyName("since")] DateTime SinceUtc,
        [property: JsonPropertyName("announced")] DateTime? AnnouncedUtc = null);

    /// <summary>Test-only: the system's version, in place of this computer's.</summary>
    internal static string? SystemVersionForTest;

    internal static string SystemName => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";

    /// <summary>What changes with an upgrade and not with a monthly update:
    /// Windows' build (26100 is 24H2), macOS' first number, the Linux
    /// distribution's version (its kernel changes all the time).</summary>
    internal static string SystemVersion()
    {
        if (SystemVersionForTest is { } test) return test;
        if (OperatingSystem.IsWindows()) return Environment.OSVersion.Version.Build.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        if (OperatingSystem.IsMacOS()) return Environment.OSVersion.Version.Major.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var lines = File.ReadAllLines("/etc/os-release");
            string Value(string name) => lines.FirstOrDefault(l => l.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..].Trim('"') ?? "";
            return (Value("ID") + " " + Value("VERSION_ID")).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static string PathOf(string? configRoot) => Path.Combine(configRoot ?? ComputerClaim.PortableRoot(AppPaths.ConfigRoot), FileName);

    private static Note? Read(string? configRoot)
    {
        var path = PathOf(configRoot);
        try { return File.Exists(path) && JsonSerializer.Deserialize<Note>(File.ReadAllText(path)) is { Computer.Length: > 0 } note ? note : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>This copy's service is set up on this computer. Written once,
    /// and again after an upgrade the service came through.</summary>
    internal static void Seen(string? configRoot = null)
    {
        if (ComputerClaim.ThisId() is not { } computer) return;
        var system = SystemVersion();
        if (Read(configRoot) is { } known && known.Computer == computer && known.System == system && known.AnnouncedUtc is null) return;
        Write(configRoot, new Note(computer, system, DateTime.UtcNow));
    }

    /// <summary>Removed because the person asked: nothing was lost.</summary>
    internal static void Forget(string? configRoot = null)
    {
        try { FileAccessRetry.DeleteIfExists(PathOf(configRoot)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { AppLogger.For(nameof(BackgroundServiceRecord)).Warning(ex, "The note about the background service could not be removed"); }
    }

    /// <summary>Why the service, set up here before and never removed by
    /// Backspace, is missing; null when it was never set up on this computer.
    /// The text is kept in English and shown in the person's language
    /// (Tr.Shown), like every other state of the service.</summary>
    internal static string? WhyLost(string? configRoot = null)
    {
        if (Read(configRoot) is not { } note || note.Computer != ComputerClaim.ThisId()) return null;
        var system = SystemVersion();
        return note.System.Length > 0 && system.Length > 0 && note.System != system ? UpgradeRemovedIt(SystemName) : Gone;
    }

    internal static string UpgradeRemovedIt(string system) => $"Upgrading {system} removed Backspace's background service. Allow administrator access again to bring it back. Your backups and settings are unchanged.";
    internal const string Gone = "Backspace's background service is no longer on this computer, and Backspace didn't remove it. Allow administrator access again to bring it back. Your backups and settings are unchanged.";

    /// <summary>True once for each loss: it is announced on the desktop, because
    /// Backspace usually starts without its window.</summary>
    internal static bool ShouldAnnounce(string? configRoot = null)
    {
        if (Read(configRoot) is not { AnnouncedUtc: null } note || note.Computer != ComputerClaim.ThisId()) return false;
        return Write(configRoot, note with { AnnouncedUtc = DateTime.UtcNow });
    }

    private static bool Write(string? configRoot, Note note)
    {
        var path = PathOf(configRoot);
        try
        {
            if (!Directory.Exists(Path.GetDirectoryName(path))) return false;
            var temp = path + ".tmp";
            FileAccessRetry.Run(() => { File.WriteAllText(temp, JsonSerializer.Serialize(note)); File.Move(temp, path, overwrite: true); }, path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.For(nameof(BackgroundServiceRecord)).Warning(ex, "The note about the background service could not be saved");
            return false;
        }
    }
}
