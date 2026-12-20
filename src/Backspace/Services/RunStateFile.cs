using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Backspace.Services;

/// <summary>
/// What each backup's runs left (U424): its last run, last success, sizes,
/// notification stamps and last restore check. These were saved in config.json,
/// so the settings file changed after every backup: Dropbox synced it again, and
/// the settings copy kept with the backups (U355) counted as changed and was
/// uploaded again. They are kept in run-state.json beside it; config.json now
/// changes only when a setting does.
///
/// Older versions still read the settings: they only find no last run. Settings
/// saved by an older version that hold these fields (it ran after this one) are
/// read with them, as the newest, and moved here at the next save.
/// </summary>
internal static class RunStateFile
{
    internal const string FileName = "run-state.json";

    /// <summary>The fields of a backup kept here, as config.json names them.</summary>
    internal static readonly string[] Keys =
    [
        "lastRunStartUtc", "lastRunEndUtc", "lastRunStatus", "lastRunSummary", "lastSuccessUtc",
        "lastNotificationFiredUtc", "lastNotifiedStatus", "sourceLastSizeBytes",
        "lastVerifyUtc", "lastVerifyPass", "lastVerifySummary", "lastVerifyWasSample",
    ];

    internal static string PathBeside(string configPath) => Path.Combine(Path.GetDirectoryName(configPath)!, FileName);

    /// <summary>Takes the run fields out of each backup of <paramref name="root"/>
    /// (the settings as they are saved) and returns them, by backup id.</summary>
    internal static JsonObject Split(JsonObject root)
    {
        var backups = new JsonObject();
        if (root["backups"] is JsonArray list)
            foreach (var backup in list.OfType<JsonObject>())
            {
                if (backup["id"]?.GetValue<string>() is not { Length: > 0 } id) continue;
                var state = new JsonObject();
                foreach (var key in Keys)
                    if (backup.TryGetPropertyValue(key, out var value))
                    {
                        backup.Remove(key);
                        state[key] = value;
                    }
                if (state.Count > 0) backups[id] = state;
            }
        return new JsonObject { ["format"] = 1, ["backups"] = backups };
    }

    /// <summary>The settings text with each backup's run fields put back from
    /// <paramref name="stateText"/>. A backup that already holds some (saved by
    /// an older version, after this one) keeps its own: they are the newest.</summary>
    internal static string Merge(string configText, string? stateText, out bool configHeldState)
    {
        configHeldState = false;
        if (configText.Length > 0 && configText[0] == '\uFEFF') configText = configText[1..];
        if (JsonNode.Parse(configText) is not JsonObject root || root["backups"] is not JsonArray list) return configText;
        JsonObject? saved = null;
        if (!string.IsNullOrWhiteSpace(stateText))
        {
            try { saved = (JsonNode.Parse(stateText) as JsonObject)?["backups"] as JsonObject; }
            // Unreadable: the runs read as not known, and are saved again at the next run.
            catch (JsonException) { saved = null; }
        }
        foreach (var backup in list.OfType<JsonObject>())
        {
            if (Keys.Any(backup.ContainsKey)) { configHeldState = true; continue; }
            if (backup["id"]?.GetValue<string>() is not { Length: > 0 } id || saved?[id] is not JsonObject state) continue;
            foreach (var key in Keys)
                if (state[key] is { } value) backup[key] = value.DeepClone();
        }
        return root.ToJsonString();
    }

    /// <summary>The file's text, or null when there is none. Another program
    /// holding it is waited out (U135).</summary>
    internal static string? Read(string configPath)
    {
        var path = PathBeside(configPath);
        try
        {
            return FileAccessRetry.Get(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }, path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>Saves <paramref name="text"/> when it differs from the file.</summary>
    internal static void Write(string configPath, string text)
    {
        if (Read(configPath) == text) return;
        var path = PathBeside(configPath);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            FileAccessRetry.Run(() => File.Move(temp, path, overwrite: true), path);
        }
        finally { FileAccessRetry.DeleteIfExists(temp); }
    }

    /// <summary>One hash of the settings and the runs, to see whether either
    /// changed on disk.</summary>
    internal static byte[] Hash(byte[] settings, string? state)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(settings));
        hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(state ?? "")));
        return hash.GetHashAndReset();
    }
}
