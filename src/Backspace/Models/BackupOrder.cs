using System;
using System.Collections.Generic;
using System.Linq;

namespace Backspace.Models;

/// <summary>The order backups show in Backups (U304, owner go-ahead of
/// 4 December 2026), which is also the order in which backups waiting for the
/// same destination start (U303). Alphabetical until the person moves a
/// backup with Move up / Move down; from then on, the saved list order.</summary>
public static class BackupOrder
{
    /// <summary>The backups in display order.</summary>
    public static List<Backup> Of(AppConfig config)
        => config.BackupsInSavedOrder
            ? config.Backups.ToList()
            : config.Backups.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(b => b.Id, StringComparer.Ordinal).ToList();

    /// <summary>The backup's place in the display order (0 first), or
    /// <see cref="int.MaxValue"/> when it is not in the configuration.</summary>
    public static int RankOf(AppConfig config, string backupId)
    {
        var ordered = Of(config);
        var i = ordered.FindIndex(b => b.Id == backupId);
        return i < 0 ? int.MaxValue : i;
    }

    /// <summary>Moves a backup one place up (<paramref name="delta"/> -1) or
    /// down (+1) in the display order and saves that order. False when it is
    /// already first or last, or unknown.</summary>
    public static bool Move(AppConfig config, string backupId, int delta)
    {
        var ordered = Of(config);
        var i = ordered.FindIndex(b => b.Id == backupId);
        var j = i + Math.Sign(delta);
        if (i < 0 || delta == 0 || j < 0 || j >= ordered.Count) return false;
        (ordered[i], ordered[j]) = (ordered[j], ordered[i]);
        config.Backups = ordered;
        config.BackupsInSavedOrder = true;
        return true;
    }
}
