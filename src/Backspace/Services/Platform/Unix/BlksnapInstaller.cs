using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// Installs Veeam's blksnap kernel module (U338), so ext4 and xfs without LVM
/// can be snapshotted (<see cref="Blksnap"/>). Offered in Settings, under
/// Administrator access, where a backup's source is on such a disk; installed
/// only when the person clicks it, after one password prompt.
/// <para>As Veeam's own packages do, the module is built for this computer's
/// kernel by DKMS, which rebuilds it after each kernel update. The source is
/// the pinned Veeam Agent 13.2 release, its SHA-256 checked before use. The
/// package manager provides DKMS, a compiler and the kernel's headers.</para>
/// <para>With Secure Boot on, Linux loads only modules signed by a key the
/// computer trusts: DKMS signs it with this computer's own key, which needs
/// approving once at the next start (MOK enrollment, as for Veeam, VirtualBox
/// or NVIDIA's driver). The script asks for that enrollment with a one-time
/// password the app shows, to type in the blue screen after restarting.</para>
/// </summary>
internal static class BlksnapInstaller
{
    internal const string Version = "13.2.0.112";
    internal const string Commit = "3458f20f15517561a6629c4ad201f4c66e296022";
    internal const string Url = "https://github.com/veeam/blksnap/archive/" + Commit + ".tar.gz";
    internal const string Sha256 = "e3906f2472c18a586e903dbee97e542b0f6bee5dcf75fedc8f2efddedf6b5569";
    internal const string MokMarker = "BACKSPACE-MOK-PENDING";

    /// <summary>Test-only: the root step, in place of the password prompt.</summary>
    internal static Func<string, Task>? RunAsRoot;

    /// <summary>Linux sources of backups with snapshots on that are on ext4 or
    /// xfs without LVM: what the module would snapshot.</summary>
    internal static IReadOnlyList<string> SourcesNeedingIt(AppConfig config)
    {
        if (!OperatingSystem.IsLinux()) return [];
        var result = new List<string>();
        foreach (var backup in config.Backups.Where(b => b.UseVss))
            foreach (var source in backup.SourcePaths)
                if (NeedsIt(source) && !result.Contains(source, StringComparer.Ordinal)) result.Add(source);
        return result;
    }

