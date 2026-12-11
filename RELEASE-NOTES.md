## What's new in 1.6.7

- **Fixed: when Windows deleted a backup's shadow copy partway, Backspace didn't back up again.** It should start again at once from a new shadow copy, but it looked for the engine's "couldn't read" messages in the wrong place, so the backup ended with a warning and without the files it hadn't read yet (about half of a C: drive in one case). Windows deletes a shadow copy when the disk is too busy for it to grow in time.
- **The log says in plain words which files couldn't be read, and why.** Each is one amber line, such as **Couldn't read C:\Users\me\Searches: the shadow copy it was read from was gone (Windows deleted it during the backup)** or **…: another program has it open**, and the run's result gives how many there were, with the first and its reason, instead of "Partial backup, some files may not have been read completely". The engine's own records show with **Verbose**.

### From 1.6.6


- **Fixed: files whose names Windows would change were not backed up as they are.** A file named `nul` was saved as Windows' null device, without its contents; a file `notes.` (a name ending in a dot or a space) was read as `notes`, and a folder named `...` as the folder holding it. Backspace's backup engine now reads and restores every name exactly as it is on disk, so these files are saved with their contents and come back with their names. Windows on ARM still uses the official engine, where 1.6.5's warning naming each `nul` file remains.
- **A restore check of every file is faster, and says how long the whole check still needs.** It recovers up to 4,096 files or 1 GiB per run of the backup engine (was 1,024 files or 256 MiB), so an 80,000-file check on a cloud drive opens the destination about 20 times instead of about 80, at 10 seconds or more each time. The next batch now downloads while the one before it is compared, and several files are compared at once. Its time left was the seconds left in the part being downloaded ("about 9s left" for hours); it is now the whole check's, measured at its pace once it has run for a minute, for example **about 1h 5m left**. The check's log says how long each batch took to recover and to compare.
- **Opening Advanced no longer turns off Keep this backup's lists up to date automatically.** A backup set up in Easy mode kept the box on until you merely clicked **Advanced**; it now stays as it is. Rules of your own outside the recommended block never turn it off, since updates leave them alone; only editing a rule inside the block by hand does, because an update would undo that edit (putting the block back turns it on again). Ticking groups, choosing folders, schedules and destinations leave it alone, and switching between Easy and Advanced changes no other setting.
- **Add sources… is now Change sources…**, in Edit backup settings and in the Easy steps: it opens the folder tree with the backup's sources ticked, where you add or remove sources and tick or untick the folders inside them, as when you chose them.
- **A new setup lets a scheduled backup or check run 7 days before it is stopped** (was 3), so a first backup or a full data check over a slow connection finishes. An existing setup keeps the value it has: change it in **Settings › Longest run**.

### From 1.6.5

- **Fixed: a restore check of every file stopped with "Snapshot path escapes the verification folder"** when a folder held a file named `nul`. The check now runs to its end and names that file: on Windows the backup engine saves a file named `nul` as Windows' null device, without its contents. The backup itself now ends with a warning that names each such file, so you can rename it (for example to `nul.txt`) and the next backup saves it.
- **After Make this my computer, a folder you said is the same one here keeps its history.** The other computer's backups of the old account's Documents now count as this account's Documents' earlier backups: the keep settings thin them together, so you can still get an earlier version of a file back, and the other computer's last backup still stays 6 months. A folder you stopped backing up stays 6 months, then goes.
- **Removing a backup from a destination removes every folder it ever backed up there**, including folders taken out of it and the other computer's, instead of leaving them behind.

### From 1.6.4

- **Make this my computer keeps the other computer's backups for 6 months, and says so.** Its last backup of each folder stays whatever the keep settings say, and the backup's card shows it, for example **STUDY-PC's last backup is kept until 10 June 2027 · about 48 GB of files**, with **Keep longer** and **Stop keeping it**. Two weeks before the end, the line turns amber and a notification says what happens then: the keep settings decide again.
- **Fixed: Make this my computer could lose the other computer's backups of a folder that isn't on this computer.** When a folder was replaced by the same folder in this account (the old account's Documents by this one's) or no longer backed up, Restore files didn't list its backups, and the next cleanup removed them. They now stay for 6 months, listed in Restore files as the other computer's folder; "the original folder" for one replaced by this account's is this account's.

### From 1.6.3

- **Editing a backup and its runs never overlap.** While a backup's settings are open in **Edit backup settings**, nothing of that backup starts, whether from its schedule, the background service, the tray or the command line. A run that falls due waits, the window says so, and the run starts once you save or close it, with the settings as you saved them. Other backups keep their schedules meanwhile.
- **More stays available while a backup runs.** **Edit backup settings** then shows the settings read-only, says why and offers **Stop the run**. The window unlocks by itself once the run has ended. Only **Remove backup…** waits for the run to end.
- **Fixed: a restore check comparing with today's originals failed on a file another program had open**, such as a database. Such a file is now read as Explorer would copy it. A file that still can't be read, or that changed since the backup or is gone, is not compared and isn't a failure: the check ends with a warning that counts these files.
- **A restore check's log says at a glance whether a problem matters.** At its end, it lists each file that failed, then each one that wasn't compared. Each comes with the date and size the backup recorded, today's original's date and size, the recovered copy's size, and why. The result itself names the first three files that failed. A check of 100% of the files with no download limit is no longer called a sample.
- **Windows system files are left out by default in Easy mode too**, as in Advanced. Their rules apply only where they fit, so in a folder like Documents they leave out only Windows' thumbnail and icon caches (`thumbs.db`, `IconCache.db`) and folders named Temporary Internet Files, and they take effect by themselves if you later add a drive such as C:. A backup saved earlier keeps its choice: tick **Windows system files** in **Edit backup settings › Filters › Recommended** to add it.
- **A restore says how much it has downloaded.** While it downloads, it shows how much has arrived, of how much, how fast and about how long is left, for example **Downloading from Google Drive · 120 MB of 380 MB · 2 MB/s · about 2m left**, with a real bar instead of a moving one. Restore checks show the same. Backspace's restic now reports what it downloads (on Windows on ARM, which uses the official restic, the bar still moves without amounts until files are written).
- **Make this my computer says that the other computer's backups stay**, and that you can still get files back from them in **Restore files**.
- **Fixed: unticking the only folder inside a ticked folder unticked the whole folder.** Ticking FTP and unticking its folder CCTV now keeps FTP partly ticked and backed up, with only CCTV left out. FTP's own files and any folder added to it later are backed up too.

### From 1.6.2

