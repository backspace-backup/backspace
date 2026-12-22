using Backspace.Models;
using Backspace.Services.Platform;

namespace Backspace.Services;

/// <summary>
/// Decides whether a backup asks for a snapshot this process can't make, for
/// want of administrator access: it then backs up without one and says so. No
/// run asks Windows for approval (U026): access is granted once, through the
/// background service, which also runs Run now.
///
/// VSS (Volume Shadow Copy Service) is Windows-only — Backspace's
/// <see cref="Backup.UseVss"/> flag is the user's "use VSS for this
/// backup" toggle, and restic's <c>--use-fs-snapshot</c> implementation
/// requires an elevated administrator or the verified service's existing
/// Backup Operators identity and backup privileges. On Unix the flag
/// is meaningless (no VSS), so we always say "doesn't need elevation"
/// regardless of the flag's value. On Windows the answer is "needs
/// elevation only if the current process doesn't already have a verified
/// execution context for VSS."
/// </summary>
public static class VssElevationPolicy
{
    public sealed record Decision(bool RequiresElevation, string Reason);

    internal const string SkippedWithoutAccessWarning =
        "Files that other apps had open may have been skipped, because Backspace doesn't have administrator access. To include them, click the orange badge at the bottom of the sidebar and choose Allow administrator access.";

    internal const string SkippedPendingApprovalWarning =
        "Files that other apps had open may have been skipped, because your latest changes weren't applied to the background service yet. Open Settings → Administrator access and choose Try again to include them.";

    /// <summary>macOS and Linux (U338): no locks there, but no snapshot either.</summary>
    internal const string SkippedWithoutAccessWarningUnix =
        "Files were read without a snapshot, so a file that changed during the backup may be saved half-written, because Backspace doesn't have administrator access. To use snapshots, click the orange badge at the bottom of the sidebar and choose Allow administrator access.";

    /// <summary>The warning for a run that could not use VSS, naming the fix
    /// that applies to this copy.</summary>
    internal static string SkippedWarning()
    {
        if (!PlatformInfo.IsWindows) return SkippedWithoutAccessWarningUnix;
#if WINDOWS
        if (Platform.Windows.ServiceCommandLineRun.IsActive(System.AppContext.BaseDirectory.TrimEnd('\\')))
            return SkippedPendingApprovalWarning;
#endif
        return SkippedWithoutAccessWarning;
    }

    /// <summary>The same backup for one run with VSS off. A copy, so the
    /// saved setting is untouched.</summary>
    internal static Backup WithoutVss(Backup backup)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<Backup>(System.Text.Json.JsonSerializer.Serialize(backup))!;
        copy.UseVss = false;
        return copy;
    }

    /// <summary>For one source. On macOS and Linux (U338) a snapshot needs the
    /// root helper set up with administrator access, where the source's disk
    /// has snapshots at all (btrfs, ZFS, LVM, APFS): elsewhere nothing is missing.</summary>
    public static Decision Evaluate(Backup backup, string sourcePath)
    {
        if (PlatformInfo.IsWindows || !backup.UseVss) return Evaluate(backup);
        if (Platform.Unix.UnixFileSnapshots.Reachable(Platform.Unix.UnixFileSnapshots.Program))
            return new Decision(false, "the snapshot helper is set up");
        return Platform.Unix.UnixFileSnapshots.Possible(sourcePath)
            ? new Decision(true, "a snapshot needs administrator access")
            : new Decision(false, "this disk has no snapshots");
    }

    public static Decision Evaluate(Backup backup)
    {
        var capable = PlatformInfo.IsProcessElevated;
#if WINDOWS
        // Only the protected worker can establish this after checking its
        // virtual identity, Backup Operators membership and actual privileges.
        capable |= Platform.Windows.ServiceApprovedWorker.HasVerifiedVssIdentity;
#endif
        return Evaluate(backup, PlatformInfo.IsWindows, capable);
    }

    /// <summary>Pure form for testability — the platform predicates
    /// are normally <see cref="PlatformInfo.IsWindows"/> +
    /// <see cref="PlatformInfo.IsProcessElevated"/>, but a test can
    /// drive them directly to cover the matrix without spinning up a
    /// new process.</summary>
    internal static Decision Evaluate(Backup backup, bool isWindows, bool isAlreadyElevated)
    {
        if (!backup.UseVss)
            return new Decision(false, "backup is not configured for VSS");
        if (!isWindows)
            return new Decision(false, "VSS is Windows-only; flag is ignored on this OS");
        if (isAlreadyElevated)
            return new Decision(false, "current process is already elevated; can run VSS in-process");
        return new Decision(true, "VSS is requested but the current process is not elevated");
    }
}
