## What's new in 1.29.0

- **Folders marked as caches follow your filters.** Some apps mark their cache folders with a file named `CACHEDIR.TAG`, and Backspace left those folders out of every backup without saying so. Now **App caches and temporary files** (Filters → Recommended) decides: ticked, they are left out as before; unticked, they are backed up. The group's list shows this first, as a special rule. **If a backup has this group unticked, its next run includes these folders and can be larger.**
- **The progress of changes no longer stays at 0 B.** A backup could say "0 B of ~25 GB of changes backed up" with more than 1 GB uploaded, or go back. It now counts each file as it is finished.
- **Sizes count only what is backed up.** The size beside a source, the savings, the filter suggestions and **Left out** all leave out marked caches when the backup does. Suggestions also leave out the backup's own storage and, when the backup skips them, online-only files.
- **Easy mode shows the right size.** It counted what **Skip junk for me** leaves out, and stayed on "Estimating size…" for an existing backup. After a backup, the size could also read "Empty or unreadable", or ignore rules you had just changed.

### From 1.28.8

- **Backup health stays quiet while your drive is away.** With a drive not plugged in for more than a month, it warned "Data check incomplete", though the days you allow for skipped backups were not over. It still warns once they are, or when a check fails or doesn't finish.

### From 1.28.7

- **The cleanup and Prune also remove what a stopped backup was halfway through writing.** On a drive or a network folder, each backup ended by **Stop**, a crash or a power loss could leave up to a few dozen MB that nothing removed, not even **Prune**. The next cleanup takes away what has gathered there.
- **What a power loss or a crash left on this computer goes when Backspace next starts:** the readable copies a restore check was making (up to several GB, kept for good before), the temporary folder of a restore that was running, a check's temporary cache, and an update downloaded only in part.

### From 1.28.6

All of Backspace's code was read again, several times over, for faults nobody had met yet. Those worth knowing about:

**Your backups and your files**

