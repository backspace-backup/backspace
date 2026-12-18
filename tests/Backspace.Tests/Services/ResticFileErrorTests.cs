using System.Linq;
using System.Text.Json;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U374 and U375 (owner, 11 December 2026): local_c's backup lost its shadow
/// copy at 06:14:56 (volsnap event 25); restic's 232 records of files it then
/// couldn't read were shown as they are without Verbose, and Backspace never
/// backed up again because it looked for them on restic's normal output,
/// while restic writes them on its error output. The records here are the
/// owner's, as the log has them.
/// </summary>
public sealed class ResticFileErrorTests
{
    private const string ShadowGone = """{"message_type":"error","error":{"message":"C:\\Users\\chris\\AppData\\Local\\assembly: CreateFile \\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy8\\Users\\chris\\AppData\\Local\\assembly: A device which does not exist was specified."},"during":"archival","item":"C:\\Users\\chris\\AppData\\Local\\assembly"}""";
    private const string ShadowGoneReading = """{"message_type":"error","error":{"message":"failed to save C:\\Users\\chris\\AppData\\Local\\App-Data\\vm\\rootfs.vhdx: read \\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy8\\Users\\chris\\AppData\\Local\\App-Data\\vm\\rootfs.vhdx: A device which does not exist was specified."},"during":"archival","item":"C:\\Users\\chris\\AppData\\Local\\App-Data\\vm\\rootfs.vhdx"}""";
    private const string DeleteFailed = """{"message_type":"error","error":{"message":"failed to delete VSS snapshot: VSS error: Failed to delete snapshot: VSS error: DeleteSnapshots() failed: VSS_E_OBJECT_NOT_FOUND (0x5653535f455f4f424a4543545f4e4f545f464f554e44)"},"during":"archival","item":"c:"}""";
    private const string InUse = """{"message_type":"error","error":{"message":"C:\\Users\\sam\\file00.bin: open \\\\?\\C:\\Users\\sam\\file00.bin: The process cannot access the file because it is being used by another process."},"during":"archival","item":"C:\\Users\\sam\\file00.bin"}""";
    private const string OlderFormat = """{"message_type":"error","item":"C:\\Users\\sam\\Music\\iTunes Library.itl","during":"archival","message":"access denied"}""";

    // U402: the owner's local_c, 13 December 2026, after Windows deleted the
    // shared shadow copy; the new one restic asked for was deleted while made.
    private const string Refused = """{"message_type":"error","error":{"message":"failed to create snapshot for [c:\\]: VSS error: async operation failed: VSS_E_PROVIDER_VETO (0x5653535f455f50524f56494445525f5645544f)"},"during":"archival","item":"c:\\"}""";
    private const string LockedLog = """{"message_type":"error","error":{"message":"open \\\\?\\C:\\Users\\erwin\\ntuser.dat.LOG2: The process cannot access the file because it is being used by another process."},"during":"archival","item":"C:\\Users\\erwin\\ntuser.dat.LOG2"}""";

    [Fact]
    public void A_shadow_copy_Windows_refused_is_said_in_plain_words_and_is_not_a_file()
    {
        var d = ResticFileError.Describe(Json(Refused))!.Value;
        Assert.False(d.IsFile);
        Assert.True(d.ShadowCopyRefused);
        Assert.Equal("[skip] Windows couldn't make a shadow copy of C: (VSS_E_PROVIDER_VETO), so files were read straight from the disk.",
            ResticFileError.Line(Json(Refused)));
        var progress = new BackupLiveProgress();
        Assert.True(ResticEngine.NoteFileError(new ResticLine(Refused, StandardError: true, "error", Json(Refused), false), progress));
        ResticEngine.NoteFileError(new ResticLine(LockedLog, StandardError: true, "error", Json(LockedLog), false), progress);
        Assert.Equal(0, progress.ShadowCopyErrors);
        var text = ResticEngine.WarningText(progress)!;
        // Before: "2 files or folders couldn't be read, for example c:\ (VSS_E_PROVIDER_VETO (0x5653…))".
        Assert.Equal(@"Windows couldn't make a shadow copy of C: (VSS_E_PROVIDER_VETO), so files were read straight from the disk. 1 file or folder couldn't be read: C:\Users\erwin\ntuser.dat.LOG2 (another program has it open). The rest of the backup is saved.", text);
        Assert.DoesNotContain("0x5653", text);
        Assert.DoesNotContain(@"c:\ (", text);
        // Without a refusal, the files alone, as before.
        var plain = new BackupLiveProgress();
        ResticEngine.NoteFileError(new ResticLine(LockedLog, StandardError: true, "error", Json(LockedLog), false), plain);
        Assert.Equal(plain.UnreadText(), ResticEngine.WarningText(plain));
        Assert.Null(ResticEngine.WarningText(new BackupLiveProgress()));
    }

