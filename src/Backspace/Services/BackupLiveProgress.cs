using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Backspace.Services;

/// <summary>
/// Turns restic's progress on a running backup (its status messages: percent,
/// bytes and files done of the totals found so far) into one readable line
/// every few seconds (U112, 3 November 2026). Before, only the operation's
/// state was read, so a backup showed no progress at all while it uploaded at
/// full speed.
///
/// Restic counts the files while it backs them up, so its totals are only
/// what it has found so far until they stop growing, and its bytes done
/// include files that need nothing sent. A first backup of C:\ showed 91%
/// and "under a minute left" with most of the drive still uncounted, at
/// "622 MB/s" to Google Drive (U124, 4 November 2026). Until the count is
/// done, the percentage is of the size expected (the last backup's, or the
/// estimate) or none at all, and no time left is guessed; the speed is of
/// the data actually sent to the storage.
/// </summary>
internal sealed class BackupLiveProgress
{
    internal const string Prefix = "[progress] ";

    /// <summary>The backup's start before restic reports (U252); restic's
    /// first status ends it.</summary>
    internal BackupPreparation? Preparation { get; set; }

    /// <summary>The source went away while restic read it (U463).</summary>
    internal volatile bool SourceGone;
    /// <summary>A progress line at most this often, on the card and in the
    /// log (owner, 29 November 2026: "it shows a line every 5s, this is too
    /// much, 10s should be sufficient").</summary>
    internal static TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>How fast the time left follows a new estimate (U285, owner
    /// 29 November 2026: "the time left varies way too much, doesn't make
    /// sense even though speed doesn't vary too much"). Each estimate moves it
    /// by the share of this time that has passed, so a burst of small files or
    /// one large file read for a minute no longer swings it from 6 hours to 2
    /// days and back; a lasting change still shows within a few minutes.</summary>
    internal static TimeSpan LeftSmoothing = TimeSpan.FromMinutes(2);
    private (DateTime At, double Seconds)? _shownLeft;

    /// <summary>This run's <see cref="Interval"/> and <see cref="LeftSmoothing"/>; tests set their own.</summary>
    internal TimeSpan EmitEvery { get; init; } = Interval;
    internal TimeSpan Smoothing { get; init; } = LeftSmoothing;

    /// <summary>A time left, or none from 30 days up: nobody can use it, and
    /// while the bytes stand still (files on a failing disk, one after
    /// another) it grows beyond what a TimeSpan holds. That ended the backup
    /// itself (review, 30 December 2026, U463).</summary>
    internal static TimeSpan? Left(double seconds) =>
        seconds < TimeSpan.FromDays(30).TotalSeconds ? TimeSpan.FromSeconds(Math.Max(0, seconds)) : null;

    /// <summary>The time left to show: <paramref name="estimate"/> eased in
    /// from the one shown before (exponential smoothing by time).</summary>
    internal TimeSpan? Smoothed(TimeSpan? estimate, DateTime nowUtc)
    {
        if (estimate is not { } e) return null;
        var seconds = e.TotalSeconds;
        if (_shownLeft is { } shown && nowUtc > shown.At)
        {
            // What the earlier one says now that time has passed.
            var before = Math.Max(0, shown.Seconds - (nowUtc - shown.At).TotalSeconds);
            var weight = Smoothing <= TimeSpan.Zero ? 1 : 1 - Math.Exp(-(nowUtc - shown.At).TotalSeconds / Smoothing.TotalSeconds);
            seconds = before + weight * (seconds - before);
        }
        _shownLeft = (nowUtc, seconds);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>How long restic's totals must stay unchanged before they
    /// count as final. Its progress is recorded every second or so.</summary>
    internal static TimeSpan CountSettles = TimeSpan.FromSeconds(30);

    internal sealed record Sample(double Percent, long TotalBytes, long BytesDone, long TotalFiles, long FilesDone, string? CurrentFiles = null);

    private readonly Func<long> _expectedBytes;
    private readonly Func<long?>? _sentBytes;
    private DateTime _lastEmitted = DateTime.MinValue;
    // Bytes sent over the last half minute, for the speed: over 5 seconds it
    // jumped between a few bytes and megabytes as restic sent its data in
    // packs (U133).
    private readonly System.Collections.Generic.Queue<(DateTime At, long Bytes)> _sent = new();
    internal static TimeSpan SpeedWindow = TimeSpan.FromSeconds(30);
    // Whether new data is being sent at all (U133, 4 November 2026): restic
    // reports what it adds only at the end, and the engine's writes include
    // its own bookkeeping (folder listings, index, lock) while it reads files
    // already stored. That bookkeeping comes in occasional bursts: on
    // local_c's resumed run, the amount sent grew in under a third of the
    // five-second steps while restic read stored files, by a few KB or a
    // burst of up to 875 KB. An upload, however slow, grows it at every step. So new data is being sent when the amount grew
    // by at least ContinuousBytes in nearly every step of the last minute
    // (an upload of 1 KB/s or more), or by FlowBytes in two minutes (a fast
    // destination, where packs of 16 MiB go out in bursts).
    private readonly System.Collections.Generic.Queue<(DateTime At, long Bytes)> _flow = new();
    internal static TimeSpan FlowWindow = TimeSpan.FromMinutes(2);
    internal const long FlowBytes = 4L << 20;
    internal const long ContinuousBytes = 4 << 10;
    internal static TimeSpan ContinuousWindow = TimeSpan.FromMinutes(1);
    // Bytes done over the last minutes, for the time left.
    private readonly System.Collections.Generic.Queue<(DateTime At, long Bytes)> _recent = new();
    private (long Files, long Bytes)? _totals;

    /// <summary>How far back the pace for the time left is measured.</summary>
    internal static TimeSpan PaceWindow = TimeSpan.FromMinutes(5);
    /// <summary>A first backup's time left comes from its pace over this long
    /// (U315, 5 December 2026). On a tester's laptop the five-minute pace swung
    /// it between about 4 hours and 4 days within an hour, as the backup
    /// passed from folders of large files to folders of small ones, while the
    /// pace over half an hour stayed near 30 GB an hour throughout.</summary>
    internal static TimeSpan FirstBackupPaceWindow = TimeSpan.FromMinutes(30);
    private readonly System.Collections.Generic.Queue<(DateTime At, long Bytes)> _long = new();
    /// <summary>The recent pace that can only make the time left longer (U140).</summary>
    internal static TimeSpan RecentPaceWindow = TimeSpan.FromMinutes(1);
    private DateTime _totalsSince;
    private Sample? _last;

    /// <param name="expectedBytes">The size this backup is expected to read
    /// (the last backup's, or the estimate), or 0 when unknown.</param>
    /// <param name="sentBytes">How much the engine has stored so far, or null
    /// when it can't tell (measured from the engine's writes on Windows).</param>
    internal BackupLiveProgress(long expectedBytes = 0, Func<long?>? sentBytes = null)
        : this(() => expectedBytes, sentBytes) { }

    /// <param name="expectedBytes">The size expected so far: it can become
    /// known while the backup runs (the engine's own count of the source).</param>
    internal BackupLiveProgress(Func<long> expectedBytes, Func<long?>? sentBytes, ChangePlanner? changes = null)
        : this(expectedBytes, sentBytes, changes is null ? null : () => changes.Plan, changes is null ? null : () => changes.PreviousPace,
              changes is null ? null : () => changes.Listed, changes is null ? null : () => changes.Settled) { }

    /// <param name="plan">What this backup will read (U144), once known.</param>
    /// <param name="previousPace">The pace the last backup measured, if any.</param>
    /// <param name="listed">Files and bytes of Backspace's own listing of the
    /// source, once done: restic reports no totals with --no-scan (U145).</param>
    internal BackupLiveProgress(Func<long> expectedBytes, Func<long?>? sentBytes, Func<ChangePlan?>? plan, Func<(double FilesPerSecond, double BytesPerSecond)?>? previousPace,
        Func<(long Files, long Bytes)?>? listed = null, Func<bool>? settled = null)
    {
        _settled = settled;
        _expectedBytes = expectedBytes;
        _sentBytes = sentBytes;
        _plan = plan;
        _previousPace = previousPace;
        _listed = listed;
    }

    private readonly Func<(long Files, long Bytes)?>? _listed;

    // ---- U144: progress of the work, once the changes are known ----
    private readonly Func<ChangePlan?>? _plan;
    private readonly Func<bool>? _settled;
    private readonly Func<(double FilesPerSecond, double BytesPerSecond)?>? _previousPace;
    private ChangePlan? _activePlan;
    private DateTime _planSince;
    /// <summary>Bytes of changes that cost as much time as checking one
    /// unchanged file, fixed for the run so the percentage only grows.</summary>
    private double _bytesPerFile;
    private double _filesPerSecond, _bytesPerSecond;
    private bool _measuredFiles, _measuredBytes;
    private (DateTime At, long Unchanged, long Changed)? _lastWork;
    /// <summary>First guesses until the run measures its own: a walk of C:
    /// checks about 1,500 unchanged files a second; 5 MB/s is a common upload.</summary>
    internal const double DefaultFilesPerSecond = 1_500, DefaultBytesPerSecond = 5_000_000;
    /// <summary>How much a new five-second measure moves the pace.</summary>
    internal const double PaceWeight = 0.25;

    /// <summary>The pace this run measured, for the next run's first guess.</summary>
    internal (double FilesPerSecond, double BytesPerSecond)? MeasuredPace
        => _measuredFiles || _measuredBytes ? (_filesPerSecond, _bytesPerSecond) : null;

    /// <summary>Called once, when restic first reports files or bytes read:
    /// its Windows snapshot exists by then (VssSnapshotGate, U156).</summary>
    internal Action? Reading { get; set; }

    /// <summary>No earlier backup of this source here: every file read is
    /// backed up, so the line says "files backed up", not "files checked"
    /// (U280, owner 29 November 2026: "on a first backup it'd make sense to
    /// say backed up").</summary>
    internal bool FirstBackup { get; set; }

    /// <summary>How far earlier, interrupted attempts at this first backup
    /// read (bytes): restic reads the files in the same order, so up to there
    /// the data is stored already and read again without upload (U315).</summary>
    internal long StoredBefore { get; set; }

    /// <summary>The pace of new data (bytes read a second) an earlier attempt
    /// measured, until this one has measured five minutes of its own.</summary>
    internal double? NewDataPaceBefore { get; set; }

    /// <summary>The pace of new data this attempt measured over at least five
    /// minutes, for the next attempt.</summary>
    internal double? NewDataPace { get; private set; }

    /// <summary>Told at most once a minute how far this first backup read and
    /// its pace of new data, so an attempt cut short, even by a crash, leaves
    /// them for the next (U315).</summary>
    internal Action<long, double?>? Reached { get; set; }
    private DateTime _reachedSaved;
    private bool _rereading;
    private (DateTime At, long Bytes)? _previous;
    private long _newBytes;
    private TimeSpan _newTime;

    /// <summary>Reading again what an interrupted attempt stored (U315): the
    /// line says so, and the whole backup's pace leaves it out. Said by its
    /// purpose (owner, 14 December 2026, U396: "reading again" sounded like
    /// wasted time); on hover and in the run's log, never on the card's line.</summary>
    internal const string RereadingText = "confirming what the interrupted attempt already uploaded, without sending it again";

    /// <summary>New and changed files named as they were backed up (U285).</summary>
    internal long NamedFiles { get; set; }

    /// <summary>Files restic could not read from the Windows shadow copy
    /// (its path is on the shadow copy's device).</summary>
    internal int ShadowCopyErrors;

    /// <summary>Why restic read the files straight from the disk: Windows
    /// couldn't make its shadow copy (U402); null when it could.</summary>
    internal string? ShadowCopyRefused;

    /// <summary>A file restic couldn't read because Windows deleted the
    /// shadow copy it read from (U402).</summary>
    internal volatile bool ShadowCopyGone;

    /// <summary>restic was stopped as the shadow copy went or was refused
    /// (U402): no snapshot was saved; the backup is made again.</summary>
    internal bool ShadowCopyStopped;

    private readonly object _unreadGate = new();
    private int _unread;
    private readonly System.Collections.Generic.List<ResticFileError.Described> _unreadExamples = new();

    /// <summary>Every file or folder restic couldn't read, grouped, for an
    /// email with details (U419).</summary>
    internal readonly ProblemDigest Problems = new();

    /// <summary>A file or folder restic couldn't read (U375).</summary>
    internal void NoteUnread(ResticFileError.Described file)
    {
        Problems.Add(file.Item, file.Reason);
        lock (_unreadGate)
        {
            _unread++;
            if (_unreadExamples.Count < 3) _unreadExamples.Add(file);
        }
    }

    /// <summary>The run's result when files couldn't be read: how many, the
    /// first with its reason, and where the rest are; null when none were.
    /// "232 files or folders couldn't be read, for example C:\Users\me\Searches
    /// (the shadow copy … was gone …). The log lists each one."</summary>
    internal string? UnreadText()
    {
        lock (_unreadGate)
        {
            if (_unread == 0) return null;
            var first = _unreadExamples[0];
            return _unread == 1
                ? $"1 file or folder couldn't be read: {first.Item} ({first.Reason}). The rest of the backup is saved."
                : $"{_unread:N0} files or folders couldn't be read, for example {first.Item} ({first.Reason}). The rest of the backup is saved; the log lists each one.";
        }
    }

    /// <summary>"checked", or "backed up" on a first backup (U280).</summary>
    private static string Verb(bool firstBackup) => firstBackup ? "backed up" : "checked";

    /// <summary>Called when the engine holds the backup back for another task.</summary>
    internal Action? HeldBack { get; set; }

    /// <summary>The line to show now for a status sample (restic's own status
    /// message, <see cref="FromResticStatus"/>), or null when it is too soon
    /// or nothing changed.</summary>
    internal string? NextStatus(Sample? status, DateTime nowUtc)
    {
        if (status is not { } sample) return null;
        if ((sample.FilesDone > 0 || sample.BytesDone > 0) && Reading is { } reading)
        {
            Reading = null;
            reading();
        }
        // Restic run with --no-scan (U145) reports no totals at all: Backspace's
        // own listing of the source stands in for them, marked "~", and until
        // it is done the run is still counting.
        var ownTotals = sample.TotalFiles == 0 && sample.TotalBytes == 0;
        bool counting;
        if (ownTotals)
        {
            (long Files, long Bytes)? listed = null;
            try { listed = _listed?.Invoke(); } catch (Exception) { }
            counting = listed is null;
            if (listed is { } l)
            {
                var bytes = Math.Max(l.Bytes, sample.BytesDone);
                sample = sample with
                {
                    TotalFiles = Math.Max(l.Files, sample.FilesDone),
                    TotalBytes = bytes,
                    Percent = bytes > 0 ? 100.0 * sample.BytesDone / bytes : 0,
                };
            }
        }
        else
        {
            if (_totals != (sample.TotalFiles, sample.TotalBytes))
                (_totals, _totalsSince) = ((sample.TotalFiles, sample.TotalBytes), nowUtc);
            counting = nowUtc - _totalsSince < CountSettles;
        }
        if (_last == sample || nowUtc - _lastEmitted < EmitEvery) return null;
        _lastEmitted = nowUtc;
        _last = sample;

        long? sent = null;
        double? rate = null;
        // Whether new data is being sent, once the amount sent has been
        // watched for a whole FlowWindow; null when it can't be told.
        bool? sending = null;
        try { sent = _sentBytes?.Invoke(); } catch (Exception) { }
        if (sent is { } stored)
        {
            _sent.Enqueue((nowUtc, stored));
            while (_sent.Count > 2 && nowUtc - _sent.ElementAt(1).At >= SpeedWindow) _sent.Dequeue();
            _flow.Enqueue((nowUtc, stored));
            while (_flow.Count > 2 && nowUtc - _flow.ElementAt(1).At >= FlowWindow) _flow.Dequeue();
            var flowing = stored - _flow.Peek().Bytes >= FlowBytes || Continuous(nowUtc);
            if (nowUtc - _flow.Peek().At >= FlowWindow - TimeSpan.FromSeconds(15)) sending = flowing;
            if (flowing && _sent.Peek() is var from && nowUtc > from.At && stored > from.Bytes)
                rate = (stored - from.Bytes) / (nowUtc - from.At).TotalSeconds;
        }

        // Time left from the pace of the last few minutes, once the total is
        // known (U115). Not the average since the start: files already stored
        // are read at hundreds of MB/s, new data at the upload's pace, and
        // local_c said "about 23 min left" with 89 GB to upload at about
        // 5 MB/s (4 November 2026).
        // A first backup after an interrupted one first reads again what that
        // one stored, at the disk's pace, then new data at the upload's (U315,
        // owner, 5 December 2026: D:\ resumed at 19% said "about 29m left" for
        // 504 GB to Google Drive). The time left counts the two apart: what
        // is stored ahead at the pace of reading it, the rest at the pace of
        // new data, never the one for the other.
        var rereading = FirstBackup && (sample.BytesDone < StoredBefore || sending == false);
        _rereading = rereading;
        // The pace of new data counts only the time and bytes spent on it: a
        // clock that stops while stored data is read again.
        // Once the amount sent can be watched, only while new data is sent.
        var countsAsNew = !rereading && (!FirstBackup || sending == true || sent is null);
        if (_previous is { } previous && sample.BytesDone >= previous.Bytes && countsAsNew)
        {
            _newBytes += sample.BytesDone - Math.Max(previous.Bytes, Math.Min(StoredBefore, sample.BytesDone));
            if (nowUtc > previous.At) _newTime += nowUtc - previous.At;
        }
        _previous = (nowUtc, sample.BytesDone);
        if (sample.BytesDone > 0)
        {
            _recent.Enqueue((nowUtc, sample.BytesDone));
            if (countsAsNew && _newBytes > 0) _long.Enqueue((DateTime.MinValue + _newTime, _newBytes));
        }
        // Keep one sample at least a window old as the starting point.
        while (_recent.Count > 2 && nowUtc - _recent.ElementAt(1).At >= PaceWindow) _recent.Dequeue();
        while (_long.Count > 2 && _long.Last().At - _long.ElementAt(1).At >= FirstBackupPaceWindow) _long.Dequeue();
        TimeSpan? left = null;
        if (FirstBackup)
        {
            // New data: no change is coming that the long pace would miss, so
            // the steady pace over half an hour beats the latest burst or lull.
            // Until five minutes of it are measured, the pace an earlier
            // attempt measured on new data, if any.
            double? measured = _long.Count >= 2 && _long.Peek() is var start && _long.Last().At - start.At >= TimeSpan.FromSeconds(10)
                && _long.Last().Bytes > start.Bytes
                ? (_long.Last().Bytes - start.Bytes) / (_long.Last().At - start.At).TotalSeconds : null;
            var measuredLong = measured is not null && _long.Last().At - _long.Peek().At >= TimeSpan.FromMinutes(5);
            var newPace = measuredLong ? measured : NewDataPaceBefore ?? measured;
            if (measuredLong) NewDataPace = measured;
            if (!counting && sample.TotalBytes > sample.BytesDone && newPace is > 0 and var pace)
            {
                var storedAhead = Math.Max(0, StoredBefore - sample.BytesDone);
                var seconds = (sample.TotalBytes - Math.Max(sample.BytesDone, StoredBefore)) / pace;
                if (storedAhead > 0)
                {
                    // Read again at the pace of the last minutes.
                    var reread = _recent.Count >= 2 && _recent.Peek() is var from && nowUtc - from.At >= TimeSpan.FromSeconds(10) && sample.BytesDone > from.Bytes
                        ? (sample.BytesDone - from.Bytes) / (nowUtc - from.At).TotalSeconds : (double?)null;
                    seconds = reread is > 0 and var r ? seconds + storedAhead / r : double.NaN;
                }
                left = Left(seconds); // none for NaN
            }
            if (Reached is { } reached && nowUtc - _reachedSaved >= TimeSpan.FromMinutes(1))
            {
                _reachedSaved = nowUtc;
                try { reached(Math.Max(sample.BytesDone, StoredBefore), NewDataPace); } catch (Exception) { }
            }
        }
        else if (!counting && _recent.Count >= 2 && _recent.Peek() is var first && nowUtc - first.At >= TimeSpan.FromSeconds(10)
            && sample.BytesDone > first.Bytes && sample.TotalBytes > sample.BytesDone)
        {
            var pace = (sample.BytesDone - first.Bytes) / (nowUtc - first.At).TotalSeconds;
            // The slower of that and the last minute's pace (U140, 5 November
            // 2026): after minutes of unchanged files read at hundreds of MB/s,
            // local_c reached a large changed file and said "about 2 min left"
            // while sending it at 3.8 MB/s with 18 GB to go. Restic can't say
            // which of the remaining files are new, so the estimate follows the
            // slowdown at once and recovers when the pace does.
            if (_recent.LastOrDefault(r => nowUtc - r.At >= RecentPaceWindow) is { At: var at } recent && at > first.At
                && sample.BytesDone >= recent.Bytes)
                pace = Math.Min(pace, Math.Max(1, sample.BytesDone - recent.Bytes) / (nowUtc - at).TotalSeconds);
            left = Left((sample.TotalBytes - sample.BytesDone) / pace);
        }
        long expected = 0;
        try { expected = _expectedBytes(); } catch (Exception) { }
        if (PlanLine(sample, counting || ownTotals, nowUtc, sent, rate) is { } planned) return Finishing(planned);
        var line = Format(sample, counting, expected, sent, rate, Smoothed(left, nowUtc), ownTotals, FirstBackup);
        if (_rereading)
        {
            // Said before the time left: "… · confirming what the interrupted attempt already uploaded, without sending it again · 9h left".
            var at = line.EndsWith(" left", StringComparison.Ordinal) ? line.LastIndexOf(" · ", StringComparison.Ordinal) : -1;
            line = at < 0 ? line + " · " + RereadingText : line[..at] + " · " + RereadingText + line[at..];
        }
        return Finishing(line);
    }

    /// <summary>Everything is read but restic still sends the last data and
    /// saves the snapshot: on a slow upload that can take long, and the card
    /// sat at "100% · Backing up" with Stop for an hour (owner, 16 November
    /// 2026). Until the run ends it says 99.9% and "Finishing".</summary>
    internal static string Finishing(string line)
    {
        const string done = Prefix + "100.0% · Backing up";
        return line.StartsWith(done, StringComparison.Ordinal)
            ? Prefix + "99.9% · Finishing: sending the last data" + line[done.Length..]
            : line;
    }

    // Files restic finished before the changes were known (seconds); null once
    // they won't be (no listing to compare with).
    private System.Collections.Generic.List<(string Path, bool Read)>? _finishedEarly = new();

    /// <summary>restic finished a file (its verbose_status, for each one): what
    /// counts as done once the changes are known (U467).</summary>
    internal void FileFinished(JsonElement status)
    {
        if (FirstBackup || _plan is null || status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty("action", out var action) || action.GetString() is not { } did || did is not ("new" or "modified" or "unchanged")
            || !status.TryGetProperty("item", out var item) || item.GetString() is not { Length: > 0 } path || path[^1] is '/' or '\\') return;
        if (_activePlan is { } plan) plan.Finished(path, did != "unchanged");
        else _finishedEarly?.Add((path, did != "unchanged"));
    }

    /// <summary>The line once the changes are known (U144): the percentage and
    /// the time left are of the work (unchanged files to check, changed bytes
    /// to read and send), not of the source's size.</summary>
    private string? PlanLine(Sample sample, bool counting, DateTime nowUtc, long? sent, double? rate)
    {
        if (_activePlan is null)
        {
            ChangePlan? plan = null;
            var settled = _settled?.Invoke() == true;
            try { plan = _plan?.Invoke(); } catch (Exception) { }
            if (plan is null)
            {
                if (settled) _finishedEarly = null;
                return null;
            }
            (double FilesPerSecond, double BytesPerSecond)? previous = null;
            try { previous = _previousPace?.Invoke(); } catch (Exception) { }
            (_filesPerSecond, _bytesPerSecond) = previous ?? (DefaultFilesPerSecond, DefaultBytesPerSecond);
            _bytesPerFile = _bytesPerSecond / _filesPerSecond;
            (_activePlan, _planSince) = (plan, nowUtc);
            foreach (var (path, read) in _finishedEarly ?? []) plan.Finished(path, read);
            _finishedEarly = null;
        }
        var p = _activePlan;
        var (unchanged, changed) = p.Done(sample.CurrentFiles, sample.BytesDone);
        var changedTotal = Math.Max(p.ChangedBytes, changed);
        MeasurePace(nowUtc, unchanged, changed);
        var total = p.UnchangedFiles * _bytesPerFile + changedTotal;
        var percent = total <= 0 ? 100 : 100 * (unchanged * _bytesPerFile + changed) / total;
        TimeSpan? left = Smoothed(nowUtc - _planSince >= TimeSpan.FromSeconds(20)
            ? Left((p.UnchangedFiles - unchanged) / _filesPerSecond + (changedTotal - changed) / _bytesPerSecond)
            : null, nowUtc);
        static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        // Said as the actions, in the order the work happens (U155, 7 November
        // 2026): "changes 1.0 / ~15 GB … 50 MB sent" left the owner asking why
        // the changes and the amount sent differ. Files are checked, the
        // changed ones backed up (owner, 7 November: "read" was misleading),
        // and only data the storage lacks is uploaded.
        var parts = new System.Collections.Generic.List<string>
        {
            Math.Clamp(percent, 0, 100).ToString("0.0", CultureInfo.InvariantCulture) + "%",
            "Backing up",
            counting
                ? $"{Count(sample.FilesDone)} of ~{Count(p.Files)} files {Verb(FirstBackup)} (~{Bytes(p.TotalBytes)})"
                : $"{Count(sample.FilesDone)} of {Count(sample.TotalFiles)} files {Verb(FirstBackup)} ({Bytes(sample.TotalBytes)})",
            changedTotal <= 0 ? "no changed files" : Of(changed, changedTotal, estimated: true) + " changed files backed up",
        };
        if (Uploaded(sent, rate) is { } uploaded) parts.Add(uploaded);
        if (left is { } l) parts.Add(TimeLeft(l));
        return Prefix + string.Join(" · ", parts);
    }

    /// <summary>"50 MB of new data uploaded, 1.7 MB/s": a speed only while
    /// new data is being sent (see FlowBytes), however slow.</summary>
    private static string? Uploaded(long? sent, double? rate) => sent is not { } s ? null
        : rate is > 0 and var r ? $"{Bytes(s)} of new data uploaded, {Bytes(Math.Max(1, (long)r))}/s"
        : $"{Bytes(s)} of new data uploaded";

    /// <summary>Shares each step's time between checking and reading changes in
    /// proportion to the current pace, and moves each pace towards what the
    /// step showed. A slowdown therefore shows within a few steps (U140).</summary>
    private void MeasurePace(DateTime nowUtc, long unchanged, long changed)
    {
        if (_lastWork is not { } last) { _lastWork = (nowUtc, unchanged, changed); return; }
        var seconds = (nowUtc - last.At).TotalSeconds;
        var du = Math.Max(0, unchanged - last.Unchanged);
        var dc = Math.Max(0, changed - last.Changed);
        _lastWork = (nowUtc, unchanged, changed);
        if (seconds <= 0 || du + dc == 0) return;
        var tu = du / _filesPerSecond;
        var tc = dc / _bytesPerSecond;
        if (du > 0)
        {
            var share = seconds * tu / (tu + tc);
            _filesPerSecond = Math.Max(1, (1 - PaceWeight) * _filesPerSecond + PaceWeight * du / share);
            _measuredFiles = true;
        }
        if (dc > 0)
        {
            var share = seconds * tc / (tu + tc);
            _bytesPerSecond = Math.Max(1, (1 - PaceWeight) * _bytesPerSecond + PaceWeight * dc / share);
            _measuredBytes = true;
        }
    }

    /// <summary>Whether the amount sent grew by at least <see cref="ContinuousBytes"/>
    /// in all but one of the steps of the last <see cref="ContinuousWindow"/>
    /// (at least six steps): an upload going on, however slow.</summary>
    private bool Continuous(DateTime nowUtc)
    {
        var recent = _flow.Where(s => nowUtc - s.At <= ContinuousWindow + TimeSpan.FromSeconds(1)).ToArray();
        if (recent.Length < 7) return false;
        var steps = recent.Zip(recent.Skip(1), (a, b) => b.Bytes - a.Bytes).ToArray();
        return steps.Count(d => d >= ContinuousBytes) >= steps.Length - 1;
    }

    /// <summary>restic's own status message (<c>backup --json</c>, message_type
    /// "status", U175); percent_done is a fraction.</summary>
    internal static Sample? FromResticStatus(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object) return null;
        string? current = null;
        if (status.TryGetProperty("current_files", out var files) && files.ValueKind == JsonValueKind.Array)
            current = string.Join('\n', files.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()));
        return new(Number(status, "percent_done") * 100, (long)Number(status, "total_bytes"), (long)Number(status, "bytes_done"),
            (long)Number(status, "total_files"), (long)Number(status, "files_done"), current);
    }

