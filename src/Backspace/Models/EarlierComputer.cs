using System;
using System.Collections.Generic;

namespace Backspace.Models;

/// <summary>
/// The computer a backup ran on before this one took it over with "Make this
/// my computer" (U355 part 2, U367; owner, 10 December 2026: kept 6 months by
/// default). Until <see cref="KeepUntilUtc"/>:
/// <list type="bullet">
/// <item>its last backup of each folder still in the backup is kept whatever
/// the keep settings say; afterwards they decide, as for any backup;</item>
/// <item>its backups of the folders that are not on this computer
/// (<see cref="Folders"/>) stay as they are and are offered in Restore files;
/// afterwards they are removed, as for any folder taken out of a backup (U292).</item>
/// </list>
/// The backup's card says until when, and how much its files hold.
/// </summary>
public sealed class EarlierComputer
{
    /// <summary>The other computer's name, as the question named it.</summary>
    public string Computer { get; set; } = "";

    /// <summary>When this computer took over. Its last backups are the
    /// latest made before then.</summary>
    public DateTime TakenOverUtc { get; set; }

    /// <summary>Until when its backups are kept. Keep longer moves it on.</summary>
    public DateTime KeepUntilUtc { get; set; }

    /// <summary>What its last backups held, as it measured them (the sum of
    /// the folders' last sizes); 0 when unknown.</summary>
    public long Bytes { get; set; }

    /// <summary>Its folders that are not on this computer: replaced by the
    /// same folder here, or no longer backed up.</summary>
    public List<EarlierFolder> Folders { get; set; } = new();

    /// <summary>When the reminder that the end is near was shown, so it is shown once.</summary>
    public DateTime? RemindedUtc { get; set; }
}

/// <summary>A folder of the earlier computer that is not on this one.</summary>
public sealed class EarlierFolder
{
    /// <summary>The folder as the earlier computer backed it up.</summary>
    public string Path { get; set; } = "";

    /// <summary>The same folder on this computer, which the backup now
    /// backs up instead; null when it was taken out of the backup.</summary>
    public string? MovedTo { get; set; }
}
