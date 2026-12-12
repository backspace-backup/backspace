using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.Views;

/// <summary>
/// The saved-passwords window (U153): choose a password when the first
/// credential is saved, enter it once on a new computer, change it, or start
/// over when the vault can't be opened. The action runs inside the window, so a wrong
/// password is explained without closing it. Closing without finishing
/// saves nothing.
/// </summary>
public partial class VaultPasswordWindow : Window
{
    private readonly VaultPromptRequest _request;
    /// <summary>What the window does now: an Unlock becomes a start-over
    /// after "I don't remember it".</summary>
    private VaultPromptMode _mode;
    private Func<string, Task<string?>> _submit;
    private string? _detail;
    private bool _busy;
    public bool Completed { get; private set; }

    /// <summary>Designer only.</summary>
    public VaultPasswordWindow() : this(new VaultPromptRequest(VaultPromptMode.Create, "", _ => Task.FromResult<string?>(null))) { }

    public VaultPasswordWindow(VaultPromptRequest request)
    {
        _request = request;
        _mode = request.Mode;
        _submit = request.Submit;
        _detail = request.Detail;
        InitializeComponent();
        Apply(request.Mode);
        ForgotButton.IsVisible = request.Mode == VaultPromptMode.Unlock && request.StartOver is not null;
        ReasonBlock.Text = request.Reason;
        ReasonBlock.IsVisible = !string.IsNullOrWhiteSpace(request.Reason);
        PasswordBox.TextChanged += (_, _) => UpdateEmptyNotice();
        ConfirmBox.TextChanged += (_, _) => UpdateEmptyNotice();
        UpdateEmptyNotice();
        Opened += (_, _) => PasswordBox.Focus();
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_busy) { Close(false); e.Handled = true; }
            else if (e.Key == Key.Enter && !_busy) { OnConfirm(this, new RoutedEventArgs()); e.Handled = true; }
        };
    }

    internal static string NoPasswordWarning =>
        Tr.Get("Code_VaultPassword_WithoutAPasswordYourSaved");

    private bool AllowsEmpty => _mode is VaultPromptMode.Create or VaultPromptMode.Change
        or VaultPromptMode.StartOver;
    private bool Confirms => AllowsEmpty;

    private void Apply(VaultPromptMode mode)
    {
        var travels = Tr.Get("Code_VaultPassword_TheyTravelWithTheBackspace");
        (string title, string intro, string action, string cancel) = mode switch
        {
            VaultPromptMode.Create => (Tr.Get("Code_VaultPassword_ChooseAPasswordForYour"),
                Tr.Format("Code_VaultPassword_BackspaceKeepsYourStoragePasswords", travels),
                Tr.Get("Code_VaultPassword_SavePassword"), Tr.Get("Code_VaultPassword_Cancel")),
            VaultPromptMode.Unlock => (Tr.Get("Code_VaultPassword_EnterYourSavedPasswordsPassword"),
                Tr.Get("Code_VaultPassword_ThisComputerDoesntHaveThe"),
                Tr.Get("Code_VaultPassword_Unlock"), Tr.Get("Code_VaultPassword_NotNow")),
            VaultPromptMode.Change => (Tr.Get("Code_VaultPassword_ChangeThePasswordForYour"),
                Tr.Get("Code_VaultPassword_YourSavedPasswordsStayAs"),
                Tr.Get("Code_VaultPassword_ChangePassword"), Tr.Get("Code_VaultPassword_Cancel")),
            _ when _detail?.StartsWith(VaultGate.ForgottenDetail, StringComparison.Ordinal) == true =>
                (Tr.Get("Code_VaultPassword_StartOverWithoutThePassword"), Tr.Format("Code_VaultPassword_ChooseAPasswordForThe", _detail),
                Tr.Get("Code_VaultPassword_StartOver"), Tr.Get("Code_VaultPassword_Cancel")),
            _ => (Tr.Get("Code_VaultPassword_YourSavedPasswordsCantBe"),
                Tr.Format("Code_VaultPassword_YouCanStartOverBackspace", (_detail ?? Tr.Get("Code_VaultPassword_TheFileHoldingThemIs"))),
                Tr.Get("Code_VaultPassword_StartOver"), Tr.Get("Code_VaultPassword_Cancel")),
        };
        TitleBlock.Text = title;
        IntroBlock.Text = intro;
        ConfirmButton.Content = action;
        CancelButton.Content = cancel;
        PasswordLabel.Text = mode is VaultPromptMode.Change or VaultPromptMode.StartOver ? Tr.Get("Code_VaultPassword_NEWPASSWORD") : Tr.Get("Code_VaultPassword_PASSWORD");
        ConfirmPanel.IsVisible = Confirms;
        GenerateButton.IsVisible = Confirms;
        NoPasswordText.Text = NoPasswordWarning;
    }

    private void UpdateEmptyNotice()
    {
        var empty = string.IsNullOrEmpty(PasswordBox.Text) && string.IsNullOrEmpty(ConfirmBox.Text);
        NoPasswordNotice.IsVisible = AllowsEmpty && empty;
        if (AllowsEmpty && _mode != VaultPromptMode.StartOver)
            ConfirmButton.Content = empty ? Tr.Get("Code_VaultPassword_ContinueWithoutAPassword") : _mode switch
            {
                VaultPromptMode.Create => Tr.Get("Code_VaultPassword_SavePassword"),
                _ => Tr.Get("Code_VaultPassword_ChangePassword"),
            };
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        Close(false);
    }

    /// <summary>Generate (U250): a strong password, saved and typed back,
    /// fills both boxes.</summary>
    private async void OnGenerate(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            if (await GeneratedPasswordWindow.AskAsync(this,
                    Tr.Get("Code_VaultPassword_IfYouLoseThisPassword")) is not { } generated) return;
            PasswordBox.Text = ConfirmBox.Text = generated;
        }
        catch (Exception ex) { AppLogger.For<VaultPasswordWindow>().Error(ex, "Generate threw"); }
    }

    private async void OnConfirm(object? sender, RoutedEventArgs e)
    {
        if (_busy || !ConfirmButton.IsEnabled) return;
        ErrorBanner.IsVisible = false;
        var password = PasswordBox.Text ?? "";
        if (Confirms && password != (ConfirmBox.Text ?? ""))
        {
            ShowError(Tr.Get("Code_VaultPassword_TheTwoPasswordsDontMatch"));
            ConfirmBox.Focus();
            return;
        }
        SetBusy(true);
        string? error;
        try { error = await _submit(password); }
        catch (Exception ex)
        {
            AppLogger.For<VaultPasswordWindow>().Warning(ex, "The saved-passwords action failed");
            error = ex.Message;
        }
        SetBusy(false);
        if (error is null)
        {
            Completed = true;
            Close(true);
            return;
        }
        ShowError(error);
        PasswordBox.Text = "";
        ConfirmBox.Text = "";
        PasswordBox.Focus();
    }

    /// <summary>"I don't remember it": the same window starts over instead,
    /// after saying what that means.</summary>
    private void OnForgot(object? sender, RoutedEventArgs e)
    {
        if (_busy || _request.StartOver is null) return;
        _mode = VaultPromptMode.StartOver;
        _submit = _request.StartOver;
        _detail = _request.StartOverDetail ?? VaultGate.ForgottenDetail;
        ForgotButton.IsVisible = false;
        ReasonBlock.IsVisible = false;
        ErrorBanner.IsVisible = false;
        PasswordBox.Text = ConfirmBox.Text = "";
        Apply(_mode);
        UpdateEmptyNotice();
        PasswordBox.Focus();
    }

    internal void ForgotForTests() => OnForgot(this, new RoutedEventArgs());

    private void SetBusy(bool busy)
    {
        _busy = busy;
        StatusRow.IsVisible = busy;
        StatusInfo.Text = Tr.Get("Code_VaultPassword_Working");
        ConfirmButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;
        ConfirmBox.IsEnabled = !busy;
    }

    internal void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.IsVisible = true;
    }

    // ---- test and scenario hooks ----
    internal void EnterPassword(string password, string? confirm = null)
    {
        PasswordBox.Text = password;
        ConfirmBox.Text = confirm ?? password;
    }
    internal Task ConfirmAsync()
    {
        OnConfirm(this, new RoutedEventArgs());
        return WaitIdleAsync();
    }
    internal async Task WaitIdleAsync()
    {
        while (_busy) await Task.Delay(25);
    }
    internal string? Error => ErrorBanner.IsVisible ? ErrorText.Text : null;
}

/// <summary>Shows <see cref="VaultPasswordWindow"/> over the window in front.</summary>
public sealed class VaultPasswordPrompt : IVaultPrompt
{
    public Task<bool> AskAsync(VaultPromptRequest request)
        => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var window = new VaultPasswordWindow(request);
            var owner = Owner();
            if (owner is null)
            {
                var closed = new TaskCompletionSource();
                window.Closed += (_, _) => closed.TrySetResult();
                window.Show();
                await closed.Task;
                return window.Completed;
            }
            await window.ShowDialog<bool?>(owner);
            return window.Completed;
        });

    private static Window? Owner()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return null;
        return desktop.Windows.LastOrDefault(w => w.IsActive && w.IsVisible)
            ?? desktop.Windows.LastOrDefault(w => w.IsVisible);
    }
}