    // A number, or one written as a string.
    private static double Number(JsonElement element, string name)
        => !element.TryGetProperty(name, out var value) ? 0
            : value.ValueKind == JsonValueKind.Number ? value.GetDouble()
            : value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    /// <param name="ownTotals">The totals are Backspace's listing of the
    /// source, not restic's count (--no-scan, U145): shown with "~".</param>
    /// <param name="firstBackup">No earlier backup: "files backed up" (U280).</param>
    internal static string Format(Sample sample, bool counting, long expectedBytes, long? sentBytes, double? sentPerSecond, TimeSpan? left = null, bool ownTotals = false,
        bool firstBackup = false)
    {
        var verb = Verb(firstBackup);
        static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        // While counting, a share of what was found so far would be too
        // optimistic: use the size expected (or what was found, if more),
        // or show no percentage yet.
        var expected = counting && expectedBytes > 0;
        if (expected) expectedBytes = Math.Max(expectedBytes, sample.TotalBytes);
        var percent = !counting ? sample.Percent : expected ? 100.0 * sample.BytesDone / expectedBytes : 0;
        var parts = new System.Collections.Generic.List<string>
        {
            Math.Clamp(percent, 0, 100).ToString("0.0", CultureInfo.InvariantCulture) + "%",
            sample.BytesDone == 0 && sample.FilesDone == 0 ? "Scanning" : "Backing up",
        };
        // Compact, so it fits on the card (U133, 4 November 2026), and said as
        // the action (U155): "88,211 of 109,320+ files checked (30 of ~178 GB)"
        // while restic is still counting. "~" marks Backspace's own count of
        // the source, not yet restic's; "+" a file total that is still growing.
        var size = !counting ? Of(sample.BytesDone, sample.TotalBytes, estimated: ownTotals)
            : expected ? Of(sample.BytesDone, expectedBytes, estimated: true) : Bytes(sample.BytesDone);
        parts.Add(!counting ? $"{Count(sample.FilesDone)} of {(ownTotals ? "~" : "")}{Count(sample.TotalFiles)} files {verb} ({size})"
            // Nothing counted yet: restic counts nothing, Backspace's listing
            // is not done.
            : ownTotals ? $"{Count(sample.FilesDone)} files {verb} ({size})"
            : $"{Count(sample.FilesDone)} of {Count(sample.TotalFiles)}+ files {verb} ({size})");
        // A speed only while new data is being sent (see FlowBytes), however
        // slow: restic's own bookkeeping alone is no upload.
        if (Uploaded(sentBytes, sentPerSecond) is { } uploaded) parts.Add(uploaded);
        if (left is { } remaining) parts.Add(TimeLeft(remaining));
        return Prefix + string.Join(" · ", parts);
    }

