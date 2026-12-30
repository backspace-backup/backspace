using System;
using Backspace.Localization;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// What "Make this my computer" keeps of the computer that backed up before
/// (U355 part 2, U367; <see cref="EarlierComputer"/>). Owner, 10 December 2026:
/// the old computer's last backup must not "stay forever (and user won't
/// realize it is taking up space)": it is kept for a set time, 6 months by
/// default, the backup's card says until when and how much, reminds two weeks
/// before, and offers Keep longer and Stop keeping it.
/// <para>Before this, a folder replaced by the same folder in this account, or
/// taken out of the backup when taking over, lost the old computer's backups
/// of it: Restore files did not list them and the next cleanup removed them,
/// as for any folder taken out of a backup (U367).</para>
/// <para>Its folders that are not on this computer (owner, 11 December 2026):</para>
/// <list type="bullet">
/// <item>One you said is the same folder here (the old account's Documents
/// as this account's): its backups are the start of the new folder's
/// history. The keep settings thin them together with the new folder's, as
/// if it had always been one folder, so older versions of a file stay as
/// long as the settings keep them; its last backup also stays the 6 months.
/// Restore files shows both as one list, the old computer named beside its
/// revisions (U367, owner, 23 December 2026).</item>
/// <item>One no longer backed up: its backups stay the 6 months, then are
/// removed like any folder taken out of a backup.</item>
/// </list>
/// </summary>
internal static class EarlierComputers
{
    /// <summary>How long the earlier computer's backups are kept (owner: "6 months is good").</summary>
    internal const int KeepMonths = 6;

    /// <summary>How long before the end the card and a notification remind.</summary>
    internal static readonly TimeSpan RemindBefore = TimeSpan.FromDays(14);

    private static StringComparison Comparison => DownloadsRelocation.PathComparison;

    /// <summary>Notes, for each backup that ran before, the computer that ran
    /// it and its folders that are not on this computer, kept until
    /// <see cref="KeepMonths"/> from now. A backup that never ran has nothing
    /// to keep: <paramref name="ran"/> tells those of the background service,
    /// which these settings say nothing about (<see cref="Ran"/>).</summary>
    internal static void RecordTakeOver(AppConfig config, string computer, IReadOnlyList<SourceRemap.Decision> decisions, DateTime nowUtc, IReadOnlySet<string>? ran = null)
    {
        foreach (var backup in config.Backups)
        {
            if (backup.LastRunEndUtc is null && backup.LastSuccessUtc is null && ran?.Contains(backup.Id) != true) continue;
            var folders = decisions
                .Where(d => d.Move.BackupId == backup.Id && d.Choice is SourceRemap.Choice.UseFound or SourceRemap.Choice.Stop
                    && !(d.Choice == SourceRemap.Choice.UseFound && d.Move.To is null))
                .Select(d => new EarlierFolder { Path = d.Move.From, MovedTo = d.Choice == SourceRemap.Choice.UseFound ? d.Move.To : null })
                .ToList();
            backup.EarlierComputers.Add(new EarlierComputer
            {
                Computer = computer,
                TakenOverUtc = nowUtc,
                KeepUntilUtc = nowUtc.AddMonths(KeepMonths),
                Bytes = backup.SourceLastSizeBytes.Values.Where(v => v > 0).Sum(),
                Folders = folders,
            });
        }
    }

    /// <summary>The backups that stored something, by the run history too:
    /// what the Windows service backed up is only there. Without it, taking
    /// over a computer whose service ran the backups noted nothing, and the
    /// next cleanup removed its backups of every folder replaced here
    /// (review, 29 December 2026, U463). One whose history can't be read counts.</summary>
    internal static IReadOnlySet<string> Ran(AppConfig config, LogStore logs)
        => config.Backups.Where(b => RestorableRuns.Any(b, logs)).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>When the computer that backs up last finished a backup, from
    /// the settings and the run history; null when nothing says so.</summary>
    internal static DateTime? LastBackup(AppConfig config, LogStore logs)
    {
        var last = config.Backups.Max(b => b.LastRunEndUtc);
        foreach (var backup in config.Backups)
        {
            try
            {
                var ended = logs.LoadHistoryByBackupId(backup.Id).Where(RestorableRuns.StoredSomething).Max(r => r.EndedUtc);
                if (last is null || ended > last) last = ended;
            }
            catch (Exception ex) { AppLogger.For(nameof(EarlierComputers)).Warning(ex, "Run history unavailable for {Backup}", backup.Name); }
        }
        return last;
    }

