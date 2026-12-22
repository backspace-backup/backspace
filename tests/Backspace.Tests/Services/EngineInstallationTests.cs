using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>Engines are fetched into %LOCALAPPDATA%\Backspace\bin and only
/// accepted with the SHA-256 built into Backspace.exe (U100).</summary>
public sealed class EngineInstallationTests
{
    private static (EngineInstallation.Manifest Manifest, string Source) Release(TempWorkspace ws)
    {
        var source = ws.Sub("release");
        var files = new Dictionary<string, string>();
        foreach (var name in new[] { "restic.exe", "rclone.exe" })
        {
            var bytes = RandomNumberGenerator.GetBytes(4096);
            File.WriteAllBytes(Path.Combine(source, name), bytes);
            files[name] = Convert.ToHexString(SHA256.HashData(bytes));
        }
        return (new EngineInstallation.Manifest("9.9.9", files), source);
    }

    private static async Task WithSource(string source, string root, Func<Task> body)
    {
        Environment.SetEnvironmentVariable("BACKSPACE_ENGINE_SOURCE", source);
        Environment.SetEnvironmentVariable("BACKSPACE_ENGINE_ROOT", root);
        try { await body(); }
        finally
        {
            Environment.SetEnvironmentVariable("BACKSPACE_ENGINE_SOURCE", null);
            Environment.SetEnvironmentVariable("BACKSPACE_ENGINE_ROOT", null);
        }
    }

    [Fact]
    public async Task Missing_or_damaged_engines_are_fetched_and_checked()
    {
        using var ws = new TempWorkspace("engines");
        var (manifest, source) = Release(ws);
        var root = ws.Sub("bin");
        var set = Path.Combine(root, EngineInstallation.SetId(manifest));
        await WithSource(source, root, async () =>
        {
            await EngineInstallation.EnsureAsync(manifest, set, null, TestContext.Current.CancellationToken);
            Assert.True(EngineInstallation.IsComplete(set, manifest));

            // A damaged copy (another computer, a partial sync) is replaced.
            File.WriteAllText(Path.Combine(set, "restic.exe"), "damaged");
            Assert.False(EngineInstallation.IsComplete(set, manifest));
            await EngineInstallation.EnsureAsync(manifest, set, null, TestContext.Current.CancellationToken);
            Assert.True(EngineInstallation.IsComplete(set, manifest));
            Assert.Empty(Directory.GetFiles(set, "*.download"));
        });
    }

    [Fact]
    public async Task Older_engine_sets_are_removed_at_once_unless_still_running()
    {
        PlatformTest.WindowsOnly("a file another program holds open (Linux and macOS have no such sharing locks)");
        using var ws = new TempWorkspace("engines-old");
        var (manifest, source) = Release(ws);
        var root = ws.Sub("bin");
        var set = Path.Combine(root, EngineInstallation.SetId(manifest));
        var old = Directory.CreateDirectory(Path.Combine(root, "0000000000000000")).FullName;
        File.WriteAllText(Path.Combine(old, "restic.exe"), "old");
        var running = Directory.CreateDirectory(Path.Combine(root, "1111111111111111")).FullName;
        await using (new FileStream(Path.Combine(running, "restic.exe"), FileMode.Create, FileAccess.Write, FileShare.None))
        await WithSource(source, root, async () =>
        {
            await EngineInstallation.EnsureAsync(manifest, set, null, TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(old));
            Assert.True(Directory.Exists(running)); // in use by another Backspace: kept for now
            Assert.True(EngineInstallation.IsComplete(set, manifest));
        });
    }

