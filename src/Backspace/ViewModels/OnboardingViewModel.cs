using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
using Backspace.Views;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// Three-step first-run wizard. Steers a brand-new user from "I just
/// installed this thing" to "my first backup is running" in three
/// decisions: pick what to back up, pick where, set a schedule. The
/// final screen also offers to install the Explorer right-click verb
/// (default on) so the user gets restore-by-right-click out of the box.
///
/// Why a separate wizard rather than reusing the BackupEditor:
///   - The editor is great for tweaking — six tabs, dozens of options.
///     A first-time user seeing that lands cold and bounces.
///   - The wizard is tightly opinionated: recommended exclusions are
///     pre-applied based on what was picked; threads, encryption,
///     keep-policy etc. all get sensible defaults the user can refine
///     later in the editor.
///   - Save & Run from step 3 fires the first backup so the user gets
///     immediate "yes, this works" feedback — same pattern as Dropbox's
///     onboarding.
/// </summary>
public sealed partial class OnboardingViewModel : ViewModelBase
{
    private static Serilog.ILogger _log => AppLogger.For<OnboardingViewModel>();

    public Backup Working { get; } = new();

    /// <summary>What Backspace does by itself to keep this backup healthy, in
    /// one plain sentence: Easy mode shows no maintenance settings (U179).</summary>
    public string ChecksSentence => BackupCheck.Sentence(Working);

