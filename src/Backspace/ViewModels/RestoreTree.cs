using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Backspace.Localization;
using Backspace.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Backspace.ViewModels;

// ---- Choosing what to bring back from a revision, as a tree (U405) ----
// Owner, 16 December 2026: "people would expect to see the whole tree … and
// just tick what they want to restore", searching "across the whole trees …
// showing results along the way … and feedback about how much of the backup
// has been checked". The revision's top level shows at once (one short
// listing); each folder opened before the whole revision is read is listed
// on its own; meanwhile the whole revision is read, shared between several
// listings, and once read every folder opens at once, with its size. What is
// ticked is kept as the few choices made (a folder, a file inside it left
// out), never one entry per file, so a ticked folder of a million files costs
// nothing and is restored as one path.

/// <summary>What is ticked in a revision's tree: the choices made, each a
/// path ticked or unticked against what its folder has. Everything else
/// follows its nearest chosen folder; nothing is ticked at first. Paths are
/// in the source, with '/', without a leading one; "" is the source itself.</summary>
public sealed class TreeTicks
{
    private readonly SortedSet<string> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _values = new(StringComparer.Ordinal);

    /// <summary>How many choices are kept (not how many files they cover).</summary>
    public int Count => _keys.Count;
    /// <summary>Nothing at all is ticked.</summary>
    public bool IsEmpty => !_values.ContainsValue(true);

    public static string ParentOf(string path)
    {
        var at = path.LastIndexOf('/');
        return at < 0 ? "" : path[..at];
    }

    public static bool IsUnder(string path, string folder) => folder.Length == 0
        ? path.Length > 0
        : path.Length > folder.Length + 1 && path[folder.Length] == '/' && path.StartsWith(folder, StringComparison.Ordinal);

    /// <summary>Ticked, by its own choice or its nearest chosen folder's.</summary>
    public bool Effective(string path)
    {
        for (var p = path; ; p = ParentOf(p))
        {
            if (_values.TryGetValue(p, out var v)) return v;
            if (p.Length == 0) return false;
        }
    }

    /// <summary>The box as shown: a folder holding both ticked and unticked
    /// items shows neither (null).</summary>
    public bool? Display(string path, bool isFolder)
    {
        var effective = Effective(path);
        if (isFolder)
            foreach (var key in KeysUnder(path))
                if (_values[key] != effective) return null;
        return effective;
    }

    /// <summary>Ticks or unticks the item and everything in it.</summary>
    public void Set(string path, bool value)
    {
        SetOne(path, value);
        Changed?.Invoke();
    }

    /// <summary>Ticks or unticks several items, telling once.</summary>
    public void SetMany(IEnumerable<string> paths, bool value)
    {
        foreach (var path in paths) SetOne(path, value);
        Changed?.Invoke();
    }

    public void Clear()
    {
        _keys.Clear();
        _values.Clear();
        Changed?.Invoke();
    }

    /// <summary>The choices as they are, to put back in a tree read again.</summary>
    internal IReadOnlyDictionary<string, bool> Save() => new Dictionary<string, bool>(_values, StringComparer.Ordinal);
    internal void PutBack(IReadOnlyDictionary<string, bool> choices)
    {
        _keys.Clear();
        _values.Clear();
        foreach (var (path, value) in choices) { _keys.Add(path); _values[path] = value; }
        Changed?.Invoke();
    }

    public event Action? Changed;

    private void SetOne(string path, bool value)
    {
        foreach (var key in KeysUnder(path).ToList()) { _keys.Remove(key); _values.Remove(key); }
        _keys.Remove(path);
        _values.Remove(path);
        var inherited = path.Length > 0 && Effective(ParentOf(path));
        if (inherited != value) { _keys.Add(path); _values[path] = value; }
    }

    private IEnumerable<string> KeysUnder(string folder)
    {
        if (folder.Length == 0) return _keys.Where(key => key.Length > 0);
        // From "folder/" to "folder0" ('0' follows '/'): every path inside it.
        return _keys.GetViewBetween(folder + "/", folder + "0").Where(key => IsUnder(key, folder));
    }

    /// <summary>The fewest paths covering what is ticked: a ticked folder is
    /// one path, unless something inside it is unticked, when its other
    /// items are named instead (<paramref name="childrenOf"/> lists a
    /// folder's items). "" alone is the whole source. Null when a folder
    /// whose items are needed is not listed yet.</summary>
    public List<string>? Paths(Func<string, IReadOnlyList<string>?> childrenOf)
    {
        var into = new List<string>();
        return Emit("", Effective(""), into, childrenOf) ? Joined(into, childrenOf) : null;
    }

    /// <summary>A folder all of whose items are named, each ticked one by one
    /// (a search's results ticked together), is named instead of them.</summary>
    private static List<string> Joined(List<string> paths, Func<string, IReadOnlyList<string>?> childrenOf)
    {
        if (paths.Count < 2) return paths;
        var named = new HashSet<string>(paths, StringComparer.Ordinal);
        var parents = new HashSet<string>(paths.Where(path => path.Length > 0).Select(ParentOf), StringComparer.Ordinal);
        while (parents.Count > 0)
        {
            var next = new HashSet<string>(StringComparer.Ordinal);
            // The deepest first, so a folder joined can join its own.
            foreach (var parent in parents.OrderByDescending(p => p.Count(c => c == '/') + (p.Length > 0 ? 1 : 0)))
            {
                if (named.Contains(parent) || childrenOf(parent) is not { Count: > 0 } children || !children.All(named.Contains)) continue;
                foreach (var child in children) named.Remove(child);
                named.Add(parent);
                if (parent.Length > 0) next.Add(ParentOf(parent));
            }
            parents = next;
        }
        return named.Count == paths.Count ? paths : named.OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    private bool Emit(string node, bool ticked, List<string> into, Func<string, IReadOnlyList<string>?> childrenOf)
    {
        var under = KeysUnder(node).ToList();
        if (under.Count == 0)
        {
            if (ticked) into.Add(node);
            return true;
        }
        if (!ticked)
        {
            // The outermost choices inside it, each with what it holds.
            foreach (var key in under)
                if (!HasChoiceBetween(key, node) && !Emit(key, _values[key], into, childrenOf)) return false;
            return true;
        }
        if (childrenOf(node) is not { } children) return false;
        foreach (var child in children)
            if (!Emit(child, _values.TryGetValue(child, out var own) ? own : true, into, childrenOf)) return false;
        return true;
    }

    private bool HasChoiceBetween(string path, string folder)
    {
        for (var p = ParentOf(path); p.Length > folder.Length; p = ParentOf(p))
            if (_values.ContainsKey(p)) return true;
        return false;
    }
}

/// <summary>A revision's whole tree, once read: each folder's items and how
/// many files and bytes it holds.</summary>
public sealed class RevisionIndex
{
    private sealed class Size { public int Files; public long Bytes; }

