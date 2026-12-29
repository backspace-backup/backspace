using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// One node in the source-picker tree — a drive or a directory.
///
/// State that matters for the UI: <see cref="IsChecked"/> (tri-state —
/// true = whole subtree, false = not included, null = some descendants
/// ticked) and <see cref="IsExpanded"/> (drives lazy-populate their
/// children on first expand so we don't walk millions of files on open).
///
/// Checkbox propagation rules:
///   • Ticking a node ticks every descendant.
///   • Unticking a node unticks every descendant.
///   • Changing a child propagates up: parent becomes partial (null) if
///     siblings differ, true if all are true, false if all are false.
///
/// The propagation is driven from the view binding; mutations set by
/// descendant reconciliation skip propagation via the *WithoutPropagation
/// helpers so we don't end up in a "child updates parent which updates
/// children" loop.
/// </summary>
public sealed partial class FileSystemNode : ObservableObject
{
    public string Path { get; }
    public string DisplayName { get; }
    public bool IsDirectory { get; }
    public bool IsMounted { get; }
    public long? FreeBytes { get; set; }
    /// <summary>A drive at the top of the tree, shown with its icon and free space (U406).</summary>
    public bool IsDrive => Parent is null && !IsPlaceholder;
    public bool IsFolder => Parent is not null && IsDirectory && !IsPlaceholder;
    public bool IsFile => !IsDirectory && !IsPlaceholder;
    public string FreeLabel => FreeBytes is { } free ? Services.HumanFormat.Size(free) : "";

    public FileSystemNode? Parent { get; set; }
    public ObservableCollection<FileSystemNode> Children { get; } = new();

    [ObservableProperty] private bool? _isChecked = false;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isLoadingChildren;

    private bool _asked, _childrenPopulated;
    private bool _suppressPropagation;

    /// <summary>
    /// True when this specific node was the target of an explicit user
    /// tick (or a preset-load that pinned exactly this path) — as
    /// opposed to having inherited True from a parent's down-propagation
    /// or from reconcile-up because every materialised child happens to
    /// be True.
    ///
    /// This is the field that finally fixes the recurring "user ticked
    /// D:\Toolbox\Shared\Notepad++ Portable, got back D:\Toolbox"
    /// bug. Reconcile-up bubbles a parent's IsChecked to True whenever
    /// all its (materialised) children are True, which is correct for
    /// tri-state visual display but wrong for cover computation: a
    /// parent that's only True because its sole child was ticked is NOT
    /// what the user picked. Tracking explicit-tick separately lets the
    /// cover algorithm prefer the deepest explicit-ticked node.
    /// </summary>
    public bool ExplicitlyTicked { get; private set; }

    /// <summary>Whether this folder itself is in the backup: ticked by the
    /// person, by a tick above it, or by the backup it was opened with.
    /// Unticking every folder inside it leaves it partly ticked, never
    /// unticked: its own files and folders added later are still backed up
    /// (owner, 10 December 2026, U359: "I want to select FTP but not the CCTV
    /// subfolder"). A box ticked only because everything inside it was
    /// ticked one by one doesn't count.</summary>
    private bool? _included;
    internal bool SelfIncluded => _included ?? (Presets?.Includes(Path) ?? false);

    /// <summary>A folder the backup leaves out while something inside it is a
    /// source of its own, as the list was opened: it stays left out, and what
    /// is ticked inside it stays a source (review, 28 December 2026, U463).</summary>
    internal bool LeftOutAroundSources => !UserSet && !SelfIncluded && Presets?.Excluded.Contains(NormalizeForCompare(Path)) == true;

    /// <summary>
    /// Paths the picker was opened with that should be auto-ticked when
    /// the matching node materialises during lazy expansion. Carries
    /// down through the tree (each PopulateChildren passes the same
    /// ref into its new children). Without this, re-opening the picker
    /// on an existing source like
    /// <c>D:\Toolbox\Shared\Notepad++ Portable</c> would mark D:
    /// as partial-tri-state but the actual descendant would render
    /// unticked once the user finally drilled down to it — and on
    /// confirm the picker would either drop the selection or return
    /// a wrong (parent) path.
    /// </summary>
    internal System.Collections.Generic.HashSet<string>? PreTickedPaths
    {
        get => Presets?.Sources;
        set => Presets = value is null ? null : new PickerPresets(value, null);
    }

