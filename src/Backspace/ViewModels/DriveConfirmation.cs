using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Views;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// Before a backup the person starts (Run now, Save &amp; Run), settles any
/// external drive or network share that lacks this backup (U117). The first backup to a
/// drive needs no question: starting it is the confirmation. A drive that
/// should already hold the backup, or that was declined, is asked about.
/// </summary>
internal static class DriveConfirmation
{
    internal sealed record Question(string Title, string Body, string UseLabel, string? DeclineLabel);

    internal static TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Replaces the dialog in tests.</summary>
    internal static Func<Question, Task<DriveChoiceWindow.Choice>>? AskOverride;

    /// <summary>False when the person chose Not now: nothing runs.</summary>
    internal static async Task<bool> ConfirmAsync(Backup backup, Avalonia.Controls.Window? owner)
    {
        foreach (var target in backup.Targets)
        {
            if (ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == target.DestinationId) is not { } destination) continue;
            // A share that stopped answering can hold a file check for many
            // seconds; the run's own reachability check reports it instead.
            var check = Task.Run(() => DriveRepositoryGuard.Check(backup, destination));
            var state = await Task.WhenAny(check, Task.Delay(CheckTimeout)) == check
                ? await check : DriveRepositoryGuard.State.NotApplicable;
            if (state is DriveRepositoryGuard.State.NotApplicable or DriveRepositoryGuard.State.Present or DriveRepositoryGuard.State.Accepted) continue;

            // Everything that reads or writes the drive, or the history, is
            // off the window's thread: a drive waking up takes seconds.
            if (state == DriveRepositoryGuard.State.Missing && !await Task.Run(() => DriveRepositoryGuard.SucceededBefore(backup, destination, ServiceLocator.Logs)))
            {
                await AcceptAsync(backup, destination);
                continue;
            }

            var where = await Task.Run(() => DriveRepositoryGuard.RepositoryPath(destination)) ?? destination.PathOrSubpath;
            var share = destination.Kind == DestinationKind.NetworkShare;
            var place = share ? Tr.Get("Code_DriveConfirmation_NetworkShare") : Tr.Get("Code_DriveConfirmation_Drive");
            var attached = share ? Tr.Get("Code_DriveConfirmation_NetworkShare") : Tr.Get("Code_DriveConfirmation_DriveAttached");
            var question = state == DriveRepositoryGuard.State.Declined
                ? new Question(Tr.Format("Code_DriveConfirmation_ThisIsSetAsideFor", place),
                    Tr.Format("Code_DriveConfirmation_YouChoseNotToBack", backup.Name, attached, destination.Name, where),
                    Tr.Format("Code_DriveConfirmation_UseThis", place), null)
                : new Question(Tr.Format("Code_DriveConfirmation_ThisDoesntHaveThisBackup", place),
                    Tr.Format("Code_DriveConfirmation_HasBackedUpToBefore", backup.Name, destination.Name, attached, where, (share ? Tr.Get("Code_DriveConfirmation_ItMayBeADifferent")
                             : Tr.Get("Code_DriveConfirmation_ItMayBeADifferent2")), place, backup.Name),
                    Tr.Get("Code_DriveConfirmation_StartANewBackupHere"), Tr.Format("Code_DriveConfirmation_DontUseThis", place));
            var choice = AskOverride is not null
                ? await AskOverride(question)
                : await new DriveChoiceWindow(question.Title, question.Body, question.UseLabel, question.DeclineLabel).AskAsync(owner);
            switch (choice)
            {
                case DriveChoiceWindow.Choice.UseDrive: await AcceptAsync(backup, destination); break;
                case DriveChoiceWindow.Choice.Decline:
                    // If the marker can't be written the run still skips this
                    // drive (no repository, no go-ahead); it just asks again later.
                    try { await Task.Run(() => DriveRepositoryGuard.Decline(backup, destination)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        AppLogger.For(nameof(DriveConfirmation)).Warning(ex, "Could not set the drive aside for {Destination}", destination.Name);
                    }
                    break;
                default: return false;
            }
        }
        return true;
    }

    private static async Task AcceptAsync(Backup backup, Destination destination)
    {
        try { await Task.Run(() => DriveRepositoryGuard.Accept(backup, destination)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The run then stops at the guard and says why.
            AppLogger.For(nameof(DriveConfirmation)).Warning(ex, "Could not record the go-ahead on the drive for {Destination}", destination.Name);
        }
    }
}
