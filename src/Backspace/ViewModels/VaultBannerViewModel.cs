using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// The saved-passwords banner on the Backups page (U153). Shown, instead of a
/// dialog at start, while the vault is locked on this computer or can't be
/// opened. Its button asks for the password.
/// </summary>
public sealed partial class VaultBannerViewModel : ViewModelBase, IDisposable
{
    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private string _headline = "";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _actionLabel = "";
    [ObservableProperty] private string _tone = "warn";
    private readonly SecretsStore _secrets;

    public VaultBannerViewModel() : this(ServiceLocator.Secrets) { }

    internal VaultBannerViewModel(SecretsStore secrets)
    {
        _secrets = secrets;
        SecretsStore.StateChanged += OnStateChanged;
        _ = RefreshAsync();
    }

    private void OnStateChanged(string path)
    {
        // Only the vault this banner shows.
        if (string.Equals(path, _secrets.FilePath, StringComparison.OrdinalIgnoreCase)) _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        VaultState state;
        try
        {
            state = await Task.Run(_secrets.Refresh).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.For<VaultBannerViewModel>().Warning(ex, "The saved passwords' state could not be read for the banner");
            return;
        }
        var message = _secrets.LoadErrorMessage;
        await Dispatcher.UIThread.InvokeAsync(() => Apply(state, message));
    }

    internal void Apply(VaultState state, string? loadError)
    {
        switch (state)
        {
            case VaultState.Locked:
                Show("warn", Tr.Get("Code_VaultBanner_YourSavedPasswordsAreLocked"),
                    Tr.Get("Code_VaultBanner_BackupsThatNeedAStorage"),
                    Tr.Get("Code_VaultBanner_EnterPassword"));
                break;
            case VaultState.Unreadable:
                Show("fail", Tr.Get("Code_VaultBanner_BackspaceCantOpenYourSaved"),
                    FirstParagraph(loadError) ?? Tr.Get("Code_VaultBanner_TheFileHoldingThemIs"),
                    Tr.Get("Code_VaultBanner_SeeWhatToDo"));
                break;
            default:
                IsVisible = false;
                break;
        }
    }

    private static string? FirstParagraph(string? text)
        => string.IsNullOrWhiteSpace(text) ? null : text.Split("\n\n")[0];

    private void Show(string tone, string headline, string detail, string action)
    {
        Tone = tone; Headline = headline; Detail = detail; ActionLabel = action;
        IsVisible = true;
    }

    [RelayCommand]
    private async Task ActAsync()
    {
        await VaultGate.EnsureReadableAsync("", _secrets);
        await RefreshAsync();
    }

    public void Dispose() => SecretsStore.StateChanged -= OnStateChanged;
}
