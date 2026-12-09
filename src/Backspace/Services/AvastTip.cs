using System;
using Serilog;

namespace Backspace.Services;

/// <summary>
/// Avast (and AVG, the same engine) sends a program few of its users have run
/// to CyberCapture each time it starts, and Backspace isn't signed, so every
/// release is "rare" (U347). Backspace can't add its own exception (Avast's
/// self-defence refuses, and doing so is what malware does), so the first time
/// it opens on a computer with Avast or AVG it shows, once, how to add one.
/// Owner, 9 December 2026: "make it hyper robust, it shouldn't cause crash or
/// perf issue": a few registry reads on a background thread, and any failure
/// means no tip.
/// </summary>
internal static class AvastTip
{
    private static ILogger _log => AppLogger.For(nameof(AvastTip));

    /// <summary>Tests: the product found instead of reading the registry.</summary>
    internal static Func<string?>? DetectOverride;

    /// <summary>"Avast" or "AVG" when one is installed, else null.</summary>
    internal static string? Detect()
    {
        if (DetectOverride is null && !OperatingSystem.IsWindows()) return null; // CyberCapture is Windows only.
        try
        {
            if (DetectOverride is { } detect) return detect();
            if (HasKey(@"SOFTWARE\Avast Software\Avast")) return "Avast";
            if (HasKey(@"SOFTWARE\AVG\Antivirus")) return "AVG";
        }
        catch (Exception ex) { _log.Debug(ex, "Could not look for Avast"); }
        return null;
    }

    private static bool HasKey(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
        {
            using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
            using var key = root.OpenSubKey(path);
            if (key is not null) return true;
        }
        return false;
    }

    /// <summary>The steps, for the product found.</summary>
    internal static string[] Steps(string product) =>
    [
        $"Open {product} and choose Menu (☰), then Settings.",
        "Choose General, then Exceptions, then Add exception.",
        "Paste the path below and choose Add exception.",
    ];
}
