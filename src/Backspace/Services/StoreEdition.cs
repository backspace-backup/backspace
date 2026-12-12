using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Backspace.Services;

/// <summary>
/// The Microsoft Store edition (U354): the same program, installed by the
/// Store from an MSIX package that carries .NET and the engines (owner,
/// 11 December 2026: "bundle .NET from the start (for this distribution
/// channel only)"). Windows installs it in a read-only folder, so its
/// settings folder is <c>%USERPROFILE%\Backspace\Backspace.config</c>
/// (the owner agreed a Store edition may keep its settings outside the
/// program's folder), the Store updates it, and it never offers to move
/// itself out of Downloads. Windows starts it at sign-in through the
/// package (Settings &gt; Apps &gt; Startup turns that off).
///
/// <para>Not in this edition yet: the background service and administrator
/// access, which the package must declare and Microsoft must grant; the
/// window says so where the .exe offers them. Windows only by nature: the
/// Store is Windows'.</para>
/// </summary>
public static class StoreEdition
{
    private static readonly Lazy<bool> Packaged = new(Detect);

    /// <summary>True when this process runs from the Store package (it has
    /// a package identity). BACKSPACE_STORE_EDITION=1 shows the edition's
    /// window in tests without installing the package.</summary>
    public static bool IsPackaged => Environment.GetEnvironmentVariable("BACKSPACE_STORE_EDITION") == "1" || Packaged.Value;

    /// <summary>The settings folder of the Store edition.</summary>
    internal static string ConfigRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Backspace", AppPaths.AppFolderName);

    private static bool Detect()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var length = 0;
            // ERROR_INSUFFICIENT_BUFFER (122): there is a package name to
            // read; APPMODEL_ERROR_NO_PACKAGE (15700): not packaged.
            return GetCurrentPackageFullName(ref length, IntPtr.Zero) == 122;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, IntPtr packageFullName);
}