    /// <summary>The size counted for this run ("190 GB"), once the count is
    /// complete: restic's, or Backspace's listing of the source with --no-scan
    /// ("~", U145), shown together with its file total. Not the size expected
    /// while still counting ("+" after the files, or no file total). Null
    /// otherwise (U141).</summary>
    internal static string? CountedTotal(string detail)
    {
        detail ??= "";
        const string size = @"[0-9][0-9.]* (?:B|KB|MB|GB|TB)";
        // "504,701 of 601,922 files checked (172 of 190 GB)", "~" on both
        // totals for Backspace's own listing (U155 wording).
        var m = System.Text.RegularExpressions.Regex.Match(detail, @"[0-9,]+ of (?<own>~?)[0-9,]+ files (?:checked|backed up) \([^()]*? of \k<own>(?<total>" + size + @")\)");
        if (m.Success) return m.Groups["total"].Value;
        // With the changes known (U144): "504,701 of 601,922 files checked (190 GB)".
        m = System.Text.RegularExpressions.Regex.Match(detail, @"[0-9,]+ of ~?[0-9,]+ files (?:checked|backed up) \(~?(?<total>" + size + @")\)");
        if (m.Success) return m.Groups["total"].Value;
        // Lines written before U155, by a backup an older version started.
        m = System.Text.RegularExpressions.Regex.Match(detail, @"· (?!changes )[^·/]+ / (?<own>~?)(?<total>[0-9][^·]*?) · [0-9,]+ / \k<own>[0-9,]+ files(?!,)");
        if (m.Success) return m.Groups["total"].Value;
        m = System.Text.RegularExpressions.Regex.Match(detail, @"· [0-9,]+ / ~?[0-9,]+ files, ~?(?<total>[0-9][^·]*?)( ·|$)");
        return m.Success ? m.Groups["total"].Value.Trim() : null;
    }

