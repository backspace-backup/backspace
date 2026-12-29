using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// Where settings copies are read and written (U355): a folder (a drive,
/// a network share), or through the bundled rclone for cloud storage and
/// S3. The same code serves the copy written after each backup and the
/// search for copies when settings are brought back.
/// </summary>
internal sealed record SettingsRecoveryPlace(
    string Display,
    string? Folder = null,
    string? RcloneTarget = null,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    internal bool IsFolder => Folder is not null;

    /// <summary>A path inside this place.</summary>
    internal string Child(string relative)
    {
        if (Folder is not null) return Path.Combine(Folder, relative.Replace('/', Path.DirectorySeparatorChar));
        var target = RcloneTarget!;
        return target.EndsWith(':') || target.EndsWith('/') ? target + relative : target + "/" + relative;
    }
}

internal static class SettingsRecoveryStorage
{
    private static Serilog.ILogger Log => AppLogger.For(nameof(SettingsRecoveryStorage));

    /// <summary>The folders of a backup storage, never searched for copies:
    /// a copy sits at a storage's root, beside them.</summary>
    internal static readonly string[] StorageFolders = ["data", "index", "keys", "locks", "snapshots"];

    /// <summary>A configured destination's backup storage root.</summary>
    internal static SettingsRecoveryPlace For(Destination destination, SecretsStore secrets, IReadOnlyList<RcloneOAuthApp>? apps)
    {
        if (destination.IsLocalLike)
            return new SettingsRecoveryPlace(destination.Name, Folder: ResticUriResolver.Resolve(destination, secrets, RcloneConfigBuilder.DefaultPath).Uri);
        if (destination.Kind == DestinationKind.S3Compatible)
            return S3(destination.Name, destination.S3Address, destination.S3Region, destination.S3Bucket ?? "", destination.PathOrSubpath,
                destination.S3AccessKeyRef is { Length: > 0 } a ? secrets.Get(a) : "",
                destination.S3SecretKeyRef is { Length: > 0 } s ? secrets.Get(s) : "");
        var config = new RcloneConfigBuilder(secrets).MaterialiseDestination(destination, apps);
        var remote = ResticUriResolver.Resolve(destination, secrets, config).Uri["rclone:".Length..];
        return new SettingsRecoveryPlace(destination.Name, RcloneTarget: remote,
            Environment: new Dictionary<string, string> { ["RCLONE_CONFIG"] = config });
    }

    /// <summary>S3 through rclone: restic talks to S3 itself, so no rclone
    /// remote exists for it; the connection is given in rclone's environment.
    /// http:// in the address is used as typed, https without one.</summary>
    internal static SettingsRecoveryPlace S3(string display, string endpoint, string? region, string bucket, string? subpath,
        string accessKey, string secretKey)
    {
        endpoint = endpoint.Trim();
        if (!endpoint.Contains("://", StringComparison.Ordinal)) endpoint = "https://" + endpoint;
        var env = new Dictionary<string, string>
        {
            ["RCLONE_CONFIG"] = NoConfigFile,
            ["RCLONE_S3_PROVIDER"] = "Other",
            ["RCLONE_S3_ENV_AUTH"] = "false",
            ["RCLONE_S3_ENDPOINT"] = endpoint,
            ["RCLONE_S3_ACCESS_KEY_ID"] = accessKey,
            ["RCLONE_S3_SECRET_ACCESS_KEY"] = secretKey,
        };
        if (!string.IsNullOrWhiteSpace(region)) env["RCLONE_S3_REGION"] = region.Trim();
        var sub = (subpath ?? "").Replace('\\', '/').Trim('/');
        var target = ":s3:" + bucket.Trim().Trim('/') + (sub.Length > 0 ? "/" + sub : "");
        return new SettingsRecoveryPlace(display, RcloneTarget: target, Environment: env);
    }

    /// <summary>rclone's name for "no configuration file".</summary>
    internal const string NoConfigFile = "/notfound";

    /// <summary>Whether a folder holds a backup storage (restic's
    /// <c>config</c> file): a copy is only written beside one.</summary>
    internal static bool IsStorageFolder(string folder) => File.Exists(Path.Combine(folder, "config"));

