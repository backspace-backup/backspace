using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class WindowsUpdateTests
{
    /// <summary>These tests are about the Windows package: read as Windows reads it, on every system (U245).</summary>
    private static WindowsUpdatePackage.Release? ParseWindows(string json, Version current) => WindowsUpdatePackage.ParseRelease(json, current, null);

    /// <summary>A release as GitHub lists it: the Windows package, and on Linux
    /// or macOS also that system's package (U245), so the update screen finds one.</summary>
    internal static string ReleaseJson(string digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", string tag = "v99.0.0",
        bool prerelease = false, string? assetUrl = null, long size = 20, string body = "A clearer interface and safer updates.") => JsonSerializer.Serialize(new
    {
        tag_name = tag, draft = false, prerelease,
        html_url = "https://github.com/backspace-backup/backspace/releases/tag/" + tag,
        body,
        assets = new[] { WindowsUpdatePackage.AssetName, WindowsUpdatePackage.UnixPackageName() }.OfType<string>().Select(name => new { name, size, digest,
            browser_download_url = name == WindowsUpdatePackage.AssetName && assetUrl is not null ? assetUrl
                : "https://github.com/backspace-backup/backspace/releases/download/" + tag + "/" + name }).ToArray()
    });

    /// <summary>U102 (3 November 2026): releases offer Backspace.exe alone; the
    /// updater installs that file, and still reads a release with the archive.</summary>
    [Fact]
    public void A_release_offering_Backspace_exe_is_installed_from_that_file()
    {
        const string tag = "v99.0.0";
        var json = JsonSerializer.Serialize(new
        {
            tag_name = tag, draft = false, prerelease = false,
            html_url = "https://github.com/backspace-backup/backspace/releases/tag/" + tag, body = "",
            assets = new[] { new { name = "Backspace.exe", size = 20L, digest = "sha256:" + new string('b', 64),
                browser_download_url = "https://github.com/backspace-backup/backspace/releases/download/" + tag + "/Backspace.exe" } },
        });
        var release = ParseWindows(json, new Version(1, 0))!;
        Assert.True(release.Executable);
        Assert.EndsWith("/Backspace.exe", release.AssetUrl);
        Assert.False(ParseWindows(ReleaseJson(), new Version(1, 0))!.Executable);

        using var ws = new TempWorkspace();
        var root = ws.Sub("portable");
        var work = WindowsUpdatePackage.CreateWorkDirectory(root);
        var download = Path.Combine(work, "download.exe");
        File.WriteAllBytes(download, "MZnew Backspace"u8.ToArray());
        var plan = WindowsUpdatePackage.Stage(download, root, work, "Backspace.exe", "99.0.0");
        Assert.Equal("Backspace.exe", Assert.Single(plan.Files).Name);
        File.WriteAllBytes(Path.Combine(work, "not-a-program.exe"), "PK zip"u8.ToArray());
        var other = WindowsUpdatePackage.CreateWorkDirectory(root);
        File.WriteAllBytes(Path.Combine(other, "download.exe"), "PK zip"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => WindowsUpdatePackage.Stage(Path.Combine(other, "download.exe"), root, other, "Backspace.exe", "99.0.0"));
    }

    [Fact]
    public void Release_requires_a_new_stable_version_and_preserves_notes()
    {
        var release = ParseWindows(ReleaseJson(), new Version(1, 0, 0, 0));
        Assert.Equal(new Version(99, 0, 0), release!.Version);
        Assert.Contains("safer updates", release.Notes);
        Assert.Null(ParseWindows(ReleaseJson(tag: "v1.0.0"), new Version(1, 0, 0, 0)));
        Assert.Null(ParseWindows(ReleaseJson(prerelease: true), new Version(1, 0)));
        Assert.Null(ParseWindows(ReleaseJson(tag: "v99.0.0-rc1"), new Version(1, 0)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("sha256:abc")]
    [InlineData("sha512:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Missing_or_malformed_checksum_prevents_automatic_install(string digest) =>
        Assert.Throws<InvalidDataException>(() => ParseWindows(ReleaseJson(digest), new Version(1, 0)));

    [Theory]
    [InlineData("http://github.com/backspace-backup/backspace/releases/download/v99.0.0/Backspace-windows-x64.zip")]
    [InlineData("https://github.com/other/repo/releases/download/v99.0.0/Backspace-windows-x64.zip")]
    [InlineData("https://github.com/backspace-backup/backspace/releases/download/v98.0.0/Backspace-windows-x64.zip")]
    [InlineData("https://github.com/backspace-backup/backspace/releases/download/v99.0.0/Backspace-windows-x64.zip?redirect=elsewhere")]
    public void Downloads_must_belong_to_the_exact_official_release(string url) =>
        Assert.Throws<InvalidDataException>(() => ParseWindows(ReleaseJson(assetUrl: url), new Version(1, 0)));

    [Theory]
    [InlineData("../Backspace.exe")]
    [InlineData("Backspace.config/vault.bin")]
    [InlineData("C:/Backspace.exe")]
    [InlineData("Backspace.exe:secret")]
    [InlineData("unrelated.exe")]
    public void Unsafe_archive_paths_are_rejected_without_changing_the_installation(string entry)
    {
        using var ws = new TempWorkspace();
        var root = ws.Sub("app"); File.WriteAllText(Path.Combine(root, "Backspace.exe"), "old program");
        var work = WindowsUpdatePackage.CreateWorkDirectory(root);
        var archive = Path.Combine(work, "download.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var stream = zip.CreateEntry(entry).Open()) stream.Write("MZbad"u8);
        Assert.Throws<InvalidDataException>(() => WindowsUpdatePackage.Extract(archive, root, work, "Backspace.exe", "99.0.0", default));
        Assert.Equal("old program", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
    }

    private static WindowsUpdatePackage.Plan Prepare(string root, string extra = "new-library.dll")
    {
        var config = Path.Combine(root, "Backspace.config"); Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "vault.bin"), "credentials must remain byte-for-byte unchanged");
        File.WriteAllText(Path.Combine(root, "personal-notes.txt"), "unrelated");
        var work = WindowsUpdatePackage.CreateWorkDirectory(root);
        var archive = Path.Combine(work, "download.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "Backspace.exe", "restic.exe", "rclone.exe", extra })
            {
                if (name != extra) File.WriteAllText(Path.Combine(root, name), "old " + name);
                using var file = zip.CreateEntry(name).Open(); file.Write(Encoding.UTF8.GetBytes("MZnew " + name));
            }
        }
        return WindowsUpdatePackage.Extract(archive, root, work, "Backspace.exe", "99.0.0", default);
    }

    /// <summary>The names browsers and Explorer give a second copy (U463).</summary>
    [Theory]
    [InlineData("Backspace (1).exe", true)]
    [InlineData("Backspace - Copy.exe", true)]
    [InlineData("Sauvegardes d'été & co.exe", true)]
    [InlineData("..\\Backspace.exe", false)]
    [InlineData("C:Backspace.exe", false)]
    [InlineData("Backspace (1).txt", false)]
    [InlineData(".exe", false)]
    public void A_renamed_copy_is_updated_under_its_own_name(string name, bool accepted)
    {
        PlatformTest.WindowsOnly("the Linux and macOS names have their own rule");
        using var ws = new TempWorkspace();
        var root = ws.Sub("portable");
        var work = WindowsUpdatePackage.CreateWorkDirectory(root);
        var download = Path.Combine(work, "download.exe");
        File.WriteAllBytes(download, "MZnew Backspace"u8.ToArray());
        if (!accepted) { Assert.Throws<InvalidDataException>(() => WindowsUpdatePackage.Stage(download, root, work, name, "99.0.0")); return; }
        File.WriteAllText(Path.Combine(root, name), "MZold");
        File.WriteAllText(Path.Combine(root, "Backspace.exe"), "another copy");
        string? launched = null;
        WindowsUpdatePackage.Install(WindowsUpdatePackage.Stage(download, root, work, name, "99.0.0"), path => launched = path);
        Assert.Equal(Path.Combine(root, name), launched);
        Assert.Equal("MZnew Backspace", File.ReadAllText(Path.Combine(root, name)));
        Assert.Equal("another copy", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
    }

    [Fact]
    public void Complete_bundle_replacement_preserves_settings_unrelated_files_and_previous_version()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        string? launched = null;
        WindowsUpdatePackage.Install(plan, path => launched = path);
        Assert.Equal(Path.Combine(root, "Backspace.exe"), launched);
        foreach (var f in plan.Files) Assert.Equal("MZnew " + f.Name, File.ReadAllText(Path.Combine(root, f.Name)));
        Assert.Equal("old Backspace.exe", File.ReadAllText(Path.Combine(plan.Work, "previous", "Backspace.exe")));
        Assert.Equal("credentials must remain byte-for-byte unchanged", File.ReadAllText(Path.Combine(root, "Backspace.config", "vault.bin")));
        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(root, "personal-notes.txt")));
        Assert.Equal("Installed", WindowsUpdateRuntime.ReadPlan(Path.Combine(plan.Work, "plan.json")).State);
    }

    [Fact]
    public void Plan_save_retries_a_temporary_windows_file_access_conflict()
    {
        PlatformTest.WindowsOnly("Windows file sharing conflicts");
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        var planPath = Path.Combine(plan.Work, "plan.json");
        var original = File.ReadAllText(planPath);
        plan.State = "Installing";
        var attempts = 0;
        var delays = new List<int>();

        WindowsUpdatePackage.SavePlan(plan,
            (source, destination, overwrite) =>
            {
                if (++attempts < 3)
                    throw new IOException("Synthetic sharing violation", unchecked((int)0x80070020));
                File.Move(source, destination, overwrite);
            }, delays.Add);

        Assert.Equal(3, attempts);
        Assert.Equal(new[] { 50, 100 }, delays);
        Assert.Equal("Installing", WindowsUpdateRuntime.ReadPlan(planPath).State);
        Assert.False(File.Exists(planPath + ".new"));
        Assert.NotEqual(original, File.ReadAllText(planPath));
    }

    [Fact]
    public void Plan_save_keeps_the_old_record_and_staged_copy_when_access_stays_blocked()
    {
        PlatformTest.WindowsOnly("Windows updates");
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        var planPath = Path.Combine(plan.Work, "plan.json");
        var original = File.ReadAllText(planPath);
        plan.State = "RolledBack";
        var staged = JsonSerializer.Serialize(plan);
        var attempts = 0;

        // Blocked for a long time: it keeps trying (U135) until stopped.
        Assert.Throws<OperationCanceledException>(() => WindowsUpdatePackage.SavePlan(plan,
            (_, _, _) =>
            {
                attempts++;
                throw new IOException("Synthetic sharing violation", unchecked((int)0x80070020));
            }, _ => { if (attempts == 40) throw new OperationCanceledException(); }));

        Assert.Equal(40, attempts);
        Assert.Equal(original, File.ReadAllText(planPath));
        Assert.Equal(staged, File.ReadAllText(planPath + ".new"));
    }

    [Theory]
    // Two moves for each of the bundle's four files (Backspace.exe, restic.exe,
    // rclone.exe and a new library): every step.
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public void Failure_after_every_replacement_step_restores_the_complete_previous_bundle(int failAfter)
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        bool launched = false;
        Assert.Throws<IOException>(() => WindowsUpdatePackage.Install(plan, _ => launched = true,
            n => { if (n == failAfter) throw new IOException("Injected disk failure"); }));
        Assert.False(launched);
        foreach (var name in new[] { "Backspace.exe", "restic.exe", "rclone.exe" })
            Assert.Equal("old " + name, File.ReadAllText(Path.Combine(root, name)));
        Assert.False(File.Exists(Path.Combine(root, "new-library.dll")));
        Assert.Equal("unrelated", File.ReadAllText(Path.Combine(root, "personal-notes.txt")));
        Assert.Equal("RolledBack", plan.State);
    }

    /// <summary>U329 (owner, 6 December 2026): an update whose every file is in
    /// place worked; failing to note it afterwards must not undo it.</summary>
    [Fact]
    public void An_update_whose_record_cannot_be_saved_after_every_file_is_in_place_is_kept()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        // The last move done, the update's folder disappears: its record can't be written.
        WindowsUpdatePackage.Install(plan, _ => { }, n => { if (n == 8) Directory.Delete(plan.Work, true); });
        foreach (var name in new[] { "Backspace.exe", "restic.exe", "rclone.exe" })
            Assert.Equal("MZnew " + name, File.ReadAllText(Path.Combine(root, name)));
        Assert.True(File.Exists(Path.Combine(root, "new-library.dll")));
        Assert.Equal("Installed", plan.State);
    }

    /// <summary>U329: a sync client's file refused for a moment (its provider
    /// busy or restarting) is retried like a file another program holds; a
    /// corrupt or unsupported one is not.</summary>
    [Fact]
    public void A_cloud_file_busy_for_a_moment_is_retried()
    {
        if (!OperatingSystem.IsWindows()) return;
        static IOException Win32(int code) => new("Injected", unchecked((int)0x80070000) | code);
        foreach (var busy in new[] { 362, 388, 391, 393, 397, 404, 426 })
            Assert.True(FileReplacementErrors.CanRetry(Win32(busy)), busy.ToString());
        foreach (var not in new[] { 2, 3, 363, 376, 379, 1176 })
            Assert.False(FileReplacementErrors.CanRetry(Win32(not)), not.ToString());
    }

    [Fact]
    public void Failed_launch_restores_old_files_and_later_recovery_cannot_overwrite_a_newer_installation()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        Assert.Throws<IOException>(() => WindowsUpdatePackage.Install(plan, _ => throw new IOException("Cannot launch")));
        Assert.Equal("old Backspace.exe", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
        WindowsUpdatePackage.Install(plan, _ => { });
        File.WriteAllText(Path.Combine(root, "Backspace.exe"), "a later application version");
        Assert.Throws<IOException>(() => WindowsUpdatePackage.RollBack(plan));
        Assert.Equal("a later application version", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
    }

    [Fact]
    public void Modified_staging_file_is_rejected_before_any_installed_file_moves()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        File.WriteAllText(Path.Combine(plan.Work, "incoming", "restic.exe"), "changed after verification");
        Assert.Throws<InvalidDataException>(() => WindowsUpdatePackage.Install(plan, _ => Assert.Fail("Must not launch")));
        Assert.Equal("old Backspace.exe", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
        Assert.Equal("old restic.exe", File.ReadAllText(Path.Combine(root, "restic.exe")));
    }

    [Fact]
    public void A_saved_interrupted_install_can_be_rolled_back_without_configuration_changes()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        plan.PreviouslyPresent = plan.Files.Where(f => File.Exists(Path.Combine(root, f.Name))).Select(f => f.Name).ToList();
        plan.State = "Installing"; WindowsUpdatePackage.SavePlan(plan);
        Directory.CreateDirectory(Path.Combine(plan.Work, "previous"));
        File.Move(Path.Combine(root, "Backspace.exe"), Path.Combine(plan.Work, "previous", "Backspace.exe"));
        File.Move(Path.Combine(plan.Work, "incoming", "Backspace.exe"), Path.Combine(root, "Backspace.exe"));
        // Stop between moving the next old file and installing its replacement.
        File.Move(Path.Combine(root, "restic.exe"), Path.Combine(plan.Work, "previous", "restic.exe"));
        var recovered = WindowsUpdateRuntime.ReadPlan(Path.Combine(plan.Work, "plan.json"));
        WindowsUpdatePackage.RollBack(recovered);
        Assert.Equal("old Backspace.exe", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
        Assert.Equal("old restic.exe", File.ReadAllText(Path.Combine(root, "restic.exe")));
        Assert.Equal("credentials must remain byte-for-byte unchanged", File.ReadAllText(Path.Combine(root, "Backspace.config", "vault.bin")));
    }

    [Fact]
    public async Task A_truncated_or_wrong_hash_download_never_replaces_the_app()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var exe = Path.Combine(root, "Backspace.exe");
        File.WriteAllText(exe, "old application");
        foreach (var size in new[] { 20L, 3L })
        {
            using var http = new HttpClient(new ReplyHandler("bad"));
            var release = ParseWindows(ReleaseJson(size: size), new Version(1, 0))!;
            await Assert.ThrowsAsync<InvalidDataException>(() => WindowsUpdatePackage.DownloadAsync(http, release, exe, null, default));
            Assert.Equal("old application", File.ReadAllText(exe));
            Assert.Empty(Directory.GetDirectories(WindowsUpdateRuntime.UpdatesFolder(root)));
        }
    }

    /// <summary>U218 (owner, 12 November 2026): "we should only ever have
    /// Backspace.exe and Backspace.config. No clutter, even temporarily."
    /// A whole update, with the gate held and its recovery launcher written,
    /// leaves nothing else beside the app.</summary>
    [Fact]
    public void An_update_leaves_only_the_app_and_Backspace_config_beside_it()
    {
        PlatformTest.WindowsOnly("Windows updates");
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var plan = Prepare(root);
        File.Delete(Path.Combine(root, "personal-notes.txt"));
        using (var gate = WindowsUpdateRuntime.AcquireShared(root, TimeSpan.Zero))
        {
            Assert.NotNull(gate);
            WindowsUpdateRuntime.WriteRecoveryLauncher(plan);
            WindowsUpdatePackage.Install(plan, _ => { });
            WindowsUpdateRuntime.WriteResult(root, "Updated.", true);
            Assert.Equal(new[] { "Backspace.config" }, Directory.GetDirectories(root).Select(Path.GetFileName));
            Assert.Equal(new[] { "Backspace.exe", "new-library.dll", "rclone.exe", "restic.exe" }, Directory.GetFiles(root).Select(Path.GetFileName).Order());
        }
        // U319: what stands in the way is named, not "cannot write to its folder".
        var exe = Path.Combine(root, "Backspace.exe");
        Assert.Null(WindowsUpdateRuntime.WhyNotReplaceable(root, exe));
        File.SetAttributes(exe, File.GetAttributes(exe) | FileAttributes.ReadOnly);
        try { Assert.Equal("Backspace.exe is read-only", WindowsUpdateRuntime.WhyNotReplaceable(root, exe)); }
        finally { File.SetAttributes(exe, File.GetAttributes(exe) & ~FileAttributes.ReadOnly); }
        Assert.StartsWith("Windows doesn't let this account add files there (error ", WindowsUpdateRuntime.WhyNotReplaceable(Path.Combine(root, "missing"), exe));

    }

    [Fact]
    public void Runtime_gate_protects_active_readers_and_reopens_after_they_exit()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var first = WindowsUpdateRuntime.AcquireShared(root, TimeSpan.Zero);
        var second = WindowsUpdateRuntime.AcquireShared(root, TimeSpan.Zero);
        Assert.NotNull(first); Assert.NotNull(second); Assert.Null(WindowsUpdateRuntime.TryExclusive(root, TimeSpan.Zero));
        first!.Dispose(); Assert.Null(WindowsUpdateRuntime.TryExclusive(root, TimeSpan.Zero)); second!.Dispose();
        using var writer = WindowsUpdateRuntime.TryExclusive(root); Assert.NotNull(writer);
        Assert.Throws<IOException>(() => WindowsUpdateRuntime.AcquireShared(root, TimeSpan.Zero));
    }

    /// <summary>U434: Windows started the service again between its stop and
    /// the update taking the program, and the update gave up.</summary>
    [Fact]
    public void A_service_that_comes_back_is_stopped_again_before_an_update()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var service = WindowsUpdateRuntime.AcquireShared(root, TimeSpan.Zero);
        var stops = 0;
        using (var gate = WindowsUpdateRuntime.StopAndTakeAlone(root, () => { if (++stops == 3) { service!.Dispose(); } }, TimeSpan.Zero))
            Assert.NotNull(gate);
        Assert.Equal(3, stops);
    }

    [Fact]
    public void An_update_gives_up_on_a_program_that_never_leaves()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        using var other = WindowsUpdateRuntime.AcquireShared(root, TimeSpan.Zero);
        var stops = 0;
        Assert.Null(WindowsUpdateRuntime.StopAndTakeAlone(root, () => stops++, TimeSpan.Zero));
        Assert.Equal(5, stops);
        Assert.Null(WindowsUpdateRuntime.StopAndTakeAlone(root, null, TimeSpan.Zero)); // no service: one look
    }

    [Fact]
    public void Update_folders_marked_read_only_are_removed()
    {
        PlatformTest.WindowsOnly("folders marked read-only");
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        foreach (var folder in Directory.GetDirectories(plan.Work, "*", SearchOption.AllDirectories).Append(plan.Work))
            new DirectoryInfo(folder).Attributes |= FileAttributes.ReadOnly;
        var errors = new System.Collections.Generic.List<Exception>();
        WindowsUpdatePackage.SafeRemoveWork(root, plan.Work, onFailure: errors.Add);
        Assert.Empty(errors); Assert.False(Directory.Exists(plan.Work));
        Assert.True(File.Exists(Path.Combine(root, "Backspace.exe")));
    }

    internal sealed class ReplyHandler(string response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) });
    }

    /// <summary>U218: a process that dies holding the gate (a crash, a power
    /// cut) leaves nothing stale: Windows releases its mutex and the update
    /// can go ahead at once. A lock file could not promise that.</summary>
    [Fact]
    public async Task A_process_killed_while_holding_the_gate_never_blocks_an_update()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var ready = Path.Combine(root, "ready");
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var script = "$m=[Threading.Mutex]::new($false," + Q(RuntimeGate.SlotName(root, 0)) + "); [void]$m.WaitOne(0); [IO.File]::WriteAllText("
            + Q(ready) + ",'ready'); Start-Sleep -Seconds 60";
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        using var child = Process.Start(start)!;
        for (var i = 0; i < 200 && !File.Exists(ready) && !child.HasExited; i++) await Task.Delay(50);
        Assert.True(File.Exists(ready), "The child did not take the gate.");
        Assert.Null(WindowsUpdateRuntime.TryExclusive(root, TimeSpan.Zero));
        child.Kill(); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        using (var writer = WindowsUpdateRuntime.TryExclusive(root)) Assert.NotNull(writer);
        // And nothing was written for it: the folder holds only the test's marker.
        Assert.Equal(new[] { "ready" }, Directory.GetFileSystemEntries(root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Another_real_process_prevents_replacement_until_it_exits()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var ready = Path.Combine(root, "ready"); var done = Path.Combine(root, "done");
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        // U218: another process owns a slot mutex, as Backspace does while it runs.
        var script = "$m=[Threading.Mutex]::new($false," + Q(RuntimeGate.SlotName(root, 0)) + "); [void]$m.WaitOne(0); try { [IO.File]::WriteAllText("
            + Q(ready) + ",'ready'); $end=[DateTime]::UtcNow.AddSeconds(20); while(-not [IO.File]::Exists("
            + Q(done) + ") -and [DateTime]::UtcNow -lt $end) { Start-Sleep -Milliseconds 50 } } finally { $m.ReleaseMutex(); $m.Dispose() }";
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        using var child = Process.Start(start)!;
        try
        {
            for (var i = 0; i < 100 && !File.Exists(ready) && !child.HasExited; i++) await Task.Delay(50);
            Assert.True(File.Exists(ready), "Owned child did not acquire the shared runtime lease.");
            Assert.Null(WindowsUpdateRuntime.TryExclusive(root, TimeSpan.Zero));
            Assert.False(child.HasExited);
        }
        finally { File.WriteAllText(done, "finish"); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25)); }
        Assert.Equal(0, child.ExitCode);
        using var writer = WindowsUpdateRuntime.TryExclusive(root); Assert.NotNull(writer);
    }

    /// <summary>U327 (the owner's copy, 5 December 2026): an update cut short
    /// left the new Backspace.exe, which the background service then ran; the
    /// next start put the previous one back under the running service, which
    /// failed to load what it hadn't loaded yet. The service now stops before
    /// the files are put back, and starts again after.</summary>
    [Fact]
    public void Startup_rollback_stops_the_background_service_first_and_starts_it_after()
    {
        PlatformTest.WindowsOnly("Windows update recovery");
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        WindowsUpdatePackage.Install(plan, _ => { });
        // Cut short before its last file was in place.
        File.Move(Path.Combine(root, "new-library.dll"), Path.Combine(plan.Work, "incoming", "new-library.dll"));
        plan.State = "Installing"; WindowsUpdatePackage.SavePlan(plan);
        var exe = Path.Combine(root, "Backspace.exe");
        var steps = new List<string>();
        WindowsUpdateRuntime.RecoveryServiceOverride = (
            r => { steps.Add("stop, the exe is " + File.ReadAllText(exe)); return "Backspace-test"; },
            name => steps.Add("start " + name + ", the exe is " + File.ReadAllText(exe)));
        WindowsUpdateRuntime.LaunchOverride = (path, _) => steps.Add("launch");
        try { Assert.True(WindowsUpdateRuntime.RecoverInterruptedBeforeStartup(root, [])); }
        finally { WindowsUpdateRuntime.RecoveryServiceOverride = null; WindowsUpdateRuntime.LaunchOverride = null; }
        Assert.Equal(new[] { "stop, the exe is MZnew Backspace.exe", "start Backspace-test, the exe is old Backspace.exe", "launch" }, steps);
        // Without an interrupted update: no service is touched.
        steps.Clear();
        WindowsUpdateRuntime.RecoveryServiceOverride = (r => { steps.Add("stop"); return null; }, _ => steps.Add("start"));
        try { Assert.False(WindowsUpdateRuntime.RecoverInterruptedBeforeStartup(root, [])); }
        finally { WindowsUpdateRuntime.RecoveryServiceOverride = null; }
        Assert.Empty(steps);
    }

    /// <summary>U463: the record of an update cut off by a power cut, or not
    /// this copy's, ended every start of Backspace.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("\0\0\0\0")]
    [InlineData("{\"State\":\"Installing\"}")]
    public void A_damaged_update_record_never_keeps_Backspace_from_starting(string contents)
    {
        PlatformTest.WindowsOnly("Windows update recovery");
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        var record = Path.Combine(plan.Work, "plan.json");
        File.WriteAllText(record, contents);
        Assert.False(WindowsUpdateRuntime.RecoverInterruptedBeforeStartup(root, []));
        Assert.Equal(contents, File.ReadAllText(record));
        Assert.Equal("old Backspace.exe", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
    }

    /// <summary>U329 (the owner's copy, 5 December 2026): the update to 1.1.91
    /// put every file in place but its record stayed unfinished (undoing it in
    /// Dropbox failed too); 1.1.91 ran the backups, and the next start put
    /// 1.1.89 back. An update whose files are all in place is finished instead.</summary>
    [Fact]
    public void Startup_finishes_an_update_whose_files_are_all_in_place_instead_of_undoing_it()
    {
        PlatformTest.WindowsOnly("Windows update recovery");
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        WindowsUpdatePackage.Install(plan, _ => { });
        plan.State = "Installing"; WindowsUpdatePackage.SavePlan(plan); // its record left unfinished
        var steps = new List<string>();
        WindowsUpdateRuntime.RecoveryServiceOverride = (r => { steps.Add("stop"); return "Backspace-test"; }, _ => steps.Add("start"));
        WindowsUpdateRuntime.LaunchOverride = (_, _) => steps.Add("launch");
        try { Assert.False(WindowsUpdateRuntime.RecoverInterruptedBeforeStartup(root, [])); } // starts on
        finally { WindowsUpdateRuntime.RecoveryServiceOverride = null; WindowsUpdateRuntime.LaunchOverride = null; }
        Assert.Empty(steps);
        Assert.Equal("MZnew Backspace.exe", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
        Assert.Equal("MZnew new-library.dll", File.ReadAllText(Path.Combine(root, "new-library.dll")));
        Assert.Equal("Installed", WindowsUpdateRuntime.ReadPlan(Path.Combine(plan.Work, "plan.json")).State);
        Assert.Contains("Updated to Backspace 99.0.0", File.ReadAllText(Path.Combine(WindowsUpdateRuntime.UpdatesFolder(root), "result.json")));
        // One file missing is the case undone, as before (the test above).
    }

    [Fact]
    public void Recovery_launcher_encodes_unicode_and_shell_metacharacters_as_data()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("café 日本 & ! % ' (app)"); var plan = Prepare(root);
        WindowsUpdateRuntime.WriteRecoveryLauncher(plan);
        var script = File.ReadAllText(Path.Combine(plan.Work, "Recover Backspace.cmd"));
        Assert.All(script, c => Assert.True(c < 128));
        var encoded = script.Split("-EncodedCommand ")[1].Split('\r')[0];
        var command = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
        Assert.Contains(root.Replace("'", "''"), command);
        Assert.Contains("--recover-update", command);
    }

    [Fact]
    public void Recovery_runner_survives_replacement_and_rollback_without_being_moved()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        var original = File.ReadAllBytes(Path.Combine(root, plan.ExeName));
        WindowsUpdateRuntime.WriteRecoveryLauncher(plan);
        var runner = Path.Combine(plan.Work, "recovery-runner.exe");
        Assert.Equal(original, File.ReadAllBytes(runner));
        WindowsUpdatePackage.Install(plan, _ => { });
        Assert.NotEqual(original, File.ReadAllBytes(Path.Combine(root, plan.ExeName)));
        Assert.Equal(original, File.ReadAllBytes(runner));
        WindowsUpdatePackage.RollBack(plan);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(root, plan.ExeName)));
        Assert.Equal(original, File.ReadAllBytes(runner));
    }

    /// <summary>U431: an update moves prepared, installing, then installed or
    /// put back, by the names every version saves; nothing else.</summary>
    [Fact]
    public void An_update_moves_only_as_its_lifecycle_allows_and_keeps_its_saved_names()
    {
        var all = Enum.GetValues<UpdatePlanState>();
        Assert.Equal(["Prepared", "Installing", "Installed", "RolledBack"], all.Select(UpdatePlanStates.Name));
        foreach (var state in all) Assert.Equal(state, UpdatePlanStates.Parse(UpdatePlanStates.Name(state)));
        Assert.Null(UpdatePlanStates.Parse("installed"));
        var allowed = new HashSet<(UpdatePlanState, UpdatePlanState)>
        {
            (UpdatePlanState.Prepared, UpdatePlanState.Installing), (UpdatePlanState.Installing, UpdatePlanState.Installed),
            (UpdatePlanState.Installing, UpdatePlanState.RolledBack), (UpdatePlanState.Installed, UpdatePlanState.RolledBack),
            (UpdatePlanState.RolledBack, UpdatePlanState.Installing),
        };
        foreach (var from in all)
            foreach (var to in all)
                Assert.Equal(from == to || allowed.Contains((from, to)), UpdatePlanStates.Refusal(UpdatePlanStates.Name(from), to) is null);
        // A record no version wrote moves nowhere.
        Assert.NotNull(UpdatePlanStates.Refusal("Unknown", UpdatePlanState.Installing));
        Assert.True(UpdatePlanStates.HasEnded("Installed") && UpdatePlanStates.HasEnded("RolledBack"));
        Assert.False(UpdatePlanStates.HasEnded("Installing") || UpdatePlanStates.HasEnded("Prepared") || UpdatePlanStates.HasEnded(null));
    }

    [Fact]
    public void An_installed_update_is_never_installed_again_and_no_file_moves_for_it()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        WindowsUpdatePackage.Install(plan, _ => { });
        Assert.Equal(UpdatePlanState.Installed, plan.Is);
        var installed = File.ReadAllBytes(Path.Combine(root, plan.ExeName));
        Assert.ThrowsAny<Exception>(() => WindowsUpdatePackage.Install(plan, _ => throw new InvalidOperationException("must not launch")));
        Assert.Equal(installed, File.ReadAllBytes(Path.Combine(root, plan.ExeName)));
        Assert.Equal(UpdatePlanState.Installed, WindowsUpdateRuntime.ReadPlan(Path.Combine(plan.Work, "plan.json")).Is);
    }

    [Fact]
    public void Preparing_recovery_again_preserves_a_matching_runner_and_rejects_a_changed_one()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        var original = File.ReadAllBytes(Path.Combine(root, plan.ExeName));
        WindowsUpdateRuntime.WriteRecoveryLauncher(plan);
        WindowsUpdateRuntime.WriteRecoveryLauncher(plan);
        var runner = Path.Combine(plan.Work, "recovery-runner.exe");
        Assert.Equal(original, File.ReadAllBytes(runner));
        File.WriteAllText(runner, "changed recovery fixture");
        Assert.Throws<IOException>(() => WindowsUpdateRuntime.WriteRecoveryLauncher(plan));
        Assert.Equal("changed recovery fixture", File.ReadAllText(runner));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(root, plan.ExeName)));
        Assert.Empty(Directory.GetFiles(plan.Work, "recovery-*.tmp"));
    }

    [Fact]
    public void Recovery_does_not_discard_a_modified_new_library()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        WindowsUpdatePackage.Install(plan, _ => { });
        File.WriteAllText(Path.Combine(root, "new-library.dll"), "later change");
        Assert.Throws<IOException>(() => WindowsUpdatePackage.RollBack(plan));
        Assert.Equal("later change", File.ReadAllText(Path.Combine(root, "new-library.dll")));
        Assert.Equal("MZnew Backspace.exe", File.ReadAllText(Path.Combine(root, "Backspace.exe")));
    }

    [Fact]
    public void Cleanup_keeps_the_latest_recovery_and_never_removes_unknown_or_unfinished_work()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var old = Prepare(root);
        WindowsUpdateRuntime.WriteRecoveryLauncher(old); WindowsUpdatePackage.Install(old, _ => { });
        var unfinished = WindowsUpdatePackage.CreateWorkDirectory(root);
        WindowsUpdatePackage.SavePlan(new WindowsUpdatePackage.Plan { Root = root, Work = unfinished, State = "Installing" });
        var unknown = Path.Combine(WindowsUpdateRuntime.UpdatesFolder(root), "personal-files"); Directory.CreateDirectory(unknown);
        File.WriteAllText(Path.Combine(unknown, "keep.txt"), "keep");
        var current = Prepare(root); WindowsUpdateRuntime.WriteRecoveryLauncher(current);
        WindowsUpdatePackage.Install(current, _ => { });
        var cleanupErrors = new System.Collections.Generic.List<Exception>();
        WindowsUpdateRuntime.PruneOlderCompletedUpdates(current, cleanupErrors.Add);
        Assert.False(Directory.Exists(old.Work), string.Join("\n", cleanupErrors));
        Assert.True(File.Exists(Path.Combine(current.Work, "previous", "Backspace.exe")));
        Assert.False(File.Exists(Path.Combine(current.Work, "download.zip")));
        Assert.True(Directory.Exists(unfinished)); Assert.Equal("keep", File.ReadAllText(Path.Combine(unknown, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(current.Work, "Recover Backspace.cmd")));
        // U218: nothing beside the app but the app and Backspace.config.
        Assert.Equal(new[] { "Backspace.config" }, Directory.GetDirectories(root).Select(Path.GetFileName));
    }

    /// <summary>U389 (owner, 12 December 2026): Backspace.config\updates held
    /// 273 MB after a successful update: two downloads of 1.1.97 never
    /// installed (each twice: the download and its staged copy), the previous
    /// program twice (kept for recovery, and the copy recovery runs from), and
    /// an empty folder. What can still be used stays; the rest goes.</summary>
    [Fact]
    public void Updates_keep_only_what_can_still_be_used()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var current = Prepare(root);
        WindowsUpdateRuntime.WriteRecoveryLauncher(current);
        WindowsUpdatePackage.Install(current, _ => { });
        var runner = Path.Combine(current.Work, WindowsUpdateRuntime.RecoveryRunnerName);
        var previous = Path.Combine(current.Work, "previous", "Backspace.exe");
        Assert.True(File.Exists(runner)); Assert.True(File.Exists(Path.Combine(current.Work, "download.zip")));

        WindowsUpdatePackage.Plan Prepared(string version)
        {
            var work = WindowsUpdatePackage.CreateWorkDirectory(root);
            File.WriteAllText(Path.Combine(work, "download.exe"), "MZ downloaded " + version);
            Directory.CreateDirectory(Path.Combine(work, "incoming"));
            File.WriteAllText(Path.Combine(work, "incoming", "Backspace.exe"), "MZ downloaded " + version);
            var plan = new WindowsUpdatePackage.Plan { Root = root, Work = work, Version = version };
            WindowsUpdatePackage.SavePlan(plan);
            return plan;
        }
        var older = Prepared("1.1.97");
        var same = Prepared("99.0.0");
        var newer = Prepared("99.0.1");
        var unfinished = WindowsUpdatePackage.CreateWorkDirectory(root);
        WindowsUpdatePackage.SavePlan(new WindowsUpdatePackage.Plan { Root = root, Work = unfinished, Version = "98.0.0", State = "Installing" });
        // Folders an attempt left before writing its record: an old empty one,
        // a recent empty one, and an old one holding a file.
        var emptyOld = WindowsUpdatePackage.CreateWorkDirectory(root);
        Directory.CreateDirectory(Path.Combine(emptyOld, "incoming")); Directory.CreateDirectory(Path.Combine(emptyOld, "previous"));
        Directory.SetLastWriteTimeUtc(emptyOld, DateTime.UtcNow.AddDays(-20));
        var emptyRecent = WindowsUpdatePackage.CreateWorkDirectory(root);
        // And one a power loss cut the download of (U463).
        var cutDownload = WindowsUpdatePackage.CreateWorkDirectory(root);
        File.WriteAllText(Path.Combine(cutDownload, "download.exe"), "part");
        Directory.SetLastWriteTimeUtc(cutDownload, DateTime.UtcNow.AddDays(-20));
        var downloading = WindowsUpdatePackage.CreateWorkDirectory(root);
        File.WriteAllText(Path.Combine(downloading, "download.exe"), "part");
        var withFile = WindowsUpdatePackage.CreateWorkDirectory(root);
        File.WriteAllText(Path.Combine(withFile, "partial.exe"), "part");
        Directory.SetLastWriteTimeUtc(withFile, DateTime.UtcNow.AddDays(-20));
        var unknown = Path.Combine(WindowsUpdateRuntime.UpdatesFolder(root), "personal-files"); Directory.CreateDirectory(unknown);

        var errors = new List<Exception>();
        WindowsUpdateRuntime.TidyUpdates(root, new Version(99, 0, 0), errors.Add);

        Assert.Empty(errors);
        Assert.False(Directory.Exists(older.Work)); Assert.False(Directory.Exists(same.Work)); Assert.False(Directory.Exists(emptyOld));
        Assert.False(Directory.Exists(cutDownload)); Assert.True(Directory.Exists(downloading));
        Assert.True(Directory.Exists(newer.Work)); Assert.True(Directory.Exists(unfinished)); Assert.True(Directory.Exists(emptyRecent));
        Assert.True(File.Exists(Path.Combine(withFile, "partial.exe"))); Assert.True(Directory.Exists(unknown));
        // The installed update keeps the previous program once, its record and launcher.
        Assert.Equal("old Backspace.exe", File.ReadAllText(previous));
        Assert.False(File.Exists(Path.Combine(current.Work, "download.zip")));
        Assert.True(File.Exists(Path.Combine(current.Work, "plan.json")));
        // "Recover Backspace" is Windows'; Linux and macOS roll back a failed start themselves.
        if (!OperatingSystem.IsWindows()) return;
        Assert.False(File.Exists(runner));
        var script = File.ReadAllText(Path.Combine(current.Work, "Recover Backspace.cmd"));
        var command = Encoding.Unicode.GetString(Convert.FromBase64String(script.Split("-EncodedCommand ")[1].Split('\r')[0]));
        // Recovery makes its copy again from the previous program, before running it.
        var copy = command.IndexOf("Copy-Item -LiteralPath '" + previous.Replace("'", "''") + "' -Destination '" + runner.Replace("'", "''") + "'", StringComparison.Ordinal);
        Assert.True(copy > 0, command);
        Assert.True(copy < command.IndexOf("[BackspaceRecovery]::Run('" + runner.Replace("'", "''") + "'", StringComparison.Ordinal));
        // Twice is the same as once.
        WindowsUpdateRuntime.TidyUpdates(root, new Version(99, 0, 0), errors.Add);
        Assert.Empty(errors); Assert.Equal("old Backspace.exe", File.ReadAllText(previous)); Assert.True(Directory.Exists(newer.Work));
    }

    /// <summary>The copy recovery runs from is removed only when it is the
    /// previous program byte for byte; a different one stays.</summary>
    /// <summary>U388: quitting to show another language starts Backspace
    /// again, once, with nothing installed; an ordinary quit starts nothing.</summary>
    [Fact]
    public void Quitting_to_restart_starts_Backspace_again_once()
    {
        var started = new List<string>();
        WindowsUpdateRuntime.LaunchOverride = (exe, _) => started.Add(exe);
        try
        {
            WindowsUpdateRuntime.ApplyPendingAfterExit(enginesStopped: true);
            Assert.Empty(started);
            WindowsUpdateRuntime.RestartAfterExit = true;
            WindowsUpdateRuntime.ApplyPendingAfterExit(enginesStopped: true);
            // macOS starts Backspace.app; a test host outside one has nothing to start.
            Assert.Equal(WindowsUpdateRuntime.ProgramPath is { } program ? new[] { program } : Array.Empty<string>(), started);
            var once = started.Count;
            WindowsUpdateRuntime.ApplyPendingAfterExit(enginesStopped: true);
            Assert.Equal(once, started.Count);
        }
        finally { WindowsUpdateRuntime.LaunchOverride = null; WindowsUpdateRuntime.RestartAfterExit = false; }
    }

    [Fact]
    public void A_recovery_copy_that_differs_from_the_previous_program_is_kept()
    {
        PlatformTest.WindowsOnly("Windows update recovery");
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var plan = Prepare(root);
        WindowsUpdateRuntime.WriteRecoveryLauncher(plan);
        WindowsUpdatePackage.Install(plan, _ => { });
        var runner = Path.Combine(plan.Work, WindowsUpdateRuntime.RecoveryRunnerName);
        File.WriteAllText(runner, "old Backspace.exE");
        WindowsUpdateRuntime.TidyUpdates(root, new Version(99, 0, 0));
        Assert.Equal("old Backspace.exE", File.ReadAllText(runner));
    }

    /// <summary>"Recover Backspace" still works once its copy is gone: it makes
    /// the copy again from the previous program and runs it (Windows: the
    /// launcher itself is run).</summary>
    [Fact]
    public void Recovery_after_tidying_makes_its_copy_again_from_the_previous_program()
    {
        PlatformTest.WindowsOnly("Windows update recovery");
        using var ws = new TempWorkspace(); var root = ws.Sub("app");
        var plan = Prepare(root);
        WindowsUpdateRuntime.WriteRecoveryLauncher(plan);
        WindowsUpdatePackage.Install(plan, _ => { });
        WindowsUpdateRuntime.TidyUpdates(root, new Version(99, 0, 0));
        var runner = Path.Combine(plan.Work, WindowsUpdateRuntime.RecoveryRunnerName);
        Assert.False(File.Exists(runner));
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add("/c"); start.ArgumentList.Add(Path.Combine(plan.Work, "Recover Backspace.cmd"));
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        _ = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000));
        // The test's "previous program" is not a real one, so running it fails;
        // the copy it was run from is the previous program again.
        Assert.Equal("old Backspace.exe", File.ReadAllText(runner));
        Assert.NotEqual(0, process.ExitCode);
        Assert.DoesNotContain("Copy-Item", error.Result);
    }

    [Fact]
    public async System.Threading.Tasks.Task Owned_update_cleanup_retries_a_real_temporary_sharing_lock()
    {
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        using var held = new FileStream(Path.Combine(plan.Work, "download.zip"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = System.Threading.Tasks.Task.Run(async () => { await System.Threading.Tasks.Task.Delay(150); held.Dispose(); });
        var errors = new System.Collections.Generic.List<Exception>();
        WindowsUpdatePackage.SafeRemoveWork(root, plan.Work, onFailure: errors.Add);
        await release;
        Assert.Empty(errors); Assert.False(Directory.Exists(plan.Work));
    }

    [Fact]
    public void Owned_update_cleanup_retains_a_persistently_locked_file_and_reports_the_failure()
    {
        PlatformTest.WindowsOnly("Windows updates");
        using var ws = new TempWorkspace(); var root = ws.Sub("app"); var plan = Prepare(root);
        var path = Path.Combine(plan.Work, "download.zip");
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var errors = new System.Collections.Generic.List<Exception>();
        WindowsUpdatePackage.SafeRemoveWork(root, plan.Work, onFailure: errors.Add);
        Assert.Single(errors); Assert.IsAssignableFrom<IOException>(errors[0]); Assert.True(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(root, "Backspace.exe")));
    }

    private sealed class DownloadHandler(System.Net.HttpStatusCode github) : System.Net.Http.HttpMessageHandler
    {
        public System.Collections.Generic.List<string> Requests { get; } = new();
        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.Host + " " + string.Join(",", request.Headers.Accept));
            var status = request.RequestUri.Host == "github.com" ? github : System.Net.HttpStatusCode.OK;
            return System.Threading.Tasks.Task.FromResult(new System.Net.Http.HttpResponseMessage(status) { Content = new System.Net.Http.ByteArrayContent(new byte[] { 1, 2, 3 }) });
        }
    }

    private static string WithApiUrl(string json, string api) => json.Replace("\"browser_download_url\"", "\"url\":\"" + api + "\",\"browser_download_url\"");

    /// <summary>8 November 2026: github.com answered 504 for the release file
    /// while GitHub's API served it. The updater falls back to the API; a
    /// client error (404) does not, and the API link must be this repository's.</summary>
    [Fact]
    public async System.Threading.Tasks.Task A_server_error_on_github_com_falls_back_to_the_API_asset()
    {
        var api = "https://api.github.com/repos/backspace-backup/backspace/releases/assets/123";
        var release = ParseWindows(WithApiUrl(ReleaseJson(), api), new Version(1, 0))!;
        Assert.Equal(api, release.ApiAssetUrl);

        var gateway = new DownloadHandler(System.Net.HttpStatusCode.GatewayTimeout);
        using (var response = await WindowsUpdatePackage.GetAssetAsync(new System.Net.Http.HttpClient(gateway), release, TestContext.Current.CancellationToken))
            Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(new[] { "github.com ", "api.github.com application/octet-stream" }, gateway.Requests);

        var missing = new DownloadHandler(System.Net.HttpStatusCode.NotFound);
        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => WindowsUpdatePackage.GetAssetAsync(new System.Net.Http.HttpClient(missing), release, TestContext.Current.CancellationToken));
        Assert.Single(missing.Requests);

        Assert.Null(ParseWindows(WithApiUrl(ReleaseJson(), "https://api.github.com/repos/someone/else/releases/assets/1"), new Version(1, 0))!.ApiAssetUrl);
        Assert.Null(ParseWindows(ReleaseJson(), new Version(1, 0))!.ApiAssetUrl);
    }

    /// <summary>U319: a file or folder kept by OneDrive or Dropbox (a cloud
    /// placeholder, a reparse point but no link) is accepted wherever it is seen
    /// as one; a junction is still refused, with its own reason.</summary>
    [Fact]
    public void A_folder_kept_by_OneDrive_or_Dropbox_can_be_updated_but_a_junction_cannot()
    {
        PlatformTest.WindowsOnly("Windows reparse points");
        var root = Path.Combine(AppContext.BaseDirectory, "u319-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "target"));
        try
        {
            var link = Path.Combine(root, "link");
            using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(root, "target")}\"") { CreateNoWindow = true, UseShellExecute = false })!)
                mklink.WaitForExit();
            Assert.Equal(0xA0000003u, WindowsUpdatePackage.ReparseTag(link)); // a mount point (junction)
            var refused = Assert.Throws<IOException>(() => WindowsUpdatePackage.RejectReparse(link));
            Assert.StartsWith("Automatic updates cannot replace linked", refused.Message);
            // A plain folder: no tag, accepted.
            Assert.Null(WindowsUpdatePackage.ReparseTag(Path.Combine(root, "target")));
            WindowsUpdatePackage.RejectReparse(Path.Combine(root, "target"));
        }
        finally
        {
            // The junction itself first: a recursive delete refuses it.
            if (Directory.Exists(Path.Combine(root, "link"))) Directory.Delete(Path.Combine(root, "link"));
            // A sync client watching the build folder (Dropbox here) can hold
            // the new folder open for a moment: the cleanup waits for it,
            // and a folder still held is left for the next build to drop.
            for (var attempt = 0; Directory.Exists(root); attempt++)
            {
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) when (attempt < 50) { Thread.Sleep(100); }
                catch (IOException) { break; }
            }
        }

        // This checkout's own files when it sits in Dropbox or OneDrive (the
        // owner's): cloud placeholders, accepted. Elsewhere (CI) none is found.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "README.md"))) dir = dir.Parent;
        var readme = dir is null ? null : Path.Combine(dir.FullName, "README.md");
        if (readme is not null && (File.GetAttributes(readme) & FileAttributes.ReparsePoint) != 0)
        {
            Assert.True(WindowsUpdatePackage.IsCloudPlaceholder(readme), $"Tag {WindowsUpdatePackage.ReparseTag(readme):X8}");
            WindowsUpdatePackage.RejectReparse(readme);
            WindowsUpdatePackage.RejectReparse(dir!.FullName);
        }
    }
}
