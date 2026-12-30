using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Models;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>Where a version picked from the right-click entry goes (U351).</summary>
public enum ItemPlacementChoice
{
    /// <summary>Beside the current one, under a new name: nothing is replaced.</summary>
    Beside,
    /// <summary>Where it is, replacing the current one.</summary>
    Replace,
    /// <summary>Into another folder, under its own name.</summary>
    Elsewhere,
}

/// <summary>
/// The right-click entry "Restore an older version" (U351, owner, 8 December
/// 2026: "Right click to restore an older version should open backspace's
/// restore menu for the selected item (file or folder), with the snapshot
/// selector, so then people can quickly restore the file they need, in place
/// of existing, or somewhere else or with a different name"). One file or
/// folder, the backups that hold it, newest first, each with that version's
/// size and modified time, and where to put the one picked.
/// </summary>
public sealed partial class ItemVersionsViewModel : ObservableObject
{
    private readonly Func<ItemVersionsViewModel, Task> _restore;
    private CancellationTokenSource? _load;
    private bool _userPicked;
    /// <summary>The snapshot the person picked, picked again when the versions
    /// are read again: Try again after a failed restore had moved to the
    /// newest one, which Replace then put over the file (U463).</summary>
    private string? _picked;
    private bool _choosing;

    public ItemVersionsViewModel(string itemPath, Backup backup, string sourcePath, Func<ItemVersionsViewModel, Task> restore)
    {
        _restore = restore;
        ItemPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(itemPath));
        Backup = backup;
        SourcePath = sourcePath;
        RelativePath = Relative(sourcePath, ItemPath);
        IsFolder = Directory.Exists(ItemPath);
        var name = Path.GetFileName(ItemPath);
        ItemName = string.IsNullOrEmpty(name) ? ItemPath : name;
        foreach (var target in backup.Targets)
            if (ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == target.DestinationId) is { } destination)
                Destinations.Add(destination);
        _selectedDestination = Destinations.FirstOrDefault();
    }

    public string ItemPath { get; }
    public string ItemName { get; }
    /// <summary>The name a copy gets. A drive ("D:\"), the root of a share or
    /// "/" has none: used as it is, it replaced the folder chosen, and a copy
    /// meant for another drive was written onto that one (review, 30 December
    /// 2026, U463).</summary>
    public string PlaceName => NameToPlace(ItemPath);
    internal static string NameToPlace(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Length > 0) return name;
        name = path.TrimEnd('\\', '/').TrimEnd(':');
        name = name[(name.LastIndexOfAny(['\\', '/', ':']) + 1)..];
        return name.Length > 0 ? name : "root";
    }
    public Backup Backup { get; }
    public string SourcePath { get; }
    /// <summary>Source-relative, forward slashes; "" for the source itself.</summary>
    public string RelativePath { get; }
    public bool IsFolder { get; }

    public string Title => Tr.Format("Code_ItemVersions_OlderVersionsOf", ItemName);
    public string FromLine => Tr.Format("Code_ItemVersions_Backup", ItemPath, Backup.Name);

    public ObservableCollection<Destination> Destinations { get; } = new();
    public bool HasSeveralDestinations => Destinations.Count > 1;
    [ObservableProperty] private Destination? _selectedDestination;

    public ObservableCollection<ItemVersionRow> Versions { get; } = new();
    [ObservableProperty] private ItemVersionRow? _selectedVersion;
    [ObservableProperty] private bool _loading;
    [ObservableProperty] private string _loadingText = "";
    [ObservableProperty] private string? _loadError;
    /// <summary>Why the backups can't be read, and what the button beside it does (U367).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoadErrorAction))] private DestinationTrouble? _loadTrouble;
    public string? LoadErrorAction => LoadTrouble?.ActionLabel;
    [RelayCommand]
    private async Task FixLoadErrorAsync() { if (LoadTrouble is { } trouble) await LoadAgainAsync(trouble); }

    /// <summary>Reads the versions again, after opening the destination when
    /// that is what <paramref name="trouble"/> needs.</summary>
    internal async Task LoadAgainAsync(DestinationTrouble trouble)
    {
        if (SelectedDestination is not { } destination) return;
        if (trouble.Action != TroubleAction.TryAgain)
        {
            if (await RestoreViewModel.OpenDestinationAsync(destination, trouble.Reason) is not { } saved) return;
            var at = Destinations.IndexOf(destination);
            if (at >= 0) Destinations[at] = saved;
            // Reads the versions, as choosing it in the list does.
            if (!ReferenceEquals(SelectedDestination, saved)) { SelectedDestination = saved; return; }
        }
        await LoadAsync();
    }
    public bool ShowNoVersions => !Loading && LoadError is null && Versions.Count == 0;
    /// <summary>Where it should go, and the button, only once there is a
    /// version to restore (U409: not under "no backup holds this file").</summary>
    public bool ShowPlacement => Versions.Count > 0;
    public string NoVersionsText => IsFolder
        ? Tr.Get("Code_ItemVersions_NoBackupOnThisDestination")
        : Tr.Get("Code_ItemVersions_NoBackupOnThisDestination2");

    [ObservableProperty] private ItemPlacementChoice _choice = ItemPlacementChoice.Beside;
    [ObservableProperty] private string _otherFolder = "";

    public bool ChoiceBeside { get => Choice == ItemPlacementChoice.Beside; set { if (value) Choice = ItemPlacementChoice.Beside; } }
    public bool ChoiceReplace { get => Choice == ItemPlacementChoice.Replace; set { if (value) Choice = ItemPlacementChoice.Replace; } }
    public bool ChoiceElsewhere { get => Choice == ItemPlacementChoice.Elsewhere; set { if (value) Choice = ItemPlacementChoice.Elsewhere; } }

    /// <summary>The name a copy beside the current one gets.</summary>
    public string BesideName => SelectedVersion is { } v ? CopyName(PlaceName, v.NameTime, IsFolder) : CopyName(PlaceName, DateTime.Now, IsFolder);
    public string BesideLabel => Tr.Format("Code_ItemVersions_BesideItAs", BesideName);
    public string BesideHelp => IsFolder
        ? Tr.Get("Code_ItemVersions_NothingIsReplacedTheFolder")
        : Tr.Get("Code_ItemVersions_NothingIsReplacedYouGet");
    public string ReplaceLabel => IsFolder ? Tr.Get("Code_ItemVersions_InPlaceReplacingWhatChanged") : Tr.Get("Code_ItemVersions_InPlaceReplacingTheCurrent");
    public string ReplaceHelp => IsFolder
        ? Tr.Get("Code_ItemVersions_ItsFilesComeBackAs")
        : Tr.Get("Code_ItemVersions_TheCurrentFileIsReplaced");
    public string ElsewhereLabel => Tr.Get("Code_ItemVersions_InAnotherFolder");
    public string ElsewhereHelp => OtherFolder.Trim().Length == 0
        ? Tr.Format("Code_ItemVersions_ChooseTheFolderGoesInto", PlaceName)
        : Tr.Format("Code_ItemVersions_GoesIntoWithANumber", PlaceName, OtherFolder.Trim());

    public string RestoreLabel => Choice switch
    {
        ItemPlacementChoice.Replace => IsFolder ? Tr.Get("Code_ItemVersions_RestoreInPlace") : Tr.Format("Code_ItemVersions_Replace", ItemName),
        ItemPlacementChoice.Elsewhere => Tr.Get("Code_ItemVersions_RestoreThere"),
        _ => Tr.Get("Code_ItemVersions_RestoreACopy"),
    };

    public bool CanRestore => SelectedVersion is not null && SelectedDestination is not null && !Running
        && (Choice != ItemPlacementChoice.Elsewhere || OtherFolder.Trim().Length > 0);
    [ObservableProperty] private bool _running;

    partial void OnChoiceChanged(ItemPlacementChoice value)
    {
        OnPropertyChanged(nameof(ChoiceBeside)); OnPropertyChanged(nameof(ChoiceReplace)); OnPropertyChanged(nameof(ChoiceElsewhere));
        OnPropertyChanged(nameof(RestoreLabel)); OnPropertyChanged(nameof(CanRestore));
        RestoreCommand.NotifyCanExecuteChanged();
    }
    partial void OnOtherFolderChanged(string value)
    {
        OnPropertyChanged(nameof(ElsewhereHelp)); OnPropertyChanged(nameof(CanRestore));
        RestoreCommand.NotifyCanExecuteChanged();
    }
    partial void OnSelectedVersionChanged(ItemVersionRow? value)
    {
        // A pick in the list is the person's: a later default doesn't move it.
        if (!_choosing && value is not null) (_userPicked, _picked) = (true, value.Revision.SnapshotId);
        OnPropertyChanged(nameof(BesideName)); OnPropertyChanged(nameof(BesideLabel)); OnPropertyChanged(nameof(CanRestore));
        RestoreCommand.NotifyCanExecuteChanged();
    }
    partial void OnRunningChanged(bool value) { OnPropertyChanged(nameof(CanRestore)); RestoreCommand.NotifyCanExecuteChanged(); }
    partial void OnLoadingChanged(bool value) { OnPropertyChanged(nameof(ShowNoVersions)); OnPropertyChanged(nameof(ShowPlacement)); }
    partial void OnLoadErrorChanged(string? value) { OnPropertyChanged(nameof(ShowNoVersions)); OnPropertyChanged(nameof(ShowPlacement)); }
    partial void OnSelectedDestinationChanged(Destination? value) { if (value is not null) _ = LoadAsync(); }

    [RelayCommand(CanExecute = nameof(CanRestore))]
    private async Task RestoreAsync()
    {
        Running = true;
        try { await _restore(this); }
        finally { Running = false; }
    }

    /// <summary>The page was left: the versions not read yet are no longer
    /// asked for, each being a command to the destination (U438).</summary>
    internal void StopReading()
    {
        try { _load?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Reads the backups that hold the item, newest first: the dates
    /// at once, then each version's size and modified time (four backups read
    /// at a time), then versions that didn't change are folded into the
    /// first backup that held them.</summary>
    public async Task LoadAsync()
    {
        StopReading();
        var cts = _load = new CancellationTokenSource();
        var ct = cts.Token;
        var destination = SelectedDestination;
        if (destination is null) return;
        var storage = Backup.Targets.FirstOrDefault(t => t.DestinationId == destination.Id)?.StorageName ?? "default";
        _choosing = true;
        Versions.Clear();
        SelectedVersion = null;
        _choosing = false;
        _userPicked = false;
        LoadError = null;
        LoadTrouble = null;
        Loading = true;
        LoadingText = Tr.Format("Code_ItemVersions_ReadingTheBackupsOn", destination.Name);
        OnPropertyChanged(nameof(ShowNoVersions)); OnPropertyChanged(nameof(ShowPlacement));
        try
        {
            var engine = ServiceLocator.Engine;
            // Its drive missing, or no network: said at once, not after a wait.
            if (await Task.Run(() => DestinationTrouble.Known(destination), ct) is { } away)
            {
                if (!ct.IsCancellationRequested) { LoadError = away.Reason; LoadTrouble = away; }
                return;
            }
            var snapshots = await engine.ListHistoryAsync(Backup, SourcePath, destination, storage, ct);
            if (ct.IsCancellationRequested) return;
            var rows = snapshots.OrderByDescending(s => s.CreatedUtc).Select(s => new ItemVersionRow(s)).ToList();
            foreach (var row in rows) Versions.Add(row); OnPropertyChanged(nameof(ShowPlacement));
            if (!string.IsNullOrEmpty(_picked) && rows.FirstOrDefault(r => r.Revision.SnapshotId == _picked) is { } again) SelectedVersion = again;
            SelectDefault();
            var (parent, name) = Split(RelativePath);
            var done = 0;
            Exception? failure = null;
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(rows.Select(async row =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    if (RelativePath.Length == 0) { await Dispatcher.UIThread.InvokeAsync(row.SetWhole); return; }
                    // A folder that couldn't be read is not one without the
                    // file: "no backup holds this file" was said when the
                    // network dropped (review, 29 December 2026, U463).
                    var unreadable = false;
                    var listing = await engine.ListSnapshotDirectoryAsync(Backup, SourcePath, destination, storage,
                        row.Revision.Number, parent, ct, row.Revision.SnapshotId, () => unreadable = true);
                    if (listing is null && unreadable) throw new IOException("The backup engine could not list this folder. Open Activity & logs for details.");
                    var entry = listing?.FirstOrDefault(e => e.Name == name)
                        ?? listing?.FirstOrDefault(e => string.Equals(e.Name, name, DownloadsRelocation.PathComparison));
                    await Dispatcher.UIThread.InvokeAsync(() => row.Set(entry, Current));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLogger.For<ItemVersionsViewModel>().Warning(ex, "Reading {Item} in backup #{Number} failed", RelativePath, row.Revision.Number);
                    failure ??= ex;
                    await Dispatcher.UIThread.InvokeAsync(() => row.Unreadable());
                }
                finally
                {
                    gate.Release();
                    var n = Interlocked.Increment(ref done);
                    Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) LoadingText = Tr.Format("Code_ItemVersions_ReadingTheBackupsOnOf", destination.Name, n, rows.Count); });
                }
            }));
            if (ct.IsCancellationRequested) return;
            if (failure is not null && rows.All(r => r.Unread))
            {
                Versions.Clear();
                SelectedVersion = null;
                throw failure;
            }
            Fold();
            SelectDefault();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.For<ItemVersionsViewModel>().Warning(ex, "Listing versions of {Item} failed", ItemPath);
            var trouble = await Task.Run(() => DestinationTrouble.Of(destination, ex, text => Tr.Format("Code_ItemVersions_BackspaceCouldntReadTheBackups", destination.Name, text)));
            if (!ct.IsCancellationRequested) { LoadError = trouble.Reason; LoadTrouble = trouble; }
        }
        finally
        {
            if (ReferenceEquals(_load, cts)) { Loading = false; OnPropertyChanged(nameof(ShowNoVersions)); OnPropertyChanged(nameof(ShowPlacement)); }
        }
    }

    /// <summary>The item as it is now, to tell a version that differs from it.</summary>
    private (long Size, DateTime ModifiedUtc)? Current
    {
        get
        {
            try
            {
                if (IsFolder || !File.Exists(ItemPath)) return null;
                var info = new FileInfo(ItemPath);
                return (info.Length, info.LastWriteTimeUtc);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>Drops backups without the item, and folds a file's versions
    /// that didn't change into the first backup that held them.</summary>
    internal void Fold()
    {
        var picked = SelectedVersion;
        var kept = new List<ItemVersionRow>();
        // Oldest first: each version is kept at the first backup that held it.
        ItemVersionRow? previous = null;
        foreach (var row in Versions.Reverse())
        {
            if (row.Missing) continue;
            if (!IsFolder && previous is not null && row.SameContentAs(previous))
            {
                previous.AlsoIn++;
                if (ReferenceEquals(picked, row)) picked = previous;
                continue;
            }
            kept.Add(row);
            previous = row;
        }
        kept.Reverse();
        _choosing = true;
        try
        {
            Versions.Clear();
            foreach (var row in kept) { row.Refresh(); Versions.Add(row); }
            SelectedVersion = picked is not null && kept.Contains(picked) ? picked : null;
        }
        finally { _choosing = false; }
        OnPropertyChanged(nameof(ShowNoVersions)); OnPropertyChanged(nameof(ShowPlacement));
    }

    /// <summary>The newest version that differs from the current file, until
    /// the person picks one.</summary>
    private void SelectDefault()
    {
        if (_userPicked && SelectedVersion is not null) return;
        _choosing = true;
        try { SelectedVersion = Versions.FirstOrDefault(v => !v.Missing && !v.Unread && !v.SameAsCurrent)
            ?? Versions.FirstOrDefault(v => !v.Missing && !v.Unread) ?? Versions.FirstOrDefault(v => !v.Missing); }
        finally { _choosing = false; }
    }

    internal static (string Parent, string Name) Split(string relative)
    {
        var slash = relative.LastIndexOf('/');
        return slash < 0 ? ("", relative) : (relative[..slash], relative[(slash + 1)..]);
    }

    internal static string Relative(string sourcePath, string itemPath)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath));
        var item = Path.TrimEndingDirectorySeparator(Path.GetFullPath(itemPath));
        // A drive or "/" keeps its separator ("D:\"): a file on it starts
        // right after, not one character later (U409).
        var start = Path.EndsInDirectorySeparator(source) ? source.Length : source.Length + 1;
        return item.Length <= source.Length ? "" : SnapshotPaths.Slashes(item[start..]);
    }

    /// <summary>"report (2026-12-05 14.02).docx", "Projects (2026-12-05 20.00)":
    /// the version's time, sortable, valid on every system.</summary>
    internal static string CopyName(string name, DateTime localTime, bool folder)
    {
        var stamp = localTime.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
        var extension = folder ? "" : Path.GetExtension(name);
        var stem = extension.Length > 0 && extension.Length < name.Length ? name[..^extension.Length] : name;
        if (extension.Length == name.Length) extension = "";
        return $"{stem} ({stamp}){extension}";
    }

    /// <summary>The path in <paramref name="folder"/> for <paramref name="name"/>,
    /// with " (2)", " (3)"… added when it is taken.</summary>
    internal static string FreePath(string folder, string name, bool isFolder)
    {
        var path = Path.Combine(folder, name);
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var extension = isFolder ? "" : Path.GetExtension(name);
        var stem = extension.Length > 0 && extension.Length < name.Length ? name[..^extension.Length] : name;
        for (var n = 2; ; n++)
        {
            path = Path.Combine(folder, $"{stem} ({n}){extension}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
    }
}

/// <summary>One backup holding the item, with that version's details once read.</summary>
public sealed partial class ItemVersionRow : ObservableObject
{
    public ItemVersionRow(RevisionSummary revision)
    {
        Revision = revision;
        _detail = Tr.Get("Code_ItemVersions_Reading");
    }

    public RevisionSummary Revision { get; }
    /// <summary>A file's version reads by when it was last changed; a folder
    /// (or a version not read yet) by when it was backed up.</summary>
    public string WhenLabel => Size is not null && ModifiedUtc is { } modified
        ? HumanFormat.When(modified.ToLocalTime()) : HumanFormat.When(Revision.CreatedUtc.ToLocalTime());
    [ObservableProperty] private string _detail;
    [ObservableProperty] private bool _sameAsCurrent;
    public bool Missing { get; private set; }
    public bool Known { get; private set; }
    public long? Size { get; private set; }
    public DateTime? ModifiedUtc { get; private set; }
    /// <summary>Later backups that held this same version.</summary>
    public int AlsoIn { get; set; }

    /// <summary>The time a copy's name carries: the version's own modified
    /// time for a file, the backup's for a folder.</summary>
    public DateTime NameTime => (Size is not null && ModifiedUtc is { } modified ? modified : Revision.CreatedUtc).ToLocalTime();

    internal void Set(RevisionDirEntry? entry, (long Size, DateTime ModifiedUtc)? current)
    {
        Known = true;
        if (entry is null) { Missing = true; Detail = Tr.Get("Code_ItemVersions_NotInThisBackup"); return; }
        Size = entry.IsDirectory ? null : entry.SizeBytes;
        ModifiedUtc = entry.ModifiedUtc == default ? null : entry.ModifiedUtc;
        SameAsCurrent = current is { } now && Size == now.Size && ModifiedUtc is { } m && Math.Abs((m - now.ModifiedUtc).TotalSeconds) < 2;
        Refresh();
    }

    private bool _whole;

    internal void SetWhole()
    {
        Known = true;
        _whole = true;
        Refresh();
    }

    /// <summary>That backup couldn't be read: whether it holds the item isn't known.</summary>
    public bool Unread { get; private set; }

    internal void Unreadable() { Known = true; Unread = true; Detail = Tr.Get("Code_ItemVersions_CouldntBeRead"); }

    internal bool SameContentAs(ItemVersionRow other) =>
        Known && other.Known && Size is not null && Size == other.Size && ModifiedUtc is not null && ModifiedUtc == other.ModifiedUtc;

    internal void Refresh()
    {
        if (!Known || Missing) return;
        var parts = new List<string>();
        var backedUp = Tr.Format("Code_ItemVersions_BackedUp", HumanFormat.When(Revision.CreatedUtc.ToLocalTime()));
        if (Size is { } size) { parts.Add(BackupLiveProgress.Bytes(size)); parts.Add(backedUp); }
        else
        {
            if (_whole && Revision.FileCount > 0) parts.Add(Tr.Format("Code_ItemVersions_Files", Revision.FileCount, BackupLiveProgress.Bytes(Revision.TotalBytes)));
        }
        if (SameAsCurrent) parts.Add(Tr.Get("Code_ItemVersions_SameAsYourCurrentFile"));
        if (AlsoIn > 0) parts.Add(Tr.Plural("Code_ItemVersions_UnchangedInLaterBackups", AlsoIn));
        Detail = parts.Count == 0 ? "" : char.ToUpperInvariant(parts[0][0]) + string.Join(" · ", parts)[1..];
        OnPropertyChanged(nameof(WhenLabel));
    }
}