    /// <summary>A changed engine set gets a new id. The unchanged restic and
    /// rclone are copied from the earlier set, not downloaded again (the source
    /// here is unreachable), and the earlier set, with its other files, goes. A copy that does not match is never taken.</summary>
    [Fact]
    public async Task A_new_set_copies_matching_engines_from_an_earlier_set_instead_of_downloading()
    {
        using var ws = new TempWorkspace("engines-earlier");
        var (manifest, source) = Release(ws);
        var root = ws.Sub("bin");
        var set = Path.Combine(root, EngineInstallation.SetId(manifest));
        var earlier = Directory.CreateDirectory(Path.Combine(root, "0000000000000000")).FullName;
        foreach (var name in new[] { "restic.exe", "rclone.exe" }) File.Copy(Path.Combine(source, name), Path.Combine(earlier, name));
        File.WriteAllText(Path.Combine(earlier, "retired-engine.exe"), "an engine no longer in the set");
        await WithSource("http://127.0.0.1:1/unreachable", root, async () =>
        {
            await EngineInstallation.EnsureAsync(manifest, set, null, TestContext.Current.CancellationToken);
            Assert.True(EngineInstallation.IsComplete(set, manifest));
            Assert.False(Directory.Exists(earlier));
            Assert.Empty(Directory.GetFiles(root, "retired-engine*", SearchOption.AllDirectories));
        });

        // Negative: an earlier rclone with other bytes is not taken; with no
        // download possible, the set stays without it.
        using var ws2 = new TempWorkspace("engines-earlier-mismatch");
        var (manifest2, source2) = Release(ws2);
        var root2 = ws2.Sub("bin");
        var set2 = Path.Combine(root2, EngineInstallation.SetId(manifest2));
        var earlier2 = Directory.CreateDirectory(Path.Combine(root2, "0000000000000000")).FullName;
        File.Copy(Path.Combine(source2, "restic.exe"), Path.Combine(earlier2, "restic.exe"));
        File.WriteAllBytes(Path.Combine(earlier2, "rclone.exe"), RandomNumberGenerator.GetBytes(4096));
        await WithSource("http://127.0.0.1:1/unreachable", root2, async () =>
        {
            await Assert.ThrowsAsync<EngineBinaryMissingException>(
                () => EngineInstallation.EnsureAsync(manifest2, set2, null, TestContext.Current.CancellationToken));
            Assert.True(EngineInstallation.Matches(Path.Combine(set2, "restic.exe"), manifest2.Files["restic.exe"]));
            Assert.False(File.Exists(Path.Combine(set2, "rclone.exe")));
            Assert.True(Directory.Exists(earlier2)); // nothing removed before the new set is complete
        });
    }

    [Fact]
    public async Task A_download_that_does_not_match_is_never_used()
    {
        using var ws = new TempWorkspace("engines-mismatch");
        var (manifest, source) = Release(ws);
        File.WriteAllText(Path.Combine(source, "rclone.exe"), "tampered");
        var root = ws.Sub("bin");
        var set = Path.Combine(root, EngineInstallation.SetId(manifest));
        await WithSource(source, root, async () =>
        {
            var error = await Assert.ThrowsAsync<EngineBinaryMissingException>(
                () => EngineInstallation.EnsureAsync(manifest, set, null, TestContext.Current.CancellationToken));
            Assert.Contains("didn't match", error.Message);
            Assert.False(File.Exists(Path.Combine(set, "rclone.exe")));
            Assert.Empty(Directory.GetFiles(set, "*.download"));
        });
    }

    [Fact]
    public async Task Offline_first_start_explains_that_the_download_resumes_online()
    {
        using var ws = new TempWorkspace("engines-offline");
        var (manifest, _) = Release(ws);
        var root = ws.Sub("bin");
        var set = Path.Combine(root, EngineInstallation.SetId(manifest));
        await WithSource("http://127.0.0.1:1/unreachable", root, async () =>
        {
            var error = await Assert.ThrowsAsync<EngineBinaryMissingException>(
                () => EngineInstallation.EnsureAsync(manifest, set, null, TestContext.Current.CancellationToken));
            Assert.Contains("once this computer is online", error.Message);
        });
    }

