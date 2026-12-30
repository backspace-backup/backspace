# Platform parity

Backspace is built for Windows, macOS and Linux. The owner, 6 December 2026
(U330): "It is a systemic failure that you did not ensure feature parity
across platforms, please fix this so it never happens again." Sleep detection
had been written for Windows only, while the settings it served showed on
every system; "Run only while on AC power" and "Run only while on an unmetered
connection" were shown on macOS and Linux and did nothing there.

## The rule

A feature, or a fix, works on all three systems, or the app says plainly where
it doesn't. Never a setting that is shown and silently does nothing.

- **Write it for all three.** Each system's way of doing it, or one way that
  works on all of them. Code that only runs on one system (`#if WINDOWS`,
  `OperatingSystem.IsWindows()` and the like) needs its macOS and Linux side
  in the same change.
- **When a system can't do it**, the control is greyed or hidden there with
  the reason, and the gap is a record on the Review desk, listed below.
- **Test it on all three.** The "Cross-platform tests" workflow runs the suite
  on GitHub's Windows, macOS and Linux machines after every push and fails
  when a test fails. A test that only applies to one system says why it skips
  the others.
- **The register below is checked.** `PlatformParityTests` lists every source
  file that branches on the system and fails when one is missing from this
  table or its number of branches changed. Adding a branch means stating here
  what macOS and Linux do.

## Gaps

What macOS and Linux don't have yet. Each is a Review desk record.

None at the moment. The last one, snapshots of open files (U338), was closed
in 1.3.0: APFS snapshots on macOS, btrfs, ZFS and LVM snapshots on Linux, and
since 1.5.0 ext4 and xfs without LVM through Veeam's blksnap module, which
Settings installs on request. A disk without snapshots (exFAT, or ext4 before
blksnap is installed) is read as it is, and the run says so, as on Windows for
a disk without shadow copies.

## Register

Every source file that branches on the system, its number of branches
(`#if WINDOWS`, `OperatingSystem.IsWindows/IsMacOS/IsLinux()`,
`PlatformInfo.IsWindows/IsMacOS/IsLinux`), and what macOS and Linux do. Files
under `Services/Platform/Windows/` are the Windows side of these and are not
listed. The macOS and Linux background service is the same program reading
the same settings folder (`UnixBackgroundService`): it shares the settings,
history and locks the Windows service keeps in its own folder, and the window
reaches it through a socket (`UnixServiceActivity`) for what the Windows
pipes carry: live progress and log, Stop, Run now, the command line and alerts.

