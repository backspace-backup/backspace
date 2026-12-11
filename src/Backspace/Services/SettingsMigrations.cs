using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Backspace.Services;

/// <summary>
/// The settings file's format and the steps that bring an older one up to date
/// (U378, owner 11 December 2026: "Yes build the numbered migrations, the copy
/// before migrating, the newer-version refusal and the old-settings tests";
/// for a jump too big, "It should clearly say what is the oldest version it is
/// able to update from ... which version he should use first").
///
/// <para>Each format change adds a step from N to N+1 to <see cref="Steps"/>,
/// raises <see cref="Current"/>, names the release that first writes it in
/// <see cref="FirstReleaseWriting"/>, and adds a settings file saved by the
/// previous release to the old-settings tests. Steps take the JSON as saved, so
/// a renamed or moved setting can be carried over before the settings are
/// read. A file several formats old runs every step in order, so most people
/// never install versions in between.</para>
///
/// <para>Only when a step becomes too costly to keep is it removed: then
/// <see cref="Oldest"/> rises and <see cref="LastReleaseReading"/> names the
/// last release that still reads the older format. Backspace then says to
/// install that release first, and keeps the settings untouched. That release
/// stays published on GitHub (unlike the others, U377).</para>
///
/// <para>Additions that older settings simply lack (a new setting with a
/// default) need no step: reading fills the default. The conversions
/// <see cref="ConfigStore"/> already makes as it reads (older notification
/// settings, Duplicacy filters, recommended exclusions) stay where they are.</para>
/// </summary>
internal static class SettingsMigrations
{
    /// <summary>The format this version writes.</summary>
    internal static int Current => _override?.Current ?? 1;

    /// <summary>The oldest format this version still brings up to date.</summary>
    internal static int Oldest => _override?.Oldest ?? 1;

    /// <summary>Step N turns format N into N+1.</summary>
    internal static IReadOnlyDictionary<int, Action<JsonObject>> Steps => _override?.Steps ?? BuiltInSteps;
    private static readonly Dictionary<int, Action<JsonObject>> BuiltInSteps = new();

    /// <summary>For each format older than <see cref="Oldest"/>: the last
    /// release that still brings it up to date.</summary>
    internal static IReadOnlyDictionary<int, string> LastReleaseReading => _override?.LastReleaseReading ?? BuiltInLastReleaseReading;
    private static readonly Dictionary<int, string> BuiltInLastReleaseReading = new();

    /// <summary>The first release that writes each format.</summary>
    internal static IReadOnlyDictionary<int, string> FirstReleaseWriting => _override?.FirstReleaseWriting ?? BuiltInFirstReleaseWriting;
    private static readonly Dictionary<int, string> BuiltInFirstReleaseWriting = new() { [1] = "1.0.0" };

    internal const string FormatProperty = "schemaVersion";
    internal const string ReleasesUrl = "https://github.com/backspace-backup/backspace/releases";

    /// <summary>The format a settings file says it has; 1 when it says none
    /// (every release before numbered formats wrote 1); null when it says one
    /// that isn't a whole number (written by something else, or damaged).</summary>
    internal static int? FormatOf(JsonObject root)
    {
        if (!root.TryGetPropertyValue(FormatProperty, out var node)) return 1;
        if (node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && v.TryGetValue<int>(out var n)) return n;
        return null;
    }

    /// <summary>Settings this version can't use, with why in words (U378):
    /// nothing has been written.</summary>
    // Not an IOException: file retries wait those out, and a refusal never clears by waiting.
    internal sealed class RefusedException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>Reads settings as saved (U378 audit): a byte order mark is
    /// skipped; a format this version can't use, a step that fails, or a file
    /// whose contents this version doesn't understand (a newer version's
    /// setting values) is refused with <see cref="RefusedException"/>, never
    /// taken for damage; an older format is brought up to date in memory.
    /// Text that isn't JSON throws <see cref="System.Text.Json.JsonException"/>.</summary>
    internal static (Models.AppConfig Config, int Format) Read(string text, System.Text.Json.JsonSerializerOptions options)
    {
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        var root = JsonNode.Parse(text) as JsonObject ?? throw new System.Text.Json.JsonException("Settings file contains no configuration.");
        if (FormatOf(root) is not { } format)
            throw new RefusedException($"These settings name a format this version ({ThisVersion()}) doesn't understand. Your settings were left untouched.");
        if (Refusal(format) is { } why) throw new RefusedException(why);
        if (format < Current)
        {
            try { Migrate(root, format); }
            catch (Exception ex)
            {
                throw new RefusedException($"This version ({ThisVersion()}) couldn't bring these settings up to date ({ex.Message}). Your settings were left untouched.", ex);
            }
        }
        Models.AppConfig? config;
        try { config = System.Text.Json.JsonSerializer.Deserialize<Models.AppConfig>(root, options); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new RefusedException($"These settings hold something this version ({ThisVersion()}) doesn't understand, probably saved by a newer Backspace ({ex.Message}). "
                + $"Install the newest version from {ReleasesUrl}. Your settings were left untouched.", ex);
        }
        if (config is null) throw new System.Text.Json.JsonException("Settings file contains no configuration.");
        config.SchemaVersion = Current;
        return (config, format);
    }

