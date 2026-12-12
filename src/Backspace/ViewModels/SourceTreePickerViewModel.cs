using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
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
/// an unticked one leaves out only its unticked siblings, so a left-out
/// folder never holds anything ticked. Folders ticked one by one, with
/// nothing ticked above them, are separate sources, even when together they
/// fill their parent.
/// </summary>
public sealed partial class SourceTreePickerViewModel : ViewModelBase
{
    public ObservableCollection<FileSystemNode> Roots { get; } = new();

    /// <summary>The sources: the ticked folders with nothing ticked above
    /// them. Populated by <see cref="Confirm"/>; null after Cancel.</summary>
    public List<string>? Result { get; private set; }

    /// <summary>The folders left out inside <see cref="Result"/>'s sources,
    /// none of them holding anything ticked. Populated by <see cref="Confirm"/>.</summary>
    public List<string> Exclusions { get; private set; } = new();

    /// <summary>Why Confirm could not finish: a folder unticked where no
    /// rule can leave it out.</summary>
    [ObservableProperty] private string? _error;

    private readonly HashSet<string> _initiallyChecked;
    private readonly PickerPresets _presets;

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
        _initiallyChecked = new HashSet<string>(
            (initiallyChecked ?? Array.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(FileSystemNode.NormalizeForCompare),
            StringComparer.OrdinalIgnoreCase);
        _presets = new PickerPresets(_initiallyChecked, initiallyExcluded);
        PopulateRoots();
    }

    /// <summary>A top-level node for <paramref name="root"/>, its box as the
    /// list opens. Also the seam tests use for a folder they control.</summary>
    internal FileSystemNode CreateRoot(string root, string label, bool mounted = true)
    {
        var node = new FileSystemNode(root, label, isDirectory: true, mounted)
        {
            // Carry the presets into the tree so deep matches get re-ticked
            // (and left-out folders unticked) on lazy expansion.
            Presets = _presets,
        };
        var (state, exact) = _presets.StateOf(root);
        if (exact) node.SetExplicitlyCheckedWithoutPropagation(state);
        else node.SetCheckedWithoutPropagation(state);
        return node;
    }

    private void PopulateRoots()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            // DriveInfo throws on some NetworkInformation-backed drives
            // when you read Name/IsReady/TotalSize. Guard each.
            string? root;
            string label;
            bool mounted;
            long? free;
            try
            {
                root = drive.RootDirectory.FullName;
                mounted = drive.IsReady;
                label = BuildDriveLabel(drive);
                free = mounted ? drive.AvailableFreeSpace : null;
            }
            catch { continue; }

            var node = CreateRoot(root, label, mounted);
            node.FreeBytes = free;
            Roots.Add(node);
        }

        // Pre-expand the path leading to each preset so the user can
        // SEE their previously-selected folders without having to
        // hand-walk the tree on every re-open. Earlier we deferred
        // expansion to user click — fine for fresh state, awful UX
        // when re-opening on existing sources.
        EagerExpandToPresets();
    }

    /// <summary>
    /// For each preset path, walk down from the matching root and
    /// set IsExpanded=true on each ancestor node. PopulateChildren
    /// fires off OnIsExpandedChanged when IsExpanded flips, which
    /// materialises children + propagates the pre-tick state.
    /// </summary>
    private void EagerExpandToPresets()
    {
        // The folders left out are shown too: the list opens on what the
        // backup really holds.
        foreach (var preset in _initiallyChecked.Concat(_presets.Excluded))
        {
            var presetKey = FileSystemNode.NormalizeForCompare(preset);
            // Find the matching root.
            FileSystemNode? cursor = null;
            foreach (var r in Roots)
            {
                if (r.Path is not null
                    && IsUnderOrEqual(presetKey, FileSystemNode.NormalizeForCompare(r.Path)))
                {
                    cursor = r;
                    break;
                }
            }
            if (cursor is null) continue;

            // Walk down. At each step, expand the node (which
            // populates its children synchronously), then find the
            // child whose path is an ancestor-or-equal of the preset.
            while (cursor is not null)
            {
                var cursorKey = FileSystemNode.NormalizeForCompare(cursor.Path ?? "");
                if (PathEquals(cursorKey, presetKey)) break; // we're at the preset
                cursor.IsExpanded = true;
                FileSystemNode? next = null;
                foreach (var c in cursor.Children)
                {
                    if (c.IsPlaceholder || c.Path is null) continue;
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
    }

    private static string BuildDriveLabel(DriveInfo d)
    {
        try
        {
            if (!d.IsReady) return $"{d.Name.TrimEnd('\\', '/')} (offline)";
            var volLabel = string.IsNullOrWhiteSpace(d.VolumeLabel)
                ? DescribeDriveType(d.DriveType)
                : d.VolumeLabel;
            return $"{d.Name.TrimEnd('\\', '/')} ({volLabel})";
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
        string.Equals(NormalizePath(a), NormalizePath(b), StringComparison.OrdinalIgnoreCase);

    private static bool IsUnderOrEqual(string maybeChild, string maybeParent)
    {
        var c = NormalizePath(maybeChild);
        var p = NormalizePath(maybeParent);
        if (p.Length == 0) return true;
        if (c.Length < p.Length) return false;
        if (!c.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
        return c.Length == p.Length || c[p.Length] == Path.DirectorySeparatorChar;
    }

    private static string NormalizePath(string p) =>
        string.IsNullOrEmpty(p) ? "" : p.TrimEnd('\\', '/');

    [RelayCommand]
    private void Confirm()
    {
        var cover = new List<string>();
        var excluded = new List<string>();
        foreach (var r in Roots) CollectSources(r, cover, excluded);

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
            if (materialized is null) { cover.Add(preset); continue; }
            // Only re-add when still fully ticked.
            if (materialized.IsChecked == true) cover.Add(preset);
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
            if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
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
        foreach (var r in Roots)
        {
            var hit = FindMaterializedRec(r, target);
            if (hit is not null) return hit;
        }
        return null;
    }

    private static FileSystemNode? FindMaterializedRec(FileSystemNode node, string target)
    {
        if (node.IsPlaceholder) return null;
        if (node.Path is not null
            && string.Equals(FileSystemNode.NormalizeForCompare(node.Path), target,
                             StringComparison.OrdinalIgnoreCase))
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
            CollectExcluded(node, excluded);
            return;
        }

        var before = sources.Count;
        foreach (var c in node.Children) CollectSources(c, sources, excluded);
        if (node.IsChecked == true && sources.Count == before) sources.Add(node.Path);
    }

    /// <summary>Inside a source: each unticked folder is left out whole;
    /// a partly ticked one is looked into; a ticked one is backed up whole.</summary>
    private static void CollectExcluded(FileSystemNode node, List<string> excluded)
    {
        if (node.IsChecked == true) return;
        foreach (var c in node.Children)
        {
            if (c.IsPlaceholder || c.Path is null) continue;
            if (c.IsChecked == false) excluded.Add(c.Path);
            else if (c.IsChecked == null) CollectExcluded(c, excluded);
        }
    }
}

/// <summary>What the folder list returns: the sources, and the folders left
/// out inside them (U302).</summary>
public sealed record SourcePick(List<string> Sources, List<string> Exclusions);