    private readonly Dictionary<string, List<RevisionTreeNode>> _children;
    private readonly Dictionary<string, Size> _sizes;
    private readonly Dictionary<string, RevisionTreeNode> _paths;

    public IReadOnlyList<RevisionTreeNode> Nodes { get; }
    public int Files { get; }
    public long Bytes { get; }

    private RevisionIndex(IReadOnlyList<RevisionTreeNode> nodes, Dictionary<string, List<RevisionTreeNode>> children,
        Dictionary<string, Size> sizes, Dictionary<string, RevisionTreeNode> paths, int files, long bytes)
    {
        Nodes = nodes; _children = children; _sizes = sizes; _paths = paths; Files = files; Bytes = bytes;
    }

    public static RevisionIndex Build(IReadOnlyList<RevisionTreeNode> nodes)
    {
        var children = new Dictionary<string, List<RevisionTreeNode>>(StringComparer.Ordinal) { [""] = new() };
        var sizes = new Dictionary<string, Size>(StringComparer.Ordinal) { [""] = new() };
        var paths = new Dictionary<string, RevisionTreeNode>(StringComparer.Ordinal);
        var childLookup = children.GetAlternateLookup<ReadOnlySpan<char>>();
        var sizeLookup = sizes.GetAlternateLookup<ReadOnlySpan<char>>();
        int files = 0;
        long bytes = 0;
        foreach (var node in nodes)
        {
            if (node.Path.Length == 0 || !paths.TryAdd(node.Path, node)) continue;
            var parent = ParentSpan(node.Path);
            if (!childLookup.TryGetValue(parent, out var list))
            {
                var key = parent.ToString();
                children[key] = list = new();
                sizes.TryAdd(key, new Size());
            }
            list.Add(node);
            if (node.IsDirectory)
            {
                children.TryAdd(node.Path, new());
                sizes.TryAdd(node.Path, new Size());
            }
        }
        // A folder named only by what is in it (restic lists every folder;
        // a file list may not) is added where it belongs.
        var implied = new List<RevisionTreeNode>();
        void Imply(string folder)
        {
            if (folder.Length == 0 || paths.ContainsKey(folder)) return;
            var node = new RevisionTreeNode(folder, true, 0, DateTime.MinValue);
            implied.Add(node);
            paths[folder] = node;
            var parent = TreeTicks.ParentOf(folder);
            if (!children.TryGetValue(parent, out var list)) { children[parent] = list = new(); sizes.TryAdd(parent, new Size()); }
            list.Add(node);
            Imply(parent);
        }
        foreach (var folder in children.Keys.ToList()) Imply(folder);
        foreach (var node in nodes)
        {
            if (node.IsDirectory || node.Path.Length == 0) continue;
            files++;
            bytes += node.SizeBytes;
            for (var folder = ParentSpan(node.Path); ; folder = ParentSpan(folder))
            {
                if (sizeLookup.TryGetValue(folder, out var size)) { size.Files++; size.Bytes += node.SizeBytes; }
                if (folder.Length == 0) break;
            }
        }
        return new RevisionIndex(implied.Count == 0 ? nodes : nodes.Concat(implied).ToList(), children, sizes, paths, files, bytes);
    }

    private static ReadOnlySpan<char> ParentSpan(ReadOnlySpan<char> path)
    {
        var at = path.LastIndexOf('/');
        return at < 0 ? ReadOnlySpan<char>.Empty : path[..at];
    }

    public bool Contains(string path) => path.Length == 0 || _paths.ContainsKey(path);
    public RevisionTreeNode? Node(string path) => _paths.GetValueOrDefault(path);
    public bool IsFolder(string path) => _children.ContainsKey(path);
    public IReadOnlyList<RevisionTreeNode> ChildrenOf(string folder) =>
        _children.TryGetValue(folder, out var list) ? list : Array.Empty<RevisionTreeNode>();
    /// <summary>The files a folder holds, at every depth, and their bytes.</summary>
    public (int Files, long Bytes)? FolderSize(string folder) =>
        _sizes.TryGetValue(folder, out var size) ? (size.Files, size.Bytes) : null;
}

/// <summary>An item of the tree: in the revision, or one its backup could
/// not save (U403), which comes from an earlier revision when ticked.</summary>
public sealed record TreeEntry(string Path, string Name, bool IsFolder, long SizeBytes, DateTime ModifiedUtc, bool IsMissing = false);

/// <summary>The reading of a revision's whole tree: the entries as they come
/// (what a search looks through meanwhile) and, at the end, the index.
/// Started as soon as a revision stays chosen (U405), so it is often done
/// before the list of files is opened.</summary>
public sealed class RevisionReading : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private HashSet<string>? _seenPaths = new(StringComparer.Ordinal);

    public string Key { get; }
    /// <summary>The files the revision holds, from its summary (0 when unknown).</summary>
    public long ExpectedFiles { get; }
    /// <summary>Entries read so far, each once, on the UI thread.</summary>
    public List<RevisionTreeNode> Seen { get; } = new();
    public int FilesSeen { get; private set; }
    public Task<RevisionIndex> Whole { get; }
    public RevisionIndex? Index { get; private set; }
    /// <summary>A search reads <see cref="Seen"/> again from the start: the
    /// complete listing replaced it.</summary>
    public int Generation { get; private set; }
    /// <summary>Heard on the UI thread as entries arrive and when the reading ends.</summary>
    public event Action? Arrived;
    /// <summary>Something waits for it: it is not stopped when another revision is chosen.</summary>
    public bool Used { get; set; }
    /// <summary>The tree shown for it, kept with its ticks while the person
    /// goes back to the revisions and returns.</summary>
    public RestoreTree? Tree { get; set; }

