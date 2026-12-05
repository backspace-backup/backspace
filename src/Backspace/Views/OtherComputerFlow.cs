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
        var other = atStart ? ComputerClaim.ClaimIfUnclaimed() : ComputerClaim.OtherComputer();
        if (other is null) return Outcome.NotAsked;
        var moves = SourceRemap.Suggest(ServiceLocator.Config.Current, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var window = new OtherComputerWindow(other, moves, ServiceLocator.Config.Current);
        if (await window.AskAsync(owner) != OtherComputerWindow.Choice.TakeOver)
        {
            Log.Information("Restore only on this computer: {Other} backs up from these settings", other);
            return Outcome.RestoreOnly;
        }
        return TakeOver(other, window.Decisions);
    }

    internal static Outcome TakeOver(string other, IReadOnlyList<SourceRemap.Decision> decisions)
    {
        var changed = 0;
        if (decisions.Any(d => d.Choice != SourceRemap.Choice.Keep))
            ServiceLocator.Config.Update(c => changed = SourceRemap.Apply(c, decisions));
        ComputerClaim.ClaimHere();
        foreach (var d in decisions)
            Log.Information("Folder {From} of {Backup} isn't on this computer: {Choice}{To}", d.Move.From, d.Move.BackupName, d.Choice,
                d.Choice == SourceRemap.Choice.UseFound ? " " + d.Move.To : "");
        Log.Information("This computer backs up from now on, instead of {Other} ({Changed} folders changed)", other, changed);
        return changed > 0 ? Outcome.TookOverWithChangedFolders : Outcome.TookOver;
    }
}
