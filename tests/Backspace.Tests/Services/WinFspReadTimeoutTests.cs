using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.WebDav;
using Backspace.Services.WinFsp;
using Fsp;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U167: WinFsp.Net does not expose the time a request may wait for
/// its answer; Backspace raises it through the volume parameters. Fails if a
/// WinFsp.Net update renames the field (the mount would then keep WinFsp's
/// 5-minute default and log a warning).</summary>
[SupportedOSPlatform("windows")]
public sealed class WinFspReadTimeoutTests
{
    private sealed class TwoNames : ISnapshotTreeProvider
    {
        private readonly SnapshotTree _tree = SnapshotTree.Build([
            new("README", false, 3000, System.DateTime.UtcNow), new("readme", false, 5000, System.DateTime.UtcNow), new("other.txt", false, 10, System.DateTime.UtcNow)]);
        private static WebDavEntry Entry(SnapshotTree.Node node) => new(node.Path, node.IsDirectory, node.SizeBytes, System.DateTime.UtcNow);
        public bool NamesDifferOnlyInCase => _tree.NamesDifferOnlyInCase;
        public Task<IReadOnlyList<WebDavEntry>?> ListAsync(string folder, CancellationToken ct) => Task.FromResult<IReadOnlyList<WebDavEntry>?>(_tree.Root.Children.Select(Entry).ToList());
        public Task<WebDavEntry?> StatAsync(string path, CancellationToken ct) => Task.FromResult(_tree.Find(path) is { } node ? Entry(node) : null);
        public Task<System.IO.Stream> OpenAsync(string path, CancellationToken ct)
            => Task.FromResult<System.IO.Stream>(new System.IO.MemoryStream(Enumerable.Repeat((byte)path[0], (int)_tree.Find(path)!.SizeBytes).ToArray(), false));
    }

    /// <summary>README and readme from a Linux backup: opening one gave the
    /// other's contents (U463).</summary>
    [Fact]
    public async Task Names_that_differ_only_in_case_open_as_themselves_on_the_mounted_drive()
    {
        if (!WinFspRuntimeDetector.IsInstalled() || !WinFspNativeLoader.EnsureRegistered())
            Assert.Skip("WinFsp is not installed on this machine.");
        await using var mount = new WinFspMountCoordinator(new TwoNames(), false);
        var result = await mount.MountAsync();
        if (!result.Succeeded) Assert.Skip("Could not mount here: " + result.Message);
        var drive = mount.DriveLetter + "\\";
        Assert.Equal(["README", "other.txt", "readme"], System.IO.Directory.GetFiles(drive).Select(f => System.IO.Path.GetFileName(f)!).Order(System.StringComparer.Ordinal));
        foreach (var (name, size) in new[] { ("README", 3000), ("readme", 5000), ("README", 3000) })
        {
            var bytes = System.IO.File.ReadAllBytes(drive + name);
            Assert.Equal(size, bytes.Length);
            Assert.All(bytes, b => Assert.Equal((byte)name[0], b));
        }
        // Any other spelling still opens one of them, and a name without a twin.
        Assert.True(System.IO.File.Exists(drive + "OTHER.TXT"));
    }

    [Fact]
    public void The_read_timeout_is_raised_to_WinFsps_maximum()
    {
        if (!WinFspRuntimeDetector.IsInstalled() || !WinFspNativeLoader.EnsureRegistered())
            Assert.Skip("WinFsp is not installed on this machine.");
        var host = new FileSystemHost(new WinFspSnapshotFs(new DirectorySnapshotTreeProvider(System.IO.Path.GetTempPath())));
        try
        {
            var field = typeof(FileSystemHost).GetField("_VolumeParams", BindingFlags.Instance | BindingFlags.NonPublic)!;
            uint Timeout() => (uint)field.FieldType.GetField("IrpTimeout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(field.GetValue(host))!;
            Assert.NotEqual(600_000u, Timeout());
            Assert.True(WinFspSnapshotFs.RaiseIrpTimeout(host));
            Assert.Equal(600_000u, Timeout());
        }
        finally { host.Dispose(); }
    }
}
