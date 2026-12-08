using System.IO;
using System.Runtime.Versioning;
using Backspace.Services.WinFsp;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U342 (owner, 7 December 2026, on another PC): Mount asked to
/// install WinFsp, installed it, then failed with "couldn't add its bin folder
/// to the DLL search path" until Backspace restarted. At startup, with WinFsp
/// not yet installed, Backspace ran WinFsp.Net's type initializer, which
/// failed without the runtime, and a failed type initializer stays failed for
/// the life of the process. It now waits for the runtime before running it.</summary>
[SupportedOSPlatform("windows")]
[Collection("WinFsp loader")]
public sealed class WinFspInstallThenMountTests
{
    [Fact]
    public void Without_the_runtime_the_wrapper_is_left_untouched_and_once_installed_it_loads()
    {
        if (!System.OperatingSystem.IsWindows()) Assert.Skip("WinFsp is Windows only.");
        var empty = Path.Combine(Path.GetTempPath(), "backspace-no-winfsp-" + System.Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            // As at startup on a computer without WinFsp.
            WinFspNativeLoader.ResetForTests();
            WinFspRuntimeDetector.InstallDirOverride = "";
            var checks = WinFspNativeLoader.InitializerChecks;
            Assert.False(WinFspNativeLoader.EnsureRegistered());
            // A registry entry whose folder holds no runtime: the same.
            WinFspRuntimeDetector.InstallDirOverride = empty;
            Assert.False(WinFspNativeLoader.EnsureRegistered());
            Assert.Equal(checks, WinFspNativeLoader.InitializerChecks);

            // Installed (this machine's own WinFsp): the next Mount loads it.
            WinFspRuntimeDetector.InstallDirOverride = null;
            if (!WinFspRuntimeDetector.IsInstalled()) Assert.Skip("WinFsp is not installed on this machine.");
            Assert.True(WinFspNativeLoader.EnsureRegistered());
            Assert.Equal(checks + 1, WinFspNativeLoader.InitializerChecks);
        }
        finally
        {
            WinFspRuntimeDetector.InstallDirOverride = null;
            Directory.Delete(empty, true);
        }
    }
}
