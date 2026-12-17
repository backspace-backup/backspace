using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class RestoreComparisonOptionsTests
{
    [Fact]
    public void ComparisonIsOptionalAndSurvivesSavedOptions()
    {
        Assert.False(new TestRestoreOptions().CompareOriginals);
        var viewModel = new RestoreCheckOptionsViewModel(new(Full: true, CompareOriginals: true));
        var reopened = new RestoreCheckOptionsViewModel(JsonSerializer.Deserialize<TestRestoreOptions>(JsonSerializer.Serialize(viewModel.ToOptions())));
        Assert.True(reopened.Full);
        Assert.True(reopened.CompareOriginals);
        reopened.CompareOriginals = false;
        Assert.False(reopened.ToOptions().CompareOriginals);
    }

    [Fact]
    public void RecoveryCheckDoesNotReadOriginalEvenWhenItIsLocked()
    {
        using var ws = new TempWorkspace();
        var source = ws.Sub("source"); var restored = ws.Sub("restored");
        var stamp = new DateTime(2026, 10, 18, 0, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(source, "file.txt");
        File.WriteAllText(path, "newer"); File.SetLastWriteTimeUtc(path, stamp);
        File.WriteAllText(Path.Combine(restored, "file.txt"), "saved");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = BackupVerifier.VerifyOneFile(new("file.txt", 5, stamp), source, restored, new(), compareOriginals: false);
        Assert.Equal(FileVerifyStatus.Recovered, result.Status);
        // U363: a file no other program may read is not compared, and that
        // is not a failed check.
        var compared = BackupVerifier.VerifyOneFile(new("file.txt", 5, stamp), source, restored, new(), compareOriginals: true);
        Assert.Equal(FileVerifyStatus.OkNoCompare, compared.Status);
        Assert.Contains("open in another program", compared.Detail);
    }

    /// <summary>U411 (owner's Windows Server, 17 December 2026): crafty.sqlite-shm
    /// kept the date it had on 10 December while SQLite changed it through a
    /// memory mapping, so a check found it "differs from today's original".
    /// A database's -shm that differs is not compared; one that matches is
    /// OK; a file named -shm with no database beside it is compared as any
    /// other, and a difference still fails.</summary>
    [Fact]
    public void A_sqlite_shared_memory_index_that_differs_is_not_compared()
    {
        using var ws = new TempWorkspace();
        var source = ws.Sub("source"); var restored = ws.Sub("restored");
        var stamp = new DateTime(2026, 12, 10, 4, 24, 55, DateTimeKind.Utc);
        void Write(string root, string name, byte[] bytes) { var p = Path.Combine(root, name); File.WriteAllBytes(p, bytes); File.SetLastWriteTimeUtc(p, stamp); }
        // SQLite's index: version 3007000, initialised, then a change counter.
        byte[] Index(uint changes) { var b = new byte[32768]; BitConverter.GetBytes(3007000u).CopyTo(b, 0); BitConverter.GetBytes(changes).CopyTo(b, 8); b[12] = 1; return b; }
        var database = new byte[4096]; System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0").CopyTo(database, 0);
        Write(source, "crafty.sqlite", database);
        Write(source, "crafty.sqlite-shm", Index(39021)); Write(restored, "crafty.sqlite-shm", Index(38000));
        FileVerifyResult Check(string name) => BackupVerifier.VerifyOneFile(new(name, 32768, stamp), source, restored, new());
        var shm = Check("crafty.sqlite-shm");
        Assert.Equal(FileVerifyStatus.OkNoCompare, shm.Status);
        Assert.True(shm.NotCompared);
        Assert.Contains("SQLite", shm.Detail);
        // Only its log beside it (database elsewhere): SQLite's WAL magic number.
        File.Delete(Path.Combine(source, "crafty.sqlite"));
        Assert.Equal(FileVerifyStatus.BytesMismatch, Check("crafty.sqlite-shm").Status);
        Write(source, "crafty.sqlite-wal", new byte[] { 0x37, 0x7f, 0x06, 0x82, 0, 0x2d, 0xe2, 0x18 });
        Assert.Equal(FileVerifyStatus.OkNoCompare, Check("crafty.sqlite-shm").Status);
        Write(restored, "crafty.sqlite-shm", Index(39021));
        Assert.Equal(FileVerifyStatus.OK, Check("crafty.sqlite-shm").Status);
        // Named like one but not SQLite's: compared, and a difference fails.
        Write(source, "notes-shm", new byte[32768]); Write(restored, "notes-shm", Index(1));
        Write(source, "notes", database);
        Assert.Equal(FileVerifyStatus.BytesMismatch, Check("notes-shm").Status);
        Write(source, "fake.sqlite", new byte[4096]); Write(source, "fake.sqlite-shm", Index(2)); Write(restored, "fake.sqlite-shm", Index(3));
        Assert.Equal(FileVerifyStatus.BytesMismatch, Check("fake.sqlite-shm").Status);
    }

    /// <summary>U363 (owner, Windows Server): crafty.sqlite, open in the
    /// program that uses it, made a full restore check with comparison fail.
    /// A file another program has open for writing but lets others read, as
    /// SQLite does, is compared like any other: a match and a difference.</summary>
    [Fact]
    public void AFileAnotherProgramHasOpenForWritingIsStillCompared()
    {
        using var ws = new TempWorkspace();
        var source = ws.Sub("source"); var restored = ws.Sub("restored");
        var stamp = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        var db = Path.Combine(source, "crafty.sqlite");
        File.WriteAllText(db, "pages"); File.SetLastWriteTimeUtc(db, stamp);
        File.WriteAllText(Path.Combine(restored, "crafty.sqlite"), "pages");
        using var open = new FileStream(db, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        // What failed before: a plain read is refused on Windows.
        if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.OpenRead(db).Dispose());
        Assert.Equal(FileVerifyStatus.OK, BackupVerifier.VerifyOneFile(new("crafty.sqlite", 5, stamp), source, restored, new(), compareOriginals: true).Status);
        File.WriteAllText(Path.Combine(restored, "crafty.sqlite"), "PAGES");
        Assert.Equal(FileVerifyStatus.BytesMismatch, BackupVerifier.VerifyOneFile(new("crafty.sqlite", 5, stamp), source, restored, new(), compareOriginals: true).Status);
    }


    /// <summary>U364, U365: a full restore check with comparison, where one
    /// original changed since the backup, one is gone, one matches and one
    /// differs although its date is the backup's. The changed and gone ones
    /// are not compared and not failures; the report lists, for each file to
    /// look at, the backup's date and size, today's, and why.</summary>
    [Fact]
    public void TheReportListsEachFileToLookAtWithBothDatesAndSizes()
    {
        using var ws = new TempWorkspace();
        var source = ws.Sub("source"); var restored = ws.Sub("restored");
        var backupDate = new DateTime(2026, 12, 9, 13, 2, 11, DateTimeKind.Utc);
        void Original(string name, string text, DateTime date) { var p = Path.Combine(source, name); File.WriteAllText(p, text); File.SetLastWriteTimeUtc(p, date); }
        void Recovered(string name, string text) => File.WriteAllText(Path.Combine(restored, name), text);
        Original("same.txt", "12345", backupDate); Recovered("same.txt", "12345");
        Original("changed.txt", "123456789", backupDate.AddDays(1)); Recovered("changed.txt", "12345");
        Recovered("gone.txt", "12345");
        Original("differs.txt", "abcde", backupDate); Recovered("differs.txt", "12345");
        FileVerifyResult Check(string name) => BackupVerifier.VerifyOneFile(new(name, 5, backupDate), source, restored, new(), compareOriginals: true);
        var same = Check("same.txt"); var changed = Check("changed.txt"); var gone = Check("gone.txt"); var differs = Check("differs.txt");

        Assert.Equal(FileVerifyStatus.OK, same.Status);
        Assert.False(same.NotCompared);
        Assert.Equal((FileVerifyStatus.OkNoCompare, true), (changed.Status, changed.NotCompared));
        Assert.Equal(backupDate, changed.BackupModifiedUtc);
        Assert.Equal(backupDate.AddDays(1), changed.CurrentModifiedUtc);
        Assert.Equal(9, changed.CurrentBytes);
        Assert.Equal((FileVerifyStatus.OkNoCompare, true), (gone.Status, gone.NotCompared));
        Assert.Null(gone.CurrentBytes);
        Assert.Equal(FileVerifyStatus.BytesMismatch, differs.Status);

        var report = BackupVerifier.ProblemReport([same, changed, gone, differs]).ToList();
        string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal("[error] === 1 file failed the check ===", report[0]);
        Assert.Equal("[error] differs.txt", report[1]);
        Assert.Equal($"[error]     In the backup: {Local(backupDate)}, 5 bytes · Recovered: 5 bytes · Today's original: {Local(backupDate)}, 5 bytes", report[2]);
        Assert.StartsWith("[error]     Why: Recovered contents differ from today's original.", report[3]);
        Assert.StartsWith("[skip] === 2 files were not compared with today's originals (not failures", report[4]);
        Assert.Equal("[skip] changed.txt", report[5]);
        Assert.Equal($"[skip]     In the backup: {Local(backupDate)}, 5 bytes · Recovered: 5 bytes · Today's original: {Local(backupDate.AddDays(1))}, 9 bytes (changed since the backup)", report[6]);
        Assert.Contains(report, l => l.StartsWith("[skip]     In the backup:") && l.EndsWith("Today's original: not there"));
        Assert.DoesNotContain(report, l => l.Contains("same.txt"));
        Assert.StartsWith("2 files were not compared with today's originals", BackupVerifier.NotComparedLine([same, changed, gone, differs]));
        Assert.Null(BackupVerifier.NotComparedLine([same, differs]));
        // Comparison not asked for: nothing is "not compared".
        Assert.False(BackupVerifier.VerifyOneFile(new("changed.txt", 5, backupDate), source, restored, new(), compareOriginals: false).NotCompared);
    }
    [Fact]
    public void OptionalComparisonDetectsDifferenceButDoesNotCallItBackupCorruption()
    {
        using var ws = new TempWorkspace();
        var source = ws.Sub("source"); var restored = ws.Sub("restored");
        var stamp = new DateTime(2026, 10, 18, 0, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(Path.Combine(source, "file.txt"), "newer"); File.SetLastWriteTimeUtc(Path.Combine(source, "file.txt"), stamp);
        File.WriteAllText(Path.Combine(restored, "file.txt"), "saved");
        var result = BackupVerifier.VerifyOneFile(new("file.txt", 5, stamp), source, restored, new(), compareOriginals: true);
        Assert.Equal(FileVerifyStatus.BytesMismatch, result.Status);
        Assert.Contains("does not show which copy changed", result.Detail);
    }

    [Fact]
    public void TurningOffComparisonDoesNotHideMissingOrWrongSizedRecoveredFiles()
    {
        using var ws = new TempWorkspace();
        var source = ws.Sub("absent-source"); var restored = ws.Sub("restored");
        Assert.Equal(FileVerifyStatus.RestoreFailed, BackupVerifier.VerifyOneFile(new("missing", 5, DateTime.UtcNow), source, restored, new(), compareOriginals: false).Status);
        File.WriteAllText(Path.Combine(restored, "wrong-size"), "short");
        Assert.Equal(FileVerifyStatus.SizeMismatch, BackupVerifier.VerifyOneFile(new("wrong-size", 8, DateTime.UtcNow), source, restored, new(), compareOriginals: false).Status);
    }
}
