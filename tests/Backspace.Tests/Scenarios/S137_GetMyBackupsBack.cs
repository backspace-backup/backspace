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
/// U355 (owner go-ahead, 9 December 2026; reworked on the owner's comments of
/// 10 December): the laptop is gone (stolen, or its system reinstalled) and
/// the Backspace folder with it. On the new computer Backspace starts empty;
/// "Get my backups back" finds the settings copy kept beside the backups.
/// It never asks a password the person doesn't already need: backups without
/// one open straight away, backups with one ask that password (needed to
/// restore anyway), and the saved-passwords password is optional. What comes
/// back is shown before anything changes. Until the person chooses, the
/// computer only restores. Once the new one is made "my computer" and backs
/// up, the old laptop, if it ever backs up again, finds that out at the
/// destination and only restores from then on. The same computer with its
/// system reinstalled is recognised and offered carrying on first.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S137_GetMyBackupsBack : ScenarioBase
{
    protected override string ScenarioName => "S137-get-my-backups-back";

    [AvaloniaFact] public async Task Run_S137() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var previous = Environment.GetEnvironmentVariable(ComputerClaim.TestVariable);
        var previousPrompt = VaultGate.Prompt;
        var vaultPath = ServiceLocator.Secrets.FilePath;
        var suiteVault = File.ReadAllBytes(vaultPath);
        var idPath = Path.Combine(ComputerClaim.PortableRoot(AppPaths.ConfigRoot), SettingsRecoveryCopy.IdFileName);
        try
        {
            // ---- The old laptop, STUDY-PC: a backup with a password to an external drive, a Google Drive
            // destination too, and saved passwords locked with a password nobody remembers. ----
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|STUDY-PC");
            File.Delete(ComputerClaim.PathOf());
            File.Delete(idPath);
            Assert.Null(ComputerClaim.ClaimIfUnclaimed());
            var oldLaptopClaim = ComputerClaim.Read()!;
            ServiceLocator.Secrets.ChangePassword("a password nobody wrote down");
            var drive = ctx.MakeLocalDestination("My Passport");
            var storage = Directory.CreateDirectory(Path.Combine(drive, "Backup", "Backspace", "local_dropbox")).FullName;
            File.WriteAllText(Path.Combine(storage, "config"), "restic storage"); // What restic leaves at a storage's root.
            var dest = new Destination { Name = "External - My Passport", Kind = DestinationKind.LocalFolder, PathOrSubpath = storage, Encrypted = true };
            dest.StoragePasswordRef = ServiceLocator.Secrets.PutNew("dest", "storage-password-1");
            var google = new Destination { Name = "Google Drive - backspace-5e1f2a3b", Kind = DestinationKind.GoogleDrive, PathOrSubpath = "backspace-5e1f2a3b", Encrypted = true };
            google.OAuthTokenRef = ServiceLocator.Secrets.PutNew("oauth", "{\"access_token\":\"old\"}");
            google.StoragePasswordRef = ServiceLocator.Secrets.PutNew("dest", "google-storage-password");
            var backup = new Backup { Name = "local_dropbox", SourcePaths = { ctx.MakeSource("dropbox", targetBytes: 20_000) } };
            backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
            backup.LastRunEndUtc = DateTime.UtcNow.AddDays(-3);
            ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Destinations.Add(google); cfg.Backups.Add(backup); });
            var settingsId = SettingsRecoveryCopy.SettingsId();

            // After its backup, the copy is written beside the storage, locked with that backup's password.
            SettingsRecoveryCopyWriter.ForgetForTests();
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Written,
                await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            var copyPath = Path.Combine(storage, SettingsRecoveryCopy.FileNameFor(settingsId));
            Assert.True(File.Exists(copyPath));
            var written = SettingsRecoveryCopy.Peek(File.ReadAllBytes(copyPath));
            Assert.True(written.NeedsBackupsPassword);
            Assert.True(written.HasSavedPasswords);
            Assert.Equal(dest.Id, written.DestinationId);
            // An unchanged copy isn't written again.
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Unchanged,
                await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            // U456 (GitHub issue #4, finding 5): the backups have a password
            // that isn't among the saved passwords. The copy was written
            // without one; now the locked one stays as it is.
            var locked = File.ReadAllBytes(copyPath);
            foreach (var missing in new[] { "dest:no-such-entry", null })
            {
                var unknown = new Destination { Id = dest.Id, Name = dest.Name, Kind = dest.Kind, PathOrSubpath = storage, Encrypted = true, StoragePasswordRef = missing };
                Assert.Equal(SettingsRecoveryCopyWriter.Outcome.PasswordMissing,
                    await SettingsRecoveryCopyWriter.UpdateAsync(unknown, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
                Assert.Equal(locked, File.ReadAllBytes(copyPath));
            }
            // A folder that isn't a backup storage gets none.
            var notStorage = new Destination { Name = "Elsewhere", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("empty") };
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.NotABackupStorage,
                await SettingsRecoveryCopyWriter.UpdateAsync(notStorage, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            Assert.Empty(Directory.GetFiles(notStorage.PathOrSubpath!));
            // Robin's laptop keeps its own settings on the same drive, saved later, its backups without a password.
            var robinId = VaultFile.NewId();
            var robinStorage = Directory.CreateDirectory(Path.Combine(drive, "Backup", "Robin")).FullName;
            File.WriteAllText(Path.Combine(robinStorage, "config"), "restic storage");
            File.WriteAllBytes(Path.Combine(robinStorage, SettingsRecoveryCopy.FileNameFor(robinId)), SettingsRecoveryCopy.Seal(
                new SettingsRecoveryCopy.Source(robinId, "robin-dest", "{\"backups\":[{\"name\":\"robin_local_c\"}],\"destinations\":[]}",
                    new ComputerClaim.Claim("robin", "ROBIN-PC", DateTime.UtcNow), "ROBIN-PC", DateTime.UtcNow.AddMinutes(5), "1.6.1", 1),
                SettingsRecoveryCopy.Lock.None(robinId), null));

            // ---- The new laptop: no Backspace folder, nothing set up. ----
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "9a77d2c4-new-laptop|NEW-LAPTOP");
            File.Delete(ComputerClaim.PathOf());
            File.Delete(idPath);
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

            // Settings a newer Backspace saved, locked with a password: opening
            // them closed Backspace; now it says which version it needs (U463).
            var newerDrive = ctx.MakeLocalDestination("Newer");
            var newerId = VaultFile.NewId();
            File.WriteAllText(Path.Combine(newerDrive, "config"), "restic storage");
            File.WriteAllBytes(Path.Combine(newerDrive, SettingsRecoveryCopy.FileNameFor(newerId)), SettingsRecoveryCopy.Seal(
                new SettingsRecoveryCopy.Source(newerId, "newer-dest", "{\"schemaVersion\":99,\"backups\":[],\"destinations\":[]}",
                    new ComputerClaim.Claim("newer", "NEWER-PC", DateTime.UtcNow), "NEWER-PC", DateTime.UtcNow, "9.0.0", 99),
                SettingsRecoveryCopy.Lock.WithPassword("newer-password"), null));
            var newerWindow = new RecoverSettingsWindow(ServiceLocator.Config.Current) { PickFolder = () => Task.FromResult<string?>(newerDrive) };
            var newerAnswer = newerWindow.AskAsync(owner);
            await ctx.Driver.PumpAsync(200);
            Assert.True(ctx.Driver.ClickButton(newerWindow, "A drive or folder"));
            Assert.True(ctx.Driver.WaitFor(() => Texts(newerWindow).Contains("Settings from NEWER-PC"), 10_000));
            ctx.Driver.EnterText(newerWindow, "BackupsPassword", "newer-password");
            Assert.True(ctx.Driver.ClickButton(newerWindow, "Open"));
            await ctx.Driver.PumpAsync(200);
            Assert.Contains("These settings can't be read", Texts(newerWindow));
            ctx.Snapshot(newerWindow, "settings from a newer version",
                "\"These settings can't be read\", with the reason (saved by a newer version) and Back.");
            newerWindow.Close();
            await newerAnswer;
            var emptyFolder = ctx.MakeLocalDestination("USB stick");
            var picks = new System.Collections.Generic.Queue<string>([emptyFolder, drive]);
            var window = new RecoverSettingsWindow(ServiceLocator.Config.Current) { PickFolder = () => Task.FromResult<string?>(picks.Dequeue()) };
            var recovered = window.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "where are your backups",
                "\"Get your backups back\": Backspace keeps a copy of your settings with your backups. Six choices: Google Drive, Dropbox, OneDrive, OneDrive for work or school, A drive or folder, S3-compatible storage; then Cancel. No password is mentioned.");

            // The folder can't be looked in at all: an error, not "nothing there" (U463).
            Assert.ThrowsAny<IOException>(() => SettingsRecoveryStorage.FindInFolder(Path.Combine(emptyFolder, "unplugged"), 3, 100, default));

            // The wrong drive first: nothing there, and what to do instead.
            Assert.True(ctx.Driver.ClickButton(window, "A drive or folder"));
            Assert.True(ctx.Driver.WaitFor(() => Texts(window).Contains("No settings found there"), 10_000));
            ctx.Snapshot(window, "nothing on that drive",
                "\"No settings found there\": no settings copy in the USB stick folder; a copy is kept after each backup from Backspace 1.6.1 on; Choose another place or Close.");

            Assert.True(ctx.Driver.ClickButton(window, "Choose another place"));
            await ctx.Driver.PumpAsync(100);
            Assert.True(ctx.Driver.ClickButton(window, "A drive or folder"));
            Assert.True(ctx.Driver.WaitFor(() => Texts(window).Contains("Choose your settings"), 10_000));
            var radios = window.GetVisualDescendants().OfType<RadioButton>().ToList();
            Assert.Equal(2, radios.Count);
            Assert.True(radios[0].IsChecked); // Newest first: Robin's.
            Assert.Contains("Settings from ROBIN-PC", Texts(radios[0]));
            Assert.Contains("Settings from STUDY-PC", Texts(radios[1]));
            var passwordBox = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "BackupsPassword");
            Assert.False(passwordBox.IsEffectivelyVisible); // Robin's backups have no password: none asked.
            ctx.Snapshot(window, "two computers keep settings there",
                "\"Choose your settings\": Settings from ROBIN-PC (ticked, the newest) and Settings from STUDY-PC, each with its date, 1 backup and where it was found. ROBIN-PC's backups have no password, so no password box is shown; Back and Open.");

            radios[1].IsChecked = true;
            await ctx.Driver.PumpAsync(100);
            Assert.True(passwordBox.IsEffectivelyVisible);
            Assert.Contains("It's needed to restore them anyway; no other password is asked.", Texts(window));
            ctx.Snapshot(window, "their backups have a password",
                "STUDY-PC ticked: a box \"Password of these backups\" appears, with \"The password chosen for these backups when they were set up. It's needed to restore them anyway; no other password is asked.\"");

            // A wrong password opens nothing and changes nothing.
            ctx.Driver.EnterText(window, "BackupsPassword", "a password nobody wrote down");
            Assert.True(ctx.Driver.ClickButton(window, "Open"));
            await ctx.Driver.PumpAsync(100);
            var problem = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PasswordProblem");
            Assert.True(problem.IsVisible);
            Assert.StartsWith("This password doesn't open the settings from STUDY-PC.", problem.Text);
            Assert.Equal(VaultState.NoVault, ServiceLocator.Secrets.Refresh());
            ctx.Snapshot(window, "a wrong password",
                "The same list with STUDY-PC ticked and a red line: \"This password doesn't open the settings from STUDY-PC. Type the password of the backups kept here.\" (The saved-passwords password was typed: it isn't the one asked.)");

            ctx.Driver.EnterText(window, "BackupsPassword", "storage-password-1");
            Assert.True(ctx.Driver.ClickButton(window, "Open"));
            await ctx.Driver.PumpAsync(200);
            Assert.Contains("Settings from STUDY-PC", Texts(window));
            Assert.Contains("Backups: local_dropbox", Texts(window));
            Assert.Contains("Destinations: External - My Passport, Google Drive - backspace-5e1f2a3b", Texts(window));
            Assert.Contains("Google Drive - backspace-5e1f2a3b: sign in again, its backups' password", Texts(window));
            Assert.DoesNotContain("External - My Passport: ", Texts(window)); // Its password was just typed.
            ctx.Snapshot(window, "what comes back",
                "\"Settings from STUDY-PC\": Backups: local_dropbox; Destinations: External - My Passport, Google Drive. Under \"Your other sign-ins and passwords\", an optional saved-passwords box, and the list of what is otherwise asked when first needed: Google Drive: sign in again, its backups' password. \"Nothing runs yet…\" Back and Bring back these settings.");

            // The saved-passwords password is optional; a wrong one says so and changes nothing.
            ctx.Driver.EnterText(window, "SavedPasswordsPassword", "a guess");
            Assert.True(ctx.Driver.ClickButton(window, "Bring back these settings"));
            await ctx.Driver.PumpAsync(200);
            var applyProblem = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ApplyProblem");
            Assert.True(applyProblem.IsVisible);
            Assert.StartsWith("That isn't the saved-passwords password.", applyProblem.Text);
            Assert.Empty(ServiceLocator.Config.Current.Backups);
            Assert.Equal(VaultState.NoVault, ServiceLocator.Secrets.Refresh());

            // Left empty: Backspace keeps the backups' password typed, in new saved passwords chosen here.
            ctx.Driver.EnterText(window, "SavedPasswordsPassword", "");
            var create = new E2E.VaultWindowPrompt(ctx, "new saved passwords", "new laptop password");
            VaultGate.Prompt = create;
            Assert.True(ctx.Driver.ClickButton(window, "Bring back these settings"));
            Assert.True(ctx.Driver.WaitFor(() => recovered.IsCompleted, 10_000));
            Assert.True(await recovered);
            Assert.Equal([VaultPromptMode.Create], create.Asked);
            // The settings are back; the backups' password typed is kept; Google Drive's sign-in will be asked.
            Assert.Equal(VaultState.Unlocked, ServiceLocator.Secrets.State);
            Assert.Equal("storage-password-1", ServiceLocator.Secrets.Get(dest.StoragePasswordRef!));
            Assert.False(ServiceLocator.Secrets.TryGet(google.OAuthTokenRef!, out _));
            Assert.Equal("local_dropbox", ServiceLocator.Config.Current.Backups.Single().Name);
            Assert.Equal(settingsId, SettingsRecoveryCopy.SettingsId());
            Assert.Equal("STUDY-PC", ComputerClaim.OtherComputer());
            var skipped = await ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), default);
            Assert.Equal(BackupRunStatus.Skipped, skipped.Status);

            // Restoring from Google Drive asks for its sign-in and its backups' password first,
            // instead of failing to read; My Passport's password was kept: nothing asked.
            string? asked = null;
            RestoreViewModel.FinishDestinationOverride = (_, notice) => { asked = notice; return Task.FromResult<Destination?>(null); };
            try
            {
                var restore = new RestoreViewModel();
                var recoveredBackup = ServiceLocator.Config.Current.Backups.Single();
                restore.SelectedBackup = recoveredBackup;
                restore.SelectedSourcePath = recoveredBackup.SourcePaths[0];
                restore.MultiSourceMode = false;
                restore.SelectedDestination = ServiceLocator.Config.Current.Destinations.Single(d => d.Id == google.Id);
                restore.NextFromDestinationCommand.Execute(null);
                Assert.True(ctx.Driver.WaitFor(() => restore.LoadError is not null, 10_000));
                Assert.StartsWith("To restore from «Google Drive - backspace-5e1f2a3b», first connect your", asked);
                Assert.EndsWith("account and enter the password of its backups, then save.", asked);
                Assert.Contains("isn't set up on this computer yet", restore.LoadError);
                asked = null;
                restore.SelectedDestination = ServiceLocator.Config.Current.Destinations.Single(d => d.Id == dest.Id);
                restore.NextFromDestinationCommand.Execute(null);
                await ctx.Driver.PumpAsync(300);
                Assert.Null(asked);
            }
            finally { RestoreViewModel.FinishDestinationOverride = null; }

            // Had the saved-passwords password been remembered, everything comes back at once.
            var opened = SettingsRecoveryCopy.Open(File.ReadAllBytes(copyPath), "storage-password-1")!;
            Assert.Equal(SettingsRecovery.Applied.WrongSavedPasswordsPassword,
                await SettingsRecovery.ApplyAsync(opened, "a guess", null, ServiceLocator.Config, ServiceLocator.Secrets));
            Assert.Equal(SettingsRecovery.Applied.Done,
                await SettingsRecovery.ApplyAsync(opened, "a password nobody wrote down", null, ServiceLocator.Config, ServiceLocator.Secrets));
            Assert.Equal("{\"access_token\":\"old\"}", ServiceLocator.Secrets.Get(google.OAuthTokenRef!));
            Assert.Equal("google-storage-password", ServiceLocator.Secrets.Get(google.StoragePasswordRef!));
            ctx.Report.RecordNote("Saved passwords", "Left empty: new saved passwords were chosen and hold the backups' password typed; Google Drive's sign-in is asked when first needed. Typed correctly instead: every sign-in and password came back at once. A wrong one changed nothing.");

            // The choice, each option saying when it fits, and when the other computer last backed up.
            var choice = new OtherComputerWindow("STUDY-PC", [], ServiceLocator.Config.Current);
            var chosen = choice.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            Assert.Contains("STUDY-PC last backed up 3d ago.", Texts(choice));
            Assert.Contains("Backups run from here from now on, adding to the same history, and STUDY-PC stops backing up. Its backups stay: you can still get files back from them in Restore files, and its last backup is kept 6 months whatever your keep settings say. For STUDY-PC itself after reinstalling its system, or a computer that replaces it.", Texts(choice));
            ctx.Snapshot(choice, "only get files back, or back up from here",
                "\"Backspace was set up on STUDY-PC\": STUDY-PC last backed up 3d ago. Get my files back (for a borrowed or second computer) and Make this my computer (STUDY-PC stops backing up, its backups stay and files can still be got back in Restore files, its last backup kept 6 months whatever the keep settings say; for a computer that replaces it, or the same one after reinstalling its system).");
            Assert.True(ctx.Driver.ClickButton(choice, "Make this my computer"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(OtherComputerWindow.Choice.TakeOver, await chosen);
            OtherComputerFlow.TakeOver("STUDY-PC", []);
            Assert.Null(ComputerClaim.OtherComputer());

            // Running backups while nobody is signed in belongs to the computer: offered once.
            var offer = new OtherComputerWindow("STUDY-PC", []);
            var later = false;
            offer.ShowBackgroundOffer(() => { }, () => { later = true; offer.Close(); });
            ctx.Driver.Show(offer);
            await ctx.Driver.PumpAsync(200);
            ctx.Snapshot(offer, "backups when nobody is signed in",
                "\"This computer backs up from now on\": backups run on schedule while you're signed in; if STUDY-PC also backed up when nobody was signed in, set that up here too (it belongs to each computer, not to the Backspace folder). Not now and Set it up.");
            Assert.True(ctx.Driver.ClickButton(offer, "Not now"));
            Assert.True(later);

            // The new laptop backs up: its copy now names it.
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.Written,
                await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            Assert.Equal("NEW-LAPTOP", SettingsRecoveryCopy.Peek(File.ReadAllBytes(copyPath)).Computer);

            // The old laptop comes back (found, say), its own folder still naming it.
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, "5f1c0b6e-old-laptop|STUDY-PC");
            ComputerClaim.Adopt(oldLaptopClaim);
            SettingsRecoveryCopyWriter.ForgetForTests();
            Assert.Null(ComputerClaim.OtherComputer());
            var before = File.ReadAllBytes(copyPath);
            Assert.Equal(SettingsRecoveryCopyWriter.Outcome.TakenOverElsewhere,
                await SettingsRecoveryCopyWriter.UpdateAsync(dest, ServiceLocator.Config.Current, ServiceLocator.Secrets, default));
            Assert.Equal("NEW-LAPTOP", ComputerClaim.OtherComputer());
            Assert.Equal(before, File.ReadAllBytes(copyPath)); // The new laptop's copy stays.
            ctx.Report.RecordNote("Old laptop", "After NEW-LAPTOP took over and backed up, STUDY-PC's next copy update found the newer claim at the destination: STUDY-PC only restores, and the copy was left as NEW-LAPTOP wrote it.");

            // ---- The same computer, its system reinstalled and its files put back by hand
            // (the Backspace folder copied too): the same question and the same two choices,
            // Make this my computer first, with one line saying why. ----
            var reinstalled = new OtherComputerWindow("STUDY-PC", [], ServiceLocator.Config.Current, thisComputer: "study-pc");
            Assert.True(reinstalled.SameName);
            var answer = reinstalled.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            Assert.Contains("Backspace was set up on STUDY-PC", Texts(reinstalled));
            Assert.Contains("This computer is also called STUDY-PC: if you reinstalled it, choose Make this my computer.", Texts(reinstalled));
            var options = reinstalled.GetVisualDescendants().OfType<Button>().Where(b => b.Name is "TakeOverOption" or "RestoreOnlyOption").ToList();
            Assert.Equal(["TakeOverOption", "RestoreOnlyOption"], options.Select(o => o.Name)); // Make this my computer first.
            ctx.Snapshot(reinstalled, "the same computer, reinstalled",
                "\"Backspace was set up on STUDY-PC\", when it last backed up, and: this computer is also called STUDY-PC, if you reinstalled its system choose Make this my computer. The same two choices as always, Make this my computer first.");
            Assert.True(ctx.Driver.ClickButton(reinstalled, "Make this my computer"));
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(OtherComputerWindow.Choice.TakeOver, await answer);
            // Another name: the same question and choices, Get my files back first, no hint, no warning.
            var other = new OtherComputerWindow("STUDY-PC", [], ServiceLocator.Config.Current, thisComputer: "NEW-LAPTOP",
                nowUtc: DateTime.UtcNow);
            Assert.False(other.SameName);
            var otherAnswer = other.AskAsync(owner);
            await ctx.Driver.PumpAsync(300);
            Assert.Contains("Backspace was set up on STUDY-PC", Texts(other));
            Assert.DoesNotContain("also called", Texts(other));
            Assert.DoesNotContain("still in use", Texts(other));
            Assert.Equal(["RestoreOnlyOption", "TakeOverOption"], other.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Name is "TakeOverOption" or "RestoreOnlyOption").Select(o => o.Name));
            other.Close();
            Assert.Equal(OtherComputerWindow.Choice.RestoreOnly, await otherAnswer);

            // Its saved passwords, copied with the folder, are locked on the reinstalled system. Nobody
            // wrote that password down: "I don't remember it" starts new ones, keeping the old file.
            var unlock = new VaultPasswordWindow(new VaultPromptRequest(VaultPromptMode.Unlock, "Restoring needs your saved passwords.", _ => Task.FromResult<string?>(VaultGate.WrongPassword))
            {
                StartOver = _ => Task.FromResult<string?>(null),
                StartOverDetail = VaultGate.ForgottenDetailFor(ServiceLocator.Config.Current),
            });
            ctx.Driver.Show(unlock);
            await ctx.Driver.PumpAsync(200);
            Assert.True(unlock.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ForgotButton").IsEffectivelyVisible);
            ctx.Snapshot(unlock, "saved passwords locked after reinstalling",
                "\"Enter your saved-passwords password\" with, at the bottom left, I don't remember it; Not now and Unlock on the right.");
            unlock.ForgotForTests();
            await ctx.Driver.PumpAsync(200);
            Assert.Contains("Start over without the password", Texts(unlock));
            Assert.Contains("Google Drive - backspace-5e1f2a3b: sign in again, its backups' password", Texts(unlock));
            ctx.Snapshot(unlock, "start over without the password",
                "\"Start over without the password\": your backups and settings stay as they are; new, empty saved passwords, the old file kept in case the password turns up; then each of these is asked when first needed (External - My Passport: its backups' password; Google Drive: sign in again, its backups' password). A new password (or none), Cancel and Start over.");
            unlock.Close();
            owner.Close();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ComputerClaim.TestVariable, previous);
            VaultGate.Prompt = previousPrompt;
            File.Delete(ComputerClaim.PathOf());
            File.Delete(idPath);
            // The suite's own saved passwords, as they were.
            File.WriteAllBytes(vaultPath, suiteVault);
            ServiceLocator.Secrets.Refresh();
        }
    }

    private static string Texts(Avalonia.Visual root)
        => string.Join("\n", root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
}