    /// <summary>What the list was opened with: the backup's sources and the
    /// folders unticked inside them (U302). Shared by every node; read only
    /// while a node still shows the state it was opened with.</summary>
    internal PickerPresets? Presets { get; set; }

    /// <summary>True once the person clicked this node's box after the list
    /// opened: an exclusion saved below it no longer stands unless the tree
    /// still shows it (U302).</summary>
    public bool UserSet { get; private set; }

    /// <summary>
    /// Sentinel path for the "Loading…" placeholder child. Avalonia's
    /// TreeView only renders the expand chevron when a node has at least
    /// one item in its bound ItemsSource; we add a placeholder so the
    /// chevron shows up for every directory, then swap in real children
    /// when the user first expands. This is the classic WPF/Avalonia
    /// dummy-child pattern for lazy filesystem trees.
    /// </summary>
    internal const string PlaceholderPath = "__backspace_placeholder__";

    public bool IsPlaceholder => Path == PlaceholderPath;

    /// <param name="hasFolders">Whether it holds a folder, when its list already
    /// said so; looked up here otherwise.</param>
    public FileSystemNode(string path, string displayName, bool isDirectory, bool isMounted = true, bool? hasFolders = null)
    {
        Path = path;
        DisplayName = displayName;
        IsDirectory = isDirectory;
        IsMounted = isMounted;

        // Only add the placeholder (which forces the expand chevron to
        // render) when the directory ACTUALLY has at least one subdir.
        // Earlier we added the placeholder unconditionally and the
        // chevron disappeared after the user clicked it on a leaf
        // directory — bad UX, looked like the arrow was broken.
        // EnumerateDirectories().Any() bails after the first hit, so
        // the probe is cheap on local disk; we swallow any IO errors
        // (UnauthorizedAccessException, network unreachable, etc.)
        // and treat them as "no children" — at worst the user has to
        // refresh the picker if a previously-empty folder later gains
        // children, which is not a path the picker is performance-
        // critical for.
        if (isDirectory && isMounted && !IsPlaceholder && (hasFolders ?? HasAnySubdirectory(path)))
            Children.Add(CreatePlaceholder());
    }

    internal static bool HasAnySubdirectory(string path)
    {
        try
        {
            using var e = new DirectoryInfo(Services.ResticEngine.ToLiteral(path)).EnumerateDirectories().GetEnumerator();
            return e.MoveNext();
        }
        catch { return false; }
    }

