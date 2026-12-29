using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Backspace.Services;

/// <summary>
/// One computer backs up from a Backspace folder (U306, owner, 4 December
/// 2026). A Backspace folder kept in Dropbox or OneDrive comes back on a new
/// or borrowed computer after a theft; it must not start backing that
/// computer up into the same backups, nor two computers sharing one synced
/// folder both back up. Backspace.config/computer.json names the computer
/// that backs up: a fingerprint of the system's own ID for the installation
/// (Windows' MachineGuid, Linux's /etc/machine-id, the Mac's hardware UUID),
/// never the ID itself, and its name for display.
/// <para>The first Backspace to run this version claims its folder without
/// asking. On any other computer, Backspace only restores until the person
/// chooses "Make this my computer": schedules wait, Run now and changes to
/// backups are refused, nothing starts at sign-in. The computer that
/// backed up before sees that another took over, and only restores until
/// it is chosen again. When the system gives no ID, nothing is restricted.</para>
/// <para>The background service reads the same file: it can only make the
/// service wait, never run anything the approved settings don't hold.</para>
/// </summary>
internal static class ComputerClaim
{
    internal const string FileName = "computer.json";
    /// <summary>Tests and review runs only: "id|name" standing in for this
    /// computer.</summary>
    internal const string TestVariable = "BACKSPACE_TEST_COMPUTER";

