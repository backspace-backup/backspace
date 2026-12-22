using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Backspace.Services.WinFsp;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// Tests for the bundled-MSI detection + outcome shape on
/// <see cref="WinFspInstaller"/>. The actual <c>InstallAsync</c>
/// shells out to msiexec with UAC elevation and would prompt the
/// user, so we don't exercise the install itself from a test —
/// the end-to-end mount path is covered by E04 against the live
/// runtime. What we DO cover here:
///   • <c>BundledMsiPath</c> unpacks the installer from the program, again
///     whenever it is missing or not the same.
///   • When the MSI is absent, the installer returns a
///     <c>MissingBundle</c> outcome with a non-empty actionable
///     message (not just an exception).
/// </summary>
[SupportedOSPlatform("windows")]
public class WinFspInstallerTests
{
    [Fact]
    public void The_installer_is_unpacked_when_asked_for_and_put_right_when_changed()
    {
        var embedded = typeof(WinFspInstaller).Assembly.GetManifestResourceStream(WinFspInstaller.BundledMsiName);
        Assert.NotNull(embedded);
        var path = WinFspInstaller.BundledMsiPath();
        Assert.NotNull(path);
        Assert.EndsWith(WinFspInstaller.BundledMsiName, path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(embedded.Length, new FileInfo(path).Length);
        // It gets administrator rights: what another program put in its place never does (U438).
        File.WriteAllText(path, "not the installer");
        Assert.Equal(path, WinFspInstaller.BundledMsiPath());
        Assert.Equal(embedded.Length, new FileInfo(path).Length);
    }

    /// <summary>U390: the copies extracted from Backspace.exe live in this
    /// computer's folder, not the portable one; the copies earlier versions
    /// left (Backspace.config\winfsp, other versions' folders) go, and nothing
    /// else does.</summary>
    [Fact]
    public void Earlier_extracted_copies_go_and_nothing_else_does()
    {
        using var ws = new Backspace.Tests.TestHelpers.TempWorkspace();
        {
            var config = ws.Sub("Backspace.config"); var machine = Path.Combine(ws.Sub("machine"), "winfsp");
            var old = Path.Combine(config, "winfsp"); Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "winfsp-msil.dll"), "old"); File.WriteAllText(Path.Combine(old, "winfsp.msi"), "old");
            var current = Path.Combine(machine, "0123456789abcdef"); Directory.CreateDirectory(current);
            File.WriteAllText(Path.Combine(current, "winfsp-msil.dll"), "current");
            var other = Path.Combine(machine, "fedcba9876543210"); Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(other, "winfsp-msil.dll"), "other"); File.WriteAllText(Path.Combine(other, "winfsp.msi"), "other");
            var foreign = Path.Combine(machine, "notes"); Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign, "winfsp-msil.dll"), "not ours");
            var extra = Path.Combine(machine, "aaaaaaaaaaaaaaaa"); Directory.CreateDirectory(extra);
            File.WriteAllText(Path.Combine(extra, "winfsp-msil.dll"), "x"); File.WriteAllText(Path.Combine(extra, "keep.txt"), "someone's file");

            WinFspNativeLoader.RemoveOtherCopies(config, machine, "0123456789abcdef");

            Assert.False(Directory.Exists(old)); Assert.False(Directory.Exists(other));
            Assert.Equal("current", File.ReadAllText(Path.Combine(current, "winfsp-msil.dll")));
            Assert.Equal("not ours", File.ReadAllText(Path.Combine(foreign, "winfsp-msil.dll")));
            Assert.Equal("someone's file", File.ReadAllText(Path.Combine(extra, "keep.txt")));
            Assert.True(Directory.Exists(config));
            // A copy still loaded by another Backspace stays, for a later start.
            var busy = Path.Combine(machine, "bbbbbbbbbbbbbbbb"); Directory.CreateDirectory(busy);
            var held = Path.Combine(busy, "winfsp-msil.dll"); File.WriteAllText(held, "in use");
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
                WinFspNativeLoader.RemoveOtherCopies(config, machine, "0123456789abcdef");
            Assert.Equal("in use", File.ReadAllText(held));
            WinFspNativeLoader.RemoveOtherCopies(config, machine, "0123456789abcdef");
            Assert.False(Directory.Exists(busy));
        }
    }

    [Fact]
    public void Extracted_copies_are_in_this_computers_folder_not_the_portable_one()
    {
        Assert.StartsWith(Path.Combine(Backspace.Services.EngineWorkPaths.MachineRoot, "winfsp"), WinFspNativeLoader.ExtractRoot, StringComparison.OrdinalIgnoreCase);
        Assert.False(WinFspNativeLoader.ExtractRoot.StartsWith(Path.Combine(Backspace.Services.AppPaths.ConfigRoot, "winfsp"), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InstallAsync_ReturnsMissingBundle_WhenMsiAbsent()
    {
        // Never the real one here: it would ask for administrator approval.
        var outcome = await WinFspInstaller.InstallAsync(() => null, TestContext.Current.CancellationToken);
        Assert.Equal(InstallStatus.MissingBundle, outcome.Status);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Message),
            "Missing-bundle message must be non-empty so the UI can show something useful.");
        Assert.False(outcome.Succeeded);
    }
}