    private static FileSystemNode CreatePlaceholder() =>
        new FileSystemNode(PlaceholderPath, Tr.Get("Code_FileSystemNode_Loading"), isDirectory: false, isMounted: false);

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !_asked) PopulateChildren();
    }

    partial void OnIsCheckedChanged(bool? value)
    {
        if (_suppressPropagation) return;

        // Record the explicit-tick intent: this code path only runs on
        // an actual user click (the suppressed-propagation branches
        // above handle inherited / programmatic mutations). True →
        // user ticked this exact node; false → user unticked. Null is
        // unusual on a user click (tri-state cycle never lands there
        // in our usage) and we leave the flag alone.
        UserSet = true;
        if (value == true) { ExplicitlyTicked = true; _included = true; }
        else if (value == false) { ExplicitlyTicked = false; _included = false; }

        // Propagate DOWN: parent changing to true/false sets every
        // descendant to the same concrete value. null is a read-only UI
        // state (partial), not something we propagate.
        if (value == true || value == false)
        {
            foreach (var c in Children) c.SetCheckedPropagateDown(value);
        }

        // Propagate UP: re-evaluate parent's state now that this node
        // changed.
        Parent?.ReconcileFromChildren();
        var top = this;
        while (top.Parent is { } above) top = above;
        top.BoxChanged?.Invoke(this);
    }

    /// <summary>On a top entry: the person changed a box of its tree.</summary>
    internal Action<FileSystemNode>? BoxChanged { get; init; }

    /// <summary>Shows a change made under another top entry. <paramref name="same"/>:
    /// to this very folder, which is then picked here too: without that, its
    /// folders became sources one by one and its own files none (U463).</summary>
    internal void Mirror(bool ticked, bool same)
    {
        SetCheckedPropagateDown(ticked);
        ExplicitlyTicked = ticked && same;
        Parent?.ReconcileFromChildren();
    }

    /// <summary>Set this node's checked state and push it through descendants.</summary>
    private void SetCheckedPropagateDown(bool? value)
    {
        // A tick or untick above replaces any pick made below it (U302):
        // a folder ticked, then unticked with its parent, is no longer a
        // pick of its own when the parent is ticked again.
        ExplicitlyTicked = false;
        if (value is { } included) _included = included;
        if (IsChecked == value) return;
        _suppressPropagation = true;
        IsChecked = value;
        _suppressPropagation = false;
        foreach (var c in Children) c.SetCheckedPropagateDown(value);
    }

    /// <summary>Set without either up- or down-propagation (used by picker VM seeding).</summary>
    public void SetCheckedWithoutPropagation(bool? value)
    {
        if (value is { } included) _included = included;
        _suppressPropagation = true;
        IsChecked = value;
        _suppressPropagation = false;
    }

    /// <summary>Same as <see cref="SetCheckedWithoutPropagation"/> but
    /// also marks this node as explicitly ticked — used when the
    /// PreTickedPaths set contains this node's exact path (i.e., the
    /// node was a saved source last time, so its tick is the user's
    /// explicit pick).</summary>
    public void SetExplicitlyCheckedWithoutPropagation(bool? state = true)
    {
        _suppressPropagation = true;
        IsChecked = state;
        ExplicitlyTicked = true;
        _included = true;
        _suppressPropagation = false;
    }

    /// <summary>
    /// Re-compute this node's tri-state from its current children's
    /// states. No-op if children haven't been populated — we don't want
    /// collapsing a lazy subtree to flip the parent's checkbox.
    /// </summary>
    private void ReconcileFromChildren()
    {
        if (!_childrenPopulated || Children.Count == 0) return;

        bool allTrue = true, allFalse = true;
        foreach (var c in Children)
        {
            if (c.IsChecked != true) allTrue = false;
            if (c.IsChecked != false) allFalse = false;
            if (!allTrue && !allFalse) break;
        }
        // Every folder inside unticked: still partly ticked when this folder
        // itself is in the backup (U359), unticked only when it never was.
        // Everything inside ticked: still partly ticked when this folder itself
        // is left out, its own files are not in the backup.
        bool? newState = allTrue ? (LeftOutAroundSources ? null : true) : (allFalse && !SelfIncluded ? false : null);
        // Every folder inside unticked: this folder is no longer a pick, so
        // ticking one of them later makes that one a source (U302).
        if (newState == false) ExplicitlyTicked = false;
        if (IsChecked == newState) return;
        _suppressPropagation = true;
        IsChecked = newState;
        _suppressPropagation = false;
        Parent?.ReconcileFromChildren();
    }

    /// <summary>How long the window waits for a folder's list. One that takes
    /// longer (a sleeping disk, a network folder, thousands of folders) keeps its
    /// "Loading…" line and is filled when its list comes, so the window never
    /// stops answering (U438).</summary>
    internal static TimeSpan AnswerTime = TimeSpan.FromMilliseconds(250);

    /// <summary>Lists a folder's folders. Replaced by tests.</summary>
    internal static Func<string, System.Collections.Generic.IReadOnlyList<Listed>> Lister = ListFolders;
    internal readonly record struct Listed(string Name, bool HasFolders);

    /// <summary>Raised on the window's thread when the folders came after
    /// <see cref="AnswerTime"/>.</summary>
    internal event Action<FileSystemNode>? FilledLater;

    /// <summary>Case-insensitive order, so it is predictable across systems.</summary>
    private static System.Collections.Generic.IReadOnlyList<Listed> ListFolders(string path)
        => EnumerateSafely(path).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList()
            .AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount, 1, 8))
            .Select(d => new Listed(d.Name, HasAnySubdirectory(System.IO.Path.Join(path, d.Name)))).ToList();

    private void PopulateChildren()
    {
        if (_asked) return;
        _asked = true;
        if (!IsDirectory || !IsMounted) { _childrenPopulated = true; return; }

        IsLoadingChildren = true;
        var list = System.Threading.Tasks.Task.Run(() => Lister(Path));
        bool answered;
        try { answered = list.Wait(AnswerTime); }
        catch (AggregateException) { answered = true; }
        if (answered) Fill(list.IsCompletedSuccessfully ? list.Result : Array.Empty<Listed>());
        else _ = FillLaterAsync(list);
    }

    private async System.Threading.Tasks.Task FillLaterAsync(System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<Listed>> list)
    {
        System.Collections.Generic.IReadOnlyList<Listed> folders;
        try { folders = await list.ConfigureAwait(false); }
        catch (Exception) { folders = Array.Empty<Listed>(); }
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Fill(folders);
            FilledLater?.Invoke(this);
        });
    }

    private void Fill(System.Collections.Generic.IReadOnlyList<Listed> folders)
    {
        _childrenPopulated = true;
        try
        {
            // Remove the placeholder added at construction. We Clear()
            // unconditionally — anyone who manually seeded Children
            // before the first expand is exercising an edge case we
            // don't support (real consumers always go through the lazy
            // path, and the tests drive the real filesystem).
            Children.Clear();

            var anyChildSeeded = false;
            foreach (var d in folders)
            {
                // Named as listed, without the \\?\ prefix it was listed with.
                var child = new FileSystemNode(System.IO.Path.Join(Path, d.Name), d.Name, isDirectory: true, hasFolders: d.HasFolders)
                {
                    Parent = this,
                    // Pass the pre-tick set down so deep paths still get
                    // restored when the user expands further.
                    Presets = Presets,
                };
                // Propagate the parent's current ticked state to the
                // freshly-loaded child so expanding an all-checked node
                // doesn't reveal un-checked children, nor an unticked
                // one ticked children.
                if (IsChecked == true)
                {
                    child.SetCheckedWithoutPropagation(true);
                }
                else if (IsChecked == null && Presets is not null)
                {
                    // Partial and never opened: the state comes from what the
                    // list was opened with (a node shows partial before its
                    // children exist only then).
                    var (state, exact) = Presets.StateOf(child.Path);
                    // Exact match: this child IS one of the originally-
                    // selected paths. Mark as explicitly ticked so the
                    // cover algorithm preserves it on save (without
                    // this, reconcile-up bubbles a parent to True and
                    // the cover walk picks the parent instead — the
                    // recurring "Notepad++ Portable" truncation bug).
                    if (exact) child.SetExplicitlyCheckedWithoutPropagation(state);
                    else child.SetCheckedWithoutPropagation(state);
                    anyChildSeeded = true;
                }
                Children.Add(child);
            }

            // If we touched any descendants from PreTickedPaths, run a
            // reconcile so this node's tri-state correctly reflects the
            // newly-revealed children (it'll go to "true" if every
            // child was pre-ticked, "null" if mixed).
            if (anyChildSeeded)
                ReconcileFromChildren();
        }
        finally
        {
            IsLoadingChildren = false;
        }
    }

    /// <summary>
    /// Enumerate directories under <paramref name="parent"/>, swallowing
    /// <see cref="UnauthorizedAccessException"/> and other per-entry
    /// errors. Returns an empty sequence on any top-level error (e.g. an
    /// unmounted drive). Folders that are NEVER useful to back up
    /// (Recycle Bin, System Volume Information, Windows recovery /
    /// update transients) are filtered out — see <see cref="NeverBackupFolders"/>.
    /// </summary>
    private static System.Collections.Generic.IEnumerable<DirectoryInfo> EnumerateSafely(string parent)
    {
        DirectoryInfo[] entries;
        try
        {
            // In the \\?\ form: a folder named "..." lists its own
            // folders, not those of the one holding it (U369).
            entries = new DirectoryInfo(Services.ResticEngine.ToLiteral(parent)).GetDirectories();
        }
        // Catch the same exception SET DotNet docs list for GetDirectories
        // PLUS PathTooLongException (>260 chars when long-paths is off)
        // and SecurityException (rare ACL configurations). Without these
        // catches the picker would throw on a single deep / restricted
        // dir, leaving IsLoadingChildren=true and the user staring at
        // a half-loaded tree.
        catch (UnauthorizedAccessException)  { yield break; }
        catch (DirectoryNotFoundException)   { yield break; }
        catch (PathTooLongException)         { yield break; }
        catch (System.Security.SecurityException) { yield break; }
        catch (IOException)                  { yield break; }

        // Only at the top of a drive, where Windows keeps them: a folder of
        // the same name deeper down is the person's own (U106).
        var driveTop = string.Equals(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(parent)),
            System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(parent)) ?? ""), StringComparison.OrdinalIgnoreCase);
        foreach (var d in entries)
        {
            if (driveTop && NeverBackupFolders.Contains(d.Name)) continue;
            yield return d;
        }
    }

    internal static string NormalizeForCompare(string p) =>
        string.IsNullOrEmpty(p) ? "" : p.TrimEnd('\\', '/');

    /// <summary>
    /// Folders that we hide unconditionally from the source picker.
    /// These are protected / transient / regenerated by Windows and
    /// trying to back them up either fails outright (NTFS ACLs deny
    /// non-SYSTEM read) or wastes space on contents the user doesn't
    /// own and can't usefully restore.
    /// <para>
    /// Drive-root system stuff:
    ///   $RECYCLE.BIN, $Recycle.Bin           — per-user recycle bin
    ///   System Volume Information            — VSS / index / restore points
    ///   Config.Msi                           — MSI installer transient
    ///   $WinREAgent, $GetCurrent, $SysReset  — Windows update / reset temp
    ///   $WINDOWS.~BT, $WINDOWS.~WS           — in-place upgrade staging
    /// </para>
    /// <para>
    /// User-profile transients that are noise in a backup:
    ///   OneDriveTemp                         — OneDrive cache
    ///   MSOCache                             — Office installer cache
    ///   PerfLogs                             — Windows perf counter logs (almost always empty)
    /// </para>
    /// Comparison is OrdinalIgnoreCase because Windows is case-insensitive
    /// and these names appear with slightly different casings across
    /// Windows versions.
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<string> NeverBackupFolders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "$RECYCLE.BIN",
            "$Recycle.Bin",
            "System Volume Information",
            "Config.Msi",
            "$WinREAgent",
            "$GetCurrent",
            "$SysReset",
            "$WINDOWS.~BT",
            "$WINDOWS.~WS",
            "OneDriveTemp",
            "MSOCache",
            "PerfLogs",
        };
}