    /// <summary>The file's bytes, or null when it isn't there.</summary>
    internal static async Task<byte[]?> ReadAsync(SettingsRecoveryPlace place, string relative, CancellationToken ct)
    {
        if (place.Folder is not null)
        {
            var path = place.Child(relative);
            return await Task.Run(() => File.Exists(path) ? FileAccessRetry.Get(() => File.ReadAllBytes(path), path) : null, ct).ConfigureAwait(false);
        }
        using var buffer = new MemoryStream();
        var result = await StreamingRestoreProcess.RunToStreamAsync(Start(place, "cat", place.Child(relative)), buffer, ct,
            "settings copy read").ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.ExitCode == 0) return buffer.ToArray();
        if (result.ExitCode is 3 or 4 || NotFound(result.Output)) return null;
        throw new IOException("The settings copy could not be read: " + Last(result.Output));
    }

    internal static async Task WriteAsync(SettingsRecoveryPlace place, string relative, byte[] bytes, CancellationToken ct)
    {
        if (place.Folder is not null)
        {
            var path = place.Child(relative);
            await Task.Run(() =>
            {
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, bytes);
                    FileAccessRetry.Run(() => File.Move(temp, path, overwrite: true), path);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }, ct).ConfigureAwait(false);
            return;
        }
        Directory.CreateDirectory(EngineWorkPaths.ScratchDir);
        var local = Path.Combine(EngineWorkPaths.ScratchDir, "settings-copy-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await File.WriteAllBytesAsync(local, bytes, ct).ConfigureAwait(false);
            var result = await StreamingRestoreProcess.RunAsync(Start(place, "copyto", local, place.Child(relative)), null, ct,
                "settings copy write").ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0) throw new IOException("The settings copy could not be saved: " + Last(result.Output));
        }
        finally { try { File.Delete(local); } catch (IOException) { } }
    }

    /// <summary>Every settings copy in a place, as paths relative to it,
    /// searched a few folders deep. Backup storages' own folders aren't
    /// opened, and a folder search stops after <paramref name="maxFolders"/>.</summary>
    internal static async Task<IReadOnlyList<string>> FindAsync(SettingsRecoveryPlace place, CancellationToken ct, int maxDepth = 4, int maxFolders = 4000)
    {
        if (place.Folder is not null) return await Task.Run(() => FindInFolder(place.Folder, maxDepth, maxFolders, ct), ct).ConfigureAwait(false);
        var found = new List<string>();
        var args = new List<string> { "lsf", place.RcloneTarget!, "-R", "--files-only", "--max-depth", maxDepth.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        // Only a storage's own folders of blobs, by the names inside them: a
        // storage kept in a folder called "data" is found too (U463).
        args.AddRange(["--filter", "- data/[0-9a-f][0-9a-f]/**"]);
        args.AddRange(["--filter", "+ " + SettingsRecoveryCopy.FilePattern, "--filter", "- *"]);
        var result = await StreamingRestoreProcess.RunAsync(Start(place, args.ToArray()), line =>
        {
            var name = line.Trim();
            if (name.Length > 0 && SettingsRecoveryCopy.IsCopyName(Path.GetFileName(name))) lock (found) found.Add(name);
        }, ct, "settings copy search", includeStandardOutput: false).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.ExitCode != 0 && !(result.ExitCode is 3 || NotFound(result.Output)))
            throw new IOException(CloudFailure(result.Output));
        return found;
    }

    internal static List<string> FindInFolder(string root, int maxDepth, int maxFolders, CancellationToken ct)
    {
        var found = new List<string>();
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        while (queue.Count > 0 && visited++ < maxFolders)
        {
            ct.ThrowIfCancellationRequested();
            var (folder, depth) = queue.Dequeue();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, SettingsRecoveryCopy.FilePattern))
                    if (SettingsRecoveryCopy.IsCopyName(Path.GetFileName(file)))
                        found.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
                if (depth >= maxDepth) continue;
                // Inside a backup storage, only its root can hold a copy.
                if (IsStorageFolder(folder)) continue;
                foreach (var sub in Directory.EnumerateDirectories(folder))
                {
                    var info = new DirectoryInfo(sub);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (info.Name.StartsWith('.') || info.Name.StartsWith('$')) continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
            // The folder chosen itself can't be read: said, not "nothing found" (U463).
            catch (Exception ex) when (depth > 0 && ex is (IOException or UnauthorizedAccessException or System.Security.SecurityException)) { }
        }
        return found;
    }

    private static ProcessStartInfo Start(SettingsRecoveryPlace place, params string[] args)
    {
        var start = new ProcessStartInfo(AppPaths.RcloneBinary);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var arg in new[] { "--retries", "2", "--low-level-retries", "3", "--contimeout", "15s", "--timeout", "60s" })
            start.ArgumentList.Add(arg);
        if (place.Environment is { } env)
            foreach (var (k, v) in env) start.Environment[k] = v;
        return start;
    }

    private static bool NotFound(string output)
        => output.Contains("object not found", StringComparison.OrdinalIgnoreCase)
        || output.Contains("directory not found", StringComparison.OrdinalIgnoreCase)
        || output.Contains("file not found", StringComparison.OrdinalIgnoreCase)
        || output.Contains("not_found", StringComparison.OrdinalIgnoreCase);

    private static string Last(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "no answer";

    internal static string CloudFailure(string output)
    {
        if (EngineErrorClassifier.IsAuthenticationFailure(output))
            return "The sign-in was refused. Sign in again.";
        if (EngineErrorClassifier.Classify(output) == EngineErrorClassifier.Verdict.Tolerable)
            return EngineErrorClassifier.ReasonForTolerable(output);
        return "Backspace couldn't look there: " + Last(output);
    }

    internal static void LogFailure(Exception ex, string destination)
        => Log.Warning("The settings copy at {Destination} was not updated: {Reason}", destination, ex.Message);
}