- **Restores no longer sit at 0% while downloading.** The engine downloads your backup in parts of up to 16 MB before writing any file from them, so on a slow or limited connection a restore could show 0% for most of its time. Until the first files are written, the bar now moves and says **Downloading from** the destination; then it shows the percentage written. Restore checks say **Downloading the files to check**.
- **The other-computer question is simpler.** It always offers the same two choices, **Get my files back** and **Make this my computer**, and says when the other computer last backed up. When this computer has the same name as the one that backed up (likely the same computer, reinstalled), Make this my computer comes first, with one line saying why.
- **Installing .NET when it is missing is sturdier.** Setup's messages stay on top after Windows' approval prompt, Microsoft's installer starts from its own temporary folder, and each step is written to `Backspace.config\logs\runtime-setup.log` beside the program, so a setup that stops without a message can be explained.

### From 1.6.1

- **Getting your backups back never asks a password you didn't write down.** The settings copy kept with your backups is now locked the way those backups are: backups without a password give a copy that opens straight away, and backups with a password give a copy locked with that same password, the one you need to restore them anyway. The saved-passwords password is no longer needed: if you remember it, typing it brings back your other sign-ins and passwords at once; otherwise Backspace asks for each the first time it's needed. A copy is now kept for every backup, whether or not your saved passwords have a password.
- **"I don't remember it" when Backspace asks for your saved-passwords password.** On a new or reinstalled computer, the window now offers to start new saved passwords, keeping the old file, and lists what will be asked again.
- **A reinstalled computer is recognised.** When this computer has the same name as the one that backed up and every backed-up folder is here (you put your files back and copied the Backspace folder yourself), Backspace asks whether it is that computer with its system reinstalled and offers carrying on first. The question also says when the other computer last backed up.
- **After Make this my computer, Backspace offers to run backups when nobody is signed in** when that isn't set up on this computer: it belongs to each computer, not to the Backspace folder.
- **Restoring from a destination missing its sign-in or password asks for it first**, instead of failing to read the backups. An existing encrypted destination takes its own password when it's missing, never a new one.
- Settings copies made by 1.6.0 aren't read by 1.6.1; a new copy is written after the next backup.

### From 1.6.0

- **Get your backups back on a new computer, from the backups themselves.** After each backup, Backspace now keeps an encrypted copy of your settings beside your backups: your backups, destinations, options and saved passwords, sealed with your saved-passwords password. On a computer where Backspace starts with nothing set up (a new laptop after a theft, a reinstalled system, a borrowed computer), **Get my backups back** on the Backups page signs in to Google Drive, Dropbox, OneDrive or S3, or looks on a drive, lists the settings it finds there with their computer and date, and shows what comes back before anything changes. This computer then only restores until you choose **Make this my computer**; the old computer, if it backs up again, sees that and only restores from then on. The copy is kept only when your saved passwords have a password.
- **The choice between getting files back and backing up from a computer says when each fits**: a borrowed or second computer, or one that replaces the old one or the same one after reinstalling its system.

### From 1.5.1

- **Fixed: a daily backup's email could be skipped.** The same result was told at most once per 24 hours, so a backup ending a little earlier than the day before sent no email. A backup that runs daily or less often now tells you of every run. One that runs every few hours still tells the same result once per calendar day, so repeated failures don't flood you; a different result is always told at once.
- **Fixed: switching email from Mailgun to Resend and back kept Resend's test sender in FROM.** A sender Backspace filled in by itself is now cleared when the provider or Mailgun domain changes; an address you typed is kept.
- **On a Mac, files in a mounted backup read faster.** FUSE-T now reads in larger requests, while folders still list at once during a download.

### From 1.5.0

- **On a Mac and on Linux, a mounted backup is a real drive, served by Backspace itself.** As WinFsp does on Windows, Backspace now serves the backup through FUSE: libfuse on Linux, FUSE-T on a Mac (the first **Mount** offers to install it, checked before it runs). Folders list at once, files open as they download, and several reads run side by side. Where FUSE can't be used, the mount goes through WebDAV as before. On a Mac, one backup at a time is mounted through FUSE-T; another mounted meanwhile uses WebDAV.
- **On Linux, ext4 and xfs disks get snapshots too.** Where a backup's source is on ext4 or xfs without LVM (Ubuntu's default), **Settings** offers **Install snapshot support**: one password prompt installs Veeam's open-source blksnap module, as Veeam's own Linux agent uses. Files that change during a backup are then saved whole, as on Windows. With Secure Boot on, Settings shows a one-time password and the steps to approve the module at the next restart.
- **With Avast or AVG installed, Backspace shows once how to add itself to the exceptions.** Avast's CyberCapture can hold up each new release while it analyses it; the tip gives the three steps and this Backspace's path ready to copy. Windows only.

### From 1.4.0

- **Restore an older version opens that file's or folder's versions.** From the right-click menu (Explorer, Finder's Quick Actions, the Linux file managers), Backspace lists the item's older versions with when each changed and its size, picks the newest one that differs from yours, and restores it beside the current one under a new name, in its place, or into another folder. It used to open the restore page asking to pick a backup from Backups.
- **A daily backup's first run stands for that day's run.** A daily or weekly backup made and run at 16:00 for 20:00 next runs the following day, not again that evening, as custom schedules already did.
- **Fixed: Backspace could close while a mounted backup was being unmounted.** A file still downloading from the backup when the mount was closed could end Backspace with a crash on Windows.
- **Moving Backspace out of Downloads moves it straight into the folder you choose.** No Backspace folder is made inside it, and the line under the folder says so; a folder that already has Backspace or its settings is refused when you choose it.
- **The Windows service reads your settings while you save them.** It no longer waited a minute to see settings saved in Backspace.

### From 1.3.0

- **On a Mac and on Linux, files that change during a backup are saved whole.** As Windows' shadow copies do, a backup now reads its files from a read-only snapshot of the disk taken as it starts, so a file an app is writing is saved as it was, never half-written. On a Mac it is an APFS snapshot, like Time Machine's; on Linux a btrfs snapshot (Fedora's and openSUSE's default), an LVM snapshot or a ZFS snapshot. The snapshot is deleted when the backup ends, and the backup keeps your files' own paths and history. It needs administrator access: **Finish setup** in **Settings → Administrator access** asks for your password once more to add the snapshot helper. Disks without snapshots (ext4 without LVM, Ubuntu's default) are read as they are, and the backup's log says so.

- **On a Mac and on Linux, the background service's runs show live in the window.** A scheduled run in the service shows on its card with its progress and live output in **Activity & logs**, as on Windows; **Stop** stops it, **Run now** runs in it, and its alerts appear in the window with their sound.

- **On Linux, Mount installs FUSE itself.** If FUSE isn't there, the first **Mount** offers to install it with your system's package manager and password prompt, as Windows installs WinFsp.

- **Mounted backups are faster and steadier on a Mac and on Linux.** On Linux the first file read through a mount could go unanswered; it now answers in half a second, and a 512 MiB file copies out as fast as on Windows while folders keep listing at once.