/// <summary>What the folder list was opened with (U302): the backup's sources
/// and the folders left out inside them. A node that still shows the state it
/// was opened with takes its children's states from here.</summary>
internal sealed class PickerPresets
{
    public System.Collections.Generic.HashSet<string> Sources { get; }
    public System.Collections.Generic.HashSet<string> Excluded { get; }

    public PickerPresets(System.Collections.Generic.HashSet<string> sources, System.Collections.Generic.IEnumerable<string>? excluded)
    {
        Sources = sources;
        // Only a folder inside a source is left out of anything.
        Excluded = new System.Collections.Generic.HashSet<string>(
            (excluded ?? Array.Empty<string>()).Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(FileSystemNode.NormalizeForCompare)
                .Where(e => sources.Any(s => Under(e, s))),
            Services.DownloadsRelocation.PathComparer);
    }

    /// <summary>The box <paramref name="path"/> shows when the list opens, and
    /// whether it is itself one of the sources. A source or a folder inside one
    /// is ticked, partly when something inside it is left out; a left-out
    /// folder is unticked, partly ticked when something inside it is a source
    /// of its own; a folder above a source is partly ticked. The nearest one
    /// above decides.</summary>
    public (bool? State, bool Exact) StateOf(string path)
    {
        var key = FileSystemNode.NormalizeForCompare(path);
        if (Includes(key)) return (Excluded.Any(e => Under(e, key)) ? null : true, Sources.Contains(key));
        return (Sources.Any(s => Under(s, key)) ? null : false, false);
    }

