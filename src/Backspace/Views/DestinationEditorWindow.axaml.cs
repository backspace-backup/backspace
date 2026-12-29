using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Backspace.Models;
using Backspace.ViewModels;
using Backspace.Localization;

namespace Backspace.Views;

public partial class DestinationEditorWindow : Window
{
    private readonly DestinationEditorViewModel _vm;

    public DestinationEditorWindow() : this(new Destination(), true, simplifiedMode: false) { }

    public DestinationEditorWindow(Destination working, bool isNew)
        : this(working, isNew, simplifiedMode: false) { }

    /// <summary>
    /// Constructor with the simplified-mode flag. Easy-mode call sites
    /// (the onboarding wizard) pass <c>simplifiedMode: true</c>, which
    /// hides advanced fields like the Cloud subfolder (it always
    /// auto-fills cleanly, so first-time users don't need to make a
    /// decision about it). Advanced-mode call sites pass false (the
    /// default via the two-arg overload).
    /// </summary>
    public DestinationEditorWindow(Destination working, bool isNew, bool simplifiedMode)
    {
        _vm = new DestinationEditorViewModel(working, isNew, simplifiedMode);
        DataContext = _vm;
        InitializeComponent();
        WindowPlacement.Attach(this);

        // Escape cancels (matches OS dialog convention). Enter is not
        // bound globally because the auth-token input would otherwise
        // submit the form before the user finishes typing the password
        // / token if it sneaks past the focused element.
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close(null);
                e.Handled = true;
            }
        };

        // Dispose the VM on close — cancels any in-flight OAuth
        // token probe so the rclone subprocess spawned by a
        // paste-into-token-field doesn't keep running after the user
        // closes the dialog.
        Closed += (_, _) =>
        {
            try { _vm.Dispose(); } catch { /* swallow shutdown errors */ }
        };
        // Closing with unsaved changes asks first (U206).
        Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _opened ??= _vm.InputFingerprint(),
            Avalonia.Threading.DispatcherPriority.ApplicationIdle);
        UnsavedChangesWindow.Guard(this, isNew ? Tr.Get("Code_DestinationEditor_ThisNewDestination") : Tr.Get("Code_DestinationEditor_ThisDestination"),
            () => _opened is not null && _vm.InputFingerprint() != _opened, () => OnSave(this, new RoutedEventArgs()));
    }

    private string? _opened;

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    /// <summary>Generate (U250): a strong password, saved and typed back,
    /// fills the storage password.</summary>
    private async void OnGenerateStoragePassword(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (await GeneratedPasswordWindow.AskAsync(this) is { } generated) _vm.StoragePasswordInput = generated;
        }
        catch (Exception ex) { Backspace.Services.AppLogger.For<DestinationEditorWindow>().Error(ex, "Generate threw"); }
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        // async void exception trap.
        try
        {
            // A blank storage password is generated here, shown and typed
            // back before anything is saved (U250): closing that window
            // saves nothing.
            if (_vm.StoragePasswordMissing && string.IsNullOrEmpty(_vm.StoragePasswordInput))
            {
                // Its backups already exist: only their own password opens them (U355).
                _vm.SummaryError = Tr.Get("Code_DestinationEditor_TypeThePasswordOfThe");
                return;
            }
            if (_vm.Encrypted && _vm.CanGenerateStoragePassword && string.IsNullOrEmpty(_vm.StoragePasswordInput))
            {
                if (await GeneratedPasswordWindow.AskAsync(this) is not { } generated) return;
                _vm.StoragePasswordInput = generated;
            }
            var result = await _vm.SaveAsync();
            if (result is null) return;

            // Not expected any more (the password is chosen above); kept so
            // a password the editor made itself is still shown.
            if (!string.IsNullOrEmpty(_vm.GeneratedStoragePassword))
                await new GeneratedPasswordWindow(_vm.GeneratedStoragePassword!).ShowDialog<bool>(this);
            UnsavedChangesWindow.MarkSaved(this);
            Close(result);
        }
        catch (Exception ex)
        {
            Backspace.Services.AppLogger.For<DestinationEditorWindow>().Error(ex, "OnSave threw");
            _vm.SummaryError = Tr.Format("Code_DestinationEditor_SaveFailed", Tr.Shown(ex.Message));
        }
    }

    /// <summary>
    /// "Change password…" button next to the locked storage-password
    /// field. Opens <see cref="ChangeStoragePasswordWindow"/> as a
    /// child of THIS window (so the modality stack stays clean — the
    /// editor itself is already a modal child of MainWindow). Pre-flight
    /// checks live on the VM (<see cref="DestinationEditorViewModel.CheckCanChangeStoragePassword"/>);
    /// the new password is persisted via
    /// <see cref="DestinationEditorViewModel.ApplyChangedStoragePassword"/>.
    /// </summary>
    private async void OnChangeStoragePassword(object? sender, RoutedEventArgs e)
    {
        try
        {
            // Restic must never change a repository's key that the vault
            // can't then record: the vault is open before the dialog (U153).
            if (!await _vm.EnsureVaultForPasswordChangeAsync()) return;
            var blockingReason = _vm.CheckCanChangeStoragePassword();
            if (blockingReason is not null)
            {
                await DestructiveConfirmWindow.ShowInfoAsync(this,
                    title: Tr.Get("Code_DestinationEditor_CantChangePasswordRightNow"),
                    subtitle: blockingReason);
                return;
            }

            var oldPwd = _vm.GetCurrentStoragePassword();
            var dlg = new ChangeStoragePasswordWindow(_vm.Working, storageName: "default", oldPassword: oldPwd);
            var ok = await dlg.ShowDialog<bool>(this);
            if (ok && !string.IsNullOrEmpty(dlg.NewPassword))
            {
                _vm.ApplyChangedStoragePassword(dlg.NewPassword);
            }
        }
        catch (Exception ex)
        {
            Backspace.Services.AppLogger.For<DestinationEditorWindow>().Error(ex, "OnChangeStoragePassword threw");
        }
    }

    /// <summary>
    /// Inline "Paste" button next to the OAuth token field. Reads the
    /// clipboard text and writes it to OAuthTokenInput, which triggers
    /// the auto-validate path. Saves the user a right-click → Paste
    /// dance during onboarding when the token they just copied from
    /// the helper page is the obvious next thing to put here.
    /// </summary>
    private async void OnPasteOAuthToken(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            var text = await clipboard.TryGetTextAsync();
            if (string.IsNullOrWhiteSpace(text)) return;
            // Trim — users routinely copy a trailing newline from the
            // helper page; leaving it in tanks the validate call.
            _vm.OAuthTokenInput = text.Trim();
            // Drop focus into the box so the user sees the value land.
            OAuthTokenBox.Focus();
        }
        catch { /* clipboard unavailable / denied — silent no-op */ }
    }
}
