using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Localization;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// U438: the destination editor took every repository in the chosen folder for
/// an encrypted one, because restic scrambles its config file with or without a
/// password. A destination without a password could then no longer be edited
/// once it had backups, and Backspace asked for a password that doesn't exist.
/// </summary>
public sealed class ExistingRepositoryEditorTests : IDisposable
{
    private readonly TimeSpan _open = ResticRepoLayout.OpenLimit, _limit = DestinationEditorViewModel.ExistingStorageLimit;
    private readonly TempWorkspace _workspace = new("existing-repository");

    public ExistingRepositoryEditorTests() => ResticRepoLayout.OpenLimit = DestinationEditorViewModel.ExistingStorageLimit = TimeSpan.FromMinutes(5); // a busy computer

    public void Dispose()
    {
        (ResticRepoLayout.OpenLimit, DestinationEditorViewModel.ExistingStorageLimit) = (_open, _limit);
        _workspace.Dispose();
    }

    private static string Unique(string name) => name + " " + Guid.NewGuid().ToString("N")[..6];

    private async Task<string> RepositoryAsync(string? password)
    {
        var folder = _workspace.Sub(password is null ? "open" : "protected");
        var secrets = new SecretsStore();
        var destination = new Destination { Name = "made", Kind = DestinationKind.LocalFolder, PathOrSubpath = folder,
            Encrypted = password is not null, StoragePasswordRef = password is null ? null : secrets.PutNew("existing", password) };
        var made = await ResticRunner.RunAsync(new ResticCommand(AppPaths.ResticBinary, new ResticEngine(secrets).BuildResticRepository(destination, null), ["init"]),
            null, null, TestContext.Current.CancellationToken);
        Assert.True(made.Succeeded, made.ErrorText);
        return folder;
    }

    [AvaloniaFact]
    public async Task A_destination_without_a_password_is_edited_after_its_first_backup()
    {
        var folder = await RepositoryAsync(null);
        var saved = new Destination { Name = Unique("Disk"), Kind = DestinationKind.LocalFolder, PathOrSubpath = folder };

        using var rename = new DestinationEditorViewModel(saved, isNew: false) { Name = Unique("Disk renamed") };
        Assert.True(await rename.SaveAsync() is not null, rename.SummaryError);

        // Turned on for a repository made without one: it can't be.
        using var protect = new DestinationEditorViewModel(saved, isNew: false) { Encrypted = true, StoragePasswordInput = "a new password" };
        Assert.Null(await protect.SaveAsync());
        Assert.Equal(Tr.Get("Code_DestinationEditor_ThisFolderAlreadyContainsAn2"), protect.SummaryError);
    }

    [AvaloniaFact]
    public async Task A_folder_with_an_unprotected_repository_is_added_as_it_is()
    {
        var folder = await RepositoryAsync(null);
        using var add = new DestinationEditorViewModel(new Destination(), isNew: true) { Name = Unique("Added"), Kind = DestinationKind.LocalFolder, PathOrSubpath = folder };
        Assert.True(await add.SaveAsync() is not null, add.SummaryError);
    }

    [AvaloniaFact]
    public async Task A_folder_with_a_protected_repository_asks_for_its_password()
    {
        var folder = await RepositoryAsync("the repository's own");
        using var add = new DestinationEditorViewModel(new Destination(), isNew: true) { Name = Unique("Added"), Kind = DestinationKind.LocalFolder, PathOrSubpath = folder };
        Assert.Null(await add.SaveAsync());
        Assert.Equal(Tr.Get("Code_DestinationEditor_ThisFolderAlreadyContainsAn"), add.SummaryError);
        Assert.Equal(Tr.Get("Code_DestinationEditor_ThisFolderAlreadyContainsA"), add.PathError);

        // Another folder clears it: what the first one held is forgotten.
        add.PathOrSubpath = _workspace.Sub("empty");
        Assert.True(await add.SaveAsync() is not null, add.SummaryError);
    }

    [AvaloniaFact]
    public async Task An_ordinary_file_named_config_is_not_a_repository()
    {
        var folder = _workspace.Sub("ordinary");
        File.WriteAllText(Path.Combine(folder, "config"), "[settings of some program]");
        using var add = new DestinationEditorViewModel(new Destination(), isNew: true) { Name = Unique("Added"), Kind = DestinationKind.LocalFolder, PathOrSubpath = folder };
        Assert.True(await add.SaveAsync() is not null, add.SummaryError);
    }
}
