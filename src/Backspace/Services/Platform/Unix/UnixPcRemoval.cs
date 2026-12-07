using System;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// "Remove Backspace from this computer" on macOS and Linux (U339; owner,
/// 7 December 2026: "Address ALL the gaps"), as on Windows (U101): undoes
/// what Backspace added to the system outside its own folder, so deleting
/// that folder afterwards leaves nothing behind. Settings, saved passwords
/// and backups stay; the local folder (engines, caches, this computer's key
/// to the saved passwords) is deleted once Backspace has quit
/// (<see cref="LocalFilesRemoval"/>).
/// </summary>
internal static class UnixPcRemoval
{
    internal static string Summary => OperatingSystem.IsMacOS()
        ? "Backspace removes what it added to this Mac:\n" +
          "• the background service, if set up (macOS asks for your password once)\n" +
          "• the login item that starts Backspace when you log in\n" +
          "• \"Restore an older version\" in Finder's Quick Actions\n" +
          "• its engines and caches in ~/Library/Application Support/Backspace\n\n" +
          "Backspace then quits. Backspace.app, your settings (Backspace.config) and your backups stay where they are: " +
          "open Backspace again to keep using it, or delete its folder to remove it completely."
        : "Backspace removes what it added to this computer:\n" +
          "• the background service, if set up (the system asks for your password once)\n" +
          "• the entry that starts Backspace when you sign in\n" +
          "• \"Restore an older version\" in the file managers' right-click menus\n" +
          "• its engines and caches in ~/.local/share/Backspace\n\n" +
          "Backspace then quits. Backspace, your settings (Backspace.config) and your backups stay where they are: " +
          "open Backspace again to keep using it, or delete its folder to remove it completely.";

    /// <summary>Everything but the local files, which the helper deletes
    /// once this process has exited.</summary>
    internal static async Task RunAsync(string executable, IBackgroundBackupSetup? background, Action<string> progress)
    {
        if (background is not null)
        {
            progress("Removing the background service…");
            var state = (await background.InspectAsync().ConfigureAwait(false)).State;
            if (state is not (BackgroundBackupState.Off or BackgroundBackupState.Unavailable))
                await background.RemoveAsync().ConfigureAwait(false);
        }
        progress("Removing the sign-in entry and the right-click menu…");
        var signIn = SignInStart.Create();
        if (SignInStart.StartsThisCopy(signIn, executable)) signIn.Unregister();
        if (!UnixShellIntegration.Uninstall())
            throw new System.IO.IOException("The right-click menu entries could not all be removed.");
    }
}