    /// <summary>Whether a snapshot of this folder needs blksnap: ext4 or xfs
    /// on a plain disk, not LVM.</summary>
    internal static bool NeedsIt(string path)
    {
        try
        {
            if (!Directory.Exists(path) && !File.Exists(path)) return false;
            var mount = UnixFileSnapshots.LinuxMount.Containing(UnixFileSnapshots.LinuxMount.Read(), UnixFileSnapshots.RealPath(path));
            return mount is { Type: "ext4" or "ext3" or "ext2" or "xfs" } m && !UnixFileSnapshots.IsLvm(m.Source)
                && m.Source.StartsWith("/dev/", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The outcome: installed and loaded, or waiting for the Secure
    /// Boot approval at the next start, with its one-time password.</summary>
    internal sealed record Outcome(bool Loaded, string? MokPassword);

    internal static async Task<Outcome> InstallAsync()
    {
        var password = RandomNumberGenerator.GetInt32(10_000_000, 100_000_000).ToString(CultureInfo.InvariantCulture);
        var script = RootScript(password);
        if (RunAsRoot is { } run) await run(script).ConfigureAwait(false);
        else await UnixBackgroundService.RunElevatedAsync(script, mac: false,
            failure: "blksnap could not be installed", limit: TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        if (File.Exists(Blksnap.ControlDevice)) return new Outcome(true, null);
        if (PendingMokPassword() is { } pending) return new Outcome(false, pending);
        throw new IOException("blksnap was installed but didn't load. Restart the computer and try again.");
    }

    /// <summary>The one-time password of an approval waiting for the next
    /// start; null when none is. Under /run, so gone once the computer restarts.</summary>
    internal static string? PendingMokPassword()
    {
        try { return File.Exists(MokPendingPath) ? File.ReadAllText(MokPendingPath).Trim() is { Length: > 0 } p ? p : null : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Left by the script when Secure Boot needs the key approved: its password.</summary>
    internal static string MokPendingPath => "/run/backspace-blksnap-mok";

    /// <summary>The root step: packages, the checked source, DKMS, loading.
    /// Exit 3: no package manager it knows. In a subshell: a command missing
    /// (127) mustn't read as pkexec's refused password.</summary>
    internal static string RootScript(string mokPassword) => "(\n" + Body(mokPassword)
        + "\n); r=$?; if [ $r = 126 ] || [ $r = 127 ]; then echo \"a command failed or is missing (exit $r)\"; exit 99; fi; exit $r";

    private static string Body(string mokPassword) => string.Join("\n",
        "set -e",
        "rm -f " + MokPendingPath,
        "k=$(uname -r)",
        // Already there (Veeam Agent's, or installed before): only loaded.
        "if modinfo -k \"$k\" " + Blksnap.ModuleName + " >/dev/null 2>&1 && modinfo -k \"$k\" " + Blksnap.FilterModuleName + " >/dev/null 2>&1; then",
        "  if modprobe " + Blksnap.FilterModuleName + " && modprobe " + Blksnap.ModuleName + "; then exit 0; fi",
        "else",
        "  if command -v apt-get >/dev/null 2>&1; then",
        "    export DEBIAN_FRONTEND=noninteractive",
        "    apt-get update -q || true",
        "    apt-get install -y -q dkms make gcc curl ca-certificates mokutil \"linux-headers-$k\" || apt-get install -y -q dkms make gcc curl ca-certificates \"linux-headers-$k\"",
        "  elif command -v dnf >/dev/null 2>&1; then",
        "    dnf install -y dkms make gcc curl mokutil \"kernel-devel-$k\" || dnf install -y dkms make gcc curl \"kernel-devel-$k\"",
        "  elif command -v zypper >/dev/null 2>&1; then",
        "    zypper --non-interactive install dkms make gcc curl mokutil kernel-default-devel",
        "  elif command -v pacman >/dev/null 2>&1; then",
        "    pacman -S --noconfirm --needed dkms make gcc curl linux-headers",
        "  else echo 'Backspace knows no package manager here (apt, dnf, zypper or pacman)'; exit 3; fi",
        "  d=$(mktemp -d)",
        "  trap 'rm -rf \"$d\"' EXIT",
        "  curl -fsSL --retry 3 -o \"$d/blksnap.tar.gz\" '" + Url + "'",
        "  echo '" + Sha256 + "  '\"$d/blksnap.tar.gz\" | sha256sum -c - >/dev/null",
        "  tar -xzf \"$d/blksnap.tar.gz\" -C \"$d\"",
        "  s=\"$d/blksnap-" + Commit + "\"",
        "  dkms remove -m blksnap -v " + Version + " --all >/dev/null 2>&1 || true",
        "  rm -rf /usr/src/blksnap-" + Version,
        "  mkdir -p /usr/src/blksnap-" + Version,
        "  cp \"$s\"/module/*.c \"$s\"/module/*.h \"$s\"/module/Makefile* /usr/src/blksnap-" + Version + "/",
        "  sed 's/#PACKAGE_VERSION#/" + Version + "/g' \"$s/pkg/blksnap.dkms\" > /usr/src/blksnap-" + Version + "/dkms.conf",
        "  dkms add -m blksnap -v " + Version,
        "  dkms build -m blksnap -v " + Version + " -k \"$k\" || { cat /var/lib/dkms/blksnap/" + Version + "/build/make.log 2>/dev/null | tail -30; exit 4; }",
        "  dkms install -m blksnap -v " + Version + " -k \"$k\" --force",
        "  if modprobe " + Blksnap.FilterModuleName + " && modprobe " + Blksnap.ModuleName + "; then exit 0; fi",
        "fi",
        // Not loaded: with Secure Boot on, the signing key needs approving.
        "if command -v mokutil >/dev/null 2>&1 && mokutil --sb-state 2>/dev/null | grep -qi 'enabled'; then",
        "  key=''",
        "  for f in /var/lib/dkms/mok.pub /var/lib/shim-signed/mok/MOK.der; do [ -f \"$f\" ] && { key=\"$f\"; break; }; done",
        "  [ -n \"$key\" ] || { echo 'Secure Boot is on and no DKMS signing key was found'; exit 5; }",
        "  if mokutil --test-key \"$key\" 2>&1 | grep -qi 'already enrolled'; then echo 'The module is signed with an enrolled key but did not load'; exit 6; fi",
        "  h=$(mktemp)",
        "  mokutil --generate-hash='" + mokPassword + "' > \"$h\"",
        "  mokutil --revoke-import >/dev/null 2>&1 || true",
        "  mokutil --import \"$key\" --hash-file \"$h\"",
        "  rm -f \"$h\"",
        "  echo '" + mokPassword + "' > " + MokPendingPath,
        "  chmod 644 " + MokPendingPath,
        "  echo " + MokMarker,
        "  exit 0",
        "fi",
        "echo 'The blksnap module was built but did not load'",
        "exit 7");
}
