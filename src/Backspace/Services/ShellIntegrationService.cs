using System;
using Backspace.Services.Platform;

namespace Backspace.Services;

/// <summary>
/// "Restore an older version (Backspace)" in the file manager's right-click
/// menu. Windows: a verb under HKCU for Explorer. macOS: a Finder Quick
/// Action; Linux: GNOME Files, Dolphin, Nemo and Caja entries (U336,
/// <see cref="Platform.Unix.UnixShellIntegration"/>). All per-user, no
/// administrator needed.
/// </summary>
public static class ShellIntegrationService
{
    /// <summary>Every system Backspace runs on has a right-click entry.</summary>
    /// <summary>Not in the Microsoft Store edition yet (U354): Windows keeps a
    /// packaged program's registry entries to itself, so Explorer would never
    /// see the right-click entry.</summary>
    public static bool IsSupportedOnThisPlatform => !StoreEdition.IsPackaged;

    public static bool IsInstalled()
    {
#if WINDOWS
        if (PlatformInfo.IsWindows) return Platform.Windows.WindowsShellIntegration.IsInstalled();
#endif
        if (PlatformInfo.IsWindows) return false;
        return Platform.Unix.UnixShellIntegration.IsInstalled();
    }

    /// <summary>The entry was added or removed, from anywhere: Settings
    /// shows what the first backup's setup chose (U349).</summary>
    public static event Action? Changed;

    public static bool Install()
    {
        var ok = InstallCore();
        Changed?.Invoke();
        return ok;
    }

    public static bool Uninstall()
    {
        var ok = UninstallCore();
        Changed?.Invoke();
        return ok;
    }

    private static bool InstallCore()
    {
#if WINDOWS
        if (PlatformInfo.IsWindows) return Platform.Windows.WindowsShellIntegration.Install();
#endif
        if (PlatformInfo.IsWindows) return false;
        try
        {
            if (Environment.ProcessPath is not { Length: > 0 } executable) return false;
            Platform.Unix.UnixShellIntegration.Install(executable);
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            AppLogger.For(nameof(ShellIntegrationService)).Warning(ex, "Could not add the right-click entry");
            return false;
        }
    }

    private static bool UninstallCore()
    {
#if WINDOWS
        if (PlatformInfo.IsWindows) return Platform.Windows.WindowsShellIntegration.Uninstall();
#endif
        if (PlatformInfo.IsWindows) return false;
        try { return Platform.Unix.UnixShellIntegration.Uninstall(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            AppLogger.For(nameof(ShellIntegrationService)).Warning(ex, "Could not remove the right-click entry");
            return false;
        }
    }

    /// <summary>The entry named in the language Backspace shows (U410): a
    /// language chosen in Settings applies as Backspace starts again, so this
    /// runs as it starts. Only this copy's entry is renamed.</summary>
    public static void Relabel()
    {
        try
        {
#if WINDOWS
            if (PlatformInfo.IsWindows) { Platform.Windows.WindowsShellIntegration.Relabel(); return; }
#endif
            if (PlatformInfo.IsWindows || StoreEdition.IsPackaged) return;
            if (Environment.ProcessPath is { Length: > 0 } executable) Platform.Unix.UnixShellIntegration.Relabel(executable);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            AppLogger.For(nameof(ShellIntegrationService)).Warning(ex, "Could not rename the right-click entry");
        }
    }

    /// <summary>
    /// Idempotent sweep of stale shell-integration verbs from previous
    /// Backspace dev builds and from the predecessor app Duplimate, on
    /// Windows. Nothing older exists to sweep on macOS and Linux.
    /// </summary>
    public static void CleanLegacyEntries()
    {
#if WINDOWS
        if (PlatformInfo.IsWindows) Platform.Windows.WindowsShellIntegration.CleanLegacyEntries();
#endif
    }

    /// <summary>The menu's name on this system, for the settings.</summary>
    public static string MenuName => PlatformInfo.IsWindows ? "Explorer's right-click menu"
        : PlatformInfo.IsMacOS ? "Finder's right-click menu (Quick Actions)"
        : "the file manager's right-click menu (GNOME Files, Dolphin, Nemo, Caja)";
}