    internal sealed record Claim(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("since")] DateTime SinceUtc);

    internal static string PathOf(string? configRoot = null) => Path.Combine(configRoot ?? PortableRoot(AppPaths.ConfigRoot), FileName);

    /// <summary>The background service and its workers keep their own state
    /// in Backspace.config/service; the claim is the portable folder's.</summary>
    internal static string PortableRoot(string configRoot)
    {
        var trimmed = configRoot.TrimEnd('\\', '/');
        return string.Equals(Path.GetFileName(trimmed), "service", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(Path.GetDirectoryName(trimmed)), AppPaths.AppFolderName, StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(trimmed)! : configRoot;
    }

    private static readonly Lazy<string?> s_systemId = new(ReadSystemId);
    private static readonly Lazy<string> s_systemName = new(ReadSystemName);

    /// <summary>This computer's fingerprint, or null when the system gives no ID.</summary>
    internal static string? ThisId()
    {
        if (Environment.GetEnvironmentVariable(TestVariable) is { Length: > 0 } stand) return Fingerprint(stand.Split('|')[0]);
        return s_systemId.Value is { } id ? Fingerprint(id) : null;
    }

    internal static string ThisName()
        => Environment.GetEnvironmentVariable(TestVariable) is { Length: > 0 } stand && stand.Split('|') is [_, var name, ..] ? name : s_systemName.Value;

    private static string Fingerprint(string id)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("backspace-computer:" + id.Trim().ToLowerInvariant())))[..32].ToLowerInvariant();

    private static (string? Path, DateTime Stamp, long Length, Claim? Claim) s_cache;

    /// <summary>A claim that is there and can't be read.</summary>
    private static readonly Claim Unknown = new("unreadable", "", default);

    /// <summary>The computer that backs up from this folder, or null when none was named yet.</summary>
    internal static Claim? Read(string? configRoot = null)
    {
        var path = PathOf(configRoot);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            var cache = s_cache;
            if (configRoot is null && cache.Path == path && cache.Stamp == info.LastWriteTimeUtc && cache.Length == info.Length) return cache.Claim;
            // Held by another program (Dropbox syncing it, a virus scanner)
            // before it was ever read here: waited for, as the settings are
            // (U135). Read as "no computer named yet", a second computer took
            // the backups over without asking (U463).
            // The window never waits: it shows no computer named, reads again
            // away from its thread, and is told. Nothing runs meanwhile that the
            // check before each run (away from the window) would refuse.
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !(configRoot is null && cache.Path == path))
            {
                if (OnWindowThread) { ReadLater(); return null; }
                text = FileAccessRetry.Get(() => File.ReadAllText(path), path);
            }
            var claim = JsonSerializer.Deserialize<Claim>(text);
            claim = claim is { Id.Length: > 0 } ? claim : null;
            if (configRoot is null) s_cache = (path, info.LastWriteTimeUtc, info.Length, claim);
            return claim;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable (being synced, say): the last answer stands. Never
            // read, and there: some computer's, not known which. A damaged
            // one names none.
            return configRoot is null && s_cache.Path == path ? s_cache.Claim : ex is JsonException ? null : Unknown;
        }
    }

    private static bool OnWindowThread => Avalonia.Application.Current is not null && Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
    private static int s_readingLater;

    private static void ReadLater()
    {
        if (System.Threading.Interlocked.Exchange(ref s_readingLater, 1) == 1) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { Read(); }
            finally { System.Threading.Volatile.Write(ref s_readingLater, 0); }
            Changed?.Invoke();
        });
    }

    /// <summary>What was just written is the answer, without reading it back:
    /// Dropbox opens a file as soon as it changes.</summary>
    private static void Written(string path, Claim claim, string? configRoot)
    {
        if (configRoot is null)
        {
            var info = new FileInfo(path);
            s_cache = info.Exists ? (path, info.LastWriteTimeUtc, info.Length, claim) : default;
        }
        Changed?.Invoke();
    }

    /// <summary>The other computer's name while another computer backs up
    /// from this folder; null when this one does, when none was named yet, or
    /// when this computer can't be told apart.</summary>
    internal static string? OtherComputer(string? configRoot = null)
    {
        var claim = Read(configRoot);
        if (claim is null || ThisId() is not { } me) return null;
        return string.Equals(claim.Id, me, StringComparison.Ordinal) ? null : (claim.Name is { Length: > 0 } n ? n : "another computer");
    }

    /// <summary>Whether this computer only restores.</summary>
    internal static bool RestoreOnly => OtherComputer() is not null;

    /// <summary>Names this computer as the one that backs up ("Make this my
    /// computer", or silently the first time). False when the system gives no ID.</summary>
    internal static bool ClaimHere(string? configRoot = null)
    {
        if (ThisId() is not { } me) return false;
        var path = PathOf(configRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var claim = new Claim(me, ThisName(), DateTime.UtcNow);
        var json = JsonSerializer.Serialize(claim, new JsonSerializerOptions { WriteIndented = true });
        var temp = path + ".tmp";
        FileAccessRetry.Run(() => { WriteFlushed(temp, json); File.Move(temp, path, overwrite: true); }, path);
        Written(path, claim, configRoot);
        return true;
    }

    /// <summary>Another computer took over these settings: its claim was
    /// found in the settings copy kept with the backups (U355), newer than
    /// this folder's. This computer only restores from now on.</summary>
    internal static void Adopt(Claim claim, string? configRoot = null)
    {
        var path = PathOf(configRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(claim, new JsonSerializerOptions { WriteIndented = true });
        var temp = path + ".tmp";
        FileAccessRetry.Run(() => { WriteFlushed(temp, json); File.Move(temp, path, overwrite: true); }, path);
        Written(path, claim, configRoot);
    }

    /// <summary>Claims a folder no computer was named for yet. Returns the
    /// other computer's name when another one backs up from it.</summary>
    internal static string? ClaimIfUnclaimed()
    {
        if (Read() is null) { ClaimHere(); return null; }
        return OtherComputer();
    }

    // On the disk before it takes the old one's place: a power cut leaves one or the other.
    private static void WriteFlushed(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(text));
        stream.Flush(flushToDisk: true);
    }

    internal static event Action? Changed;

    private static string? ReadSystemId()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64)
                    .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                return key?.GetValue("MachineGuid") as string is { Length: > 0 } guid ? guid : null;
            }
            if (OperatingSystem.IsLinux())
            {
                foreach (var file in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
                    if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } id) return id;
                return null;
            }
            if (OperatingSystem.IsMacOS())
                return ParseMacPlatformUuid(Run("ioreg", "-rd1", "-c", "IOPlatformExpertDevice"));
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>The "IOPlatformUUID" = "…" line of ioreg's answer.</summary>
    internal static string? ParseMacPlatformUuid(string? ioreg)
    {
        if (ioreg is null) return null;
        foreach (var line in ioreg.Split('\n'))
        {
            if (!line.Contains("\"IOPlatformUUID\"", StringComparison.Ordinal)) continue;
            var parts = line.Split('"');
            return parts.Length >= 4 && parts[3].Length > 0 ? parts[3] : null;
        }
        return null;
    }

    private static string ReadSystemName()
    {
        try
        {
            // The name people gave their Mac ("Camille's MacBook Air").
            if (OperatingSystem.IsMacOS() && Run("scutil", "--get", "ComputerName")?.Trim() is { Length: > 0 } mac) return mac;
        }
        catch (Exception) { }
        return Environment.MachineName;
    }

    private static string? Run(string program, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start);
        if (p is null) return null;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);
        return p.ExitCode == 0 ? output : null;
    }
}
