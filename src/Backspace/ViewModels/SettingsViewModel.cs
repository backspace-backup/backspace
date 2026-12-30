using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Models;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase, IDisposable
{
    private static Serilog.ILogger _log => AppLogger.For<SettingsViewModel>();
    public WindowsUpdateViewModel Updates { get; }
    public BackgroundBackupViewModel BackgroundBackups { get; }
    public string TrayBehaviorExplanation =>
        Tr.Get("Code_SettingsViewModel_ClosingToTheTrayKeeps");
    public string QuitBehaviorTitle => Tr.Get("Code_SettingsViewModel_QuitStopsAutomaticBackupsUntil");
    public string QuitBehaviorExplanation => DesktopSchedule.ServiceOwnsSchedules
        ? Tr.Get("Code_SettingsViewModel_TheBackgroundServiceResumesThem")
        : StartAtSignIn && !StoreEdition.IsPackaged
            ? Tr.Get("Code_SettingsViewModel_BackspaceStartsAgainWhenYou")
            : Tr.Get("Code_SettingsViewModel_NothingRunsUntilYouOpen");

    // System first so the default sits at the top of the dropdown.
    public AppTheme[] AvailableThemes { get; } = new[] { AppTheme.System, AppTheme.Light, AppTheme.Dark };
    /// <summary>The computer's language first, then each language in its own name (P011).</summary>
    public LanguageChoice[] AvailableLanguages { get; } =
        new[] { new LanguageChoice("", Localization.Tr.Get("Code_SettingsView_LanguageSystem")) }
            .Concat(Localization.Tr.Languages.Select(l => new LanguageChoice(l.Code, l.Name))).ToArray();
    public AccentColor[] AvailableAccents { get; } =
        new[] { AccentColor.Ocean, AccentColor.Emerald, AccentColor.Plum, AccentColor.Graphite, AccentColor.Terracotta };
    public MailProvider[] AvailableMailProviders { get; } =
        new[] { MailProvider.Disabled, MailProvider.Resend, MailProvider.Mailgun };

    public MailgunRegion[] AvailableMailgunRegions { get; } =
        new[] { MailgunRegion.US, MailgunRegion.EU };

    // Auto-save bridge for every "regular" field. UI edits save
    // immediately; the shared dispatcher helper coalesces worker calls.
    // Theme, Accent, LogRetentionDays and LogsVerbose do their own ConfigStore.Update
    // inside their OnChanged partials (live-theme swaps need
    // immediate effect); the rest are covered here.
    partial void OnHealthchecksEnabledChanged(bool value)     => ScheduleAutoSave();

    private async Task EnsureHealthchecksAsync()
    {
        try
        {
            var service = ServiceLocator.Healthcheck;
            var made = await service.EnsureChecksAsync(System.Threading.CancellationToken.None);
            // Green when the key works, red when it doesn't (U208): with every
            // backup already monitored, the key is checked by asking for the
            // project's checks.
            var problem = service.LastProblem ?? (made > 0 ? null : await service.VerifyKeyAsync(System.Threading.CancellationToken.None));
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                HealthchecksStatusOk = problem is null;
                HealthchecksStatus = problem is not null ? Tr.Format("Code_SettingsViewModel_ChecksCouldNotBeCreated", problem)
                    : made > 0 ? Tr.Plural("Code_SettingsViewModel_TheKeyWorksCreatedA", made)
                    : Tr.Get("Code_SettingsViewModel_TheKeyWorksEveryBackup");
            });
        }
        catch (Exception ex) { AppLogger.For<SettingsViewModel>().Warning(ex, "Could not create the Healthchecks.io checks"); }
    }

    /// <summary>What happened when Backspace last created the backups'
    /// Healthchecks.io checks (U187): a problem stays shown until it is fixed.</summary>
    [ObservableProperty] private string _healthchecksStatus = ServiceLocator.Healthcheck?.LastProblem is { } startupProblem
        ? Tr.Format("Code_SettingsViewModel_ChecksCouldNotBeCreated", startupProblem) : "";
    /// <summary>The status above is good news (green) or a problem (red), U208.</summary>
    [ObservableProperty] private bool _healthchecksStatusOk;
    partial void OnHealthchecksApiKeyChanged(string value)    => ScheduleAutoSave();
    partial void OnHealthchecksBaseUrlChanged(string value)   => ScheduleAutoSave();
    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        if (_suspendAutoSave) return;
        // Closing immediately after the click must see the new preference.
        // Keep other in-progress settings edits pending through the Changed event.
        ScheduleAutoSave();
        Persist(c =>
        {
            c.Preferences.MinimizeToTrayOnClose = value;
            if (value) c.Preferences.ShowTrayIcon = true;
        });
    }
    /// <summary>"Restore an older version" in the file manager's right-click
    /// menu, on every system (U336).</summary>
    [ObservableProperty] private bool _rightClickRestore = ShellIntegrationService.IsInstalled();
    [ObservableProperty] private string _rightClickRestoreDetail = "";
    /// <summary>The Microsoft Store edition (U354) has no sign-in start,
    /// right-click restore or administrator access yet, and says so here.</summary>
    public bool IsStoreEdition => StoreEdition.IsPackaged;
    public bool NotStoreEdition => !StoreEdition.IsPackaged;
    public static string StoreEditionLimits =>
        Tr.Get("Code_SettingsViewModel_InTheMicrosoftStoreEdition");
    public string RightClickRestoreLabel => Tr.Format("Code_SettingsViewModel_RestoreAnOlderVersionFrom", ShellIntegrationService.MenuName);
    partial void OnRightClickRestoreChanged(bool value)
    {
        if (_suspendAutoSave) return;
        var ok = value ? ShellIntegrationService.Install() : ShellIntegrationService.Uninstall();
        RightClickRestoreDetail = ok ? "" : value
            ? Tr.Get("Code_SettingsViewModel_BackspaceCouldNotAddThe")
            : Tr.Get("Code_SettingsViewModel_BackspaceCouldNotRemoveThe");
    }

    partial void OnStartAtSignInChanged(bool value)
    {
        OnPropertyChanged(nameof(QuitBehaviorExplanation));
        if (_suspendAutoSave) return;
        Persist(c => c.Preferences.StartAtSignIn = value);
        try
        {
            if (Environment.ProcessPath is { Length: > 0 } executable)
                SignInStart.Apply(ServiceLocator.SignInStart, value, executable, takeOver: true);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not change the start-at-sign-in entry");
            StartAtSignInDetail = Tr.Format("Code_SettingsViewModel_BackspaceCouldNotChangeThis", Tr.Shown(ex.Message));
            return;
        }
        RefreshStartAtSignInDetail();
    }

    /// <summary>With administrator access on, the service runs the backups
    /// whether or not the tray app starts, so the box only decides the tray
    /// icon (U085, 2 November 2026).</summary>
    public string StartAtSignInLabel => DesktopSchedule.ServiceOwnsSchedules
        ? Tr.Get("Code_SettingsViewModel_ShowBackspaceInTheTray")
        : Tr.Get("Code_SettingsViewModel_StartBackspaceWhenISign");

    private void RefreshStartAtSignInDetail()
    {
        OnPropertyChanged(nameof(StartAtSignInLabel));
        var service = DesktopSchedule.ServiceOwnsSchedules;
        string? registered = null;
        try { registered = ServiceLocator.SignInStart.RegisteredExecutable(); }
        catch (Exception ex) { _log.Debug(ex, "Could not read the start-at-sign-in entry"); }
        var executable = Environment.ProcessPath ?? "";
        var ours = registered is not null && executable.Length > 0
            && string.Equals(System.IO.Path.GetFullPath(registered), System.IO.Path.GetFullPath(executable),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        StartAtSignInDetail =
            StartAtSignIn && registered is not null && !ours
                ? Tr.Format("Code_SettingsViewModel_AnotherCopyOfBackspaceStarts", registered)
            : !StartAtSignIn
                ? service ? Tr.Get("Code_SettingsViewModel_TheBackgroundServiceStillRuns")
                          : Tr.Get("Code_SettingsViewModel_ScheduledBackupsRunOnlyAfter")
            : service ? Tr.Get("Code_SettingsViewModel_TheTrayIconAppearsWhen")
                      : Tr.Get("Code_SettingsViewModel_ScheduledBackupsRunWhileBackspace");
    }

    partial void OnMailFromChanged(string value)              { RecomputeEmailGate(); ScheduleAutoSave(); }
    partial void OnMailIncludeDetailsChanged(bool value)      => ScheduleAutoSave();
    // Per-event notification matrix. Each OnEmail* additionally
    // re-derives the AnyEmailEnabled aggregate that gates the nested
    // email-provider subsection's visibility.
    partial void OnSuccessToastChanged(bool value)            => ScheduleAutoSave();
    partial void OnSuccessSoundChanged(bool value)            => ScheduleAutoSave();
    partial void OnSuccessEmailChanged(bool value)            { RecomputeEmailGate(); ScheduleAutoSave(); }
    partial void OnSkippedToastChanged(bool value)            => ScheduleAutoSave();
    partial void OnSkippedSoundChanged(bool value)            => ScheduleAutoSave();
    partial void OnSkippedEmailChanged(bool value)            { RecomputeEmailGate(); ScheduleAutoSave(); }
    partial void OnFailureToastChanged(bool value)            => ScheduleAutoSave();
    partial void OnFailureSoundChanged(bool value)            => ScheduleAutoSave();
    partial void OnFailureEmailChanged(bool value)            { RecomputeEmailGate(); ScheduleAutoSave(); }
    partial void OnResendApiKeyChanged(string value)          { RecomputeEmailGate(); ScheduleAutoSave(); }
    partial void OnMailgunApiKeyChanged(string value)         { RecomputeEmailGate(); ScheduleAutoSave(); }
    partial void OnDropboxClientIdChanged(string value)       => ScheduleAutoSave();
    partial void OnDropboxClientSecretChanged(string value)   => ScheduleAutoSave();
    partial void OnOneDriveClientIdChanged(string value)      => ScheduleAutoSave();
    partial void OnOneDriveClientSecretChanged(string value)  => ScheduleAutoSave();
    partial void OnGoogleDriveClientIdChanged(string value)   => ScheduleAutoSave();
    partial void OnGoogleDriveClientSecretChanged(string value) => ScheduleAutoSave();
    partial void OnMailgunRegionChanged(MailgunRegion value)  => ScheduleAutoSave();

    // ---- appearance ----
    [ObservableProperty] private AppTheme _theme;
    [ObservableProperty] private AccentColor _accent;
    [ObservableProperty] private LanguageChoice? _language;

    partial void OnLanguageChanged(LanguageChoice? value)
    {
        if (_suspendAutoSave || _disposed || value is null) return;
        Persist(cfg => cfg.Preferences.Language = value.Code);
        // The window's texts are read once, as it opens: another language
        // shows after a restart, offered at once (U388, owner, 12 December
        // 2026: "at the very least it should offer a popup to restart now").
        if (Localization.Tr.ChangesLanguage(value.Code)) _ = OfferLanguageRestartAsync(value);
    }

    /// <summary>Tests: what the restart offer answers, and what a restart does
    /// (true when Backspace is quitting to start again).</summary>
    internal static Func<string, Task<bool>>? LanguageRestartOfferOverride { get; set; }
    internal static Func<bool>? LanguageRestartOverride { get; set; }

    private async Task OfferLanguageRestartAsync(LanguageChoice choice)
    {
        try
        {
            var owner = SettingsOwner();
            if (LanguageRestartOfferOverride is null && owner is null) return;
            var culture = Localization.Tr.Choose(choice.Code, Localization.Tr.Computer);
            var name = Localization.Tr.Languages.Where(l => l.Code.Equals(culture.Name, StringComparison.OrdinalIgnoreCase)).Select(l => l.Name).FirstOrDefault() ?? culture.NativeName;
            if (!await (LanguageRestartOfferOverride?.Invoke(name) ?? LanguageRestartDialog(name).ShowDialog<bool>(owner!))) return;
            // The language chosen is saved first: the restart shows it.
            await ServiceLocator.Config.WhenSaved();
            if (LanguageRestartOverride?.Invoke() ?? await RestartForLanguageAsync()) return;
            // Work running in this window would stop with it (backups in the
            // background service go on, so they never hold the restart up):
            // restart once it ends (U388, owner: "why bother the user").
            if (!await (LanguageRestartWaitOfferOverride?.Invoke() ?? (owner is null ? Task.FromResult(false)
                : RestartWhenItEndsDialog().ShowDialog<bool>(owner)))) return;
            RestartWhenIdle();
        }
        catch (Exception ex) { _log.Warning(ex, "Could not offer to restart in the new language"); }
    }

    /// <summary>Tests: what the offer to restart once the window's work ends answers.</summary>
    internal static Func<Task<bool>>? LanguageRestartWaitOfferOverride { get; set; }
    internal static TimeSpan RestartWhenIdlePoll { get; set; } = TimeSpan.FromSeconds(2);
    private static Avalonia.Threading.DispatcherTimer? _restartWhenIdle;

    /// <summary>Restarts as soon as nothing runs in this window; gives up if
    /// the language chosen is again the one shown.</summary>
    private static void RestartWhenIdle()
    {
        _restartWhenIdle?.Stop();
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = RestartWhenIdlePoll };
        var trying = false;
        timer.Tick += async (_, _) =>
        {
            if (trying) return;
            trying = true;
            try
            {
                if (!Localization.Tr.ChangesLanguage(ServiceLocator.Config.Current.Preferences.Language)
                    || (LanguageRestartOverride?.Invoke() ?? await RestartForLanguageAsync()))
                { timer.Stop(); if (_restartWhenIdle == timer) _restartWhenIdle = null; }
            }
            catch (Exception ex) { timer.Stop(); AppLogger.For<SettingsViewModel>().Warning(ex, "Could not restart in the new language"); }
            finally { trying = false; }
        };
        _restartWhenIdle = timer;
        timer.Start();
    }

    /// <summary>"Restart when the work in this window ends?"</summary>
    internal static Views.DestructiveConfirmWindow RestartWhenItEndsDialog()
        => Views.DestructiveConfirmWindow.CreateConfirm(Tr.Get("Code_SettingsViewModel_RestartWhenItEnds"),
            Tr.Get("Code_SettingsViewModel_WorkRunsInThisWindow"), Tr.Get("Code_SettingsViewModel_RestartWhenItEndsButton"),
            Tr.Get("Code_SettingsViewModel_Later"));

    /// <summary>"Restart Backspace now?", naming the language it will show.</summary>
    internal static Views.DestructiveConfirmWindow LanguageRestartDialog(string language)
        => Views.DestructiveConfirmWindow.CreateConfirm(Tr.Get("Code_SettingsViewModel_RestartBackspaceNow"),
            Tr.Format("Code_SettingsViewModel_BackspaceShowsItsTextsIn", language),
            Tr.Get("Code_Update_RestartNow"), Tr.Get("Code_SettingsViewModel_Later"));

    /// <summary>Quits as an update does, and starts again once quit; false
    /// while a backup, restore or check runs in this window. The background
    /// service's runs carry on: quitting this way doesn't stop it.</summary>
    private static async Task<bool> RestartForLanguageAsync() => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: Views.MainWindow window }
        && await window.TryQuitForUpdateAsync(() => WindowsUpdateRuntime.RestartAfterExit = true, serviceWorkGoesOn: true);

    partial void OnThemeChanged(AppTheme value)
    {
        if (_suspendAutoSave || _disposed) return;
        Persist(cfg => cfg.Preferences.Theme = value);
    }

    partial void OnAccentChanged(AccentColor value)
    {
        if (_suspendAutoSave || _disposed) return;
        Persist(cfg => cfg.Preferences.Accent = value);
    }

    // ---- custom rclone OAuth apps (per-provider client_id + secret) ----
    //
    // One pair per family: Dropbox covers AppScoped + FullAccess,
    // OneDrive covers Personal + Business, Google Drive is its own.
    // RcloneConfigBuilder.FindMatchingOAuthApp does the family
    // fall-through at write time. Blank values mean "fall through
    // to rclone's built-in shared default."
    [ObservableProperty] private string _dropboxClientId = "";
    [ObservableProperty] private string _dropboxClientSecret = "";
    [ObservableProperty] private string _oneDriveClientId = "";
    [ObservableProperty] private string _oneDriveClientSecret = "";
    [ObservableProperty] private string _googleDriveClientId = "";
    [ObservableProperty] private string _googleDriveClientSecret = "";

    // ---- window behavior ----
    /// <summary>If true, closing the X button hides the window to
    /// the tray instead of quitting. Default true — matches what
    /// Slack / Discord / Signal etc. do, and is the right default
    /// for quick access. Without the background service, schedules run
    /// only while Backspace runs (U043).</summary>
    [ObservableProperty] private bool _minimizeToTrayOnClose;

    /// <summary>Start this copy in the tray at sign-in, like Dropbox (U043).</summary>
    [ObservableProperty] private bool _startAtSignIn;
    [ObservableProperty] private string _startAtSignInDetail = "";

    // ---- monitoring ----
    [ObservableProperty] private bool _healthchecksEnabled;
    [ObservableProperty] private string _healthchecksApiKey = "";
    [ObservableProperty] private string _healthchecksBaseUrl = "https://healthchecks.io";

    // ---- notifications ----
    //
    // Per-event matrix. Three event classes (Success / Skipped /
    // Failure) × three channels (Toast / Sound / Email). Each class's
    // Email toggle also opts the user into the nested provider sub-
    // section below — at least one Email=true forces the user to fill
    // out provider + key + FROM + at least one TO.
    [ObservableProperty] private bool _successToast;
    [ObservableProperty] private bool _successSound;
    [ObservableProperty] private bool _successEmail;
    [ObservableProperty] private bool _skippedToast;
    [ObservableProperty] private bool _skippedSound;
    [ObservableProperty] private bool _skippedEmail;
    [ObservableProperty] private bool _failureToast;
    [ObservableProperty] private bool _failureSound;
    [ObservableProperty] private bool _failureEmail;

    /// <summary>True when ANY event has Email enabled — gates the
    /// nested email-provider configuration block. While false the
    /// provider/key/from/to fields are hidden, mirroring the user's
    /// "I don't want emails" intent and stopping the section from
    /// asking for fields that aren't currently needed.</summary>
    public bool AnyEmailEnabled => SuccessEmail || SkippedEmail || FailureEmail;

    private void RecomputeEmailGate()
    {
        OnPropertyChanged(nameof(AnyEmailEnabled));
        OnPropertyChanged(nameof(EmailConfigComplete));
        OnPropertyChanged(nameof(EmailConfigError));
    }

    // ---- mail ----
    [ObservableProperty] private MailProvider _mailProvider;
    [ObservableProperty] private string _mailFrom = "";
    /// <summary>Emails about warnings and failures say what went wrong (U419).</summary>
    [ObservableProperty] private bool _mailIncludeDetails;

    /// <summary>Text the user is typing in the "add a recipient" entry box;
    /// empties on each successful Add.</summary>
    [ObservableProperty] private string _mailToInput = "";

    /// <summary>Live list of TO addresses, rendered as pills in the UI.
    /// Capped at <see cref="MailSettings.MaxRecipients"/> by the Add
    /// command. Persisted into <see cref="MailSettings.ToAddresses"/>.</summary>
    public ObservableCollection<string> MailToList { get; } = new();
    public int MailToCount => MailToList.Count;
    public bool CanAddMoreRecipients => MailToList.Count < MailSettings.MaxRecipients;

    /// <summary>Status banner shown under the "Send test email" button —
    /// success or the specific error returned by the provider.</summary>
    [ObservableProperty] private string _testEmailStatus = "";
    [ObservableProperty] private bool _testEmailFailed;
    [ObservableProperty] private bool _testEmailBusy;

    [RelayCommand]
    private void AddRecipient()
    {
        var raw = (MailToInput ?? "").Trim();
        if (string.IsNullOrEmpty(raw)) return;
        if (MailToList.Count >= MailSettings.MaxRecipients)
        {
            TestEmailStatus = Tr.Format("Code_SettingsViewModel_YouCanAddUpTo", MailSettings.MaxRecipients);
            TestEmailFailed = true;
            return;
        }
        // Naive shape check — let the provider do the real validation.
        // We just block obvious typos like "no-at-sign" and dupes.
        if (!raw.Contains('@') || raw.Contains(' '))
        {
            TestEmailStatus = Tr.Format("Code_SettingsViewModel_ThatDoesntLookLikeAn", raw);
            TestEmailFailed = true;
            return;
        }
        if (MailToList.Any(x => string.Equals(x, raw, StringComparison.OrdinalIgnoreCase)))
        {
            MailToInput = "";
            TestEmailStatus = "";
            TestEmailFailed = false;
            return;
        }
        MailToList.Add(raw);
        MailToInput = "";
        OnPropertyChanged(nameof(MailToCount));
        OnPropertyChanged(nameof(CanAddMoreRecipients));
        RecomputeEmailGate();
        TestEmailStatus = "";
        TestEmailFailed = false;
        ScheduleAutoSave();
    }

    [RelayCommand]
    private void RemoveRecipient(string address)
    {
        MailToList.Remove(address);
        OnPropertyChanged(nameof(MailToCount));
        OnPropertyChanged(nameof(CanAddMoreRecipients));
        RecomputeEmailGate();
        ScheduleAutoSave();
    }

    [RelayCommand]
    private async Task SendTestEmail()
    {
        // Treat Send test as accepting a valid address still in the entry
        // box. Otherwise a successful test could reassure the user while
        // scheduled alerts had no saved recipient at all.
        if (!string.IsNullOrWhiteSpace(MailToInput))
        {
            AddRecipient();
            if (!string.IsNullOrWhiteSpace(MailToInput)) return;
        }
        // Temporary references isolate the in-flight test from later edits.
        // A blank field must never reuse a test key left by an interrupted send.
        const string testResendRef = "mail:resendApiKey-test";
        const string testMailgunRef = "mail:mailgunApiKey-test";

        var test = new MailSettings
        {
            Provider = MailProvider,
            FromAddress = MailFrom,
            ResendApiKeyRef = string.IsNullOrWhiteSpace(ResendApiKey) ? null : testResendRef,
            MailgunApiKeyRef = string.IsNullOrWhiteSpace(MailgunApiKey) ? null : testMailgunRef,
            MailgunDomain = MailgunDomain,
            MailgunRegion = MailgunRegion,
        };

        var to = MailToList.ToList();

        TestEmailBusy = true;
        TestEmailStatus = Tr.Get("Code_SettingsViewModel_Sending");
        TestEmailFailed = false;
        try
        {
            // The typed keys stay in memory for the test: nothing is written
            // to the saved passwords, so no password is asked for (U153).
            var keys = new System.Collections.Generic.Dictionary<string, string>();
            if (test.ResendApiKeyRef is not null) keys[testResendRef] = ResendApiKey;
            if (test.MailgunApiKeyRef is not null) keys[testMailgunRef] = MailgunApiKey;
            var (ok, detail) = await ServiceLocator.Mail.SendTestAsync(
                test, to, System.Threading.CancellationToken.None, keys);
            // MailService formats failures as "Send failed: <reason>".
            // Inside the error callout the bold red line should show
            // just the actual reason — the surrounding Border + the
            // "fix and retry" follow-up already convey "this failed".
            // Trim the prefix so "Send failed: Resend HTTP 401: …"
            // becomes "Resend HTTP 401: …" in the bold line.
            const string failPrefix = "Send failed: ";
            TestEmailStatus = !ok && detail.StartsWith(failPrefix, StringComparison.Ordinal)
                ? detail[failPrefix.Length..]
                : detail;
            TestEmailFailed = !ok;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not prepare the test email");
            TestEmailStatus = Tr.Format("Code_SettingsViewModel_TheTestEmailCouldNot", ex.GetBaseException().Message);
            TestEmailFailed = true;
        }
        finally
        {
            TestEmailBusy = false;
        }
    }

    /// <summary>True when the user has picked a real provider — drives
    /// visibility of the From/To fields and the Send-test button.
    /// Hidden when Disabled so users aren't asked for fields they
    /// can't use yet.</summary>
    public bool IsMailEnabled => MailProvider != MailProvider.Disabled;

    /// <summary>
    /// True when the user opted into Email on at least one event AND
    /// the mail provider + key + a FROM + at least one TO are all in
    /// place. Drives the "complete the required fields" callout in
    /// the nested email subsection. Used by the view to flag the
    /// missing piece while the user is filling things out.
    /// </summary>
    public bool EmailConfigComplete
    {
        get
        {
            if (!AnyEmailEnabled) return true; // not asked for any
            if (MailProvider == MailProvider.Disabled) return false;
            if (string.IsNullOrWhiteSpace(MailFrom)) return false;
            if (MailToList.Count == 0) return false;
            if (MailProvider == MailProvider.Resend && string.IsNullOrWhiteSpace(ResendApiKey)) return false;
            if (MailProvider == MailProvider.Mailgun)
            {
                if (string.IsNullOrWhiteSpace(MailgunDomain)) return false;
                if (string.IsNullOrWhiteSpace(MailgunApiKey)) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Concrete next-step text shown in the email-required callout
    /// when the user has opted into Email but hasn't finished
    /// configuring the provider. Empty when EmailConfigComplete is
    /// true. Lists the SINGLE most-likely missing piece so the user
    /// has one thing to fix, not a wall of red checklist items.
    /// </summary>
    public string EmailConfigError
    {
        get
        {
            if (!AnyEmailEnabled || EmailConfigComplete) return "";
            if (MailProvider == MailProvider.Disabled)
                return Tr.Get("Code_SettingsViewModel_PickAProviderResendOr");
            if (MailProvider == MailProvider.Resend && string.IsNullOrWhiteSpace(ResendApiKey))
                return Tr.Get("Code_SettingsViewModel_PasteYourResendAPIKey");
            if (MailProvider == MailProvider.Mailgun)
            {
                if (string.IsNullOrWhiteSpace(MailgunDomain))
                    return Tr.Get("Code_SettingsViewModel_EnterYourVerifiedMailgunSending");
                if (string.IsNullOrWhiteSpace(MailgunApiKey))
                    return Tr.Get("Code_SettingsViewModel_PasteYourMailgunPrivateAPI");
            }
            if (string.IsNullOrWhiteSpace(MailFrom))
                return Tr.Get("Code_SettingsViewModel_EnterTheFROMAddressYoud");
            if (MailToList.Count == 0)
                return Tr.Get("Code_SettingsViewModel_AddAtLeastOneRecipient");
            return "";
        }
    }

    /// <summary>True only for Resend — drives the helper text under
    /// FROM that explains the verified-domain requirement.</summary>
    public bool IsResendProvider => MailProvider == MailProvider.Resend;

    /// <summary>
    /// Hand-roll the partial: when the provider switches, raise the
    /// IsMailEnabled / IsResendProvider notifications, AND auto-fill
    /// the FROM with onboarding@resend.dev when Resend is selected
    /// and the user hasn't typed their own sender yet (it's the only
    /// FROM Resend accepts until you verify a domain).
    /// </summary>
    partial void OnMailProviderChanged(MailProvider value)
    {
        OnPropertyChanged(nameof(IsMailEnabled));
        OnPropertyChanged(nameof(IsResendProvider));
        OnPropertyChanged(nameof(IsMailgunSandbox));
        RecomputeEmailGate();
        var generatedSandboxSender = $"backspace@{Services.MailService.NormaliseMailgunDomain(MailgunDomain)}";
        if (value == MailProvider.Resend && (string.IsNullOrWhiteSpace(MailFrom)
            || string.Equals(MailFrom, generatedSandboxSender, StringComparison.OrdinalIgnoreCase)))
            MailFrom = "onboarding@resend.dev";
        else if (IsMailgunSandbox)
            MailFrom = generatedSandboxSender;
        // Leaving Resend or a sandbox: the sender Backspace filled in is not
        // an address the person chose, and the new route can't send from it
        // (owner, 9 December 2026). An address they typed is kept.
        else if (IsFilledInSender(MailFrom))
            MailFrom = "";
        ScheduleAutoSave();
    }
    [ObservableProperty] private string _resendApiKey = "";

    // Mailgun via HTTP API (NOT SMTP). One key + verified sending
    // domain + region selector. The username/password/host/port fields
    // from earlier versions are gone.
    [ObservableProperty] private string _mailgunApiKey = "";
    [ObservableProperty] private string _mailgunDomain = "";
    [ObservableProperty] private MailgunRegion _mailgunRegion = MailgunRegion.US;

    /// <summary>
    /// Recognises Mailgun's sandbox domains: <c>sandbox{hex}.mailgun.org</c>.
    /// Sandbox accounts have strict limitations (5 authorized recipients
    /// total, sender locked to the sandbox) so we auto-populate FROM and
    /// surface the constraints in the UI when detected.
    /// </summary>
    /// <summary>A sender Backspace fills in by itself: Resend's test sender
    /// or backspace@ a Mailgun sandbox domain, never one the person typed.</summary>
    internal static bool IsFilledInSender(string? from)
    {
        var f = (from ?? "").Trim();
        return string.Equals(f, "onboarding@resend.dev", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(f, @"^backspace@sandbox[0-9a-f]+\.mailgun\.org$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    public bool IsMailgunSandbox
    {
        get
        {
            if (MailProvider != MailProvider.Mailgun) return false;
            var d = Services.MailService.NormaliseMailgunDomain(MailgunDomain);
            if (string.IsNullOrEmpty(d)) return false;
            return System.Text.RegularExpressions.Regex.IsMatch(
                d, @"^sandbox[0-9a-f]+\.mailgun\.org$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
    }

    /// <summary>True once the user has entered any sending domain — the
    /// FROM field is hidden until then, since Mailgun's API URL embeds
    /// the domain and there's nothing useful to type before that.</summary>
    public bool IsMailgunFromVisible =>
        !string.IsNullOrWhiteSpace(MailgunDomain);

    partial void OnMailgunDomainChanged(string value)
    {
        OnPropertyChanged(nameof(IsMailgunSandbox));
        OnPropertyChanged(nameof(IsMailgunFromVisible));
        RecomputeEmailGate();
        // Auto-populate (and lock; see XAML IsReadOnly binding) the FROM
        // for sandbox domains — Mailgun rejects any other sender on a
        // sandbox account, so there's nothing for the user to choose
        // here. We use backspace@<sandbox> as a stable, recognizable
        // local-part. For custom domains we leave whatever the user
        // typed alone; the note in the UI tells them what to enter.
        if (IsMailgunSandbox)
        {
            var d = Services.MailService.NormaliseMailgunDomain(value);
            MailFrom = $"backspace@{d}";
        }
        // A sandbox domain replaced by the person's own: the sandbox sender goes.
        // Not Resend's while the saved settings are read: it was gone each time
        // Settings opened, once a Mailgun domain had been typed (U463).
        else if (!_suspendAutoSave && MailProvider == MailProvider.Mailgun && IsFilledInSender(MailFrom))
            MailFrom = "";
        ScheduleAutoSave();
    }

    // ---- backups at once (U156) ----
    // Read by this window and by the background service from the saved
    // settings; cleanup and checks always run alone on their destination.
    [ObservableProperty] private int _backupsPerDestination = 1;
    [ObservableProperty] private int _backupsInTotal = 2;
    public int BackupsAtOnceMaximum => BackupLimits.Maximum;

    partial void OnBackupsPerDestinationChanged(int value)
    {
        if (_suspendAutoSave || _disposed) return;
        var clamped = Math.Clamp(value, 1, BackupLimits.Maximum);
        Persist(cfg => cfg.Limits.PerDestination = clamped);
    }

    partial void OnBackupsInTotalChanged(int value)
    {
        if (_suspendAutoSave || _disposed) return;
        var clamped = Math.Clamp(value, 1, BackupLimits.Maximum);
        Persist(cfg => cfg.Limits.Total = clamped);
    }

    // ---- longest run (U283) ----
    // Days a scheduled backup or check may run before it is stopped, read
    // by this window's schedule and by the background service.
    [ObservableProperty] private int _longestRunDays = BackupLimits.DefaultLongestRunDays;
    public int LongestRunDaysMaximum => BackupLimits.MaximumLongestRunDays;

    partial void OnLongestRunDaysChanged(int value)
    {
        if (_suspendAutoSave || _disposed) return;
        var clamped = Math.Clamp(value, 1, BackupLimits.MaximumLongestRunDays);
        Persist(cfg => cfg.Limits.LongestRunDays = clamped);
    }

    // ---- logging ----
    [ObservableProperty] private int _logRetentionDays;
    [ObservableProperty] private bool _logsVerbose;
    /// <summary>"Keep run history for", in days (U423).</summary>
    [ObservableProperty] private int _historyRetentionDays;

    partial void OnHistoryRetentionDaysChanged(int value)
    {
        if (_suspendAutoSave || _disposed) return;
        var clamped = Math.Clamp(value, LoggingSettings.MinimumHistoryRetentionDays, LoggingSettings.MaximumHistoryRetentionDays);
        Persist(cfg => cfg.Logging.HistoryRetentionDays = clamped);
    }

    partial void OnLogRetentionDaysChanged(int value)
    {
        if (_suspendAutoSave || _disposed) return;
        if (value < 1) value = 1;
        Persist(cfg => cfg.Logging.RetentionDays = value);
    }

    partial void OnLogsVerboseChanged(bool value)
    {
        if (_suspendAutoSave || _disposed) return;
        Persist(cfg => cfg.Logging.MinimumLevel = value ? "Verbose" : "Information");
    }

    [RelayCommand]
    private void OpenAppLogFolder()
    {
        try
        {
            using var _ = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(AppPaths.AppLogsDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.For<SettingsViewModel>().Warning(ex, "Open app log folder failed");
        }
    }

    [RelayCommand]
    private void OpenEngineLogFolder()
    {
        try
        {
            using var _ = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(AppPaths.EngineLogsRoot) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.For<SettingsViewModel>().Warning(ex, "Open engine log folder failed");
        }
    }

    /// <summary>Shared UI dispatcher for saving regular fields. UI-thread
    /// edits save immediately so closing the app cannot discard pending
    /// typing; only worker-thread calls use its 800 ms coalescing timer.
    /// Theme, Accent and logging preferences have direct handlers. The
    /// visible Save button also reports explicit confirmation.</summary>
    private readonly UiThreadDebouncer _autoSaveDebouncer;
    /// <summary>Set by Load() to suppress auto-save while the VM is
    /// initialising properties from config — without this, the very
    /// first hydration would schedule a redundant save round-trip.</summary>
    private bool _suspendAutoSave;
    /// <summary>Saves under way (they run off the window's thread): the
    /// controls aren't filled in again from the settings meanwhile.</summary>
    private int _saves;
    private bool _saving => _saves > 0;
    private bool _disposed;

    public SettingsViewModel() : this(null) { }

    internal SettingsViewModel(WindowsUpdateViewModel? updates, BackgroundBackupViewModel? backgroundBackups = null)
    {
        Updates = updates ?? ServiceLocator.Updates;
        BackgroundBackups = backgroundBackups ?? new BackgroundBackupViewModel();
        // Turning administrator access on or off moves the schedule between
        // the tray app and the service; the startup notes follow (U043).
        BackgroundBackups.PropertyChanged += OnBackgroundAccessChanged;
        _ = BackgroundBackups.RefreshAsync();
        // Every change saves by itself; there is no Save button (U206).
        _autoSaveDebouncer = new UiThreadDebouncer(() => _ = SaveCoreAsync(silent: true), debounceMs: 800);
        Load();
        // Marshal to UI thread — Config.Changed fires synchronously on
        // whatever thread mutated config; setting [ObservableProperty]
        // values from a background thread would push UI updates from
        // the wrong thread. Named handler so Dispose can unsubscribe;
        // a captured-lambda subscription would be unremovable and
        // would root this VM for the rest of the process.
        ServiceLocator.Config.Changed += OnConfigChanged;
        ShellIntegrationService.Changed += OnShellIntegrationChanged;
        SecretsStore.StateChanged += OnVaultStateChanged;
        RefreshVaultStatus();
    }

    /// <summary>The right-click entry added by the first backup's setup
    /// (U349: Settings still showed it off), or removed elsewhere.</summary>
    private void OnShellIntegrationChanged() => OnUiThread(() =>
    {
        if (_disposed) return;
        var wasSuspended = _suspendAutoSave;
        _suspendAutoSave = true;
        try { RightClickRestore = ShellIntegrationService.IsInstalled(); }
        finally { _suspendAutoSave = wasSuspended; }
    });

    // ---- saved passwords (U153) ----
    [ObservableProperty] private string _vaultStatus = "";
    [ObservableProperty] private string _changeVaultPasswordLabel = "Change password";

    private void OnVaultStateChanged(string path)
    {
        // Only this window's vault: other stores (tests, the service's
        // view) must not wake every Settings page in the process.
        if (!string.Equals(path, ServiceLocator.Secrets.FilePath, StringComparison.OrdinalIgnoreCase)) return;
        OnUiThread(() =>
        {
            RefreshVaultStatus();
            // Keys hidden while locked appear once the vault opens.
            if (_keysUnknown && !Unsaved) Load();
        });
    }

    /// <summary>The vault is locked here: "Forgot the password?" is offered.</summary>
    [ObservableProperty] private bool _canStartOverVault;

    [RelayCommand]
    private async System.Threading.Tasks.Task StartOverVaultAsync()
    {
        await VaultGate.StartOverForgottenAsync();
        RefreshVaultStatus();
    }

    internal void RefreshVaultStatus()
    {
        var secrets = ServiceLocator.Secrets;
        VaultState state;
        CanStartOverVault = false;
        try { state = secrets.Refresh(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        { VaultStatus = Tr.Format("Code_SettingsViewModel_YourSavedPasswordsCantBe", Tr.Shown(ex.Message)); return; }
        CanStartOverVault = state == VaultState.Locked;
        (VaultStatus, ChangeVaultPasswordLabel) = state switch
        {
            VaultState.NoVault => (Tr.Get("Code_SettingsViewModel_NothingIsSavedYetBackspace"), Tr.Get("Code_SettingsViewModel_ChooseAPassword")),
            VaultState.Locked => (Tr.Get("Code_SettingsViewModel_LockedOnThisComputerEnter"), Tr.Get("Code_SettingsViewModel_EnterPassword")),
            VaultState.Unreadable => (Tr.Format("Code_SettingsViewModel_TheyCantBeOpened", (secrets.LoadErrorMessage ?? "")), Tr.Get("Code_SettingsViewModel_SeeWhatToDo")),
            _ when secrets.NoPassword => (Tr.Get("Code_SettingsViewModel_OpenOnThisComputerNo"), Tr.Get("Code_SettingsViewModel_SetAPassword")),
            _ => (Tr.Get("Code_SettingsViewModel_OpenOnThisComputerProtected"), Tr.Get("Code_SettingsViewModel_ChangePassword")),
        };
    }

    [RelayCommand]
    private async System.Threading.Tasks.Task ChangeVaultPasswordAsync()
    {
        var secrets = ServiceLocator.Secrets;
        var state = await System.Threading.Tasks.Task.Run(secrets.Refresh);
        if (state == VaultState.NoVault) await VaultGate.EnsureWritableAsync("");
        else if (state == VaultState.Unlocked) await VaultGate.ChangePasswordAsync();
        else await VaultGate.EnsureReadableAsync("");
        RefreshVaultStatus();
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        OnUiThread(() => { if (!BackgroundBackups.IsBusy) _ = BackgroundBackups.RefreshAsync(); });
        // Skip Load when the user has unsaved typing in flight — a
        // Load mid-debounce would re-assign every property from the
        // pre-save config snapshot, wiping whatever the user just
        // typed. The outstanding save will run shortly and produce a
        // fresh Changed event the user's input has already informed.
        if (Unsaved) return;
        OnUiThread(() => { if (!Unsaved) Load(); });
    }

    /// <summary>Something on the page is not saved yet: being typed, being
    /// saved, or a key waiting for the password window. Filling the page in
    /// from the settings then put the old key back, or none, without a word
    /// (U463).</summary>
    private bool Unsaved => _saving || _gatingKeys || _autoSaveDebouncer.HasPendingFlush;

    /// <summary>Saves a setting that applies at once, and says so like the
    /// others (U206).</summary>
    private void Persist(Action<AppConfig> change) => _ = PersistAsync(change);

    private async Task PersistAsync(Action<AppConfig> change)
    {
        _saves++;
        try { await ServiceLocator.Config.UpdateAsync(change); SaveStatus = ""; ShowSaved(); }
        catch (Exception ex)
        {
            _log.Error(ex, "Settings save failed");
            ShowsSaved = false;
            SaveStatus = Tr.Format("Code_SettingsViewModel_SettingsWerentSavedYourChange", Tr.Shown(ex.Message));
        }
        finally { _saves--; }
        // The last save shows the settings as they are now, unless more is
        // being changed.
        if (!_disposed && !Unsaved) OnUiThread(() => { if (!Unsaved) Load(); });
    }

    /// <summary>"Saved", shown for a moment after each change is saved (U206).</summary>
    [ObservableProperty] private bool _showsSaved;
    private Avalonia.Threading.DispatcherTimer? _savedTimer;
    private void ShowSaved()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) { Avalonia.Threading.Dispatcher.UIThread.Post(ShowSaved); return; }
        ShowsSaved = true;
        _savedTimer ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(1.5), Avalonia.Threading.DispatcherPriority.Background, (_, _) => { _savedTimer!.Stop(); ShowsSaved = false; });
        _savedTimer.Stop(); _savedTimer.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _savedTimer?.Stop();
        ServiceLocator.Config.Changed -= OnConfigChanged;
        ShellIntegrationService.Changed -= OnShellIntegrationChanged;
        SecretsStore.StateChanged -= OnVaultStateChanged;
        BackgroundBackups.PropertyChanged -= OnBackgroundAccessChanged;
        _autoSaveDebouncer.Dispose();
    }

    private void OnBackgroundAccessChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BackgroundBackupViewModel.IsOn)) return;
        RefreshStartAtSignInDetail();
        OnPropertyChanged(nameof(QuitBehaviorExplanation));
    }

    /// <summary>Hooked into every settings field's OnChanged partial.
    /// Skipped during Load() so initial hydration doesn't trigger a
    /// redundant save round-trip.</summary>
    private void ScheduleAutoSave()
    {
        if (_suspendAutoSave || _disposed) return;
        _autoSaveDebouncer.Schedule();
    }

    private void Load()
    {
        if (_disposed) return;
        // Suppress auto-save during hydration: assigning Theme = X
        // would otherwise trigger OnThemeChanged → ScheduleAutoSave even
        // though we just READ the value from disk.
        _suspendAutoSave = true;
        try
        {
        var cfg = ServiceLocator.Config.Current;
        Theme = cfg.Preferences.Theme;
        Accent = cfg.Preferences.Accent;
        Language = AvailableLanguages.FirstOrDefault(l => string.Equals(l.Code, cfg.Preferences.Language, StringComparison.OrdinalIgnoreCase)) ?? AvailableLanguages[0];
        MinimizeToTrayOnClose = cfg.Preferences.MinimizeToTrayOnClose;
        StartAtSignIn = cfg.Preferences.StartAtSignIn;
        RightClickRestore = ShellIntegrationService.IsInstalled(); // What the system has (U349).
        RefreshStartAtSignInDetail();
        LogRetentionDays = Math.Max(1, cfg.Logging.RetentionDays);
        HistoryRetentionDays = Math.Clamp(cfg.Logging.HistoryRetentionDays, LoggingSettings.MinimumHistoryRetentionDays, LoggingSettings.MaximumHistoryRetentionDays);
        BackupsPerDestination = (cfg.Limits ?? new BackupLimits()).PerDestinationClamped;
        BackupsInTotal = (cfg.Limits ?? new BackupLimits()).TotalClamped;
        LongestRunDays = (cfg.Limits ?? new BackupLimits()).LongestRunDaysClamped;
        LogsVerbose = string.Equals(cfg.Logging.MinimumLevel, "Verbose", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(cfg.Logging.MinimumLevel, "Debug",   StringComparison.OrdinalIgnoreCase);

        HealthchecksEnabled = cfg.Monitoring.HealthchecksEnabled;
        HealthchecksBaseUrl = cfg.Monitoring.HealthchecksBaseUrl;
        _keysUnknown = false;
        HealthchecksApiKey = ReadKey(cfg.Monitoring.HealthchecksApiKeyRef);

        SuccessToast  = cfg.Notifications.OnSuccess.Toast;
        SuccessSound  = cfg.Notifications.OnSuccess.Sound;
        SuccessEmail  = cfg.Notifications.OnSuccess.Email;
        SkippedToast  = cfg.Notifications.OnSkipped.Toast;
        SkippedSound  = cfg.Notifications.OnSkipped.Sound;
        SkippedEmail  = cfg.Notifications.OnSkipped.Email;
        FailureToast  = cfg.Notifications.OnFailure.Toast;
        FailureSound  = cfg.Notifications.OnFailure.Sound;
        FailureEmail  = cfg.Notifications.OnFailure.Email;
        RecomputeEmailGate();

        MailProvider = cfg.Mail.Provider;
        MailFrom = cfg.Mail.FromAddress;
        MailIncludeDetails = cfg.Mail.IncludeDetails;

        // Populate the recipient pills. Prefer the new ToAddresses
        // list; for older configs that only have the legacy
        // ToAddress single field, migrate it forward into the list.
        MailToList.Clear();
        var loaded = cfg.Mail.ToAddresses ?? new System.Collections.Generic.List<string>();
        foreach (var addr in loaded.Where(a => !string.IsNullOrWhiteSpace(a))
                                   .Take(MailSettings.MaxRecipients))
            MailToList.Add(addr);
        if (MailToList.Count == 0 && !string.IsNullOrWhiteSpace(cfg.Mail.ToAddress))
            MailToList.Add(cfg.Mail.ToAddress);
        OnPropertyChanged(nameof(MailToCount));
        OnPropertyChanged(nameof(CanAddMoreRecipients));

        ResendApiKey = ReadKey(cfg.Mail.ResendApiKeyRef);
        MailgunDomain = cfg.Mail.MailgunDomain;
        MailgunRegion = cfg.Mail.MailgunRegion;
        MailgunApiKey = ReadKey(cfg.Mail.MailgunApiKeyRef);

        // Hydrate the OAuth client_id pairs from the saved
        // RcloneOAuthApps list. Each provider family has at most one
        // entry; missing entries are treated as "use rclone's
        // built-in default".
        HydrateOAuthApp(cfg, DestinationKind.DropboxAppScoped,
            cid => DropboxClientId = cid, sec => DropboxClientSecret = sec);
        HydrateOAuthApp(cfg, DestinationKind.OneDrivePersonal,
            cid => OneDriveClientId = cid, sec => OneDriveClientSecret = sec);
        HydrateOAuthApp(cfg, DestinationKind.GoogleDrive,
            cid => GoogleDriveClientId = cid, sec => GoogleDriveClientSecret = sec);
        _savedKeys = CurrentKeys();
        }
        finally { _suspendAutoSave = false; }
    }

    /// <summary>Keys as last loaded or saved, to save only what changed (U153).
    /// Order: Healthchecks, Resend, Mailgun, Dropbox, OneDrive, Google Drive.</summary>
    private string[] _savedKeys = ["", "", "", "", "", ""];
    /// <summary>The vault was locked when the keys were loaded: an empty field
    /// means "not shown", never "remove it".</summary>
    private bool _keysUnknown;
    private bool _gatingKeys, _keysSaved;
    /// <summary>Said once the rest of the page is saved, whichever save that is.</summary>
    private string _keyNotSaved = "";

    private string[] CurrentKeys() =>
        [HealthchecksApiKey, ResendApiKey, MailgunApiKey, DropboxClientSecret, OneDriveClientSecret, GoogleDriveClientSecret];

    private string ReadKey(string? reference)
    {
        if (reference is null) return "";
        try { return ServiceLocator.Secrets.TryGet(reference, out var value) ? value : ""; }
        catch (VaultLockedException) { _keysUnknown = true; return ""; }
    }

    private void RestoreSavedKeys()
    {
        _suspendAutoSave = true;
        try
        {
            HealthchecksApiKey = _savedKeys[0]; ResendApiKey = _savedKeys[1]; MailgunApiKey = _savedKeys[2];
            DropboxClientSecret = _savedKeys[3]; OneDriveClientSecret = _savedKeys[4]; GoogleDriveClientSecret = _savedKeys[5];
        }
        finally { _suspendAutoSave = false; }
    }

    /// <summary>A changed key needs the saved passwords open: ask, then save;
    /// cancelling puts the previous keys back, and saves the rest of the page:
    /// what else was changed there looked saved and was not (U463).</summary>
    private async System.Threading.Tasks.Task GateKeysThenSaveAsync(bool silent)
    {
        if (_gatingKeys) return;
        _gatingKeys = true;
        var kept = false;
        try { kept = await VaultGate.EnsureWritableAsync(Tr.Get("Code_SettingsViewModel_BackspaceSavesThisKeyWith")); }
        catch (Exception ex) { _log.Error(ex, "Asking for the password of the saved passwords failed"); }
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!kept)
            {
                RestoreSavedKeys();
                _keyNotSaved = Tr.Get("Code_SettingsViewModel_TheKeyWasntSavedYour");
            }
            // The save has begun once this returns: nothing fills the page in between.
            _ = SaveCoreAsync(silent);
            _gatingKeys = false;
        });
    }

    private void HydrateOAuthApp(
        AppConfig cfg, DestinationKind family,
        Action<string> setClientId, Action<string> setClientSecret)
    {
        var entry = cfg.RcloneOAuthApps.FirstOrDefault(a => a.Provider == family);
        setClientId(entry?.ClientId ?? "");
        setClientSecret(ReadKey(entry?.ClientSecretRef));
    }

    /// <summary>Reconcile the RcloneOAuthApps list with the current
    /// (clientId, clientSecret) pair for a provider family. Empty
    /// client_id means "remove any entry for this family"; non-empty
    /// upserts the entry and writes the secret into the store.</summary>
    private static void PersistOAuthApp(
        AppConfig cfg, SecretsStore secrets, DestinationKind family,
        string clientId, string clientSecret, string secretKey, bool secretChanged = true, bool keysUnknown = false)
    {
        var existing = cfg.RcloneOAuthApps.FirstOrDefault(a => a.Provider == family);

        if (string.IsNullOrWhiteSpace(clientId))
        {
            // User cleared the field: drop the entry so the config
            // doesn't carry a dead {provider, ClientId=""} stub that
            // RcloneConfigBuilder's "Where ClientId not empty" filter
            // would skip anyway. Don't touch the secret -- secrets are
            // append-only, removing a single value would shake other
            // refs.
            if (existing is not null) cfg.RcloneOAuthApps.Remove(existing);
            return;
        }

        if (existing is null)
        {
            existing = new RcloneOAuthApp { Provider = family };
            cfg.RcloneOAuthApps.Add(existing);
        }
        existing.ClientId = clientId.Trim();
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            existing.ClientSecretRef ??= secretKey;
            if (secretChanged) secrets.Set(existing.ClientSecretRef, clientSecret);
        }
        else if (secretChanged || !keysUnknown)
        {
            // Blank secret means "public client, no secret". Clear the
            // ref so RcloneConfigBuilder doesn't emit a stale value.
            existing.ClientSecretRef = null;
        }
    }

    /// <summary>One-shot status line surfaced after a Save click. Empty
    /// while idle, "Saved." on success, or a short error description if
    /// the save threw. The view binds this to a TextBlock so the user
    /// has visible confirmation that their click did something.</summary>
    [ObservableProperty] private string _saveStatus = "";

    [RelayCommand]
    private Task Save() => SaveCoreAsync(silent: false);

    /// <summary>One save of the page at a time: what is typed while one runs
    /// is saved once more after it, not once per key.</summary>
    private bool _savingPage, _savePageAgain;

    private async Task SaveCoreAsync(bool silent)
    {
        if (_savingPage) { _savePageAgain = true; return; }
        _savingPage = true;
        try { do { _savePageAgain = false; await SavePageAsync(silent); } while (_savePageAgain); }
        finally { _savingPage = false; }
        // Keys hidden while the saved passwords were locked, opened for this save.
        if (_keysUnknown && _keysSaved) OnUiThread(() => { if (!Unsaved) Load(); });
    }

    private async Task SavePageAsync(bool silent)
    {
        // ConfigStore broadcasts Changed synchronously. Re-reading our own
        // save would reset controls while the user is still entering a pair
        // such as an OAuth client ID and secret.
        // Keys go into the saved passwords: only changed ones are written,
        // and only once the vault is open; otherwise ask first (U153).
        var keys = CurrentKeys();
        var changed = keys.Select((value, i) => value != _savedKeys[i]).ToArray();
        var keysUnknown = _keysUnknown;
        // What the page shows now: the settings are written on another
        // thread, while the controls can still be changed.
        var page = new
        {
            Theme, MinimizeToTrayOnClose, StartAtSignIn, HealthchecksEnabled, HealthchecksBaseUrl,
            SuccessToast, SuccessSound, SuccessEmail, SkippedToast, SkippedSound, SkippedEmail, FailureToast, FailureSound, FailureEmail,
            MailProvider, MailFrom, MailIncludeDetails, MailTo = MailToList.ToList(), MailgunDomain = MailgunDomain.Trim(), MailgunRegion,
            DropboxClientId, OneDriveClientId, GoogleDriveClientId,
        };
        _saves++;
        try
        {
            var secrets = ServiceLocator.Secrets;
            if (keys.Where((value, i) => changed[i] && !string.IsNullOrWhiteSpace(value)).Any()
                && await Task.Run(secrets.Refresh) != VaultState.Unlocked)
            {
                _ = GateKeysThenSaveAsync(silent);
                return;
            }
            await ServiceLocator.Config.UpdateAsync(cfg =>
            {
                cfg.Preferences.Theme = page.Theme;
                cfg.Preferences.MinimizeToTrayOnClose = page.MinimizeToTrayOnClose;
                cfg.Preferences.StartAtSignIn = page.StartAtSignIn;

                cfg.Monitoring.HealthchecksEnabled = page.HealthchecksEnabled;
                cfg.Monitoring.HealthchecksBaseUrl = page.HealthchecksBaseUrl;
                if (!string.IsNullOrWhiteSpace(keys[0]))
                {
                    cfg.Monitoring.HealthchecksApiKeyRef ??= "monitoring:hcApiKey";
                    if (changed[0]) secrets.Set(cfg.Monitoring.HealthchecksApiKeyRef, keys[0]);
                }
                else if (changed[0] || !keysUnknown) cfg.Monitoring.HealthchecksApiKeyRef = null;

                cfg.Notifications.OnSuccess.Toast = page.SuccessToast;
                cfg.Notifications.OnSuccess.Sound = page.SuccessSound;
                cfg.Notifications.OnSuccess.Email = page.SuccessEmail;
                cfg.Notifications.OnSkipped.Toast = page.SkippedToast;
                cfg.Notifications.OnSkipped.Sound = page.SkippedSound;
                cfg.Notifications.OnSkipped.Email = page.SkippedEmail;
                cfg.Notifications.OnFailure.Toast = page.FailureToast;
                cfg.Notifications.OnFailure.Sound = page.FailureSound;
                cfg.Notifications.OnFailure.Email = page.FailureEmail;

                cfg.Mail.Provider = page.MailProvider;
                cfg.Mail.FromAddress = page.MailFrom;
                cfg.Mail.IncludeDetails = page.MailIncludeDetails;
                // Multi-recipient: persist the pill list. Keep the legacy
                // ToAddress in sync (first pill) so older code paths that
                // still read it don't break, but new code reads ToAddresses.
                cfg.Mail.ToAddresses = page.MailTo;
                cfg.Mail.ToAddress = page.MailTo.FirstOrDefault() ?? "";
                // Legacy mail-event toggles are migrated forward into
                // NotificationSettings.OnXxx.Email at load time and
                // never written back — null them so the WhenWritingNull
                // policy strips them from the JSON output.
                cfg.Mail.OnSuccess = null;
                cfg.Mail.OnFailure = null;
                cfg.Mail.OnSkip = null;

                if (!string.IsNullOrWhiteSpace(keys[1]))
                {
                    cfg.Mail.ResendApiKeyRef ??= "mail:resendApiKey";
                    if (changed[1]) secrets.Set(cfg.Mail.ResendApiKeyRef, keys[1]);
                }
                else if (changed[1] || !keysUnknown) cfg.Mail.ResendApiKeyRef = null;
                cfg.Mail.MailgunDomain = page.MailgunDomain;
                cfg.Mail.MailgunRegion = page.MailgunRegion;
                if (!string.IsNullOrWhiteSpace(keys[2]))
                {
                    cfg.Mail.MailgunApiKeyRef ??= "mail:mailgunApiKey";
                    if (changed[2]) secrets.Set(cfg.Mail.MailgunApiKeyRef, keys[2]);
                }
                else if (changed[2] || !keysUnknown) cfg.Mail.MailgunApiKeyRef = null;

                // Clearing a field disconnects that credential. Leave the
                // encrypted value itself alone: another configuration entry
                // may share the reference, and no caller uses an unreferenced key.

                PersistOAuthApp(cfg, secrets, DestinationKind.DropboxAppScoped,
                    page.DropboxClientId, keys[3], "rclone:dropbox:client_secret", changed[3], keysUnknown);
                PersistOAuthApp(cfg, secrets, DestinationKind.OneDrivePersonal,
                    page.OneDriveClientId, keys[4], "rclone:onedrive:client_secret", changed[4], keysUnknown);
                PersistOAuthApp(cfg, secrets, DestinationKind.GoogleDrive,
                    page.GoogleDriveClientId, keys[5], "rclone:googledrive:client_secret", changed[5], keysUnknown);
            });

            // Log a redacted summary so we have a record of what changed
            // without ever writing secret values. Booleans + provider names
            // + presence-of-key are all safe.
            _log.Information(
                "Settings saved: theme={Theme} accent={Accent} healthchecks(enabled={HcEnabled}, hasKey={HasHcKey}, baseUrl={HcUrl}) " +
                "notifications(success=[t={ST},s={SS},e={SE}] skipped=[t={KT},s={KS},e={KE}] failure=[t={FT},s={FS},e={FE}]) " +
                "mail(provider={MailProvider}, from={From}, recipients={ToCount}, " +
                "hasResendKey={HasResendKey}, hasMailgunKey={HasMailgunKey}, mailgunDomain={MgDomain}, mailgunRegion={MgRegion})",
                Theme, Accent, HealthchecksEnabled, !string.IsNullOrWhiteSpace(HealthchecksApiKey), HealthchecksBaseUrl,
                SuccessToast, SuccessSound, SuccessEmail,
                SkippedToast, SkippedSound, SkippedEmail,
                FailureToast, FailureSound, FailureEmail,
                MailProvider, MailFrom, MailToCount,
                !string.IsNullOrWhiteSpace(ResendApiKey), !string.IsNullOrWhiteSpace(MailgunApiKey),
                MailgunDomain, MailgunRegion);
            _savedKeys = keys;
            _keysSaved = changed.Contains(true);
            // Healthchecks on with a key: each backup gets its check (U187).
            if (HealthchecksEnabled) _ = EnsureHealthchecksAsync();
            // A small "Saved" for a moment, wherever the page is scrolled,
            // and a failure's notice goes once a save works (U206).
            SaveStatus = _keyNotSaved;
            if (!_savePageAgain) _keyNotSaved = ""; // One more save right after says it too.
            ShowSaved();
        }
        catch (Exception ex)
        {
            // Persistence can throw on disk-full, file-locked, or
            // DPAPI-protect failures (e.g., user profile being torn
            // down). Surface the error to the user instead of letting
            // the click look like a no-op. Memory state may be partly
            // updated; we deliberately don't try to roll back since
            // ConfigStore.Update has already either committed or
            // failed atomically per its own contract.
            _log.Error(ex, "Settings save failed");
            ShowsSaved = false;
            SaveStatus = Tr.Format("Code_SettingsViewModel_SettingsWerentSavedYourChange", Tr.Shown(ex.Message));
        }
        finally { _saves--; }
    }

    private static Avalonia.Controls.Window? MainWindowOrNull() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime l
            ? l.MainWindow
            : null;

    // External URLs (verified by HTTP probe 2026-04-27):
    //   • https://resend.com/signup        — direct signup form (HTTP 200)
    //   • https://healthchecks.io/         — Healthchecks signs people up
    //     via a modal on the homepage, hooked to the "Sign Up" button
    //     (href="#"). Both /signup/ and /accounts/signup/ return 405,
    //     so the homepage is the only sane destination.

    // ---- Remove Backspace from this computer (U101; macOS and Linux U339) ----

    public bool CanRemoveFromPc => true;
    public bool CanUninstallWinFsp => OperatingSystem.IsWindows();
    public string RemoveFromPcTitle => OperatingSystem.IsWindows() ? Tr.Get("Code_SettingsViewModel_RemoveBackspaceFromThisPC") : Tr.Get("Code_SettingsViewModel_RemoveBackspaceFromThisComputer");
    public string RemoveFromPcButton => OperatingSystem.IsWindows() ? Tr.Get("Code_SettingsViewModel_RemoveFromThisPC") : Tr.Get("Code_SettingsViewModel_RemoveFromThisComputer");
    public string RemoveFromPcHelper => Tr.Get("Code_SettingsViewModel_RemovesTheBackgroundServiceIf");
    public string RemoveFromPcSummary =>
#if WINDOWS
        OperatingSystem.IsWindows() ? Services.Platform.Windows.WindowsPcRemoval.Summary :
#endif
        Services.Platform.Unix.UnixPcRemoval.Summary;
    [ObservableProperty] private bool _alsoUninstallWinFsp;
    [ObservableProperty] private string _removeFromPcStatus = "";
    [ObservableProperty] private bool _removingFromPc;

    [RelayCommand]
    private async Task RemoveFromPc()
    {
        if (RemovingFromPc || SettingsOwner() is not { } owner) return;
        if (!await Views.DestructiveConfirmWindow.ShowConfirmAsync(owner, RemoveFromPcTitle + "?",
                RemoveFromPcSummary, RemoveFromPcButton.TrimEnd('…'), Tr.Get("Code_SettingsViewModel_Keep"))) return;
        RemovingFromPc = true;
        try
        {
            Action<string> progress = text => Avalonia.Threading.Dispatcher.UIThread.Post(() => RemoveFromPcStatus = text);
#if WINDOWS
            if (OperatingSystem.IsWindows())
                await Services.Platform.Windows.WindowsPcRemoval.RunAsync(AppContext.BaseDirectory.TrimEnd('\\'), AlsoUninstallWinFsp,
                    BackgroundBackupViewModel.DefaultSetup(), progress);
            else
#endif
                await Services.Platform.Unix.UnixPcRemoval.RunAsync(Environment.ProcessPath!, BackgroundBackupViewModel.DefaultSetup(), progress);
            RemoveFromPcStatus = Tr.Get("Code_SettingsViewModel_RemovedBackspaceIsQuitting");
            LocalFilesRemoval.StartForgettingLocalFiles();
            App.QuitRequested = true;
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
        }
        catch (OperationCanceledException ex) { RemoveFromPcStatus = ex.Message.Length > 0 ? ex.Message : Tr.Get("Code_SettingsViewModel_CancelledNothingMoreWasRemoved"); }
        catch (Exception ex)
        {
            AppLogger.For<SettingsViewModel>().Warning(ex, "Removing Backspace from this computer did not finish");
            RemoveFromPcStatus = Tr.Format("Code_SettingsViewModel_NotFinishedTryAgainWhat", Tr.Shown(ex.Message));
        }
        finally { RemovingFromPc = false; }
    }

    private static Avalonia.Controls.Window? SettingsOwner()
        => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime l ? l.MainWindow : null;

    [RelayCommand]
    private void OpenResendSignup() => SafeOpen("https://resend.com/signup");

    [RelayCommand]
    private void OpenHealthchecksSignup() => SafeOpen("https://healthchecks.io/");

    private static void SafeOpen(string url)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.For<SettingsViewModel>().Warning(ex, "Open URL failed: {Url}", url);
        }
    }
}

/// <summary>A language in Settings > Appearance (P011): its code (empty: the
/// computer's language) and the name the list shows.</summary>
public sealed record LanguageChoice(string Code, string Name)
{
    public override string ToString() => Name;
}
