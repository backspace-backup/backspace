using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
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

/// <summary>
/// A slim wizard-like editor for a single Destination. Per-kind field visibility
/// is driven by ShowX properties below.
/// </summary>
public sealed partial class DestinationEditorViewModel : ViewModelBase, IDisposable
{
    public Destination Working { get; }

    /// <summary>
    /// True when this editor was opened from the Easy-mode wizard
    /// (onboarding). Hides advanced fields like the Cloud subfolder
    /// (which always auto-fills cleanly), so first-time users aren't
    /// asked to make decisions they shouldn't have to. Set via the
    /// <see cref="DestinationEditorViewModel(Destination, bool, bool)"/>
    /// constructor overload.
    /// </summary>
    public bool SimplifiedMode { get; }
    /// <summary>True iff the Cloud subfolder field should render — i.e.
    /// the user is in Advanced mode and the destination is a cloud
    /// kind. Easy-mode users get the auto-fill path silently.</summary>
    public bool ShowCloudSubfolderField => !SimplifiedMode && Working.NeedsOAuth;
    public bool IsNew { get; }

    [ObservableProperty] private string _name;

    // ---- Options reveal (same pattern as BackupEditor — VM-backed toggle
    // instead of element-name binding, so the ScrollViewer reliably
    // includes the toggle row in its measured content extent). ----
    [ObservableProperty] private bool _isOptionsOpen;
    public string OptionsToggleLabel => IsOptionsOpen ? Tr.Get("Code_DestinationEditor_HideOptions") : Tr.Get("Code_DestinationEditor_ShowOptions");
    partial void OnIsOptionsOpenChanged(bool value) => OnPropertyChanged(nameof(OptionsToggleLabel));

    [RelayCommand] private void ToggleOptions() => IsOptionsOpen = !IsOptionsOpen;

    // ---- validation state (only shown after the user has tried to Save) ----
    [ObservableProperty] private bool _attemptedSave;
    [ObservableProperty] private string? _kindError;
    [ObservableProperty] private string? _nameError;
    [ObservableProperty] private string? _pathError;
    [ObservableProperty] private string? _bucketError;
    /// <summary>A network share without its user name and password while the
    /// background service runs the backups (U171).</summary>
    [ObservableProperty] private string? _networkSignInError;
    [ObservableProperty] private string? _summaryError;
    public bool HasAnyError => !string.IsNullOrEmpty(SummaryError);
    /// <summary>
    /// Selected destination kind. Nullable so new destinations start with
    /// the Type dropdown empty — the old "default to LocalFolder" behavior
    /// silently pushed users into the local-folder branch of the form
    /// before they'd made a choice, which was confusing when they
    /// actually wanted a cloud destination.
    /// </summary>
    [ObservableProperty] private DestinationKind? _kind;
    [ObservableProperty] private string _pathOrSubpath;
    [ObservableProperty] private string? _expectedDriveLetter;
    [ObservableProperty] private string? _expectedVolumeLabel;

    // S3
    [ObservableProperty, NotifyPropertyChangedFor(nameof(S3HttpWarning))] private string? _s3Endpoint;
    /// <summary>Typing http:// is allowed, for a server on one's own network,
    /// and said for what it is (U438).</summary>
    public string? S3HttpWarning => Kind != DestinationKind.S3Compatible || !Destination.IsPlainHttp(S3Endpoint) ? null
        : Tr.Get(Encrypted ? "Code_DestinationEditor_HttpIsntEncryptedPassword" : "Code_DestinationEditor_HttpIsntEncryptedNoPassword");
    [ObservableProperty] private string? _s3Region;
    [ObservableProperty] private string? _s3Bucket;
    [ObservableProperty] private string _s3AccessKeyInput = "";
    [ObservableProperty] private string _s3SecretKeyInput = "";

    /// <summary>Shown at the top when Run now opened this destination to finish
    /// its setup first (U082).</summary>
    [ObservableProperty] private string _setupNotice = "";

    /// <summary>What the person can change here, to tell whether closing
    /// would discard something (U206). Statuses and checks are left out.</summary>
    internal string InputFingerprint() => string.Join("\u001f", new object?[]
    {
        Name, Kind, PathOrSubpath, S3Endpoint, S3Region, S3Bucket, S3AccessKeyInput, S3SecretKeyInput,
        NetworkUsername, NetworkPasswordInput, Encrypted, StoragePasswordInput, OAuthTokenInput, HasOAuthTokenStored,
        ExpectedDriveLetter, ExpectedVolumeLabel,
    });

    // Network
    [ObservableProperty] private string? _networkUsername;
    [ObservableProperty] private string _networkPasswordInput = "";

    // Encryption + OAuth. Default OFF; the RECOMMENDED badge in the
    // editor only fires for cloud / S3 destinations (see
    // ShowEncryptionRecommendedBadge), where the data leaves the user's
    // physical possession.
    [ObservableProperty] private bool _encrypted = false;
    [ObservableProperty] private string _storagePasswordInput = "";
    [ObservableProperty] private string _oAuthTokenInput = "";
    [ObservableProperty] private string _authStatus = "";
    [ObservableProperty] private bool _hasOAuthTokenStored;
    /// <summary>Where the sign-in is (U461); everything below reads it. Only
    /// <see cref="MoveSignIn"/> changes it.</summary>
    public SignInStep SignIn
    {
        get => _signIn;
        private set
        {
            if (!SetProperty(ref _signIn, value)) return;
            OnPropertyChanged(nameof(AuthBusy));
            OnPropertyChanged(nameof(AuthOk));
            OnPropertyChanged(nameof(IsAuthError));
            OnPropertyChanged(nameof(IsAuthVerifying));
            OnPropertyChanged(nameof(IsAuthSuccess));
            OnPropertyChanged(nameof(HasAuthStatus));
            OnSignInChanged(value);
        }
    }
    private SignInStep _signIn;
    public bool AuthBusy => SignIn is SignInStep.SigningIn or SignInStep.Checking;
    /// <summary>The token here was checked, for the service chosen.</summary>
    public bool AuthOk => SignIn == SignInStep.Connected;

    private void MoveSignIn(SignInStep to, string status)
    {
        AuthStatus = status;
        if (SignIn == to) return;
        if (!SignInSteps.Allowed(SignIn, to)) { AppLogger.For<DestinationEditorViewModel>().Warning("The sign-in is {Step}: {Next} is not possible", SignIn, to); return; }
        SignIn = to;
    }

    /// <summary>
    /// True when an auth verification has finished (not in flight) and
    /// failed and there's a status message to surface.
    /// Drives the red-highlight + error-tone styling on the OAuth token
    /// field and its status caption — earlier the failure rendered as
    /// passive grey, which made "Couldn't verify…" look like an info
    /// hint rather than an error the user needs to fix.
    /// </summary>
    public bool IsAuthError => SignIn == SignInStep.Failed && !string.IsNullOrEmpty(AuthStatus);

    /// <summary>
    /// True while a token verification is currently in flight. Drives a
    /// distinct "checking…" callout under the token field so the user
    /// understands the form isn't stuck — Save is disabled until either
    /// AuthOk flips true or the verifier returns an error.
    /// </summary>
    public bool IsAuthVerifying => AuthBusy && !string.IsNullOrEmpty(AuthStatus);

    /// <summary>True when verification finished successfully. Drives the
    /// green "verified" callout under the token field.</summary>
    public bool IsAuthSuccess => AuthOk && !string.IsNullOrEmpty(AuthStatus);

    /// <summary>True iff any of the three auth status callouts (busy,
    /// success, error) should render — keeps the under-field area
    /// blank when there's nothing to say (e.g. user hasn't pasted
    /// anything yet on a brand-new destination).</summary>
    public bool HasAuthStatus => IsAuthVerifying || IsAuthSuccess || IsAuthError;

    /// <summary>Watermark for the token TextBox. For brand-new
    /// destinations this prompts "Paste the token..."; for already-
    /// saved destinations it tells the user the token is on file so
    /// they don't need to re-paste just to edit other fields.</summary>
    public string TokenInputWatermark =>
        _signedInKind is not null && _signedInKind == Kind
            ? Tr.Get("Code_DestinationEditor_TokenOnFilePasteA")
            : Tr.Get("Code_DestinationEditor_PasteTheTokenFromThe");

    /// <summary>Watermark for the storage-password TextBox.
    /// For an already-encrypted destination the field is DISABLED (see
    /// <see cref="StoragePasswordEditable"/>) and we display an
    /// obfuscated placeholder so the user can clearly see that a
    /// password is set without us leaking the real value. For a new
    /// destination we surface the auto-generate hint.</summary>
    public string StoragePasswordWatermark =>
        StoragePasswordIsLocked
            ? "••••••••••••••"
            : StoragePasswordMissing || StoragePasswordRefused ? Tr.Get("Code_DestinationEditor_ThePasswordOfItsBackups") : Tr.Get("Code_DestinationEditor_LeaveBlankToGenerateOne");

    /// <summary>An existing encrypted destination whose password isn't in
    /// the saved passwords on this computer (settings brought back without
    /// them, or saved passwords started over: U355). It must be typed: a new
    /// one would not open the backups already there.</summary>
    public bool StoragePasswordMissing =>
        !IsNew && Encrypted && !string.IsNullOrEmpty(Working.StoragePasswordRef) && !HasStoredStoragePassword();

    /// <summary>The storage's password was changed on another computer that
    /// backs up there, or was mistyped when the destination was added: the
    /// last backup there was refused, its message says to check the password
    /// here, and the box could not be typed in (review, 28 December 2026,
    /// U463). What is typed is saved only once it opens the storage.</summary>
    public bool StoragePasswordRefused => _passwordRefused && Encrypted && !StoragePasswordMissing;
    private readonly bool _passwordRefused;

    /// <summary>The typed password opened the storage: it replaces the saved one.</summary>
    private string? _opensStorage;

