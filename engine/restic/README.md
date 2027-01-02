# Backspace's restic build

Backspace runs restic built from the official release named in
`src/Backspace/engine-versions.json` (`restic`), with the patches in `patches/`
applied. Its version reads `<version>-backspace.<n>` (`resticBackspace`), for
example `restic 0.19.1-backspace.1`. Windows has used it since U137; Linux and
macOS since 1.3.0 (U338), for patch 0005. Windows on ARM64 runs the Windows
x64 build under Windows' own emulation, like Backspace.exe itself, so every
system has the patches (U387, 13 December 2026; a native ARM64 build would
only be faster).

## Why

`0001-filter-skip-patterns-a-path-cannot-match.patch` makes exclusion matching
20-40 times faster with the same result: before running restic's match, it
checks that the path contains the plain text a rule needs (a folder name such
as `node_modules`, or `.tmp` for `*.tmp`). Restic matches every rule against
every path, twice per backup, on every run; with local_c's 273 rules this was
about 300 s of CPU for 743,862 paths, and 7 s with the patch, with no path
excluded differently (U137, 4 November 2026). It is proposed upstream as
https://github.com/restic/restic/pull/22165.

`0002-filter-let-a-later-double-wildcard-match-nothing.patch` fixes a rule
with two or more `**`: restic tried the first one on too few folders, so
`C:/**/*/**/node_modules/*` left `C:/a/node_modules/x` in
(https://github.com/restic/restic/issues/22131). It backports the upstream
fix https://github.com/restic/restic/pull/22134 (U151, 7 November 2026).
Backspace's Simulate, Count and estimates follow the fixed matching on every
system (Linux and macOS ran the official build before 1.3.0).

`0003-fs-treat-offline-and-recall-on-open-files-as-online-only.patch` makes
`--exclude-cloud-files` skip Dropbox's online-only files quietly (U168,
9 November 2026). Official restic skips only files marked
FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS. Most processes see Cloud Files
placeholders without it: a Dropbox online-only file reads 0x1620 (ARCHIVE |
SPARSE_FILE | REPARSE_POINT | OFFLINE), and restic reported
`unsupported file type "irregular"` for each one and ended the run as a partial
backup (58,335 such files in the owner's Dropbox). With the patch, a file (not
a folder) that is a reparse point marked FILE_ATTRIBUTE_OFFLINE, or is marked
FILE_ATTRIBUTE_RECALL_ON_OPEN, is online-only too. OFFLINE alone is not enough
(restic 0.19.1-backspace.6, U279, 29 November 2026): a program had set it on a
28-byte local file in the owner's AppData, which backspace.5 left out of every
backup; a cloud placeholder is always a reparse point. Only the attributes
Lstat already read are used (it opens a reparse point with
FILE_FLAG_OPEN_REPARSE_POINT and no data access), and the check runs before
restic looks at the file's type. The Cloud Files reparse tag alone is not used:
a downloaded placeholder keeps it, and its data is local. Its tests cover the
attribute values (the owner's file's 0x1A3027 among them) and a local file
marked offline, which is kept.
Upstream: the irregular-file reports are
https://github.com/restic/restic/issues/4704 (closed, Dropbox files among
them); `--exclude-cloud-files` came from
https://github.com/restic/restic/pull/4990 (for
https://github.com/restic/restic/issues/4155) and checks RECALL_ON_DATA_ACCESS
only. No upstream issue or pull request about OFFLINE placeholders was found
on 9 November 2026. Proposed upstream on 29 November 2026 as
https://github.com/restic/restic/pull/22231 (the backspace.6 rule, rebased on
master, with a line of the manual and a changelog entry).