    /// <summary>The entries still kept at <paramref name="nowUtc"/>.</summary>
    internal static IEnumerable<EarlierComputer> Kept(Backup backup, DateTime nowUtc)
        => backup.EarlierComputers.Where(e => e.KeepUntilUtc > nowUtc);

    /// <summary>An earlier computer's folder not on this computer whose
    /// backups stay: <see cref="Into"/> is the backup's current folder whose
    /// history it starts (it was said to be that folder), null for a folder no
    /// longer backed up, kept until <see cref="From"/>'s end.</summary>
    internal sealed record OldFolder(string Path, EarlierComputer From, string? Into);

    private static bool Same(string a, string b) => string.Equals(a, b, Comparison) || ResticEngine.SamePath(a, b);

    private static string? CurrentSource(Backup backup, string path) => backup.SourcePaths.FirstOrDefault(s => Same(s, path));

    /// <summary>The current folder <paramref name="folder"/> continues as:
    /// its new place, or that place's own new place after a later take-over,
    /// as long as one of them is still in the backup. Null when none is.</summary>
    private static string? ContinuesAs(Backup backup, EarlierFolder folder)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var at = folder.MovedTo; at is not null && seen.Add(at);)
        {
            if (CurrentSource(backup, at) is { } current) return current;
            at = backup.EarlierComputers.SelectMany(e => e.Folders).FirstOrDefault(f => f.MovedTo is not null && Same(f.Path, at))?.MovedTo;
        }
        return null;
    }

    /// <summary>The earlier computers' folders not on this computer whose
    /// backups stay at <paramref name="nowUtc"/>, without the backup's current
    /// folders: each one said to be a current folder (for as long as that
    /// folder is in the backup), and each other one while its computer's
    /// backups are kept.</summary>
    internal static IReadOnlyList<OldFolder> OldFolders(Backup backup, DateTime nowUtc)
    {
        var found = new List<OldFolder>();
        foreach (var entry in backup.EarlierComputers.OrderByDescending(e => e.TakenOverUtc))
            foreach (var folder in entry.Folders)
            {
                if (string.IsNullOrWhiteSpace(folder.Path) || CurrentSource(backup, folder.Path) is not null || found.Any(f => Same(f.Path, folder.Path))) continue;
                var into = ContinuesAs(backup, folder);
                if (into is not null || entry.KeepUntilUtc > nowUtc) found.Add(new(folder.Path, entry, into));
            }
        return found;
    }

    /// <summary>The folders Restore files offers beside the backup's own:
    /// those no longer backed up, while they are kept. One said to be a folder
    /// here is not listed (U367, owner, 19 December 2026: "Why would restore
    /// files still list the old folder?"): its revisions are in that folder's
    /// own list (<see cref="IBackupEngine.ListHistoryAsync"/>).</summary>
    internal static IReadOnlyList<OldFolder> RestorableOldFolders(Backup backup, DateTime nowUtc)
        => OldFolders(backup, nowUtc).Where(f => f.Into is null).ToList();

    /// <summary>When an earlier computer's revisions in this list end, below
    /// it (U367): its last one is kept until its date whatever the keep
    /// settings say, which decide about the others. Null when none is kept,
    /// or when the settings remove nothing.</summary>
    internal static string? KeptNote(Backup backup, string sourcePath, IReadOnlyList<RevisionSummary> revisions, DateTime nowUtc)
    {
        if (revisions.Count == 0) return null;
        if (OldFolderAt(backup, sourcePath, nowUtc) is { Into: null } gone)
            return Tr.Format("Code_Restore_KeptThenRemoved", gone.From.Computer, Date(gone.From.KeepUntilUtc));
        if (KeepPolicyRules.ResticOptions(KeepPolicyRules.Parse(backup.KeepPolicy)).Count == 0) return null;
        var kept = ProtectedSnapshots(backup, revisions.Where(r => r.SnapshotId is not null)
            .Select(r => (r.SnapshotId!, r.CreatedUtc, r.EarlierFolder ?? sourcePath)), nowUtc);
        var lines = kept.DistinctBy(k => k.Id).Select(k => Tr.Format("Code_Restore_KeptLast", k.From.Computer,
            revisions.First(r => r.SnapshotId == k.Id).Number, Date(k.From.KeepUntilUtc))).ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>Whether <paramref name="path"/> is an earlier computer's folder whose backups stay.</summary>
    internal static OldFolder? OldFolderAt(Backup backup, string path, DateTime nowUtc)
        => OldFolders(backup, nowUtc).FirstOrDefault(f => Same(f.Path, path));

    /// <summary>The earlier computers' folders whose backups are the start
    /// of <paramref name="sourcePath"/>'s history.</summary>
    internal static IReadOnlyList<string> HistoryOf(Backup backup, string sourcePath, DateTime nowUtc)
        => OldFolders(backup, nowUtc).Where(f => f.Into is not null && Same(f.Into, sourcePath)).Select(f => f.Path).ToList();

    /// <summary>Where "the original folder" is for a folder Restore offers: an
    /// earlier computer's folder said to be one here goes there.</summary>
    internal static string OriginalPlace(Backup backup, string path, DateTime nowUtc)
        => OldFolderAt(backup, path, nowUtc)?.Into ?? path;

    /// <summary>What the cleanup that matches labels to folders compares
    /// (<see cref="ResticEngine.SourcesFingerprint"/>): these folders too, so
    /// a folder no longer backed up has its backups removed at the first
    /// cleanup after they stop being kept.</summary>
    internal static string FingerprintPart(Backup backup, DateTime nowUtc)
    {
        var kept = OldFolders(backup, nowUtc).Select(f => f.Path).Order(StringComparer.Ordinal).ToList();
        return kept.Count == 0 ? "" : "|kept:" + string.Join("|", kept);
    }

    /// <summary>The snapshots of a folder's history that stay whatever the
    /// keep settings say: for each earlier computer still kept, the latest
    /// each folder's label (<paramref name="snapshots"/>' Plan) holds from
    /// before it was taken over. A history may hold several folders: this
    /// one's and those of earlier computers said to be it (U367).</summary>
    internal static IReadOnlyList<(string Id, EarlierComputer From)> ProtectedSnapshots(Backup backup,
        IEnumerable<(string Id, DateTime TimeUtc, string Plan)> snapshots, DateTime nowUtc)
    {
        var all = snapshots.ToList();
        var found = new List<(string, EarlierComputer)>();
        foreach (var entry in Kept(backup, nowUtc))
            foreach (var plan in all.GroupBy(s => s.Plan, StringComparer.Ordinal))
            {
                var last = plan.Where(s => s.TimeUtc <= entry.TakenOverUtc).OrderByDescending(s => s.TimeUtc).FirstOrDefault();
                if (last.Id is not null) found.Add((last.Id, entry));
            }
        return found;
    }

    /// <summary>The entry the card speaks of: the one kept longest.</summary>
    internal static EarlierComputer? Shown(Backup backup, DateTime nowUtc)
        => Kept(backup, nowUtc).OrderByDescending(e => e.KeepUntilUtc).FirstOrDefault();

    internal static bool EndsSoon(EarlierComputer entry, DateTime nowUtc) => entry.KeepUntilUtc - nowUtc <= RemindBefore;

    // Month names in the window's language (P011); unchanged in English.
    internal static string Date(DateTime utc) => utc.ToLocalTime().ToString("d MMMM yyyy",
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en" ? CultureInfo.CurrentCulture : Tr.NamesCulture);

    // These texts are put together in the window's language (P011): in
    // English each is exactly the sentence it was.
    private static string Folders(int n) => Tr.Plural("Shown_EarlierComputers_Folders", n);

    /// <summary>The card's line: "STUDY-PC's last backup is kept until 10 June
    /// 2027 · about 48 GB of files", and what happens then.</summary>
    internal static string CardLine(Backup backup, EarlierComputer entry, DateTime nowUtc)
    {
        var size = entry.Bytes > 0 ? Tr.Format("Shown_EarlierComputers_AboutOfFiles", HumanFormat.Size(entry.Bytes)) : "";
        var folders = OldFolders(backup, nowUtc).Count(f => f.From == entry);
        var line = Tr.Format("Shown_EarlierComputers_SLastBackupIsKept", entry.Computer, Date(entry.KeepUntilUtc), size);
        if (folders > 0) line += Tr.Format("Shown_EarlierComputers_WithItItsBackupsOf", Folders(folders));
        return line;
    }

    /// <summary>What happens at the end, on the card's tooltip and in the reminder.</summary>
    internal static string AfterwardsText(Backup backup, EarlierComputer entry, DateTime nowUtc)
    {
        var dropped = OldFolders(backup, nowUtc).Count(f => f.From == entry && f.Into is null);
        var text = Tr.Format("Shown_EarlierComputers_AfterSLastBackupGoes", Date(entry.KeepUntilUtc), entry.Computer);
        text += dropped > 0 ? Tr.Format("Shown_EarlierComputers_AndItsBackupsOfThe", Folders(dropped)) : ".";
        return text;
    }

    /// <summary>What Stop keeping it does, asked before it is done.</summary>
    internal static string StopKeepingText(Backup backup, EarlierComputer entry, DateTime nowUtc)
    {
        var dropped = OldFolders(backup, nowUtc).Count(f => f.From == entry && f.Into is null);
        var text = Tr.Format("Shown_EarlierComputers_SLastBackupGoesUnder", entry.Computer);
        if (dropped > 0) text += Tr.Format("Shown_EarlierComputers_ItsBackupsOfTheNo", Folders(dropped));
        return text;
    }

    /// <summary>The reminder two weeks before the end.</summary>
    internal static string ReminderText(Backup backup, EarlierComputer entry, DateTime nowUtc)
        => Tr.Format("Shown_EarlierComputers_TakeWhatYouNeedFrom", AfterwardsText(backup, entry, nowUtc));

    /// <summary>Keep longer: <see cref="KeepMonths"/> more from the later of now and the current end.</summary>
    internal static void KeepLonger(Backup backup, DateTime nowUtc)
    {
        foreach (var entry in Kept(backup, nowUtc))
        {
            entry.KeepUntilUtc = (entry.KeepUntilUtc > nowUtc ? entry.KeepUntilUtc : nowUtc).AddMonths(KeepMonths);
            entry.RemindedUtc = null;
        }
    }

    /// <summary>Stop keeping it: the earlier computers' backups go back under
    /// the keep settings now; folders no longer backed up are removed at the
    /// next cleanup. A folder said to be one here stays that folder's history.</summary>
    internal static void StopKeeping(Backup backup, DateTime nowUtc)
    {
        foreach (var entry in Kept(backup, nowUtc).ToList()) entry.KeepUntilUtc = nowUtc;
    }

    /// <summary>Two weeks before an earlier computer's backups stop being kept,
    /// a notification says so, once (U355); the card says it too.</summary>
    internal static async Task RemindAsync()
    {
        if (ComputerClaim.RestoreOnly) return;
        var now = DateTime.UtcNow;
        foreach (var backup in ServiceLocator.Config.Current.Backups.ToList())
        {
            if (Shown(backup, now) is not { } entry || !EndsSoon(entry, now) || entry.RemindedUtc is not null) continue;
            var text = ReminderText(backup, entry, now);
            var id = backup.Id;
            // Being saved: another look at the backups meanwhile, in this window
            // or one being closed, doesn't say it twice.
            if (!Reminding.TryAdd(id, true)) continue;
            try
            {
                // Said by another look since this one began.
                if (ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == id) is not { } latest || Shown(latest, now)?.RemindedUtc is not null) continue;
                await ServiceLocator.Config.UpdateAsync(cfg =>
                {
                    if (cfg.Backups.FirstOrDefault(b => b.Id == id) is { } b)
                        foreach (var e in Kept(b, now)) e.RemindedUtc = now;
                });
            }
            catch (Exception ex) { AppLogger.For(nameof(EarlierComputers)).Warning(ex, "Could not save that {Backup}'s reminder was shown", backup.Name); continue; }
            finally { Reminding.TryRemove(id, out _); }
            try { _ = ServiceLocator.Notifier.NotifyAsync(Tr.Format("Code_Backups_SLastBackupIsKept", backup.Name, entry.Computer, Date(entry.KeepUntilUtc)), text, NotificationSeverity.Warning); }
            catch (Exception ex) { AppLogger.For(nameof(EarlierComputers)).Debug(ex, "Could not show the reminder about {Computer}'s backups", entry.Computer); }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Reminding = new();
}