    public RevisionReading(string key, long expectedFiles,
        Func<Action<IReadOnlyList<RevisionTreeNode>>, CancellationToken, Task<IReadOnlyList<RevisionTreeNode>>> list)
    {
        Key = key;
        ExpectedFiles = expectedFiles;
        Whole = RunAsync(list);
        // Read ahead and never used: its failure is heard by whoever uses it.
        _ = Whole.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>A revision whose tree is already known (a test, a screenshot).</summary>
    internal RevisionReading(string key, IReadOnlyList<RevisionTreeNode> nodes)
    {
        Key = key;
        var index = RevisionIndex.Build(nodes);
        ExpectedFiles = index.Files;
        Seen.AddRange(index.Nodes.Where(node => node.Path.Length > 0));
        FilesSeen = index.Files;
        Index = index;
        _seenPaths = null;
        Whole = Task.FromResult(index);
    }

    public bool IsDone => Index is not null;
    public CancellationToken Token => _cts.Token;

    private async Task<RevisionIndex> RunAsync(Func<Action<IReadOnlyList<RevisionTreeNode>>, CancellationToken, Task<IReadOnlyList<RevisionTreeNode>>> list)
    {
        await Task.Yield();
        var nodes = await list(batch => Dispatcher.UIThread.Post(() => Take(batch)), _cts.Token).ConfigureAwait(false);
        var index = await Task.Run(() => RevisionIndex.Build(nodes), _cts.Token).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() => Finish(index));
        return index;
    }

    private void Take(IReadOnlyList<RevisionTreeNode> batch)
    {
        if (_seenPaths is null || _cts.IsCancellationRequested) return;
        foreach (var node in batch)
        {
            if (node.Path.Length == 0 || !_seenPaths.Add(node.Path)) continue;
            Seen.Add(node);
            if (!node.IsDirectory) FilesSeen++;
        }
        Arrived?.Invoke();
    }

    private void Finish(RevisionIndex index)
    {
        // The entries heard are the listing's, each once; should any be
        // missing, the complete listing replaces them.
        var complete = index.Nodes.Count(node => node.Path.Length > 0);
        if (Seen.Count != complete)
        {
            Seen.Clear();
            Seen.AddRange(index.Nodes.Where(node => node.Path.Length > 0));
            Generation++;
        }
        FilesSeen = index.Files;
        _seenPaths = null;
        Index = index;
        Arrived?.Invoke();
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        Tree?.Dispose();
    }
}

/// <summary>One line of the tree, or of the tree of a search's results.</summary>
public sealed partial class RestoreTreeRow : ObservableObject
{
    private readonly RestoreTree _tree;

    internal RestoreTreeRow(RestoreTree tree, TreeEntry entry, int depth, bool inSearch = false)
    {
        _tree = tree;
        Entry = entry;
        Depth = depth;
        InSearch = inSearch;
    }

    public TreeEntry Entry { get; }
    public string Path => Entry.Path;
    public string Name => Entry.Name;
    public bool IsFolder => Entry.IsFolder;
    public bool IsFile => !Entry.IsFolder;
    public bool IsMissing => Entry.IsMissing;
    public bool IsInRevision => !Entry.IsMissing;
    public int Depth { get; }
    /// <summary>A line of the search's tree: what it found, in the folders
    /// above it (owner, 16 December 2026: "show the tree but filtered").</summary>
    public bool InSearch { get; }
    /// <summary>What the search found (or what the revision lacks, shown in
    /// its folders), not a folder shown only because it holds some.</summary>
    public bool IsHit => InSearch && _tree.IsFound(Path);
    public Avalonia.Media.FontWeight NameWeight => IsHit ? Avalonia.Media.FontWeight.SemiBold : Avalonia.Media.FontWeight.Normal;
    /// <summary>A result opens the whole tree on it, with what is beside it.</summary>
    public bool CanReveal => IsHit && IsInRevision;
    /// <summary>16 per level, as the sources picker's tree (U406).</summary>
    public double IndentWidth => Depth * 16;
    public bool CanExpand => IsFolder && !IsMissing;

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isLoading;

    /// <summary>The box: a folder with both ticked and unticked items in it shows neither.</summary>
    public bool? IsChecked
    {
        get => _tree.Ticks.Display(Path, IsFolder);
        // A click on a folder showing neither ticks it whole.
        set => _tree.Tick(this, IsChecked is null || (value ?? true));
    }

    public string SizeLabel => IsMissing ? ""
        : IsFolder ? _tree.FolderSize(Path) is { } size ? HumanFormat.Size(size.Bytes) : ""
        : HumanFormat.Size(Entry.SizeBytes);
    public string FilesLabel => IsFolder && !IsMissing && _tree.FolderSize(Path) is { } size
        ? Tr.Plural("Code_Restore_TreeFiles", size.Files) : "";
    public string DateLabel => IsFolder || IsMissing || Entry.ModifiedUtc == DateTime.MinValue ? ""
        : Entry.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd");
    public string MissingTip => IsMissing ? Tr.Format("Code_Restore_NotInRevisionTip", _tree.RevisionNumber) : "";

    [RelayCommand] private void ToggleExpand() => _ = _tree.ToggleAsync(this);
    /// <summary>A search's result, shown in its folder.</summary>
    [RelayCommand] private void ShowInTree() => _ = _tree.RevealAsync(Path);

    internal void RefreshTick() => OnPropertyChanged(nameof(IsChecked));
    internal void RefreshFound()
    {
        OnPropertyChanged(nameof(IsHit));
        OnPropertyChanged(nameof(NameWeight));
        OnPropertyChanged(nameof(CanReveal));
    }
    internal void RefreshSize()
    {
        OnPropertyChanged(nameof(SizeLabel));
        OnPropertyChanged(nameof(FilesLabel));
    }
}

/// <summary>What a restore brings back from the tree's ticks.</summary>
public sealed record TreeChoice(IReadOnlyList<string> Paths, IReadOnlyList<string> BringBack, int? Files, long? Bytes);