`0004-fs-restore-without-saved-security-descriptors-when-asked.patch` lets a
restore leave out the saved Windows security descriptors when
`RESTIC_RESTORE_SKIP_SECURITY_DESCRIPTORS=1`: restored files then take the
permissions of the folder they are restored into, like new files (U219,
12 November 2026). Backspace sets it only for test restores, whose copies
are read and then deleted. restic restores each file's saved descriptor
(only its DACL without administrator rights), and a test restore of a whole
drive brought back copies of folders such as `ProgramData\Microsoft\Windows\WindowsApps`
and `Crypto\RSA\MachineKeys` granting only SYSTEM, administrators or
TrustedInstaller: the owner's account, Dropbox and Backspace's cleanup could
neither read nor delete them. Since backspace.21 (U432, 19 December 2026),
`RESTIC_RESTORE_SKIP_SECURITY_DESCRIPTORS=folders` leaves out only folders'
descriptors. Backspace sets it when a restore keeps the saved permissions: it
restores into a temporary folder and moves the files into place, making the
folders there itself, so a folder's saved descriptor never reached the
restored files. The copy of `C:\Users` above them kept `C:\Users`'
descriptor, which lets its users read it but not change it: restic could not
set its date, the restore failed, and the empty copy could be removed only by
an administrator. Its tests restore a file and a folder with each test
descriptor and check they get the descriptor of a new item in the same folder;
with `folders`, a folder gets the new one and a file keeps its saved one
(checked as an administrator, as restic's own test of saved descriptors).
Upstream restic has no option to skip them; not proposed upstream yet.

`0005-backup-read-mapped-folders-from-a-filesystem-snapshot.patch` adds
`--snapshot-map SOURCE=TARGET` to `restic backup`: the files below SOURCE are
read from TARGET, a filesystem snapshot mounted elsewhere, and the snapshot
records the paths below SOURCE (U338, 7 December 2026). It is what
`--use-fs-snapshot` does with Windows shadow copies (`fs.LocalVss`), for any
snapshot: Backspace's root helper takes btrfs and LVM snapshots on Linux and
APFS snapshots on macOS, mounts them read-only and passes one map per mounted
snapshot. The most specific map applies, and mapping a folder to itself reads
it as it is (a disk without snapshots mounted inside the source). A `=` or `\`
in a path is written `\=` or `\\`. The wrapper changes only which path is
opened; the archiver names every file from the source path, so the history and
the parent snapshot continue as before. Its tests: the parsing and the
longest-prefix choice, reading from the mapped folder, and a backup whose
snapshot lists only the source's paths and holds the mapped folder's content.
Not proposed upstream yet.

`0006-restore-report-downloaded-bytes.patch` adds `bytes_downloaded` and
`total_download_bytes` to the status and summary messages of
`restic restore --json` (U357, 10 December 2026). restic reads up to 32 MB of
a pack file before writing any of the files it holds, and reports
`bytes_restored` only once they are written: on a slow or limited connection,
a restore sat at 0% for most of its time. `bytes_downloaded` counts the bytes
as they arrive from the backend (a context counter wrapped around the reader
in `streamPackPart`); `total_download_bytes` is what the restore reads in all,
worked out before the downloads start with the same splitting into requests
that the download uses (`PackDownloadSize`: the blobs needed and the gaps of at
most 1 MB read with them). A request the backend retries reads its part again,
so `bytes_downloaded` can end above the total; Backspace caps the bar. Its
tests: the counter matches the announced size for one and several requests,
including a split around a large gap, a retried load counts more, the JSON
fields, and every restore in the restorer tests downloads exactly what it
announced. Not proposed upstream yet: worth proposing as a feature request
with the patch.

`0007-fs-keep-names-windows-path-normalization-changes.patch` keeps every
name as written on Windows (U369, 11 December 2026). restic opened each path
through `fixpath`, which made it absolute with `filepath.Abs`, that is
Windows' `GetFullPathNameW`. That function also renames names NTFS stores and
a folder listing returns: a file named `nul` became the device `\\.\nul` (on
Windows 10 also `CON`, `AUX`, `COM1` and the like, even with an extension),
a trailing dot was dropped from every element of the path and a trailing
space from the last, and an element made only of dots (`...`) was read as
its parent folder. It does so for extended paths (`\\?\`) and shadow copies
too. A file `nul` was saved as an empty character device without a warning,
`notes.` was read as `notes` (another file, or an error), and a restore wrote
them under the changed names (U368: a 100% restore check of the owner's
Documents stopped on a `nul` file). restic issues #2745, #2831 and #1866
report it; none is fixed. Proposed upstream as restic PR #22262 (11 December 2026). The patch replaces `filepath.Abs` there with
`absPath`, which resolves only path syntax, lexically: an absolute path is
cleaned (separators, `.` and `..`), a relative one joined to the working
directory, a drive-relative one (`C:dir`) to that drive's. `Local.Abs`
(backup targets) uses it, and the snapshot records an absolute target as
given. It also routes the per-file `Lstat`/`Stat` the archiver uses through
`fixpath` (they called `os.Lstat` on the plain path, which Windows rewrites
the same way), reporting errors under the given name. Linux and macOS are
unchanged. Its tests: `absPath` for each kind of name and path form, and
files named `nul`, `nul.txt`, `CON`, `aux.txt`, `COM1`, `LPT1.log`, `CONIN$`,
`notes`, `notes.`, `notes..`, `draft `, `draft. .`, `...` and `..x`, in a
folder and in a folder named `folder.`, written, listed, read and turned into
nodes as the archiver does, each a regular file with its own contents.
Backspace's E78 backs such files up and restores them with the built restic.

`0008-main-exit-codes-and-the-system-error-code.patch` makes restic say
three things with numbers instead of words (U387, 13 and 14 December 2026;
the owner asked for one patch for what is about the same thing). A command
whose lock on the repository could not be refreshed in time (about 22
minutes without reaching the storage, or a computer that slept that long) is
cancelled to keep the repository safe; it ended with code 130, as if Windows
or the user had interrupted it, or 1, and only its stderr said why. It now
ends with code 13. `init` over a place that already holds a repository or
part of one (its config, a key or a snapshot: a setup cut short) ended with
code 1 and the words "repository already contains keys"; it now ends with
code 14, still creating nothing. The JSON `exit_error` message also carries
`errno`, the system's error code (Windows error code, errno elsewhere), when
the error comes from a system call: its message is the system's text, which
Windows gives in the installed language when English is not installed, so
Backspace reads the number. A repository that cannot be opened (exit code 10)
keeps the system's error too, so a share that cannot be reached (Windows
error 53) is told apart from a folder without a repository. And that JSON
`exit_error` is printed for every command when the environment variable
`RESTIC_EXIT_ERROR_JSON` is set (upstream prints it only with `--json`).
Backspace sets it for every restic it runs, so a check, cleanup or unlock,
whose own output stays text, still gives its exit code and the system's error
code. Its tests: a failed lock refresh is reported as lost; init over a
config, keys or a snapshot is `ErrAlreadyInitialized`, also through the
wrapping `init` adds; the system's code is found through wrapped errors
(none for an error that is not a system call's); the exit error is JSON with
`--json` or the variable, text otherwise. Not proposed upstream yet: worth
proposing as a feature request (codes 13 and 14 need restic's agreement on
the numbers).

`0009-lock-windows-a-lock-whose-process-has-ended-is-stale.patch` fixes how
restic on Windows tells whether the process holding a lock still runs (U392,
13 December 2026). Windows keeps a process that has ended for as long as any
program holds a handle to it (an antivirus scan, the program that started
it), and restic only checked that the process could be opened: a restic that
Backspace had to end (a cancelled restore that did not stop within three
seconds) kept its lock through `restic unlock`, and the cleanup after it was
refused as locked. restic now asks for the process's exit code: one that has
ended holds no lock. Since 0.19.1-backspace.22 (U463, 28 December 2026), a
process this account may not open counts as running: restic took "access
denied" for "no such process", so the window could remove the lock of a backup
the background service was making as the system. Its tests: a process that has
ended, with a handle to it still open, leaves a stale lock, and the kernel's
own process does not (each fails without the change). Proposed
upstream as restic PR #22271 (13 December 2026).

`0010-backup-record-in-the-snapshot-which-items-could-not-be-read.patch`
makes a snapshot say it is incomplete, and what it lacks (U403, 14 December
2026). A backup that could not read some files or folders (locked, access
denied, a source that can't be accessed) still saves a snapshot and exits with
code 3, and before this nothing in the snapshot said so: restoring it later,
on this computer or another, nobody could tell it lacked files, or which.
restic now counts the errors the backup continued past, and the sources it
skipped, and stores the count in the snapshot's summary as `errors` (left out
when zero). Which they are goes in a file at the top of the snapshot,
`.backspace-not-read.txt`: each once, as the backup read them (the path on
disk, or the path in the snapshot for an error about the repository), every
one of them, one per line after a `#` header saying it is not one of the
backed up files (an item with a line break, or starting with `"` or `#`, as a
JSON string). Only a snapshot whose backup missed something has it; on Windows
a restore marks it hidden; a backed up item of that name at the top is kept
instead. Backspace shows the count beside each revision in Restore, reads the
file (`restic dump`) when a revision is picked, and can look for those items
in earlier revisions; its listings, change lists and whole-disk restores leave
the file out. From 0.19.1-backspace.15 to .19 the list was the summary's
`error_items` (U421, owner, 19 December 2026: a backup that could not read
3,972 items made every listing of the destination, and the first line
`restic ls --json` prints, megabytes long); since .20 the summary holds only
the count, and `error_items` is still read so rewriting or copying an older
snapshot keeps it. The file is particular to its snapshot, so its top tree is
never made again by a later backup: if that tree's pack is lost, `restic
backup` no longer heals that snapshot, which can only be forgotten (restic's
`TestBackupTreeLoadError` now says so). Its tests: a file whose contents can't
be read and two skipped sources give 3 and the file names exactly those (the
sources first), with no `error_items` in the summary; everything read gives 0
and no file; an item is named once and 20,000 are all named, over several
blobs; the file comes in name order among the top items, and a backed up file
of its name is kept; through the command, a missing source among two gives 1,
and restoring the file names it. Not proposed upstream.

`0011-filter-look-up-include-patterns-that-name-one-path.patch` makes a
restore of many chosen files and folders quick (U405, 16 December 2026).
Backspace names what you chose in an include file, one absolute path per line
without wildcards, and restic matched every item it walked against every line:
choosing a hundred thousand files out of a revision would take hours, so
Backspace asked for their folders instead and restored more than chosen into
its staging folder. restic now keeps such patterns in a set and looks up the
item and each folder above it, so the cost depends on how deep a path is, not
on how many were chosen; other patterns are matched as before, and with a
negated pattern nothing changes (their order matters). Its tests compare the
answers with restic's own matching for paths among other patterns, check that
wildcards, `**`, relative and negated patterns are left to it, and look up
200,000 paths against 100,000 patterns. Since 0.19.1-backspace.18 a name
containing `*`, `?` or `[` is a path too: Backspace writes each such
character as a class of one character (`[*]`, `[?]`, `[[]`), which matches
only that character, so the pattern still names one path and is looked up
(before, it was matched against every item like a wildcard pattern). Its
test compares such names with restic's own matching. Proposed upstream as
restic PR #22287 (18 December 2026).

`0012-walker-load-the-trees-of-a-folders-folders-in-parallel.patch` makes
listing a snapshot about twice as fast (U405, 17 December 2026). `ls`,
`find`, `dump` and `stats` walk a snapshot in one goroutine, and loading and
decoding its trees one at a time took most of that time (a CPU profile of
`ls --json`: about 40 % decoding trees, 13 % loading them); with a cold cache
each tree is also a download in turn, which is how opening a revision of the
owner's 868,000-item local_c took 50 s, and 5 minutes once. When the walk enters a tree,
the trees of its folders are now loaded and decoded ahead of it, a few at a
time (twice the processors, at least 4), and since 0.19.1-backspace.19 at most
twice that many ahead of it in each folder, so a folder holding a hundred
thousand folders does not load all their trees into memory at once. The walk visits the same nodes in
the same order and reports the same errors; it already loaded each of these
trees before asking whether to enter it, so nothing more is read. Measured on
a local repository of 200,000 files: `ls --json` 3.9 s instead of 7.4 s, the
same output byte for byte. Its tests are restic's walker, dump, ls and find
tests, and one checking that a folder of many folders loads only that many
ahead and hands each over in order. Proposed upstream together with 0013 as
restic PR #22288 (18 December 2026), rewritten for restic master, which streams
a tree's nodes as it decodes them: one loader in `internal/data` serves the walk
and the restore. On master, `ls` of 100,000 files in 2,000 folders took 2.0 to
2.6 s instead of 4.9 to 5.3 s.

`0013-restorer-load-the-trees-of-the-folders-it-enters-in-parallel.patch`
does the same for restore (U405, 17 December 2026). The restorer walks a
snapshot in one goroutine and loaded each folder's tree just before entering
it, one at a time; with a cold cache each was a download in turn, before the
first file and between folders. It now loads the trees of the folders it will
enter ahead of it, with the same limits as 0012. The same checks that decide
whether it enters a folder decide whether its tree is loaded, so a folder the
selection leaves out is still not read; it visits the nodes in the same order
and reports the same errors. Measured on a local repository of 100,000 files
in 2,000 folders: `restore --dry-run` 5 to 6 s instead of 9 to 10 s; a real
restore of all of it, where creating the files takes most of the time, 239 s
instead of 303 s, the files identical; one file, whose path holds only three
trees, about 1 s either way. From a cloud destination, where each tree not yet
cached is a download, the difference grows with the number of folders. Its
tests count the trees read when restoring one chosen file (only the trees on
its path), restore everything with the trees loaded ahead, stop a restore
while trees are loading, and check the limit; restic's restorer tests pass as
before. Proposed upstream with 0012 as restic PR #22288; on master,
`restore --dry-run` of the same snapshot took 8.6 to 10.0 s instead of 13.2 to
15.1 s.

## When to remove it

When a restic release contains all thirteen changes (or, for 0004, an option to
restore without the saved security descriptors; for 0005, a way to back up a
snapshot under the original paths; for 0006, restore progress that reports
downloaded bytes; for 0007, names Windows rewrites kept as written; for 0008,
distinct exit codes for a lost lock and an init over a repository, the
system's error code and the exit error as JSON without `--json`; for 0009,
the lock of an ended Windows process treated as stale; for 0010, snapshots
that record the errors of their backup; for 0011, include patterns naming
many paths matched without comparing each with every item; for 0012 and
0013, a walk and a restore that load trees in parallel): set `restic` to that release, delete
`resticBackspace` and the patches, and every system uses the official release
again. Until then, a restic upgrade means rebasing the patches onto the new
tag, running the filter, fs and archiver tests, building a new
`-backspace.<n>` and checking it as any engine upgrade (docs/GOTCHAS.md,
"Engine upgrades require a compatibility check"). A new build also needs
`src/Backspace/Assets/restic.exe` (`restic` on Linux and macOS) deleted
locally, so the next build fetches it.

## What restic leaves out, approved by the owner

Backspace follows restic's own code for what a backup leaves out: the marked
caches of `--exclude-caches` (`MarkedCaches`), restic's own cache and the
exclude file. Should a restic release become too broad, files would silently go
missing from backups, so the owner approves each change to that code (U468,
1 January 2027). `check-exclusions.ps1` compares it, in the official source
before our patches, with the fingerprints in `exclusions-approved.json`.

At each restic upgrade, after changing `src/Backspace/engine-versions.json`:

1. Run `engine/restic/check-exclusions.ps1`. Unchanged code: run it again with
   `-Record`, which records the release as checked.
2. Changed code: it prints the difference and refuses. Show the owner the
   difference and what it would leave out or bring back. Only after they approve
   it, run it with `-ApprovedBy "<their words, date>"`; an agent never approves it.
   Then bring `MarkedCaches` and `FilterTranslator` in line and run E57 and E93.

`build.ps1` runs the same check and builds nothing when it refuses, and
`MarkedCachesTests` fails while the bundled release isn't the one checked (also
once Backspace uses the official builds).

## How it is built and fetched

`build.ps1` clones the official tag from github.com/restic/restic, applies the
patches, sets the version, runs restic's filter, fs and archiver tests (on
Windows they need an elevated runner: symbolic links, shadow copies) and the
snapshot-map backup test, and builds with `go build -trimpath -ldflags '-s -w'`
(CGO off) for Windows (amd64), Linux and macOS (amd64 and arm64). The workflow
`.github/workflows/build-restic.yml` first runs the same tests on Linux and
macOS (`build.ps1 -TestOnly`), then publishes `restic_<version>_<os>_<arch>.zip`
for each (plus their SHA-256 and the patches) as the GitHub release
`engine-restic-<resticBackspace>` of this repository.

- Builds: `src/Backspace/fetch-engines.ps1` (Windows) and
  `src/Backspace/fetch-engines.sh` (Linux, macOS) download that asset and
  compare it with `src/Backspace/fetch-manifest.json`: put the new release's
  SHA-256 there, for all five archives.
- Installed copies: `EngineInstallation` downloads it into
  `%LOCALAPPDATA%\Backspace\bin` (on Linux and macOS, the
  local application data folder .NET names there) when missing, checked against the SHA-256 built into
  Backspace, as for the other engines.

They are published as prereleases, so the update check (which reads the
latest release) never sees them. The `engine-restic-*` releases must stay published: Backspace versions that
use a build fetch it from there. Never delete them when cleaning up releases.
