using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Backspace.Services;

namespace Backspace.Views;

/// <summary>Backspace opened on a computer other than the one that backs up
/// from its folder (U306): asked when Backspace opens, and from the banner on
/// Backups. "Make this my computer" first asks, folder by folder, what each
/// backup does with folders that aren't on this computer, then names this
/// computer as the one that backs up: schedules resume from here.</summary>
internal static class OtherComputerFlow
{
    internal enum Outcome { NotAsked, RestoreOnly, TookOver, TookOverWithChangedFolders }

    private static Serilog.ILogger Log => AppLogger.For(nameof(OtherComputerFlow));

    internal static async Task<Outcome> AskAsync(Window owner, bool atStart)
    {
        // Away from the window's thread: it looks whether each source is on this
        // computer, and one on a share that is away takes a while to answer (U438).
        var (other, moves, lastBackup) = await Task.Run(() =>
        {
            var found = atStart ? ComputerClaim.ClaimIfUnclaimed() : ComputerClaim.OtherComputer();
            return (found, found is null ? [] : SourceRemap.Suggest(ServiceLocator.Config.Current, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                found is null ? null : EarlierComputers.LastBackup(ServiceLocator.Config.Current, ServiceLocator.Logs));
        });
        if (other is null) return Outcome.NotAsked;
        var window = new OtherComputerWindow(other, moves, ServiceLocator.Config.Current, lastBackupUtc: lastBackup);
        if (await window.AskAsync(owner) != OtherComputerWindow.Choice.TakeOver)
        {
            Log.Information("Restore only on this computer: {Other} backs up from these settings", other);
            return Outcome.RestoreOnly;
        }
        var decisions = window.Decisions;
        var outcome = await Task.Run(() => TakeOver(other, decisions));
        await OfferBackgroundAsync(owner, other);
        return outcome;
    }

    /// <summary>Test seam: the background setup asked about after taking over.</summary>
    internal static Func<IBackgroundBackupSetup>? BackgroundSetupOverride { get; set; }

    /// <summary>Running backups while nobody is signed in belongs to the
    /// computer: a new or reinstalled one is offered it once, after taking
    /// over, when it isn't set up here.</summary>
    internal static async Task OfferBackgroundAsync(Window owner, string other)
    {
        try
        {
            var vm = new ViewModels.BackgroundBackupViewModel(BackgroundSetupOverride?.Invoke() ?? ViewModels.BackgroundBackupViewModel.DefaultSetup());
            await vm.RefreshAsync();
            if (!vm.CanOffer) return;
            var offer = new OtherComputerWindow(other, []);
            var setUp = false;
            offer.ShowBackgroundOffer(() => { setUp = true; offer.Close(); }, () => offer.Close());
            await offer.ShowDialog(owner);
            if (!setUp) return;
            await vm.ApplyCommand.ExecuteAsync(null);
            Log.Information("Background backups after taking over: {State}", vm.IsOn ? "set up" : vm.Error);
        }
        catch (Exception ex) { Log.Warning(ex, "Could not offer background backups after taking over"); }
    }

    internal static Outcome TakeOver(string other, IReadOnlyList<SourceRemap.Decision> decisions)
    {
        var changed = 0;
        // The other computer's backups are kept for a while, including those
        // of folders not on this computer (U355, U367).
        var ran = EarlierComputers.Ran(ServiceLocator.Config.Current, ServiceLocator.Logs);
        ServiceLocator.Config.Update(c =>
        {
            EarlierComputers.RecordTakeOver(c, other, decisions, DateTime.UtcNow, ran);
            changed = SourceRemap.Apply(c, decisions);
        });
        ComputerClaim.ClaimHere();
        foreach (var d in decisions)
            Log.Information("Folder {From} of {Backup} isn't on this computer: {Choice}{To}", d.Move.From, d.Move.BackupName, d.Choice,
                d.Choice == SourceRemap.Choice.UseFound ? " " + d.Move.To : "");
        Log.Information("This computer backs up from now on, instead of {Other} ({Changed} folders changed)", other, changed);
        return changed > 0 ? Outcome.TookOverWithChangedFolders : Outcome.TookOver;
    }
}