- **On a Mac and on Linux, Backspace uses the same look of type as on Windows.** Text is drawn in Selawik, Microsoft's open stand-in for Windows' Segoe UI, and logs and rules in Cascadia Mono, the font Windows uses, both included with Backspace.

- **On Windows, Mount works right after installing WinFsp.** The first Mount on a computer without WinFsp installed it, then said Backspace couldn't load it until Backspace was restarted.

- **A first backup cut short no longer turns Backup health orange.** When an update, Quit or Stop ends a backup's very first run after some of its sources, its checks wait for that first backup to finish instead of warning, and Backup health says "Its first backup hasn't finished yet". The next run resumes it.

- **A backup every few days counts its first run.** A backup made and run before its first scheduled time that day (every 2 days at 20:00, run at 16:00) no longer runs again that evening: the next run is a full step later.

- **Number fields take numbers only.** Letters typed or pasted into a number field (such as "Quiet skipped-run alerts for… days") are refused, and the arrows show 10, never 10.0.

- **Settings shows the right-click entry you chose while adding your first backup.** It could read off while the entry was there.

- **Moving Backspace out of Downloads says what happens to the folder.** Under the folder, a line says whether Backspace makes a Backspace folder inside the one you chose or moves straight into it.

- **A crash leaves a trace.** If Backspace stops on an error, its log now says so with the error, and if a session ended abruptly (a crash, or ended from Task Manager), the next start writes what Windows, macOS or Linux recorded about it to the log. A failed snapshot of a frozen window can no longer end Backspace.

### From 1.2.1

- **On a Mac and on Linux, an external drive is known by its name.** The destination asked for a Windows drive letter and saved the folder under C:\ there. It now asks only for the drive's name, which picking a folder on it fills in, finds the drive wherever the system mounts it (/Volumes, /media, /run/media or /mnt), and skips backups while it isn't plugged in.

### From 1.2.0

- **On a Mac and on Linux, backups run even when you're not signed in.** **Settings → Administrator access** sets up Backspace's background service with your password, once: a launch daemon on a Mac, a systemd service on Linux, running the portable Backspace itself as your account. Scheduled backups then run before you sign in, after you log out and while Backspace is closed; on Linux it reads every file, as Windows' backup rights do. On a Mac, give Backspace Full Disk Access for Documents and Desktop. Quit pauses it until you log out or open Backspace, as on Windows.

- **On a Mac and on Linux, a backup opens as a folder.** **Mount** shows the revisions you choose read-only, as a drive does on Windows: in Finder on a Mac, through macOS's own WebDAV client (nothing to install), and in the file manager on Linux, through FUSE. **Open in Finder** or **Open folder** opens it again; quitting removes it.

- **Right-click a file to restore an older version, on every system.** Finder has **Restore an older version (Backspace)** under Quick Actions; GNOME Files (under Scripts), Dolphin, Nemo and Caja have it on Linux. **Settings → Startup and tray** turns it on or off, on Windows too.

- **On a Mac, files kept only in the cloud are skipped without downloading them.** iCloud Drive, Dropbox, OneDrive and Google Drive files that are only in the cloud were read by a backup, which downloaded each one. They are now left out as on Windows, and the run says how many and which.

- **On a Mac, "Run only on an unmetered connection" works.** A phone's hotspot, a cellular connection or a network with Low Data Mode on counts as metered.

- **Alerts play the system's sound on macOS and Linux,** as on Windows.

- **Remove Backspace from this computer, on macOS and Linux too.** Settings removes the background service, the sign-in entry, the right-click entries and Backspace's local folder, then quits; your settings and backups stay.

- **A backup's options show only what applies to this computer.** The Windows snapshot option no longer shows on macOS and Linux, nor the online-only option on Linux, where neither did anything.

### From 1.1.100

- **On macOS and Linux, "Run only while on AC power" works.** The computer was never seen on battery there, so the box did nothing. On Linux, "Run only while on an unmetered connection" works too, from NetworkManager; on macOS, which doesn't tell programs, the box is greyed and says why.

- **On macOS and Linux, folders can be unticked inside a ticked one.** Unticking a folder there said Backspace couldn't leave it out; the rule now names it from the top of the computer's folders.

- **On macOS, a folder re-added with its name spelled in another case keeps its history,** as on Windows: macOS's disks don't tell names apart by case, and its earlier backups were removed as if it had left the backup.

- **The list of a backup's largest files shows clean paths on macOS and Linux** ("profile/Videos", not "profile//Videos"). In a narrow window, the summary moves below the folder's path and **Exclude this folder** instead of covering the button.

- **A thread snapshot of a frozen window can no longer hang.** It gives up after a minute; on macOS it never finished, and the watch for a frozen window stopped with it.

### From 1.1.99

- **Updates wait out a busy sync client instead of failing.** A file OneDrive or Dropbox refuses for a moment while it syncs is retried, as a file another program has open already was. An update whose files are all in place is kept even if noting it fails, and the update's steps and failures are now in the log.

- **Sleep and hibernation are recognised on macOS and Linux too.** A backup the computer slept through waits for the network and goes on there as on Windows.

### From 1.1.98

- **Updates no longer get stuck on an older version.** A copy could neither quit nor install an update while its background service ran a newer version: it refused the service's progress report because of a field it didn't know. The app and the service now read each other's reports across versions, and a failed **Download and restart** says why instead of doing nothing.

- **An update that worked is kept.** When an update was cut short after all its files were in place, the next start put the previous version back. It now finishes the update instead. An update undone halfway stops the background service first, so the service no longer runs on a file replaced under it.

- **A laptop that sleeps or hibernates during a backup goes on with it.** If the connection broke while it slept, the backup waits for the network to come back and continues, without counting a failure. The time asleep no longer counts toward a scheduled run's time limit.

### From 1.1.97

- **The whole backup's line says the files again, and the speed.** A backup of several sources showed only "265 of ~768 GB · about 1d 14h left". It now reads "321,000 of ~458,000 files backed up · 264 of ~768 GB · 5.1 MB/s · about 1d 4h left", on the card and on hover: the files and the size of all sources, the upload's speed while data is sent, and the time left.

- **With one source left, the whole backup's time left is that source's.** It eased the source's estimate a second time, and said 1d 14h while the source said 1d 13h.

### From 1.1.96

- **Stopping work to install an update interrupts it, and nothing else starts.** "Stop it and restart now" stopped a first backup after its first source, and a data check started at once: the update waited for the check, and the backup showed "Stopped by you" with a warning. Now the backup is interrupted, with no warning, and resumes by itself after the update, going on from the sources it had finished; nothing new starts meanwhile. With "Restart when done", work that starts once the awaited work has ended is interrupted the same way instead of waited for.

