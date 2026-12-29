using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// U153: the vault password is asked only when a credential is about to be
/// saved (or read, on a new computer). Cancelling that question saves
/// nothing: no vault is created, no credential and no reference to one is
/// written, and nothing starts.
/// </summary>
public sealed class VaultGateViewModelTests
{
    /// <summary>Answers the password window like a person would.</summary>
    internal sealed class ScriptedPrompt(params string?[] answers) : IVaultPrompt
    {
        private readonly Queue<string?> _answers = new(answers);
        public List<VaultPromptMode> Asked { get; } = new();
        public List<string?> Errors { get; } = new();
        public async Task<bool> AskAsync(VaultPromptRequest request)
        {
            Asked.Add(request.Mode);
            while (_answers.Count > 0)
            {
                var answer = _answers.Dequeue();
                if (answer is null) return false;               // Cancel
                var error = await request.Submit(answer);
                if (error is null) return true;
                Errors.Add(error);
            }
            return false;
        }
    }

    /// <summary>The suite's vault set aside: the state of a person who never
    /// saved a credential. Put back afterwards.</summary>
    private sealed class WithoutVault : IDisposable
    {
        private readonly IVaultPrompt? _prompt = VaultGate.Prompt;
        private readonly string _held = AppPaths.VaultFile + ".held-" + Guid.NewGuid().ToString("N");
        public WithoutVault(IVaultPrompt prompt)
        {
            File.Move(AppPaths.VaultFile, _held);
            if (File.Exists(AppPaths.VaultFile + ".bak")) File.Move(AppPaths.VaultFile + ".bak", _held + ".bak");
            VaultGate.Prompt = prompt;
            Assert.Equal(VaultState.NoVault, ServiceLocator.Secrets.Refresh());
        }
        public void Dispose()
        {
            VaultGate.Prompt = _prompt;
            File.Delete(AppPaths.VaultFile);
            File.Delete(AppPaths.VaultFile + ".bak");
            File.Move(_held, AppPaths.VaultFile);
            if (File.Exists(_held + ".bak")) File.Move(_held + ".bak", AppPaths.VaultFile + ".bak");
            ServiceLocator.Secrets.Refresh();
        }
    }

    private static DestinationEditorViewModel NewEncryptedLocal(string folder) => new(new Destination
    {
        Name = "Vault gate fixture " + Guid.NewGuid().ToString("N")[..6], Kind = DestinationKind.LocalFolder, PathOrSubpath = folder, Encrypted = true,
    }, isNew: true) { Kind = DestinationKind.LocalFolder, StoragePasswordInput = "typed-storage-password", PathOrSubpath = folder };

    /// <summary>U463: with the password window cancelled, what else was
    /// changed on the Settings page looked saved and was not.</summary>
    [AvaloniaFact]
    public async Task Cancelling_the_password_for_a_key_still_saves_the_rest_of_the_page()
    {
        var before = ServiceLocator.Config.Current.Notifications.OnSuccess.Toast;
        var prompt = new ScriptedPrompt((string?)null);
        using (new WithoutVault(prompt))
        {
            var vm = new SettingsViewModel { ResendApiKey = "re_synthetic", SuccessToast = !before };
            for (var i = 0; i < 500 && vm.SaveStatus.Length == 0; i++) { await Task.Delay(10); await TestHelpers.SettingsSaves.DoneAsync(); }
            Assert.NotEmpty(prompt.Asked);
            Assert.Equal("", vm.ResendApiKey); // the key was not kept
            Assert.NotEqual("", vm.SaveStatus); // and the page says so
            Assert.Equal(!before, ServiceLocator.Config.Current.Notifications.OnSuccess.Toast);
        }
        ServiceLocator.Config.Update(c => c.Notifications.OnSuccess.Toast = before);
    }

