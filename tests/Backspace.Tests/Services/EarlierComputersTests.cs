using System;
using System.Linq;
using System.Text.Json;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U355 part 2 and U367: what Make this my computer keeps of the
/// earlier computer, for how long, and what the card says.</summary>
public class EarlierComputersTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static string P(string account, string folder) => OperatingSystem.IsWindows() ? $@"C:\Users\{account}\{folder}" : $"/home/{account}/{folder}";

    private static (AppConfig Config, Backup Ran, Backup Never) Setup()
    {
        var ran = new Backup { Name = "Papers", SourcePaths = { P("old", "Documents"), P("old", "Pictures"), P("old", "Music") }, LastSuccessUtc = Now.AddDays(-1) };
        ran.SourceLastSizeBytes[P("old", "Documents")] = 1_000;
        ran.SourceLastSizeBytes[P("old", "Pictures")] = 2_000;
        var never = new Backup { Name = "New", SourcePaths = { P("old", "Videos") } };
        return (new AppConfig { Backups = { ran, never } }, ran, never);
    }

    private static SourceRemap.Decision D(Backup b, string from, string? to, SourceRemap.Choice choice)
        => new(new SourceRemap.Move(b.Id, b.Name, from, to), choice);

    [Fact]
    public void Taking_over_keeps_the_earlier_computers_backups_six_months_with_its_folders_not_here()
    {
        var (config, ran, never) = Setup();
        var decisions = new[]
        {
            D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound),
            D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop),
            D(ran, P("old", "Music"), null, SourceRemap.Choice.Keep),
        };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        var entry = Assert.Single(ran.EarlierComputers);
        Assert.Equal("STUDY-PC", entry.Computer);
        Assert.Equal(Now.AddMonths(6), entry.KeepUntilUtc);
        Assert.Equal(3_000, entry.Bytes);
        Assert.Equal(new[] { (P("old", "Documents"), (string?)P("new", "Documents")), (P("old", "Pictures"), null) },
            entry.Folders.Select(f => (f.Path, f.MovedTo)));
        // Music stays in the backup: its history carries on there, not as a folder not here.
        Assert.DoesNotContain(EarlierComputers.KeptFolders(ran, Now), f => f.Path == P("old", "Music"));
        // A backup that never ran has nothing to keep.
        Assert.Empty(never.EarlierComputers);
        // Saved and read back with the settings.
        var copy = JsonSerializer.Deserialize<Backup>(JsonSerializer.Serialize(ran))!;
        Assert.Equal(entry.KeepUntilUtc, Assert.Single(copy.EarlierComputers).KeepUntilUtc);
    }

    [Fact]
    public void The_folders_not_here_are_kept_until_the_date_then_removed_like_a_folder_taken_out()
    {
        var (config, ran, _) = Setup();
        var decisions = new[] { D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound) };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        var destination = new Destination { Name = "Disk" };
        var labels = new[]
        {
            new ResticEngine.SourceLabel("old-docs", P("old", "Documents"), ["a1"]),
            new ResticEngine.SourceLabel("gone", P("old", "Elsewhere"), ["b1"]),
        };
        var kept = ResticEngine.PlanSources(labels, ran, destination, "default");
        Assert.Equal(new[] { "gone" }, kept.Remove.Select(l => l.PlanId));
        var keptPrint = ResticEngine.SourcesFingerprint(ran);

        ran.EarlierComputers[0].KeepUntilUtc = DateTime.UtcNow.AddMinutes(-1);
        var after = ResticEngine.PlanSources(labels, ran, destination, "default");
        Assert.Equal(new[] { "old-docs", "gone" }, after.Remove.Select(l => l.PlanId));
        // The cleanup that matches labels to folders runs again at the date.
        Assert.NotEqual(keptPrint, ResticEngine.SourcesFingerprint(ran));
    }

    [Fact]
    public void The_last_backup_before_taking_over_is_protected_only_while_kept()
    {
        var (config, ran, _) = Setup();
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", [], Now);
        var snapshots = new[] { ("older", Now.AddDays(-3)), ("last", Now.AddDays(-1)), ("mine", Now.AddHours(2)) };
        var (id, from) = Assert.Single(EarlierComputers.ProtectedSnapshots(ran, snapshots, Now.AddDays(1)));
        Assert.Equal("last", id);
        Assert.Equal("STUDY-PC", from.Computer);
        Assert.Empty(EarlierComputers.ProtectedSnapshots(ran, snapshots, Now.AddMonths(7)));
        // Nothing made before: nothing to protect.
        Assert.Empty(EarlierComputers.ProtectedSnapshots(ran, new[] { ("mine", Now.AddHours(2)) }, Now.AddDays(1)));
    }

    [Fact]
    public void Restic_forget_dry_run_lists_kept_and_removed_snapshots_with_their_times()
    {
        var a = new string('a', 64); var b = new string('b', 64);
        using var json = JsonDocument.Parse($$"""
            [{"tags":["plan:x"],"keep":[{"id":"{{a}}","time":"2026-12-10T10:00:00.5+01:00"}],"remove":[{"id":"{{b}}","time":"2026-12-01T08:00:00Z"}]}]
            """);
        var listed = ResticEngine.ForgetSnapshots(json.RootElement);
        Assert.Equal(new[] { (a, new DateTime(2026, 12, 10, 9, 0, 0, 500, DateTimeKind.Utc), false), (b, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), true) },
            listed.Select(s => (s.Id, s.TimeUtc, s.Removed)));
    }

    [Fact]
    public void Keep_longer_adds_six_months_and_reminds_again_and_stop_keeping_ends_it()
    {
        var (config, ran, _) = Setup();
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", [D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop)], Now);
        var entry = ran.EarlierComputers[0];
        var soon = entry.KeepUntilUtc.AddDays(-10);
        Assert.True(EarlierComputers.EndsSoon(entry, soon));
        Assert.False(EarlierComputers.EndsSoon(entry, entry.KeepUntilUtc.AddDays(-20)));
        entry.RemindedUtc = soon;
        var end = entry.KeepUntilUtc;
        EarlierComputers.KeepLonger(ran, soon);
        Assert.Equal(end.AddMonths(6), entry.KeepUntilUtc);
        Assert.Null(entry.RemindedUtc);
        EarlierComputers.StopKeeping(ran);
        Assert.Null(EarlierComputers.Shown(ran, soon));
        Assert.Empty(EarlierComputers.KeptFolders(ran, soon));
    }

    [Fact]
    public void The_card_says_until_when_how_much_and_what_happens_then()
    {
        var (config, ran, _) = Setup();
        var decisions = new[] { D(ran, P("old", "Documents"), P("new", "Documents"), SourceRemap.Choice.UseFound), D(ran, P("old", "Pictures"), null, SourceRemap.Choice.Stop) };
        EarlierComputers.RecordTakeOver(config, "STUDY-PC", decisions, Now);
        SourceRemap.Apply(config, decisions);
        var entry = EarlierComputers.Shown(ran, Now)!;
        var date = EarlierComputers.Date(entry.KeepUntilUtc);
        Assert.Equal($"STUDY-PC's last backup is kept until {date} · about {HumanFormat.Size(3_000)} of files. With it, its backups of 2 folders not on this computer, in Restore files.",
            EarlierComputers.CardLine(ran, entry, Now));
        Assert.Equal($"After {date}, STUDY-PC's last backup goes under this backup's keep settings, like every other backup, and its backups of the 2 folders not on this computer are removed at the next cleanup.",
            EarlierComputers.AfterwardsText(ran, entry, Now));
        Assert.Equal(P("new", "Documents"), EarlierComputers.OriginalPlace(ran, P("old", "Documents"), Now));
        Assert.Equal(P("old", "Pictures"), EarlierComputers.OriginalPlace(ran, P("old", "Pictures"), Now));
        // No folder not here and no size: the line says only what is known.
        var (config2, plain, _) = Setup();
        plain.SourceLastSizeBytes.Clear();
        EarlierComputers.RecordTakeOver(config2, "STUDY-PC", [], Now);
        Assert.Equal($"STUDY-PC's last backup is kept until {date}.", EarlierComputers.CardLine(plain, plain.EarlierComputers[0], Now));
    }
}