    /// <summary>The newest backup to this destination ended with a refused password.</summary>
    private static bool LastBackupWasRefused(Destination destination)
    {
        if (!destination.Encrypted || string.IsNullOrEmpty(destination.StoragePasswordRef)) return false;
        try
        {
            return (ServiceLocator.Config?.Current.Backups ?? [])
                .Where(b => b.Targets.Any(t => t.DestinationId == destination.Id))
                .SelectMany(b => ServiceLocator.Logs.HistoryByBackupIdIfReady(b.Id) ?? [])
                .Where(r => r.Kind == RunKind.Backup)
                .SelectMany(r => r.Cells.Where(c => c.DestinationName == destination.Name && c.Status is BackupRunStatus.Success or BackupRunStatus.Warning or BackupRunStatus.Failed)
                    .Select(c => (r.StartedUtc, Cell: c)))
                .OrderByDescending(x => x.StartedUtc).Select(x => x.Cell).FirstOrDefault()
                is { Status: BackupRunStatus.Failed, LastError: { } error } && error.Contains("wrong password or no key found", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or HistoryUnreadableException) { return false; }
    }

    /// <summary>Whether Save must ask the storage about the typed password first.</summary>
    private bool TypedPasswordReplacesRefused => StoragePasswordRefused && StoragePasswordInput.Length > 0
        && !(ServiceLocator.Secrets.TryGet(Working.StoragePasswordRef!, out var saved) && saved == StoragePasswordInput);

    private bool HasStoredStoragePassword()
    {
        try { return ServiceLocator.Secrets.TryGet(Working.StoragePasswordRef!, out var value) && !string.IsNullOrEmpty(value); }
        catch (Exception) { return true; } // Locked or unreadable: asked for elsewhere, never overwritten here.
    }

    /// <summary>True when this destination already has an encrypted
    /// storage password on file. restic doesn't expose a clean way
    /// to rotate the storage password — the data chunks are encrypted
    /// with a master key, and that master key is itself encrypted with
    /// the user's password; both <c>config</c> and chunks become
    /// unreadable if the stored password no longer matches what was
    /// written at <c>init</c> time. The official path to change a
    /// password is to delete the destination + re-create with a new
    /// password (which loses historical revisions). The UI reflects
    /// this by locking the field rather than offering a setter we
    /// can't honour. -->
    /// </summary>
    public bool StoragePasswordIsLocked =>
        !IsNew && Encrypted && !string.IsNullOrEmpty(Working.StoragePasswordRef) && !_passwordRefused && HasStoredStoragePassword();

    /// <summary>Inverse of <see cref="StoragePasswordIsLocked"/>, bound
    /// to the TextBox's IsEnabled. Separate property so the XAML reads
    /// straightforwardly (`IsEnabled="{Binding StoragePasswordEditable}"`).</summary>
    public bool StoragePasswordEditable => !StoragePasswordIsLocked;

    /// <summary>A password can be made up only for a storage that has none yet.</summary>
    public bool CanGenerateStoragePassword => StoragePasswordEditable && !StoragePasswordMissing && !StoragePasswordRefused;
    /// <summary>"Change password…" needs the saved one.</summary>
    public bool CanChangeStoragePassword => StoragePasswordIsLocked || StoragePasswordRefused;
    public bool ShowsNewPasswordHelp => StoragePasswordEditable && !StoragePasswordRefused;

    partial void OnEncryptedChanged(bool value)
    {
        // Encryption toggle flipping changes the lock predicate.
        OnPropertyChanged(nameof(StoragePasswordIsLocked));
        OnPropertyChanged(nameof(StoragePasswordEditable));
        OnPropertyChanged(nameof(StoragePasswordWatermark));
        OnPropertyChanged(nameof(StoragePasswordRefused));
        OnPropertyChanged(nameof(CanGenerateStoragePassword));
        OnPropertyChanged(nameof(CanChangeStoragePassword));
        OnPropertyChanged(nameof(ShowsNewPasswordHelp));
        OnPropertyChanged(nameof(S3HttpWarning));
    }

    private void OnSignInChanged(SignInStep value)
    {
        // When the user fixes a previously-invalid token (auth flips
        // back to true), clear the validation summary banner so they
        // can see the form is good to save without having to click
        // Save first to dismiss the stale error.
        if (value == SignInStep.Connected && !string.IsNullOrEmpty(SummaryError))
        {
            SummaryError = null;
            OnPropertyChanged(nameof(HasAnyError));
        }
    }
    partial void OnAuthStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsAuthError));
        OnPropertyChanged(nameof(IsAuthVerifying));
        OnPropertyChanged(nameof(IsAuthSuccess));
        OnPropertyChanged(nameof(HasAuthStatus));
    }

    /// <summary>
    /// Short, friendly description of what the OAuth grant will let
    /// Backspace do, shown right next to the Connect button so a
    /// non-technical user reads it before visiting the browser helper.
    /// </summary>
    public string OAuthScopeExplanation => Kind switch
    {
        DestinationKind.DropboxAppScoped =>
            Tr.Get("Code_DestinationEditor_BackspaceWillOnlySeeThe"),
        DestinationKind.DropboxFullAccess =>
            Tr.Get("Code_DestinationEditor_BackspaceWillHaveAccessTo"),
        DestinationKind.OneDrivePersonal =>
            Tr.Get("Code_DestinationEditor_BackspaceCanOnlyAccessIts"),
        DestinationKind.OneDriveBusiness =>
            Tr.Get("Code_DestinationEditor_BackspaceCanOnlyAccessIts2"),
        DestinationKind.GoogleDrive =>
            Tr.Get("Code_DestinationEditor_BackspaceCanOnlyAccessIts3"),
        _ => "",
    };

    public string OAuthConnectButtonText => Kind switch
    {
        DestinationKind.DropboxAppScoped  => Tr.Get("Code_DestinationEditor_ConnectToDropboxAppFolder"),
        DestinationKind.DropboxFullAccess => Tr.Get("Code_DestinationEditor_ConnectToDropboxFullAccess"),
        DestinationKind.OneDrivePersonal  => Tr.Get("Code_DestinationEditor_ConnectToOneDrive"),
        DestinationKind.OneDriveBusiness  => Tr.Get("Code_DestinationEditor_ConnectToOneDriveForBusiness"),
        DestinationKind.GoogleDrive       => Tr.Get("Code_DestinationEditor_ConnectToGoogleDrive"),
        _ => Tr.Get("Code_DestinationEditor_Connect"),
    };

    private CancellationTokenSource? _validationCts;
    private CancellationTokenSource? _oauthCts;
    private readonly string? _originalOneDriveDriveId;
    private readonly string? _originalOneDriveDriveType;
    private readonly string? _originalOneDriveAppFolderId;
    private readonly bool _originalCloudAppFolderOnly;
    private readonly string? _originalCloudAccountId;
    private readonly string? _originalCloudAccountEmail;
    private readonly bool _originalEncrypted;
    private readonly string? _originalPath;
    /// <summary>The service the saved sign-in is for: null for a new destination.</summary>
    private readonly DestinationKind? _signedInKind;
    private readonly DestinationKind _originalKind;
    private string? _cloudSubfolder;
    private static string LegacyCloudConnectionMessage =>
        Tr.Get("Code_DestinationEditor_ThisDestinationUsesAnOlder");
    private bool HasLegacyCloudConnection => Kind is { } kind
        && Services.OAuth.CloudFolderAccess.AppliesTo(kind)
        && !_originalCloudAppFolderOnly && !string.IsNullOrWhiteSpace(Working.OAuthTokenRef);
    internal Services.OAuth.OAuthFlowCoordinator? OAuthFlowOverride { get; set; }
    internal Services.OAuth.OneDriveDiscovery? OneDriveDiscoveryOverride { get; set; }

    /// <summary>Cancels any in-flight OAuth-token probe. Called from
    /// the editor window's Closed handler so a user pasting then
    /// closing doesn't leave the engine binary probing in the background.
    /// Without this, each rapid paste-then-close cycle leaks one
    /// the engine binary + one backspace-dbx-probe-* TEMP folder until the
    /// process eventually finishes.</summary>
    public void Dispose()
    {
        try { _oauthCts?.Cancel(); } catch { }
        try { _validationCts?.Cancel(); _validationCts?.Dispose(); } catch { }
        _validationCts = null;
    }

    public IReadOnlyList<DestinationKind> AvailableKinds { get; } = new[]
    {
        DestinationKind.LocalFolder,
        DestinationKind.ExternalDrive,
        DestinationKind.NetworkShare,
        DestinationKind.DropboxAppScoped,
        // DestinationKind.DropboxFullAccess,  // v1.1
        DestinationKind.OneDrivePersonal,
        DestinationKind.GoogleDrive,
        DestinationKind.S3Compatible,
    };

    // Derived flags for view visibility
    public bool ShowLocalPath => Kind is DestinationKind.LocalFolder or DestinationKind.ExternalDrive;
    public bool ShowNetworkPath => Kind == DestinationKind.NetworkShare;
    public bool ShowNetworkCreds => Kind == DestinationKind.NetworkShare;

    public string NetworkUsernameLabel => BackgroundServiceActive() ? Tr.Get("Code_DestinationEditor_USERNAME") : Tr.Get("Code_DestinationEditor_USERNAMEOPTIONAL");

    /// <summary>Test seam for whether this copy's background service is set up.</summary>
    internal static Func<bool>? BackgroundServiceActiveOverride { get; set; }

    /// <summary>Whether this copy's background service is set up, so it runs
    /// every backup (U171).</summary>
    internal static bool BackgroundServiceActive()
    {
        if (BackgroundServiceActiveOverride is { } active) return active();
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return Services.Platform.Windows.ServiceCommandLineRun.IsActive(AppContext.BaseDirectory.TrimEnd('\\'));
#endif
        return false;
    }
    /// <summary>Says a password is already saved; leaving the box empty keeps it.</summary>
    public string NetworkPasswordWatermark => string.IsNullOrEmpty(Working.NetworkPasswordRef) ? "" : Tr.Get("Code_DestinationEditor_SavedTypeToReplace");
    /// <summary>
    /// Expected-drive-letter + expected-volume-label only meaningfully
    /// apply to ExternalDrive destinations — a removable drive can land
    /// on a different mount letter between sessions, so the run-time
    /// guard ("is the expected volume actually mounted?") is what
    /// distinguishes "drive disconnected → skip" from "drive
    /// disconnected → fail". For a LocalFolder on an internal disk
    /// the letter is fixed by the OS and the guard adds friction
    /// without value. Previously the section showed for both kinds.
    /// </summary>
    public bool ShowVolumeMatch => Kind == DestinationKind.ExternalDrive;

    /// <summary>The full folder path, for a folder on this PC; an external
    /// drive has its drive first, then <see cref="DriveFolder"/> (U273).</summary>
    public bool ShowFolderPath => Kind == DestinationKind.LocalFolder;

    // ---- External drive: the drive first, then the folder on it (U273) ----
    // Owner, 28 November 2026: "I don't want to have to enter a letter but in
    // Folder Path I need to enter the subpath ... It should put the drive name
    // and letter first. then a path that always start with the letter. And
    // refuse if the user selects in Browse a path that doesn't start with that
    // letter (if a letter was entered)." The saved path keeps a drive root,
    // as before: the drive's letter when one is set, otherwise the root the
    // folder was picked or saved on (the drive is found by its name at run
    // time and the root replaced, ResticUriResolver).

    /// <summary>The folder on the external drive, without the drive: e.g.
    /// "Backup\Backspace\local_dropbox".</summary>
    [ObservableProperty] private string _driveFolder = "";
    private string? _driveRoot;
    private bool _syncingDrivePath;

    /// <summary>What the folder starts with: the letter's root ("M:\") when
    /// a letter is set, otherwise "\": whatever letter the drive gets.
    /// On macOS and Linux, the folder the drive is mounted at (U341).</summary>
    public string DriveRootLabel => UsesDriveLetters ? LetterRoot() ?? "\\" : StorageRoot();

    /// <summary>Drives have letters on Windows only; on macOS and Linux a
    /// drive is known by its name (U341).</summary>
    public static bool UsesDriveLetters => OperatingSystem.IsWindows();
    public static string VolumeMatchHelp => UsesDriveLetters
        ? Tr.Get("Code_DestinationEditor_HowBackspaceRecognisesThisDrive")
        : OperatingSystem.IsMacOS()
            ? Tr.Get("Code_DestinationEditor_HowBackspaceRecognisesThisDrive2")
            : Tr.Get("Code_DestinationEditor_HowBackspaceRecognisesThisDrive3");

    /// <summary>"M:\" for a letter typed as m, M:, M:\ or M; null without one.</summary>
    private string? LetterRoot()
    {
        if (!UsesDriveLetters) return null;
        var l = (ExpectedDriveLetter ?? "").Trim().TrimEnd('\\', '/').TrimEnd(':');
        return l.Length == 1 && char.IsAsciiLetter(l[0]) ? char.ToUpperInvariant(l[0]) + ":\\" : null;
    }

    /// <summary>The drive root the saved path starts with.</summary>
    private string StorageRoot()
    {
        if (!UsesDriveLetters)
            return string.IsNullOrWhiteSpace(ExpectedVolumeLabel)
                ? _driveRoot ?? "/"
                : Services.Platform.Unix.UnixDrives.Root(ExpectedVolumeLabel) ?? Services.Platform.Unix.UnixDrives.DefaultRoot(ExpectedVolumeLabel);
        if (LetterRoot() is { } letter) return letter;
        if (_driveRoot is { Length: > 0 } root) return root;
        if (!string.IsNullOrWhiteSpace(ExpectedVolumeLabel)
            && VolumeDetector.Check(null, ExpectedVolumeLabel.Trim()) is { Verdict: VolumeDetector.Verdict.Mounted, MountedRoot: { } mounted })
            return mounted.TrimEnd('\\', '/') + "\\";
        return "C:\\";
    }

    private static (string? Root, string Folder) SplitDrivePath(string? path)
    {
        var p = (path ?? "").Trim();
        if (!UsesDriveLetters)
        {
            var (root, _, folder) = Services.Platform.Unix.UnixDrives.Split(p);
            return (root, folder);
        }
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':')
            return (char.ToUpperInvariant(p[0]) + ":\\", p[2..].TrimStart('\\', '/').TrimEnd('\\', '/'));
        return (null, p.TrimStart('\\', '/').TrimEnd('\\', '/'));
    }

    partial void OnDriveFolderChanged(string value)
    {
        if (_syncingDrivePath || Kind != DestinationKind.ExternalDrive) return;
        // A full path typed or pasted here: keep the folder, check the drive.
        if (FolderOnAnotherDrive() is { } refused) { PathError = refused; return; }
        SyncPathFromDrive();
    }

    /// <summary>The folder box names another drive than the letter or the name set: the
    /// folder is not taken until one of them changes (U463: Save kept the
    /// folder from before, or saved "X:\Y:\Backup").</summary>
    private string? FolderOnAnotherDrive()
    {
        if (SplitDrivePath(DriveFolder).Root is not { } root) return null;
        return LetterRoot() is { } letter && !string.Equals(letter, root, StringComparison.OrdinalIgnoreCase)
            ? Tr.Format("Code_DestinationEditor_ThisFolderIsOnBut", root.TrimEnd('\\'), letter.TrimEnd('\\'), letter.TrimEnd('\\'))
            : NamedOtherwise(root);
    }

    private void SyncPathFromDrive()
    {
        if (Kind != DestinationKind.ExternalDrive || FolderOnAnotherDrive() is not null) return;
        _syncingDrivePath = true;
        try
        {
            // The drive goes before the box, not in it.
            if (SplitDrivePath(DriveFolder) is { Root: { } root } typed) (_driveRoot, DriveFolder) = (root, typed.Folder);
            PathOrSubpath = string.IsNullOrWhiteSpace(DriveFolder) ? "" : StorageRoot() + DriveFolder.Trim().Trim('\\', '/');
        }
        finally { _syncingDrivePath = false; }
    }

    private void SyncDriveFromPath(string? path)
    {
        if (_syncingDrivePath) return;
        var (root, folder) = SplitDrivePath(path);
        if (root is not null) _driveRoot = root;
        _syncingDrivePath = true;
        try { DriveFolder = folder; } finally { _syncingDrivePath = false; }
    }

    /// <summary>
    /// Title of the folder-picker card. Reads "Folder on the external
    /// drive" for ExternalDrive kind (drives the user toward picking
    /// a path on the removable medium) and "Folder on this PC" for
    /// LocalFolder. Re-evaluated on every Kind change.
    /// </summary>
    public string LocalPathSectionTitle => Kind == DestinationKind.ExternalDrive
        ? Tr.Get("Code_DestinationEditor_FolderOnTheExternalDrive")
        : Tr.Get("Code_DestinationEditor_FolderOnThisPC");
    public bool ShowCloudSubpath => Kind is DestinationKind.DropboxAppScoped
        or DestinationKind.DropboxFullAccess
        or DestinationKind.OneDrivePersonal
        or DestinationKind.OneDriveBusiness
        or DestinationKind.GoogleDrive;
    public bool ShowOAuth => Working.NeedsOAuth;
    public bool ShowS3 => Kind == DestinationKind.S3Compatible;
    /// <summary>What Options holds for this kind, shown beside its toggle.</summary>
    public string OptionsHint => ShowS3 ? Tr.Get("Code_DestinationEditor_NameRegionBucketPrefix") : Tr.Get("Code_DestinationEditor_Name");

    /// <summary>
    /// Cloud / S3 destinations send data outside the user's physical
    /// possession, so encryption is genuinely valuable there. Local /
    /// external / network destinations sit inside the user's home or LAN,
    /// where the privacy gain is smaller and the "lose the password →
    /// lose the data" risk usually wins. The badge nudges only where it
    /// actually matters.
    /// </summary>
    public bool ShowEncryptionRecommendedBadge =>
        Working.NeedsOAuth || Kind == DestinationKind.S3Compatible;

    public string? CompleteResult { get; private set; }  // set by Save

    /// <summary>If we auto-generated a storage password during Save,
    /// the plaintext goes here so the calling window can present a
    /// "back this up — we'll never show it again" dialog. Null means
    /// either the user supplied their own password or no encryption.</summary>
    public string? GeneratedStoragePassword { get; private set; }

    public DestinationEditorViewModel(Destination working, bool isNew)
        : this(working, isNew, simplifiedMode: false) { }

    private static readonly System.Text.Json.JsonSerializerOptions CopyJson = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    /// <summary>A separate copy of every saved field of <paramref name="d"/>.</summary>
    internal static Destination CopyOf(Destination d)
        => System.Text.Json.JsonSerializer.Deserialize<Destination>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(d, CopyJson), CopyJson)!;

    public DestinationEditorViewModel(Destination working, bool isNew, bool simplifiedMode)
    {
        // An existing destination is edited as a copy, so closing without
        // saving leaves the saved one as it was (U146: the backup card passed
        // the live settings object, and a cancelled change from Dropbox to
        // Google Drive stayed, ready to be written by the next save). The
        // caller stores the returned copy on Save.
        Working = isNew ? working : CopyOf(working);
        working = Working;
        _originalOneDriveDriveId = working.OneDriveDriveId;
        _originalOneDriveDriveType = working.OneDriveDriveType;
        _originalOneDriveAppFolderId = working.OneDriveAppFolderId;
        _originalCloudAppFolderOnly = working.CloudAppFolderOnly;
        _originalCloudAccountId = working.CloudAccountId;
        _originalCloudAccountEmail = working.CloudAccountEmail;
        IsNew = isNew;
        _passwordRefused = !isNew && LastBackupWasRefused(working);
        SimplifiedMode = simplifiedMode;
        _name = working.Name;
        // Show the Type dropdown empty for brand-new destinations; for
        // existing ones, pre-select whatever the user chose last time.
        _kind = isNew && working.Kind == 0 ? null : working.Kind;
        _pathOrSubpath = working.PathOrSubpath;
        _expectedDriveLetter = working.ExpectedDriveLetter;
        _expectedVolumeLabel = working.ExpectedVolumeLabel;
        if (working.Kind == DestinationKind.ExternalDrive)
        {
            var (root, folder) = SplitDrivePath(working.PathOrSubpath);
            _driveRoot = root;
            _driveFolder = folder;
            // A name Backspace made in the old form ("External - …\Backspace\x")
            // is not the owner's: left blank, the new suggestion is saved (U276).
            if (!string.IsNullOrEmpty(working.PathOrSubpath)
                && string.Equals(_name?.Trim(), NameGenerator.ForDestination(DestinationKind.LocalFolder, working.PathOrSubpath, null, _ => false)
                    .Replace("Local - ", "External - "), StringComparison.Ordinal))
                _name = "";
        }
        // Saved with http:// before 1.26, it connects over https: shown so.
        _s3Endpoint = Destination.IsPlainHttp(working.S3Endpoint) && !working.S3PlainHttp ? Destination.Https + working.S3Address : working.S3Endpoint;
        _s3Region = working.S3Region;
        _s3Bucket = working.S3Bucket;
        _networkUsername = working.NetworkUsername;
        _encrypted = _originalEncrypted = working.Encrypted;
        _originalPath = working.PathOrSubpath?.Trim();
        _originalKind = working.Kind;
        _hasOAuthTokenStored = !string.IsNullOrEmpty(working.OAuthTokenRef);
        // For an already-validated existing token, treat the editor's
        // initial state as healthy — the user hasn't typed anything new
        // yet, so flagging IsAuthError red on open looks like an
        // accusation. Only flip to error if the user actually pastes a
        // new token AND validation fails.
        _signedInKind = working.LastTokenValidatedUtc is not null ? working.Kind : null;
        SignIn = working.LastTokenValidatedUtc is not null ? SignInStep.Connected : SignInStep.None;
        _authStatus = working.LastTokenValidatedUtc is DateTime d
            ? Tr.Format("Code_DestinationEditor_SavedLastValidated", d.ToLocalTime())
            : "";
        if (HasLegacyCloudConnection)
        {
            SignIn = SignInStep.Failed;
            _authStatus = LegacyCloudConnectionMessage;
        }
    }

    partial void OnKindChanged(DestinationKind? oldValue, DestinationKind? newValue)
    {
        // A sign-in is for one service (U461): it stayed Connected after
        // another was chosen, and Save gave it the other's sign-in.
        if (oldValue != newValue && (SignIn != SignInStep.None || newValue is not null && newValue == _signedInKind))
        {
            try { _oauthCts?.Cancel(); } catch { }
            if (OAuthTokenInput.Length > 0) OAuthTokenInput = "";
            if (HasLegacyCloudConnection) MoveSignIn(SignInStep.Failed, LegacyCloudConnectionMessage);
            else if (newValue is not null && newValue == _signedInKind)
            {
                AuthStatus = Tr.Format("Code_DestinationEditor_SavedLastValidated", Working.LastTokenValidatedUtc!.Value.ToLocalTime());
                SignIn = SignInStep.Connected; // As when the editor opened: checked then.
            }
            else MoveSignIn(SignInStep.None, "");
        }
        var value = newValue;
        // The subfolder Backspace filled in for a cloud is no folder of this PC.
        if (newValue is DestinationKind.LocalFolder or DestinationKind.ExternalDrive or DestinationKind.NetworkShare
            && PathOrSubpath == $"backspace-{Working.Id[..Math.Min(8, Working.Id.Length)]}") (_cloudSubfolder, PathOrSubpath) = (PathOrSubpath, "");
        // Back to a cloud: the one it had, where its backups are.
        else if (newValue is not (null or DestinationKind.LocalFolder or DestinationKind.ExternalDrive or DestinationKind.NetworkShare)
            && _cloudSubfolder is { } had && string.IsNullOrWhiteSpace(PathOrSubpath)) PathOrSubpath = had;
        // Persist onto Working so NeedsOAuth / BuildStorageUrl etc. pick
        // it up. When the user clears the selection we leave Working.Kind
        // alone (it can't take null) — the Save path refuses if Kind is
        // null at save time anyway.
        if (value is DestinationKind k) Working.Kind = k;

        OnPropertyChanged(nameof(ShowLocalPath));
        OnPropertyChanged(nameof(ShowNetworkPath));
        OnPropertyChanged(nameof(ShowNetworkCreds));
        OnPropertyChanged(nameof(ShowVolumeMatch));
        OnPropertyChanged(nameof(ShowFolderPath));
        OnPropertyChanged(nameof(LocalPathSectionTitle));
        if (value == DestinationKind.ExternalDrive) SyncDriveFromPath(PathOrSubpath);
        OnPropertyChanged(nameof(ShowCloudSubpath));
        OnPropertyChanged(nameof(ShowOAuth));
        OnPropertyChanged(nameof(ShowS3));
        OnPropertyChanged(nameof(S3HttpWarning));
        OnPropertyChanged(nameof(OptionsHint));
        OnPropertyChanged(nameof(ShowCloudSubfolderField));
        OnPropertyChanged(nameof(ShowEncryptionRecommendedBadge));
        OnPropertyChanged(nameof(OAuthScopeExplanation));
        OnPropertyChanged(nameof(OAuthConnectButtonText));
        OnPropertyChanged(nameof(TokenInputWatermark));
        OnPropertyChanged(nameof(ShowLocateMovedRepository));
        RefreshSuggestedName();
        // Switching to ExternalDrive on a destination that already
        // has a path (e.g. user originally picked LocalFolder, then
        // realises it's actually a removable drive) should run the
        // same prefill we'd do on a fresh folder pick — so the
        // user lands on populated drive-letter + volume-label
        // fields without having to re-pick the folder. Only fires
        // when fields are still blank (TryPrefillVolumeFromPath
        // doesn't overwrite).
        if (value == DestinationKind.ExternalDrive
            && !string.IsNullOrWhiteSpace(PathOrSubpath))
        {
            TryPrefillVolumeFromPath(PathOrSubpath);
        }
        if (AttemptedSave) RevalidateField(nameof(Kind));
    }

    partial void OnNameChanged(string value) { if (AttemptedSave) RevalidateField(nameof(Name)); }
    partial void OnPathOrSubpathChanged(string value)
    {
        if (Kind == DestinationKind.ExternalDrive) SyncDriveFromPath(value);
        RefreshSuggestedName();
        // Show/hide of the ExpectedDriveLetter + ExpectedVolumeLabel
        // section is gated on a non-empty path so the picker reads as
        // "pick the folder first, then we'll show what we'd expect to
        // see when this drive is mounted".
        OnPropertyChanged(nameof(ShowVolumeMatch));
        // Pre-fill ExpectedDriveLetter + ExpectedVolumeLabel from the
        // picked path's volume so the user has a sensible default to
        // confirm rather than having to look the values up. Only
        // overwrites blank fields — if the user already typed something
        // (or the loaded destination has its own values) we leave them
        // alone. Only runs for ExternalDrive — see ShowVolumeMatch.
        if (Kind == DestinationKind.ExternalDrive
            && !string.IsNullOrWhiteSpace(value))
        {
            TryPrefillVolumeFromPath(value);
        }
        if (AttemptedSave) RevalidateField(nameof(PathOrSubpath));
    }

    /// <summary>What the drive name and letter mean together, in one line (U116).</summary>
    public string VolumeMatchSummary
    {
        get
        {
            var label = ExpectedVolumeLabel?.Trim();
            if (!UsesDriveLetters)
                return string.IsNullOrEmpty(label) ? Tr.Get("Code_DestinationEditor_AddTheDrivesNameSo")
                    : Tr.Format("Code_DestinationEditor_BacksUpToTheDrive", label);
            var letter = string.IsNullOrWhiteSpace(ExpectedDriveLetter) ? null : ExpectedDriveLetter.Trim().TrimEnd('\\', ':').ToUpperInvariant() + ":";
            return (string.IsNullOrEmpty(label), letter is null) switch
            {
                (false, true) => Tr.Format("Code_DestinationEditor_BacksUpToTheDrive2", label),
                (false, false) => Tr.Format("Code_DestinationEditor_BacksUpOnlyWhenThe", letter, label),
                (true, false) => Tr.Format("Code_DestinationEditor_BacksUpToWhateverDrive", letter),
                _ => Tr.Get("Code_DestinationEditor_AddTheDrivesNameSo"),
            };
        }
    }

    partial void OnExpectedVolumeLabelChanged(string? value)
    {
        OnPropertyChanged(nameof(VolumeMatchSummary));
        RefreshSuggestedName();
        if (!string.IsNullOrWhiteSpace(value)) DriveHasNoName = false;
        // The drive's folder follows its name on macOS and Linux (U341).
        if (!UsesDriveLetters && Kind == DestinationKind.ExternalDrive)
        {
            OnPropertyChanged(nameof(DriveRootLabel));
            SyncPathFromDrive();
        }
    }
    partial void OnExpectedDriveLetterChanged(string? value)
    {
        OnPropertyChanged(nameof(VolumeMatchSummary));
        OnPropertyChanged(nameof(DriveRootLabel));
        if (Kind == DestinationKind.ExternalDrive) SyncPathFromDrive();
        RefreshSuggestedName();
    }

    /// <summary>An external drive's name as Windows shows a path on a named
    /// drive (U276, owner 28 November 2026: "If both volume name and drive
    /// letter are specified it should refer to the drive like windows does
    /// C:\... (My Passport). If no drive letter specified why not just \ as
    /// the root?"): "M:\Backup\x (My Passport)", "\Backup\x (My Passport)".</summary>
    internal string ExternalDriveIdentifier()
    {
        var label = ExpectedVolumeLabel?.Trim();
        var path = DriveRootLabel + DriveFolder.Trim().Trim('\\', '/');
        return string.IsNullOrEmpty(label) ? path : $"{path} ({label})";
    }

    /// <summary>The picked folder's drive has no volume label (U116): only
    /// its letter can identify it, so the editor fills that in and says how
    /// to name the drive.</summary>
    [ObservableProperty] private bool _driveHasNoName;

    /// <summary>A drive's volume label ("" when it has none), or null while
    /// it isn't ready. Tests stand in a drive without a name.</summary>
    internal static Func<string, string?> VolumeLabelReader = root =>
    {
        // macOS and Linux: the folder the drive is mounted at is its name (U341).
        if (!UsesDriveLetters) return Services.Platform.Unix.UnixDrives.Split(root).Name;
        var drive = new System.IO.DriveInfo(root);
        return drive.IsReady ? drive.VolumeLabel : null;
    };

    /// <summary>
    /// Pre-fill <see cref="ExpectedVolumeLabel"/> from the chosen
    /// path's drive label so the user only confirms. Best-effort —
    /// IO exceptions (drive vanishing mid-read, label unavailable
    /// on the filesystem) are swallowed; the user can type a label
    /// manually if the auto-fill fails. Won't overwrite a label
    /// the user has already filled in. The letter is filled in only
    /// for a drive without a name: a letter can shuffle between USB
    /// sessions, so the name is the reliable identity when there is one.
    /// </summary>
    private void TryPrefillVolumeFromPath(string path)
    {
        try
        {
            var root = UsesDriveLetters ? System.IO.Path.GetPathRoot(path) : SplitDrivePath(path).Root;
            if (string.IsNullOrEmpty(root)) return;
            // UNC paths (\\server\share) aren't volumes with labels.
            if (root.StartsWith(@"\\")) return;

            try
            {
                if (VolumeLabelReader(root) is not { } label) return;
                DriveHasNoName = string.IsNullOrWhiteSpace(label);
                if (!DriveHasNoName && string.IsNullOrWhiteSpace(ExpectedVolumeLabel))
                    ExpectedVolumeLabel = label;
                // Without a name or a letter nothing would be checked at all.
                if (DriveHasNoName && string.IsNullOrWhiteSpace(ExpectedVolumeLabel) && string.IsNullOrWhiteSpace(ExpectedDriveLetter))
                    ExpectedDriveLetter = root.TrimEnd('\\');
            }
            catch { /* drive not ready / label unavailable — leave blank */ }
        }
        catch { /* defensive — any IO error leaves the field untouched */ }
    }
    partial void OnS3BucketChanged(string? value)
    {
        RefreshSuggestedName();
        if (AttemptedSave) RevalidateField(nameof(S3Bucket));
    }

    /// <summary>
    /// Computed friendly default name shown as Watermark on the Name
    /// input. As the user picks a Type and fills in identifying fields,
    /// this updates live so they can see what the auto-name will look
    /// like if they leave Name blank.
    /// </summary>
    public string SuggestedName
    {
        get
        {
            if (Kind is null) return "";
            var subfolder = ShowCloudSubpath ? PathOrSubpath : null;
            var identifier = Kind switch
            {
                DestinationKind.ExternalDrive => ExternalDriveIdentifier(),
                DestinationKind.LocalFolder
                    => PathOrSubpath,
                DestinationKind.NetworkShare
                    => PathOrSubpath,
                DestinationKind.S3Compatible
                    => S3Bucket,
                _ => null, // cloud: identifier is the account, which we don't know yet
            };
            return NameGenerator.ForDestination(
                Kind.Value, identifier, subfolder,
                _ => false /* don't collision-check the suggestion preview */);
        }
    }

    private void RefreshSuggestedName() => OnPropertyChanged(nameof(SuggestedName));

    /// <summary>
    /// Coerce a free-form string into a restic-safe cloud subpath
    /// segment. Cloud subpaths form part of a path on the remote side
    /// (Dropbox folder name, OneDrive path component, etc.); strict
    /// safe-character set avoids URL-encoding surprises and keeps the
    /// remote layout readable. Idempotent for already-safe input.
    /// </summary>
    private static string SanitizeSubpath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "backspace-storage";
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.')
                sb.Append(ch);
            else if (char.IsWhiteSpace(ch))
                sb.Append('-');
            // Other characters (slashes, colons, brackets) silently
            // dropped — they would either confuse the remote API or
            // create unintended subdirectories.
        }
        var result = sb.ToString().Trim('-', '_', '.');
        return result.Length == 0 ? "backspace-storage" : result;
    }

    /// <summary>
    /// Folder picker for local / external destinations. Network share
    /// (UNC) paths don't go through this — Windows' folder picker doesn't
    /// offer a good way to type one in anyway, and the UI there has its
    /// own text input for `\\server\share\path`.
    /// </summary>
    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        var owner = MainWindowOrNull();
        if (owner is null) return;
        var picks = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Kind == DestinationKind.ExternalDrive
                ? Tr.Get("Code_DestinationEditor_PickAFolderOnThe")
                : Tr.Get("Code_DestinationEditor_PickTheDestinationFolder"),
            AllowMultiple = false,
            SuggestedStartLocation = await TryStartAtAsync(owner, PathOrSubpath),
        });
        if (picks?.Count > 0)
        {
            var p = picks[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(p)) return;
            if (Kind == DestinationKind.ExternalDrive && PickedOnAnotherDrive(p) is { } refused)
            {
                PathError = refused;
                return;
            }
            PathError = null;
            PathOrSubpath = p;
        }
    }

    /// <summary>Why a folder picked for an external drive is refused: it is
    /// on another letter than the one set, or on a drive with another name
    /// than the one set (U273). Null when it fits.</summary>
    internal string? PickedOnAnotherDrive(string path)
    {
        var (root, _) = SplitDrivePath(path);
        if (root is null) return UsesDriveLetters ? Tr.Get("Code_DestinationEditor_PickAFolderOnA")
            : OperatingSystem.IsMacOS() ? Tr.Get("Code_DestinationEditor_PickAFolderOnAn") : Tr.Get("Code_DestinationEditor_PickAFolderOnAn2");
        if (LetterRoot() is { } letter && !string.Equals(letter, root, StringComparison.OrdinalIgnoreCase))
            return Tr.Format("Code_DestinationEditor_ThisFolderIsOnBut2", root.TrimEnd('\\'), letter.TrimEnd('\\'), letter.TrimEnd('\\'));
        return NamedOtherwise(root);
    }

    /// <summary>The drive connected there has another name than the one set.</summary>
    private string? NamedOtherwise(string root)
    {
        var label = ExpectedVolumeLabel?.Trim();
        if (!string.IsNullOrEmpty(label))
        {
            string? found = null;
            try { found = VolumeLabelReader(root); } catch { }
            if (found is not null && !string.Equals(found.Trim(), label, StringComparison.OrdinalIgnoreCase))
                return found.Length == 0
                    ? Tr.Format("Code_DestinationEditor_ThisFolderIsOnA", label, label)
                    : Tr.Format("Code_DestinationEditor_ThisFolderIsOnThe", found, label, label);
        }
        return null;
    }

    /// <summary>
    /// True iff this destination kind supports the "Locate moved
    /// repository" affordance: local-like kinds where the user is
    /// expected to have moved their backup folder on disk and now
    /// needs to repoint Backspace at the new path. Cloud destinations
    /// (Dropbox / OneDrive / GoogleDrive / S3) don't get the button —
    /// they have a Subpath field the user can edit directly, which
    /// is functionally the same thing through a different surface.
    /// </summary>
    public bool ShowLocateMovedRepository =>
        !IsNew
        && (Kind == DestinationKind.LocalFolder
            || Kind == DestinationKind.ExternalDrive
            || Kind == DestinationKind.NetworkShare);

    /// <summary>
    /// "Locate moved repository" handler. The user moved their
    /// backup folder on disk (rename, drive remap, reorganisation)
    /// and now needs to tell Backspace where it landed. Flow:
    ///   1. Open a folder picker pointing at the current path.
    ///   2. Inspect the chosen folder with <see cref="ResticRepoLayout.Inspect"/>:
    ///      • ValidRestic       → confirm access succeeded and ask before changing the path.
    ///      • EmptyOrUnrelated  → confirm "Start fresh? old backup may still linger at the previous URI".
    ///      • Partial / Missing / failed verification → refuse with an explanation.
    ///   3. On accept, update <see cref="PathOrSubpath"/>; the engine's
    ///      next backup sees the new location (KnownRepositories.Knows compares it)
    ///      and opens or creates the repository there.
    ///
    /// The flow is destination-kind, encryption status, and storage
    /// password preserving — only the Uri / Env / Path move. State
    /// that explicitly in the dialog so the user understands what's
    /// NOT being changed.
    /// </summary>
    [RelayCommand]
    private async Task LocateMovedRepositoryAsync()
    {
        var owner = MainWindowOrNull();
        if (owner is null) return;
        if (!ShowLocateMovedRepository) return;
        if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_DestinationEditor_BackspaceChecksTheMovedBackup"))) return;

        var picks = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Tr.Get("Code_DestinationEditor_LocateTheMovedBackupRepository"),
            AllowMultiple = false,
            SuggestedStartLocation = await TryStartAtAsync(owner, PathOrSubpath),
        });
        if (picks is null || picks.Count == 0) return;
        var newPath = picks[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(newPath)) return;

        await LocateRepositoryAtPathAsync(owner, newPath);
    }

    /// <summary>The located folder becomes the destination's. On an external
    /// drive moved to another drive, that drive's name (and letter, when one
    /// is required) are taken too, or its backups would wait for the old one (U274).</summary>
    private void UseLocatedPath(string newPath)
    {
        if (Kind == DestinationKind.ExternalDrive && SplitDrivePath(newPath).Root is { } root)
        {
            if (LetterRoot() is { } letter && !string.Equals(letter, root, StringComparison.OrdinalIgnoreCase))
                ExpectedDriveLetter = root.TrimEnd('\\');
            string? found = null;
            try { found = VolumeLabelReader(root); } catch { }
            if (!string.IsNullOrWhiteSpace(found)) ExpectedVolumeLabel = found.Trim();
        }
        PathOrSubpath = newPath;
    }

    // Shared by the native picker and the real-repository scenario. The
    // scenario supplies the chosen path; validation and dialogs are unchanged.
    internal async Task LocateRepositoryAtPathAsync(Avalonia.Controls.Window owner, string newPath)
    {
        if (!ShowLocateMovedRepository || string.IsNullOrWhiteSpace(newPath)) return;

        // No-op fast path: user picked the path that's already
        // configured. Save them a confirmation round-trip.
        if (string.Equals(newPath, PathOrSubpath?.Trim(), DownloadsRelocation.PathComparison))
            return;

        // Ask Restic to verify access. A matching password alone cannot
        // identify the previous repository, so the dialog says that explicitly.
        var password = string.IsNullOrEmpty(Working.StoragePasswordRef)
            ? ""
            : (ServiceLocator.Secrets.TryGet(Working.StoragePasswordRef!, out var p) ? p : "");
        // CancellationToken.None is acceptable here because the probe
        // has its own 10s wall-clock deadline; closing the editor
        // mid-probe waits at most 10s before the restic spawn exits.
        // If users complain about UI sluggishness on a slow restic
        // spawn, plumb a per-command CTS through the VM (see
        // _oauthProbeCts for the pattern); the LOW-severity finding
        // in the round-3 review tracked this as a follow-up.
        var verdict = await ResticRepoLayout.InspectWithDecryptionAsync(
            newPath, password, Services.AppPaths.ResticBinary, CancellationToken.None);
        switch (verdict)
        {
            case ResticRepoLayout.Verdict.ValidRestic:
            {
                var ok = await Views.DestructiveConfirmWindow.ShowConfirmAsync(
                    owner,
                    title: Tr.Get("Code_DestinationEditor_UseThisRepository"),
                    subtitle:
                        Tr.Format("Code_DestinationEditor_BackspaceCanOpenTheRepository", newPath),
                    confirmLabel: Tr.Get("Code_DestinationEditor_UseThisRepository2"),
                    cancelLabel: Tr.Get("Code_DestinationEditor_Cancel"));
                if (ok) UseLocatedPath(newPath);
                return;
            }

            case ResticRepoLayout.Verdict.DifferentRepoOrWrongPassword:
            {
                await Views.DestructiveConfirmWindow.ShowInfoAsync(
                    owner,
                    title: Tr.Get("Code_DestinationEditor_DifferentRepositoryCantUseThis"),
                    subtitle:
                        Tr.Format("Code_DestinationEditor_TheFolderAtLooksLike", newPath));
                return;
            }

            case ResticRepoLayout.Verdict.VerificationUnavailable:
            {
                await Views.DestructiveConfirmWindow.ShowInfoAsync(owner,
                    title: Tr.Get("Code_DestinationEditor_CouldntVerifyThisRepository"),
                    subtitle: Tr.Get("Code_DestinationEditor_BackspaceCouldNotOpenAnd"));
                return;
            }

            case ResticRepoLayout.Verdict.EmptyOrUnrelated:
            {
                var ok = await Views.DestructiveConfirmWindow.ShowConfirmAsync(
                    owner,
                    title: Tr.Get("Code_DestinationEditor_StartFreshHere"),
                    subtitle:
                        Tr.Format("Code_DestinationEditor_TheFolderYouPickedDoesnt", newPath, PathOrSubpath),
                    confirmLabel: Tr.Get("Code_DestinationEditor_StartFresh"),
                    cancelLabel: Tr.Get("Code_DestinationEditor_Cancel"));
                if (ok) UseLocatedPath(newPath);
                return;
            }

            case ResticRepoLayout.Verdict.Partial:
            {
                await Views.DestructiveConfirmWindow.ShowInfoAsync(
                    owner,
                    title: Tr.Get("Code_DestinationEditor_CantUseThisFolder"),
                    subtitle:
                        Tr.Format("Code_DestinationEditor_TheFolderAtContainsSome", newPath));
                return;
            }

            case ResticRepoLayout.Verdict.PathMissing:
            default:
            {
                await Views.DestructiveConfirmWindow.ShowInfoAsync(
                    owner,
                    title: Tr.Get("Code_DestinationEditor_FolderNotFound"),
                    subtitle:
                        Tr.Format("Code_DestinationEditor_BackspaceCouldntOpenThisShouldnt", newPath));
                return;
            }
        }
    }

    private static async Task<IStorageFolder?> TryStartAtAsync(Avalonia.Controls.Window owner, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return await owner.StorageProvider.TryGetFolderFromPathAsync(path); }
        catch { return null; }
    }

    private static Avalonia.Controls.Window? MainWindowOrNull() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime l
            ? l.MainWindow
            : null;

    /// <summary>
    /// "Connect" button handler. Drives the in-app OAuth dance:
    /// opens the user's browser to the provider's consent screen,
    /// listens on a loopback callback, exchanges the returned code
    /// for an rclone-format token, and drops the result into
    /// <see cref="OAuthTokenInput"/> — which auto-fires the
    /// existing probe to validate.
    ///
    /// Previously opened a restic.com helper page and asked
    /// the user to paste a token string. Replaced with the native
    /// flow because (a) restic.com is a third-party broker,
    /// and (b) its token format doesn't match what rclone's
    /// dropbox backend expects.
    /// </summary>
    [RelayCommand]
    private async Task OpenOAuthHelperAsync()
    {
        if (Kind is null)
        {
            MoveSignIn(SignInStep.Failed, Tr.Get("Code_DestinationEditor_PickADestinationTypeFirst"));
            return;
        }

        if (HasLegacyCloudConnection)
        {
            MoveSignIn(SignInStep.Failed, LegacyCloudConnectionMessage);
            return;
        }

        // The sign-in is saved with the other saved passwords: ask for their
        // password before the browser opens, not after (U153).
        if (!await VaultGate.EnsureWritableAsync(Tr.Get("Code_DestinationEditor_BackspaceSavesThisCloudSign")))
        {
            MoveSignIn(SignInStep.Failed, Tr.Get("Code_DestinationEditor_SignInWasntStartedYour"));
            return;
        }

        Services.OAuth.IOAuthProvider? provider;
        try
        {
            provider = Services.OAuth.OAuthProviderFactory.For(
                Kind.Value, ServiceLocator.Config.Current, ServiceLocator.Secrets.Get);
        }
        catch (Exception)
        {
            MoveSignIn(SignInStep.Failed, Tr.Get("Code_DestinationEditor_TheSavedCloudAppCredentials"));
            return;
        }
        if (provider is null)
        {
            MoveSignIn(SignInStep.Failed, Kind == DestinationKind.DropboxFullAccess
                ? Tr.Get("Code_DestinationEditor_FullDropboxAccessIsntWired")
                : Tr.Get("Code_DestinationEditor_OAuthSignInIsntWired"));
            return;
        }

        // Cancel any in-flight token-validation probe; the OAuth
        // dance is about to overwrite the input field, and a
        // stale probe firing on the half-typed input would spam
        // the AuthStatus banner with misleading "checking…" text.
        var prev = _validationCts;
        _validationCts = null;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }

        MoveSignIn(SignInStep.SigningIn, Tr.Get("Code_DestinationEditor_OpeningYourBrowserForSign"));
        using var oauthCts = new CancellationTokenSource();
        _oauthCts = oauthCts;
        try
        {
            var result = await (OAuthFlowOverride ?? ServiceLocator.OAuthFlow).RunAsync(provider, oauthCts.Token)
                .ConfigureAwait(true);
            oauthCts.Token.ThrowIfCancellationRequested();
            if (!result.Succeeded)
            {
                EndSigningIn(result.Message);
                return;
            }

            // OAuthTokenInput is two-way bound; setting it fires
            // OnOAuthTokenInputChanged which runs the auth probe
            // automatically, through to "Connected".
            if (OAuthTokenInput == result.TokenJson)
            {
                MoveSignIn(SignInStep.Checking, Tr.Get("Code_DestinationEditor_CheckingTheConnectedAccount"));
                await RunValidationAsync(result.TokenJson!, oauthCts.Token);
            }
            else
                OAuthTokenInput = result.TokenJson!;
        }
        catch (OperationCanceledException) when (oauthCts.IsCancellationRequested) { EndSigningIn(Tr.Get("Code_DestinationEditor_SignInCancelled")); }
        catch (Exception ex)
        {
            AppLogger.For<DestinationEditorViewModel>().Error(ex, "OAuth flow threw for {Kind}", Kind);
            EndSigningIn(Tr.Format("Code_DestinationEditor_SignInFailed", Tr.Shown(ex.Message)));
        }
        finally
        {
            if (ReferenceEquals(_oauthCts, oauthCts)) _oauthCts = null;
        }

        // The browser's part ended without a token. Not when something took
        // over meanwhile: a token pasted, another service chosen.
        void EndSigningIn(string why) { if (SignIn == SignInStep.SigningIn && ReferenceEquals(_oauthCts, oauthCts)) MoveSignIn(SignInStep.Failed, why); }
    }

    /// <summary>
    /// Called automatically whenever <see cref="OAuthTokenInput"/> changes
    /// (from the XAML binding's PropertyChanged). Debounces so a user pasting
    /// a multi-line token in chunks doesn't fire N probes, and cancels any
    /// in-flight probe so only the latest token is checked.
    /// </summary>
    partial void OnOAuthTokenInputChanged(string value)
    {
        // Cancel-AND-dispose the previous CTS before reassigning. Each
        // CancellationTokenSource owns a finalizable WaitHandle; without
        // disposing, every keystroke leaked one OS handle, accumulating
        // hundreds over a long editor session.
        var prev = _validationCts;
        _validationCts = null;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            // Clearing a replacement token keeps the saved account. Its
            // drive identity must stay paired with that saved credential.
            Working.OneDriveDriveId = _originalOneDriveDriveId;
            Working.OneDriveDriveType = _originalOneDriveDriveType;
            Working.OneDriveAppFolderId = _originalOneDriveAppFolderId;
            Working.CloudAppFolderOnly = _originalCloudAppFolderOnly;
            Working.CloudAccountId = _originalCloudAccountId;
            Working.CloudAccountEmail = _originalCloudAccountEmail;
            if (HasLegacyCloudConnection) MoveSignIn(SignInStep.Failed, LegacyCloudConnectionMessage);
            else MoveSignIn(SignInStep.None, "");
            return;
        }

        // From this moment, not once its check starts: Save took a new token
        // for the one checked before it (U461).
        MoveSignIn(SignInStep.Checking, Tr.Get("Code_DestinationEditor_CheckingTheConnectedAccount"));

        var cts = new CancellationTokenSource();
        _validationCts = cts;
        _ = RunValidationAsync(value.Trim(), cts.Token);
    }

    private async Task RunValidationAsync(string token, CancellationToken ct)
    {
        try
        {
            // Small debounce so paste-in-chunks doesn't fire N probes.
            await Task.Delay(400, ct);

            if (Kind is { } cloudKind && Services.OAuth.CloudFolderAccess.AppliesTo(cloudKind))
            {
                if (!_originalCloudAppFolderOnly && !string.IsNullOrWhiteSpace(Working.OAuthTokenRef))
                    throw new InvalidOperationException(Tr.Get("Code_DestinationEditor_CreateANewDestinationFor"));
                using var grant = System.Text.Json.JsonDocument.Parse(token);
                Services.OAuth.CloudFolderAccess.RequireScope(grant.RootElement, cloudKind);
            }

            string? oneDriveOther = null;
            if (Kind is DestinationKind.OneDrivePersonal or DestinationKind.OneDriveBusiness)
            {
                var drive = await (OneDriveDiscoveryOverride ?? new Services.OAuth.OneDriveDiscovery()).DiscoverAsync(token, ct);
                ct.ThrowIfCancellationRequested();
                if (Kind == DestinationKind.OneDrivePersonal && drive.DriveType != "personal")
                    throw new InvalidOperationException(Tr.Get("Code_DestinationEditor_UseAPersonalMicrosoftAccount"));
                Working.OneDriveDriveId = drive.Id;
                Working.OneDriveDriveType = drive.DriveType;
                Working.OneDriveAppFolderId = drive.AppFolderId;
                oneDriveOther = string.IsNullOrWhiteSpace(_originalOneDriveDriveId) || _originalOneDriveDriveId == drive.Id ? null
                    : Tr.Get("Code_DestinationEditor_ThisIsAnotherOneDriveAccount");
            }

            // Which Dropbox or Google account this is (U292): another account
            // than the one the backups were in is a new place for them.
            string? otherAccount = oneDriveOther;
            if (Kind is { } accountKind && Services.OAuth.CloudAccountIdentity.AppliesTo(accountKind))
            {
                var account = await new Services.OAuth.CloudAccountIdentity().FindAsync(accountKind, token, ct);
                ct.ThrowIfCancellationRequested();
                // Not known (no network): the saved account stays, so a
                // backup missing there is never started afresh by mistake.
                if (account is not null) { Working.CloudAccountId = account.Id; Working.CloudAccountEmail = account.Email; }
                otherAccount = OtherAccountNotice(accountKind, _originalCloudAccountId, _originalCloudAccountEmail, account);
            }

            var probe = ServiceLocator.DropboxProbe;
            var result = Kind switch
            {
                DestinationKind.DropboxAppScoped or DestinationKind.DropboxFullAccess
                    => await probe.HealthCheckAsync(token, ct),
                DestinationKind.OneDrivePersonal or DestinationKind.OneDriveBusiness
                    => ProbeResult.Ok(Tr.Get("Code_DestinationEditor_ConnectedYourOneDriveIsReady")),
                _ => ProbeResult.Ok(Tr.Get("Code_DestinationEditor_TokenCapturedItWillBe")),
            };

            if (ct.IsCancellationRequested) return;

            MoveSignIn(result.Healthy ? SignInStep.Connected : SignInStep.Failed, otherAccount is null ? result.Message : result.Message + " " + otherAccount);
            if (result.Healthy && Kind is { } verifiedKind && Services.OAuth.CloudFolderAccess.AppliesTo(verifiedKind))
                Working.CloudAppFolderOnly = true;
            HasOAuthTokenStored = result.Healthy;
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer token; caller owns the status text.
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) MoveSignIn(SignInStep.Failed, Tr.Format("Code_DestinationEditor_CouldntVerify", Tr.Shown(ex.Message)));
        }
    }

    /// <summary>What signing in to another account means for this
    /// destination's backups; null for the same account or a new destination.</summary>
    internal static string? OtherAccountNotice(DestinationKind kind, string? originalId, string? originalEmail, Services.OAuth.CloudAccountIdentity.Account? account)
    {
        if (string.IsNullOrWhiteSpace(originalId) || account is null || string.Equals(originalId, account.Id, StringComparison.Ordinal)) return null;
        var service = kind == DestinationKind.GoogleDrive ? "Google" : "Dropbox";
        static string Named(string? email) => string.IsNullOrWhiteSpace(email) ? "" : " (" + email + ")";
        // The account is told by its id, never its email: Dropbox lets several
        // accounts share one email (U404), and then naming it twice says nothing.
        if (string.Equals(account.Email?.Trim(), originalEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
            return Tr.Format("Code_DestinationEditor_ThisIsAnotherAccountThan", service, "", "");
        return Tr.Format("Code_DestinationEditor_ThisIsAnotherAccountThan", service, Named(account.Email), Named(originalEmail));
    }

    [RelayCommand]
    private async Task Validate()
    {
        // Manual "Validate again" button. Runs the same probe synchronously.
        if (string.IsNullOrWhiteSpace(OAuthTokenInput))
        {
            MoveSignIn(SignInStep.Failed, Tr.Get("Code_DestinationEditor_PasteATokenFromThe"));
            return;
        }
        // Same cancel-and-dispose pattern as OnOAuthTokenInputChanged so
        // a "Validate again" click doesn't leak the prior CTS.
        var prev = _validationCts;
        _validationCts = null;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
        var cts = new CancellationTokenSource();
        _validationCts = cts;
        MoveSignIn(SignInStep.Checking, Tr.Get("Code_DestinationEditor_CheckingTheConnectedAccount"));
        await RunValidationAsync(OAuthTokenInput.Trim(), cts.Token);
    }

    /// <summary>
    /// Pre-flight check used by <see cref="Views.DestinationEditorWindow.OnChangeStoragePassword"/>
    /// before opening the change-password dialog. Returns a non-null
    /// reason string when the change can't proceed (caller surfaces it
    /// to the user); null when it's safe to open the dialog.
    /// <para>
    /// We keep the precondition logic on the VM (which knows
    /// destination state) and the dialog-orchestration logic on the
    /// view (which knows its own window for parenting). The VM also
    /// applies the new password to the secrets store via
    /// <see cref="ApplyChangedStoragePassword"/> after the dialog
    /// returns success.
    /// </para>
    /// </summary>
    /// <summary>The vault must be open before restic changes a repository's
    /// key, or the new password could not be saved (U153).</summary>
    internal Task<bool> EnsureVaultForPasswordChangeAsync()
        => VaultGate.EnsureWritableAsync(Tr.Get("Code_DestinationEditor_BackspaceSavesTheNewStorage"));

    public string? CheckCanChangeStoragePassword()
    {
        if (IsNew || !Encrypted || string.IsNullOrEmpty(Working.StoragePasswordRef))
            return Tr.Get("Code_DestinationEditor_TheresNoExistingPasswordOn");

        var runningUsers = ServiceLocator.Config.Current.Backups
            .Where(b => b.Targets.Any(t => t.DestinationId == Working.Id))
            .Where(b => ServiceLocator.Orchestrator.IsRunning(b.Id))
            .Select(b => b.Name)
            .ToList();
        if (runningUsers.Count > 0)
            return Tr.Format("Code_DestinationEditor_IsCurrentlyInUseBy", Working.Name, (runningUsers.Count == 1 ? Tr.Get("Code_DestinationEditor_TheRunningBackup") : Tr.Get("Code_DestinationEditor_RunningBackups")), string.Join(", ", runningUsers));

        if (!ServiceLocator.Secrets.TryGet(Working.StoragePasswordRef!, out var oldPwd) || string.IsNullOrEmpty(oldPwd))
            return Tr.Get("Code_DestinationEditor_BackspaceCouldntReadTheSaved");

        return null;
    }

    /// <summary>Returns the OLD password from the secrets store so the
    /// view can pass it into the change-password dialog. Caller must
    /// have already passed <see cref="CheckCanChangeStoragePassword"/>.</summary>
    public string GetCurrentStoragePassword()
    {
        if (string.IsNullOrEmpty(Working.StoragePasswordRef)) return "";
        return ServiceLocator.Secrets.TryGet(Working.StoragePasswordRef, out var v) ? v : "";
    }

    /// <summary>
    /// Persist a successfully-rotated password into the secrets store.
    /// The storage's config has already been re-encrypted at this point
    /// (caller invokes only after `restic password` returned exit
    /// code 0); this just keeps OUR keyring in sync so future runs use
    /// the new value.
    /// </summary>
    public void ApplyChangedStoragePassword(string newPassword)
    {
        if (string.IsNullOrEmpty(Working.StoragePasswordRef)) return;
        if (string.IsNullOrEmpty(newPassword)) return;
        ServiceLocator.Secrets.Set(Working.StoragePasswordRef, newPassword);
        // Clear any prior summary error — a successful rotation is the
        // user's "I fixed it" signal for any related complaint banner.
        SummaryError = null;
        OnPropertyChanged(nameof(HasAnyError));
    }

    /// <summary>
    /// Runs form validation (distinct from the OAuth token probe), populates
    /// per-field error properties, and returns true if the form is OK to
    /// save. The view re-binds its error styles every time this runs so
    /// Save-attempt → red-state feedback is atomic.
    /// </summary>
    public bool ValidateForm()
    {
        // What a shell reads as the person's own folder; nothing else would.
        if (!OperatingSystem.IsWindows() && Kind is DestinationKind.LocalFolder or DestinationKind.NetworkShare
            && PathOrSubpath?.TrimStart() is { } typed && (typed == "~" || typed.StartsWith("~/", StringComparison.Ordinal)))
            PathOrSubpath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), typed.Length > 2 ? typed[2..] : "");

        AttemptedSave = true;
        KindError = null;
        NameError = null;
        PathError = null;
        BucketError = null;
        NetworkSignInError = null;
        SummaryError = null;

        var errors = new List<string>();

        if (Kind is null)
        {
            KindError = Tr.Get("Code_DestinationEditor_PickADestinationType");
            errors.Add(Tr.Get("Code_DestinationEditor_DestinationTypeIsRequired"));
        }

        // Name is optional — blank will fall back to SuggestedName. But if
        // the user typed a name, make sure it isn't already taken.
        if (!string.IsNullOrWhiteSpace(Name))
        {
            var taken = ServiceLocator.Config.Current.Destinations
                .Any(d => d.Id != Working.Id
                          && string.Equals(d.Name?.Trim(), Name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (taken)
            {
                NameError = Tr.Get("Code_DestinationEditor_AnotherDestinationAlreadyUsesThis");
                errors.Add(Tr.Get("Code_DestinationEditor_NameIsNotUnique"));
            }
        }

        // Type-specific required-field checks.
        if (Kind == DestinationKind.ExternalDrive)
        {
            if (string.IsNullOrWhiteSpace(ExpectedVolumeLabel) && LetterRoot() is null)
            {
                PathError = UsesDriveLetters ? Tr.Get("Code_DestinationEditor_EnterTheDrivesNameOr") : Tr.Get("Code_DestinationEditor_EnterTheDrivesNameSo");
                errors.Add(Tr.Get("Code_DestinationEditor_TheDrivesNameOrLetter"));
            }
            else if (string.IsNullOrWhiteSpace(DriveFolder))
            {
                PathError = Tr.Get("Code_DestinationEditor_EnterTheFolderOnThe");
                errors.Add(Tr.Get("Code_DestinationEditor_FolderOnTheDriveIs"));
            }
            else if (FolderOnAnotherDrive() is { } refused)
            {
                PathError = refused;
                errors.Add(refused);
            }
            // Refused before, and right since the drive's name was changed.
            else if (SplitDrivePath(DriveFolder).Root is not null) SyncPathFromDrive();
        }
        else if (Kind == DestinationKind.LocalFolder)
        {
            if (string.IsNullOrWhiteSpace(PathOrSubpath))
            {
                PathError = Tr.Get("Code_DestinationEditor_PickAFolderOnThis");
                errors.Add(Tr.Get("Code_DestinationEditor_FolderPathIsRequired"));
            }
            else if (!IsWholePath())
            {
                PathError = Tr.Format("Code_DestinationEditor_EnterTheWholePath", OperatingSystem.IsWindows() ? @"D:\Backups"
                    : OperatingSystem.IsMacOS() ? "/Users/you/Backups" : "/home/you/Backups");
                errors.Add(PathError);
            }
        }
        else if (Kind == DestinationKind.NetworkShare)
        {
            if (string.IsNullOrWhiteSpace(PathOrSubpath) || UsesDriveLetters && !IsWholePath())
            {
                PathError = Tr.Get("Code_DestinationEditor_EnterAUNCPathLike");
                errors.Add(Tr.Get("Code_DestinationEditor_UNCPathIsRequired"));
            }
            // With administrator access on, the background service runs every
            // backup, and its account reaches a share only with the share's own
            // user name and password (U171): ask for them here, not at the run.
            if (BackgroundServiceActive()
                && (string.IsNullOrWhiteSpace(NetworkUsername)
                    || string.IsNullOrEmpty(NetworkPasswordInput) && string.IsNullOrEmpty(Working.NetworkPasswordRef)))
            {
                NetworkSignInError = Tr.Get("Code_DestinationEditor_EnterTheSharesUserName");
                errors.Add(Tr.Get("Code_DestinationEditor_TheSharesUserNameAnd"));
            }
        }
        else if (Kind == DestinationKind.S3Compatible)
        {
            if (string.IsNullOrWhiteSpace(S3Bucket))
            {
                BucketError = Tr.Get("Code_DestinationEditor_EnterABucketName");
                errors.Add(Tr.Get("Code_DestinationEditor_BucketIsRequired"));
            }
        }

        // Cloud subpath required for cloud destinations. Empty subpath
        // produces a `dropbox://` storage URL which restic rejects
        // with "Unrecognizable storage URL" — the previous failure
        // mode in the user's run log.
        //
        // Auto-default rule: ONLY when the user typed a meaningful
        // destination name that's different from the kind label.
        // Earlier we'd fall back to the kind name itself
        // ("Dropbox" → subpath = "Dropbox"), which the user later
        // saw as a baked-in value when re-editing and couldn't tell
        // whether it was a placeholder or a real save. Now the
        // fallback is `backspace-{8-char Id}` — stable, unique
        // per destination, obviously generated.
        if (Working.NeedsOAuth || Working.Kind == DestinationKind.S3Compatible)
        {
            if (string.IsNullOrWhiteSpace(PathOrSubpath))
            {
                var kindLabel = Working.Kind.ToString();
                var seed = !string.IsNullOrWhiteSpace(Name)
                           && !string.Equals(Name.Trim(), kindLabel, StringComparison.OrdinalIgnoreCase)
                    ? Name
                    : $"backspace-{Working.Id[..8]}";
                PathOrSubpath = SanitizeSubpath(seed);
            }
        }

        // Storage password length guard. restic's `init` rejects
        // passwords shorter than 8 characters with the literal error
        // "The password must be at least 8 characters" — surface that
        // requirement at form-submit time so the user fixes it before
        // we burn an init attempt against the cloud / disk.
        //
        // We enforce length whenever the user typed something —
        // independent of the Encrypted toggle. Earlier the gate also
        // required Encrypted=true, which let a user type a short
        // string into the password field with Encrypted=false and
        // save: the password was kept verbatim in the secrets store
        // for next-time, so flipping Encrypted on later inherited a
        // too-short value that init then rejected. Length gate fires
        // unconditionally now; an empty field still means
        // "auto-generate" only when Encrypted=true (the auto-generate
        // path in Save handles that case below).
        if (!string.IsNullOrEmpty(StoragePasswordInput)
            && StoragePasswordInput.Length < 8)
        {
            errors.Add(
                Tr.Get("Code_DestinationEditor_StoragePasswordMustBeAt"));
            SummaryError = errors[^1];
            OnPropertyChanged(nameof(HasAnyError));
            return false;
        }

        // Storage password rotation guard (encrypted destinations).
        // restic's encryption password is set at `init` time and
        // cannot be changed in place — chunks encrypted with the old
        // password become unreadable if the stored password is
        // overwritten. So if the user typed a new password into an
        // already-encrypted destination, refuse the save unless what
        // they typed exactly matches what's already stored (treating
        // a redundant re-entry as a no-op).
        if (Encrypted
            && !string.IsNullOrEmpty(StoragePasswordInput)
            && !string.IsNullOrEmpty(Working.StoragePasswordRef))
        {
            // `stored` is null/default when TryGet returns false (DPAPI
            // failed, secret missing, etc). Use the materialised `current`
            // local for the comparison — it normalises that null-or-fail
            // case to "" so the equality check below is well-defined and
            // a pre-existing-but-unreadable secret doesn't accidentally
            // match an empty input.
            var current = ServiceLocator.Secrets.TryGet(Working.StoragePasswordRef, out var stored)
                ? stored
                : "";
            // Missing here (U355): what is typed is that password, kept on save.
            // Refused by the storage: SaveAsync tried what is typed.
            if (current.Length > 0 && !string.Equals(current, StoragePasswordInput, StringComparison.Ordinal)
                && !string.Equals(_opensStorage, StoragePasswordInput, StringComparison.Ordinal))
            {
                errors.Add(
                    Tr.Get("Code_DestinationEditor_TheStoragePasswordCantBe"));
                SummaryError = errors[^1];
                OnPropertyChanged(nameof(HasAnyError));
                return false;
            }
        }

        // The folder already holds a repository that this form's encryption
        // doesn't match: said before saving, not by the first backup's failure.
        // Its history is never erased here: that is the owner's call. (A cloud's
        // repository is recognised at the first run.)
        var repositoryProblem = _existingStorage switch
        {
            // An informed choice: its password is typed, or already saved.
            ExistingStorage.WithPassword when !(Encrypted && (!string.IsNullOrEmpty(StoragePasswordInput) || !string.IsNullOrEmpty(Working.StoragePasswordRef)))
                => "Code_DestinationEditor_ThisFolderAlreadyContainsAn",
            ExistingStorage.WithoutPassword when Encrypted => "Code_DestinationEditor_ThisFolderAlreadyContainsAn2",
            _ => null,
        };
        if (repositoryProblem is not null)
        {
            PathError = Tr.Get("Code_DestinationEditor_ThisFolderAlreadyContainsA");
            SummaryError = Tr.Get(repositoryProblem);
            OnPropertyChanged(nameof(HasAnyError));
            return false;
        }

        if (Working.NeedsOAuth)
        {
            // Required-field check: a cloud destination cannot exist
            // without a successfully-validated token. Editing an
            // already-authenticated destination is fine even with an
            // empty input (the previously-validated token is kept) —
            // detected via LastTokenValidatedUtc on the working copy.
            var hasPersistedToken = _signedInKind is not null && _signedInKind == Kind;
            if (string.IsNullOrWhiteSpace(OAuthTokenInput) && !hasPersistedToken)
            {
                if (!AuthBusy) MoveSignIn(SignInStep.Failed, Tr.Get("Code_DestinationEditor_ClickConnectAndFinishSigning"));
                errors.Add(Tr.Get("Code_DestinationEditor_CloudDestinationsNeedAVerified"));
            }
            else if (!string.IsNullOrWhiteSpace(OAuthTokenInput) && !AuthOk)
            {
                if (AuthBusy)
                {
                    // Distinct wording so the user reads this as
                    // "wait a second" rather than "your token is
                    // wrong". The validation banner picks up this
                    // exact string, so it must clearly signal the
                    // transient nature of the state.
                    AuthStatus = Tr.Get("Code_DestinationEditor_StillCheckingYourTokenWith");
                    errors.Add(Tr.Get("Code_DestinationEditor_TokenCheckStillInProgress"));
                }
                else
                {
                    MoveSignIn(SignInStep.Failed, Tr.Get("Code_DestinationEditor_TokenCouldntBeVerifiedFix"));
                    errors.Add(Tr.Get("Code_DestinationEditor_OAuthTokenIsNotVerified"));
                }
            }
        }

        if (errors.Count > 0)
        {
            SummaryError = errors.Count == 1
                ? errors[0]
                : Tr.Format("Code_DestinationEditor_ThingsNeedAttention", errors.Count, string.Join("  ·  ", errors));
            OnPropertyChanged(nameof(HasAnyError));
            return false;
        }

        OnPropertyChanged(nameof(HasAnyError));
        return true;
    }

    /// <summary>A folder given in full. One that isn't would be looked for
    /// wherever Backspace was started from, another place for a scheduled run
    /// (U463). One already saved so is left as it is: its backups are there.</summary>
    private bool IsWholePath() => System.IO.Path.IsPathFullyQualified(PathOrSubpath!.Trim())
        || !IsNew && Kind == _originalKind && string.Equals(PathOrSubpath, _originalPath, StringComparison.Ordinal);

    private void RevalidateField(string fieldName)
    {
        // Cheap per-field clear: user corrected this field, drop the red
        // state immediately so the form doesn't feel passive-aggressive.
        switch (fieldName)
        {
            case nameof(Kind):           if (Kind is not null) KindError = null; break;
            case nameof(Name):           if (!string.IsNullOrWhiteSpace(Name)) NameError = null; break;
            case nameof(PathOrSubpath):  if (!string.IsNullOrWhiteSpace(PathOrSubpath)) PathError = null; break;
            case nameof(S3Bucket):       if (!string.IsNullOrWhiteSpace(S3Bucket)) BucketError = null; break;
        }
    }

    /// <summary>Saving would store a credential in the vault (U153).</summary>
    internal bool SaveWritesCredential =>
        (Encrypted && string.IsNullOrEmpty(Working.StoragePasswordRef))
        || TypedPasswordReplacesRefused
        || (!string.IsNullOrEmpty(StoragePasswordInput) && string.IsNullOrEmpty(Working.StoragePasswordRef))
        || !string.IsNullOrEmpty(OAuthTokenInput)
        || (Kind == DestinationKind.NetworkShare && !string.IsNullOrEmpty(NetworkPasswordInput))
        || (Kind == DestinationKind.S3Compatible && (!string.IsNullOrEmpty(S3AccessKeyInput) || !string.IsNullOrEmpty(S3SecretKeyInput)));

    private enum ExistingStorage { NoneOrUnknown, WithPassword, WithoutPassword }

    /// <summary>What the chosen folder already held when Save was pressed.</summary>
    private ExistingStorage _existingStorage;

    /// <summary>Asks restic whether the chosen folder holds a repository, and
    /// whether that one has a password: its files look alike either way (U438:
    /// every repository was taken for an encrypted one, so a destination
    /// without a password could no longer be edited once it had backups). A
    /// share that doesn't answer never holds the window or the save: the first
    /// backup says what is wrong.</summary>
    private async Task<ExistingStorage> ReadExistingStorageAsync()
    {
        if (Kind is not (DestinationKind.LocalFolder or DestinationKind.ExternalDrive or DestinationKind.NetworkShare)
            || string.IsNullOrWhiteSpace(PathOrSubpath)) return ExistingStorage.NoneOrUnknown;
        var path = PathOrSubpath.Trim();
        // Its own repository, protected as before: nothing to ask.
        if (!IsNew && Encrypted == _originalEncrypted && string.Equals(path, _originalPath, StringComparison.Ordinal)) return ExistingStorage.NoneOrUnknown;
        var reading = Task.Run(() => ResticRepoLayout.InspectWithDecryptionAsync(path, "", AppPaths.ResticBinary, CancellationToken.None));
        try
        {
            return await reading.WaitAsync(ExistingStorageLimit) switch
            {
                ResticRepoLayout.Verdict.ValidRestic => ExistingStorage.WithoutPassword,
                ResticRepoLayout.Verdict.DifferentRepoOrWrongPassword => ExistingStorage.WithPassword,
                _ => ExistingStorage.NoneOrUnknown,
            };
        }
        catch (TimeoutException) { return ExistingStorage.NoneOrUnknown; }
    }

    internal static TimeSpan ExistingStorageLimit = TimeSpan.FromSeconds(15);

    /// <summary>Save, asking for the saved-passwords password first when the
    /// destination stores or checks one (U153). Cancelling saves nothing.</summary>
    public async Task<Destination?> SaveAsync()
    {
        // A form that can't be saved anyway doesn't ask for a password first.
        // (An existing encrypted destination's check reads its saved password,
        // so that one is validated after the vault is open.)
        _existingStorage = ExistingStorage.NoneOrUnknown;
        if (string.IsNullOrEmpty(Working.StoragePasswordRef) && !ValidateForm()) return null;
        _existingStorage = await ReadExistingStorageAsync();
        if (string.IsNullOrEmpty(Working.StoragePasswordRef) && !ValidateForm()) return null;
        _opensStorage = null;
        if (SaveWritesCredential || !string.IsNullOrEmpty(Working.StoragePasswordRef))
        {
            var ready = SaveWritesCredential
                ? await VaultGate.EnsureWritableAsync(Tr.Get("Code_DestinationEditor_BackspaceSavesThisDestinationsPassword"))
                : await VaultGate.EnsureReadableAsync(Tr.Get("Code_DestinationEditor_BackspaceChecksThisDestinationsSaved"));
            if (!ready)
            {
                SummaryError = Tr.Get("Code_DestinationEditor_NothingWasSavedYourSaved");
                OnPropertyChanged(nameof(HasAnyError));
                return null;
            }
        }
        if (TypedPasswordReplacesRefused)
        {
            // The storage as it is saved, not as this form would move it.
            var typed = StoragePasswordInput;
            var stored = ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == Working.Id) ?? Working;
            if (!await Task.Run(() => ServiceLocator.Engine.OpensWithAsync(stored, typed)))
            {
                SummaryError = Tr.Get("Code_DestinationEditor_ThisPasswordDoesntOpen");
                OnPropertyChanged(nameof(HasAnyError));
                return null;
            }
            _opensStorage = typed;
        }
        return Save();
    }

    public Destination? Save()
    {
        if (!ValidateForm()) return null;

        // Pull input buffers into secrets, write refs into Working.
        var secrets = ServiceLocator.Secrets;

        // Account-or-path identifier passed to NameGenerator.ForDestination.
        // Must mirror SuggestedName's per-kind switch — earlier this branch
        // always fell through to PathOrSubpath for cloud kinds, which made
        // both `accountOrPath` and `subfolder` resolve to the same auto-
        // filled cloud subpath (e.g. "backspace-f251402f"), producing
        // names like "Dropbox - backspace-f251402f - backspace-f251402f"
        // (user-reported 2026-04-29). Cloud destinations don't have a stable
        // account identifier we can read from restic, so we leave the
        // identifier null and rely on the subfolder slot for disambiguation.
        var generatorIdentifier = Kind switch
        {
            DestinationKind.ExternalDrive => ExternalDriveIdentifier(),
            DestinationKind.LocalFolder
                => PathOrSubpath,
            DestinationKind.NetworkShare
                => PathOrSubpath,
            DestinationKind.S3Compatible
                => S3Bucket,
            _ => null, // cloud: account identifier isn't available; subfolder carries the unique bit
        };
        Working.Name = string.IsNullOrWhiteSpace(Name)
            ? NameGenerator.ForDestination(
                Kind!.Value,
                generatorIdentifier,
                ShowCloudSubpath ? PathOrSubpath : null,
                candidate => ServiceLocator.Config.Current.Destinations
                    .Any(d => d.Id != Working.Id
                              && string.Equals(d.Name?.Trim(), candidate, StringComparison.OrdinalIgnoreCase)))
            : Name.Trim();
        Working.Kind = Kind!.Value;
        Working.PathOrSubpath = PathOrSubpath?.Trim() ?? "";
#if WINDOWS
        // A mapped drive letter exists only in this sign-in; the background
        // service reaches the share by its network path (U071).
        if (Kind == DestinationKind.NetworkShare)
            Working.PathOrSubpath = Services.Platform.Windows.ServiceNetworkShares.ToNetworkPath(Working.PathOrSubpath);
#endif
        // ExpectedDriveLetter + ExpectedVolumeLabel only apply to
        // ExternalDrive — they're hidden in the editor for other
        // kinds, so we don't persist stale values inherited from
        // migration / earlier UI versions. The run-time
        // VolumeDetector guard would otherwise still apply to a
        // LocalFolder destination, which the new UI says it
        // shouldn't.
        if (Kind == DestinationKind.ExternalDrive)
        {
            // No letters on macOS and Linux (U341): one kept from Windows is dropped.
            Working.ExpectedDriveLetter = string.IsNullOrWhiteSpace(ExpectedDriveLetter) || !UsesDriveLetters ? null : ExpectedDriveLetter.Trim();
            Working.ExpectedVolumeLabel = string.IsNullOrWhiteSpace(ExpectedVolumeLabel) ? null : ExpectedVolumeLabel.Trim();
        }
        else
        {
            Working.ExpectedDriveLetter = null;
            Working.ExpectedVolumeLabel = null;
        }
        Working.Encrypted = Encrypted;

        // Storage password handling (encrypted storages only):
        //
        // restic's storage encryption is tied to the password used
        // at `init` time. Once a chunk is encrypted with password X
        // it CAN ONLY be decrypted with X — there is no restic CLI
        // affordance to "rotate" or "change" the password in place;
        // the only way is to wipe the storage and re-init with a new
        // one. So we treat the persisted password as immutable:
        //
        //   • New destination, blank input  → generate + show once.
        //   • New destination, typed input  → save as the new password.
        //   • Existing destination, blank input → keep the stored
        //                                        password verbatim
        //                                        (the "leave to keep
        //                                        existing" path).
        //   • Existing destination, typed input → IGNORE silently if
        //     it matches the stored value; if different, refuse to
        //     overwrite (would orphan existing chunks).
        //
        // The "refuse to overwrite" path lives in ValidateForm so the
        // user gets a clear error before the save commits.
        if (!string.IsNullOrEmpty(StoragePasswordInput))
        {
            // For new destinations, accept whatever the user typed.
            // For existing destinations, ValidateForm has already
            // refused the save if the input differs from stored —
            // so by the time we're here, either the input matches
            // (ignore) or there's no existing password (treat as new).
            if (string.IsNullOrEmpty(Working.StoragePasswordRef))
            {
                Working.StoragePasswordRef = $"dest:{Working.Id}:storagepw";
                secrets.Set(Working.StoragePasswordRef, StoragePasswordInput);
            }
            else if (!secrets.TryGet(Working.StoragePasswordRef, out var kept) || string.IsNullOrEmpty(kept) || _opensStorage == StoragePasswordInput)
                secrets.Set(Working.StoragePasswordRef, StoragePasswordInput); // Missing on this computer (U355), or no longer the storage's (U463).
            // else: input is a no-op confirmation of the existing
            // password (validated equal); leave the stored value alone.
        }
        else if (Encrypted && string.IsNullOrEmpty(Working.StoragePasswordRef))
        {
            Working.StoragePasswordRef = $"dest:{Working.Id}:storagepw";
            var generated = NewStoragePassword();
            secrets.Set(Working.StoragePasswordRef, generated);
            GeneratedStoragePassword = generated;
        }

        // OAuth token
        if (!string.IsNullOrEmpty(OAuthTokenInput))
        {
            Working.OAuthTokenRef ??= $"dest:{Working.Id}:oauth";
            secrets.Set(Working.OAuthTokenRef, OAuthTokenInput.Trim());
            Working.LastTokenValidatedUtc = DateTime.UtcNow;
        }

        // Network credentials
        if (Kind == DestinationKind.NetworkShare)
        {
            Working.NetworkUsername = NetworkUsername;
            if (!string.IsNullOrEmpty(NetworkPasswordInput))
            {
                Working.NetworkPasswordRef ??= $"dest:{Working.Id}:netpw";
                secrets.Set(Working.NetworkPasswordRef, NetworkPasswordInput);
            }
        }

        // S3
        if (Kind == DestinationKind.S3Compatible)
        {
            Working.S3Endpoint = S3Endpoint?.Trim();
            Working.S3PlainHttp = Destination.IsPlainHttp(S3Endpoint);
            Working.S3Region = S3Region?.Trim();
            Working.S3Bucket = S3Bucket?.Trim();
            if (!string.IsNullOrEmpty(S3AccessKeyInput))
            {
                Working.S3AccessKeyRef ??= $"dest:{Working.Id}:s3ak";
                secrets.Set(Working.S3AccessKeyRef, S3AccessKeyInput.Trim()); // Keys hold no space; one often comes along when pasted.
            }
            if (!string.IsNullOrEmpty(S3SecretKeyInput))
            {
                Working.S3SecretKeyRef ??= $"dest:{Working.Id}:s3sk";
                secrets.Set(Working.S3SecretKeyRef, S3SecretKeyInput.Trim());
            }
        }

        CompleteResult = Working.Id;
        return Working;
    }

    /// <summary>A password for a new storage: 256 bits from the system's
    /// generator for keys, as 64 characters easy to copy.</summary>
    internal static string NewStoragePassword() =>
        System.Security.Cryptography.RandomNumberGenerator.GetHexString(64, lowercase: true);
}
