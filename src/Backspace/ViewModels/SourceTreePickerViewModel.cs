using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// VM behind <see cref="Views.SourceTreePickerWindow"/>. Presents drives +
/// directories as a lazy-populated tree with tri-state checkboxes, and
/// produces the backup's sources and the folders left out inside them.
///
/// The rule (U302, 4 December 2026): a ticked folder is one source with
/// everything in it, folders made later included. A folder unticked inside
/// it is left out (<see cref="Exclusions"/>, written as rules by
/// <see cref="Services.PickerExclusions"/>); a folder ticked again inside
/// an unticked one leaves out only its unticked siblings. A left-out folder
/// holds something ticked only when the backup was given so: a source added by
/// its path inside it, kept as it is. Folders ticked one by one, with
/// nothing ticked above them, are separate sources, even when together they
/// fill their parent.
/// </summary>
public sealed partial class SourceTreePickerViewModel : ViewModelBase
{
    public ObservableCollection<FileSystemNode> Roots { get; } = new();

    /// <summary>The sources: the ticked folders with nothing ticked above
    /// them. Populated by <see cref="Confirm"/>; null after Cancel.</summary>
    public List<string>? Result { get; private set; }

    /// <summary>The folders left out inside <see cref="Result"/>'s sources.
    /// Populated by <see cref="Confirm"/>.</summary>
    public List<string> Exclusions { get; private set; } = new();

    /// <summary>Why Confirm could not finish: a folder unticked where no
    /// rule can leave it out.</summary>
    [ObservableProperty] private string? _error;

    private readonly HashSet<string> _initiallyChecked;
    private readonly PickerPresets _presets;

    /// <summary>The sources as they were given: compared without a last
    /// separator, a drive not connected ("D:\") came back as "D:", which
    /// Windows reads as another folder (review, 28 December 2026, U463).</summary>
    private readonly Dictionary<string, string> _asGiven = new(Services.DownloadsRelocation.PathComparer);

    public SourceTreePickerViewModel(IEnumerable<string> initiallyChecked)
        : this(initiallyChecked, null) { }

