using System;
using System.IO;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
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
        Be("5f1c0b6e-old-laptop", "STUDY-PC");
        Assert.Null(ComputerClaim.Read(_root));
        Assert.Null(ComputerClaim.OtherComputer(_root)); // Unclaimed: nothing restricted.
        Assert.True(ComputerClaim.ClaimHere(_root));
        Assert.Null(ComputerClaim.OtherComputer(_root));
        var saved = File.ReadAllText(ComputerClaim.PathOf(_root));
        Assert.Contains("STUDY-PC", saved);
        Assert.DoesNotContain("5f1c0b6e", saved); // A fingerprint, never the system's ID.

        // The same folder, synced to a new laptop.
        Be("9a77d2c4-new-laptop", "CAMILLE-LAPTOP");
        Assert.Equal("STUDY-PC", ComputerClaim.OtherComputer(_root));

        // Make this my computer: the new laptop backs up, the old one only restores.
        ComputerClaim.ClaimHere(_root);
        Assert.Null(ComputerClaim.OtherComputer(_root));
        Be("5f1c0b6e-old-laptop", "STUDY-PC");
        Assert.Equal("CAMILLE-LAPTOP", ComputerClaim.OtherComputer(_root));
    }

    [Fact]
    public void A_damaged_or_half_synced_file_restricts_nothing()
    {
        Be("5f1c0b6e-old-laptop", "STUDY-PC");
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
            ("local_c", [@"C:\"], @"C:\Users\chris\AppData"),
            ("local_docs", [@"C:\Users\chris\Documents", @"C:\Users\chris\Pictures", @"D:\Photos"], "-C:\\Users\\chris\\Documents\\Cache\n*.tmp"));
        string[] here = [@"C:\", @"C:\Users\camille\Documents"];
        var moves = SourceRemap.Suggest(config, @"C:\Users\camille", p => here.Contains(p, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(3, moves.Count); // C:\ exists: not listed.
        Assert.Equal(@"C:\Users\camille\Documents", moves.Single(m => m.From == @"C:\Users\chris\Documents").To);
        Assert.Null(moves.Single(m => m.From == @"C:\Users\chris\Pictures").To); // Not in this account either.
        Assert.Null(moves.Single(m => m.From == @"D:\Photos").To);

        // Suggested: the same Documents here; keep the others.
        Assert.Equal([SourceRemap.Choice.UseFound, SourceRemap.Choice.Keep, SourceRemap.Choice.Keep], moves.Select(SourceRemap.Suggested));

        // Folder by folder: Documents from this account, Pictures stopped, D:\Photos kept.
        SourceRemap.Decision Pick(string from, SourceRemap.Choice choice) => new(moves.Single(m => m.From == from), choice);
        var decisions = new[]
        {
            Pick(@"C:\Users\chris\Documents", SourceRemap.Choice.UseFound),
            Pick(@"C:\Users\chris\Pictures", SourceRemap.Choice.Stop),
            Pick(@"D:\Photos", SourceRemap.Choice.Keep),
        };
        Assert.Empty(SourceRemap.Emptied(config, decisions));
        Assert.Equal(2, SourceRemap.Apply(config, decisions));
        var docs = config.Backups.Single(b => b.Name == "local_docs");
        Assert.Equal([@"C:\Users\camille\Documents", @"D:\Photos"], docs.SourcePaths);
        Assert.Equal("-C:\\Users\\camille\\Documents\\Cache\n*.tmp", docs.FiltersText);
        // A backup with no folder moved keeps its rules as they are.
        Assert.Equal(@"C:\Users\chris\AppData", config.Backups.Single(b => b.Name == "local_c").FiltersText);
    }

    [Fact]
    public void Keeping_changes_nothing_and_a_backup_is_never_left_without_folders()
    {
        var config = Config(("local_docs", [@"C:\Users\chris\Documents", @"D:\Photos"], @"-C:\Users\chris\Documents\Cache"));
        var moves = SourceRemap.Suggest(config, @"C:\Users\camille", p => p == @"C:\Users\camille\Documents");
        var keep = moves.Select(m => new SourceRemap.Decision(m, SourceRemap.Choice.Keep)).ToArray();
        Assert.Equal(0, SourceRemap.Apply(config, keep));
        Assert.Equal([@"C:\Users\chris\Documents", @"D:\Photos"], config.Backups.Single().SourcePaths);
        Assert.Equal(@"-C:\Users\chris\Documents\Cache", config.Backups.Single().FiltersText);

        var stopAll = moves.Select(m => new SourceRemap.Decision(m, SourceRemap.Choice.Stop)).ToArray();
        Assert.Equal(["local_docs"], SourceRemap.Emptied(config, stopAll));
        Assert.Empty(SourceRemap.Emptied(config, [stopAll[1], keep[0]]));
    }

    /// <summary>Backspace's own rules name a folder as restic does: they were
    /// left behind, and what was left out was backed up (U463).</summary>
    [Fact]
    public void Folders_left_out_in_the_app_stay_left_out_in_the_new_account()
    {
        PlatformTest.WindowsOnly("Windows exclusion rules (C:/...); the escaped names of Linux and macOS are the test below");
        const string old = @"C:\Users\chris $1\Documents", here = @"C:\Users\camille [x]\Documents";
        var rules = FolderExclusion.Add(PickerExclusions.With("*.tmp\r\n!?:/Users/chris $$1/Documents/Keep/\r\n?:/Users/chris $$1/DocumentsOld/", [old + @"\Videos"]),
            FolderExclusion.Rule(old + @"\Old")!);
        var config = Config(("local_docs", [old], rules));
        SourceRemap.Apply(config, [new(new(config.Backups.Single().Id, "local_docs", old, here), SourceRemap.Choice.UseFound)]);
        var moved = config.Backups.Single().FiltersText;
        Assert.Equal([here + @"\Videos"], PickerExclusions.Read(moved)); // Still an unticked folder of the folder list.
        Assert.NotNull(FolderExclusion.ExcludedBy(moved, here + @"\Old"));
        Assert.Null(FolderExclusion.ExcludedBy(moved, here + @"\Letters"));
        Assert.Contains("!?:/Users/camille [[]x]/Documents/Keep/", moved);
        Assert.Contains("?:/Users/chris $$1/DocumentsOld/", moved); // Another folder.
    }

    [Fact]
    public void A_folder_with_special_characters_stays_left_out_on_Mac_and_Linux()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("macOS and Linux folder names");
        const string old = "/home/chris/Docs [a]", here = "/home/camille/Docs [a]";
        var config = Config(("docs", [old], PickerExclusions.With("", [old + "/Videos"])));
        SourceRemap.Apply(config, [new(new(config.Backups.Single().Id, "docs", old, here), SourceRemap.Choice.UseFound)]);
        Assert.Equal([here + "/Videos"], PickerExclusions.Read(config.Backups.Single().FiltersText));
    }

    [Fact]
    public void Only_rules_under_the_replaced_folder_follow_it()
    {
        var config = Config(("local_docs", [@"C:\Users\chris\Documents", @"C:\Users\chris\Music"],
            "-C:\\Users\\chris\\Documents\\Cache\n-C:\\Users\\chris\\DocumentsOld\n-C:\\Users\\chris\\Music\\Temp"));
        var moves = SourceRemap.Suggest(config, @"C:\Users\camille", p => p is @"C:\Users\camille\Documents" or @"C:\Users\chris\Music");
        SourceRemap.Apply(config, [new(moves.Single(), SourceRemap.Choice.UseFound)]);
        Assert.Equal("-C:\\Users\\camille\\Documents\\Cache\n-C:\\Users\\chris\\DocumentsOld\n-C:\\Users\\chris\\Music\\Temp", config.Backups.Single().FiltersText);
    }

    [Fact]
    public void Mac_and_Linux_account_folders_are_recognised()
    {
        Assert.Equal("/Users/chris", SourceRemap.ProfileRootOf("/Users/chris/Documents"));
        Assert.Equal("/home/chris", SourceRemap.ProfileRootOf("/home/chris"));
        Assert.Equal(@"C:\Users\chris", SourceRemap.ProfileRootOf(@"C:\Users\chris\Documents"));
        Assert.Null(SourceRemap.ProfileRootOf("/Volumes/Photos/2026"));
        Assert.Null(SourceRemap.ProfileRootOf(@"C:\Usersx\chris"));
        var config = Config(("mac", ["/Users/chris/Documents"], ""));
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
            Be("5f1c0b6e-old-laptop", "STUDY-PC");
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
            Be("5f1c0b6e-old-laptop", "STUDY-PC");
            ComputerClaim.ClaimHere();
            Assert.Null(ScheduleConditions.Blocked(plan, [], () => false, () => true));
            Be("9a77d2c4-new-laptop", "CAMILLE-LAPTOP");
            Assert.True(ComputerClaim.RestoreOnly);
            Assert.Equal("STUDY-PC backs up from these settings; this computer only restores", ScheduleConditions.Blocked(plan, [], () => false, () => true));
            ComputerClaim.ClaimHere();
            Assert.False(ComputerClaim.RestoreOnly);
            Assert.Null(ScheduleConditions.Blocked(plan, [], () => false, () => true));
        }
        finally { Environment.SetEnvironmentVariable("BACKSPACE_CONFIG_ROOT", previousRoot); }
    }

    /// <summary>U355: the settings copy kept with the backups tells a computer
    /// that another one, sharing its settings, took over after it.</summary>
    [Fact]
    public void A_newer_take_over_found_with_the_backups_makes_this_computer_restore_only()
    {
        var settingsId = VaultFile.NewId();
        var key = SettingsRecoveryCopy.Lock.WithPassword("backups pw");
        Be("5f1c0b6e-old-laptop", "STUDY-PC");
        Assert.True(ComputerClaim.ClaimHere(_root));
        var mine = ComputerClaim.Read(_root)!;
        Be("9a77d2c4-new-laptop", "NEW-LAPTOP");
        var newLaptop = new ComputerClaim.Claim(ComputerClaim.ThisId()!, "NEW-LAPTOP", mine.SinceUtc.AddHours(1));
        byte[] CopyWith(ComputerClaim.Claim claim) => SettingsRecoveryCopy.Seal(SettingsRecoveryCopyTests.Source(settingsId, claim, "{}", claim.Name), key, null);

        Be("5f1c0b6e-old-laptop", "STUDY-PC");
        Assert.Equal(newLaptop, SettingsRecoveryCopyWriter.NewerClaimElsewhere(CopyWith(newLaptop), key, mine));
        // Its own claim, an older one, or another key: nothing changes.
        Assert.Null(SettingsRecoveryCopyWriter.NewerClaimElsewhere(CopyWith(mine), key, mine));
        Assert.Null(SettingsRecoveryCopyWriter.NewerClaimElsewhere(CopyWith(newLaptop with { SinceUtc = mine.SinceUtc.AddHours(-1) }), key, mine));
        Assert.Null(SettingsRecoveryCopyWriter.NewerClaimElsewhere(CopyWith(newLaptop), SettingsRecoveryCopy.Lock.WithPassword("another password"), mine));
        // Already restore-only here: nothing more to adopt.
        Assert.Null(SettingsRecoveryCopyWriter.NewerClaimElsewhere(CopyWith(newLaptop), key, newLaptop with { SinceUtc = mine.SinceUtc }));

        ComputerClaim.Adopt(newLaptop, _root);
        Assert.Equal("NEW-LAPTOP", ComputerClaim.OtherComputer(_root));
    }
}