    /// <summary>Answers after something else happened while it was open.</summary>
    private sealed class SlowPrompt(string answer, Func<Task> meanwhile) : IVaultPrompt
    {
        public async Task<bool> AskAsync(VaultPromptRequest request)
        {
            await meanwhile();
            return await request.Submit(answer) is null;
        }
    }

    /// <summary>U463: a key typed in Settings was replaced by the saved one, or
    /// emptied, when the settings were filled in again while the password
    /// window was open: unlocking does that, and so does a backup starting.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_typed_key_survives_the_password_window(bool locked)
    {
        var elsewhere = Directory.CreateTempSubdirectory("vault-other-").FullName;
        var asked = 0;
        using (new WithoutVault(new SlowPrompt("the password", async () =>
        {
            asked++;
            ServiceLocator.Config.Update(c => c.Logging.RetentionDays = c.Logging.RetentionDays);
            await Task.Delay(200); // The window takes the change in; the test runs its thread.
        })))
        try
        {
            if (locked)
            {
                // The folder comes from another computer: no key for it here.
                var other = new SecretsStore(AppPaths.VaultFile, new VaultKeyCache(Path.Combine(elsewhere, "keys"), "user", new Services.ForgottenSavedPasswordTests.PlainEncryption()));
                other.Create("the password");
                other.Set("mail:resendApiKey", "re_OLD");
                other.Set("mail:mailgunApiKey", "mg_OLD");
                ServiceLocator.Config.Update(c => (c.Mail.ResendApiKeyRef, c.Mail.MailgunApiKeyRef) = ("mail:resendApiKey", "mail:mailgunApiKey"));
                Assert.Equal(VaultState.Locked, ServiceLocator.Secrets.Refresh());
            }
            using var vm = new SettingsViewModel();
            Assert.Equal("", vm.MailgunApiKey);
            vm.ResendApiKey = "re_NEW";
            bool Saved() => ServiceLocator.Secrets.Refresh() == VaultState.Unlocked && ServiceLocator.Secrets.TryGet("mail:resendApiKey", out var key) && key == "re_NEW";
            for (var i = 0; i < 300 && !(Saved() && (!locked || vm.MailgunApiKey == "mg_OLD")); i++) { await Task.Delay(10); await TestHelpers.SettingsSaves.DoneAsync(); }
            Assert.Equal(1, asked);
            Assert.True(Saved());
            Assert.Equal("re_NEW", vm.ResendApiKey);
            // The other key, hidden until the password was given, shows and stays.
            Assert.Equal(locked ? "mg_OLD" : "", vm.MailgunApiKey);
            Assert.Equal(locked ? "mail:mailgunApiKey" : null, ServiceLocator.Config.Current.Mail.MailgunApiKeyRef);
        }
        finally
        {
            ServiceLocator.Config.Update(c => (c.Mail.ResendApiKeyRef, c.Mail.MailgunApiKeyRef) = (null, null));
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Cancelling_the_first_password_saves_no_destination_and_no_vault()
    {
        var folder = Directory.CreateTempSubdirectory("vault-gate-").FullName;
        var prompt = new ScriptedPrompt((string?)null);
        using (new WithoutVault(prompt))
        {
            using var vm = NewEncryptedLocal(folder);
            var saved = await vm.SaveAsync();
            Assert.True(saved is not null || prompt.Asked.Count == 0 || vm.SummaryError?.Contains("Nothing was saved") == true, $"{vm.SummaryError} {vm.NameError} {vm.PathError} {vm.KindError}");
            Assert.Null(saved);
            Assert.Equal(new[] { VaultPromptMode.Create }, prompt.Asked);
            Assert.False(File.Exists(AppPaths.VaultFile));
            Assert.Null(vm.Working.StoragePasswordRef);
            Assert.Contains("Nothing was saved", vm.SummaryError);
        }
    }

    [AvaloniaFact]
    public async Task Choosing_an_empty_password_saves_the_destination_without_further_questions()
    {
        var folder = Directory.CreateTempSubdirectory("vault-gate-").FullName;
        var prompt = new ScriptedPrompt("");
        using (new WithoutVault(prompt))
        {
            using var vm = NewEncryptedLocal(folder);
            var saved = await vm.SaveAsync();
            Assert.True(saved is not null || prompt.Asked.Count == 0 || vm.SummaryError?.Contains("Nothing was saved") == true, $"{vm.SummaryError} {vm.NameError} {vm.PathError} {vm.KindError}");
            Assert.NotNull(saved);
            Assert.True(File.Exists(AppPaths.VaultFile));
            Assert.True(ServiceLocator.Secrets.NoPassword);
            Assert.Equal("typed-storage-password", ServiceLocator.Secrets.Get(saved!.StoragePasswordRef!));
            // A second credential needs no question: the vault is open now.
            using var again = NewEncryptedLocal(folder);
            Assert.NotNull(await again.SaveAsync());
            Assert.Single(prompt.Asked);
        }
    }

    [AvaloniaFact]
    public async Task A_destination_without_credentials_never_asks()
    {
        var folder = Directory.CreateTempSubdirectory("vault-gate-").FullName;
        var prompt = new ScriptedPrompt((string?)null);
        using (new WithoutVault(prompt))
        {
            using var vm = new DestinationEditorViewModel(new Destination
            { Name = "Plain", Kind = DestinationKind.LocalFolder, PathOrSubpath = folder, Encrypted = false }, isNew: true)
            { Kind = DestinationKind.LocalFolder, PathOrSubpath = folder, Encrypted = false };
            var plain = await vm.SaveAsync();
            Assert.True(plain is not null, $"{vm.SummaryError} {vm.NameError} {vm.PathError} {vm.KindError}");
            Assert.Empty(prompt.Asked);
            Assert.False(File.Exists(AppPaths.VaultFile));
        }
    }

    [AvaloniaFact]
    public async Task Cancelling_before_cloud_sign_in_never_opens_the_browser()
    {
        var prompt = new ScriptedPrompt((string?)null);
        using (new WithoutVault(prompt))
        {
            using var vm = new DestinationEditorViewModel(new Destination { Name = "Dropbox", Kind = DestinationKind.DropboxAppScoped }, true);
            await vm.OpenOAuthHelperCommand.ExecuteAsync(null);
            Assert.Equal(new[] { VaultPromptMode.Create }, prompt.Asked);
            Assert.Contains("wasn't started", vm.AuthStatus);
            Assert.False(vm.AuthBusy);
            Assert.False(File.Exists(AppPaths.VaultFile));
        }
    }

    [AvaloniaFact]
    public async Task Cancelling_before_a_storage_password_change_opens_nothing()
    {
        var prompt = new ScriptedPrompt((string?)null);
        using (new WithoutVault(prompt))
        {
            using var vm = new DestinationEditorViewModel(new Destination { Name = "Encrypted", Kind = DestinationKind.LocalFolder, Encrypted = true }, false);
            Assert.False(await vm.EnsureVaultForPasswordChangeAsync());
            Assert.False(File.Exists(AppPaths.VaultFile));
        }
    }

    [AvaloniaFact]
    public async Task A_test_email_keeps_typed_keys_in_memory()
    {
        var before = File.ReadAllBytes(AppPaths.VaultFile);
        var keys = new Dictionary<string, string> { ["mail:resendApiKey-test"] = "re_test_key" };
        var settings = new MailSettings { Provider = Backspace.Models.MailProvider.Resend, FromAddress = "a@example.invalid", ResendApiKeyRef = "mail:resendApiKey-test" };
        // No network here: the send fails, but nothing is written to the vault.
        _ = await ServiceLocator.Mail.SendTestAsync(settings, new[] { "b@example.invalid" },
            new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(1)).Token, keys).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : (false, ""));
        Assert.Equal(before, File.ReadAllBytes(AppPaths.VaultFile));
        Assert.False(ServiceLocator.Secrets.TryGet("mail:resendApiKey-test", out _));
    }
}
