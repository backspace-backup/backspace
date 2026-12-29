using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U355 (owner, 10 December 2026): "User should never be surprised to be
/// asked a password he has not written down, especially not at the worst
/// moment." A Backspace folder copied to a new or reinstalled computer finds
/// its saved passwords locked there. The unlock window offers "I don't
/// remember it": new, empty saved passwords, the old file kept beside them,
/// and a plain list of what is asked again.
/// </summary>
public sealed class ForgottenSavedPasswordTests
{
    internal sealed class PlainEncryption : ISecretsEncryption
    {
        public string DisplayName => "isolated-test";
        public byte[] Protect(byte[] cleartext, byte[] entropy) => cleartext;
        public byte[] Unprotect(byte[] ciphertext, byte[] entropy) => ciphertext;
    }

    /// <summary>Clicks "I don't remember it", then chooses a new password.</summary>
    private sealed class ForgetsIt(string newPassword) : IVaultPrompt
    {
        public VaultPromptRequest? Request { get; private set; }
        public async Task<bool> AskAsync(VaultPromptRequest request)
        {
            Request = request;
            if (request.StartOver is null) return false;
            return await request.StartOver(newPassword) is null;
        }
    }

    [Fact]
    public async Task A_locked_vault_can_start_over_from_the_unlock_window_and_keeps_the_old_file()
    {
        var folder = Directory.CreateTempSubdirectory("backspace-forgot-").FullName;
        var previous = VaultGate.Prompt;
        try
        {
            var path = Path.Combine(folder, VaultFile.FileName);
            var oldComputer = new SecretsStore(path, new VaultKeyCache(Path.Combine(folder, "keys-old"), "user", new PlainEncryption()));
            oldComputer.Create("a password nobody wrote down");
            oldComputer.Set("dest:1:storagepw", "s3cret");

            // The same folder on a reinstalled system: no key for it here.
            var here = new SecretsStore(path, new VaultKeyCache(Path.Combine(folder, "keys-new"), "user", new PlainEncryption()));
            Assert.Equal(VaultState.Locked, here.Refresh());
            var prompt = new ForgetsIt("a new one");
            VaultGate.Prompt = prompt;
            Assert.True(await VaultGate.EnsureReadableAsync("Restoring needs a saved password.", here));

            Assert.Equal(VaultPromptMode.Unlock, prompt.Request!.Mode);
            Assert.NotNull(prompt.Request.StartOverDetail);
            Assert.StartsWith(VaultGate.ForgottenDetail, prompt.Request.StartOverDetail);
            Assert.Equal(VaultState.Unlocked, here.Refresh());
            Assert.False(here.TryGet("dest:1:storagepw", out _)); // Empty: asked again when needed.
            // The old file is kept, in case the password turns up.
            Assert.Single(Directory.GetFiles(folder, VaultFile.FileName + ".forgotten-*"));
        }
        finally
        {
            VaultGate.Prompt = previous;
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Starting_over_says_what_is_asked_again()
    {
        var config = new AppConfig();
        config.Destinations.Add(new Destination { Name = "Google Drive", Kind = DestinationKind.GoogleDrive, OAuthTokenRef = "t", StoragePasswordRef = "p" });
        config.Destinations.Add(new Destination { Name = "My Passport", Kind = DestinationKind.ExternalDrive, StoragePasswordRef = "q" });
        config.Destinations.Add(new Destination { Name = "USB stick", Kind = DestinationKind.ExternalDrive });
        var text = VaultGate.ForgottenDetailFor(config);
        Assert.Contains("Google Drive: sign in again, its backups' password", text);
        Assert.Contains("My Passport: its backups' password", text);
        Assert.DoesNotContain("USB stick", text); // Nothing to ask for it.
        Assert.Contains("keeps the old file", text);
        Assert.Equal(VaultGate.ForgottenDetailFor(new AppConfig()).Split('\n').Length, 1);
    }
}
