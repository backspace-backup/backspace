using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.Fuse;
using Backspace.Services.Platform.Unix;
using Backspace.Services.WebDav;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U333 (owner, 9 December 2026: "See how you could make this 10x
/// better on Mac"): the same 6,000 files in 330 folders, mounted again for
/// each set of FUSE-T options, walked cold and warm, with the calls libfuse
/// made counted. Linux runs the default once for comparison. The figures go
/// to the console and artifacts/scenarios/fuse-diagnostics/tuning.</summary>
public sealed class FuseTuningTests
{
    [Fact]
    public async Task Fuse_options_are_compared_on_a_6000_file_tree()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") Assert.Skip("Measured on GitHub's machines.");
        using var dog = FuseSnapshotFsTests.Watchdog("tuning", TimeSpan.FromMinutes(20));
        var library = await FuseSnapshotFsTests.FuseOrSkipAsync();
        using var ws = new TempWorkspace("fuse-tuning");
        var root = Path.Combine(ws.Root, "tree");
        for (var f = 0; f < 330; f++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, $"folder {f / 30:D2}", $"sub {f:D3}")).FullName;
            for (var i = 0; i < 6000 / 330 + (f < 6000 % 330 ? 1 : 0); i++) File.WriteAllText(Path.Combine(dir, $"file {i:D2}.txt"), "x");
        }
        var big = new byte[256 * 1024 * 1024];
        new Random(1).NextBytes(big);
        File.WriteAllBytes(Path.Combine(root, "big.bin"), big);
        var expected = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count();

        var report = new StringBuilder();
        var dir0 = Path.Combine(Backspace.Tests.Scenarios.ScenarioContext.ResolveArtifactsRoot(), "fuse-diagnostics", "tuning");
        Directory.CreateDirectory(dir0);
        void Note(string s) { report.AppendLine(s); Console.WriteLine("[tuning] " + s); File.WriteAllText(Path.Combine(dir0, "report.txt"), report.ToString()); }
        const string Ini = "/Library/Application Support/fuse-t/cfg/fuse-t.ini";
        void Debug(bool on) => UnixBackgroundService.Run("/usr/bin/sudo", ["-n", "/usr/bin/sed", "-i", "", "-e",
            on ? "s/^;*debug=.*/debug=true/" : "s/^debug=true/;debug=false/", Ini], TimeSpan.FromSeconds(20));

        var sets = OperatingSystem.IsMacOS()
            ? new (string Name, string? Extra, bool Debug)[]
            {
                // backend=smb aborted the test program (exit 134) on 9 December 2026: not tried again.
                // 9 December 2026: rwsize=1 MiB read 565-919 MiB/s against
                // 88-236 untuned, but E74 then saw one listing wait 191 ms
                // during a 40 MB/s download. Compare the sizes between.
                ("untuned", "", false),
                ("Backspace's tuning (" + FuseMount.MacTuning + ")", null, false),
                ("rwsize=131072,nonamedattr,noatime", "rwsize=131072,nonamedattr,noatime", false),
                ("rwsize=524288,nonamedattr,noatime", "rwsize=524288,nonamedattr,noatime", false),
                ("rwsize=1048576,nonamedattr,noatime", "rwsize=1048576,nonamedattr,noatime", false),
                ("untuned again (order check)", "", false),
                ("Backspace's tuning again (order check)", null, false),
            }
            : new (string, string?, bool)[] { ("default (Linux)", null, false) };
        // U333 (owner, 9 December 2026: "investigate macFUSE with FSKit"): the
        // macFUSE experiment workflow installs macFUSE and names its libfuse3;
        // the same tree is then mounted through macFUSE's FSKit backend.
        var macFuse = Environment.GetEnvironmentVariable("BACKSPACE_MACFUSE_LIB");
        if (OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(macFuse))
            sets = [.. sets.Take(2), ("macFUSE, FSKit backend", "backend=fskit", false),
                ("macFUSE, FSKit backend, again", "backend=fskit", false)];
        Note($"{(OperatingSystem.IsMacOS() ? "macOS, FUSE-T" : "Linux, libfuse")}: {expected} files; walk = Directory.EnumerateFiles over everything; calls = getattr/readdir/open/read/access");
        try
        {
            foreach (var (name, extra, debug) in sets)
            {
                if (name.StartsWith("macFUSE", StringComparison.Ordinal) && FuseLibrary.MacCandidatesOverride is null)
                {
                    FuseLibrary.MacCandidatesOverride = [macFuse!];
                    FuseLibrary.ForgetForTests();
                    library = FuseLibrary.TryLoad(out var why);
                    Note($"macFUSE's library {macFuse}: {(library is null ? "not usable: " + why : "loaded")}");
                    if (library is null) break;
                }
                if (OperatingSystem.IsMacOS()) Debug(debug);
                FuseMount.MacTuningOverride = extra;
                var folder = Directory.CreateDirectory(Path.Combine(ws.Root, "m-" + Math.Abs(name.GetHashCode()))).FullName;
                using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                FuseMount mount;
                var sw = Stopwatch.StartNew();
                try { mount = await FuseMount.MountAsync(library!, new DirectorySnapshotTreeProvider(root), folder, "Tuning", UnixSnapshotMountRegistry.IsMountPoint, cancel.Token); }
                catch (Exception ex) { Note($"{name}: did not mount ({ex.Message})"); continue; }
                var mounted = sw.Elapsed;
                try
                {
                    string Walk(out int count)
                    {
                        for (var i = 0; i < FuseMount.CallCounts.Length; i++) Interlocked.Exchange(ref FuseMount.CallCounts[i], 0);
                        var t = Stopwatch.StartNew();
                        count = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count();
                        return $"{t.Elapsed.TotalMilliseconds:F0} ms ({string.Join('/', FuseMount.CallCounts.Select(c => Interlocked.Read(ref c)))})";
                    }
                    var cold = Walk(out var n1);
                    var warm = Walk(out var n2);
                    var stats = Stopwatch.StartNew();
                    foreach (var f in Directory.EnumerateFiles(Path.Combine(folder, "folder 05"), "*", SearchOption.AllDirectories)) _ = new FileInfo(f).Length;
                    var statMs = stats.Elapsed.TotalMilliseconds;
                    var copy = Stopwatch.StartNew();
                    var slowest = 0.0;
                    var lister = Task.Run(async () =>
                    {
                        var listDir = Path.Combine(folder, "folder 07");
                        while (copy.IsRunning)
                        {
                            var t = Stopwatch.StartNew();
                            _ = Directory.GetFileSystemEntries(listDir).Length;
                            slowest = Math.Max(slowest, t.Elapsed.TotalMilliseconds);
                            await Task.Delay(10);
                        }
                    });
                    using (var src = File.OpenRead(Path.Combine(folder, "big.bin"))) await src.CopyToAsync(Stream.Null);
                    copy.Stop();
                    await lister;
                    var mbps = 256 / copy.Elapsed.TotalSeconds;
                    Note($"{name}: mount {mounted.TotalSeconds:F1} s; walk cold {cold}, warm {warm}; {n1}/{n2} files; sizes of 1 folder's ~550 files {statMs:F0} ms; 256 MiB read {mbps:F0} MiB/s, slowest listing meanwhile {slowest:F0} ms");
                    Assert.Equal(expected, n1);
                }
                finally { mount.Dispose(); }
            }
        }
        finally
        {
            FuseMount.MacTuningOverride = null;
            if (FuseLibrary.MacCandidatesOverride is not null) { FuseLibrary.MacCandidatesOverride = null; FuseLibrary.ForgetForTests(); }
            if (OperatingSystem.IsMacOS()) Debug(false);
        }
    }
}