    /// <summary>Why this version can't use settings of <paramref name="format"/>,
    /// in words, or null when it can.</summary>
    internal static string? Refusal(int format)
    {
        if (format > Current)
        {
            var newer = FirstReleaseWriting.TryGetValue(format, out var release) ? "Backspace " + release + " or later" : "a newer Backspace";
            return $"These settings were saved by {newer}, which this version ({ThisVersion()}) can't read without losing what it doesn't know. "
                + $"Install that version again (or a newer one) from {ReleasesUrl}. Your settings were left untouched.";
        }
        if (format < Oldest)
        {
            var bridge = LastReleaseReading.TryGetValue(format, out var release) ? release : null;
            return bridge is null
                ? $"These settings were saved by a Backspace too old for this version ({ThisVersion()}) to update"
                  + (FirstReleaseWriting.TryGetValue(Oldest, out var oldest) ? $": it updates settings saved by Backspace {oldest} or later" : "")
                  + ". Your settings were left untouched."
                : $"These settings were saved by a Backspace too old for this version ({ThisVersion()}) to update. "
                  + $"Install Backspace {bridge} first from {ReleasesUrl}: it updates them. Then install this version again. Your settings were left untouched.";
        }
        return null;
    }

    /// <summary>Brings <paramref name="root"/> from <paramref name="from"/> to
    /// <see cref="Current"/>, one step at a time, and records the new format.
    /// Call only when <see cref="Refusal"/> is null.</summary>
    internal static void Migrate(JsonObject root, int from)
    {
        for (var format = from; format < Current; format++)
        {
            if (!Steps.TryGetValue(format, out var step))
                throw new InvalidOperationException($"No step from settings format {format} to {format + 1}.");
            step(root);
            root[FormatProperty] = format + 1;
        }
        root[FormatProperty] = Current;
    }

    /// <summary>Where the settings are copied before a step changes them:
    /// beside them, named by the format they had.</summary>
    internal static string CopyPath(string settingsPath, int format) => settingsPath + $".format-{format}";

    /// <summary>Copies the settings as saved before a step changes them. A
    /// copy already there from an earlier update is kept, and this one gets
    /// the time in its name (U378 audit).</summary>
    internal static string KeepCopy(string settingsPath, int format)
    {
        var copy = CopyPath(settingsPath, format);
        if (System.IO.File.Exists(copy)) copy += "." + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        FileAccessRetry.Run(() => System.IO.File.Copy(settingsPath, copy, overwrite: false), settingsPath);
        return copy;
    }

    private static string ThisVersion() => typeof(SettingsMigrations).Assembly.GetName().Version?.ToString(3) ?? "this version";

    private sealed record Tables(int Current, int Oldest, IReadOnlyDictionary<int, Action<JsonObject>> Steps,
        IReadOnlyDictionary<int, string> LastReleaseReading, IReadOnlyDictionary<int, string> FirstReleaseWriting);
    // Per test, so tests running alongside keep the real formats.
    private static readonly System.Threading.AsyncLocal<Tables?> _overrideSlot = new();
    private static Tables? _override => _overrideSlot.Value;

    /// <summary>Tests only: other formats and steps until disposed.</summary>
    internal static IDisposable OverrideForTests(int current, int oldest, IReadOnlyDictionary<int, Action<JsonObject>> steps,
        IReadOnlyDictionary<int, string>? lastReleaseReading = null, IReadOnlyDictionary<int, string>? firstReleaseWriting = null)
    {
        _overrideSlot.Value = new(current, oldest, steps, lastReleaseReading ?? new Dictionary<int, string>(), firstReleaseWriting ?? new Dictionary<int, string>());
        return new Restore();
    }
    private sealed class Restore : IDisposable { public void Dispose() => _overrideSlot.Value = null; }
}