- **A folder that turns up empty no longer costs you its backups.** If a source had files before and is empty now (a drive that didn't mount, a sync gone wrong), the backup ends with a warning, and the cleanup and **Prune** keep the last backup that has the files.
- **Every source and destination gets its scheduled backup.** After a backup that reached only some destinations (the cloud made up for in the morning, or a USB drive not plugged in), or one made before you added a source or destination, the evening's backup was passed over, and the rest could go two days without one.
- **Your old computer's backups are kept when you choose Make this my computer.** If its backups ran with administrator access on Windows, its folders that you replaced or stopped backing up lost their backups at the first cleanup, instead of being kept for 6 months.
- **A clock that was wrong no longer removes older backups.** After a gap of more than 30 days, or a date set ahead by mistake, the cleanup waits three days, and the schedule goes on once the date is right.
- **A restore never replaces a good file with an incomplete one.** When the disk filled up or another program held a file, the half-written copy could take its place. The file there now stays, and the restore names it and says why.
- **`README` and `readme` in one folder are never mixed up.** From a Linux computer or a case-sensitive folder, a restore on Windows or a Mac could make one file of the two. They are now left out and named, each can be restored on its own, and the mounted drive opens the right one.
- **A drive unplugged during a backup no longer costs you the backup before it.** A backup cut off that way looked complete with only part of the files, and the cleanup could then remove the full one. It now ends with a warning, the cleanup keeps the earlier one, and the source is read again when an interrupted run goes on.
- **A backup leaves out its own storage.** Backing up a whole drive to a folder on that drive stored the backups again at every run. Your own files in that folder are still backed up.
- **A folder unticked in the folder list and then added by its path is backed up.** Its backups succeeded without a single file in them.
- **A run that goes on after you pressed Stop backs up everything to a destination you moved.** What was already backed up at the old place was counted as done at the new one, also after erasing the storage or starting a new backup on a replaced drive.
- **Bringing your settings to a new computer keeps your left-out folders left out** when your account has another name there.
- **A storage password changed on another computer can be typed in.** The backups failed and asked you to check the password in Destinations, where it couldn't be changed.
- **Exclude this folder leaves out that folder only,** no longer the same folder on your other drives.
- **Backups stopped for an update go on at once when you cancel the update.** They waited for their next scheduled time, or for the next start of Backspace.
- **An interrupted change of a storage password is finished before the next one starts.** Two in a row could leave storage that no saved password opened. A new password can't have a space at either end any more.
- **"Keep every backup" stays** when you edit a backup.

**Running and cleaning up**

- **A check that passed at one destination no longer hides damage at another.** A check that failed on one drive turned green when only the USB drive plugged in later was checked, and the damaged one was not looked at again for up to nine days.
- **A cleanup that waited for its drive and then failed tells you.** It ran right after the next backup, and its failure showed only in Activity & logs.
- **Stop stops a cleanup,** and every check still to come after the backup. The cleanup went on to its end, and the next check started at once.
- **A cleanup cut short runs after the next backup,** as it says. After a lost connection, Quit or a mounted snapshot it waited for its next scheduled time.
- **An older version of a whole drive goes into the folder you choose.** It was written onto the drive itself.
- **Try again after a failed restore keeps the version you picked.** It moved to the newest one.
- **A computer that only restores can no longer erase or prune** what the other computer's backups stored, from the Destinations page.
- **"Passes again" is said only once every destination that failed has passed.** A check of the cloud alone could announce it while the local disk was still damaged, and turned the Healthchecks.io check green.
- **A check cut off by a lost connection waits and shows no error,** and goes on at that destination alone once the network is back. Backup health turned red, and with a second destination it was not tried again until the next backup.
- **A check that passed in the cloud no longer runs again the same day because a USB drive is away.** Each run could download up to 1 GB.
- **After you erase a backup, its next scheduled backup runs.** It could be passed over because of the backup just erased, leaving nothing stored for up to nine days, and with administrator access on Windows a check could fail for lack of anything to check.
- **`--check` through the background service answers for every check of the backup.** Its exit code was that of one of them, so a script could read a damaged backup as fine.
- **With administrator access on Windows, a cleanup that had waited runs once.** It ran again after each change of network until the next backup.
- **Resend's test sender stays in Settings.** It was gone at each opening once a Mailgun domain had been typed.
- **`--status` gives the newest check,** also those run by the Windows service, and no longer names an erased backup.
- **A backup every few hours runs day and night.** Every 4 hours from 20:00 ran at 20:00 and 00:00, then waited until the next evening. It now also runs at 04:00, 08:00, 12:00 and 16:00.
- **One backup that has to wait no longer holds up the others,** and one that finds its storage in use by another computer waits for it instead of failing.
- **Prune frees what a backup that failed or was stopped had stored,** for example because the destination was full.
- **A cleanup that missed its drive runs after the next backup there.** A drive connected only every few weeks is cleaned up too.
- **A restore check waits when its destination goes out of reach,** and no longer fails over an empty folder or an unusual file name.
- **Removing a destination while a snapshot is mounted** now says it has to wait. The destination left the list, and its backups stayed behind.
- **Schedules follow the computer to another time zone.**
- **A Healthchecks.io result that couldn't be sent is sent later,** never after a newer one.
- **A cloud destination that waited for the network still waits when its run is cut short** by an update, Quit or a shutdown. It was forgotten until the next scheduled time. One whose run could not start is no longer tried again without a pause.
- **A download whose connection goes silent ends and says so,** after two minutes without any data. An update stayed at "Downloading" after the computer slept or changed networks, and backups that needed the backup engine waited without end.
- **Restoring a folder of a Mac or Linux backup on Windows no longer replaces a file with an empty one.** Windows can't have a colon in a name: `Meeting 10:30.txt` came back as an empty `Meeting 10`, over a file of that name if there was one, and the restore said it had succeeded. Such files are now named as not restored, and nothing is put in their place. When other files of the folder came back, the message still says which ones didn't and why.
- **Restoring chosen files of a Mac or Linux backup on Windows** no longer stops at the first name Windows can't have, such as `Meeting 10:30.txt`. The other files come back, and the message names those that can't.
- **The space of a folder you take out of a backup is freed at the next backup.** It could take up to a week.
- **After sleep, a backup to a drive on this computer goes on at once.** Without a network it waited 15 minutes.
- **A search in Restore started while a revision is still being read** also finds the files that revision lacks.
- **A backup goes on after a night's sleep.** When the computer had slept for more than an hour, a backup could be taken for stuck on waking and read its files again from the start.
- **A backup no longer stops at a stretch of files that can't be read.** On a failing disk or an unreliable network folder, with 15 GB or more to go, working out the time left could end the backup with "TimeSpan overflowed".
- **Automatic updates install while Backspace is in the tray.** They were downloaded and then waited for good, until you pressed Restart now. This version still has to be installed by hand once; the next ones come by themselves.
- **Updates are looked for after a start at sign-in too.** Backspace only began looking once its window had been opened.
- **A backup you started that waits for power or a network, or that a restart cut short, goes on after a start at sign-in,** without opening the window. Stop also ends such a wait when the window was closed and opened again.
- **The two-week reminder about an earlier computer's backups** also comes when the window is never opened.
- **"Stop waiting" gives up only the change you asked for.** When another program, often Dropbox, held the settings and you clicked it after moving a backup or changing a destination, Backspace closed without a word, with any backup or restore running in it.
- **"Save and run" goes on once the window is closed.** With administrator access on, the backup was stopped about a minute after you closed the window, recorded as stopped by you, and waited for its next schedule.
- **Many backups can be started at once with administrator access on (Windows).** From five or six, Stop could take long or fail; from seven, a backup that was going well could be stopped as if you had, or never start while its card said it was running.
- **Stop works on a backup the background service hasn't taken yet (Windows).** Of ten started at once, the last two wait; Stop did nothing on them and they ran later anyway.
- **Saved passwords made while the background service is backing up reach it (Windows).** Adding the first cloud or encrypted destination during a long backup made every backup after it fail as "locked" until Backspace was started again.
- **A backup goes on after a restart even when its schedule was edited while it ran.** It waited for its next scheduled time.
- **A restore check cut short by a power loss goes on when it was checking only some of the backup's destinations.** It was reported as failed, "the backup's sources or destination settings changed".
- **Sample checks go round all your files on each of two drives you swap.** Checking one drive forgot what had been checked on the other.
- **A backup with a Healthchecks.io check can be changed without a connection,** or after the API key was removed from Settings. The Advanced editor refused every change, even of the time.
- **A run you started in the background service is no longer taken up twice** when the laptop is unplugged after you closed the window. Stop ended one of the two and the other ran anyway.
- **Clicking a notification opens what it is about,** also when the window had been closed for a while: it opened on Backups instead of the failed run.
- **Clicking "paused: on battery" or "paused: metered connection" with the window closed** asks whether to go on. It ended Backspace.
- **A file with an impossible date no longer fails the backup of its folder.** Some old archivers and network drives leave dates in the year 30000. The files were backed up, but every run said it had failed.
- **Setting the computer's clock back or far ahead during a backup no longer ends it.**
- **The card keeps showing the progress of a backup in the Windows service** when Dropbox holds one of Backspace's files for a few seconds. It could stand still for the rest of the backup.
- **Cloud folders stay left out of a new backup set up in Advanced.** With the folders chosen after the window opened, or changed later, the OneDrive or Dropbox folder in them lost its tick and was backed up a second time. The same when going from Easy to Advanced and back.
- **`--restore` names a `--path` that isn't in the snapshot,** and no longer answers with success.

**The window**

- **Buttons and fields have names for screen readers.**
- **Light accent colours carry dark text in the dark theme,** so buttons, ticks and switches stay readable.
- **Settings that can't be loaded say why,** instead of a Backspace that looks new.
- **A change that can't be saved says so.** With a full disk, or settings saved by a newer Backspace, a button that saves a setting closed Backspace without a word.
- **Folders Backspace can't open are named again** in a source's size and in Left out. They were counted as empty.
- **Get my backups back** no longer closes on settings saved by a newer version, and says when a chosen drive can't be read.
- **Two computers with a backup of the same name** no longer share one Healthchecks.io check, which stayed up while either backed up. Once both are updated, each has its own.
- **Restore an older version says when backups could not be read.** After the network dropped, it said that no backup holds the file.
- **What this backup added opens much sooner** when every backup leaves something unread, and its map follows the pointer at once with many files.
- **Earlier logs are found again after Backspace's folder was moved.** Activity & logs said they had been deleted, and What this backup added had nothing to show.
- **A new password for your saved passwords also protects the copy beside them.** `vault.bin.bak` could still be opened with the old password, or without one, until the next credential was saved. If you set or changed that password before, choose it again in Settings to protect the copy now.
- **An external drive's folder typed with another letter, or from a drive with another name,** is refused with the reason. Save closed as if it had worked and kept the old folder, or saved a path such as `X:\Y`.
- **A destination folder must be given in full.** `Backups` or `~/Backups` ended up wherever Backspace was started from; on macOS and Linux `~` is now your own folder.
- **A mounted snapshot no longer stays empty** after the network dropped for a moment while it was opened.
- **A mounted snapshot left waiting for more than ten minutes** by a slow connection gives an error instead of possibly closing Backspace.
- **A finished backup's message no longer takes the keyboard** from what you are typing, and on Windows it no longer opens behind the program in front.
- **Moving Backspace out of Downloads to a folder that refuses it says so.** It waited without end for "another program".
- **A copy named `Backspace (1).exe` can be updated.** Each update was offered, downloaded and then refused.
- **Older versions works for a whole drive on Windows,** from the empty space of its top folder. It said that no backup holds the file.
- **Backspace starts on Windows on ARM** once Microsoft's .NET is installed. It kept offering the same setup again.
- **The Backups page refreshes without freezing** when many backups need attention.
- **Backspace no longer wakes every second** while a backup waits past its time.
- **A key typed in Settings stays** while the window for your password is open. It could be replaced by the old one without a word.

**macOS and Linux**

- **Disks and btrfs subvolumes inside a source are never saved empty.** On Linux, one that couldn't be snapshotted was an empty folder in the backup. It is now read as it is, and a snapshot that runs out of room is named as the reason.
- **Opening the folder list and pressing OK changes nothing** when a disk mounted at `/home` or another folder is inside a source. The folders left out there were backed up again, and folders nobody ticked became sources.
- **A backup opened as a folder and ejected in Finder or Files is closed in Backspace too,** so the cleanups that waited for it go on.
- **"Stop it and restart now" no longer waits for the background service's whole backup** before it installs an update.
- **A backup that Quit stopped goes on when Backspace is opened again,** also when the background service ran it. It waited for its next scheduled time.
- **On Linux with btrfs, a backup of your home folder keeps its snapshot** when a backup of the whole system it shares it with ends first.
- **Two backups of one ext4 or xfs disk at once** now say why the second reads files as they are. The log blamed another backup program.
- **On a Mac, an exclusion you type with an accent works** on folders made in Finder, such as `Téléchargements`. They were backed up all the same.
- **On a Mac, files with accents in their names open from a mounted snapshot** and in Restore an older version, however their names were written when they were backed up.
- **Unmounting a snapshot always removes its folder,** also with a terminal open in it.
- **A file that cannot be read in a mounted snapshot gives an error** instead of hanging the program that opens it, where FUSE is not installed.
- **A backup is no longer shown as running for hours** in the background service after its cleanup, or after a check that had nothing to check yet. Run now was refused, and Quit waited for it.
- **Opening Backspace while the background service checks files** no longer lists the same restore check a second time, waiting.
- **A backup resumed after an update waits for the snapshot helper,** a restored link to a folder replaces the old one, and correcting the clock no longer ends the pause after Quit.
- **Opening a backup as a folder no longer closes Backspace on Ubuntu 22.04,** Linux Mint 21 and other systems with FUSE 3.2 to 3.11.
- **On a Mac, a restore check that compares with the originals** no longer fails on files kept only in iCloud, nor downloads them.
- **The background service on macOS and Linux follows your changes.** A backup added, changed, snoozed or turned off while it ran kept its old schedule until the service restarted.
- **The window stays quick during a backup of many small files on macOS and Linux.** It was updated for every file, now twice a second as on Windows.

The command line's exit codes are the documented ones through the background service too, and on Windows the commands for scripts and a mistyped command now answer in Command Prompt and PowerShell. Nothing at all appeared. In Command Prompt, `> file` and `|` work with every command, and a password or a file that isn't UTF-8 is refused instead of being saved with other characters.

### From 1.28.5

- **The log no longer says the window stopped responding when it had not.** While the window was hidden, Backspace could take its own late look for a freeze and note it in its log. Only a window that leaves a question unanswered counts now, and the log says whether the window was open.

### From 1.28.4

- **Backups stopped for an update go on if the update can't restart Backspace.** They stayed on hold until you started Backspace again. The same goes if you cancel while they are being stopped, and **Cancel** now works at that moment.
- **An update waiting for your backups to finish keeps waiting.** A check for updates made it forget the update, and one failed try ended the wait although the page still said it was waiting.
- **Cloud sign-ins belong to the service you chose.** If you signed in to one service and then chose another, Backspace still said you were connected and could save the wrong sign-in. It now asks you to sign in to the new one. A new token also no longer counts as connected before it has been checked.
- **Settings saved while administrator access is being set up are applied once it ends.** The page could say "Applying your latest changes" without end.
- **A restore's result reads the same everywhere.** If you pressed **Cancel** just as the restore finished, the window said it was complete and the history that it was stopped. Cancel now switches off once the files are being kept.
- **Restore no longer shows "Loading" without end** when a destination can't be made ready or you go back a step. It says what went wrong.
- **"Queued" no longer stays on a card** when nothing is running.

### From 1.28.3

- **You are told when a restored file is older than you'd expect.** When a file is brought back from an earlier revision and its newest copy there can't be read, Backspace takes the one before it. The restore then ends with **Restore needs attention** and an orange box names each such file, with the revision and date it came from. Before, only the log said so. A revision whose folder can't be read is no longer passed over in silence either.
- **What couldn't be brought back is named, with the reason:** in no earlier revision, no copy that can be read, already in the target folder, or refused by the disk. The restore's card and **Activity & logs** say it too.
- **The sentences added in 1.28.2 about damaged files are translated,** as is an older one about folders whose date or permissions could not be set.

### From 1.28.2

- **One damaged file no longer stops a whole restore.** When the stored data of one file was damaged, nothing was put back, although all the others were fine. They are now restored, the damaged ones are named, and whatever is in their place stays.
- **Files brought back from earlier revisions are counted one by one.** If only some of them could be restored, Backspace could say that all were. A copy that can't be read is now looked for in the revisions before it, and a problem with one of them no longer undoes the rest of the restore.
- **The copy of your settings kept with your backups is never written unlocked by mistake.** If the backups' password is missing from the saved passwords, the copy already there is left as it is.
- **macOS and Linux: a restore can't be led to another folder.** As on Windows, a folder replaced by a link while files are being put back is now refused.

Thanks to ADMECA for the careful review that found these.

### From 1.28.1

- **Ticked boxes take Backspace's colour.** They were drawn in your system's accent colour, whichever accent you chose under **Settings**. They now match the buttons, in light and dark windows, and change with the accent.

### From 1.28.0

- **The list's columns fit what your backups say.** Each column takes the room its words need, at any window size: ages, destinations and next runs are no longer cut beside an empty column, and the buttons stay inside the table. Under **Health**, a green tick and an age say when the last check passed.
- **Filter the list from its column titles.** Click a title to sort by it or to choose what it shows: pick one or more destinations, how the last backup or check ended and how long ago, when the next run is and how often. Each choice says how many backups it has. The search is under **Backup**, and `Ctrl+F` (`Cmd+F` on a Mac) opens it.
- **Select is on the same line as the counts,** so the list starts higher.

### From 1.27.0

- **Backups as a list.** With many backups, choose **List** beside **Add a backup**: one row each, with its last backup, health, destination and next run, and buttons to run, restore and edit. Search it, filter it by state or destination, sort it by any column, and select several to run at once. Click a row to open its card. Backspace remembers whether you use cards or the list. Thanks to ADMECA for the suggestion.
- **A backup without a destination is pointed out.** After you removed the last destination of a backup, its card still looked fine although it could no longer run. The notice on Backups now says that it needs attention, as the tray menu already did.
- **The notice above the cards stays readable when many backups need attention.** Its text was squeezed to a word a line by the names beside it.

### From 1.26.4

- **A backup stopped because the computer went on battery says so,** also when part of it was already backed up. Its history and Activity & logs said only that it completed with warnings, and you got a second notification saying the same, beside the one that says it is paused. The log of any backup that was stopped partway now ends with the reason.

### From 1.26.3

- **Restore files accepts every folder you can write to.** It refused a new folder on another drive or directly under C:\ with "Backspace can't write there", although your account could add, change and delete files in it. Thanks to Dex321x for the report.
- **Your files in a backup of a whole drive can go back to their original place.** Backspace looked at C:\ itself, where only administrators may add files, instead of the folder each file goes to.
- **A file you have no right to replace is named.** The restore waited without end, as if another program were using the file.

### From 1.26.2

- **Backspace leaves no scheduled task behind in Windows.** Since 1.26.1, one task brings the background service back after a large Windows upgrade. If you delete Backspace's folder without turning administrator access off first, Windows now deletes that task by itself within 60 days. Removing Backspace from the computer also deletes it when Windows had already removed the service.

### From 1.26.1

- **A Windows upgrade no longer stops your background backups.** A large Windows upgrade removes the background service of any program kept in your own folders, such as Documents, and Backspace then needed your approval again. It now puts its service back by itself when Windows starts, or when you open Backspace. If you already gave administrator access, this update sets it up without asking.
- **The background service always stops when it is told to.** Told to stop in the moment it started, it could keep running, and an update, Quit or turning off administrator access then failed.

### From 1.26.0

**Restoring files**

- **Restore files shows a destination's revisions at once,** while the destination answers. When it can't be reached, you still see what it held and when, and it is read by itself once its drive is plugged in or the network is back.
- **When a destination can't be read, Backspace says why in plain words, with a button for it:** the drive isn't connected, there is no network, the sign-in has expired. Restore files, the older versions of a file and Mount all do. A restore that failed for such a reason takes you back to its last step with everything still chosen.
- **After you take over another computer's backups, each folder has one history.** The other computer's revisions are in the same list as this one's, marked with its name, instead of under a second folder. Under the list you see until when they are kept.
- **A revision that stops being read says so.** If the connection went while Restore files was reading a revision, its bar ran on without end.

**Background backups and destinations**

- **Backspace says when a Windows upgrade removed its background service.** A large Windows upgrade can remove it, and backups then ran only while Backspace was open. You now get a notification, and Backspace says why it needs your approval once more.
- **S3 storage without https can be used.** Type `http://` before the server's address: Backspace warns that others on the network can see and disturb the connection, then uses it. Leave it out, and it says at once what to do instead of trying for 15 minutes.
- **An update no longer fails because the service was started again too soon,** and folders that a sync program marked read-only no longer stay behind after updates.

### From 1.25.2

- **Backspace says what is wrong instead of waiting without end.** On macOS and Linux, a full or read-only disk, or a folder that was gone, looked like a file another program was using, and Backspace waited for it forever. On Windows, a backup, restore or cleanup could wait the same way before it started. The error is now shown. A file that really is in use is still waited for, now on macOS and Linux too.
- **The generated password window says Copied only when it was.**

### From 1.25.1

- **The backup's name at the top of the edit window stands on the same line as the word before it.** It stood a little too high.

### From 1.25.0

This version comes from a full review of Backspace's code for speed and security.

**Your backups**

- **A backup is never shown as "Never run" because its history couldn't be read yet.** On a busy computer the window opened before the histories were read and said Never run for every backup. A card now says it is reading, keeps trying, and says so if a history really can't be read.
- **Late backups are shown the same way everywhere.** A run the schedule passed over, because the backup had completed less than half its period before, no longer counts as missed, and a missed run stays quiet until the grace period you chose has passed. The banner no longer says every backup is healthy while a check runs.
- **A backup scheduled for midnight keeps its time.** Saving its settings again, whatever you had changed, moved it to 20:00, and a cleanup set for midnight to 03:00.
- **A backup whose only destination was erased and replaced is no longer shown as backed up.**
- **A network share that is off, or that refuses its password, no longer holds back a backup's other destinations** when the Windows background service runs it. Only that destination fails, and says why. A backup that ends no longer disconnects a share another one is using.
- **macOS and Linux: Backspace no longer backs up to the wrong drive.** As on Windows, it asks when another drive answers under a destination's name, and a network share that isn't mounted counts as offline, instead of a folder being filled on this computer's own disk.
- **macOS and Linux: files whose name holds a backslash** are backed up, browsed, restored and checked under their own name.
- **A destination without a password can be edited again once it has backups.**

**Speed and memory**

- **The window opens sooner and no longer stops answering.** Backspace is compiled in advance, and saving a setting, asking the background service, reading histories and listing folders no longer hold the window. A long history, or a long list of revisions or errors, opens at once.
- **Backspace uses much less memory.** Exclusion rules were kept in a form that took about 190 MB for 250 rules. They no longer are.
- **Restores put files in place about three times faster**, and no longer read them again first.

**Security**

- **Backspace doesn't start beside a file that would run inside it.** Windows programs can load a library left in their own folder instead of Windows' own, for example in Downloads. Backspace now takes Windows' own, and if its folder holds an unsigned file with the name of a library it uses, it names the file and stops.
- **A generated password you copy stays out of the clipboard history** and isn't sent to your other devices, and generated passwords are stronger.
- **Copies of files opened from a mounted backup are removed** when it is unmounted. They stayed on this computer, unencrypted.
- **On macOS and Linux, other accounts of the computer can't see a mounted backup's address and password**, or the lists of files a backup reads.
- **The sign-in of a destination you remove is forgotten.**

**Also**

- A second Windows account that opens the same Backspace folder sees the background service set up by the first, and isn't asked for administrator approval again.
- When Windows shuts down or you sign out, Backspace closes at once and records the interrupted work.
- If the window ever closes by itself, the log says how it ended.
- The edit window shows the backup's name as a label instead of between quotes.
- External drives are shown by their name in Destinations, and dates follow the language of the window.
- Libraries unpacked by earlier versions (18 MB each) are removed a month after they were last used.

### From 1.24.0

- **Backspace gives memory back while it waits.** Closing the window to the tray let go of the window itself but kept everything it had shown, its pages, lists and logs, until Backspace quit. A minute after the window closes, with nothing running in it, that goes too, and the memory Backspace no longer uses goes back to the system; again after each backup or check that ends while the window is closed. Opened again, the window starts on Backups. On macOS and Linux the background service, which runs backups and checks itself, also gives back their memory a minute after they end; on Windows each runs in a program of its own that ends with it.

### From 1.23.1

- **A card no longer says Running… after a check the background service ran with nothing to check.** In 1.23.0 such a check no longer showed as "ended without a confirmed result", but its backup's card could go on saying Running… after the check had ended. It now shows the backup's latest result as soon as the check ends.

### From 1.23.0

- **A backup no longer rewrites your settings file, or uploads your settings copy again each time.** Each backup's last run, success, sizes and last check were saved in config.json, so the file changed after every backup: Dropbox synced it again, and the copy of your settings kept with your backups was uploaded again to each destination. On Windows that copy went up after every backup whatever had changed. They are now kept in run-state.json beside it, and config.json changes only when you change a setting. The copy is uploaded when a setting changes, and otherwise at most once a day so it still says when this computer last backed up. Settings from earlier versions keep their last runs.

- **Restoring from a whole-drive backup no longer fails on Windows because of a folder above the files.** Restoring C:\Users\you\notes from a backup of C:\ first rebuilds the files in a temporary folder, with copies of C:\Users and C:\Users\you above them. Those copies were given the permissions saved with C:\Users, which let you read it but not change it. restic then could not set the copy's date and stopped with "Access is denied", and Backspace threw away every file it had restored and left an empty folder that only an administrator could remove. This happened with `Backspace --restore`, and in the window with **Keep the files' permissions** ticked. Now only the files keep their saved permissions, and the folders take the permissions of the folder they are made in, as the folders the restore creates already did. If a folder's date or permissions still can't be set, the files are put in place and the restore names the folder. A temporary folder Backspace can't remove after the files are in place no longer turns the restore into a failure.
- **`Backspace --restore` takes the permissions of the folder it restores to**, as the window does when restoring somewhere else, and `--path` also accepts the path in full, such as C:\Users\you\notes. A path written that way was refused as an "Unsafe snapshot path".
- **A backup's History keeps a year of runs, and its files are named after the backup's ID.** The short list of each backup's runs (its History, and Activity & logs) was kept for ever. It now keeps a year, which **Settings → Logs & diagnostics → Keep run history for** changes. However old they are, the latest run of each kind, the latest complete backup and each check's latest pass stay, for this list and for the logs alike: before, **Keep logs for** could drop the last data check that passed when quicker checks ran after it. Each backup's runs and logs were in a folder named after the backup, so a renamed backup had its runs in two folders and showing one backup read every backup's. They are now in a folder named after the backup's ID, where Backspace moves the earlier ones the first time, nothing lost.
- **A restore check no longer rewrites its record after every batch, in your settings folder.** A check kept its record, with the list of files it restores and their results, in Backspace.config, and rewrote all of it after every batch of files: a full check of a million files rewrote 100 to 300 MB each time, and Dropbox synced each one. The list is now written once, each batch only adds its results, and the records are kept in this computer's working folder (in AppData on Windows), where they are moved the first time. The list of which files each backup's sampled checks already restored now forgets the files no longer backed up, at each check that could list every destination. A finished check's record is still removed a week after it ended.
- **A revision's record no longer lists every file its backup could not read.** Since 1.14.0 each revision named, in its own record, the files and folders its backup could not read, so Restore can bring them back from an earlier revision. Every listing of a destination's revisions reads every record, so a backup that missed thousands of files (Windows' container images, for example) made each listing megabytes long. The record now keeps only how many there were, which Restore shows beside the revision as before. The list itself is a small file at the top of that revision, `.backspace-not-read.txt`, which Restore reads only when you pick the revision. Only a revision whose backup missed something has it. Backspace never shows it among your files, counts it as a change or restores it. Someone restoring a whole revision with restic itself gets it too: its first lines say it is not one of your files, and Windows marks it hidden. Revisions made by earlier versions keep their list in the record and work as before.
- **A destination's revisions are listed once, not once per source.** Each list of a backup's revisions started restic again, read the key and loaded every revision of the destination: Restore with several sources did it for each source, as did a restore check, 2 to 4 seconds each on a cloud. One listing of a destination now serves every backup and source in it, for 15 seconds at most, and never once Backspace has backed up to it, cleaned it up or, for a drive or folder on this computer, once anything changed its revisions. Opening a revision older than the newest 128 no longer lists the destination again before each folder you open, in Restore and on the mounted drive.
- **A sampled data check no longer measures the whole backup first.** To read 1% of the stored data, the check first asked restic for the size of the data. restic then went through every revision, as the check itself does next, which doubled the time spent reading the backup's structure, on a cloud too. A local destination's size is now read from its folder. For any other destination, a measure is kept for 30 days, or until a full cleanup frees space.
- **Two more listings no longer lock the destination.** Finding the previous revision when the remembered one can't be used, and the list the erase tools read, now read without a lock, like every other listing. A lock is a file written and then deleted at the destination, a round trip each time on a cloud, and it waited for any other lock there.
- **An answer too large to read says so.** When restic's answer to a listing was longer than Backspace reads in one line, the failure gave restic's empty error text, as if restic had failed. It now says the answer was too large to read.
- **The background service's runs, scheduled resumes, restore checks, updates and restores in progress each move through one fixed set of steps**, as backups and checks have since 1.20.0: each has one state, changed in one place, which refuses a step that makes no sense, such as a run ending twice or an ended one starting again. Two things you could see change. A check the background service ran with nothing to check yet, for a backup with nothing stored, no longer shows on the card as "ended without a confirmed result". A restore whose copying ended at the moment it was completed no longer has its result replaced by the second end.

### From 1.22.0

- **A check or cleanup that fails tells you, as a failed backup does.** A structure, data or restore check that fails or finds something to look at, and a cleanup that fails, now show the failure notification, play the sound and send the email you chose under Settings → Notifications → Failures and warnings. Clicking the notification opens that run in Activity & logs. One that keeps failing tells you again only after 20 hours, and the first time it passes again, a notification says so. A check that only waited for a drive or the network says nothing, as before.

### From 1.21.4

- **A restore check, and Restore files, work again on a backup that could not read thousands of files.** Since 1.14.0 each revision names the items its backup could not read. On a computer where several thousand were not read (Windows' container images, for example), the restore check failed with "The restore process returned an unexpectedly large output line", and Restore files and the mounted drive could not show that revision's files. They now read it whatever the number.

### From 1.21.3

- **Two backups to the same destination can no longer wait for each other for good.** When one had finished backing up and was about to clean up, the other could wait for it as "earlier in Backups" while it waited for the other to go first. Seen in the tests on macOS; it could happen on any system with backups at once.

### From 1.21.2

- **Restore files no longer lists an old computer's folder with nothing left in it.** After Make this my computer, a folder you said is the same one here was still listed once the keep settings had removed all of its backups. It now shows only while one of them is left.

### From 1.21.1

- **A one-source backup's running line says as much as one with several sources.** Under the progress bar: the files checked, the size read (or the changes backed up, once counted), the upload's speed while new data is sent, and the time left, for example "122,087 of ~428,634 files checked · 1.2 of ~25 GB of changes backed up · 2.0 MB/s · 9m left". It used to show the files and the time left only, with the rest on hover.
- **Times left are shown without "about"**, as Dropbox does: "9m left", "1d 4h left", in backups, restores and restore checks.
- **The email details option says plainly that the details can include file and folder names.**

### From 1.21.0

- **Emails can say what went wrong.** In Settings → Email, tick **Include details of warnings and failures** and an email about a backup that ended with warnings, or a run that failed, says what happened: the files that aren't in the backup, grouped by reason and folder with a few examples each (for example "3,972 in C:\ProgramData\Microsoft\Windows\Containers\BaseImages: it isn't a file or folder restic can save"), online-only files left out and where they are, and the error lines of the run's log, each once. However many files are affected, the details stay within 50 lines, so you can tell from the email whether to act. Off by default, since the details name your files and folders.
- **A check that waited for the network runs as soon as it is back.** A data check or restore check of a cloud or network destination that could not reach it used to wait for the next backup there. Like a cleanup that waits, it now runs again when the network changes, or a day later at the latest, or with the next backup, whichever comes first.
- **The time left shows however often the computer sleeps early in a backup.** The listing that gives a backup its total and time left is started again each time a sleep or Modern Standby cuts it short, instead of at most four times.

### From 1.20.1

- **The time left shows after the computer slept early in a backup.** Backspace lists the source as a backup starts, to know its size, the changed files and the time left. When the computer went to sleep or into Modern Standby in the first minutes, that listing ran out of time and was not started again, so a backup of a whole drive showed only the files checked, for hours. It now starts again once the computer is awake.
- **Activity & logs no longer holds the window while a backup's runs are read.** Picking a backup whose history could not be read at once froze the window, once for ten minutes; the page now says Loading… and lists the runs when they are in. Should the window ever stop responding, the log now says what it was doing.
- **A check is one record.** A check with a restore check saved two records, the check's and the restore check's; Activity & logs and Backup health already showed one, but each read had to pick. The check's record now holds the restore check's result and its log every file checked. Only a restore check resumed after Backspace restarted keeps its own record, since the check that started it is gone.

### From 1.20.0

- **A cleanup that can't reach its destination waits instead of warning.** When a laptop's network dropped, or the cloud service kept answering with its own errors, the backup ended with a warning although everything it saved was stored. The backup now ends well and its cleanup waits: it runs on its own as soon as the network is back, or a day later, or with the next backup, whichever comes first. Only a cleanup that has waited longer than the backup's quiet period for skipped runs is reported. A wrong password, a missing storage or a full disk are still reported at once.
- **A check that briefly can't reach its destination tries again, then waits.** On a laptop waking from sleep, its Wi-Fi takes a moment to come back; a data check or restore check running then failed (Google Drive's "500 Internal Server Error", a name that did not resolve). It is now tried again after 30 seconds, 2 minutes and 10 minutes, and if the destination still can't be reached, the check waits and runs again right after the next backup there, said plainly instead of as a failure. A restore check that waits no longer says Failed in Activity, and a data check that waits says so in its summary instead of leaving it empty. A damaged backup or a wrong password is still reported at once.
- **Backups of a whole Windows drive no longer warn about Windows' container images.** Windows keeps a copy of itself for Windows Sandbox and containers in ProgramData\Microsoft\Windows\Containers, made of links and placeholders the backup engine can't store: a backup of C:\ ended with a warning for thousands of them. That folder is now one of the Essentials, left out by default; a backup that takes updated recommendations automatically gets it by itself, and the others are offered it on their card.
- **Every run ends once, and every screen reads it the same way.** Each backup, check and cleanup now has one explicit state: running, succeeded, warned, failed, waited for its destination, stopped by you, or interrupted to resume by itself. Backup health, the card, notifications and the schedule all read that one state instead of each combining the run's details its own way. When two things try to end the same run (a Stop and the run finishing, or the background service recovering a run its worker had already saved), the first end is kept and the second is refused, so a run can no longer show one result in one place and another elsewhere.
- **Opening a revision to restore from is quicker with the background service.** The list of a revision's files is read by the background service, which keeps the engine's cache filled between runs, instead of starting a new engine with an empty cache: on a revision of 875,000 items in Google Drive, 32 seconds instead of 87.
- **Restores start sooner.** Backspace's restic now loads the folders a restore enters several at a time instead of one after another: a dry run over 100,000 files took 5 to 6 seconds instead of 9 to 10 from a local destination, and more is saved from a cloud destination, where each folder not yet cached is a download. Listing a revision loads at most a few folders ahead per folder, so a folder holding many folders no longer loads them all into memory at once.

### From 1.19.4

- **The cleanup after a backup is tried again after a brief network or cloud error.** When the destination could not be reached or its service answered with an error of its own (Google Drive's "500 Internal Server Error" while a laptop's network dropped), the backup ended with a warning at once. The cleanup is now tried again after 30 seconds, 2 minutes and 10 minutes; only if it still fails does the backup end with that warning. What the backup saved was never affected.

### From 1.19.3

- **Retry runs the check that failed.** After a restore check of all files failed, Retry under Backup health ran the backup's own restore check of 1% of the files instead, and its pass left Backup health saying failed. Retry now runs the same check again, with the same choices (every file, compared with today's originals), and a pass of it clears the failure.
- **A restore check is listed once while it runs.** Activity & logs showed "Restore check" and "Restore check (all files)" side by side for one check.
- **Healthchecks.io no longer reports a backup down because the computer was off.** Backspace sent a "started" ping when a backup began; when no result followed (the computer turned off, or the backup waited for its drive), Healthchecks.io said the backup was down after its grace of 3 days, whatever the period. Only results are sent now, so a backup is reported down only when none has succeeded for its period and grace.
- **Links are restored as they were, wherever you restore to**, as other backup programs do. 1.19.0 left out links leading outside the folder restored to; deleting a restored link removes only the link.

### From 1.19.2

- **A file is taken for SQLite's -shm index only by its contents.** 1.19.1 went by the name; now the file must start as SQLite's index does, and the database beside it as a SQLite database (or its log as SQLite's), before a difference is counted as not compared. Any other file ending in -shm is compared as before.

### From 1.19.1

- **A SQLite database's -shm file no longer fails a restore check.** SQLite changes this index in memory, which leaves the file's date as it was, so a check comparing with today's files took it for an unchanged file that differed (crafty.sqlite-shm on a Windows server, dated a week before it last changed). A -shm beside its database that differs is now counted as not compared, like any file changed since the backup.

### From 1.19.0


- **Opening a revision is about twice as fast.** Backspace's backup engine (restic 0.19.1-backspace.18) reads a revision's folders several at a time instead of one after another, so the tree of files, search and a mounted revision show sooner; on a cloud destination, folders not read before are also downloaded several at a time. A revision of 200,000 files is listed in 3.9 seconds instead of 7.4.
- **Names with `*`, `?` or `[` are restored as quickly as any other.** Chosen one by one, such a file was compared with every file of the revision; it is now looked up like the others.
- **Restore checks of many small files start the engine far less often.** A check now recovers up to 16,384 files or 4 GiB at a time (it was 4,096 files or 1 GiB): the Windows Server check that took 22 engine runs for its 78,583 small files now takes 5.
- **A link restored elsewhere never leads to your current files.** Restored anywhere but its original place, a link (such as the My Music junction in Documents) that leads outside the folder you restore to is left out and named, so nothing restored there opens or changes the files it points to. Restored to its original place, it comes back as it was.
- **Compact trees.** The rows of Restore's tree and of the folders to back up are 26 pixels high with a smaller box, the arrow next to the box, as file trees usually are, so more of the tree fits without being harder to read.
- **A shorter right-click entry.** It is now **Older versions** (in French **Versions antérieures**), beside Backspace's icon in Explorer, instead of **Restore an older version (Backspace)**.

### From 1.18.1

- **Restore an older version works for files at the top of a drive.** For a backup of a whole drive (such as D:\, or / on macOS and Linux), a file directly on it was looked for under its name without its first letter, so no version was found. A file or folder in a subfolder was not affected.
- **No place to choose when there is no version.** When no backup holds the item yet, the page says so and offers Browse all files of this backup, without asking where to put it.
- **The right-click entry is in Backspace's language.** **Restore an older version (Backspace)** in Explorer, Finder's Quick Actions and the Linux file managers is named in the language chosen in Settings, and renamed when Backspace starts in another one.
- **A restore check's result says what failed.** Its line in the log no longer repeats the check's name in place of the problem, also for sampled checks.

### From 1.18.0

- **Search shows its results in their folders.** What a search finds shows as the tree does: each result in the folders it is in, those folders open, so you see where it is and can tick its whole folder. A folder found opens on everything it holds. A result's name is in bold; a word of the search must be in it, so `photos 2024` finds the folder Photos/2024 rather than each photo in it.
- **Only what you tick is downloaded.** Ticking more than 1,000 files one by one (a folder with a file left out, a search's results) used to fetch their whole folders and keep only what you ticked. Backspace's backup engine (restic 0.19.1-backspace.17) now looks up each path asked instead of comparing every file of the revision with each one: 20,000 paths are matched in 2 seconds instead of 44. In 1.17.0 this also made a restore check download whole folders for each batch of files it checks, and fail on a link among them.
- **The folders to back up look like Restore's tree.** Drives show their icon and free space, folders their icon, rows are compact, the row under the pointer and the one selected are highlighted, and Space ticks the row selected.
- **A restore check of all files is called that.** Run once from Verify, it was named after the backup's own sampled check ("1% of files, at most 1 GiB") in its log and result.
- **A restore check no longer fails on files moved after the backup.** Files moved into a folder, or a folder renamed, after the backup keep their dates, so the check took them for files the backup had left out. Only a file missing from a folder unchanged since the backup is reported now, with today's date and size.
- **Links that can't be made are named.** A restore whose only problem is links it could not recreate (Windows lets only administrators or Developer Mode make them, such as the My Music link in Documents) now says which, instead of "could not finish this restore".

### From 1.17.0

- **Choosing what to restore is a tree.** The revision's files show as their folders, as in a backup's sources: tick a folder to bring back everything in it, open it to leave some out, and a folder holding some of each shows a partly filled box. The top level shows at once, the rest is read in the background with a bar saying how far, and a folder opened before then is read on its own. Each folder shows how many files it holds and their size. Ticking a folder of a million files is instant and restores as one path. The arrow keys open and close folders, and Space ticks.
- **Search covers the whole revision.** The search box finds files and folders anywhere in the revision, not only among the first 200,000 files, showing results as it goes and how much it has searched (**Searched 312,000 of 747,512 files: 214 found so far**). Words match anywhere in the path; `*` and `?` match names. Tick results one by one or all at once, or open the tree on one with **Show in its folder**.
- **What an incomplete revision lacks is said more clearly.** Its mark reads **Incomplete: 3 not saved**, and the note says that while the revision was being made those files or folders couldn't be saved, because another program had them open or Backspace wasn't allowed to read them. In the tree each shows in its own folder, marked **Not saved**, ready to bring back from an earlier revision; **Show them** lists them together.

### From 1.16.0

- **Restoring several sources at once can bring back what a revision lacks.** A source whose chosen revision is incomplete now offers, under its row, to **also bring back, from earlier revisions,** the files and folders its backup couldn't read (unticked by default). Ticked, each comes from the newest earlier revision that has it, as for a single source.
- **All the missing files at once.** When a revision lacks files, the orange note above the list of files has a box that ticks or unticks all of them, however many. **Select all** now ticks them too, and with a search typed it ticks only what the search shows. The count of ticked files says how many come from earlier revisions.
- **The restore counts what it brings back.** Total, Restored and Not restored include the files looked for in earlier revisions; one found in none of them counts as not restored, and the restore says it needs attention.
- **Restore is quicker to move through.** The files of the revision you choose are read as soon as you choose it, so Next usually finds them ready (measured on 20,000 files: 74 ms instead of 1.4 s when Next comes two seconds after choosing). The list of files shows every file, not only the first 5,000, with compact rows, and clicking a file's name ticks it.

### From 1.15.0

- **What an incomplete revision lacks is in the list of files, ready to bring back.** When the revision you restore lacks files or folders its backup couldn't read, the list of files shows them first, marked **Not in this revision** and never ticked by default. Tick the ones you want: Backspace finds the newest copy in the revisions before it, looking in all of them, not only the 20 newest, and restores it beside the rest without replacing a file already there. You can tick them alone. While it looks, the restore says how many earlier revisions it has looked in, and Pause holds the search too. This replaces the 1.14.0 option on the last step, which only covered folders restored in full.
- **A revision names every file its backup couldn't read,** not only the first 1,000. Backspace's backup engine is now restic 0.19.1-backspace.16.
- **Picking a revision fits the window.** The list of revisions scrolls by itself with Next always in view, its rows are compact and show the hand pointer, and while a revision's files are read after Next, **Loading files…** shows beside the button instead of a greyed-out button and nothing else.

### From 1.14.1

- **Two cloud accounts with the same email are no longer named by that email twice.** Backspace has always told Dropbox and Google Drive accounts apart by the service's own account ID, never by email. When you sign in again with another account that shares the destination's email (a personal and a work Dropbox account, say), the notice now says it is another account without repeating the same address on both sides.

### From 1.14.0


- **Restore lists what an incomplete revision lacks, and can bring it back from earlier revisions.** A revision whose backup couldn't read some files or folders now records which ones, beside how many, and Restore lists them when you choose it. Restoring such a revision, you can tick **Bring back what this revision lacks from earlier revisions** (off by default): Backspace then looks for each of those files in the revisions before it and restores the newest copy it finds, without ever replacing a file already there. Revisions made before 1.14.0 give the number only. Backspace's backup engine is now restic 0.19.1-backspace.15.
- **A restore check you stop is recorded as stopped, not failed.**

### From 1.13.0

- **Restore shows which revisions are incomplete.** When a backup couldn't read some files or folders (another program had them open, access was denied), the revision it made now records how many, and Restore marks it beside its date, for example "Incomplete: 3 not read". Choosing it explains that those files are missing from it, or saved without part of their contents, and that another revision may have them. The mark is stored with the revision, so it shows on any computer restoring from that destination; revisions made before 1.13.0 aren't marked. Backspace's backup engine is now restic 0.19.1-backspace.14.
- **The computer doesn't go to sleep by itself during a backup on mains power.** On Windows, macOS and Linux, a running backup now holds off the sleep that comes when the computer is idle, as long as it is plugged in. Closing the lid, the power button or choosing Sleep still put it to sleep at once, and on battery nothing changes.
- **A Dropbox sign-in check that fails for a moment no longer says the token was refused.**

### From 1.12.0

- **Prune can keep the last few days.** Prune, in Destinations and in a backup's settings, now also offers to keep the revisions of the last few days (30 by default) instead of only the latest one: a one-off cleanup of everything older than a month, say, without changing the backup's own retention rules. The latest revision is always kept, however old.
- **A backup never reads your files without the shadow copy it asks for.** When Windows deletes a backup's shadow copy, or can't make one, because the disk is busy, Backspace now stops reading and tries again from a new shadow copy a minute later, as often as needed until the backup's next scheduled time, without telling you. Until now it tried once more, and then read the files straight from the disk, missing those other programs had open, and the backup ended with a warning. When Windows has no room for shadow copies, the backup is skipped and says how to make room.
- **A first backup that starts again after an interruption says what it is doing in plainer words.** While it goes over what the earlier attempt already uploaded, the hover and the run's log now say "confirming what the interrupted attempt already uploaded, without sending it again" instead of "reading again what was already stored", and the card's line no longer says it at all.
- **A repository setup cut short is recognized by the backup engine's exit code, not its words.** Backspace's restic (0.19.1-backspace.13) ends with its own code when it finds part of a repository where a new one was to be made; nothing changes in what you see.
- **Backspace sees the background service's backups however the service was started.** The window now hears from Windows (or macOS and Linux) when the service writes its status, so a backup it starts at Windows startup, or after recovering from a crash, shows on its card and in the tray icon at once, without the window asking on a timer.
- **Healthchecks.io gets your backup's result even when the network comes back late.** A ping that can't get through, or that Healthchecks.io answers with a server error, is sent again once a minute for up to a day, so it no longer says a backup that ran is down. The backup's own notification is no longer held back while the ping is retried.
- **Less work after each backup on Windows:** Windows' record of Modern Standby is read only after an attempt of more than two minutes, not after every one.
- **Windows on ARM:** Backspace runs there as the x64 program, under Windows' own emulation. The guide no longer says such computers use a different backup engine: they have used Backspace's own since 1.11.0.

### From 1.11.3

- **A backup you stop is never a warning, even when it takes a while to end.** Stop gave a backup 8 seconds to end; one that took longer, on a busy computer or while Windows deleted its shadow copy, was recorded as stuck and showed as a warning. Stop now waits up to 30 seconds, and a backup it records after your Stop still shows as stopped by you.

### From 1.11.2

- **A backup that couldn't get a shadow copy now says so plainly.** When Windows deletes a backup's shadow copy because the disk is busy, Backspace backs up again from a new one. If Windows couldn't make that one either, the files are read straight from the disk and only files other programs have open are missed. The result used to name C:\ with a Windows code (VSS_E_PROVIDER_VETO) as if it were an unreadable file; it now says what happened and lists the files not read. The advice to give shadow copies more space now appears only when their space was full, which a busy disk isn't.

### From 1.11.1

- **A backup that just caught up doesn't run again at its scheduled time an hour later.** When Backspace catches up a missed backup shortly before the backup's scheduled time, that time is now skipped: a daily backup that ran less than 12 hours before waits for the next day. Checks already worked this way.

### From 1.11.0

- **Prune from Destinations.** Each destination now has a Prune button: it keeps only the latest revision of every backup stored there, to free space at once, for example on a full cloud account. Until now this was done one backup at a time, in each backup's settings. Backups stored elsewhere, and the same backups on other destinations, keep all their revisions.
- **A cloud service having trouble no longer fails the backup.** When Google Drive or another cloud service answers with a server error (500, 502, 503), or says too many requests are coming, Backspace now waits and tries again within the run, as it does after a lost connection. Until now the backup failed until its next scheduled time.
- **Old restore-check records are removed when Backspace starts.** A finished check's record, with its list of the files checked, is kept a week. The background service removed them only when it ran its next check, so they could pile up for weeks.

### From 1.10.3

- **After you quit and open Backspace again, the backups it catches up show as running.** On Windows, opening Backspace after Quit starts the background service again, and it runs the backups missed meanwhile. The window did not notice the service had started: those backups showed on no card, in the tray icon or in the logs, their missed-backup warnings stayed, and an update said something was running that nothing showed.
- **Laptops that sleep in Modern Standby are now seen asleep.** Most laptops sold in recent years sleep this way, and Backspace counted that time as awake: a backup the laptop slept through looked slow, and its log said the computer had slept a minute. A backup cut short by such a sleep now goes on once the network is back, as after any other sleep.
- **Restarting or shutting down Windows during a backup no longer ends the background service on an error.** The backup goes on at the next start, as intended.
- **Run logs follow "Keep logs for" in Settings.** Each backup's run logs were kept for its last 30 runs, whatever the setting said. A run older than the setting now loses its log, except the latest run of each kind. Old logs that earlier versions left behind without a run go too. What every run backed up and freed stays in the history.
- **A Healthchecks.io ping is sent again when the network isn't back yet.** A computer just awake often has no network for a moment. A lost success ping made Healthchecks.io report the backup as down.

### From 1.10.2

- **On Windows, a cleanup after a stopped restore is no longer refused as locked.** A restore you stop ends the backup engine at once, which leaves its lock on the storage. The cleanup that follows removes such locks, but on Windows the engine counted the stopped one as still running while another program (an antivirus scan, for example) looked at it, and the cleanup was refused. It now checks whether that engine has ended.

### From 1.10.1

- **Backups react the same way whatever language Windows uses.** Whether a failed backup is tried again, skipped until the destination is back, or reported as failed is now decided from the error numbers the engine and the system give, not from their words, which Windows writes in its own language when English isn't installed. A network share that can't be reached is skipped until it is back, also during checks and cleanups and also on macOS and Linux, where a share is a mounted folder.
- **A share that can't be reached is never set up as a new backup location.** Backspace no longer tries to create a repository where it could not look.
- **The log says when the computer slept during a backup,** and for how long, also when the backup finishes, so a backup the computer slept through is told apart from a slow one.
- **Choosing another language while a backup runs in the window offers to restart once it ends.** Backups run by the background service go on through the restart and no longer hold it up.

### From 1.10.0

- **Choosing another language offers to restart now.** In **Settings > Appearance > Language**, Backspace asks **Restart Backspace now?** and opens again in the new language; **Later** shows it the next time Backspace starts.
- **A backup cut off by a failing connection is tried again.** When the connection to the destination fails for about 20 minutes, restic stops the backup to keep the storage safe. Backspace said Windows or another program had stopped it, and didn't try again. It now says what happened, waits 5 minutes and tries again, up to three times.
- **The updates folder no longer grows.** Backspace.config\updates held downloads never installed and a second copy of the previous version: 255 MB on one computer. It now keeps only the previous version, for **Recover Backspace**, and clears the rest the first time 1.10.0 starts.
- **Finished restore checks no longer pile up.** Each check's record, with its list of files (up to a few MB), is removed a week after the check; its result stays in Activity.
- **Backspace.config holds only what can't be recreated.** The snapshot-drive files copied from Backspace.exe now go to this computer's own folder (%LOCALAPPDATA%\Backspace), beside restic and rclone.
- **The background service's log no longer reports a crash after each Quit.** Its next start said the previous session had ended without closing normally, and could quote another program's crash.

### From 1.9.0

- **Backspace in French, Spanish, Italian, German and Brazilian Portuguese.** The window follows the computer's language; **Settings > Appearance > Language** picks another, from the next start. Dates and numbers keep the computer's format, and logs stay in English so anyone helping you can read them. English screens are unchanged.
- **Activity & logs keeps the run you opened.** A run you opened from Activity, or picked further down the list, stays shown when another run ends; the new one is listed above it. While you read the newest run or the live output, a run that ends is picked as it ends.
- **The Activity list no longer redraws itself while nothing changed,** so a click on **Open log** is no longer lost while a backup runs.
- **A running backup keeps the size it counted.** Changing a setting during a backup no longer puts back the size from the previous run.
- **A restore check says Downloading as soon as it downloads,** instead of "Preparing the files to restore" for up to a second longer.

### From 1.8.0

- **Fixed: on Linux and macOS, backups failed with "A required backup component is missing".** The Linux and macOS downloads never fetched restic and rclone: the list of engines to download was built into the Windows program only. Each release is now checked by backing up and restoring a folder with the published Linux and macOS programs.
- **Importing from Duplicacy is now a separate tool.** Settings no longer has **Import existing backups**, and `Backspace --migrate` is gone: [backspace-import](https://github.com/backspace-backup/backspace-import) reads a Duplicacy setup, shows what it would create, then adds the destinations and backups through Backspace's commands for scripts. Backspace itself no longer converts filters written in Duplicacy's syntax when it starts (backspace-import converts them).

### From 1.7.0

- **Commands for scripts and AI agents.** `Backspace --status`, `--backups`, `--history`, `--snapshots`, `--restore`, `--add-destination` and `--add-backup` each print one JSON answer, so a script or an AI agent can set up and look after your backups. Passwords are read from standard input, never from the file or the command line. The user guide's "For scripts and AI agents" has the details.
- **Cloud destinations can be added by a command too.** For Google Drive, OneDrive and Dropbox, Backspace hands the sign-in address to the program that asked, which opens it or shows it to you; you sign in in a browser on the same computer, and the destination is added once the account is checked.
- **Backups that start together share one shadow copy.** When backups of the same drive start within 5 minutes of each other, Windows makes one shadow copy that they all read, instead of one each: less waiting, and less risk of Windows deleting a copy because the disk is busy. The log says when a backup reads a shared copy. On Linux and macOS, backups starting together share one file-system snapshot the same way.
- **The window no longer freezes while a backup saves its history.** It reads its own copy of the history, so a large history being written no longer stops the window for a moment.
- **A backup that ends with a warning keeps the reason.** Its history, its email and the commands say why (for example no shadow copy without administrator access), instead of only "Warning".

### From 1.6.8

- **While a backup runs, the banner keeps its last result.** A backup that finished with warnings stays a warning until its new run ends, instead of dropping out of the banner, which then said "All 2 backups are healthy" of 3. **Last successful run** is the last run that succeeded, never "now" for one still running.
- **A check that failed once no longer keeps a backup red for good.** If a check you ran by hand (for example a restore check of every file) failed, the backup turns green again once every check it runs on its schedule has passed since. Until then it stays red, and the hover on Backup health still mentions the earlier failure.
- **Settings are kept safe across versions.** Before an update changes the settings' format, Backspace keeps a copy of them. Settings saved by a newer version are never rewritten in an older format: Backspace says which version to install and leaves them untouched. If settings are ever too old for a version to update, it names the version to install first.

### From 1.6.7

- **Fixed: when Windows deleted a backup's shadow copy partway, Backspace didn't back up again.** It should start again at once from a new shadow copy, but it looked for the engine's "couldn't read" messages in the wrong place, so the backup ended with a warning and without the files it hadn't read yet (about half of a C: drive in one case). Windows deletes a shadow copy when the disk is too busy for it to grow in time.
- **The log says in plain words which files couldn't be read, and why.** Each is one amber line, such as **Couldn't read C:\Users\me\Searches: the shadow copy it was read from was gone (Windows deleted it during the backup)** or **…: another program has it open**, and the run's result gives how many there were, with the first and its reason, instead of "Partial backup, some files may not have been read completely". The engine's own records show with **Verbose**.
- **A backup with no sources yet shows Add sources… again,** with the + icon; once it has sources the button is **Change sources…** with a pencil.
- **Restores and checks give the time left the way backups do:** **under a minute left**, then **about 3m left**, rounded up, instead of counting down seconds.
