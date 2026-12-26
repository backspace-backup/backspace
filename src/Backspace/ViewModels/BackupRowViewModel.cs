using System;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Backspace.Models;

namespace Backspace.ViewModels;

/// <summary>The counts above the list of backups (U445); each backup is in
/// one of them, or only in All while its history is being read.</summary>
public enum BackupGroup { All, Failed, Attention, Running, NotRunYet, Healthy }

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

    [ObservableProperty] private string _name = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastRunState), nameof(LastRunAge))]
    private string _lastRun = "";
    /// <summary>"Failed", and " · 1h ago" where there is room for it.</summary>
    public string LastRunState => Parted(LastRun).First;
    public string LastRunAge => Parted(LastRun).After;
    [ObservableProperty] private string _lastRunTooltip = "";
    /// <summary>The text's colour: the Last backup tile's.</summary>
    [ObservableProperty] private string _lastRunTone = "idle";
    [ObservableProperty] private string _lastRunIcon = "idle";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthState), nameof(HealthAge))]
    private string _health = "";
    public string HealthState => Parted(Health).First;
    public string HealthAge => Parted(Health).After;

    private static (string First, string After) Parted(string text)
        => text.IndexOf(" · ", StringComparison.Ordinal) is var at and > 0 ? (text[..at], text[at..]) : (text, "");
    [ObservableProperty] private string _healthTooltip = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthNeedsAttention))]
    private string _healthTone = "never";
    public bool HealthNeedsAttention => HealthTone is "fail" or "stale";
    [ObservableProperty] private string _destination = "";
    [ObservableProperty] private DestinationKind _destinationKind;
    /// <summary>"+1" when it backs up to more than the destination named.</summary>
    [ObservableProperty] private string _moreDestinations = "";
    [ObservableProperty] private string _destinationTooltip = "";
    [ObservableProperty] private string _nextRun = "";
    /// <summary>" · Daily", quieter after the time.</summary>
    [ObservableProperty] private string _nextRunPeriod = "";
    [ObservableProperty] private string _nextRunTooltip = "";
    /// <summary>The line along the row's foot while a backup or check runs.</summary>
    [ObservableProperty] private bool _showsProgress;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private BackupGroup _group;

    internal DateTime? NextRunAt { get; private set; }

    /// <summary>Reads the card again; the list hears when a change may move
    /// the row or its count.</summary>
    internal void Refresh()
    {
        var before = (Name, Group, LastRun, LastRunTone, Health, HealthTone, Destination, MoreDestinations, NextRunAt);
        Name = Card.Name;
        LastRun = Card.RowLastRun;
        LastRunTooltip = Card.RowLastRunTooltip;
        LastRunTone = Card.StatusClass;
        LastRunIcon = Card.RunIconClass;
        Health = Card.RowHealth;
        HealthTooltip = Card.RowHealthTooltip;
        HealthTone = Card.ShowsHealthActivity ? "running" : Card.VerifyClass;
        var first = Card.Destinations.FirstOrDefault();
        Destination = first?.Name ?? "";
        DestinationKind = first?.Kind ?? DestinationKind.LocalFolder;
        MoreDestinations = Card.Destinations.Count > 1 ? "+" + (Card.Destinations.Count - 1).ToString(System.Globalization.CultureInfo.CurrentCulture) : "";
        DestinationTooltip = string.Join("\n", Card.Destinations.Select(d => d.DisplayLabel == d.Name ? d.Name : d.Name + " · " + d.DisplayLabel));
        var next = Card.RowNextRun;
        NextRunAt = next.At;
        NextRun = next.When;
        NextRunPeriod = next.Period.Length > 0 ? " · " + next.Period : "";
        NextRunTooltip = Card.NextRunLabel;
        ShowsProgress = Card.IsBackingUp && !Card.IsQueued || Card.ShowsCheckProgress && Card.CheckProgressKnown;
        Progress = Card.ShowsCheckProgress ? Card.CheckPercent : Card.OverallPercent;
        Group = Card.RowGroup;
        if (before != (Name, Group, LastRun, LastRunTone, Health, HealthTone, Destination, MoreDestinations, NextRunAt)) List.OnRowChanged();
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