- **Checks wait until the first backup has run to its end.** A first backup stopped after one of its sources no longer counts: no scheduled check or cleanup runs on it, and no check follows it.

- **A backup you stop after one of its sources is no warning.** It reads "Stopped by you", and the backup's status stays that of its last complete run.

### From 1.1.95

- **A realistic time left when a first backup resumes.** It first reads again what the interrupted attempt stored, fast and without upload, and said "about 29m left" for 504 GB to Google Drive. That part now counts at the disk's pace and the rest at the pace of new data (the line says "reading again what was already stored"); the sources still to come use the pace of new data too.

### From 1.1.94

- **The bar of a backup of several sources matches their sizes.** With C:\ (146 GB) done and D:\ (622 GB) at 19%, it said 51% instead of 34%: the background service running the backup didn't use the size the card showed for D:\, so each source counted the same, and the bar never went back below what it had shown.

### From 1.1.93

- **A backup cut short goes on where it stopped.** A source it had already finished isn't backed up again: the backup goes straight to the next one (until its next scheduled time).

- **A first backup of several sources shows the whole backup's line** ("92 of ~980 GB · about 9h 30m left") from the start. Run by the background service, it showed the running source's own line and time left instead, because another source's size wasn't known yet: it is now counted as the backup starts.

### From 1.1.92

- **"Backspace cannot write to its folder" now says what Windows refused**: a read-only Backspace.exe, a folder this account can't add files to, or a Backspace.exe it can't move. A folder where this account may change files but not remove other files ("Modify" access) no longer blocks the update.

- **A Backspace folder you moved yourself keeps backing up on schedule after one Windows approval**, asked as soon as it opens, without a question from Backspace first.

### From 1.1.91

- **Links are told apart from OneDrive and Dropbox files** when updating: links (junctions, symbolic links) are refused with their own message.

- **A shorter progress line for a backup of several sources**: "92 of ~980 GB · about 9h 30m left". The source in progress is the one not yet at 100% above it.

- **Updates are checked weekly by default** (monthly before). A copy that already has a saved choice keeps it.

- **A moved Backspace folder asks once to keep backing up from its new place**, without naming the background service.

### From 1.1.90

- **The progress of a backup of several sources is the whole backup's.** The line under the bar says what is done of all the sources and the time left for all of them ("92 of ~980 GB in all · about 9h 30m left · now C:\ (source 1 of 2)"), and the percentage weighs each source by its size. Each source's own percentage stays beside it.

- **A file with a percentage in its name no longer moves the progress bar.** A file named "100%_Opaque.myb" set a source to 100% while it was still being backed up, and the backup stayed at 50% for hours.

- **Updates install themselves on macOS and Linux too**, as on Windows.

- **A Backspace folder you moved yourself offers to point the background service at it** (one Windows approval). Until then its backups ran in the window and none ran on schedule.

### From 1.1.89

- **Updates install themselves.** When the automatic check finds a new version, Backspace downloads it and restarts into it once no backup, check, cleanup or restore runs, no backup is mounted and its window is closed; it reopens in the tray. Turn it off in Settings › App updates › Install updates automatically.

- **A brief switch to battery no longer stops a backup.** With "Run only while on AC power", a backup stops only once the computer has been on battery for a minute; a loose plug or a power blip no longer stops hours of work.

- **A backup you started is resumed after a restart.** A backup started with Run now and cut short by Windows restarting, a crash or Quit starts again by itself, also when its automatic backups are off.

- **A steadier time left on a first backup**, from the pace of the last half hour: it no longer swings between hours and days.

- **The progress of a backup of several sources says which one is in progress** ("C:\ (source 1 of 2)"), so its sizes no longer read as the whole backup's.

### From 1.1.88

- **A restore check you stop while it waits to start counts as stopped**, not as a check that did not complete.

- **App updates lists the changes again** before you update. Versions 1.1.85 to 1.1.87 were published without their list of changes; they are below.

### From 1.1.87

- **More recommended exclusions:** the Boot folder at the top of a drive (with Essentials), and WebCache and the TEMP and Logs folders at the top of a drive (with App caches and temporary files). A Temp or Logs folder anywhere else is still backed up. Your saved backups offer them in Filters › Recommended as new suggestions, already ticked: use them, then save.

### From 1.1.86

- **Make this my computer asks folder by folder** what each backup does with a folder that isn't on this computer: back up the same folder in this account instead, keep it in the backup, or stop backing it up. A backup is never left without a folder.

- **Release notes sits on the same line** as the version in Settings › App updates.

- **The colour sweeping through "Backups"** while a backup runs follows the accent colour you choose.

### From 1.1.85

- **One computer backs up from a Backspace folder.** Opened on another computer, Backspace only restores until you choose Make this my computer.

- **Move up and Move down** in each backup's More menu set the order of Backups. Backups waiting for the same destination run in that order.

- **A Custom schedule** runs every few hours, days or weeks from a start day, on a fixed calendar.

- **Opened from Downloads, Backspace offers once to move itself** to Documents\Backspace (or a folder you choose), on Windows, Linux and macOS.

- **A double-click on the tray icon** brings Backspace to the front, or puts it away when it was already in front.

- **A ticked drive with some folders unticked** is backed up as the drive minus those folders, so folders created later are backed up too.

### From 1.1.84

- **After a backup that couldn't read every file, the next one always compares with the last complete backup**, so files it missed are neither new nor read again.

- **What this backup added** compares the files such a backup missed with the backups before it: new means never backed up, changed means different from the last backed-up version.

- **A backup in which no file changed says only "No file changed".**

### From 1.1.83

- **What this backup added** no longer lists files that were already backed up but missed by the backup before, and shows what each file uploaded and the total uploaded next to the files' sizes.

- **A backup in which no file changed says so** ("No file changed") instead of "0 new · 0 changed · 293 B added".

### From 1.1.82

- **Removing a destination from a backup asks about what it stored there**: erase it (after typing OK) or keep it. Removing a whole backup or a destination still erases what was stored, after typing OK.

- **Backups with their own cleanup schedule no longer wait** for other backups to the same destination after their folder list changed, unless earlier backups of a folder actually need to be moved or removed.

### From 1.1.80

- **A folder removed from a backup loses its backups at the next run**, at every destination: nothing is left behind. A folder re-added with another spelling of the same path (`D:\photos` for `D:\Photos`) is the same folder and keeps its history.

- **A backup that could not read every file never replaces a complete one.** While the latest backups ended with warnings, cleanup also keeps the latest backup that read every file (one extra at most).

- **Cloud destinations know their account.** Connecting a destination to another Dropbox, Google or OneDrive account says what happens before you save; connecting the same account again changes nothing.

- **An interrupted storage password change is completed** by the next run, instead of leaving every backup failing with "wrong password".