    // ---- step navigation ----
    [ObservableProperty] private int _currentStep = 1;
    public bool IsStep1 => CurrentStep == 1;
    public bool IsStep2 => CurrentStep == 2;
    public bool IsStep3 => CurrentStep == 3;
    partial void OnCurrentStepChanged(int value)
    {
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(IsFinalStep));
    }
    public bool CanGoBack    => CurrentStep > 1;
    public bool CanGoForward => CurrentStep < 3;
    public bool IsFinalStep  => CurrentStep == 3;

    // ---- step 1: sources ----
    public ObservableCollection<SourceChipVm> SourceChips { get; } = new();
    /// <summary>The folder tree's button (U371): it changes the whole set of
    /// sources and the folders left out inside them, as when they were chosen.</summary>
    public string ChangeSourcesLabel => HasSourceChips ? Tr.Get("Code_Onboarding_ChangeSources") : Tr.Get("Code_Onboarding_AddSources");
    /// <summary>U371: with no source yet the button adds them (+ icon), then changes them (pencil).</summary>
    public bool HasSourceChips => SourceChips.Count > 0;
    [ObservableProperty] private string? _sourcesError;

    // ---- step 2: destinations (plural — Easy mode now supports
    //              multiple, just like Advanced) ----
    /// <summary>Every destination that exists in config — drives the
    /// "add a destination" ComboBox. Filtered against
    /// <see cref="SelectedDestinations"/> at picker render time so the
    /// user can't pick the same destination twice.</summary>
    public ObservableCollection<Destination> AvailableDestinations { get; } = new();
    /// <summary>The destinations the user has chosen for this backup.
    /// Rendered as light-blue chips with the per-kind class icon.
    /// Migrated from the previous single-pick SelectedDestination so
    /// Easy mode has the same multi-target capability as Advanced —
    /// user-reported: "if I add a Dropbox destination and then a Local
    /// one, only the last is kept".</summary>
    public ObservableCollection<Destination> SelectedDestinations { get; } = new();
    /// <summary>The destination currently selected in the "add a
    /// destination" ComboBox — distinct from
    /// <see cref="SelectedDestinations"/>, which holds the committed
    /// list. Cleared after each Add so the ComboBox doesn't keep the
    /// just-added entry highlighted.</summary>
    [ObservableProperty] private Destination? _destinationCandidate;
    [ObservableProperty] private string? _destinationError;
    public bool HasNoDestinations => AvailableDestinations.Count == 0;
    /// <summary>Available destinations minus those already selected — what the
    /// "add" ComboBox actually offers, so duplicate picks aren't possible.</summary>
    public System.Collections.Generic.IEnumerable<Destination> AvailableDestinationsForAdd =>
        AvailableDestinations.Where(d => !SelectedDestinations.Any(s => s.Id == d.Id));
    /// <summary>True iff there's at least one destination the user
    /// could still add. Drives the visibility of the "Pick a
    /// destination" dropdown row — when nothing's left to pick we
    /// hide the whole row instead of greying out a disabled Add
    /// button (cleaner UX than a disabled-state visual).</summary>
    public bool HasMoreDestinationsToAdd => AvailableDestinationsForAdd.Any();

    /// <summary>
    /// Label for the inline "create new destination" button. Reads
    /// "Or set up a new destination…" before the user has added any
    /// (the comma-flow makes it a clear alternative to the dropdown
    /// above), and "Add another destination" once at least one has
    /// been added — at that point the dropdown row is hidden anyway
    /// (see HasMoreDestinationsToAdd) and "another" reflects the
    /// user's mental model that they're stacking targets.
    /// </summary>
    public string CreateDestinationButtonLabel =>
        SelectedDestinations.Count > 0
            ? Tr.Get("Code_Onboarding_AddAnotherDestination")
            : Tr.Get("Code_Onboarding_OrSetUpANew");

    // (CanAddDestinationCandidate removed — the shared
    // DestinationAddPicker UserControl gates its Add button
    // internally based on SelectedDestination's null-ness, so neither
    // VM needs to expose its own can-add flag any longer.)

    // ---- step 3: schedule + finishing touches ----
    public IReadOnlyList<ScheduleFrequency> AvailableFrequencies { get; } =
        new[] { ScheduleFrequency.Daily, ScheduleFrequency.Weekly, ScheduleFrequency.Hourly, ScheduleFrequency.Custom };
    [ObservableProperty] private ScheduleFrequency _frequency = ScheduleFrequency.Daily;
    [ObservableProperty] private TimeSpan _timeOfDay = TimeSpan.FromHours(20);
    [ObservableProperty] private int _hourlyInterval = 4;
    // Custom: every N hours, days or weeks from a start day (U305).
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CustomPreview))] private int _customEvery = 2;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CustomPreview), nameof(CustomMaximum))] private ScheduleUnit _customUnit = ScheduleUnit.Days;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CustomPreview))] private DateTime? _startDate = DateTime.Today;
    public IReadOnlyList<ScheduleUnit> AvailableUnits { get; } = new[] { ScheduleUnit.Hours, ScheduleUnit.Days, ScheduleUnit.Weeks };
    public int CustomMaximum => BackupSchedule.CustomMaximum(CustomUnit);
    partial void OnCustomUnitChanged(ScheduleUnit value) { if (CustomEvery > CustomMaximum) CustomEvery = CustomMaximum; }
    partial void OnTimeOfDayChanged(TimeSpan value) => OnPropertyChanged(nameof(CustomPreview));
    partial void OnFrequencyChanged(ScheduleFrequency value) => OnPropertyChanged(nameof(CustomPreview));

    /// <summary>Under a custom schedule: "Next: Sat 20:00 (Every 3 days)".</summary>
    public string CustomPreview
    {
        get
        {
            var schedule = new BackupSchedule { Frequency = ScheduleFrequency.Custom, TimeOfDay = TimeOfDay, CustomEvery = Math.Max(1, CustomEvery),
                CustomUnit = CustomUnit, StartDate = StartDate?.Date ?? DateTime.Today };
            return Tr.Format("Code_Onboarding_Next", schedule.DescribeNextRun(DateTime.Now));
        }
    }

    private void CommitCustomSchedule()
    {
        if (Frequency != ScheduleFrequency.Custom) return;
        Working.Schedule.CustomEvery = Math.Clamp(CustomEvery, 1, BackupSchedule.CustomMaximum(CustomUnit));
        Working.Schedule.CustomUnit = CustomUnit;
        Working.Schedule.StartDate = (StartDate ?? DateTime.Today).Date;
    }
    [ObservableProperty] private bool _applyRecommendedExclusions = true;

    /// <summary>
    /// Number of days the orchestrator will tolerate consecutive
    /// Skipped runs (drive offline / NAS unreachable / cloud
    /// unreachable) before sending warning notifications. Runs stay
    /// Skipped throughout. Mirrors
    /// <see cref="Backup.SkipNotificationGraceDays"/>; the Easy Mode
    /// wizard surfaces it so first-time users can dial how patient
    /// the orchestrator is per backup (a daily photo backup probably
    /// wants 2 days, a weekly cold-storage probably wants a month).
    /// 0 disables grace entirely (every Skipped can notify immediately).
    /// </summary>
    [ObservableProperty] private int _skipNotificationGraceDays = 7;

    /// <summary>
    /// Stamps <see cref="Backup.SkipNotificationGraceResetUtc"/> to
    /// "now" via the "Reset grace period" button. The user clicks this
    /// when they're about to be away longer than the configured
    /// window: a 14-day trip with a 7-day grace would otherwise
    /// fire a warning notification 7 days in. Resetting before
    /// leaving extends the window without faking a backup success.
    /// Mirrored from <see cref="Working"/> on edit so the wizard
    /// surfaces an existing manual reset (rare, mostly informational).
    /// </summary>
    [ObservableProperty] private DateTime? _skipNotificationGraceResetUtc;
    /// <summary>Defaults to true: most people want "right-click → restore"
    /// without going hunting in Settings. Explorer on Windows, Finder on
    /// macOS, the file managers on Linux (U336).</summary>
    [ObservableProperty] private bool _installShellExtension = ShellIntegrationService.IsSupportedOnThisPlatform;

    /// <summary>Drives <c>IsVisible</c> on the "Add right-click restore"
    /// checkbox in <see cref="Views.OnboardingWindow"/>.</summary>
    public bool IsShellExtensionAvailable => ShellIntegrationService.IsSupportedOnThisPlatform;
    public string ShellExtensionLabel => Tr.Format("Code_Onboarding_AddRestoreAnOlderVersion", ShellIntegrationService.MenuName);

    // ---- runtime ----
    [ObservableProperty] private bool _saveBusy;
    [ObservableProperty] private string _saveStatus = "";
    /// <summary>Set true on a successful Save & Run so the parent
    /// can navigate the user to Activity & logs to watch progress.</summary>
    public bool SavedAndRan { get; private set; }

    /// <summary>Include files that are in use: asked here, before saving,
    /// for a new backup while Backspace has no administrator access.</summary>
    public AdministratorAccessChoice AdministratorAccess { get; } = new();
    /// <summary>Why administrator access could not be turned on after the
    /// person approved it, for the caller to show once the wizard closes.</summary>
    public string? AdministratorAccessError { get; private set; }

    /// <summary>Header title — varies by entry point. "Let's get your
    /// first backup running" for first-time users, "Let's add a new
    /// backup" otherwise. Settable by the calling window.</summary>
    [ObservableProperty] private NamedTitle _header = new(Tr.Get("Code_Onboarding_LetsGetYourFirstBackup"));

    /// <summary>The final step's main button: "Save and run my first
    /// backup" for a first backup, "Save and run" once others exist.</summary>
    [ObservableProperty] private string _finishLabel = Tr.Get("Code_Onboarding_SaveAndRunMyFirst");

    public OnboardingViewModel() : this(seed: null) { }

    /// <summary>
    /// Construct from an existing backup snapshot — used by the unified
    /// creation flow when the user toggles from Advanced to Easy
    /// mid-task. Maps the inbound Backup's state back into Easy-mode
    /// fields: source paths, the first target's destination, schedule
    /// frequency / time / hourly interval. Anything Advanced-only
    /// (multi-target, custom keep policy, threads override, filters
    /// text the user hand-edited, etc.) is left in <see cref="Working"/>
    /// so a second toggle back to Advanced restores it.
    /// </summary>
    public OnboardingViewModel(Backup? seed)
    {
        foreach (var d in ServiceLocator.Config.Current.Destinations) AvailableDestinations.Add(d);
        if (!ServiceLocator.Config.Current.Backups.Any(b => b.Id == (seed?.Id ?? Working.Id)))
            _ = AdministratorAccess.RefreshAsync();

        if (seed is null)
        {
            // Brand-new backup via Easy mode — apply the same hidden
            // maintenance defaults the Advanced editor surfaces (Weekly
            // prune off-hours, Monthly check off-hours). Easy mode
            // deliberately hides the policy cards — same rationale as
            // hiding the retention policy — but the user still benefits
            // from the recommended cadences out of the box. Without
            // this, an Easy-mode backup would run prune + check after
            // every backup, which is correct for small repos but
            // surprises the user once their repo grows.
            BackupMaintenanceDefaults.ApplyTo(Working);
            // Set up only through Easy mode: Backspace keeps its recommended
            // exclusions up to date without asking (U165). Editing a rule inside
            // the recommended block by hand turns this off (U370).
            Working.AutoApplyRecommendations = true;
        }
        else
        {
            // Carry the full backup forward as the "Working" copy so a
            // second mode-switch loses nothing the user typed in
            // Advanced.
            Working = seed;

            foreach (var p in seed.SourcePaths)
                SourceChips.Add(new SourceChipVm(p) { Except = SourceChipVm.ExceptLabel(p, PickerExclusions.Inside(seed.FiltersText, p)) });

            // Multi-destination: pull EVERY target from the inbound
            // snapshot, not just the first. This is the round-trip
            // path for an Advanced→Easy toggle, and earlier we
            // dropped all but the first target on the way back.
            foreach (var t in seed.Targets)
            {
                var d = AvailableDestinations.FirstOrDefault(x => x.Id == t.DestinationId);
                if (d is not null && !SelectedDestinations.Any(s => s.Id == d.Id))
                    SelectedDestinations.Add(d);
            }

            Frequency = seed.Schedule.Frequency;
            TimeOfDay = seed.Schedule.TimeOfDay;
            HourlyInterval = seed.Schedule.HourlyInterval == 0 ? 4 : seed.Schedule.HourlyInterval;
            CustomEvery = Math.Max(1, seed.Schedule.CustomEvery);
            CustomUnit = seed.Schedule.CustomUnit;
            StartDate = seed.Schedule.StartDate?.Date ?? DateTime.Today;

            // Grace period — preserve whatever the user previously set.
            // A first-time Easy save initialises this to the default 7
            // via the field initialiser above; an edit round-trip
            // surfaces the existing value so the user can see and
            // tweak it.
            SkipNotificationGraceDays = seed.SkipNotificationGraceDays;
            SkipNotificationGraceResetUtc = seed.SkipNotificationGraceResetUtc;

            // Ticked while the rules have a recommended block (or none yet).
            ApplyRecommendedExclusions = string.IsNullOrWhiteSpace(seed.FiltersText)
                || RecommendedFilters.ReadChoice(seed.FiltersText) is not null;
            // They said "Estimating size…" for good (U468).
            foreach (var chip in SourceChips) _ = chip.StartSizeProbeAsync(SizeRules(chip.Path));
        }
        _measuring = true;

        // Whenever the SelectedDestinations changes, the "add" ComboBox
        // needs to re-filter — surface that as a property change so the
        // UI binding refreshes.
        SourceChips.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(ChangeSourcesLabel)); OnPropertyChanged(nameof(HasSourceChips)); };
        SelectedDestinations.CollectionChanged += (_, __) =>
        {
            OnPropertyChanged(nameof(AvailableDestinationsForAdd));
            OnPropertyChanged(nameof(HasMoreDestinationsToAdd));
            OnPropertyChanged(nameof(CreateDestinationButtonLabel));
            if (SelectedDestinations.Count > 0) DestinationError = null;
        };
        AvailableDestinations.CollectionChanged += (_, __) =>
        {
            OnPropertyChanged(nameof(HasNoDestinations));
            OnPropertyChanged(nameof(AvailableDestinationsForAdd));
            OnPropertyChanged(nameof(HasMoreDestinationsToAdd));
        };
    }

    /// <summary>
    /// Capture the current wizard state into a Backup snapshot the
    /// caller can hand to the Advanced editor on a mid-flow toggle.
    /// Doesn't persist anything — pure state extraction.
    /// </summary>
    /// <summary>One target per selected destination. Easy mode hides storage
    /// details; it must not rename an existing target, drop its own settings
    /// (threads) or collapse multiple storages on a selected destination.
    /// Saving rebuilt them anew, which renamed storages (earlier snapshots
    /// then left their plan) (review, 30 November 2026).</summary>
    private List<BackupTarget> TargetsKeepingExisting()
    {
        var existingTargets = Working.Targets;
        return SelectedDestinations
            .SelectMany(d =>
            {
                var retained = existingTargets.Where(t => t.DestinationId == d.Id).ToArray();
                return retained.Length > 0 ? retained : new[] { new BackupTarget
                {
                    DestinationId = d.Id,
                    StorageName = StorageNameForDestination(d),
                } };
            })
            .ToList();
    }

    public Backup BuildSnapshot()
    {
        Working.SourcePaths = SourceChips.Select(c => c.Path).ToList();
        // Storage names must be UNIQUE across a backup's targets:
        // per-target state is keyed by name. We derive the
        // name from the destination's Id (`target-{Id[..8]}`) so
        // the storage name is traceable to the destination it
        // represents — matches the
        // cloud subfolder convention (`backspace-{Id[..8]}`)
        // and removes the previous "default" / "target2" / "target3"
        // index-based naming that didn't tell the user which target
        // a given storage entry was for.
        Working.Targets = TargetsKeepingExisting();
        Working.Schedule.SetTimes(Frequency, TimeOfDay, HourlyInterval, DateTime.Now);
        CommitCustomSchedule();
        Working.Schedule.PinWeeklyDay(DateTime.Now);
        // Grace settings are wizard-state too — they have to follow
        // the user across an Easy↔Advanced toggle, otherwise editing
        // the field in Easy and then switching to Advanced loses the
        // change. Bounded to [0, 365] in the setter; the snapshot
        // copies whatever's currently in the field.
        Working.SkipNotificationGraceDays = SkipNotificationGraceDays;
        Working.SkipNotificationGraceResetUtc = SkipNotificationGraceResetUtc;
        return Working;
    }

    /// <summary>
    /// The rules an Easy-mode save writes (U165). "Skip junk for me" ticked:
    /// rules without a recommended block get one (Essentials, the caches,
    /// Windows' own files for a whole drive, the cloud folders inside the
    /// backup), below the person's own rules; a block already there stays as
    /// it is, brought up to date when the backup takes Backspace's updated
    /// recommendations automatically. Unticked: the block is removed, the
    /// person's own rules stay. Hidden suggestions are never written.
    /// </summary>
    internal static string EasyFilters(Backup backup, bool skipJunk)
    {
        var text = backup.FiltersText ?? "";
        var sources = backup.SourcePaths;
        if (RecommendedFilters.ReadChoice(text) is null)
        {
            if (!skipJunk) return text;
            var defaults = RecommendedFilters.SuggestForSources(sources);
            // Only cloud folders and rules that apply to these folders (U148).
            var cloud = RecommendedFilters.DetectCloudSyncFolders()
                .Where(c => BackupEditorViewModel.InsideSources(c.Path, sources)).ToList();
            var block = RecommendedFilters.RenderBlock(defaults.ExcludeWindowsSystem, defaults.ExcludeCachesAndJunk,
                cloud, sources, hidden: backup.IgnoredRecommendationChanges).Replace("\r\n", "\n");
            return string.IsNullOrWhiteSpace(text) ? block : RecommendedFilters.MergeIntoFilters(text, block);
        }
        if (!skipJunk) return RecommendedFilters.WithoutBlock(text);
        // Written by Advanced for other sources: a cloud folder these hold and
        // Advanced never offered is left out, as in a block written now (U463).
        if (backup.CloudFoldersOffered is { } offered)
        {
            var written = RecommendedFilters.ReadChoice(text)!.CloudLines;
            var added = RecommendedFilters.DetectCloudSyncFolders().Where(c => BackupEditorViewModel.InsideSources(c.Path, sources)
                && RecommendedFilters.CloudLine(c) is { } line && !offered.Contains(line) && !written.Contains(line, StringComparer.OrdinalIgnoreCase)).ToList();
            if (added.Count > 0) text = RecommendedFilters.WithCloudFolders(text, added, known: added);
        }
        if (backup.AutoApplyRecommendations
            && RecommendedFilters.CheckForUpdates(text, backup.IgnoredRecommendationChanges, sources) is { IsEmpty: false } update)
            return RecommendedFilters.ApplyUpdates(text, update);
        return text;
    }

    /// <summary>What Easy mode says under "Skip junk for me": whether
    /// Backspace keeps the list up to date by itself (U165).</summary>
    public string RecommendedExclusionsNote => Working.AutoApplyRecommendations
        ? Tr.Get("Code_Onboarding_AListOfThingsYou")
        : Tr.Get("Code_Onboarding_AListOfThingsYou2");

    /// <summary>Generate a stable, traceable storage name for a target
    /// from a destination's Id. Format: <c>target-{Id[..8]}</c>. The
    /// 8-char prefix is enough to be unique across a single backup's
    /// targets and short enough to read at a glance.</summary>
    internal static string StorageNameForDestination(Destination d) =>
        $"target-{(string.IsNullOrEmpty(d.Id) ? "x" : d.Id.Substring(0, Math.Min(8, d.Id.Length)))}";

    /// <summary>
    /// "Reset grace period" button — stamps the manual-reset
    /// timestamp to "now" so the orchestrator measures the
    /// grace window from this moment instead of last-success. The
    /// user clicks this when they know they'll be away longer than
    /// their configured window (going on a 14-day trip with a 7-day
    /// grace), extending the silence without faking a backup
    /// success. Persisting happens at Save time via
    /// <see cref="BuildSnapshot"/> / <see cref="CompleteAsync"/>.
    /// </summary>
    [RelayCommand]
    private void ResetGracePeriod()
    {
        SkipNotificationGraceResetUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// User-facing summary of when the grace clock currently starts
    /// from. "Never reset · counts from last successful backup" is
    /// the steady-state value; after the user clicks Reset it flips
    /// to "Reset 2 minutes ago · grace window starts now". Drives the
    /// helper text under the Reset button.
    /// </summary>
    public string GraceReferenceLabel
    {
        get
        {
            if (SkipNotificationGraceResetUtc is { } r)
                return Tr.Format("Code_Onboarding_ManualResetGraceWindowStarts", Tr.Shown(HumanFormat.Ago(r)));
            return Tr.Get("Code_Onboarding_GraceClockCountsFromThe");
        }
    }

    partial void OnSkipNotificationGraceResetUtcChanged(DateTime? value)
        => OnPropertyChanged(nameof(GraceReferenceLabel));

    /// <summary>
    /// Grace controls are always available on the Easy schedule step.
    /// Users can prepare for an absence before any skipped run, and
    /// can restart an expired grace window without switching modes.
    /// </summary>
    public bool ShowGraceBlock => Working.ShouldShowGraceBlock(DateTime.UtcNow);

[RelayCommand]
    private void GoBack()    { if (CanGoBack) CurrentStep--; }

    [RelayCommand]
    private void GoForward()
    {
        if (!ValidateCurrentStep()) return;
        if (CanGoForward) CurrentStep++;
    }

    private bool ValidateCurrentStep()
    {
        switch (CurrentStep)
        {
            case 1:
                if (SourceChips.Count == 0)
                {
                    SourcesError = Tr.Get("Code_Onboarding_PickAtLeastOneFolder");
                    return false;
                }
                SourcesError = null;
                return true;
            case 2:
                // A destination picked from the list counts as chosen; the
                // separate Add button is only needed to add a second one
                // (U042: Continue used to reject a visibly picked one).
                if (SelectedDestinations.Count == 0 && DestinationCandidate is not null) AddDestination();
                if (SelectedDestinations.Count == 0)
                {
                    DestinationError = Tr.Get("Code_Onboarding_PickAtLeastOneDestination");
                    return false;
                }
                DestinationError = null;
                return true;
            default:
                return true;
        }
    }

    // ---- step 1 commands ----

    [RelayCommand]
    private async Task AddSourceFromTreeAsync()
    {
        var owner = Owner();
        if (owner is null) return;
        var existing = SourceChips.Select(c => c.Path).ToList();
        var picker = new SourceTreePickerWindow(new ObservableCollection<string>(existing), PickerExclusions.Read(Working.FiltersText));
        var result = await picker.ShowDialog<SourcePick?>(owner);
        if (result is null) return;
        // The folders unticked inside a ticked one become rules (U302),
        // written first so each source is measured without them.
        Working.FiltersText = PickerExclusions.With(Working.FiltersText, result.Exclusions);
        SourceChips.Clear();
        foreach (var p in result.Sources) AddSource(p);
        if (SourceChips.Count > 0) SourcesError = null;
    }

    [RelayCommand]
    private async Task AddSourceByPathAsync()
    {
        var owner = Owner();
        if (owner is null) return;
        var picks = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Tr.Get("Code_Onboarding_AddAFolderToBack"),
            AllowMultiple = true,
        });
        if (picks is null) return;
        foreach (var f in picks)
        {
            var p = f.TryGetLocalPath();
            if (string.IsNullOrEmpty(p)) continue;
            AddSource(p);
        }
        if (SourceChips.Count > 0) SourcesError = null;
    }

    [RelayCommand]
    private void RemoveSource(string path)
    {
        var chip = SourceChips.FirstOrDefault(c => c.Path == path);
        if (chip is not null) SourceChips.Remove(chip);
        // The folders it left out go with it (U302).
        Working.FiltersText = PickerExclusions.Prune(Working.FiltersText, SourceChips.Select(c => c.Path));
    }

    private void AddSource(string p)
    {
        if (string.IsNullOrEmpty(p)) return;
        if (SourceChips.Any(c => string.Equals(c.Path, p, DownloadsRelocation.PathComparison))) return;
        var chip = new SourceChipVm(p) { Except = SourceChipVm.ExceptLabel(p, PickerExclusions.Inside(Working.FiltersText, p)) };
        SourceChips.Add(chip);
        _ = chip.StartSizeProbeAsync(SizeRules(p));
    }

    /// <summary>A source is measured as it will be backed up: without the
    /// folders it leaves out (U302) and without what "Skip junk for me"
    /// leaves out, which is written into the rules on Save (U468).</summary>
    private SourceSizeRules SizeRules(string path)
    {
        var saved = EasyFilters(new Backup
        {
            FiltersText = Working.FiltersText,
            SourcePaths = SourceChips.Select(c => c.Path).ToList(),
            IgnoredRecommendationChanges = Working.IgnoredRecommendationChanges,
            CloudFoldersOffered = Working.CloudFoldersOffered,
            AutoApplyRecommendations = Working.AutoApplyRecommendations,
        }, ApplyRecommendedExclusions);
        return new SourceSizeRules(PickerExclusions.For(saved, path), Working.ExcludeCloudFiles);
    }

    private bool _measuring;

    partial void OnApplyRecommendedExclusionsChanged(bool value)
    {
        if (!_measuring) return; // an existing backup, as it opens
        foreach (var chip in SourceChips) _ = chip.StartSizeProbeAsync(SizeRules(chip.Path));
    }

    // ---- step 2 commands ----

    [RelayCommand]
    private async Task CreateDestinationInlineAsync()
    {
        var owner = Owner();
        if (owner is null) return;
        // Simplified mode hides the Cloud subfolder field (it auto-
        // fills from the destination name on save) so first-time users
        // don't have to make decisions they don't need to make.
        var dlg = new DestinationEditorWindow(new Destination(), isNew: true, simplifiedMode: true);
        var result = await dlg.ShowDialog<Destination?>(owner);
        if (result is null) return;
        await ServiceLocator.Config.UpdateAsync(cfg => cfg.Destinations.Add(result));
        AvailableDestinations.Add(result);
        // Auto-add the just-created destination to the selection — the
        // user clearly wants to use it (otherwise why create it).
        if (!SelectedDestinations.Any(s => s.Id == result.Id))
            SelectedDestinations.Add(result);
        OnPropertyChanged(nameof(HasNoDestinations));
        OnPropertyChanged(nameof(AvailableDestinationsForAdd));
        DestinationError = null;
    }

    /// <summary>Add the destination currently chosen in the "add a
    /// destination" ComboBox to the selection list. No-ops if the
    /// candidate is null or already in the list (the ComboBox filter
    /// usually prevents the latter, but defensive).</summary>
    [RelayCommand]
    private void AddDestination()
    {
        if (DestinationCandidate is null) return;
        if (SelectedDestinations.Any(s => s.Id == DestinationCandidate.Id)) return;
        SelectedDestinations.Add(DestinationCandidate);
        DestinationCandidate = null;
    }

    /// <summary>Remove a destination from the selected list. Bound to
    /// the × on each chip.</summary>
    [RelayCommand]
    private void RemoveDestination(Destination d)
    {
        if (d is null) return;
        var match = SelectedDestinations.FirstOrDefault(x => x.Id == d.Id);
        if (match is not null) SelectedDestinations.Remove(match);
    }

    /// <summary>Open the destination editor for this destination. The
    /// edited Destination is upserted into config so other backups
    /// referencing it stay in sync. Bound to the Edit button on each
    /// chip in step 2.</summary>
    [RelayCommand]
    private async Task EditDestinationAsync(Destination d)
    {
        if (d is null) return;
        var owner = Owner();
        if (owner is null) return;
        var dlg = new DestinationEditorWindow(d, isNew: false, simplifiedMode: true);
        var saved = await dlg.ShowDialog<Destination?>(owner);
        if (saved is null) return;
        // Upsert into config so the change is visible to every other
        // backup. Also refresh our chip list so name / kind changes
        // surface immediately.
        await ServiceLocator.Config.UpdateAsync(cfg =>
        {
            var idx = cfg.Destinations.FindIndex(x => x.Id == saved.Id);
            if (idx >= 0) cfg.Destinations[idx] = saved;
            else cfg.Destinations.Add(saved);
        });
        var avail = AvailableDestinations.FirstOrDefault(x => x.Id == saved.Id);
        if (avail is not null)
        {
            AvailableDestinations.Remove(avail);
            AvailableDestinations.Add(saved);
        }
        var sel = SelectedDestinations.FirstOrDefault(x => x.Id == saved.Id);
        if (sel is not null)
        {
            var idx = SelectedDestinations.IndexOf(sel);
            SelectedDestinations[idx] = saved;
        }
        OnPropertyChanged(nameof(AvailableDestinationsForAdd));
    }

    // ---- final commit ----

    /// <summary>
    /// True iff Save (without running) succeeded. Mirrors
    /// <see cref="SavedAndRan"/> — the parent reads exactly one of the
    /// two flags to decide where to navigate after the wizard closes.
    /// </summary>
    public bool SavedNoRun { get; private set; }

    [RelayCommand]
    private Task FinishAsync() => CompleteAsync(runImmediately: true);

    /// <summary>"Save" (no immediate run) variant of <see cref="FinishAsync"/>.
    /// Same persistence + scheduling, just doesn't kick the orchestrator.
    /// User asked for both buttons in the wizard footer.</summary>
    [RelayCommand]
    private Task SaveOnlyAsync() => CompleteAsync(runImmediately: false);

    private async Task CompleteAsync(bool runImmediately)
    {
        // Validate every step, not just the last — handles the user
        // navigating back, clearing required fields, then Finish.
        for (int s = 1; s <= 3; s++)
        {
            CurrentStep = s;
            if (!ValidateCurrentStep()) return;
        }

        // An existing backup: as the Advanced editor, never change it under
        // a running backup (review, 30 November 2026).
        var existing = ServiceLocator.Config.Current.Backups.Any(b => b.Id == Working.Id);
        if (existing && ServiceLocator.Orchestrator.IsRunning(Working.Id))
        {
            if (Owner() is { } owner)
                await Views.DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Onboarding_ThisBackupIsRunning"),
                    Tr.Get("Code_Onboarding_WaitForItToFinish"));
            return;
        }

        SaveBusy = true;
        SaveStatus = Tr.Get("Code_Onboarding_SavingYourBackup");
        try
        {
            // Build the Backup model from wizard state. Multi-target:
            // every selected destination becomes a BackupTarget. The
            // first wizard didn't support this — the orchestrator will
            // run each (source × destination) cell sequentially.
            var sourcePaths = SourceChips.Select(c => c.Path).ToList();
            Working.SourcePaths = sourcePaths;
            // Storage names derived from destination Id — see
            // BuildSnapshot above + StorageNameForDestination.
            Working.Targets = TargetsKeepingExisting();
            Working.Schedule.SetTimes(Frequency, TimeOfDay, HourlyInterval, DateTime.Now);
            CommitCustomSchedule();
            Working.Schedule.PinWeeklyDay(DateTime.Now);
            Working.SkipNotificationGraceDays = SkipNotificationGraceDays;
            Working.SkipNotificationGraceResetUtc = SkipNotificationGraceResetUtc;
            // A new backup runs on its schedule; an existing one keeps its
            // choice (Easy mode has no switch for it): saving here turned a
            // backup set to "not automatic" back on (review, 30 November 2026).
            if (!existing) Working.Enabled = true;

            // Lock in the snapshot id seed from the EXISTING name (if
            // any) before we overwrite it with the freshly-computed
            // one. Same rename-safety contract as the Advanced editor:
            // the snapshot chain on storage stays addressable
            // by its original id even if the user later renames the
            // backup. New backups (no prior name) get the seed set
            // from the just-assigned name below.
            if (string.IsNullOrEmpty(Working.SnapshotIdSeed) && !string.IsNullOrEmpty(Working.Name))
                Working.SnapshotIdSeed = Working.Name;

            // Only auto-name when there's no name yet. Earlier this
            // call ran unconditionally with a candidate-taken predicate
            // that didn't exclude Working.Id — so re-saving an Easy
            // backup saw its OWN name as taken and renamed it with a
            // fresh suffix on every save (the user's chosen name
            // churned visibly). Now: keep the existing Name on edits
            // and only generate one for genuinely-new backups. The
            // collision predicate also excludes the current backup so
            // a future generated-name path can't match itself.
            if (string.IsNullOrEmpty(Working.Name))
            {
                Working.Name = NameGenerator.ForBackup(
                    sourcePaths,
                    candidate => ServiceLocator.Config.Current.Backups
                        .Any(b => b.Id != Working.Id
                                  && string.Equals(b.Name?.Trim(), candidate, StringComparison.OrdinalIgnoreCase)));
            }

            // New-backup fallback for the seed: pre-assignment block
            // didn't fire because there was no prior name. Use the
            // just-computed name (same value, no rename hazard).
            if (string.IsNullOrEmpty(Working.SnapshotIdSeed))
                Working.SnapshotIdSeed = Working.Name;

            // Only folders inside a source stay left out (U302).
            Working.FiltersText = PickerExclusions.Prune(EasyFilters(Working, ApplyRecommendedExclusions), sourcePaths);

            // Persist + register schedule.
            // Stamp the mode the user committed in so a future Edit
            // reopens the wizard rather than the Advanced editor.
            Working.LastEditMode = BackupEditMode.Easy;
            // Upsert by id: when the user toggled Advanced→Easy mid-edit,
            // Working.Id already exists in config and a plain Add would
            // produce a duplicate entry. FindIndex+replace covers both
            // new and edit cases without divergent code paths.
            await ServiceLocator.Config.SaveBackupEditAsync(Working);
            try
            {
                // Use the running-exe path. UpsertTask wraps it with a
                // literal-data task action + stub fallback,
                // and CanonicalInstaller.ReupsertIfExePathChanged fixes
                // every task on the next launch if the user moves the
                // exe.
                var actualExe = Environment.ProcessPath
                    ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
                ServiceLocator.Scheduler.UpsertTask(Working, actualExe);
            }
            catch (ChangesNeedApprovalException ex)
            {
                // Access is on: Your backups asks Windows to approve the
                // change right after this window closes, then registers the
                // schedule. A warning here would be stale a moment later (U043).
                _log.Information("Onboarding: schedule waits for the approval asked next: {Reason}", ex.Message);
            }
            catch (Exception ex)
            {
                // Surface the failure to the user — silently swallowing
                // it left the user thinking their backup was scheduled
                // when in fact no Task Scheduler entry exists. The
                // backup is still saved to config + a manual "Run now"
                // works, but auto-runs won't fire until the user
                // re-saves the backup.
                _log.Warning(ex, "Onboarding: schedule registration failed");
                // Fire-and-forget guarded against unobserved-task escape.
                var name = Working.Name;
                var reason = ex.Message;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ServiceLocator.Notifier.NotifyAsync(
                            // One message, stated once: the reason, then what still works.
                            title: Tr.Format("Code_Onboarding_WasSavedButIsntScheduled", name),
                            detail: Tr.Format("Code_Onboarding_YouCanStillRunIt", reason.TrimEnd('.')),
                            severity: NotificationSeverity.Failure);
                    }
                    catch (Exception nx) { _log.Warning(nx, "NotifyAsync (onboarding schedule) threw"); }
                });
            }

            // Optional: install the Explorer right-click verb.
            if (InstallShellExtension)
            {
                var ok = ShellIntegrationService.Install();
                if (!ok)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await ServiceLocator.Notifier.NotifyAsync(
                                Tr.Get("Code_Onboarding_CouldntAddExplorerRightClick"),
                                Tr.Get("Code_Onboarding_WeTriedToAddRestore"),
                                NotificationSeverity.Warning);
                        }
                        catch (Exception nx) { _log.Warning(nx, "NotifyAsync (shell-ext) threw"); }
                    });
                }
            }

            _log.Information(
                "Onboarding finished: backup={Name} sources={SourceCount} destinations={DestCount} freq={Freq} excludes={Excludes} shellExt={ShellExt}",
                Working.Name, sourcePaths.Count, SelectedDestinations.Count,
                Frequency, ApplyRecommendedExclusions, InstallShellExtension);

            // Kick off the first run only if the user picked "Save and
            // run my first backup". The "Save" button persists + schedules
            // but doesn't run immediately — useful when the next-fire
            // window is hours away and the user just wants the schedule
            // wired up. Either way, we set exactly one of the two flags
            // so the parent can route correctly.
            // After saving, so the approval covers this backup, and before the
            // first run, so that run can already include files in use.
            if (AdministratorAccess.WillApply(Working.UseVss))
            {
                SaveStatus = Tr.Get("Code_Onboarding_WaitingForWindowsApproval");
                AdministratorAccessError = await AdministratorAccess.ApplyIfChosenAsync(Working.UseVss);
            }

            if (runImmediately)
            {
                SavedAndRan = true;
                // Wrap in Task.Run with a catch-all so the discarded
                // Task can never raise UnobservedTaskException and crash
                // the process at GC time. The wizard closes immediately
                // after this point, so we deliberately use
                // CancellationToken.None — the run should outlive the
                // wizard's lifetime.
                var working = Working;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Starting the first backup is the go-ahead for a new
                        // backup on an external drive (U117); asks only when the
                        // drive should already hold this backup.
                        if (!await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => DriveConfirmation.ConfirmAsync(working, null))) return;
                        await DesktopBackupRun.RunAsync(working, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _log.Error(ex, "Onboarding first-run threw for {Name}", working.Name);
                    }
                });
            }
            else
            {
                SavedNoRun = true;
            }
        }
        finally
        {
            SaveBusy = false;
            SaveStatus = "";
        }
    }

    private static Avalonia.Controls.Window? Owner()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime l)
            return l.MainWindow;
        return null;
    }
}
