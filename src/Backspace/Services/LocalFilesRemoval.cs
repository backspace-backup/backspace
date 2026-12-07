using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Backspace.Services;

/// <summary>
/// The last step of "Remove Backspace from this computer" (U101 on Windows,
/// U339 on macOS and Linux): this account's local Backspace folder (engines,
/// caches, locks and this computer's key to the saved passwords) is deleted
/// by a helper once Backspace has quit, since Backspace is still using it.
/// Backspace recreates it when opened again (and asks for the saved
/// passwords' password once).
/// </summary>
internal static class LocalFilesRemoval
{
    internal const string ForgetArgument = "--forget-local-files";

    /// <summary>%LOCALAPPDATA%\Backspace on Windows, ~/.local/share/Backspace
    /// on Linux, ~/Library/Application Support/Backspace on macOS.</summary>
    internal static string LocalFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Backspace");

    /// <summary>Started as Backspace quits: waits for it, then deletes the
    /// local folder.</summary>
    internal static void StartForgettingLocalFiles()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(ForgetArgument);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var _ = Process.Start(start);
    }

    internal static int ForgetLocalFiles(int parentId) => ForgetLocalFiles(parentId, LocalFolder);

    internal static int ForgetLocalFiles(int parentId, string folder)
    {
        try { using var parent = Process.GetProcessById(parentId); parent.WaitForExit(120_000); }
        catch (ArgumentException) { /* Already gone. */ }
        for (var attempt = 0; attempt < 20 && Directory.Exists(folder); attempt++)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(1000); }
        }
        return Directory.Exists(folder) ? 4 : 0;
    }
}