- **Window freezes leave a diagnostic snapshot** again, and the computer sleeping is no longer reported as a freeze.

### From 1.1.79

- **View logs opens the right log.** Under Last backup it opens that backup's run, even when a check ran after it; before, it opened the check's log.

- **Retry and View logs appear at once** when a backup ends with warnings; before, they could stay hidden until something else changed on the card.

- **A backup whose shadow copy Windows deleted is done again.** When Windows removes the shadow copy during a backup (its storage could not keep up with a busy disk), the files not yet read were missing from that backup. Backspace now backs up again at once from a new shadow copy, and says why if it happens twice.

- **No more leftover process records** piling up in the background service's folder.

### From 1.1.78

- **The window stays responsive while a background backup starts or ends.** When Dropbox briefly held one of the run's record files, the app's status and Stop requests to the background service used to wait with it; they are now answered at once.

### From 1.1.77

- **Signing in again keeps your backup.** Signing in again to the same cloud account no longer counts as a new place: if that account's backup has gone missing, Backspace says so instead of starting an empty one. A different OneDrive account still gets its own backup.

### From 1.1.76

- **“Start a new backup here” works.** For a drive or network share that no longer has a backup's data, choosing it now starts a new backup there; before, the next backups kept failing.
- **Another OneDrive account signed in for a destination** gets its own backup instead of failing.

### From 1.1.75

- **Another drive chosen for a destination gets its own backup**, even when it has a folder of the same name or Windows gives it the same letter. Only the same drive back at another letter, with its backups missing, is reported.

### From 1.1.74

- **Choosing a new folder for a destination starts a new backup there again**, also for destinations set up before 1.1.73. Only an external drive found by its name that comes back at another letter, with its backups missing, is reported instead of starting afresh.

### From 1.1.73

- **A drive at another letter never gets a second, empty backup.** If a destination's backups are missing from the drive or folder its settings name (another drive with the same name, a folder moved or deleted), the backup now says so instead of starting a new, empty one there. Choosing a new folder in the destination's settings still starts afresh.
- **No sudden close** when your saved passwords can't be read (a notice says why), or when a restore of several folders fails unexpectedly (it ends with an error you can read).

### From 1.1.72

A review of the whole app found and fixed these:

- **A destination moved to another folder works again.** After "Start fresh here?" or a change of folder, the next backup sets up the repository in the new place; before, every backup there failed.
- **A weekly backup runs once a week.** Weekly, chosen in the editor or the first-backup wizard, ran every day (and said "Daily"). It now runs on the weekday you saved it.
- **Easy mode keeps your settings.** Saving in Easy mode no longer turns a backup you made manual-only back to automatic, no longer renames its storage, and waits while the backup runs.
- **Editing a Google Drive or OneDrive destination from Destinations** no longer breaks it.
- **Damaged files are recovered, not fatal.** A damaged settings file comes back from its previous save; a damaged run history no longer stops new runs being recorded. A copy of the damaged file is kept.
- **Erasing a backup's storage at one destination** no longer hides the history of its other destinations.
- **Safer restores:** a restore whose drive is unplugged midway stops and puts your originals back instead of hanging; a multi-folder restore stops after a failure and handles Cancel.
- **Background service:** keeps answering after a malformed request, is restarted by Windows after an error, never stops your run because one status reply was lost, and no longer hangs when a backup's output wasn't read.
- **Smaller fixes:** a check is no longer started twice after its backup; scheduled backups start as soon as you unlock your saved passwords; Force quit can be reached from the tray while quitting; the erase dialog can't be closed mid-erase; with Verbose each file is named once; the restore check's completeness scan skips cache folders (CACHEDIR.TAG) as the backup does.

### From 1.1.71

- **No red check after a wake without network.** A check that could not reach its destination (no network, a name that did not resolve) is no longer a failure: it waits and runs again right after the next backup there. Earlier such results are read the same way.
- **The quiet period counts from your last backup.** Skips within the grace period stay quiet when the last backup succeeded, also when the background service runs your backups. A check waiting for its drive is no warning while every check has passed.
- **Backup health right while a backup runs:** no more "No checks yet: nothing backed up so far" on a card opened during a run.
- **Clearer check hovers:** a queued check says queued (not running) and gives its own latest result. A backup waiting for a check names it: "waiting for local_c's data check".
- **No flash of an earlier result** when a background check ends.

### From 1.1.70

- **Delete lines up in Left out.** In Left out › By rule, Delete and the size sit in fixed columns, one below the other whatever the rule's length, and rules that match nothing have Delete too.

### From 1.1.69

- **Checks are never held back forever.** A backup that arrives after a check has asked for its destination now waits for that check, even when Simultaneous backups would let it start. Backups already running or waiting still go first, so the check always gets its turn.
- **Sharp hovers at once.** Hover text no longer fades in, which showed it blurred for a moment (longer on slower PCs).
- **Activity & logs knew your last backup.** Its backup picker said "Not backed up yet" when the background service ran your backups; it now shows the same last backup as the card.
- **See which files are backed up.** With Verbose, a running backup's log names each new or changed file as it is backed up, with its size.
- **A calmer progress line:** one every 10 seconds, and a time left that eases towards each new estimate instead of jumping between hours and days.
- **Delete a rule from Left out.** In Left out › By rule, Delete beside a rule's size removes it from the backup's rules.
- **External drives as Windows names them:** a backup card shows "\Backup\Backspace\local_dropbox (My Passport)" instead of the letter the drive had when it was picked.

### From 1.1.68

- **A local file marked offline is backed up.** Only a real placeholder (a file Windows downloads when it's opened or read, or a reparse point marked offline, as Dropbox's online-only files are) is skipped as online-only. A local file that some program merely marked offline used to be left out; it is now backed up. Backspace's restic is 0.19.1-backspace.6.
- **A first backup says "files backed up"** instead of "files checked", since every file it reads is new.
- **A shorter Backup health hover.** It no longer repeats the Retry and View logs buttons, and lists only the checks the first lines don't already name.

### From 1.1.67

- **Green means every check has passed.** Backup health turns green only once each of a backup's checks has passed at least once. Until then it says which hasn't ("Restore check not run yet"), in grey, and in orange if it still hasn't passed a day after the first backup.
- **Every check runs after the first backup.** Right after a backup's first successful run, each of its checks runs at once, cheapest first, whatever its schedule. A check you add later runs after the next backup.
- **Long backups and long checks no longer starve each other.** Backups still go first, but only once: a check lets the backups already waiting go first, then backups arriving later wait for it, and a check that gave way once isn't interrupted again. Checks due after a backup run in that backup's turn.
- **Settings › Longest run**, in days (3 unless you change it, up to 365): how long a scheduled backup or check may run. A check stopped by it runs again at its next scheduled time, not in a loop.