    /// <param name="initiallyExcluded">The folders the backup leaves out inside
    /// its sources (<see cref="Services.PickerExclusions.Read"/>): shown
    /// unticked, and kept when the person does not change them.</param>
    public SourceTreePickerViewModel(IEnumerable<string> initiallyChecked, IEnumerable<string>? initiallyExcluded)
    {
        // Normalise once, store as a HashSet so the per-child membership
        // check in FileSystemNode.PopulateChildren is O(1). Previously
        // only the root was seeded as partial-tri-state and the actual
        // descendant leaves stayed unticked when revealed by lazy
        // expansion — re-opening the picker on an existing source like
        // "D:\Toolbox\Shared\Notepad++ Portable" looked like the
        // previous selection had been lost. The set is now passed down
        // through every PopulateChildren call so deep matches re-tick.
        _initiallyChecked = new HashSet<string>(Services.DownloadsRelocation.PathComparer);
        foreach (var path in (initiallyChecked ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            var key = FileSystemNode.NormalizeForCompare(path);
            _initiallyChecked.Add(key);
            _asGiven.TryAdd(key, path);
        }
        _presets = new PickerPresets(_initiallyChecked, initiallyExcluded);
        PopulateRoots();
    }

    /// <summary>A top-level node for <paramref name="root"/>, its box as the
    /// list opens. Also the seam tests use for a folder they control.</summary>
    internal FileSystemNode CreateRoot(string root, string label, bool mounted = true, bool? hasFolders = null)
    {
        var node = new FileSystemNode(root, label, isDirectory: true, mounted, hasFolders)
        {
            // Carry the presets into the tree so deep matches get re-ticked
            // (and left-out folders unticked) on lazy expansion.
            Presets = _presets,
            BoxChanged = ShowInOtherRoots,
        };
        var (state, exact) = _presets.StateOf(root);
        if (exact) node.SetExplicitlyCheckedWithoutPropagation(state);
        else node.SetCheckedWithoutPropagation(state);
        return node;
    }

    private sealed record DriveLook(string Root, string Label, bool Mounted, long? Free, bool HasFolders);

    /// <summary>Asked of each drive away from the window's thread. Replaced by
    /// tests, for a drive that doesn't answer.</summary>
    internal static Func<DriveInfo, bool> IsReady = drive => drive.IsReady;

    /// <summary>On macOS and Linux every mounted file system is listed, those of
    /// the system itself too: only the ones holding a person's files are shown.
    /// All are still inside "/".</summary>
    internal static bool HoldsFiles(string root, DriveType type)
    {
        if (Services.Platform.PlatformInfo.IsWindows || root == "/") return true;
        string[] system = ["/System/", "/proc", "/sys", "/dev", "/snap/", "/boot", "/private/var/", "/var/lib/"];
        return type != DriveType.Ram && !system.Any(s => root.StartsWith(s, StringComparison.Ordinal))
            && (!root.StartsWith("/run/", StringComparison.Ordinal) || root.StartsWith("/run/media/", StringComparison.Ordinal));
    }

    private static DriveLook? LookAt(DriveInfo drive)
    {
        // DriveInfo throws on some NetworkInformation-backed drives
        // when you read Name/IsReady/TotalSize. Guard each.
        try
        {
            var root = drive.RootDirectory.FullName;
            if (!HoldsFiles(root, drive.DriveType)) return null;
            var mounted = IsReady(drive);
            return new(root, BuildDriveLabel(drive, mounted), mounted, mounted ? drive.AvailableFreeSpace : null,
                mounted && FileSystemNode.HasAnySubdirectory(root));
        }
        catch { return null; }
    }

    private void PopulateRoots()
    {
        // Every drive at once; one that doesn't answer (a mount of a phone out
        // of reach: 40 s, U247) is listed as loading, and completed when it does.
        var looks = DriveInfo.GetDrives().Select(d => (Drive: d, Look: Task.Run(() => LookAt(d)))).ToList();
        try { Task.WaitAll(looks.Select(l => (Task)l.Look).ToArray(), FileSystemNode.AnswerTime); }
        catch (AggregateException) { }
        foreach (var (drive, look) in looks)
        {
            if (look.IsCompleted)
            {
                if (look.IsCompletedSuccessfully && look.Result is { } seen) Roots.Add(RootOf(seen));
                continue;
            }
            var waiting = CreateRoot(drive.Name, $"{DriveName(drive)} ({Tr.Get("Code_FileSystemNode_Loading")})", mounted: false);
            Roots.Add(waiting);
            _ = CompleteLaterAsync(waiting, look);
        }

        // Pre-expand the path leading to each preset so the user can
        // SEE their previously-selected folders without having to
        // hand-walk the tree on every re-open. Earlier we deferred
        // expansion to user click — fine for fresh state, awful UX
        // when re-opening on existing sources.
        EagerExpandToPresets();
    }

    private FileSystemNode RootOf(DriveLook seen)
    {
        var node = CreateRoot(seen.Root, seen.Label, seen.Mounted, seen.HasFolders);
        node.FreeBytes = seen.Free;
        return node;
    }

    private async Task CompleteLaterAsync(FileSystemNode waiting, Task<DriveLook?> look)
    {
        var seen = await look.ConfigureAwait(false);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var index = Roots.IndexOf(waiting);
            if (index < 0) return;
            if (seen is null) { Roots.RemoveAt(index); return; }
            var node = RootOf(seen);
            if (waiting.UserSet) node.IsChecked = waiting.IsChecked;
            Roots[index] = node;
            EagerExpandToPresets(node);
        });
    }

    /// <summary>
    /// For each preset path, walk down from the matching root and
    /// set IsExpanded=true on each ancestor node. PopulateChildren
    /// fires off OnIsExpandedChanged when IsExpanded flips, which
    /// materialises children + propagates the pre-tick state.
    /// </summary>
    private void EagerExpandToPresets(FileSystemNode? only = null)
    {
        // The folders left out are shown too: the list opens on what the
        // backup really holds.
        foreach (var preset in _initiallyChecked.Concat(_presets.Excluded))
        {
            var presetKey = FileSystemNode.NormalizeForCompare(preset);
            // The drive it is on: the longest match, as every mounted drive is
            // also inside "/" on macOS and Linux.
            var root = Roots.Where(r => IsUnderOrEqual(presetKey, FileSystemNode.NormalizeForCompare(r.Path)))
                .MaxBy(r => FileSystemNode.NormalizeForCompare(r.Path).Length);
            if (root is null || (only is not null && root != only)) continue;
            ExpandTo(root, presetKey);
        }
    }

    private static void ExpandTo(FileSystemNode from, string presetKey)
    {
        FileSystemNode? cursor = from;

        // Walk down. At each step, expand the node (which lists its
        // folders), then find the child whose path is an
        // ancestor-or-equal of the preset.
        while (cursor is not null)
        {
            var cursorKey = FileSystemNode.NormalizeForCompare(cursor.Path);
            if (PathEquals(cursorKey, presetKey)) break; // we're at the preset
            cursor.IsExpanded = true;
            // Its folders are still coming: the walk goes on once they are there.
            if (cursor.IsLoadingChildren) { cursor.FilledLater += node => ExpandTo(node, presetKey); break; }
            FileSystemNode? next = null;
            foreach (var c in cursor.Children)
            {
                if (c.IsPlaceholder) continue;
                var ck = FileSystemNode.NormalizeForCompare(c.Path);
                if (IsUnderOrEqual(presetKey, ck))
                {
                    next = c;
                    break;
                }
            }
            cursor = next;
        }
    }

    private static string DriveName(DriveInfo d) => d.Name.TrimEnd('\\', '/') is { Length: > 0 } name ? name : d.Name;

    private static string BuildDriveLabel(DriveInfo d, bool ready)
    {
        try
        {
            if (!ready) return $"{DriveName(d)} (offline)";
            // macOS and Linux give the mount's path as its label.
            var volLabel = string.IsNullOrWhiteSpace(d.VolumeLabel) || d.VolumeLabel == d.Name
                ? DescribeDriveType(d.DriveType)
                : d.VolumeLabel;
            return $"{DriveName(d)} ({volLabel})";
        }
        catch { return d.Name; }
    }

    private static string DescribeDriveType(DriveType t) => t switch
    {
        DriveType.Fixed      => Tr.Get("Code_SourceTree_LocalDisk"),
        DriveType.Removable  => Tr.Get("Code_SourceTree_Removable"),
        DriveType.Network    => Tr.Get("Code_SourceTree_Network"),
        DriveType.CDRom      => "CD/DVD",
        _                    => Tr.Get("Code_SourceTree_Drive"),
    };

    private static bool PathEquals(string a, string b) =>
        string.Equals(NormalizePath(a), NormalizePath(b), Services.DownloadsRelocation.PathComparison);

    private static bool IsUnderOrEqual(string maybeChild, string maybeParent)
    {
        var c = NormalizePath(maybeChild);
        var p = NormalizePath(maybeParent);
        if (p.Length == 0) return true;
        if (c.Length < p.Length) return false;
        if (!c.StartsWith(p, Services.DownloadsRelocation.PathComparison)) return false;
        return c.Length == p.Length || c[p.Length] == Path.DirectorySeparatorChar;
    }

    private static string NormalizePath(string p) =>
        string.IsNullOrEmpty(p) ? "" : p.TrimEnd('\\', '/');

    [RelayCommand]
    private void Confirm()
    {
        var cover = new List<string>();
        var excluded = new List<string>();
        // On macOS and Linux a mounted disk is listed on its own and is also
        // inside "/": one of the two decides for its folders (U463).
        foreach (var r in Roots.Where(r => !r.IsPlaceholder).OrderBy(r => NormalizePath(r.Path).Length))
        {
            if (DecidingRoot(r.Path) != r) continue;
            cover.RemoveAll(s => IsUnderOrEqual(s, r.Path));
            excluded.RemoveAll(e => IsUnderOrEqual(e, r.Path));
            if (PickerPresets.Nearest(cover, r.Path) is { } source && !(PickerPresets.Nearest(excluded, r.Path) > source))
                CollectInside(r, cover, excluded);
            else CollectSources(r, cover, excluded);
        }

        // Add back any preset path that the user didn't explicitly
        // touch. Without this, re-opening the picker on an existing
        // source list and clicking Save without ever expanding the
        // tree silently dropped the deep preset paths.
        //
        // Decision per preset:
        //   • Cover already contains the preset OR an ancestor → covered, skip.
        //   • Cover already contains a DESCENDANT of the preset
        //     → the user picked something narrower under the preset
        //       (e.g. unticked "D:\Toolbox\Shared" and ticked just
        //       "D:\Toolbox\Shared\Notepad++ Portable"); don't add
        //       the parent back, that would give us BOTH and the user
        //       sees the parent in the chip list. This was the
        //       "Notepad++ Portable" truncation bug.
        //   • Materialized AND IsChecked == false  → user unticked, drop.
        //   • Materialized AND IsChecked == null   → user partial-modified
        //                                            inside this preset;
        //                                            the walk already
        //                                            captured it. DON'T re-add.
        //   • Materialized AND IsChecked == true   → still entirely ticked,
        //                                            keep.
        //   • Not materialized (user never expanded down to it) → keep.
        foreach (var preset in _initiallyChecked)
        {
            if (IsCoveredByAny(cover, preset)) continue;
            if (CoverHasDescendantOf(cover, preset)) continue;
            var materialized = FindMaterialized(preset);
            if (materialized is null) { cover.Add(_asGiven[preset]); continue; }
            // Only re-add when still fully ticked.
            if (materialized.IsChecked == true) cover.Add(_asGiven[preset]);
        }

        // A saved left-out folder the tree never showed stays left out, unless
        // the person changed a box above it (U302): ticking its parent means
        // everything in it, unticking a folder above it covers it.
        foreach (var preset in _presets.Excluded)
        {
            if (FindMaterialized(preset) is not null) continue; // The walk decided.
            if (IsCoveredByAny(excluded, preset)) continue;
            var source = cover.FirstOrDefault(s => PickerPresets.Under(preset, s));
            if (source is null) continue;
            if (MaterializedAncestors(preset).Any(n => n.UserSet && IsUnderOrEqual(n.Path, source))) continue;
            excluded.Add(preset);
        }

        // A source inside a folder left out, which the tree doesn't show (its
        // drive still loading), is not in the source around that folder: it
        // stays one of its own (review, 28 December 2026, U463).
        foreach (var preset in _initiallyChecked)
            if (PickerPresets.Nearest(excluded, preset) > (PickerPresets.Nearest(cover, preset) ?? -1)
                && FindMaterialized(preset) is null && !MaterializedAncestors(preset).Any(n => n.UserSet))
                cover.Add(_asGiven[preset]);

        // Every folder left out must be one a rule can name exactly.
        var unwritable = excluded.Where(e => Services.PickerExclusions.Rule(e) is null).ToList();
        if (unwritable.Count > 0)
        {
            Error = Tr.Format("Code_SourceTree_BackspaceCantLeaveOutWith", string.Join(", ", unwritable));
            Result = null;
            return;
        }
        Error = null;
        Exclusions = excluded;
        Result = cover;
    }

    /// <summary>The top entries that are <paramref name="path"/> or hold it, the nearest first.</summary>
    private IEnumerable<FileSystemNode> RootsAround(string path)
        => Roots.Where(r => !r.IsPlaceholder && r.Path is not null && IsUnderOrEqual(path, r.Path)).OrderByDescending(r => NormalizePath(r.Path).Length);

    /// <summary>Of the top entries holding <paramref name="path"/>, the one whose
    /// boxes count for it: the nearest in which the person changed one that
    /// matters there, or the nearest when they changed none.</summary>
    private FileSystemNode? DecidingRoot(string path)
    {
        var around = RootsAround(path).ToList();
        if (around.Count < 2) return around.FirstOrDefault();
        var mount = around[0].Path;
        // A box above the disk's folder, or any inside it.
        bool Changed(FileSystemNode n) => !n.IsPlaceholder && n.Path is not null
            && (IsUnderOrEqual(n.Path, mount) || IsUnderOrEqual(mount, n.Path)) && (n.UserSet || n.Children.Any(Changed));
        return around.FirstOrDefault(Changed) ?? around[0];
    }

    /// <summary>A box changed under one top entry shows the same under the
    /// others that hold its folder.</summary>
    private void ShowInOtherRoots(FileSystemNode changed)
    {
        if (changed.IsChecked is not { } ticked) return;
        var top = changed;
        while (top.Parent is { } above) top = above;
        foreach (var other in Roots.Where(r => r != top && !r.IsPlaceholder && r.Path is not null).ToList())
        {
            if (IsUnderOrEqual(other.Path, changed.Path)) { other.Mirror(ticked, PathEquals(other.Path, changed.Path)); continue; }
            if (!IsUnderOrEqual(changed.Path, other.Path)) continue;
            var key = FileSystemNode.NormalizeForCompare(changed.Path);
            var twin = FindMaterializedRec(other, key);
            // The nearer entry may be the one that decides: it is opened as far as the change.
            if (twin is null && NormalizePath(other.Path).Length > NormalizePath(top.Path).Length)
            {
                ExpandTo(other, key);
                twin = FindMaterializedRec(other, key);
            }
            twin?.Mirror(ticked, same: true);
        }
    }

    /// <summary>The nodes already shown above <paramref name="path"/>, nearest first.</summary>
    private IEnumerable<FileSystemNode> MaterializedAncestors(string path)
    {
        var target = FileSystemNode.NormalizeForCompare(path);
        var found = new List<FileSystemNode>();
        void Walk(IEnumerable<FileSystemNode> level)
        {
            foreach (var n in level)
            {
                if (n.IsPlaceholder || n.Path is null) continue;
                if (!PickerPresets.Under(target, n.Path)) continue;
                if (n.Parent is null && n != DecidingRoot(path)) continue;
                found.Add(n);
                Walk(n.Children);
                return;
            }
        }
        Walk(Roots);
        found.Reverse();
        return found;
    }

    /// <summary>
    /// True iff <paramref name="cover"/> contains a path that is a
    /// strict descendant of <paramref name="path"/>. Used to skip
    /// re-injecting a preset when the user has narrowed their pick
    /// to a child of it.
    /// </summary>
    private static bool CoverHasDescendantOf(List<string> cover, string path)
    {
        var p = NormalizePath(path);
        var prefix = p.EndsWith(Path.DirectorySeparatorChar) ? p : p + Path.DirectorySeparatorChar;
        foreach (var c in cover)
        {
            var n = NormalizePath(c);
            if (n.Length <= p.Length) continue;
            if (n.StartsWith(prefix, Services.DownloadsRelocation.PathComparison)) return true;
        }
        return false;
    }

    /// <summary>
    /// True iff <paramref name="cover"/> contains <paramref name="path"/>
    /// OR an ancestor of it. Lets Confirm skip presets that are now
    /// covered by a parent the user ticked.
    /// </summary>
    private static bool IsCoveredByAny(List<string> cover, string path)
    {
        foreach (var c in cover)
            if (IsUnderOrEqual(path, c)) return true;
        return false;
    }

    /// <summary>
    /// Walk the materialised tree (only nodes whose parents have been
    /// expanded) looking for the node at <paramref name="path"/>.
    /// Returns null if the node hasn't been realised yet — meaning the
    /// user never expanded down to it, and we should preserve the
    /// preset instead of dropping it.
    /// </summary>
    private FileSystemNode? FindMaterialized(string path)
    {
        var target = FileSystemNode.NormalizeForCompare(path);
        return DecidingRoot(path) is { } root ? FindMaterializedRec(root, target) : null;
    }

    private static FileSystemNode? FindMaterializedRec(FileSystemNode node, string target)
    {
        if (node.IsPlaceholder) return null;
        if (node.Path is not null
            && string.Equals(FileSystemNode.NormalizeForCompare(node.Path), target,
                             Services.DownloadsRelocation.PathComparison))
            return node;
        foreach (var c in node.Children)
        {
            var hit = FindMaterializedRec(c, target);
            if (hit is not null) return hit;
        }
        return null;
    }

    [RelayCommand]
    private void Cancel() => Result = null;

    /// <summary>
    /// Walk the tree outside any source, collecting the sources and, inside
    /// each, the folders left out.
    ///
    /// Rules (in order of precedence at each node):
    ///   • <c>IsChecked == false</c>: skip the subtree.
    ///   • <c>ExplicitlyTicked</c> (ticked, or ticked then narrowed): this is
    ///     what the user picked (or a saved source). It is a source; its
    ///     unticked folders are left out (<see cref="CollectExcluded"/>).
    ///   • <c>IsChecked == true &amp;&amp; !ExplicitlyTicked</c>: True is
    ///     INHERITED by reconcile-up because every materialised child
    ///     happens to be true. Descend looking for the explicit tick(s)
    ///     that drove this state: folders ticked one by one stay separate
    ///     sources (owner, U302). If none is found, this node is the source.
    ///   • <c>IsChecked == null &amp;&amp; !ExplicitlyTicked</c>: just descend.
    ///
    /// This keeps the "user ticked D:\Toolbox\Shared\Notepad++ Portable,
    /// got back D:\Toolbox" regression fixed — see
    /// <see cref="FileSystemNode.ExplicitlyTicked"/> for the why.
    /// </summary>
    private static void CollectSources(FileSystemNode node, List<string> sources, List<string> excluded)
    {
        if (node.IsChecked == false || node.Path is null || node.IsPlaceholder) return;

        if (node.ExplicitlyTicked)
        {
            sources.Add(node.Path);
            CollectExcluded(node, sources, excluded);
            return;
        }

        var before = sources.Count;
        foreach (var c in node.Children) CollectSources(c, sources, excluded);
        if (node.IsChecked == true && sources.Count == before) sources.Add(node.Path);
    }

    /// <summary>Inside a source: each unticked folder is left out whole;
    /// a partly ticked one is looked into; a ticked one is backed up whole. One
    /// left out around sources of their own stays so, and they stay sources.</summary>
    private static void CollectExcluded(FileSystemNode node, List<string> sources, List<string> excluded)
    {
        if (node.IsChecked == true) return;
        foreach (var c in node.Children)
        {
            if (!c.IsPlaceholder && c.Path is not null) CollectInside(c, sources, excluded);
        }
    }

    /// <summary>One folder inside a source.</summary>
    private static void CollectInside(FileSystemNode c, List<string> sources, List<string> excluded)
    {
        if (c.IsChecked == false) excluded.Add(c.Path);
        else if (c.IsChecked == null && c.LeftOutAroundSources)
        {
            excluded.Add(c.Path);
            foreach (var inside in c.Children) CollectSources(inside, sources, excluded);
        }
        else if (c.IsChecked == null) CollectExcluded(c, sources, excluded);
    }
}

/// <summary>What the folder list returns: the sources, and the folders left
/// out inside them (U302).</summary>
public sealed record SourcePick(List<string> Sources, List<string> Exclusions);