    [Fact]
    public void An_engine_set_is_identified_by_its_files_not_their_order()
    {
        PlatformTest.WindowsOnly("the downloaded Windows restic and rclone");
        var a = new EngineInstallation.Manifest("1.0.3", new() { ["restic.exe"] = "AA", ["rclone.exe"] = "BB" });
        var b = new EngineInstallation.Manifest("1.0.4", new() { ["rclone.exe"] = "bb", ["restic.exe"] = "aa" });
        var c = new EngineInstallation.Manifest("1.0.3", new() { ["restic.exe"] = "AA", ["rclone.exe"] = "CC" });
        Assert.Equal(EngineInstallation.SetId(a), EngineInstallation.SetId(b));
        Assert.NotEqual(EngineInstallation.SetId(a), EngineInstallation.SetId(c));
        // This build carries its own manifest: the release download is pinned.
        Assert.NotNull(EngineInstallation.Current);
        // restic and rclone, nothing else.
        Assert.Equal(new[] { "rclone.exe", "restic.exe" }, System.Linq.Enumerable.Order(EngineInstallation.Current!.Files.Keys, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>U102: each engine comes from its own project's Windows archive
    /// at the pinned version, and only that one file is taken from it.</summary>
    [Fact]
    public void Engines_come_from_their_own_projects_at_the_pinned_versions()
    {
        var manifest = new EngineInstallation.Manifest("1.1.1", new Dictionary<string, string>(), true,
            new Dictionary<string, string> { ["restic"] = "v0.19.1", ["rclone"] = "v1.74.1" });
        Assert.Equal(("https://github.com/restic/restic/releases/download/v0.19.1/restic_0.19.1_windows_amd64.zip", "restic_0.19.1_windows_amd64.exe"),
            EngineInstallation.Origin(manifest, "restic.exe"));
        Assert.Equal(("https://downloads.rclone.org/v1.74.1/rclone-v1.74.1-windows-amd64.zip", "rclone-v1.74.1-windows-amd64/rclone.exe"),
            EngineInstallation.Origin(manifest, "rclone.exe"));
        // U137: with Backspace's own restic build pinned, restic comes from its
        // engine release (engine/restic); the other engines are unchanged.
        var patched = manifest with { Engines = new(manifest.Engines!) { ["resticBackspace"] = "v0.19.1-backspace.1" } };
        Assert.Equal(("https://github.com/backspace-backup/backspace/releases/download/engine-restic-v0.19.1-backspace.1/restic_0.19.1-backspace.1_windows_amd64.zip", "restic_0.19.1-backspace.1_windows_amd64.exe"),
            EngineInstallation.Origin(patched, "restic.exe"));
        Assert.Equal(EngineInstallation.Origin(manifest, "rclone.exe"), EngineInstallation.Origin(patched, "rclone.exe"));
        // A build without pinned versions (1.1.0) still uses its own release.
        Assert.Equal(("https://github.com/backspace-backup/backspace/releases/download/v1.1.0/restic.exe", (string?)null),
            EngineInstallation.Origin(new EngineInstallation.Manifest("1.1.0", new Dictionary<string, string>(), true), "restic.exe"));
    }

    /// <summary>U245: Linux and macOS releases fetch rclone's official archive
    /// for the computer's system and processor. restic is Backspace's own build
    /// for that system and processor (U338), restic's official .bz2 without one.</summary>
    [Fact]
    public void Linux_and_macOS_engines_come_from_their_projects_for_the_system_and_processor()
    {
        var manifest = new EngineInstallation.Manifest("1.2.0", new Dictionary<string, string>(), true,
            new Dictionary<string, string> { ["restic"] = "v0.19.1", ["resticBackspace"] = "v0.19.1-backspace.5", ["rclone"] = "v1.74.1" });
        Assert.Equal(("https://github.com/backspace-backup/backspace/releases/download/engine-restic-v0.19.1-backspace.5/restic_0.19.1-backspace.5_linux_amd64.zip", "restic_0.19.1-backspace.5_linux_amd64"),
            EngineInstallation.Origin(manifest, "restic", ("linux", "linux", "amd64")));
        var official = manifest with { Engines = new() { ["restic"] = "v0.19.1", ["rclone"] = "v1.74.1" } };
        Assert.Equal(("https://github.com/restic/restic/releases/download/v0.19.1/restic_0.19.1_linux_amd64.bz2", (string?)null),
            EngineInstallation.Origin(official, "restic", ("linux", "linux", "amd64")));
        Assert.Equal(("https://downloads.rclone.org/v1.74.1/rclone-v1.74.1-linux-amd64.zip", "rclone-v1.74.1-linux-amd64/rclone"),
            EngineInstallation.Origin(manifest, "rclone", ("linux", "linux", "amd64")));
        Assert.Equal(("https://github.com/backspace-backup/backspace/releases/download/engine-restic-v0.19.1-backspace.5/restic_0.19.1-backspace.5_darwin_arm64.zip", "restic_0.19.1-backspace.5_darwin_arm64"),
            EngineInstallation.Origin(manifest, "restic", ("darwin", "osx", "arm64")));
        Assert.Equal(("https://downloads.rclone.org/v1.74.1/rclone-v1.74.1-osx-arm64.zip", "rclone-v1.74.1-osx-arm64/rclone"),
            EngineInstallation.Origin(manifest, "rclone", ("darwin", "osx", "arm64")));
    }

    /// <summary>U245, end to end on Linux and macOS: what a published build
    /// downloads for this computer is, byte for byte, the engine it was built
    /// with (the SHA-256 built into it).</summary>
    [Fact]
    public async Task On_Linux_and_macOS_the_downloaded_engines_are_the_ones_built_in()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux and macOS only: Windows' download is tested above.");
        // The engines this checkout's build fetched (src/Backspace/Assets) at the
        // versions pinned in engine-versions.json: what a release built here embeds.
        var src = new DirectoryInfo(AppContext.BaseDirectory);
        while (src is not null && !File.Exists(Path.Combine(src.FullName, "src", "Backspace", "engine-versions.json"))) src = src.Parent;
        Assert.NotNull(src);
        var backspace = Path.Combine(src!.FullName, "src", "Backspace");
        var pins = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(backspace, "engine-versions.json")))!;
        var files = new Dictionary<string, string>();
        foreach (var name in new[] { "restic", "rclone" })
            files[name] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(backspace, "Assets", name))));
        var manifest = new EngineInstallation.Manifest("0.0.0", files, true, pins);
        var dir = Directory.CreateTempSubdirectory("bs-unix-engines-").FullName;
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            foreach (var name in new[] { "restic", "rclone" })
            {
                var (url, entry) = EngineInstallation.Origin(manifest, name);
                var download = Path.Combine(dir, name + ".download");
                await File.WriteAllBytesAsync(download, await http.GetByteArrayAsync(url, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
                var result = Path.Combine(dir, name);
                if (entry is null) EngineInstallation.Decompress(download, result);
                else EngineInstallation.TakeFromArchive(download, entry, result);
                Assert.Equal(manifest.Files[name].ToLowerInvariant(),
                    Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(result, TestContext.Current.CancellationToken))).ToLowerInvariant());
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>U438: every archive a build may fetch has its reviewed SHA-256
    /// in fetch-manifest.json, so an upgrade of engine-versions.json without
    /// them fails here rather than on the one system that lacks it.</summary>
    [Fact]
    public void Every_engine_archive_a_build_fetches_has_its_reviewed_SHA_256()
    {
        var src = new DirectoryInfo(AppContext.BaseDirectory);
        while (src is not null && !File.Exists(Path.Combine(src.FullName, "src", "Backspace", "engine-versions.json"))) src = src.Parent;
        Assert.NotNull(src);
        Dictionary<string, string> Read(string file) => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(src!.FullName, "src", "Backspace", file)))!;
        var pins = Read("engine-versions.json");
        var restic = "backspace-backup/backspace/restic_" + pins["resticBackspace"][1..];
        var rclone = $"rclone/rclone/rclone-{pins["rclone"]}";
        var expected = new[] { "windows_amd64", "linux_amd64", "linux_arm64", "darwin_amd64", "darwin_arm64" }.Select(s => $"{restic}_{s}.zip")
            .Concat(new[] { "windows-amd64", "windows-arm64", "linux-amd64", "linux-arm64", "osx-amd64", "osx-arm64" }.Select(s => $"{rclone}-{s}.zip"));
        var listed = Read("fetch-manifest.json");
        Assert.Equal(expected.Order(StringComparer.Ordinal), listed.Keys.Order(StringComparer.Ordinal));
        Assert.All(listed.Values, sha => Assert.Matches("^[0-9a-f]{64}$", sha));
    }

    /// <summary>U386: the program built on this system carries the list of
    /// its engines with their SHA-256, under this system's file names.
    /// Without it, a release looks for restic beside the program and no
    /// backup runs (Linux and macOS 1.7.0 and earlier, whose build wrote the
    /// list only for restic.exe and rclone.exe).</summary>
    [Fact]
    public void The_program_carries_its_engines_list_on_every_system()
    {
        var manifest = EngineInstallation.Current;
        Assert.NotNull(manifest);
        Assert.Equal(EngineInstallation.Names.Order(StringComparer.Ordinal), manifest!.Files.Keys.Order(StringComparer.Ordinal));
        Assert.All(manifest.Files.Values, hash => Assert.Equal(64, hash.Length));
        Assert.NotNull(manifest.Engines);
        Assert.StartsWith("v", manifest.Engines!["rclone"], StringComparison.Ordinal);
        // Its file names name this system's engines: restic.exe never stands
        // for Linux's restic, nor restic for Windows' restic.exe.
        Assert.DoesNotContain(manifest.Files.Keys, k => k.EndsWith(".exe", StringComparison.Ordinal) != OperatingSystem.IsWindows());
    }

    [Fact]
    public void Only_the_engine_file_is_taken_from_its_archive()
    {
        using var ws = new TempWorkspace();
        var archive = Path.Combine(ws.Root, "rclone.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var w = zip.CreateEntry("rclone-v1.74.1-windows-amd64/README.txt").Open()) w.Write("readme"u8);
            using (var w = zip.CreateEntry("rclone-v1.74.1-windows-amd64/rclone.exe").Open()) w.Write("MZ rclone"u8);
        }
        var target = Path.Combine(ws.Root, "rclone.exe");
        EngineInstallation.TakeFromArchive(archive, "rclone-v1.74.1-windows-amd64/rclone.exe", target);
        Assert.Equal("MZ rclone", File.ReadAllText(target));
        Assert.Single(Directory.GetFiles(ws.Root, "*.exe"));
        Assert.Throws<InvalidDataException>(() => EngineInstallation.TakeFromArchive(archive, "restic.exe", Path.Combine(ws.Root, "x.exe")));
    }
}