### From 1.1.66

- **Retry next to View logs.** Wherever a tile offers View logs (a run with warnings, a failed run, a failed check), a Retry button sits beside it: under Last backup it runs the backup again; under Backup health it runs the check that failed again, at once.
- **Smaller, calmer tile actions.** Retry is a small solid button and View logs a link, both in the tile's own colour and in line with its text, in the light and dark themes.
- **A clearer Backup health hover.** It starts with what the tile says (the check, its result, when, how long it took), then what it found, then what to do, then the latest result of each check.
- **An old failure no longer outlives later checks.** A failed check now clears once a later check that covers at least as much passes: the same check again, or a deeper one (a data check reads the structure too). A check whose background worker stopped before it could report shows as not finished, not as a failure of the backup.

### From 1.1.65

- **A backup that never ran is flagged.** A day after a backup was made, if it has never stored anything, its tile turns orange ("Not backed up yet") and the banner and tray say it needs attention, whatever its grace period: nothing can be restored yet.
- **Durations on hover only.** The Last backup line of a failed or skipped run no longer shows how long it took; the hover does, as for a finished run. The Backup health hover now says how long each check took.

### From 1.1.64

- **Which online-only files were skipped.** A backup's log now names them: up to five on the line that counts them, and every one with **Verbose** in Activity & logs.

### From 1.1.63

- **Clearer wording when a drive has no backup yet.** A backup that never ran on its external drive now says it is waiting for you to start its first backup (Run now), with the folder it checked on the drive, at the letter where the drive was found. Before, it named the letter set when the destination was made and said the drive might have been erased.
- **Checks and cleanups never create a backup storage.** Where a destination holds no backup, a check or cleanup now fails with "There is no backup at this destination" instead of trying to create one there. Only a backup creates it.
- **Imports from Duplicacy** no longer keep Duplicacy's storage names as internal keys.

### From 1.1.62

- **View logs where it helps.** Under Last backup, View logs shows for a run that finished with warnings or failed, no longer for a missed schedule (no log explains a run that didn't happen). Under Backup health, a failed check now has its own View logs, which opens that check's log.

### From 1.1.61

- **The tray menu says what the Backups tab says.** Its headline is the tab's banner, and a backup whose check failed shows it there ("local_c · Restore check failed · 4h ago", in red), first. Before, the menu looked only at each backup's last run and could say "Not backed up yet" while the tab said "2 backups need attention".
- **See your password.** Every password field has an eye that shows what you typed or pasted, to check a paste, and hides it again.
- **External drives: the drive first.** The destination asks for the drive's name (and a letter only if you want one), then the folder on it, which starts with the letter, or with \ when any letter will do. Browse refuses a folder on another drive. The suggested name shows the drive as Windows does: "External - \Backup\Backspace (My Passport)".
- **Locate moved repository** on an external drive takes the new drive's name when the backup moved to another drive.
- **No more "storage: …" line** under each destination in the backup editor: it was an internal key.

### From 1.1.60

- **Restore checks and restores of files with $ in their name.** A file whose path contains a $ (Chocolatey's and NuGet's caches have many) was not restored: restic read "$name" in the selection as a variable. A restore check then failed with "could not be recovered correctly" although the backup was fine. Restores and restore checks now get every such file.
- **The right count when a restore check fails.** A failed restore check counted each file not restored twice, once for the file and once for its batch: 4 files read "8 files".
- **A clearer log.** A scheduled check that waits because its backup's previous run is still going now says so, instead of "paused (Quit)". A window stall's thread snapshot is only reported when it was saved. The service being busy when the window opens is no longer a warning.

### From 1.1.59

- **Backups go first.** While a backup waits for its destination, no check or cleanup starts there, and a check already running gives way: it stops, waits for the backup, and runs again right after it. It isn't recorded as failed or stopped. A cleanup already running finishes.
- **Checks catch up after a backup.** A scheduled check that was stopped, skipped, failed or is overdue runs once after the backup's next successful run, a backup you start yourself included, instead of waiting for its next scheduled time.
- **No double checks.** When a check passed less than half its period before its scheduled time (a check you ran with Verify included), the scheduled one is passed over: 3½ days for a weekly check, about two weeks for a monthly one.
- **An unplugged drive stays quiet during the grace period.** A run skipped because the drive isn't plugged in (or there's no network) no longer turns the card, banner or tray orange until the backup's grace period ends. The card keeps showing the last backup, and its hover says what was skipped and until when. After the period, it turns orange as a skip, never as a failure.

### From 1.1.58

- **A missed backup turns orange within the hour.** When a backup's scheduled time passes by more than an hour without a run (the computer was off or asleep, or Backspace was quit), its tile turns orange, the banner and tray say it needs attention, and the hover names the run that did not happen. A backup waiting its turn behind another is not counted as missed.
- **Signing out ends a Quit again.** After you quit Backspace, signing out, signing in again or starting Windows brings scheduled backups back, as before 1.1.57; locking, unlocking, sleep and wake still start nothing.
- **A standard syncing icon.** While a backup runs, the tray icon's badge shows two arrows going round a circle, as cloud storage apps do, on a darker blue that stands out from the icon.

### From 1.1.57

- **No more "Cannot reach the background backup service" after a check or cleanup.** The service sent the result of a finished check or cleanup in a form the window refused, so the window stopped hearing from it. If the service really stops answering, the card now says "Service not responding" in full and the hover explains the rest.
- **Fewer "background worker stopped unexpectedly" errors.** A check or cleanup that was skipped or failed was reported as a crash. Its own result is now kept.
- **Quit stays quit.** After you quit Backspace from the tray, Windows no longer starts the background service for a moment at each wake or unlock. Opening Backspace or restarting the computer brings it back.
- **A missed schedule is no longer green.** A backup whose last success is older than two of its scheduled periods shows an orange tile, the banner says it needs attention, and the hover says a scheduled run was missed.
- **Checks and cleanups wait for a backup's first success.** A backup that never stored anything no longer runs checks or cleanups, and its Backup health stays neutral. A cleanup on a drive that isn't connected now waits for it.
- **A clearer tray menu and icon.** The menu shows the same headline as the Backups tab, then each backup with its status icon and last backup. The icon's status badge is larger, and it shows that a backup is running even when the background service runs it.
- **Smaller fixes.** Progress under the bar no longer repeats the time already shown beside "Running". The Backup health hover says "due now" on the same line.

### From 1.1.56
- **No more "100%" that never ends.** When everything has been read but the last data is still being sent (on a slow upload this can take a while), the card now says "Finishing: sending the last data" at 99.9%.

### From 1.1.55

- **App updates shows only what's new for you:** the notes of the versions after the one you have, not every earlier release.