    /// <summary>The folder is in the backup it was opened with: a source,
    /// or inside one and not left out.</summary>
    public bool Includes(string path)
    {
        var key = FileSystemNode.NormalizeForCompare(path);
        return Nearest(Sources, key) is { } source && !(Nearest(Excluded, key) > source);
    }

    /// <summary>The length of the longest of <paramref name="folders"/> that is
    /// <paramref name="path"/> or holds it, or null.</summary>
    internal static int? Nearest(System.Collections.Generic.IEnumerable<string> folders, string path)
    {
        var key = FileSystemNode.NormalizeForCompare(path);
        int? nearest = null;
        foreach (var f in folders)
        {
            var folder = FileSystemNode.NormalizeForCompare(f);
            if (!(nearest >= folder.Length) && (string.Equals(folder, key, Services.DownloadsRelocation.PathComparison) || Under(key, folder)))
                nearest = folder.Length;
        }
        return nearest;
    }

    internal static bool Under(string child, string parent)
    {
        var c = FileSystemNode.NormalizeForCompare(child);
        var p = FileSystemNode.NormalizeForCompare(parent);
        return c.Length > p.Length + 1 && c.StartsWith(p, Services.DownloadsRelocation.PathComparison)
            && (c[p.Length] == System.IO.Path.DirectorySeparatorChar || c[p.Length] == System.IO.Path.AltDirectorySeparatorChar);
    }
}
