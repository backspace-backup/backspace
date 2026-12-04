using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Backspace.Services;

namespace Backspace.Views;

/// <summary>Backspace opened on a computer other than the one that backs up
/// from its folder (U306): asked when Backspace opens, and from the banner on
/// Backups. "Make this my computer" points backups at the same folders in
/// this account when theirs are missing (when chosen), then names this
/// computer as the one that backs up: schedules resume from here.</summary>
internal static class OtherComputerFlow
{
    internal enum Outcome { NotAsked, RestoreOnly, TookOver, TookOverWithNewFolders }

    private static Serilog.ILogger Log => AppLogger.For(nameof(OtherComputerFlow));

    internal static async Task<Outcome> AskAsync(Window owner, bool atStart)
    {
        var other = atStart ? ComputerClaim.ClaimIfUnclaimed() : ComputerClaim.OtherComputer();
        if (other is null) return Outcome.NotAsked;
        var moves = SourceRemap.Suggest(ServiceLocator.Config.Current, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var window = new OtherComputerWindow(other, moves);
        if (await window.AskAsync(owner) != OtherComputerWindow.Choice.TakeOver)
        {
            Log.Information("Restore only on this computer: {Other} backs up from these settings", other);
            return Outcome.RestoreOnly;
        }
        return TakeOver(other, window.UseFoldersFound ? moves : []);
    }

    internal static Outcome TakeOver(string other, IReadOnlyList<SourceRemap.Move> moves)
    {
        var changed = moves.Count(m => m.To is not null);
        if (changed > 0) ServiceLocator.Config.Update(c => SourceRemap.Apply(c, moves));
        ComputerClaim.ClaimHere();
        Log.Information("This computer backs up from now on, instead of {Other} ({Changed} folders changed to this account's)", other, changed);
        return changed > 0 ? Outcome.TookOverWithNewFolders : Outcome.TookOver;
    }
}