### From 1.1.54

- **The taskbar icon is there from the start.** Backspace now gives Windows its icon before its window appears, so the taskbar button no longer shows the generic icon for a moment after an update.

### From 1.1.53

- **The taskbar icon is right after an update.** After updating, Backspace could come back with Windows' generic icon in the taskbar. It now hands Windows its icon again once the window shows.
- **Smooth motion, also on the second run.** The turning icon and the sweep across "Backups" now move on every frame, in step with your screen. Before, they could slow to a stutter on later runs. The sweep is also wider and stronger, so it's easier to notice.
- **Shorter times, like in other apps:** "5m ago", "2d ago", "about 10m left", "2m 7s", with no padding zeros.
- **The start of a backup says "Preparing the backup"** with the time so far. Each step is still in the log.
- **App updates is simpler.** One line shows your version and when it was last checked, with Check now beside it. A new version appears as one card: what changed is shown right away, and Skip and Download and restart sit beside its name.

### From 1.1.52

- **Stopping a backup or check yourself no longer greys out its card.** The tile keeps its colour; the first line shows a stop sign with "Stopped by you · 3 min ago", and the last completed backup or check is under it with its own mark.
- **A tiny upload is shown as files, not bytes:** "3 h ago · no changes" or "2 files changed" instead of "293 B uploaded". The amount stays on hover.
- **Times read the same everywhere:** "3 h ago", "2 d ago", "1 min 29 s", with a space before the unit.
- **Generate a password from the field itself:** a key button at the right end of the storage and saved-passwords password fields.
- **Smoother motion:** frames now follow your screen's refresh, and the running icon no longer stays slow when a backup was already running as the window opened.
- **Every release is now tested with the real background service installed:** a backup is started, followed and stopped through it.

### From 1.1.51

- **Fixes a drawing error in 1.1.50:** while something moved, part of the bottom of the window could appear near its top (for example the "Limited protection" box over the sidebar). The window now copies each changed area from the right place.

### From 1.1.50

- **Smooth motion without the processor cost.** The window now keeps its last frame and sends Windows only what changed, instead of redrawing the whole window for every move. The turning icon and the sweep across "Backups" move about 30 times a second, for about what 8 moves a second used to cost.
- **No more freezes when a drive doesn't answer.** A drive that was slow to answer (a network drive asleep, a phone mounted over the network and out of reach) could freeze the window for about 40 seconds shortly after start. Backspace now looks for cloud folders in the background and gives each drive two seconds.
- **Generate a strong password.** Wherever you choose a storage password or the password for your saved passwords, Generate makes one, shows it for you to save, then asks you to type it back from where you saved it. Leaving a new storage password empty goes through the same steps before anything is saved.

### From 1.1.49

- **Stopping a check yourself is no longer a warning either.** When you stop a data, structure or restore check (on its card, or Cancel in Activity), Backup health says "Data check stopped by you · 15:20" in neutral grey, with the last completed check under it, and the overall status stays healthy. A check Backspace stops itself (quitting, a metered connection) still shows as incomplete, and a failing check keeps its warning.
- **A restore check you stop is no longer recorded as failed** when it ran on its schedule.

### From 1.1.48

- **Stopping a backup yourself is no longer a warning.** The card says "Stopped by you · 13:10" in neutral grey, with the last completed backup under it. The overall status, the tray and notifications keep the last completed backup's result, so nothing looks wrong unless a backup is actually overdue.

### From 1.1.47

- **The progress bar moves from the very start.** Before restic reports anything, the first 2% of the bar fills over the time this backup usually needs to get going, and the card says what it is doing, for how long, and how long it usually takes ("Reading the backup's index · 12 s (usually about 19 s)").

### From 1.1.46

- **No more silent 0% at the start of a backup.** Until restic reports its first progress, the card says what it is doing: "Looking for the previous backup…", then "Taking a shadow copy of C: and reading the backup's index (can take a few minutes)…".

### From 1.1.45

- **The background service no longer refuses a window that has just opened.** If the window and the service ever disagree on a request again, the window still gets the activity, and the service log flags the refusal as a warning.
- **Calmer motion while something runs:** the accent sweeps through "Backups" more slowly, every 3 seconds, and the card's icon turns at even intervals. The turning icon beside "Backups" is gone, and the logo and taskbar icon stay still.

### From 1.1.44

- **If the window ever stops responding for 8 seconds,** Backspace notes it in its log with a small snapshot of what it was doing, so the cause can be found.
- The taskbar button gets Backspace's icon again once the window appears (it could come up without one).

- **Fixed: the window didn't show runs of the background service and Stop did nothing** (since 1.1.41). Its first request to the service was refused, so it never learned what the service was running. Cards show those runs' progress again, and Stop stops them.
- **In-app updates on Linux and macOS:** Settings › App updates downloads the new version for your system, checks it, replaces the program (or Backspace.app) and restarts, as on Windows. Rolls back if the new version can't start.

- **Linux and macOS downloads (beta).** Each release now also offers Backspace for Linux (x64 and ARM) and for Macs (Apple silicon and Intel). Each is one program with .NET included; on a Mac it's Backspace.app. Like on Windows, its settings live beside it, and restic and rclone are downloaded from their own projects and checked on first use. Macs: Backspace isn't notarized by Apple yet, so the first time, right-click Backspace and choose **Open**. Please tell us what works and what doesn't.
- **A backup you start with Run now belongs to the background service,** like a scheduled one: it goes on if the app closes unexpectedly, and only a stop you ask for ends it. The app no longer checks on it on a timer; the service says when something changes.
- **Restore asks two clear questions:** "Where should the files be restored?" (to the original folder where they came from, or to another folder) and "How should they be restored?".