    /// <summary>"30 of 178 GB", or "880 MB of 178 GB" when the units differ.</summary>
    internal static string Of(long done, long total, bool estimated)
    {
        var (a, b) = (Bytes(done), Bytes(total));
        var unit = b[(b.LastIndexOf(' ') + 1)..];
        var head = a.EndsWith(" " + unit, StringComparison.Ordinal) ? a[..^(unit.Length + 1)] : a;
        return $"{head} of {(estimated ? "~" : "")}{b}";
    }

    internal static string TimeLeft(TimeSpan left) =>
        left < TimeSpan.FromMinutes(1) ? "under a minute left"
        // Without "about" (U417, owner, 19 December 2026: "Dropbox doesn't show
        // 'about'"): the line is short, and a time left is an estimate anyway.
        : left < TimeSpan.FromHours(1) ? $"{Math.Ceiling(left.TotalMinutes):0}m left"
        : $"{HumanFormat.Duration(TimeSpan.FromMinutes(Math.Floor(left.TotalMinutes)))} left";

    // In units of 1,024, like the sizes on the backup card and in Windows:
    // the card said "about 177.69 GB" for the 190.8 billion bytes the
    // progress line called "190 GB" (U123).
    internal static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes; var unit = 0;
        while (value >= 1000 && unit < units.Length - 1) { value /= 1024; unit++; }
        return (unit == 0 ? value.ToString("0", CultureInfo.InvariantCulture) : value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture)) + " " + units[unit];
    }

    /// <summary>"141 GB" back to bytes (units of 1,024, as <see cref="Bytes"/>).</summary>
    internal static long? ParseBytes(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"^~?(?<n>[0-9]+(?:\.[0-9]+)?) (?<u>B|KB|MB|GB|TB)$");
        if (!m.Success) return null;
        var power = Array.IndexOf(new[] { "B", "KB", "MB", "GB", "TB" }, m.Groups["u"].Value);
        return (long)(double.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture) * Math.Pow(1024, power));
    }

    /// <summary>The size of the source a progress line names: "(92 of ~141 GB)"
    /// or "(~141 GB)" after the files, counted or estimated. Null without one.</summary>
    internal static long? SourceBytes(string detail)
    {
        // A bare size is the source's only after "N of M files" (the changes
        // known); while counting ("1,200 files", "N of M+ files") it is what
        // was read so far.
        var m = System.Text.RegularExpressions.Regex.Match(detail ?? "",
            @"(?<count>of ~?[0-9,]+(?<plus>\+)? )?files (?:checked|backed up) \((?<of>[^()]*? of )?(?<total>~?[0-9][0-9.]* (?:B|KB|MB|GB|TB))\)");
        if (!m.Success || (!m.Groups["of"].Success && (!m.Groups["count"].Success || m.Groups["plus"].Success))) return null;
        return ParseBytes(m.Groups["total"].Value);
    }

    /// <summary>The files a progress line says: "88,211 of 109,320 files
    /// checked" (exact), "of ~109,320" (Backspace's own count) or "of
    /// 109,320+" (still counting); Total is 0 when none is said yet.</summary>
    internal static (long Done, long Total, bool Exact, string Verb)? FilesOf(string detail)
    {
        var m = System.Text.RegularExpressions.Regex.Match(detail ?? "",
            @"(?<done>[0-9,]+) (?:of (?<own>~?)(?<total>[0-9,]+)(?<plus>\+)? )?files (?<verb>checked|backed up)");
        if (!m.Success) return null;
        static long N(string text) => long.Parse(text.Replace(",", ""), CultureInfo.InvariantCulture);
        var total = m.Groups["total"].Success ? N(m.Groups["total"].Value) : 0;
        return (N(m.Groups["done"].Value), total, total > 0 && m.Groups["own"].Value.Length == 0 && !m.Groups["plus"].Success, m.Groups["verb"].Value);
    }

    /// <summary>The upload's speed a progress line says ("1.7 MB/s"), while
    /// new data is sent; null otherwise.</summary>
    internal static string? SpeedOf(string detail)
    {
        var m = System.Text.RegularExpressions.Regex.Match(detail ?? "", @"of new data uploaded, (?<speed>[0-9][0-9.]* (?:B|KB|MB|GB|TB)/s)");
        return m.Success ? m.Groups["speed"].Value : null;
    }

    /// <summary>The time left a progress line says, as <see cref="TimeLeft"/> wrote it.</summary>
    internal static TimeSpan? LeftOf(string detail)
    {
        detail ??= "";
        if (detail.Contains("under a minute left", StringComparison.Ordinal)) return TimeSpan.FromSeconds(30);
        // "about" before U417, kept for a line an older version wrote.
        var m = System.Text.RegularExpressions.Regex.Match(detail, @"(?<![\w.,])(?:about )?(?=\d)(?:(?<d>\d+)d ?)?(?:(?<h>\d+)h ?)?(?:(?<m>\d+)m ?)?(?:(?<s>\d+)s)? left");
        if (!m.Success || !(m.Groups["d"].Success || m.Groups["h"].Success || m.Groups["m"].Success || m.Groups["s"].Success)) return null;
        int Part(string g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        return new TimeSpan(Part("d"), Part("h"), Part("m"), Part("s"));
    }

    internal const string RecapPrefix = "[recap] ";

    /// <summary>The closing summary of a finished backup (U112), from restic's own summary
    /// message (U175). A failed or cancelled run has none.</summary>
    internal static string RecapOf(ResticBackupSummary s)
    {
        static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        var duration = TimeSpan.FromSeconds(s.TotalDuration);
        return RecapPrefix + string.Join(" · ",
            $"Backup complete: {Count(s.TotalFilesProcessed)} files ({Bytes(s.TotalBytesProcessed)}) checked",
            $"{Count(s.FilesNew)} new, {Count(s.FilesChanged)} changed, {Count(s.FilesUnmodified)} unchanged",
            $"{Bytes(s.DataAdded)} added to the storage",
            "took " + HumanFormat.Duration(duration))
            // The snapshot it made (U115).
            + (s.SnapshotId is { Length: >= 8 } snapshot ? $" · snapshot {snapshot[..8]}" : "");
    }

    /// <summary>New and changed files and the data added, from restic's
    /// summary of a finished backup (U142).</summary>
    internal static (int New, int Changed, long Added) StatsOf(ResticBackupSummary s) => ((int)s.FilesNew, (int)s.FilesChanged, s.DataAdded);

    /// <summary>restic's own summary message (<c>backup --json</c>, message_type
    /// "summary"), or null when it is not one.</summary>
    internal static ResticBackupSummary? FromResticSummary(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object) return null;
        return new((long)Number(s, "files_new"), (long)Number(s, "files_changed"), (long)Number(s, "files_unmodified"),
            (long)Number(s, "data_added"), (long)Number(s, "total_files_processed"), (long)Number(s, "total_bytes_processed"),
            Number(s, "total_duration"), s.TryGetProperty("snapshot_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null);
    }

    private static readonly System.Text.RegularExpressions.Regex StatsRx = new(
        @"· ([\d,]+) new, ([\d,]+) changed, [\d,]+ unchanged · (\d+(?:\.\d)?) (B|KB|MB|GB|TB) added", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The same figures read back from a recap line, for runs saved
    /// before they were recorded (to the precision the line shows).</summary>
    internal static (int New, int Changed, long Added)? StatsFromRecap(string line)
    {
        if (!line.StartsWith(RecapPrefix, StringComparison.Ordinal) || StatsRx.Match(line) is not { Success: true } m) return null;
        var scale = Array.IndexOf(new[] { "B", "KB", "MB", "GB", "TB" }, m.Groups[4].Value);
        return (int.Parse(m.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[2].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture),
            (long)(double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) * Math.Pow(1024, scale)));
    }

    /// <summary>The recap's figures from the end of a run's log, or null.</summary>
    internal static (int New, int Changed, long Added)? StatsFromLog(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
            using var file = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
            file.Position = Math.Max(0, file.Length - 64 * 1024);
            using var reader = new System.IO.StreamReader(file);
            (int, int, long)? found = null;
            while (reader.ReadLine() is { } line)
                if (StatsFromRecap(line) is { } stats) found = stats;
            return found;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly System.Text.RegularExpressions.Regex CheckedRx = new(
        @"^\[recap\] Backup complete: [\d,]+ files \((\d+(?:\.\d)?) (B|KB|MB|GB|TB)\) checked", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The size a finished backup read, from its recap line, to the
    /// precision the line shows (three figures), or null for any other line.</summary>
    internal static long? CheckedBytes(string line)
    {
        if (!line.StartsWith(RecapPrefix, StringComparison.Ordinal) || CheckedRx.Match(line) is not { Success: true } m) return null;
        var scale = Array.IndexOf(new[] { "B", "KB", "MB", "GB", "TB" }, m.Groups[2].Value);
        return (long)(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * Math.Pow(1024, scale));
    }

    internal const string FilePrefix = "[file] ";

    /// <summary>One line per file a backup added, changed or removed, from
    /// <c>restic diff</c> (U115). Other output
    /// (the totals restic prints at the end) is left out.</summary>
    internal static string? FileLine(string diffLine)
    {
        // restic prints "%-5s%v": the change, padded to five, then the path.
        if (diffLine.Length < 7 || diffLine[5] != '/') return null;
        var change = diffLine[..5].TrimEnd();
        if (change.Length == 0 || change.Any(c => c is not ('+' or '-' or 'M' or 'T' or 'U' or '?'))) return null;
        var path = diffLine[5..].TrimEnd();
        if (path.EndsWith('/')) return null; // folders: the files in them are listed
        // The list of what the backup could not read (U421): not a file of the source.
        if (path == ResticEngine.NotReadFilePath) return null;
        // restic writes paths as /C/Users/…; show them as Windows paths.
        if (OperatingSystem.IsWindows() && path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == '/')
            path = path[1] + ":" + path[2..].Replace('/', '\\');
        var action = change.Contains('+') ? "added" : change.Contains('-') ? "removed" : change.Contains('M') ? "changed"
            : change.Contains('T') ? "type changed" : "details changed";
        return $"{FilePrefix}{action}: {path}";
    }

    /// <summary>A file of a first backup, from <c>restic ls --json</c>: every
    /// file is new. Folders and the snapshot header are left out.</summary>
    internal static string? ListedFileLine(string json)
    {
        if (!json.StartsWith('{')) return null;
        try
        {
            using var node = JsonDocument.Parse(json);
            var root = node.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "file"
                || !root.TryGetProperty("path", out var path) || path.GetString() is not { Length: > 0 } value) return null;
            return FileLine("+    " + value);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>What the card shows for a progress line: the text after its percentage.</summary>
    internal static string? Detail(string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var separator = line.IndexOf(" · ", StringComparison.Ordinal);
        return separator < 0 ? null : line[(separator + 3)..];
    }
}

/// <summary>What a finished backup reported (restic's summary message), the
/// figures the recap line and the run's record use.</summary>
internal sealed record ResticBackupSummary(long FilesNew, long FilesChanged, long FilesUnmodified, long DataAdded,
    long TotalFilesProcessed, long TotalBytesProcessed, double TotalDuration, string? SnapshotId);
