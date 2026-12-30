using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.Platform.Unix;
using Serilog;

namespace Backspace.Services.Fuse;

/// <summary>
/// Installs FUSE-T on a Mac when the person accepts (U333), as Backspace
/// installs WinFsp on Windows: the pinned release's installer is downloaded
/// from FUSE-T's GitHub releases, checked against the SHA-256 built in here,
/// and run by macOS's installer after the administrator password. No kernel
/// extension and no restart. The downloaded file is removed afterwards.
///
/// <para>FUSE-T is free for personal use; its licence asks businesses to
/// obtain a commercial licence from its authors. Backspace says so before
/// installing, and works without it (through macOS's WebDAV client).</para>
/// </summary>
internal static class FuseTInstaller
{
    private static ILogger _log => AppLogger.For(nameof(FuseTInstaller));

    internal const string Version = "1.2.9";
    internal const string Url = "https://github.com/macos-fuse-t/fuse-t/releases/download/1.2.9/fuse-t-macos-installer-1.2.9.pkg";
    internal const string Sha256 = "a1b893740ded8ea034f1acc522ded1144f4a567a1f416daef8c1441cf2662f7f";
    internal const long Size = 25_715_679;

    /// <summary>Tests: runs the root step instead of the password prompt.</summary>
    internal static Func<string, Task>? RunAsRoot;

    /// <summary>Downloads, checks and installs FUSE-T. Throws
    /// <see cref="OperationCanceledException"/> when the password prompt is
    /// cancelled, <see cref="IOException"/> with the reason otherwise.</summary>
    internal static async Task InstallAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var work = Path.Combine(Path.GetTempPath(), "backspace-fuse-t-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var package = Path.Combine(work, "fuse-t-" + Version + ".pkg");
        try
        {
            progress?.Report("Downloading FUSE-T");
            await DownloadAsync(package, ct).ConfigureAwait(false);
            progress?.Report("Installing FUSE-T");
            var script = RootScript(package);
            if (RunAsRoot is { } run) await run(script).ConfigureAwait(false);
            else await UnixBackgroundService.RunElevatedAsync(script, mac: true,
                reason: "install FUSE-T, so a backup opens as a folder", failure: "FUSE-T could not be installed").ConfigureAwait(false);
            if (!FuseLibrary.Present()) throw new IOException("macOS's installer finished, but FUSE-T's library isn't there.");
            _log.Information("FUSE-T {Version} installed", Version);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Warning(ex, "The FUSE-T download could not be removed"); }
        }
    }

    private static async Task DownloadAsync(string target, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        using var response = await LiveDownload.SendAsync(http, request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new IOException($"FUSE-T's download failed ({(int)response.StatusCode} {response.ReasonPhrase}).");
        await using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long total = 0;
            int n;
            while ((n = await LiveDownload.ReadAsync(body, buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (total > Size) throw new IOException("FUSE-T's download is larger than expected; it was not installed.");
                await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
        }
        await using var check = File.OpenRead(target);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(check, ct).ConfigureAwait(false));
        if (!hash.Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("FUSE-T's download doesn't match the expected file; it was not installed.");
    }

    /// <summary>The root step. The package is copied into a folder only root
    /// can write and checked again there, so what macOS installs is exactly
    /// the file checked, even if something running as this account swapped
    /// the download while the password was asked.</summary>
    internal static string RootScript(string package) =>
        "d=$(/usr/bin/mktemp -d) && /bin/cp " + Quote(package) + " \"$d/fuse-t.pkg\" && " +
        "echo '" + Sha256 + "  '\"$d/fuse-t.pkg\" | /usr/bin/shasum -a 256 -c - >/dev/null && " +
        "/usr/sbin/installer -pkg \"$d/fuse-t.pkg\" -target /; r=$?; /bin/rm -rf \"$d\"; exit $r";

    /// <summary>A path as one shell word.</summary>
    internal static string Quote(string path) => "'" + path.Replace("'", "'\\''") + "'";
}
