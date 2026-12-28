using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.OAuth;
using Backspace.Tests.Scenarios;
using Backspace.Tests.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>U461: the screens that worked out what to show from several
/// yes/no values. Each test starts where two of them contradicted each
/// other.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class ScreenStatesTests
{
    private static async Task Until(Func<bool> ready, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!ready())
        {
            Assert.True(DateTime.UtcNow < deadline, what);
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

    // ---- The moves themselves: every pair of states ----

    private static string Moves<T>(Func<T, T, bool> allowed) where T : struct, Enum =>
        string.Join("; ", Enum.GetValues<T>().Select(from => from + ">" + string.Join(",", Enum.GetValues<T>().Where(to => allowed(from, to)))));

    [Fact]
    public void Each_screen_allows_exactly_these_moves()
    {
        Assert.Equal("Idle>Checking,Downloading,Restarting; Checking>Idle; Downloading>Idle,Restarting,Waiting; Restarting>Idle,Waiting; Waiting>Idle,Restarting",
            Moves<UpdateStep>(UpdateSteps.Allowed));
        Assert.Equal("None>SigningIn,Checking,Failed; SigningIn>None,Checking,Failed; Checking>None,SigningIn,Connected,Failed; Connected>None,SigningIn,Checking,Failed; Failed>None,SigningIn,Checking",
            Moves<SignInStep>(SignInSteps.Allowed));
        Assert.Equal("Idle>SettingUp,Removing,ApplyingChanges,InstallingModule; SettingUp>Idle; Removing>Idle; ApplyingChanges>Idle; InstallingModule>Idle",
            Moves<AccessStep>(AccessSteps.Allowed));
        Assert.Equal("None>Running; Running>None,Cancelling,Keeping; Cancelling>None; Keeping>None", Moves<RestoreRun>(RestoreRuns.Allowed));
    }

    // ---- App updates ----

    /// <summary>In every step, the buttons and the page agree with it.</summary>
    [AvaloniaFact]
    public async Task What_App_updates_offers_follows_its_step()
    {
        var running = new List<string> { "«Photos» backup" };
        using var updates = Updates(new Reply(), () => Task.FromResult(false), running);
        void Agree(UpdateStep step, bool check, bool download, bool busy, bool waiting) =>
            Assert.Equal((step, check, download, download, busy, waiting),
                (updates.Step, updates.CheckNowCommand.CanExecute(null), updates.DownloadAndRestartCommand.CanExecute(null), updates.SkipVersionCommand.CanExecute(null), updates.IsBusy, updates.IsWaitingForWork));
        Agree(UpdateStep.Idle, true, false, false, false);
        await updates.CheckNowCommand.ExecuteAsync(null);
        Agree(UpdateStep.Idle, true, true, false, false);
        var answer = new TaskCompletionSource<WindowsUpdateViewModel.BusyChoice>();
        updates.AskWhenBusy = (_, _) => answer.Task;
        var going = updates.DownloadAndRestartCommand.ExecuteAsync(null);
        await Until(() => updates.Step == UpdateStep.Restarting, "Not asking.");
        Agree(UpdateStep.Restarting, false, false, true, false);
        answer.SetResult(WindowsUpdateViewModel.BusyChoice.WhenFinished);
        await going;
        Agree(UpdateStep.Waiting, false, false, false, true);
        updates.CancelWaitingCommand.Execute(null);
        Agree(UpdateStep.Idle, true, true, false, false);
    }

    /// <summary>Cancel, pressed while the backups stop for the update, did
    /// nothing: Backspace restarted all the same.</summary>
    [AvaloniaFact]
    public async Task Cancel_while_work_stops_calls_the_restart_off()
    {
        var running = new List<string> { "«Photos» backup" };
        var stopping = new TaskCompletionSource(); var resumed = 0; var restarts = 0;
        using var updates = Updates(new Reply(), () => { if (running.Count > 0) return Task.FromResult(false); restarts++; return Task.FromResult(true); },
            running, async () => { await stopping.Task; running.Clear(); });
        updates.ResumeWork = () => resumed++;
        updates.AskWhenBusy = (_, _) => Task.FromResult(WindowsUpdateViewModel.BusyChoice.WhenFinished);
        await updates.CheckNowCommand.ExecuteAsync(null);
        await updates.DownloadAndRestartCommand.ExecuteAsync(null);
        var stop = updates.StopAndUpdateCommand.ExecuteAsync(null);
        await Until(() => updates.Status.StartsWith("Stopping", StringComparison.Ordinal), updates.Status);
        updates.CancelCommand.Execute(null);
        stopping.SetResult();
        await stop;
        Assert.Equal((UpdateStep.Idle, 0, 1), (updates.Step, restarts, resumed));
        Assert.Contains("stays downloaded", updates.Status);
    }

    private sealed class Reply : HttpMessageHandler
    {
        internal bool Offline;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Offline ? throw new HttpRequestException("no network")
                : Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(WindowsUpdateTests.ReleaseJson()) });
    }

    private static WindowsUpdateViewModel Updates(HttpMessageHandler reply, Func<Task<bool>> restart, List<string> running, Func<Task>? stop = null)
    {
        var updates = new WindowsUpdateViewModel(new HttpClient(reply), _ => restart(), true);
        updates.RunningWork = () => Task.FromResult<IReadOnlyList<string>>(running.ToArray());
        updates.StopWork = stop ?? (() => { running.Clear(); return Task.CompletedTask; });
        updates.ResumeWork = () => { };
        updates.WindowClosed = () => true;
        updates.Mounted = () => false;
        updates.UsePrepared(new WindowsUpdatePackage.Plan { Version = "99.0.0" });
        return updates;
    }

    /// <summary>The backups an update stopped went on waiting for an update
    /// that would never come: held until Backspace was started again.</summary>
    [AvaloniaFact]
    public async Task Work_stopped_for_an_update_goes_on_when_the_restart_fails()
    {
        var running = new List<string> { "«Photos» backup" };
        var stopped = false; var resumed = 0;
        using var updates = Updates(new Reply(), () => stopped ? throw new InvalidOperationException("the settings could not be saved") : Task.FromResult(false),
            running, () => { stopped = true; running.Clear(); return Task.CompletedTask; });
        updates.ResumeWork = () => resumed++;
        updates.AskWhenBusy = (_, _) => Task.FromResult(WindowsUpdateViewModel.BusyChoice.StopNow);
        await updates.CheckNowCommand.ExecuteAsync(null);
        await updates.DownloadAndRestartCommand.ExecuteAsync(null);
        Assert.True(stopped);
        Assert.Contains("the settings could not be saved", updates.Status);
        Assert.True(updates.StatusIsWarning);
        Assert.False(updates.IsBusy);
        Assert.True(resumed > 0, "The backups it stopped stayed stopped.");
    }

    /// <summary>The scheduled check, or Check now, forgot the update being
    /// waited for: its buttons then did nothing.</summary>
    [AvaloniaFact]
    public async Task A_check_never_takes_away_the_update_being_waited_for()
    {
        var running = new List<string> { "«Photos» backup" };
        var reply = new Reply(); var restarts = 0; var allowed = false;
        using var updates = Updates(reply, () => { if (allowed) restarts++; return Task.FromResult(allowed); }, running);
        updates.AskWhenBusy = (_, _) => Task.FromResult(WindowsUpdateViewModel.BusyChoice.WhenFinished);
        await updates.CheckNowCommand.ExecuteAsync(null);
        await updates.DownloadAndRestartCommand.ExecuteAsync(null);
        Assert.True(updates.IsWaitingForWork);
        reply.Offline = true;
        await updates.CheckAsync(manual: false);
        Assert.True(updates.HasUpdate, "The update it waits for is gone from the page.");
        Assert.True(updates.IsWaitingForWork);
        allowed = true;
        await updates.StopAndUpdateCommand.ExecuteAsync(null);
        Assert.Equal(1, restarts);
    }

    /// <summary>A step of the wait that failed ended it without a word: the
    /// page said Waiting for ever and the update never came.</summary>
    [AvaloniaFact]
    public async Task A_wait_goes_on_after_one_failed_try()
    {
        var running = new List<string> { "«Photos» backup" };
        var tries = 0; var restarted = false;
        var poll = WindowsUpdateViewModel.WaitPoll;
        WindowsUpdateViewModel.WaitPoll = TimeSpan.FromMilliseconds(30);
        try
        {
            using var updates = Updates(new Reply(), () => ++tries switch { 1 => Task.FromResult(false), 2 => throw new InvalidOperationException("busy disk"), _ => Task.FromResult(restarted = true) }, running);
            updates.AskWhenBusy = (_, _) => Task.FromResult(WindowsUpdateViewModel.BusyChoice.WhenFinished);
            await updates.CheckNowCommand.ExecuteAsync(null);
            await updates.DownloadAndRestartCommand.ExecuteAsync(null);
            await Until(() => restarted, "It stopped trying after one failure.");
            await Until(() => !updates.IsWaitingForWork, "It still says it waits.");
        }
        finally { WindowsUpdateViewModel.WaitPoll = poll; }
    }

    // ---- Signing in to a cloud destination ----

    private static string GoogleToken(string access) => "{\"access_token\":\"" + access + "\",\"refresh_token\":\"y\",\"token_type\":\"Bearer\",\"scope\":\"" + CloudFolderAccess.GoogleScope + "\"}";

    private static async Task<DestinationEditorViewModel> SignedInAsync()
    {
        var vm = new DestinationEditorViewModel(new Destination { Name = "Google", Kind = DestinationKind.GoogleDrive, PathOrSubpath = "Backups" }, true);
        vm.OAuthTokenInput = GoogleToken("x");
        await Until(() => vm.AuthOk, "Not signed in: " + vm.AuthStatus);
        return vm;
    }

    /// <summary>For the moment before a new token was checked, the form still
    /// said Connected for the one before, and Save took the new one.</summary>
    [AvaloniaFact]
    public async Task A_new_token_is_never_taken_for_the_one_checked_before()
    {
        using var workspace = new TempWorkspace();
        CloudAccountIdentity.Override = (_, _, _) => Task.FromResult<CloudAccountIdentity.Account?>(null);
        try
        {
            using var vm = await SignedInAsync();
            vm.OAuthTokenInput = "not a token";
            Assert.False(vm.AuthOk, "Connected, with a token nobody checked.");
            Assert.Null(vm.Save());
        }
        finally { CloudAccountIdentity.Override = null; }
    }

    /// <summary>Signed in to Google, then Dropbox chosen: still Connected, and
    /// Save gave Dropbox the Google sign-in.</summary>
    [AvaloniaFact]
    public async Task A_sign_in_stays_with_the_service_it_was_made_for()
    {
        using var workspace = new TempWorkspace();
        CloudAccountIdentity.Override = (_, _, _) => Task.FromResult<CloudAccountIdentity.Account?>(new("google:1", "me@example.com"));
        try
        {
            using var vm = await SignedInAsync();
            vm.Kind = DestinationKind.DropboxAppScoped;
            Assert.False(vm.AuthOk, "Connected to Dropbox with a Google sign-in.");
            Assert.Null(vm.Save());
        }
        finally { CloudAccountIdentity.Override = null; }
    }

    // ---- Administrator access ----

    private sealed class Setup : IBackgroundBackupSetup
    {
        internal BackgroundBackupState State = BackgroundBackupState.Off;
        internal TaskCompletionSource Applying = new();
        internal int Quiet, Prompts;
        public Task<BackgroundBackupStatus> InspectAsync() => Task.FromResult(new BackgroundBackupStatus(State, "test", true));
        public Task ApplyAsync() { Prompts++; return Applying.Task; }
        public Task<QuietApplyOutcome> ApplyChangesQuietlyAsync() { Quiet++; State = BackgroundBackupState.Ready; return Task.FromResult(new QuietApplyOutcome(QuietApplyResult.Applied)); }
    }

    /// <summary>Settings saved while Windows asked for approval: the card said
    /// "Applying your latest changes" and nothing applied them.</summary>
    [AvaloniaFact]
    public async Task Changes_saved_during_setup_are_applied_after_it()
    {
        var setup = new Setup();
        var vm = new BackgroundBackupViewModel(setup);
        await vm.RefreshAsync();
        var applying = vm.ApplyCommand.ExecuteAsync(null);
        await Until(() => setup.Prompts == 1, "Windows was not asked: " + vm.Error);
        Assert.True(vm.IsBusy);
        setup.State = BackgroundBackupState.ChangesPending;
        var saved = vm.ApplyPendingChangesAsync();
        Assert.Equal(0, setup.Quiet);
        setup.Applying.SetResult();
        await applying; await saved;
        await Until(() => setup.Quiet == 1 && !vm.ChangesPending, "The changes saved meanwhile were never applied.");
        Assert.False(vm.IsBusy);
    }

    /// <summary>A look at the status during the setup put the old status back
    /// over "Setting up".</summary>
    [AvaloniaFact]
    public async Task A_status_check_never_replaces_the_setup_under_way()
    {
        var setup = new Setup();
        var vm = new BackgroundBackupViewModel(setup);
        await vm.RefreshAsync();
        var applying = vm.ApplyCommand.ExecuteAsync(null);
        await Until(() => setup.Prompts == 1, "Windows was not asked: " + vm.Error);
        var title = vm.Title;
        Assert.NotEqual(BackgroundBackupViewModel.OffTitle, title);
        await vm.RefreshAsync();
        Assert.Equal(title, vm.Title);
        setup.State = BackgroundBackupState.Ready; setup.Applying.SetResult();
        await applying;
        Assert.Equal(BackgroundBackupViewModel.OnTitle, vm.Title);
    }

    // ---- The backup card ----

    /// <summary>A check that ended while queued left "Queued" behind on a card
    /// where nothing ran.</summary>
    [AvaloniaFact]
    public void Nothing_stays_queued_once_the_run_is_over()
    {
        var backup = new Backup { Name = "local_d" };
        using var card = new BackupCardViewModel(backup, true, true);
        ServiceLocator.Progress.ReportActivity(backup.Id, "Data check (all data)");
        typeof(BackupCardViewModel).GetMethod("ApplyProgressSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(card, null);
        Assert.True(card.IsChecking);
        card.SetQueuedReason("waiting for local_c");
        ServiceLocator.Progress.ReportActivity(backup.Id, "");
        typeof(BackupCardViewModel).GetMethod("ApplyProgressSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(card, null);
        Assert.False(card.IsRunning);
        Assert.False(card.IsQueued);
        Assert.DoesNotContain("waiting for local_c", card.LastRunDetail);
    }

    /// <summary>Cancel the restart, pressed while the wait stops what started
    /// meanwhile: what it stopped goes on once stopped, not before.</summary>
    [AvaloniaFact]
    public async Task Cancel_while_the_wait_stops_work_lets_that_work_go_on()
    {
        var running = new List<string> { "«Photos» backup" };
        var stopping = new TaskCompletionSource(); var began = false; var held = false; var restarts = 0;
        var poll = WindowsUpdateViewModel.WaitPoll;
        WindowsUpdateViewModel.WaitPoll = TimeSpan.FromMilliseconds(30);
        try
        {
            using var updates = Updates(new Reply(), () => { if (running.Count > 0) return Task.FromResult(false); restarts++; return Task.FromResult(true); },
                running, async () => { began = true; await stopping.Task; held = true; running.Clear(); });
            updates.ResumeWork = () => held = false;
            updates.AskWhenBusy = (_, _) => Task.FromResult(WindowsUpdateViewModel.BusyChoice.WhenFinished);
            await updates.CheckNowCommand.ExecuteAsync(null);
            await updates.DownloadAndRestartCommand.ExecuteAsync(null);
            running[0] = "«Photos» check"; // started once the backup waited for had ended
            await Until(() => began, "Nothing was stopped.");
            updates.CancelWaitingCommand.Execute(null);
            stopping.SetResult();
            await Until(() => running.Count == 0, "Not stopped.");
            await Until(() => !held, "The work stopped for the update stays held.");
            Assert.Equal((UpdateStep.Idle, 0), (updates.Step, restarts));
        }
        finally { WindowsUpdateViewModel.WaitPoll = poll; }
    }

    // ---- The restore window ----

    /// <summary>Cancel works until the files are being kept, then says no
    /// instead of pretending.</summary>
    [AvaloniaFact]
    public void Cancel_is_refused_once_the_files_are_being_kept()
    {
        using var vm = new RestoreViewModel();
        var cts = new CancellationTokenSource();
        typeof(RestoreViewModel).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, cts);
        vm.CancelCommand.Execute(null);
        Assert.False(cts.IsCancellationRequested, "Nothing runs.");
        Assert.True(vm.MoveRun(RestoreRun.Running));
        Assert.True(vm.CanCancelRestore);
        Assert.True(vm.MoveRun(RestoreRun.Keeping));
        Assert.False(vm.CanCancelRestore);
        Assert.True(vm.IsRunning);
        vm.CancelCommand.Execute(null);
        Assert.False(cts.IsCancellationRequested);
        Assert.Equal("Cancel", vm.CancelLabel);
        Assert.True(vm.MoveRun(RestoreRun.None));
        Assert.True(vm.MoveRun(RestoreRun.Running));
        vm.CancelCommand.Execute(null);
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal("Cancelling…", vm.CancelLabel);
        Assert.False(vm.MoveRun(RestoreRun.Keeping), "What was cancelled would be kept.");
        vm.MoveRun(RestoreRun.None);
    }

    /// <summary>Cancel pressed as the last files were being kept: the window
    /// said Restore complete, Activity &amp; logs said it was stopped.</summary>
    [AvaloniaFact]
    public void A_restore_that_finished_is_not_recorded_as_cancelled()
    {
        using var vm = new RestoreViewModel();
        void Set(string name, object? value) => typeof(RestoreViewModel).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, value);
        var cts = new CancellationTokenSource(); cts.Cancel();
        Set("_cts", cts);
        Set("_currentOutcome", new RestoreOutcome { TerminalStatus = RestoreTerminalStatus.Success, TotalFiles = 2, RestoredCount = 2, TargetPath = "x" });
        vm.BuildSummary(null);
        Assert.Equal("Restore complete", vm.SummaryHeading);
        Assert.Equal(BackupRunStatus.Success, typeof(RestoreViewModel).GetMethod("ClassifyRestoreStatus", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, null));
    }

    /// <summary>A failure while the destination was made ready left the
    /// revisions loading for ever.</summary>
    [AvaloniaFact]
    public async Task The_revisions_never_load_for_ever()
    {
        using var workspace = new TempWorkspace();
        var destination = new Destination { Name = "Dropbox", Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Backups" };
        var backup = new Backup { Name = "Documents", SourcePaths = { workspace.Sub("Documents") }, Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        RestoreViewModel.FinishDestinationOverride = (_, _) => throw new InvalidOperationException("the settings could not be saved");
        try
        {
            using var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = destination, SelectedSourcePath = backup.SourcePaths[0], SelectedStorageName = "default" };
            vm.NextFromDestinationCommand.Execute(null);
            await Until(() => vm.CurrentStep == RestoreViewModel.Step.PickRevision, "Not on the revisions.");
            await Until(() => !vm.LoadingRevisions, "Still loading.");
            Assert.Contains("the settings could not be saved", vm.LoadError);
        }
        finally { RestoreViewModel.FinishDestinationOverride = null; }
    }

    /// <summary>Back while the list was read left it loading behind the step
    /// gone back to.</summary>
    [AvaloniaFact]
    public async Task Going_back_ends_the_reading_of_the_revisions()
    {
        using var workspace = new TempWorkspace();
        var destination = new Destination { Name = "Dropbox", Kind = DestinationKind.DropboxAppScoped, PathOrSubpath = "Backups" };
        var backup = new Backup { Name = "Documents", SourcePaths = { workspace.Sub("Documents") }, Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        var asked = new TaskCompletionSource<Destination?>();
        RestoreViewModel.FinishDestinationOverride = (_, _) => asked.Task;
        try
        {
            using var vm = new RestoreViewModel { SelectedBackup = backup, SelectedDestination = destination, SelectedSourcePath = backup.SourcePaths[0], SelectedStorageName = "default" };
            vm.NextFromDestinationCommand.Execute(null);
            await Until(() => vm.LoadingRevisions, "Not reading.");
            vm.BackCommand.Execute(null);
            Assert.False(vm.LoadingRevisions);
            asked.SetResult(null);
            await Task.Delay(100); Dispatcher.UIThread.RunJobs();
            Assert.False(vm.LoadingRevisions);
            Assert.Null(vm.LoadError);
        }
        finally { RestoreViewModel.FinishDestinationOverride = null; }
    }
}
