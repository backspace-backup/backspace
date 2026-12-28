namespace Backspace.ViewModels;

// The state each of five screens is in (U461, following U413 and U431 for
// what runs and what is saved). A screen keeps ONE of these; what it shows and
// which buttons work (IsBusy, IsRunning, IsWaitingForWork, ...) is read from
// it and never set on its own, so two of them can't contradict each other.
// Adding a state: add it here with its moves; ScreenStatesTests walks every
// pair. docs/ARCHITECTURE.md, "The screens' states", says who moves each.

/// <summary>What App updates does now. That an update is offered is not a
/// step: it is the release found, kept beside this.</summary>
public enum UpdateStep
{
    /// <summary>Nothing under way: a check, a download or a skip may start.</summary>
    Idle,
    /// <summary>Asking GitHub.</summary>
    Checking,
    /// <summary>Downloading and checking the update.</summary>
    Downloading,
    /// <summary>Downloaded: restarting, asking about running work or stopping it.</summary>
    Restarting,
    /// <summary>Downloaded: it restarts by itself once nothing holds it (U238).
    /// No check starts meanwhile: it would forget the update waited for.</summary>
    Waiting,
}

internal static class UpdateSteps
{
    internal static bool Allowed(UpdateStep from, UpdateStep to) => (from, to) switch
    {
        (UpdateStep.Idle, UpdateStep.Checking or UpdateStep.Downloading or UpdateStep.Restarting) => true,
        (UpdateStep.Checking, UpdateStep.Idle) => true,
        (UpdateStep.Downloading, UpdateStep.Idle or UpdateStep.Restarting or UpdateStep.Waiting) => true,
        (UpdateStep.Restarting, UpdateStep.Idle or UpdateStep.Waiting) => true,
        (UpdateStep.Waiting, UpdateStep.Idle or UpdateStep.Restarting) => true,
        _ => false,
    };
}

/// <summary>Where the sign-in of a cloud destination being edited is.</summary>
public enum SignInStep
{
    /// <summary>Nothing to say: not signed in here yet.</summary>
    None,
    /// <summary>The browser is open.</summary>
    SigningIn,
    /// <summary>A token, from the browser or pasted, waits for its check or is
    /// being checked. From its first moment: the one before no longer counts.</summary>
    Checking,
    /// <summary>The token here was checked, for the service chosen.</summary>
    Connected,
    /// <summary>Refused, cancelled or not started: the status says why.</summary>
    Failed,
}

internal static class SignInSteps
{
    /// <summary>Connected only after a check; anything else may start over at
    /// any time (another token, another service, Connect again).</summary>
    internal static bool Allowed(SignInStep from, SignInStep to) => from != to && (to != SignInStep.Connected || from == SignInStep.Checking);
}

/// <summary>What the Administrator access card does now. Whether access is on
/// is not a step: it is what the setup last said.</summary>
public enum AccessStep
{
    Idle,
    /// <summary>Turning it on, or finishing it: the system asks for approval.</summary>
    SettingUp,
    /// <summary>Turning it off: the system asks for approval.</summary>
    Removing,
    /// <summary>Giving the service the saved settings, without a prompt (U043).</summary>
    ApplyingChanges,
    /// <summary>Linux: installing blksnap (U338).</summary>
    InstallingModule,
}

internal static class AccessSteps
{
    /// <summary>One step at a time: each starts from Idle and ends there.</summary>
    internal static bool Allowed(AccessStep from, AccessStep to) => from != to && (from == AccessStep.Idle || to == AccessStep.Idle);
}

/// <summary>Whether a backup's card shows a run. What runs (a backup, a check,
/// a cleanup) is <see cref="BackupCardViewModel.RunningOperation"/>.</summary>
public enum CardRun
{
    None,
    /// <summary>A run waiting: for another backup, its conditions, the service.</summary>
    Queued,
    Running,
}

/// <summary>Where the restore started in the restore window is. Pausing is the
/// restore's own state (<see cref="Services.RestoreControlState"/>).</summary>
public enum RestoreRun
{
    None,
    Running,
    /// <summary>Cancel was pressed: what was restored is taken back.</summary>
    Cancelling,
    /// <summary>Its files are being kept: past the point where Cancel could
    /// take them back.</summary>
    Keeping,
}

internal static class RestoreRuns
{
    internal static bool Allowed(RestoreRun from, RestoreRun to) => (from, to) switch
    {
        (RestoreRun.None, RestoreRun.Running) => true,
        (RestoreRun.Running, RestoreRun.Cancelling or RestoreRun.Keeping or RestoreRun.None) => true,
        (RestoreRun.Cancelling or RestoreRun.Keeping, RestoreRun.None) => true,
        _ => false,
    };
}

/// <summary>What the restore window reads now. Whoever starts reading ends
/// it; one replaced meanwhile ends nothing.</summary>
public enum RestoreReading
{
    None,
    /// <summary>The destination's revisions.</summary>
    Revisions,
    /// <summary>The files of the revision chosen.</summary>
    Files,
    /// <summary>The rest of the revision, to know what the ticks cover.</summary>
    Choice,
}
