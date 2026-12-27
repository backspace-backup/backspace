using System;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Backspace.Localization;
using Backspace.Models;

namespace Backspace.ViewModels;

/// <summary>The counts above the list of backups (U445). Failed, Attention,
/// NotRunYet and Healthy are what the notice above the cards says of a backup,
/// also while it runs again (U379); Running and Queued are what it does now.</summary>
public enum BackupGroup { All, Failed, Attention, Running, Queued, NotRunYet, Healthy }

/// <summary>One row of the list of backups (U445): its card in a few words,
/// the card itself when the row is open, and its box while selecting.</summary>
public sealed partial class BackupRowViewModel : ObservableObject, IDisposable
{
    public BackupCardViewModel Card { get; }
    public BackupListViewModel List { get; }

    internal BackupRowViewModel(BackupCardViewModel card, BackupListViewModel list)
    {
        Card = card;
        List = list;
        card.PropertyChanged += OnCardChanged;
        card.Destinations.CollectionChanged += OnDestinationsChanged;
        Refresh();
    }

    public void Dispose()
    {
        Card.PropertyChanged -= OnCardChanged;
        Card.Destinations.CollectionChanged -= OnDestinationsChanged;
    }

    // A check's run tells its card from its own thread.
    private void OnCardChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Refresh();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Refresh);
    }
    private void OnDestinationsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Refresh();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RunName), nameof(StopName), nameof(RestoreName), nameof(EditName), nameof(MoreName), nameof(SpokenLabel))]
    private string _name = "";
    // What a screen reader says: fifty buttons named "Run now" say nothing.
    public string RunName => Tr.Format("Code_BackupList_RunOf", Name);
    public string StopName => Tr.Format("Code_BackupList_StopOf", Name);
    public string RestoreName => Tr.Format("Code_BackupList_RestoreOf", Name);
    public string EditName => Tr.Format("Code_BackupList_EditOf", Name);
    public string MoreName => Tr.Format("Code_BackupList_MoreOf", Name);
    public string SpokenLabel => Tr.Format("Code_BackupList_RowSpoken", Name, LastRun, Card.RowHealth, NextRun + NextRunPeriod);
    /// <summary>How often it runs, in the row's words; "Manual only" for one that doesn't.</summary>
    internal string ScheduleWord => HasNoDestination ? "" : NextRunPeriod.Length > 0 ? NextRunPeriod[" · ".Length..] : NextRun;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastRunState), nameof(LastRunAge), nameof(LastRunShortAge), nameof(SpokenLabel))]
    private string _lastRun = "";
    /// <summary>"Failed", and " · 1h ago" where there is room for it.</summary>
    public string LastRunState => Parted(LastRun).First;
    public string LastRunAge => Parted(LastRun).After;
    /// <summary>" · 1h" where the age has no room for its "ago".</summary>
    public string LastRunShortAge => Shorter(LastRunAge);
    [ObservableProperty] private string _lastRunTooltip = "";
    /// <summary>The text's colour: the Last backup tile's.</summary>
    [ObservableProperty] private string _lastRunTone = "idle";
    [ObservableProperty] private string _lastRunIcon = "idle";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthState), nameof(HealthAge), nameof(HealthShortAge), nameof(SpokenLabel))]
    private string _health = "";
    public string HealthState => Parted(Health).First;
    public string HealthAge => Parted(Health).After;
    public string HealthShortAge => Shorter(HealthAge);

    // "vor {0}", "il y a {0}", "{0} ago".
    private static string Shorter(string age)
    {
        var around = Tr.Get("Code_BackupList_AgoPattern").Split("{0}");
        var start = " · " + around[0];
        return age.Length > start.Length + around[1].Length && age.StartsWith(start, StringComparison.Ordinal) && age.EndsWith(around[1], StringComparison.Ordinal)
            ? " · " + age[start.Length..^around[1].Length] : age;
    }

    private static (string First, string After) Parted(string text)
        => text.IndexOf(" · ", StringComparison.Ordinal) is var at and > 0 ? (text[..at], text[at..]) : (text, "");
    [ObservableProperty] private string _healthTooltip = "";
    [ObservableProperty]
    private string _healthTone = "never";
    /// <summary>Its tone, or a clock for a check waiting its turn and a dash
    /// where no check is set up.</summary>
    [ObservableProperty] private string _healthIcon = "never";
    [ObservableProperty] private string _destination = "";
    [ObservableProperty] private DestinationKind _destinationKind;
    [ObservableProperty] private bool _hasNoDestination;
    /// <summary>"+1" when it backs up to more than the destination named.</summary>
    [ObservableProperty] private string _moreDestinations = "";
    [ObservableProperty] private string _destinationTooltip = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpokenLabel))]
    private string _nextRun = "";
    /// <summary>" · Daily", quieter after the time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpokenLabel))]
    private string _nextRunPeriod = "";
    [ObservableProperty] private string _nextRunTooltip = "";
    /// <summary>The line along the row's foot while a backup or check runs.</summary>
    [ObservableProperty] private bool _showsProgress;
    [ObservableProperty] private double _progress;
    /// <summary>Failed, needing attention, not run yet or healthy; All while
    /// that isn't known.</summary>
    [ObservableProperty] private BackupGroup _group;
    /// <summary>Running or Queued; All for neither.</summary>
    internal BackupGroup Doing { get; private set; }

    /// <summary>Whether a count above the list counts it.</summary>
    internal bool IsIn(BackupGroup group) => group == BackupGroup.All || Group == group || Doing == group;

    internal DateTime? NextRunAt { get; private set; }

    /// <summary>Reads the card again; the list hears when a change may move
    /// the row or its count.</summary>
    internal void Refresh()
    {
        var before = (Name, (Group, Doing), LastRun, LastRunTone, Health, HealthTone, Destination, MoreDestinations, NextRunAt);
        Name = Card.Name;
        HasNoDestination = Card.HasNoDestination;
        if (Card.IsSetupNeeded)
            (LastRun, LastRunTooltip, LastRunTone, LastRunIcon) = (Card.RowLastRun, Tr.Shown(Card.RowLastRunTooltip), "warn", "warn");
        // Without a health or destination column, a small window says here what
        // a check does now, and that a good backup's check failed or it has no
        // destination any more.
        else if (List.IsNarrow && Card.ShowsHealthActivity && !Card.ShowsRunInLastBackup)
            (LastRun, LastRunTooltip, LastRunTone, LastRunIcon) = (Card.RowHealth, Card.RowHealthTooltip, "running", Card.IsQueued ? "queued" : "running");
        else if (List.IsNarrow && Card.StatusClass == "ok" && HasNoDestination)
            (LastRun, LastRunTooltip, LastRunTone, LastRunIcon) = (Tr.Get("Code_BackupList_NoDestination"), Tr.Get("Code_Health_ItHasNoDestination"), "warn", "warn");
        else if (List.IsNarrow && Card.StatusClass == "ok" && Card.RowCheckAlert is { } alert)
            (LastRun, LastRunTooltip, LastRunTone, LastRunIcon) = (alert.Text, Card.RowHealthTooltip, alert.Failed ? "fail" : "warn", alert.Failed ? "fail" : "warn");
        else
            (LastRun, LastRunTooltip, LastRunTone, LastRunIcon) = (Card.RowLastRun, Card.RowLastRunTooltip, Card.StatusClass, Card.IsQueued && !Card.ShowsHealthActivity ? "queued" : Card.RunIconClass);
        Health = Card.RowHealthShort;
        HealthTooltip = Card.RowHealthTooltip;
        HealthTone = Card.ShowsHealthActivity ? "running" : Card.VerifyClass;
        HealthIcon = Card.ShowsHealthActivity && Card.IsQueued ? "queued" : Card.RowHasNoChecks ? "none" : HealthTone;
        var first = Card.Destinations.FirstOrDefault();
        Destination = first?.Name ?? (HasNoDestination ? Tr.Get("Code_BackupList_NoDestination") : "");
        DestinationKind = first?.Kind ?? DestinationKind.LocalFolder;
        MoreDestinations = Card.Destinations.Count > 1 ? "+" + (Card.Destinations.Count - 1).ToString(System.Globalization.CultureInfo.CurrentCulture) : "";
        DestinationTooltip = HasNoDestination ? Tr.Get("Code_Health_ItHasNoDestination") : string.Join("\n", Card.Destinations.Select(d => d.DisplayLabel == d.Name ? d.Name : d.Name + " · " + d.DisplayLabel));
        var next = Card.RowNextRun;
        NextRunAt = next.At;
        NextRun = next.When;
        NextRunPeriod = next.Period.Length > 0 ? " · " + next.Period : "";
        NextRunTooltip = HasNoDestination ? Tr.Get("Code_Health_ItHasNoDestination") : Card.NextRunLabel;
        ShowsProgress = Card.IsBackingUp && !Card.IsQueued || Card.ShowsCheckProgress && Card.CheckProgressKnown;
        Progress = Card.ShowsCheckProgress ? Card.CheckPercent : Card.OverallPercent;
        Group = Card.RowGroup;
        Doing = Card.IsRunning && Card.IsQueued ? BackupGroup.Queued : Card.IsRunning || Card.ShowsTestRestore ? BackupGroup.Running : BackupGroup.All;
        if (before != (Name, (Group, Doing), LastRun, LastRunTone, Health, HealthTone, Destination, MoreDestinations, NextRunAt)) List.OnRowChanged();
    }

    /// <summary>The row shows its backup's card beneath it; one at a time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenCard))]
    private bool _isOpen;
    /// <summary>The card is only built while the row is open.</summary>
    public BackupCardViewModel? OpenCard => IsOpen ? Card : null;
    partial void OnIsOpenChanged(bool value) { if (value) List.OnRowOpened(this); }

    [ObservableProperty] private bool _isSelected;
    partial void OnIsSelectedChanged(bool value) => List.OnSelectionChanged();

    /// <summary>Whether a search finds it: every word is in its name, its
    /// destinations or its sources.</summary>
    internal bool Matches(string[] words) => words.All(word => Contains(Card.Name, word)
        || Card.Destinations.Any(d => Contains(d.Name, word) || Contains(d.DisplayLabel, word))
        || Card.Sources.Any(s => Contains(s.Path, word)));

    private static bool Contains(string text, string word)
        => System.Globalization.CultureInfo.CurrentCulture.CompareInfo.IndexOf(text, word,
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0;
}
