using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U355 (owner go-ahead, 9 December 2026): the laptop is gone (stolen, or its
/// system reinstalled) and the Backspace folder with it. On the new computer
/// Backspace starts empty; "Get my backups back" finds the encrypted settings
/// copy kept beside the backups, the saved-passwords password opens it, and
/// what comes back is shown before anything changes. Until the person
/// chooses, the computer only restores. Once the new one is made "my
/// computer" and backs up, the old laptop, if it ever backs up again, finds
/// that out at the destination and only restores from then on.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S137_GetMyBackupsBack : ScenarioBase
{
    protected override string ScenarioName => "S137-get-my-backups-back";

    [AvaloniaFact] public async Task Run_S137() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var previous = Environment.GetEnvironmentVariable(ComputerClaim.TestVariable);
        var vaultPath = ServiceLocator.Secrets.FilePath;
        var suiteVault = File.ReadAllBytes(vaultPath);
        try
        {
            // ---- The old laptop, STUDY-PC: a backup to an external drive, saved passwords with a password. ----
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|STUDY-PC");
            File.Delete(ComputerClaim.PathOf());
            Assert.Null(ComputerClaim.ClaimIfUnclaimed());
            var oldLaptopClaim = ComputerClaim.Read()!;
            ServiceLocator.Secrets.ChangePassword("correct horse battery");
            var drive = ctx.MakeLocalDestination("My Passport");
            var storage = Directory.CreateDirectory(Path.Combine(drive, "Backup", "Backspace", "local_dropbox")).FullName;
            File.WriteAllText(Path.Combine(storage, "config"), "restic storage"); // What restic leaves at a storage's root.
            var dest = new Destination { Name = "External - My Passport", Kind = DestinationKind.LocalFolder, PathOrSubpath = storage };
            dest.StoragePasswordRef = ServiceLocator.Secrets.PutNew("dest", "storage-password-1");
            var backup = new Backup { Name = "local_dropbox", SourcePaths = { ctx.MakeSource("dropbox", targetBytes: 20_000) } };
            backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
            ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

            // After its backup, the copy is written beside the storage.
            SettingsRecoveryCopyWriter.ForgetForTests();
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Written,
                await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            var copyName = SettingsRecoveryCopy.FileNameFor(ServiceLocator.Secrets.VaultId!);
            var copyPath = Path.Combine(storage, copyName);
            Assert.True(File.Exists(copyPath));
            // A folder that isn't a backup storage gets none.
            var notStorage = new Destination { Name = "Elsewhere", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("empty") };
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.NotABackupStorage,
                await SettingsRecoveryCopyWriter.UpdateAsync(notStorage, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            Assert.Empty(Directory.GetFiles(notStorage.PathOrSubpath!));
            // Robin's laptop keeps its own settings on the same drive, saved later.
            var (robinVault, robinKey, robinId) = SettingsRecoveryCopyTests.Vault("robin's password");
            var robinStorage = Directory.CreateDirectory(Path.Combine(drive, "Backup", "Robin")).FullName;
            File.WriteAllText(Path.Combine(robinStorage, "config"), "restic storage");
            File.WriteAllBytes(Path.Combine(robinStorage, SettingsRecoveryCopy.FileNameFor(robinId)),
                SettingsRecoveryCopy.Seal(robinVault, robinKey, "{\"backups\":[{\"name\":\"robin_local_c\"}],\"destinations\":[]}",
                    new ComputerClaim.Claim("robin", "ROBIN-PC", DateTime.UtcNow), "ROBIN-PC", DateTime.UtcNow.AddMinutes(5), "1.6.0", 1));

            // ---- The new laptop: no Backspace folder, nothing set up. ----
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "9a77d2c4-new-laptop|NEW-LAPTOP");
            File.Delete(ComputerClaim.PathOf());
            File.Delete(vaultPath);
            File.Delete(vaultPath + ".bak");
            ServiceLocator.Secrets.Refresh();
            Assert.Equal(VaultState.NoVault, ServiceLocator.Secrets.State);
            ServiceLocator.Config.Update(cfg => { cfg.Destinations.Clear(); cfg.Backups.Clear(); });

            using (var main = new MainWindowViewModel())
            {
                var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 700, DataContext = main });
                await ctx.Driver.PumpAsync(400);
                Assert.True(host.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible
                    && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Get my backups back")));
                ctx.Snapshot(host, "a new computer",
                    "Backups, empty: \"Let's set up your first backup\" with Set up a backup and, beside it, Get my backups back; under them a line saying it brings back backups and settings from a computer that's gone or was reinstalled.");
                host.Close();
            }

            var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
            var emptyFolder = ctx.MakeLocalDestination("USB stick");
            var picks = new System.Collections.Generic.Queue<string>([emptyFolder, drive]);
            var window = new RecoverSettingsWindow(ServiceLocator.Config.Current) { PickFolder = () => Task.FromResult<string?>(picks.Dequeue()) };
            var recovered = window.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "where are your backups",
                "\"Get your backups back\": Backspace keeps an encrypted copy of your settings with your backups. Six choices: Google Drive, Dropbox, OneDrive, OneDrive for work or school, A drive or folder, S3-compatible storage; then Cancel.");

            // The wrong drive first: nothing there, and what to do instead.
            Assert.True(ctx.Driver.ClickButton(window, "A drive or folder"));
            Assert.True(ctx.Driver.WaitFor(() => Texts(window).Contains("No settings found there"), 10_000));
            ctx.Snapshot(window, "nothing on that drive",
                "\"No settings found there\": no settings copy in the USB stick folder; copies are kept from Backspace 1.6 on, after each backup; Choose another place or Close.");

            Assert.True(ctx.Driver.ClickButton(window, "Choose another place"));
            await ctx.Driver.PumpAsync(100);
            Assert.True(ctx.Driver.ClickButton(window, "A drive or folder"));
            Assert.True(ctx.Driver.WaitFor(() => Texts(window).Contains("Choose your settings"), 10_000));
            var radios = window.GetVisualDescendants().OfType<RadioButton>().ToList();
            Assert.Equal(2, radios.Count);
            Assert.True(radios[0].IsChecked); // Newest first: Robin's.
            Assert.Contains("Settings from ROBIN-PC", Texts(radios[0]));
            Assert.Contains("Settings from STUDY-PC", Texts(radios[1]));
            ctx.Snapshot(window, "two computers keep settings there",
                "\"Choose your settings\": two choices, Settings from ROBIN-PC (ticked, the newest) and Settings from STUDY-PC, each with its date, 1 backup and where it was found; a password box, a line saying it's the saved-passwords password, not the storage's; Back and Open.");

            // A wrong password opens nothing and changes nothing.
            ctx.Driver.EnterText(window, "RecoveryPassword", "correct horse");
            Assert.True(ctx.Driver.ClickButton(window, "Open"));
            await ctx.Driver.PumpAsync(100);
            var problem = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PasswordProblem");
            Assert.True(problem.IsVisible);
            Assert.Equal("This password doesn't open any of these settings.", problem.Text);
            Assert.Equal(VaultState.NoVault, ServiceLocator.Secrets.Refresh());
            ctx.Snapshot(window, "a wrong password",
                "The same list, with a red line: \"This password doesn't open any of these settings.\"");

            // The right one, Robin's still ticked: it opens STUDY-PC's settings, named on the next page.
            ctx.Driver.EnterText(window, "RecoveryPassword", "correct horse battery");
            Assert.True(ctx.Driver.ClickButton(window, "Open"));
            await ctx.Driver.PumpAsync(200);
            Assert.Contains("Settings from STUDY-PC", Texts(window));
            Assert.Contains("Backups: local_dropbox", Texts(window));
            Assert.Contains("Destinations: External - My Passport", Texts(window));
            ctx.Snapshot(window, "what comes back",
                "\"Settings from STUDY-PC\", saved today: Backups: local_dropbox; Destinations: External - My Passport; with their saved passwords. \"Nothing runs yet. Next, you choose whether this computer only gets files back, or backs up from now on instead of STUDY-PC.\" Back and Bring back these settings.");

            Assert.True(ctx.Driver.ClickButton(window, "Bring back these settings"));
            await ctx.Driver.PumpAsync(200);
            Assert.True(await recovered);
            // Everything is back, and this computer only restores until the person chooses.
            Assert.Equal(VaultState.Unlocked, ServiceLocator.Secrets.State);
            Assert.Equal("storage-password-1", ServiceLocator.Secrets.Get(dest.StoragePasswordRef!));
            Assert.Equal("local_dropbox", ServiceLocator.Config.Current.Backups.Single().Name);
            Assert.Equal("STUDY-PC", ComputerClaim.OtherComputer());
            var skipped = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), default);
            Assert.Equal(BackupRunStatus.Skipped, skipped.Status);

            // The choice, each option saying when it fits.
            var choice = new OtherComputerWindow("STUDY-PC", []);
            var chosen = choice.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            Assert.Contains("Restore from your backups. Nothing is backed up from this computer. For a borrowed or second computer.", Texts(choice));
            Assert.Contains("Backups run from here from now on, instead of STUDY-PC. For a computer that replaces it, or the same one after reinstalling its system.", Texts(choice));
            ctx.Snapshot(choice, "only get files back, or back up from here",
                "\"This isn't the computer that backs up\": Get my files back (for a borrowed or second computer) and Make this my computer (for a computer that replaces STUDY-PC, or the same one after reinstalling its system).");
            Assert.True(ctx.Driver.ClickButton(choice, "Make this my computer"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(OtherComputerWindow.Choice.TakeOver, await chosen);
            OtherComputerFlow.TakeOver("STUDY-PC", []);
            Assert.Null(ComputerClaim.OtherComputer());
            owner.Close();

            // The new laptop backs up: its copy now names it.
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Written,
                await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            Assert.Equal("NEW-LAPTOP", SettingsRecoveryCopy.Peek(File.ReadAllBytes(copyPath)).Computer);

            // The old laptop comes back (found, say), its own folder still naming it.
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|STUDY-PC");
            ComputerClaim.Adopt(oldLaptopClaim);
            Assert.Null(ComputerClaim.OtherComputer());
            var before = File.ReadAllBytes(copyPath);
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.TakenOverElsewhere,
                await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            Assert.Equal("NEW-LAPTOP", ComputerClaim.OtherComputer());
            Assert.Equal(before, File.ReadAllBytes(copyPath)); // The new laptop's copy stays.
            ctx.Report.RecordNote("Old laptop", "After NEW-LAPTOP took over and backed up, STUDY-PC's next copy update found the newer claim at the destination: STUDY-PC only restores, and the copy was left as NEW-LAPTOP wrote it.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, previous);
            File.Delete(ComputerClaim.PathOf());
            // The suite's own saved passwords, as they were.
            File.WriteAllBytes(vaultPath, suiteVault);
            ServiceLocator.Secrets.Refresh();
        }
    }

    private static string Texts(Avalonia.Visual root)
        => string.Join("\n", root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
}
