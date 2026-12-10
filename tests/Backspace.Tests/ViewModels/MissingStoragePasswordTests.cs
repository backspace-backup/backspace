using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// U355 (owner, 10 December 2026): settings brought back without their saved
/// passwords keep each destination's reference to its storage password, but
/// not the password. The destination window must then take the backups' own
/// password (typed, never generated: a new one wouldn't open them), instead
/// of showing it locked as if it were there.
/// </summary>
public sealed class MissingStoragePasswordTests
{
    [AvaloniaFact]
    public async Task An_existing_encrypted_destination_without_its_password_here_takes_the_typed_one()
    {
        var folder = Directory.CreateTempSubdirectory("missing-storage-pw-").FullName;
        var reference = "dest:missing-" + Guid.NewGuid().ToString("N")[..8] + ":storagepw";
        var destination = new Destination
        {
            Name = "Recovered " + Guid.NewGuid().ToString("N")[..6], Kind = DestinationKind.LocalFolder, PathOrSubpath = folder,
            Encrypted = true, StoragePasswordRef = reference,
        };
        try
        {
            using var vm = new DestinationEditorViewModel(destination, isNew: false);
            Assert.True(vm.StoragePasswordMissing);
            Assert.False(vm.StoragePasswordIsLocked);
            Assert.Equal("The password of its backups", vm.StoragePasswordWatermark);
            Assert.Equal("enter the password of its backups", DestinationReadiness.Steps(destination, ServiceLocator.Secrets));

            vm.StoragePasswordInput = "the backups' own password";
            var saved = await vm.SaveAsync();
            Assert.True(saved is not null, $"{vm.SummaryError} {vm.PathError}");
            Assert.Equal(reference, saved!.StoragePasswordRef);
            Assert.Equal("the backups' own password", ServiceLocator.Secrets.Get(reference));

            // Now it's there: locked, and a different one is refused.
            using var again = new DestinationEditorViewModel(saved, isNew: false);
            Assert.False(again.StoragePasswordMissing);
            Assert.True(again.StoragePasswordIsLocked);
            Assert.Null(DestinationReadiness.Steps(saved, ServiceLocator.Secrets));
        }
        finally
        {
            ServiceLocator.Secrets.Remove(reference);
            Directory.Delete(folder, recursive: true);
        }
    }
}