/// <summary>The tree of a revision, with its search (U405).</summary>
public sealed partial class RestoreTree : ObservableObject, IDisposable
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<RevisionDirEntry>>> _listFolder;
    private readonly RevisionReading _reading;
    /// <summary>Why reading the destination failed, in plain words (U367).</summary>
    private readonly Func<Exception, DestinationTrouble> _explain;
    /// <summary>What the revision's backup could not save, when an earlier
    /// revision may have it (U403): "a/b.txt".</summary>
    private readonly IReadOnlyList<string> _notSaved;
    private readonly Dictionary<string, IReadOnlyList<TreeEntry>> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<IReadOnlyList<TreeEntry>>> _listing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RestoreTreeRow> _rows = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _searchSoon;

    public TreeTicks Ticks { get; } = new();
    public int RevisionNumber { get; }
    /// <summary>The tree as shown: each open folder followed by its items.</summary>
    public RowCollection<RestoreTreeRow> Rows { get; } = new();
    /// <summary>What the search found so far (or what the revision lacks).</summary>
    public RowCollection<RestoreTreeRow> Hits { get; } = new();
    /// <summary>The search's tree as shown: what it found, in its folders.</summary>
    public RowCollection<RestoreTreeRow> Found { get; } = new();

    public RestoreTree(int revisionNumber, RevisionReading reading, IReadOnlyList<string> notSaved,
        Func<string, CancellationToken, Task<IReadOnlyList<RevisionDirEntry>>> listFolder, Func<Exception, DestinationTrouble>? explain = null)
    {
        _explain = explain ?? (ex => new(Tr.Format("Code_Restore_SomethingWentWrongWhileReading2", Tr.Shown(ex.Message)), TroubleAction.TryAgain, Away: false));
        RevisionNumber = revisionNumber;
        _reading = reading;
        _listFolder = listFolder;
        _notSaved = notSaved.Select(item => item.Trim('/')).Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        // A search starts once typing pauses.
        _searchSoon = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) =>
        {
            _searchSoon!.Stop();
            _ = SearchAsync();
        });
        _searchSoon.Stop();
        Ticks.Changed += OnTicksChanged;
        _reading.Arrived += OnArrived;
        if (_reading.IsDone) OnIndexReady();
    }

    // ---------------- opening folders ----------------

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShownError))] private string? _loadError;
    [ObservableProperty] private RestoreTreeRow? _selectedRow;

    /// <summary>Shows the revision's top level: from the whole tree when read,
    /// else from a listing of it alone.</summary>
    public async Task<bool> StartAsync()
    {
        if (Rows.Count > 0) return true;
        try
        {
            var top = await ChildrenAsync("");
            Rows.ReplaceAll(Flatten(top, 0));
            // A reading that stops short is said at once, not only when a
            // search or a tick needs it: its bar ran for ever (U367).
            _ = WholeAsync();
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            await FailedAsync(ex);
            return false;
        }
    }

    private async Task FailedAsync(Exception ex)
    {
        Trouble = await Task.Run(() => _explain(ex));
        LoadError = Trouble.Reason;
    }

    /// <summary>Why <see cref="LoadError"/> or <see cref="ReadError"/> is
    /// shown, and what the button beside it does.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShownErrorAction))] private DestinationTrouble? _trouble;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShownErrorAction))] private DestinationTrouble? _readTrouble;
    /// <summary>The one error shown: both have the same reason as a rule.</summary>
    public string? ShownError => ReadError ?? LoadError;
    public string? ShownErrorAction => (ReadTrouble ?? Trouble)?.ActionLabel;

    internal async Task ToggleAsync(RestoreTreeRow row)
    {
        if (!row.CanExpand) return;
        if (row.InSearch) { await ToggleFoundAsync(row); return; }
        if (row.IsExpanded) { Collapse(row); return; }
        await ExpandAsync(row);
    }

    private void Collapse(RestoreTreeRow row)
    {
        row.IsExpanded = false;
        var at = Rows.IndexOf(row);
        if (at < 0) return;
        var end = at + 1;
        while (end < Rows.Count && Rows[end].Depth > row.Depth) end++;
        Rows.RemoveRange(at + 1, end - at - 1);
    }

    private async Task<bool> ExpandAsync(RestoreTreeRow row)
    {
        if (row.IsExpanded) return true;
        row.IsExpanded = true;
        IReadOnlyList<TreeEntry> children;
        row.IsLoading = !_folders.ContainsKey(row.Path) && !_reading.IsDone;
        try { children = await ChildrenAsync(row.Path); }
        catch (OperationCanceledException) { row.IsExpanded = false; return false; }
        catch (Exception ex)
        {
            row.IsExpanded = false;
            await FailedAsync(ex);
            return false;
        }
        finally { row.IsLoading = false; }
        if (!row.IsExpanded) return false;
        var at = Rows.IndexOf(row);
        if (at < 0) return false;
        // Clicked again while it loaded: its items are there already.
        if (at + 1 < Rows.Count && Rows[at + 1].Depth > row.Depth) return true;
        Rows.InsertRange(at + 1, Flatten(children, row.Depth + 1));
        return true;
    }

    /// <summary>The rows of these items, and of the items of those already open.</summary>
    private List<RestoreTreeRow> Flatten(IReadOnlyList<TreeEntry> entries, int depth)
    {
        var rows = new List<RestoreTreeRow>(entries.Count);
        void Add(IReadOnlyList<TreeEntry> items, int level)
        {
            foreach (var entry in items)
            {
                var row = RowFor(entry, level);
                rows.Add(row);
                if (row.IsExpanded)
                {
                    if (_folders.TryGetValue(entry.Path, out var inside)) Add(inside, level + 1);
                    else row.IsExpanded = false;
                }
            }
        }
        Add(entries, depth);
        return rows;
    }

    private RestoreTreeRow RowFor(TreeEntry entry, int depth)
    {
        if (_rows.TryGetValue(entry.Path, out var row) && row.Depth == depth && row.Entry.IsMissing == entry.IsMissing) return row;
        return _rows[entry.Path] = new RestoreTreeRow(this, entry, depth);
    }

    /// <summary>A folder's items, folders first, then by name, with what
    /// the revision lacks in it: from the whole tree when read, else listed
    /// on their own (once, however often asked).</summary>
    public async Task<IReadOnlyList<TreeEntry>> ChildrenAsync(string folder)
    {
        if (_folders.TryGetValue(folder, out var known)) return known;
        if (_reading.Index is { } index) return _folders[folder] = Sorted(index.ChildrenOf(folder)
            .Select(node => new TreeEntry(node.Path, NameOf(node.Path), node.IsDirectory, node.SizeBytes, node.ModifiedUtc)).ToList(), folder);
        if (!_listing.TryGetValue(folder, out var pending))
            _listing[folder] = pending = ListAsync(folder);
        return await pending;
    }

    private async Task<IReadOnlyList<TreeEntry>> ListAsync(string folder)
    {
        try
        {
            var entries = await _listFolder(folder, _cts.Token);
            var items = entries.Select(entry => new TreeEntry(folder.Length == 0 ? entry.Name : folder + "/" + entry.Name,
                entry.Name, entry.IsDirectory, entry.SizeBytes, entry.ModifiedUtc)).ToList();
            // The whole tree may have been read meanwhile: both say the same.
            return _folders.TryGetValue(folder, out var known) ? known : _folders[folder] = Sorted(items, folder);
        }
        finally { _listing.Remove(folder); }
    }

    private List<TreeEntry> Sorted(List<TreeEntry> items, string folder)
    {
        // What the revision lacks in this folder, where it would be (U403).
        var names = items.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var item in _notSaved)
        {
            if (!TreeTicks.IsUnder(item, folder)) continue;
            var rest = folder.Length == 0 ? item : item[(folder.Length + 1)..];
            var slash = rest.IndexOf('/');
            if (names.Contains(slash < 0 ? rest : rest[..slash])) continue;
            items.Add(new TreeEntry(item, Shown(rest), IsFolder: false, 0, DateTime.MinValue, IsMissing: true));
        }
        items.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1)
            : a.IsMissing != b.IsMissing ? (a.IsMissing ? -1 : 1)
            : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) is var byName and not 0 ? byName
            : string.CompareOrdinal(a.Name, b.Name));
        return items;
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>A path as this system writes it, without a leading separator.</summary>
    internal static string Shown(string path) => path.Replace('/', System.IO.Path.DirectorySeparatorChar);

    /// <summary>Opens the folders down to the item and selects it: a search's
    /// result shown in its place, or the item a right-click opened Restore for.</summary>
    public async Task<bool> RevealAsync(string path)
    {
        path = SnapshotPaths.Slashes(path).Trim('/');
        if (path.Length == 0) return false;
        if (!await StartAsync()) return false;
        SearchText = "";
        ShowingNotSaved = false;
        var parts = path.Split('/');
        RestoreTreeRow? row = null;
        for (var i = 0; i < parts.Length; i++)
        {
            var at = string.Join('/', parts.Take(i + 1));
            row = Rows.FirstOrDefault(r => r.Path == at);
            if (row is null)
            {
                // Something the revision lacks shows in its nearest folder.
                row = Rows.FirstOrDefault(r => r.IsMissing && r.Path == path);
                break;
            }
            if (i < parts.Length - 1 && !(row.CanExpand && await ExpandAsync(row))) break;
        }
        if (row is null) return false;
        SelectedRow = row;
        return true;
    }

    // ---------------- the whole tree, read meanwhile ----------------

    /// <summary>The whole revision has been read: folders show their size,
    /// a search has looked everywhere.</summary>
    public bool IsComplete => _reading.IsDone;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShownError))] private string? _readError;

    /// <summary>Below the tree while the whole revision is read.</summary>
    public string ReadingStatus => _reading.IsDone
        ? Tr.Plural("Code_Restore_TreeRead", _reading.Index!.Files, HumanFormat.Size(_reading.Index.Bytes))
        : ReadError is not null ? "" // stopped: the reason is shown above
        : _reading.ExpectedFiles > 0
            ? Tr.Format("Code_Restore_TreeReading", Math.Min(_reading.FilesSeen, _reading.ExpectedFiles), _reading.ExpectedFiles)
            : Tr.Format("Code_Restore_TreeReadingCount", _reading.FilesSeen);
    public double ReadingPercent => _reading.IsDone ? 100
        : _reading.ExpectedFiles > 0 ? Math.Min(99.0, 100.0 * _reading.FilesSeen / _reading.ExpectedFiles) : 0;
    public bool IsReading => !_reading.IsDone && ReadError is null;

    public (int Files, long Bytes)? FolderSize(string folder) => _reading.Index?.FolderSize(folder);

    private bool _readingHeard;
    private void OnArrived()
    {
        if (_disposed) return;
        if (_reading.IsDone && !_readingHeard) OnIndexReady();
        OnPropertyChanged(nameof(ReadingStatus));
        OnPropertyChanged(nameof(ReadingPercent));
        OnPropertyChanged(nameof(IsReading));
        if (IsSearchActive && !_searching) _ = SearchAsync(restart: false);
    }

    private void OnIndexReady()
    {
        _readingHeard = true;
        var index = _reading.Index!;
        // What the revision lacks: not in it at all (U403).
        NotSaved = _notSaved.Where(item => !index.Contains(item)).ToList();
        // A search already under way finds them too (U463).
        if (IsSearchActive && _searchedFor.Length > 0 && _matches is { } matches && NotSaved.Where(matches).ToList() is { Count: > 0 } lacking)
        {
            foreach (var item in lacking) AddFound(MissingEntry(item));
            ShowFound();
            SearchMoved();
        }
        foreach (var row in Rows.Concat(Found)) if (row.IsFolder) row.RefreshSize();
        OnPropertyChanged(nameof(IsComplete));
        OnPropertyChanged(nameof(ReadingStatus));
        OnPropertyChanged(nameof(ReadingPercent));
        OnPropertyChanged(nameof(IsReading));
        OnPropertyChanged(nameof(HasNotSaved));
        OnPropertyChanged(nameof(NotSavedHeader));
        OnPropertyChanged(nameof(AllNotSavedLabel));
        UpdateSelection();
    }

    /// <summary>Waits for the whole tree; heard by the tree as a reading error.</summary>
    public async Task<RevisionIndex?> WholeAsync()
    {
        try { return await _reading.Whole; }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            ReadTrouble = await Task.Run(() => _explain(ex));
            ReadError = ReadTrouble.Reason;
            OnPropertyChanged(nameof(IsReading));
            OnPropertyChanged(nameof(ReadingStatus));
            return null;
        }
    }

    // ---------------- what the revision lacks (U403) ----------------

    /// <summary>The items the revision lacks, known once it has been read whole.</summary>
    public IReadOnlyList<string> NotSaved { get; private set; } = Array.Empty<string>();
    public bool HasNotSaved => NotSaved.Count > 0;
    public string NotSavedHeader => NotSaved.Count > 0 ? Tr.Plural("Code_Restore_MissingListed", NotSaved.Count, RevisionNumber) : "";
    public string AllNotSavedLabel => Tr.Plural("Code_Restore_BringAllBack", NotSaved.Count);
    /// <summary>Ticks or unticks all of them at once, however many.</summary>
    public bool AllNotSavedTicked
    {
        get => NotSaved.Count > 0 && NotSaved.All(Ticks.Effective);
        set { Ticks.SetMany(NotSaved, value); }
    }
    public int NotSavedTicked => NotSaved.Count(Ticks.Effective);

    /// <summary>The list shows only what the revision lacks.</summary>
    [ObservableProperty] private bool _showingNotSaved;
    partial void OnShowingNotSavedChanged(bool value)
    {
        if (value)
        {
            SearchText = "";
            ClearFound();
            foreach (var item in NotSaved) AddFound(MissingEntry(item));
            ShowFound();
        }
        else if (!IsSearchActive) ClearFound();
        OnPropertyChanged(nameof(ShowingList));
        OnPropertyChanged(nameof(ShowingTree));
        OnPropertyChanged(nameof(SearchStatus));
        OnPropertyChanged(nameof(AllHitsLabel));
        OnPropertyChanged(nameof(AllHitsTicked));
    }
    [RelayCommand] private void ShowNotSaved() => ShowingNotSaved = true;
    [RelayCommand] private void ShowTree() { SearchText = ""; ShowingNotSaved = false; }

    // ---------------- ticking ----------------

    internal void Tick(RestoreTreeRow row, bool value) => Ticks.Set(row.Path, value);

    /// <summary>Ticks everything: with a search typed, everything it found.</summary>
    public void TickAll()
    {
        if (ShowingList) Ticks.SetMany(Hits.Select(hit => hit.Path), true);
        else Ticks.Set("", true);
    }

    public void UntickAll() => Ticks.Clear();

    private void OnTicksChanged()
    {
        foreach (var row in Rows) row.RefreshTick();
        foreach (var row in Found) row.RefreshTick();
        UpdateSelection();
    }

    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private string _selectionLabel = "";
    /// <summary>Files and bytes ticked, once the whole revision is read.</summary>
    public int? SelectedFiles { get; private set; }
    public long? SelectedBytes { get; private set; }
    public event Action? SelectionChanged;

    private void UpdateSelection()
    {
        HasSelection = !Ticks.IsEmpty;
        SelectedFiles = null;
        SelectedBytes = null;
        var fromEarlier = NotSavedTicked;
        if (!HasSelection) SelectionLabel = "";
        else if (_reading.Index is { } index && Paths(index) is { } paths)
        {
            int files = 0;
            long bytes = 0;
            foreach (var path in paths)
                if (index.FolderSize(path) is { } size) { files += size.Files; bytes += size.Bytes; }
                else if (index.Node(path) is { IsDirectory: false } node) { files++; bytes += node.SizeBytes; }
            SelectedFiles = files;
            SelectedBytes = bytes;
            SelectionLabel = files == 0 && fromEarlier > 0
                ? Tr.Plural("Code_Restore_TreeEarlierOnly", fromEarlier)
                : Tr.Plural("Code_Restore_TreeSelected", files, HumanFormat.Size(bytes))
                    + (fromEarlier > 0 ? " " + Tr.Format("Code_Restore_FromEarlierSelected", fromEarlier) : "");
        }
        else
        {
            var chosen = Paths(null)?.Count;
            SelectionLabel = chosen is { } count ? Tr.Plural("Code_Restore_TreeItemsSelected", count) : Tr.Get("Code_Restore_TreeSomeSelected");
        }
        OnPropertyChanged(nameof(AllNotSavedTicked));
        OnPropertyChanged(nameof(AllHitsTicked));
        SelectionChanged?.Invoke();
    }

    /// <summary>What is ticked as paths, without what the revision lacks.</summary>
    private List<string>? Paths(RevisionIndex? index)
    {
        var missing = new HashSet<string>(index is not null ? NotSaved
            : _folders.Values.SelectMany(items => items).Where(item => item.IsMissing).Select(item => item.Path), StringComparer.Ordinal);
        var paths = Ticks.Paths(folder =>
        {
            if (index is not null) return index.ChildrenOf(folder).Select(node => node.Path).ToList();
            return _folders.TryGetValue(folder, out var items)
                ? items.Where(item => !item.IsMissing).Select(item => item.Path).ToList() : null;
        });
        bool Lacked(string path)
        {
            for (var p = path; p.Length > 0; p = TreeTicks.ParentOf(p))
                if (missing.Contains(p)) return true;
            return false;
        }
        return paths?.Where(path => missing.Count == 0 || !Lacked(path)).ToList();
    }

    /// <summary>What to restore: the paths ticked and what to bring back from
    /// earlier revisions. Waits for the whole tree when it decides (a ticked
    /// folder with items left out whose others are not listed yet, or
    /// something the revision may lack ticked); null when it can't be read.</summary>
    public async Task<TreeChoice?> ChooseAsync()
    {
        var mayLack = _notSaved.Any(Ticks.Effective);
        var index = _reading.Index;
        if (index is null && (mayLack || Paths(null) is null))
        {
            index = await WholeAsync();
            if (index is null) return null;
        }
        var paths = Paths(index) ?? new List<string>();
        var bringBack = index is null ? new List<string>() : NotSaved.Where(Ticks.Effective).Select(item => "/" + item).ToList();
        UpdateSelection();
        return new TreeChoice(paths, bringBack, SelectedFiles, SelectedBytes);
    }

    // ---------------- searching the whole revision ----------------

    [ObservableProperty] private string _searchText = "";
    partial void OnSearchTextChanged(string value)
    {
        if (IsSearchActive && ShowingNotSaved) ShowingNotSaved = false;
        OnPropertyChanged(nameof(IsSearchActive));
        OnPropertyChanged(nameof(ShowingList));
        OnPropertyChanged(nameof(ShowingTree));
        if (!IsSearchActive)
        {
            if (!ShowingNotSaved) ClearFound();
            OnPropertyChanged(nameof(SearchStatus));
            return;
        }
        _searchSoon.Stop();
        _searchSoon.Start();
    }

    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchText);
    /// <summary>The list of results (or of what the revision lacks) shows instead of the tree.</summary>
    public bool ShowingList => IsSearchActive || ShowingNotSaved;
    public bool ShowingTree => !ShowingList;

    private bool _searching;
    private int _searchedUpTo;
    private int _searchGeneration;
    private Func<string, bool>? _matches;
    private string _searchedFor = "";

    /// <summary>"Searched 312,000 of 747,512 files: 214 found so far", then "214 found".</summary>
    public string SearchStatus => ShowingNotSaved
        ? Tr.Plural("Code_Restore_NotSavedShown", Hits.Count, RevisionNumber)
        : !IsSearchActive ? ""
        : _reading.IsDone && !_searching && _searchedUpTo >= _reading.Seen.Count
            ? Tr.Plural("Code_Restore_SearchDone", Hits.Count, _reading.Index!.Files)
            : _reading.ExpectedFiles > 0
                ? Tr.Format("Code_Restore_SearchProgress", Math.Min(SearchedFiles, _reading.ExpectedFiles), _reading.ExpectedFiles, Hits.Count)
                : Tr.Format("Code_Restore_SearchProgressCount", SearchedFiles, Hits.Count);
    private int _searchedFiles;
    private int SearchedFiles => _searchedFiles;

    public string AllHitsLabel => Tr.Plural("Code_Restore_TickAllFound", Hits.Count);
    /// <summary>Ticks or unticks every result at once.</summary>
    public bool AllHitsTicked
    {
        get => Hits.Count > 0 && Hits.All(hit => Ticks.Effective(hit.Path));
        set => Ticks.SetMany(Hits.Select(hit => hit.Path), value);
    }
    public bool HasHits => Hits.Count > 0;

    /// <summary>Looks through what has been read, a slice at a time so the
    /// window stays responsive, then through what arrives meanwhile.</summary>
    private async Task SearchAsync(bool restart = true)
    {
        if (!IsSearchActive || _disposed) return;
        if (restart || SearchText.Trim() != _searchedFor || _searchGeneration != _reading.Generation) ResetSearch();
        if (_searching) return; // the search under way goes on with it
        _searching = true;
        try
        {
            while (!_disposed && IsSearchActive)
            {
                if (SearchText.Trim() != _searchedFor || _searchGeneration != _reading.Generation) ResetSearch();
                var seen = _reading.Seen;
                if (_searchedUpTo >= seen.Count) break;
                var end = Math.Min(seen.Count, _searchedUpTo + 20_000);
                var found = false;
                for (var i = _searchedUpTo; i < end; i++)
                {
                    var node = seen[i];
                    if (!node.IsDirectory) _searchedFiles++;
                    if (_matches!(node.Path))
                    {
                        AddFound(new TreeEntry(node.Path, NameOf(node.Path), node.IsDirectory, node.SizeBytes, node.ModifiedUtc));
                        found = true;
                    }
                }
                _searchedUpTo = end;
                if (found) ShowFound();
                SearchMoved();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
        }
        finally
        {
            _searching = false;
            SearchMoved();
        }
    }

    /// <summary>Searches at once, without waiting for typing to pause, to its end.</summary>
    internal async Task SearchNowAsync()
    {
        _searchSoon.Stop();
        await SearchAsync();
        while (_searching) await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private void ResetSearch()
    {
        _searchedFor = SearchText.Trim();
        _matches = Matcher(_searchedFor);
        _searchedUpTo = 0;
        _searchedFiles = 0;
        _searchGeneration = _reading.Generation;
        ClearFound();
        foreach (var item in NotSaved.Where(item => _matches(item))) AddFound(MissingEntry(item));
        ShowFound();
        SearchMoved();
    }

    private void SearchMoved()
    {
        OnPropertyChanged(nameof(SearchStatus));
        OnPropertyChanged(nameof(HasHits));
        OnPropertyChanged(nameof(AllHitsLabel));
        OnPropertyChanged(nameof(AllHitsTicked));
    }

    // ---------------- the search's tree ----------------
    // What was found shows in its folders, each open, so where it is shows and
    // its folder can be ticked whole (owner, 16 December 2026). A folder found
    // opens on everything in it; a folder holding what was found opens on that.

    /// <summary>Each folder of the search's tree and what it shows, in order.</summary>
    private readonly Dictionary<string, List<TreeEntry>> _foundIn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _foundParent = new(StringComparer.Ordinal);
    private readonly HashSet<string> _found = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RestoreTreeRow> _foundRows = new(StringComparer.Ordinal);
    /// <summary>Folders holding what was found that were closed, and others opened.</summary>
    private readonly HashSet<string> _foundClosed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _foundOpened = new(StringComparer.Ordinal);

    private static readonly Comparison<TreeEntry> Order = (a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1)
        : a.IsMissing != b.IsMissing ? (a.IsMissing ? -1 : 1)
        : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) is var byName and not 0 ? byName
        : string.CompareOrdinal(a.Name, b.Name);
    private static readonly IComparer<TreeEntry> OrderComparer = Comparer<TreeEntry>.Create(Order);

    internal bool IsFound(string path) => _found.Contains(path);

    /// <summary>Something the revision lacks, in the nearest folder it has.</summary>
    private TreeEntry MissingEntry(string item) =>
        new(item, Shown(item[(MissingFolder(item) is { Length: > 0 } folder ? folder.Length + 1 : 0)..]), false, 0, DateTime.MinValue, IsMissing: true);

    private string MissingFolder(string item)
    {
        var folder = TreeTicks.ParentOf(item);
        if (_reading.Index is { } index)
            while (folder.Length > 0 && !index.Contains(folder)) folder = TreeTicks.ParentOf(folder);
        return folder;
    }

    private void ClearFound()
    {
        _foundIn.Clear();
        _foundParent.Clear();
        _found.Clear();
        _foundRows.Clear();
        _foundClosed.Clear();
        _foundOpened.Clear();
        Hits.ReplaceAll(Array.Empty<RestoreTreeRow>());
        Found.ReplaceAll(Array.Empty<RestoreTreeRow>());
    }

    /// <summary>Adds what was found, with the folders above it.</summary>
    private void AddFound(TreeEntry entry)
    {
        if (!_found.Add(entry.Path)) return;
        Place(entry);
        Hits.Add(FoundRow(entry));
        if (_foundRows.TryGetValue(entry.Path, out var row)) row.RefreshFound();
    }

    private void Place(TreeEntry entry)
    {
        if (_foundParent.ContainsKey(entry.Path)) return;
        var parent = entry.IsMissing ? MissingFolder(entry.Path) : TreeTicks.ParentOf(entry.Path);
        if (parent.Length > 0 && !_foundParent.ContainsKey(parent))
            Place(_reading.Index?.Node(parent) is { } node
                ? new TreeEntry(parent, NameOf(parent), true, node.SizeBytes, node.ModifiedUtc)
                : new TreeEntry(parent, NameOf(parent), true, 0, DateTime.MinValue));
        _foundParent[entry.Path] = parent;
        if (!_foundIn.TryGetValue(parent, out var items)) _foundIn[parent] = items = new List<TreeEntry>();
        var at = items.BinarySearch(entry, OrderComparer);
        items.Insert(at < 0 ? ~at : at, entry);
    }

    private int FoundDepth(string path)
    {
        var depth = 0;
        for (var p = _foundParent.GetValueOrDefault(path, ""); p.Length > 0; p = _foundParent.GetValueOrDefault(p, "")) depth++;
        return depth;
    }

    private RestoreTreeRow FoundRow(TreeEntry entry, int? depth = null)
    {
        if (_foundRows.TryGetValue(entry.Path, out var row)) return row;
        return _foundRows[entry.Path] = new RestoreTreeRow(this, entry, depth ?? FoundDepth(entry.Path), inSearch: true);
    }

    /// <summary>The rows inside a folder of the search's tree, and inside those open.</summary>
    private List<RestoreTreeRow> FoundRows(string folder, int depth)
    {
        var rows = new List<RestoreTreeRow>();
        void Add(string at, int level)
        {
            IReadOnlyList<TreeEntry>? entries = _foundIn.TryGetValue(at, out var items) ? items : _folders.GetValueOrDefault(at);
            if (entries is null) return;
            foreach (var entry in entries)
            {
                var row = FoundRow(entry, level);
                rows.Add(row);
                if (!row.CanExpand) continue;
                row.IsExpanded = _foundIn.ContainsKey(entry.Path)
                    ? !_foundClosed.Contains(entry.Path)
                    : _foundOpened.Contains(entry.Path) && _folders.ContainsKey(entry.Path);
                if (row.IsExpanded) Add(entry.Path, level + 1);
            }
        }
        Add(folder, depth);
        return rows;
    }

    /// <summary>Shows the search's tree as it now is: what arrived is
    /// inserted where it goes, the rows already shown stay as they are.</summary>
    private void ShowFound()
    {
        var fresh = FoundRows("", 0);
        if (Found.Count == 0 || fresh.Count < Found.Count) { Found.ReplaceAll(fresh); return; }
        var runs = new List<(int At, List<RestoreTreeRow> Rows)>();
        int i = 0, j = 0;
        while (j < fresh.Count)
        {
            if (i < Found.Count && ReferenceEquals(Found[i], fresh[j])) { i++; j++; continue; }
            var run = (At: j, Rows: new List<RestoreTreeRow>());
            while (j < fresh.Count && !(i < Found.Count && ReferenceEquals(Found[i], fresh[j]))) run.Rows.Add(fresh[j++]);
            runs.Add(run);
        }
        // A row gone, or too many places: shown again as a whole.
        if (i < Found.Count || runs.Count > 64) { Found.ReplaceAll(fresh); return; }
        foreach (var run in runs) Found.InsertRange(run.At, run.Rows);
    }

    private async Task ToggleFoundAsync(RestoreTreeRow row)
    {
        var holdsFound = _foundIn.ContainsKey(row.Path);
        if (row.IsExpanded)
        {
            if (holdsFound) _foundClosed.Add(row.Path);
            else _foundOpened.Remove(row.Path);
            row.IsExpanded = false;
            var at = Found.IndexOf(row);
            if (at < 0) return;
            var end = at + 1;
            while (end < Found.Count && Found[end].Depth > row.Depth) end++;
            Found.RemoveRange(at + 1, end - at - 1);
            return;
        }
        if (holdsFound) _foundClosed.Remove(row.Path);
        else
        {
            row.IsLoading = !_folders.ContainsKey(row.Path) && !_reading.IsDone;
            try { await ChildrenAsync(row.Path); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                await FailedAsync(ex);
                return;
            }
            finally { row.IsLoading = false; }
            _foundOpened.Add(row.Path);
        }
        var index = Found.IndexOf(row);
        if (index < 0 || row.IsExpanded) return;
        row.IsExpanded = true;
        Found.InsertRange(index + 1, FoundRows(row.Path, row.Depth + 1));
    }

    /// <summary>Every word typed is in the path, and one in the name
    /// ("photos 2024" finds the folder Photos/2024, whose files show inside
    /// it); a word with * or ? is a name's pattern ("*.pdf", "report-??.docx").</summary>
    internal static Func<string, bool> Matcher(string query)
    {
        // Each test: whether the path has the word, and whether its name does.
        var tests = new List<Func<string, (bool InPath, bool InName)>>();
        foreach (var word in SnapshotPaths.Slashes(query).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (word.IndexOfAny(['*', '?']) >= 0)
            {
                var pattern = new Regex("^" + Regex.Escape(word).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                var inPath = word.Contains('/');
                tests.Add(path => pattern.IsMatch(inPath ? path : NameOf(path)) is var match ? (match, match) : default);
            }
            else tests.Add(path =>
            {
                var at = path.LastIndexOf(word, StringComparison.OrdinalIgnoreCase);
                return (at >= 0, at >= 0 && at + word.Length > path.LastIndexOf('/') + 1);
            });
        }
        return path =>
        {
            var inName = false;
            foreach (var test in tests)
            {
                var (has, named) = test(path);
                if (!has) return false;
                inName |= named;
            }
            return inName;
        };
    }

    // ----------------

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reading.Arrived -= OnArrived;
        Ticks.Changed -= OnTicksChanged;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }
}

/// <summary>An observable list that can be replaced in one change (a reset)
/// instead of one notification per item, and grown or shortened by many at
/// once (U405).</summary>
public sealed class RowCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void AddRange(IReadOnlyList<T> items) => InsertRange(Count, items);

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        if (items.Count == 0) return;
        CheckReentrancy();
        ((List<T>)Items).InsertRange(index, items);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, items as System.Collections.IList ?? items.ToList(), index));
    }

    public void RemoveRange(int index, int count)
    {
        if (count <= 0) return;
        CheckReentrancy();
        var removed = ((List<T>)Items).GetRange(index, count);
        ((List<T>)Items).RemoveRange(index, count);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, index));
    }

    private void Changed(NotifyCollectionChangedEventArgs change)
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(change);
    }
}