- **Restore's last step is redone:** "Where should the files go?" (back where they came from, or another folder, its field shown only once chosen), then "How": **Replace files already there**, **Keep files in their folders** and **Keep the files' permissions**, each with one line saying what it does as set. Beside Restore: what you're about to bring back.
- **A restored file that replaces one already there keeps its own creation date** on Windows (it took the replaced file's). Modified dates were always exact.
- **Run now anyway** on a run queued for power or an unmetered connection. A run started despite a condition says so in its log. After a pause on a metered connection, only the parts left (such as the cloud destination) run again.
- **The app no longer asks the background service for news on a timer:** the service tells it when something changes. Hidden, only a run's start and end wake the app; alerts show when a run ends or when you unlock the computer.
- **The tray icon is sharp at every display scale.**
- Linux and macOS: the whole automated test suite passes there (the Windows-only parts aside). Restore checks compare every unchanged file with its original, and names with a colon restore. Nobody has used the app there yet.

- **Every check keeps a log**, named after it, that says what it does, step by step, and how it ended, last. A restore check's list of every file checked shows with **Verbose**. A lock left by an operation that no longer runs is a warning, followed by "trying again", not an error.
- **Open live log** on a running check picks it, even while Activity & logs showed another backup. The header names it ("local_d · Restore check … (2 of 2)") and the console shows its own output.
- **A restore check run by the background service shows its progress** (it stayed at "Preparing the files to restore").
- **The run and backup pickers are redone:** each run on two lines with its name, when, a coloured outcome with its duration and one line of detail. A restore check is listed once.
- restic's lines no longer show their UTC time; the line's local time is in the Timestamps column.
- **Edit › Schedule** opens with a short summary of the backup's timing, one line each for its backups, its cleanup and each check, above three tabs: **Backups**, **Cleanup** and **Checks**.
- **Run now and Verify ask when a condition isn't met**, for example on battery: run when it is (queued on the card, starting by itself) or now anyway. A backup started with Run now while plugged in stops if unplugged and runs again once plugged in.
- **Opening a backup's editor is much quicker** (filter rules are prepared once, a few seconds after start).
- Check boxes and the selected tab's underline use Backspace's accent colour, not Windows'.
- The window asks the background service for its activity every second while shown and less often when hidden; the service answers several requests at once.
- Linux and macOS: backups could not start (a lock Windows has and they don't); restores into temporary folders were refused on macOS. Both fixed.

- A check waiting its turn says just "Data check · queued" under Backup health; hovering it gives the reason.

- A check of a backup with a local drive and a cloud destination checks the drive even offline or on a metered connection; the cloud part waits for the next backup there.
- A running check shows just its name beside the turning icon, such as "Data check (1 of 2) · 7 min".

- **Checks in three families**, each answering one question: **Structure check** (is the backup complete?), **Data check**, of a sample or all data (is the stored data intact?), and **Restore check** (can your files come back?). Full data read is now a data check with **All data** ticked.
- **Two conditions:** **Run only while on AC power** and **Run only while on an unmetered connection**. Each waits, stops if it no longer holds, and runs again as soon as it does. A missed run always runs as soon as possible, and there is no internet setting any more.
- **Local destinations never wait for the network.** A backup with a local drive and a cloud destination backs up the drive on schedule even offline or on a metered connection; the cloud part runs on its own as soon as the network allows. A destination that can't be reached is tried again when the network changes. A metered connection no longer stops backups to local drives.
- Each check follows its backup's conditions, or has its own (untick **Same conditions as the backup**).
- **Stop** reaches the background service while several backups run (it could fail with "The stop request could not be confirmed").
- Restore checks started with Verify are no longer labelled "Automatic".

- **Verify** replaces Test restore on each card. It runs the backup's own checks now, ticked with their latest result, or another check once: a structure check, a data sample, a test restore or a full data read.
- **Test restores are checks.** Scheduled or started with Verify, a test restore shows on its card with its progress and **Stop**, and takes its destination in turn like other checks: two of one destination no longer run at once. **Restores** lists only restores of your files. Pause is gone.
- **Checks wait** for another operation using the repository (a restore, a backup, another computer), trying again each minute for up to three hours, instead of failing.
- **Activity** starts with the backup or check running now, with **Open live log**.
- **Settings has no Save button:** each change saves at once, and a small "Saved" shows wherever the page is scrolled. The backup and destination editors ask **Save your changes?** when closed with unsaved changes.
- **Only Backspace.exe and Backspace.config** in the app's folder: updates and their recovery launcher live in Backspace.config, and the update lock is a Windows mutex instead of a file. A test restore's temporary copies go to Backspace's engine folder, outside the settings folder (and outside Dropbox, if it lives there).
- **Test restores no longer bring back saved Windows permissions.** A test restore of a whole drive could rebuild copies of system folders that only Windows may open, which you, a sync app and Backspace itself could neither read nor delete; Backspace then waited forever to remove them. Copies now take the permissions of Backspace's working folder (restic 0.19.1-backspace.5). Restoring your files keeps their saved permissions.
- "Stop if on battery" reacts to Windows' power notification instead of looking every 30 seconds.
- Healthchecks.io: a start sends nothing unless a setting changed; the key's result is a green or red notice.
- The attention banner with failures shows only "N backups need attention" and the backups' names. **Settings › Simultaneous backups** says what its limits cover.

- **Schedules wake on events (Windows):** instead of looking every minute, the schedule sleeps until the next backup is due and wakes when the computer switches between AC and battery, wakes from sleep, gains or loses a network, a connection becomes metered or not, or settings change. A look once a day catches anything missed.
- Everything left over from the former Backrest engine is gone.

- **Healthchecks.io:** each backup gets two checks, one for its backups and one for its checks. Each expects a success within the backup's quiet skipped-run alerts period, with a grace of 3, 7 or 14 days, and follows changes to the backup's settings. Backspace's checks get every integration of your project, email included. Removing a backup removes its checks. Settings shows in green when the key works, in red what is wrong.
- **Simultaneous backups** (formerly "Backups at once"): it counts backups only; checks and cleanup run alone on a destination; restores you start aren't counted.
- A running check's bar and step now sit below the sources, like a backup's progress. A test restore started from the card shows its progress there too.

- Double-clicking the tray icon right after Backspace started at sign-in could open two windows; it now opens one.

- **Attention banner:** when several backups need attention for different reasons, it shows only "N backups need attention" and the backups' names; hovering a name says why.
- **Quieter log:** without Verbose, a restic command that worked adds no lines; one that failed or was stopped shows its command line and how it ended.
- A scheduled run that completed is no longer repeated when the computer goes on battery or a metered connection right after it.

- **A running check shows under Backup health.** The tile shows a turning icon and a short name, such as "Checking · Structure + data sample (1 of 2) · 7 min". Below it, a bar follows the check's progress, and a line names the current step, such as "Reading the data sample · 20 of 64 packs". Hovering shows everything about the check: its full name, the destination, its progress, what it does and its latest result. Last backup keeps showing the last backup's result during the check.
- A backup that hasn't stored anything yet now says "No checks yet: nothing backed up so far".
- **Healthchecks.io:** a pasted API key with spaces or invisible characters around it no longer stops the checks from being created. Settings says so when the key still isn't valid.
- **Command line:** `--check`, `--run`, `--version` and the other commands now print in Command Prompt and PowerShell. To wait for the result, use `start /wait Backspace.exe --check <name>`, or add `| Out-Host` in PowerShell.

Also included from 1.1.30: the sidebar no longer flashes on hover in the dark theme. From 1.1.29: More is greyed out while a backup runs, menus have a new look, and the running line on the card is one line. From 1.1.28: a lock left by a stopped check no longer fails the next backups.

**Full Changelog**: https://github.com/backspace-backup/backspace/compare/v1.1.30...v1.1.48