| File | Branches | macOS and Linux |
|---|---|---|
| `App.axaml.cs` | 12 | The background service's alerts shown by the window (`UnixServiceNotifications`) and the settings its runs save read again as each ends (U332); no WinFsp: the Mac asks before installing FUSE-T, Linux before installing fuse3 (U333) |
| `Program.cs` | 14 | macOS: moved out of App Translocation; Windows only: the console a mistyped command answers in, and Explorer's way of naming a drive's top folder (U463), as a program there has a console anyway; update recovery is Windows only; the command line's runs go through the background service on all three (U332), which hosts the snapshot helper beside it (U338) |
| `Services/AgentCommands.cs` | 1 | `Backspace --restore --path` written in full outside the source is refused on Windows, where a drive's path cannot be one inside the source; on macOS and Linux a leading / still means inside the source, as before (U432) |
| `Services/AppLogger.cs` | 1 | The terminal is inherited; Windows allocates a console |
| `Services/AppPaths.cs` | 1 | The settings folder, and this computer's working folder when new, are made private to the account (Unix file mode) |
| `Services/AvastTip.cs` | 2 | Avast's CyberCapture holds up unknown programs on Windows only: no tip on macOS and Linux (U347) |
| `Services/BackupKeepAwake.cs` | 4 | The computer kept from sleeping by itself during a backup on mains power (U387): `caffeinate -i` on macOS, systemd-logind's idle inhibitor (`systemd-inhibit --what=idle`) on Linux, each ending with Backspace; a Linux without systemd-inhibit holds nothing and the log says so |
| `Services/BackupLiveProgress.cs` | 1 | Paths are already Unix paths |
| `Services/BackupOrchestrator.CellLoop.cs` | 2 | A network share that isn't mounted counts as offline (U438); snapshots off need the same confirmation, worded for APFS, btrfs, ZFS and LVM; without administrator access a run reads files as they are and says so, never prompting (U338) |
| `Services/BackgroundServiceRecord.cs` | 3 | The note that this computer had the background service, so that a system upgrade which removes it is said (U434): the same on all three; Windows also has a task that puts the service back (`SystemServiceKeeper`), because only its upgrades drop a service for being in a person's folder, while macOS keeps `/Library/LaunchDaemons` and Linux `/etc/systemd/system`; what counts as an upgrade is Windows' build, macOS' first version number, and the Linux distribution's version |
| `Services/BackgroundServiceActivity.cs` | 6 | The service's activity through its socket (`UnixServiceActivity`), as through the Windows pipe (U332); a revision's files listed by the service the same way on all three (U405) |
| `Services/BackupScheduler.cs` | 6 | AC power and metered from `UnixConditions`; the schedule looks every minute instead of waiting for Windows' notifications |
| `Services/BackupVerifier.cs` | 4 | Paths compared with case; a file another program keeps from being read is recognised by its Unix error code (EAGAIN/EWOULDBLOCK) instead of the Windows sharing and lock violations (U363); an entry the backup holds as a device is a real device or pipe there, not a failure (on Windows it is a file named like a device whose contents restic did not save, U368) |
| `Services/CloudFileBehavior.cs` | 1 | No online-only detection (gap U334) |
| `Services/ComputerClaim.cs` | 4 | Linux: machine-id; macOS: IOPlatformUUID and the computer name |
| `Services/ConfigStore.cs` | 1 | Paths compared with case |
| `Services/CrossProcessGate.cs` | 3 | A named mutex instead of a semaphore |
| `Services/DesktopBackupRun.cs` | 3 | Run now goes through the background service on all three (U332): its socket on macOS and Linux; run here when it isn't running |
| `Services/DesktopSchedule.cs` | 9 | The app's own schedule; sign-in start set up per system; the window leaves the schedules to the background service when it runs this copy (U332) |
| `Services/DownloadsRelocation.cs` | 16 | Each system's Downloads and Documents folders, alerts and program bundle; the program's own name (Backspace.exe, Backspace.app, Backspace) when moving (U346) |
| `Services/DriveRepositoryGuard.cs` | 6 | The same protection (U438): the drive found by its name, the answers kept at the top of the mounted drive or share; a share that isn't mounted counts as offline |
| `Services/DropboxAuthProbe.cs` | 1 | The probe's file private to the account |
| `Services/EngineInstallation.cs` | 4 | No `.exe`; each system's restic and rclone downloads, made executable |
| `Services/FileAccessRetry.cs` | 2 | Which errors mean that another program holds a file: Windows' sharing errors, or a lock held on macOS (35) and Linux (11). Every system waits for those only (U438) |
| `Services/FileReplacementErrors.cs` | 1 | Locks are advisory: nothing to wait for |
| `Services/FilterTranslator.cs` | 3 | Rules match with case, rooted at `/`; two `**` match as Backspace's restic does, on every system (U338) |
| `Services/Fuse/FuseLibrary.cs` | 3 | Linux: libfuse 3 (`struct stat` for x64 and ARM64); macOS: FUSE-T's libfuse 3; Windows mounts through WinFsp instead (U333) |
| `Services/Fuse/FuseMount.cs` | 1 | A folder still in use: Linux ends its FUSE connection, macOS force-unmounts it. FUSE-T serves one folder per program at a time (it keeps a mount's server in shared variables), so a second backup mounted at once on a Mac goes through WebDAV (U333) |
| `Services/KillOnExitJobObject.cs` | 2 | No job object; `OwnedProcessRegistry` ends what an earlier run left |
| `Services/OwnFolder.cs` | 1 | Windows refuses to delete a folder marked read-only, as sync programs mark them (U434), and .NET there one holding a junction on some Windows versions; macOS and Linux have neither |
| `Services/LeftBehind.cs` | 2 | Where restic keeps its cache (`~/Library/Caches/restic` on macOS, `$XDG_CACHE_HOME` or `~/.cache/restic` on Linux); what a crash left is removed on all three (U463) |
| `Services/LogStore.cs` | 9 | The service writes the same history folder: read again when it changes (U332); paths and the names of old logs to keep (U390), and the folders sorted by backup ID (U423), compared with case |
| `Services/MaintenanceCoordinator.cs` | 1 | The service shares this settings folder, so this lock (U332) |
| `Services/MemoryRelief.cs` | 2 | Unused memory given back once nothing runs (U435): the .NET heap returns its free memory on all three; Windows also gives back the pages the process kept, Linux the C library's free memory (glibc `malloc_trim`); macOS has nothing more to give back. The log says on each what is in RAM and what is allocated |
| `Services/MeteredNetworkWatchdog.cs` | 4 | Linux: NetworkManager; macOS: the Network framework (expensive or Low Data Mode, `MacNetworkPath`); looked at every minute |
| `Services/NotificationService.cs` | 7 | System alert sounds: afplay on macOS, the freedesktop theme on Linux (`UnixSounds`); the window shows as on Windows, over the program in use and without the keyboard: it floats on macOS and Linux, Windows brings it forward (U463) |
| `Services/OwnedProcessRegistry.cs` | 2 | The program path from the process itself |
| `Services/PickerExclusions.cs` | 1 | Rules name a folder from `/` (U331) |
| `Services/Platform/PlatformInfo.cs` | 3 | Where the system is named |
| `Services/Platform/Unix/FileKeySecretsEncryption.cs` | 4 | The macOS and Linux key storage itself |
| `Services/Platform/Unix/UnixConditions.cs` | 6 | AC power and metered connection on macOS and Linux (U331, U335) |
| `Services/Platform/Unix/MacDataless.cs` | 1 | macOS only: the SF_DATALESS flag of File Provider files (U334) |
| `Services/Platform/Unix/MacNetworkPath.cs` | 1 | macOS only: the Network framework's expensive and constrained flags (U335) |
| `Services/Platform/Unix/Blksnap.cs` | 2 | Linux only: Veeam's blksnap module snapshots ext4 and xfs without LVM (U338). macOS snapshots every APFS volume itself; Windows has shadow copies |
| `Services/Platform/Unix/BlksnapInstaller.cs` | 1 | Linux only: installs blksnap through DKMS on request (U338); nothing to install on macOS or Windows |
| `Services/Platform/Unix/UnixDrives.cs` | 4 | Where macOS and Linux mount external drives (U341), and which mount holds a folder (U438) |
| `Services/Platform/Unix/UnixPcRemoval.cs` | 1 | Wording for macOS or Linux; the same steps on both (U339) |
| `Services/Platform/Unix/UnixBackgroundService.cs` | 4 | systemd service on Linux, launch daemon on macOS (U332), each with its root snapshot helper (U338) |
| `Services/Platform/Unix/UnixServiceActivity.cs` | 1 | The service's socket: activity, live log, Stop, Run now, the command line (U332) and a revision's files listed for the window (U405) |
| `Services/EngineErrorClassifier.cs` | 4 | What the system error code restic reports means, and the short reason shown for one that says the destination could not be reached: Windows error codes on Windows, errno elsewhere, whose numbers differ between Linux and macOS (U387). The same verdicts and reasons on each |
| `Services/PreviousSession.cs` | 4 | A session that ended abruptly, with what each system recorded: Windows' Application log, macOS's crash reports, Linux's systemd-coredump (U343); whether the computer restarted meanwhile, from each system's own start number (U433) |
| `Services/Platform/Unix/UnixServiceNotifications.cs` | 1 | The service's alerts, saved for the window to show (U332) |
| `Services/Platform/Unix/UnixFileSnapshots.cs` | 10 | The snapshot helper: btrfs, ZFS, LVM and blksnap (ext4 and xfs without LVM) on Linux, APFS on macOS (U338); a backup waits for it while it restarts after an update (U463; Windows' service makes its shadow copies itself) |
| `Services/Platform/Unix/UnixSessionReader.cs` | 9 | Linux login sessions; the macOS login window (U332); each system's own identifier for a start of the computer, which setting the clock doesn't change (U463) |
| `Services/Platform/Unix/UnixShellIntegration.cs` | 5 | Finder Quick Action on macOS; GNOME Files, Dolphin, Nemo and Caja entries on Linux (U336); all named in the language shown and renamed when it changes, as on Windows (U410) |
| `Services/Platform/Unix/UnixSnapshotMountRegistry.cs` | 14 | Served by Backspace through FUSE as WinFsp does on Windows (`FuseMount`): libfuse 3 on Linux, installed after asking when missing; FUSE-T on a Mac, offered on the first Mount. Without it (declined, or a library that won't mount): macOS's WebDAV client, or rclone on Linux (U333), with nothing other accounts can use in their arguments: a password on a Mac, rclone's address in its environment on Linux (U438). A folder ejected in Finder or Files is closed here too (U463) |
| `Services/Platform/Unix/UnixSounds.cs` | 2 | afplay on macOS; the freedesktop sound theme on Linux (U337) |
| `Services/RcloneConfigBuilder.cs` | 2 | The file private to the account |
| `Services/RecommendedFilters.cs` | 4 | The recommended rules in each system's folders; Dropbox, OneDrive and Google Drive folders found where each system keeps them (U438) |
| `Services/ResticEngine.Direct.cs` | 10 | Online-only files counted on macOS (U334); a snapshot from the root helper, passed to restic as `--snapshot-map` (U338); on Windows the background service shares one shadow copy among the backups that start together, as the root helper shares its snapshots on macOS and Linux (U382); a source that goes while it is read is told wherever restic reads the source itself (U463) |
| `Services/ResticEngine.cs` | 29 | Paths compared with case (also what a restore could not give or write, and what it put back, U458, U463; also the items a backup could not read, matched to the source without case on Windows and with it elsewhere, U403); a restore whose only errors are links it could not make names them, saying on Windows that only administrators or Developer Mode can make links, elsewhere only that they could not be made (U407); online-only files skipped on macOS (U334); snapshots go through `--snapshot-map`, not the shadow-copy flags; a "Snapshot off" line when off (U338); names of a Mac or Linux backup with a colon, a backslash or a line break, ordinary there, are said to be impossible on Windows, and what Windows makes of a colon (a hidden stream of another file) is taken out of the restore (U463); names Windows rewrites ("nul", a final dot or space) are read as written on Windows only, elsewhere they are ordinary names (U368); folders are listed and entries named in the \\?\ form on Windows only, the same names elsewhere (U369); files private to the account, the list of paths to restore included: created readable by their owner alone on macOS and Linux, in the account's own folder on Windows |
| `Services/ResticRunner.cs` | 8 | restic is stopped with signals instead of a console break and job object |
| `Services/ResticUriResolver.cs` | 2 | An external drive is found by its name under `/Volumes`, `/media`, `/run/media` or `/mnt` (`UnixDrives`, U341) |
| `Services/RestoreAccess.cs` | 4 | A folder the account can't restore to is said before anything starts: Windows is asked for the rights a restore uses, macOS and Linux whether the folder may be changed (U442; until 1.26.2 it was looked at on Windows only) |
| `Services/RestoreOutputTransaction.cs` | 7 | Paths compared with case; items are moved through open folders that are never links on every system: `HandleRename` on Windows, `UnixLinkSafe` elsewhere (U455). Onto another disk mounted inside the restore folder, macOS and Linux copy the file by name after a last check for links; Windows refuses |
| `Services/RestoreEngine.cs` | 1 | Paths compared with case |
| `Services/Platform/Unix/UnixLinkSafe.cs` | 1 | Moving restored items and deleting temporary copies without going through a link (U455): the same on macOS and Linux, whose system calls and their numbers differ. Windows has `HandleRename` and `SafeTreeDelete` |
| `Services/SecretsStore.cs` | 2 | The vault private to the account |
| `Services/ServiceLocator.cs` | 3 | Snapshot mounts through `UnixSnapshotMountRegistry` (U333); the service's activity from `UnixServiceActivity` (U332) |
| `Services/ServiceActivity.cs` | 1 | Paths compared with case |
| `Services/ServiceMeasuredSizes.cs` | 2 | The service saves sizes in these same settings, read as its run ends (U332) |
| `Services/SessionEnd.cs` | 1 | The computer shuts down or you sign out (U438): the same on all three. Windows and Linux ask programs to close only then; macOS also for Quit in the Dock, so there Avalonia's own answer is read |
| `Services/SessionTaskControl.cs` | 13 | Quit pauses the sign-in session there too, read by `UnixSessionReader`; asks about the service's runs through its socket (U332) |
| `Services/SettingsRecovery.cs` | 1 | The search's temporary cloud connection file private to the account (U355) |
| `Services/ShellIntegrationService.cs` | 16 | Finder Quick Action and Linux file-manager entries (`UnixShellIntegration`, U336); renamed in the language shown as Backspace starts, on every system (U410) |
| `Services/SignInStart.cs` | 5 | macOS: a LaunchAgent; Linux: XDG autostart |
| `Services/SingleInstanceCoordinator.cs` | 3 | The mutex names shared across sessions (`Global\`, U438); paths with case; the second copy ends without waiting until the first has read its message, which .NET can't wait for there |
| `Services/SleepWake.cs` | 11 | Each system's two clocks (U330); on Windows also Modern Standby, which stops neither clock, from the System log (U387). Linux's s2idle stops CLOCK_MONOTONIC like any suspend; macOS's dark wakes are time awake |
| `Services/SnapshotReaders.cs` | 1 | The service shares the machine lock folder (U332) |
| `Services/StateFileLock.cs` | 1 | Paths compared with case |
| `Services/StoreEdition.cs` | 1 | None needed: the Microsoft Store edition (U354) is a Windows package; Linux and macOS downloads stay as they are |
| `Services/TaskSchedulerService.cs` | 6 | The background service's schedule when it runs this copy, else the app's own (U332) |
| `Services/UpdateChecker.cs` | 1 | Installs where it can; otherwise says an update is out |
| `Services/VaultGate.cs` | 1 | The service reads the same saved keys as you: nothing to hand over (U332) |
| `Services/VaultKeyCache.cs` | 3 | The file key store, private to the account |
| `Services/VolumeDetector.cs` | 1 | No drive letters; the drive is the mounted folder named after it (U341) |
| `Services/TreeWalk.cs` | 1 | macOS: a dataless file is listed as online-only, as on Windows (U334); Linux has none |
| `Services/VssElevationPolicy.cs` | 6 | A run needs the snapshot helper where the disk has snapshots (btrfs, ZFS, LVM, APFS); its warning says files may be saved half-written (U338) |
| `Services/AccentedNames.cs` | 1 | macOS: a name with accents is found however they are written, as macOS itself does (U463); Windows and Linux take the two ways for two names |
| `Services/WebDav/DirectorySnapshotTreeProvider.cs` | 1 | Names compared with case |
| `Services/WebDav/MountCache.cs` | 1 | The folder of a mount's file copies is private to the account where it is made (Unix file mode); on Windows it is in the account's own LocalAppData |
| `Services/WebDav/MountedSnapshotRegistry.cs` | 1 | WinFsp, Windows only; macOS and Linux mount through `UnixSnapshotMountRegistry` (U333) |
| `Services/WinFsp/WinFspInstaller.cs` | 1 | WinFsp, Windows only; macOS and Linux mount through `UnixSnapshotMountRegistry` (U333) |
| `Services/WinFsp/WinFspMountCoordinator.cs` | 1 | WinFsp, Windows only; macOS and Linux mount through `UnixSnapshotMountRegistry` (U333) |
| `Services/WinFsp/WinFspNativeLoader.cs` | 1 | WinFsp, Windows only; macOS and Linux mount through `UnixSnapshotMountRegistry` (U333) |
| `Services/WinFsp/WinFspRuntimeDetector.cs` | 2 | WinFsp, Windows only; macOS and Linux mount through `UnixSnapshotMountRegistry` (U333) |
| `Services/WindowsModernStandby.cs` | 1 | Windows' Modern Standby time, from Kernel-Power events 506 and 507 (U387); macOS and Linux need nothing: their clocks stop in every sleep |
| `Services/WindowsShadowCopyLoss.cs` | 1 | Windows deleting a shadow copy; btrfs, ZFS and APFS snapshots stay until the backup ends; an LVM or blksnap one that runs out of room is told by the helper, and is the run's warning (U338, U463) |
| `Services/WindowsUpdatePackage.cs` | 9 | The macOS app bundle and the Linux program, checked and replaced |
| `Services/WindowsUpdateRuntime.cs` | 13 | Installs in place, the macOS bundle as a whole; no recovery launcher needed, so no recovery copy to slim down (U389); tidying the updates folder and restarting for another language (U388) are the same on all three |
| `ViewModels/AdministratorAccessChoice.cs` | 2 | Offered as on Windows; the password prompt instead of Windows' approval (U338) |
| `ViewModels/BackgroundBackupViewModel.cs` | 7 | The background service set up with a password prompt; says what it does there (U332). Linux: offers the blksnap module where a source is on ext4 or xfs without LVM (U338); macOS has APFS snapshots of its own |
| `ViewModels/BackupCardViewModel.cs` | 2 | Mount opens in Finder or the file manager (U333) |
| `ViewModels/BackupEditorViewModel.cs` | 11 | Online-only option on macOS, not on Linux (none there, U334); the snapshot option and its warning worded for APFS, btrfs, ZFS and LVM (U338); rule examples from `/`; the recommended groups of Windows' own files hidden there (they are empty), the caches group described as it is there |
| `ViewModels/BackupsViewModel.cs` | 3 | The administrator-access warning as on Windows (U338) |
| `ViewModels/DestinationEditorViewModel.cs` | 9 | A folder typed as `~/…` is the person's own folder, and the example of a whole path is the system's (U463). No mapped drive letters; the service runs as you, so it needs no separate share sign-in (U332); an external drive is known by its name, no letter box (U341) |
| `ViewModels/ManualRunConditions.cs` | 2 | Looks every 15 seconds instead of waiting for Windows' power and network notifications |
| `ViewModels/RestoreViewModel.cs` | 1 | Only the wording when a folder can't be written to: Program Files and Windows are named as examples on Windows alone (U442) |
| `ViewModels/SettingsViewModel.cs` | 8 | Sign-in start paths with case; Remove from this computer through `UnixPcRemoval` (U339) |
| `ViewModels/SourceTreePickerViewModel.cs` | 1 | The folder list shows mounted drives and shares, not the system's own mounts (U438) |
| `ViewModels/WindowsUpdateViewModel.cs` | 2 | Updates on all three; the macOS wording names the menu bar |
| `Views/BackupsView.axaml.cs` | 1 | The list's search opens with Cmd+F on a Mac, Ctrl+F on Windows and Linux (U445) |
| `Views/BundledFonts.cs` | 1 | Selawik and Cascadia Mono, bundled, instead of the system's fonts; Windows keeps Segoe UI Variable (U336) |
| `Views/DisplayClock.cs` | 1 | Windows rendering fix; not needed |
| `Views/FrameLoop.cs` | 2 | Windows rendering fix; not needed |
| `Views/MainWindow.axaml.cs` | 8 | An update restarts the service itself, which interrupts its runs and resumes them (U332), so once you chose to stop what runs the update no longer waits for it (U463; Windows' service is stopped first); the snapshots-off warning worded for APFS, btrfs, ZFS and LVM (U338) |
| `Views/NoWhiteFlash.cs` | 1 | Windows rendering fix; not needed |
| `Views/RetainedFrames.cs` | 1 | Windows rendering fix; not needed |
| `Views/SecretClipboard.cs` | 2 | Each system's own mark that keeps a copied password out of clipboard histories: Windows' three formats, `org.nspasteboard.ConcealedType` on macOS, KDE's hint on Linux (U438) |
