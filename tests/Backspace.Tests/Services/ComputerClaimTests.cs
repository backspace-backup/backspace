using System;
using System.IO;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U306 (owner go-ahead, 4 December 2026): one computer backs up from a
/// Backspace folder; another one (a new laptop after a theft, a borrowed PC)
/// only restores until it is made the computer that backs up. Missing
/// folders are offered in this account (C:\Users\old\Documents →
/// C:\Users\new\Documents). Runs on Windows, Linux and macOS.
/// </summary>
public sealed class ComputerClaimTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("backspace-u306-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable(ComputerClaim.TestVariable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, _previous);
        Directory.Delete(_root, recursive: true);
    }

    private static void Be(string id, string name) => Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, id + "|" + name);

    [Fact]
    public void The_first_computer_claims_the_folder_and_another_one_only_restores()
    {
        Be("5f1c0b6e-old-laptop", "ERWIN-PC");
        Assert.Null(ComputerClaim.Read(_root));
        Assert.Null(ComputerClaim.OtherComputer(_root)); // Unclaimed: nothing restricted.
        Assert.True(ComputerClaim.ClaimHere(_root));
        Assert.Null(ComputerClaim.OtherComputer(_root));
        var saved = File.ReadAllText(ComputerClaim.PathOf(_root));
        Assert.Contains("ERWIN-PC", saved);
        Assert.DoesNotContain("5f1c0b6e", saved); // A fingerprint, never the system's ID.

        // The same folder, synced to a new laptop.
        Be("9a77d2c4-new-laptop", "CAMILLE-LAPTOP");
        Assert.Equal("ERWIN-PC", ComputerClaim.OtherComputer(_root));

        // Make this my computer: the new laptop backs up, the old one only restores.
        ComputerClaim.ClaimHere(_root);
        Assert.Null(ComputerClaim.OtherComputer(_root));
        Be("5f1c0b6e-old-laptop", "ERWIN-PC");
        Assert.Equal("CAMILLE-LAPTOP", ComputerClaim.OtherComputer(_root));
    }

    [Fact]
    public void A_damaged_or_half_synced_file_restricts_nothing()
    {
        Be("5f1c0b6e-old-laptop", "ERWIN-PC");
        File.WriteAllText(ComputerClaim.PathOf(_root), "{ \"id\": ");
        Assert.Null(ComputerClaim.OtherComputer(_root));
    }

    [Fact]
    public void The_Macs_hardware_id_is_read_from_ioreg()
    {
        const string ioreg = """
            +-o J314sAP  <class IOPlatformExpertDevice, id 0x100000254, registered, matched, active, busy 0 (1 ms), retain 39>
                {
                  "IOPlatformSerialNumber" = "C02XXXXXXXXX"
                  "IOPlatformUUID" = "6B29FC40-CA47-1067-B31D-00DD010662DA"
                }
            """;
        Assert.Equal("6B29FC40-CA47-1067-B31D-00DD010662DA", ComputerClaim.ParseMacPlatformUuid(ioreg));
        Assert.Null(ComputerClaim.ParseMacPlatformUuid("nothing here"));
    }

    [Fact]
    public void This_computer_has_an_id_on_every_system()
    {
        // The real ID: MachineGuid, /etc/machine-id or the Mac's hardware UUID.
        Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, null);
        Assert.Matches("^[0-9a-f]{32}$", ComputerClaim.ThisId());
        Assert.False(string.IsNullOrWhiteSpace(ComputerClaim.ThisName()));
    }

    private static AppConfig Config(params (string Name, string[] Sources, string Filters)[] backups)
    {
        var config = new AppConfig();
        foreach (var (name, sources, filters) in backups)
            config.Backups.Add(new Backup { Name = name, SourcePaths = sources.ToList(), FiltersText = filters });
        return config;
    }

    [Fact]
    public void Missing_folders_are_offered_in_this_account_and_existing_ones_left_alone()
    {
        var config = Config(
            ("local_c", [@"C:\"], @"C:\Users\erwin\AppData"),
            ("local_docs", [@"C:\Users\erwin\Documents", @"C:\Users\erwin\Pictures", @"D:\Photos"], "-C:\\Users\\erwin\\Documents\\Cache\n*.tmp"));
        string[] here = [@"C:\", @"C:\Users\camille\Documents"];
        var moves = SourceRemap.Suggest(config, @"C:\Users\camille", p => here.Contains(p, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(3, moves.Count); // C:\ exists: not listed.
        Assert.Equal(@"C:\Users\camille\Documents", moves.Single(m => m.From == @"C:\Users\erwin\Documents").To);
        Assert.Null(moves.Single(m => m.From == @"C:\Users\erwin\Pictures").To); // Not in this account either.
        Assert.Null(moves.Single(m => m.From == @"D:\Photos").To);

        // Suggested: the same Documents here; keep the others.
        Assert.Equal([SourceRemap.Choice.UseFound, SourceRemap.Choice.Keep, SourceRemap.Choice.Keep], moves.Select(SourceRemap.Suggested));

        // Folder by folder: Documents from this account, Pictures stopped, D:\Photos kept.
        SourceRemap.Decision Pick(string from, SourceRemap.Choice choice) => new(moves.Single(m => m.From == from), choice);
        var decisions = new[]
        {
            Pick(@"C:\Users\erwin\Documents", SourceRemap.Choice.UseFound),
            Pick(@"C:\Users\erwin\Pictures", SourceRemap.Choice.Stop),
            Pick(@"D:\Photos", SourceRemap.Choice.Keep),
        };
        Assert.Empty(SourceRemap.Emptied(config, decisions));
        Assert.Equal(2, SourceRemap.Apply(config, decisions));
        var docs = config.Backups.Single(b => b.Name == "local_docs");
        Assert.Equal([@"C:\Users\camille\Documents", @"D:\Photos"], docs.SourcePaths);
        Assert.Equal("-C:\\Users\\camille\\Documents\\Cache\n*.tmp", docs.FiltersText);
        // A backup with no folder moved keeps its rules as they are.
        Assert.Equal(@"C:\Users\erwin\AppData", config.Backups.Single(b => b.Name == "local_c").FiltersText);
    }

    [Fact]
    public void Keeping_changes_nothing_and_a_backup_is_never_left_without_folders()
    {
        var config = Config(("local_docs", [@"C:\Users\erwin\Documents", @"D:\Photos"], @"-C:\Users\erwin\Documents\Cache"));
        var moves = SourceRemap.Suggest(config, @"C:\Users\camille", p => p == @"C:\Users\camille\Documents");
        var keep = moves.Select(m => new SourceRemap.Decision(m, SourceRemap.Choice.Keep)).ToArray();
        Assert.Equal(0, SourceRemap.Apply(config, keep));
        Assert.Equal([@"C:\Users\erwin\Documents", @"D:\Photos"], config.Backups.Single().SourcePaths);
        Assert.Equal(@"-C:\Users\erwin\Documents\Cache", config.Backups.Single().FiltersText);

        var stopAll = moves.Select(m => new SourceRemap.Decision(m, SourceRemap.Choice.Stop)).ToArray();
        Assert.Equal(["local_docs"], SourceRemap.Emptied(config, stopAll));
        Assert.Empty(SourceRemap.Emptied(config, [stopAll[1], keep[0]]));
    }

    [Fact]
    public void Only_rules_under_the_replaced_folder_follow_it()
    {
        var config = Config(("local_docs", [@"C:\Users\erwin\Documents", @"C:\Users\erwin\Music"],
            "-C:\\Users\\erwin\\Documents\\Cache\n-C:\\Users\\erwin\\DocumentsOld\n-C:\\Users\\erwin\\Music\\Temp"));
        var moves = SourceRemap.Suggest(config, @"C:\Users\camille", p => p is @"C:\Users\camille\Documents" or @"C:\Users\erwin\Music");
        SourceRemap.Apply(config, [new(moves.Single(), SourceRemap.Choice.UseFound)]);
        Assert.Equal("-C:\\Users\\camille\\Documents\\Cache\n-C:\\Users\\erwin\\DocumentsOld\n-C:\\Users\\erwin\\Music\\Temp", config.Backups.Single().FiltersText);
    }

    [Fact]
    public void Mac_and_Linux_account_folders_are_recognised()
    {
        Assert.Equal("/Users/erwin", SourceRemap.ProfileRootOf("/Users/erwin/Documents"));
        Assert.Equal("/home/erwin", SourceRemap.ProfileRootOf("/home/erwin"));
        Assert.Equal(@"C:\Users\erwin", SourceRemap.ProfileRootOf(@"C:\Users\erwin\Documents"));
        Assert.Null(SourceRemap.ProfileRootOf("/Volumes/Photos/2026"));
        Assert.Null(SourceRemap.ProfileRootOf(@"C:\Usersx\erwin"));
        var config = Config(("mac", ["/Users/erwin/Documents"], ""));
        var moves = SourceRemap.Suggest(config, "/Users/camille", p => p == "/Users/camille/Documents");
        Assert.Equal("/Users/camille/Documents", moves.Single().To);
    }

    [Fact]
    public void The_background_service_reads_the_portable_folders_claim()
    {
        // The service keeps its own state in Backspace.config/service.
        var portable = Directory.CreateDirectory(Path.Combine(_root, "Backspace", AppPaths.AppFolderName)).FullName;
        var service = Directory.CreateDirectory(Path.Combine(portable, "service")).FullName;
        Assert.Equal(portable, ComputerClaim.PortableRoot(service));
        Assert.Equal(portable, ComputerClaim.PortableRoot(portable));
        var previousRoot = Environment.GetEnvironmentVariable("BACKSPACE_CONFIG_ROOT");
        try
        {
            Be("5f1c0b6e-old-laptop", "ERWIN-PC");
            ComputerClaim.ClaimHere(portable);
            Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", service);
            Assert.False(ComputerClaim.RestoreOnly);
            Be("9a77d2c4-new-laptop", "CAMILLE-LAPTOP");
            Assert.True(ComputerClaim.RestoreOnly); // The new laptop's service waits too.
        }
        finally { Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", previousRoot); }
    }

    [Fact]
    public void Schedules_wait_and_runs_are_refused_on_a_computer_that_only_restores()
    {
        var previousRoot = Environment.GetEnvironmentVariable("BACKSPACE_CONFIG_ROOT");
        Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", _root);
        try
        {
            var backup = new Backup { Name = "local_c" };
            var plan = new SchedulePlan(backup, Backspace.Services.Platform.ScheduledTaskKind.Backup, backup.Schedule);
            Be("5f1c0b6e-old-laptop", "ERWIN-PC");
            ComputerClaim.ClaimHere();
            Assert.Null(ScheduleConditions.Blocked(plan, [], () => false, () => true));
            Be("9a77d2c4-new-laptop", "CAMILLE-LAPTOP");
            Assert.True(ComputerClaim.RestoreOnly);
            Assert.Equal("ERWIN-PC backs up from these settings; this computer only restores", ScheduleConditions.Blocked(plan, [], () => false, () => true));
            ComputerClaim.ClaimHere();
            Assert.False(ComputerClaim.RestoreOnly);
            Assert.Null(ScheduleConditions.Blocked(plan, [], () => false, () => true));
        }
        finally { Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", previousRoot); }
    }
}