    /// <summary>U419: each file restic reports reaches the run's grouped
    /// problems, which an email with details shows; the shadow copy refused
    /// is not a file and is not counted.</summary>
    [Fact]
    public void Each_file_restic_could_not_read_is_grouped_for_the_email()
    {
        var progress = new BackupLiveProgress();
        ResticEngine.NoteFileError(new ResticLine(Refused, StandardError: true, "error", Json(Refused), false), progress);
        ResticEngine.NoteFileError(new ResticLine(LockedLog, StandardError: true, "error", Json(LockedLog), false), progress);
        ResticEngine.NoteFileError(new ResticLine(InUse, StandardError: true, "error", Json(InUse), false), progress);
        var groups = progress.Problems.ToGroups()!;
        Assert.Equal(2, groups.Sum(g => g.Count));
        Assert.All(groups, g => Assert.Equal("another program has it open", g.Reason));
        Assert.Contains(groups, g => g.Examples.Contains(@"C:\Users\erwin\ntuser.dat.LOG2"));
        Assert.Contains(groups, g => g.Examples.Contains(@"C:\Users\sam\file00.bin"));
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void A_file_read_after_Windows_deleted_the_shadow_copy_says_so_in_plain_words()
    {
        Assert.Equal(@"[skip] Couldn't read C:\Users\chris\AppData\Local\assembly: the shadow copy it was read from was gone (Windows deleted it during the backup)",
            ResticFileError.Line(Json(ShadowGone)));
        var reading = ResticFileError.Describe(Json(ShadowGoneReading))!.Value;
        Assert.True(reading.ShadowCopyGone);
        Assert.Equal(@"C:\Users\chris\AppData\Local\App-Data\vm\rootfs.vhdx", reading.Item);
    }

    [Fact]
    public void The_shadow_copy_already_gone_at_the_end_is_not_a_file()
    {
        var d = ResticFileError.Describe(Json(DeleteFailed))!.Value;
        Assert.False(d.IsFile);
        Assert.Equal("[skip] The shadow copy of C: couldn't be deleted when the backup ended: Windows had already deleted it",
            ResticFileError.Line(Json(DeleteFailed)));
    }

    [Fact]
    public void Other_reasons_keep_the_systems_words_without_restics_paths()
    {
        Assert.Equal(@"[skip] Couldn't read C:\Users\sam\file00.bin: another program has it open", ResticFileError.Line(Json(InUse)));
        Assert.Equal(@"[skip] Couldn't read C:\Users\sam\Music\iTunes Library.itl: access denied", ResticFileError.Line(Json(OlderFormat)));
        Assert.Equal("Not a valid name", ResticFileError.OsError(@"C:\x\y: lstat \\?\C:\x\y: Not a valid name."));
        // Not an error record: nothing to say.
        Assert.Null(ResticFileError.Line(Json("""{"message_type":"status","percent_done":0.5}""")));
    }

    [Fact]
    public void A_shadow_copy_error_on_restics_error_output_is_counted_for_the_new_attempt()
    {
        // The bug: restic writes these on its error output, which was skipped.
        var progress = new BackupLiveProgress();
        Assert.True(ResticEngine.NoteFileError(new ResticLine("[x]" + ShadowGone, StandardError: true, "error", Json(ShadowGone), false), progress));
        Assert.True(ResticEngine.NoteFileError(new ResticLine(ShadowGoneReading, StandardError: true, "error", Json(ShadowGoneReading), false), progress));
        Assert.True(ResticEngine.NoteFileError(new ResticLine(DeleteFailed, StandardError: true, "error", Json(DeleteFailed), false), progress));
        Assert.Equal(2, progress.ShadowCopyErrors);
        // U402: a file the shadow copy no longer has stops the backup; the
        // copy restic deletes at the end doesn't.
        Assert.True(progress.ShadowCopyGone);
        var atEnd = new BackupLiveProgress();
        ResticEngine.NoteFileError(new ResticLine(DeleteFailed, StandardError: true, "error", Json(DeleteFailed), false), atEnd);
        Assert.False(atEnd.ShadowCopyGone);
        Assert.Equal(@"2 files or folders couldn't be read, for example C:\Users\chris\AppData\Local\assembly (the shadow copy it was read from was gone (Windows deleted it during the backup)). The rest of the backup is saved; the log lists each one.",
            progress.UnreadText());
        // Any other line isn't one.
        Assert.False(ResticEngine.NoteFileError(new ResticLine("{}", StandardError: true, "exit_error", Json("{}"), false), new BackupLiveProgress()));
        // A file another program holds isn't a lost shadow copy.
        var other = new BackupLiveProgress();
        ResticEngine.NoteFileError(new ResticLine(InUse, StandardError: true, "error", Json(InUse), false), other);
        Assert.Equal(0, other.ShadowCopyErrors);
        Assert.False(other.ShadowCopyGone);
        Assert.StartsWith("1 file or folder couldn't be read: ", other.UnreadText());
        Assert.Null(new BackupLiveProgress().UnreadText());
    }

    [Fact]
    public void Restics_own_records_show_with_Verbose_only_and_the_plain_line_shows_without()
    {
        var lines = ConsoleLogParser.ParseText("2026-12-11T06:15:00.487Z " + ResticFileError.Line(Json(ShadowGone)) + "\n2026-12-11T06:15:00.487Z [restic] " + ShadowGone + "\n");
        Assert.Equal(2, lines.Count);
        Assert.False(lines[0].IsDetail);
        Assert.Equal(ConsoleLineKind.Warning, lines[0].Kind);
        Assert.True(lines[1].IsDetail);
    }
}
