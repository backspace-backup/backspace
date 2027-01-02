# Backspace user guide

The [README](../README.md) gives the overview. This guide covers how each part
of Backspace behaves, including its limits.

- [Saving changes](#saving-changes)
- [Destinations and cloud sign-in](#destinations-and-cloud-sign-in)
- [Schedules, the tray icon and Quit](#schedules-the-tray-icon-and-quit)
- [Administrator access and files in use](#administrator-access-and-files-in-use)
- [Filters](#filters)
- [Files kept only in the cloud](#files-kept-only-in-the-cloud)
- [Sizes and logs](#sizes-and-logs)
- [Restoring files](#restoring-files)
- [Browsing and mounting snapshots](#browsing-and-mounting-snapshots)
- [Checks and Verify](#checks-and-verify)
- [Alerts, email and Healthchecks.io](#alerts-email-and-healthchecksio)
- [Removing a backup](#removing-a-backup)
- [Metered networks](#metered-networks)
- [App updates](#app-updates)
- [Portability](#portability)
- [When the recommended lists change](#when-the-recommended-lists-change)
- [Language](#language)
- [Command line](#command-line)

## Saving changes

**Settings** has no Save button: each change is saved as you make it, and a
small **Saved** shows at the bottom right of the page, wherever it is
scrolled. If a change can't be saved, a red notice along the bottom says why
and stays until a change is saved.

The backup and destination editors save when you click **Save**. Closing one
with changes not saved (its X, **Cancel** or Escape) asks **Save your
changes?**: **Save** saves and closes, **Don't save** closes without them, and
**Keep editing** returns to the editor. Closing an editor you didn't change
doesn't ask.

## Destinations and cloud sign-in

Backspace backs up to a local folder, an external drive, a network share,
Dropbox, OneDrive Personal, Google Drive, or S3-compatible storage (Amazon S3,
Wasabi, Cloudflare R2, MinIO, Backblaze B2 through its S3 interface).

S3 storage is reached over https. For a server on your own network that has
no https (MinIO on a NAS, say), type `http://` before its address: Backspace
then warns that this connection isn't encrypted. Others on the network can see
and disturb it; they can't read your files when the destination has a storage
password. An address saved with `http://` before 1.26.0 keeps using https, as
it always did, until you save it again.

External drives are matched by volume name (the drive's name in Explorer),
whatever letter Windows gives them. Picking a folder on the drive fills in its
name. Add a drive letter as well only to require both. A drive without a name
is matched by its letter until you name it in File Explorer (right-click the
drive, then **Rename**) and type the same name in Backspace. A backup whose
drive isn't plugged in is skipped and says so; it doesn't fail.

The destination asks for the drive first (its name, and a letter only if you
want one), then the folder on it, which starts with the letter (`M:\`) or with
`\` when any letter will do. **Browse** refuses a folder on another drive than
the one named, or on another letter than the one set. Its suggested name shows
the drive as Windows does: `External - \Backup\Backspace (My Passport)`.

On a Mac and on Linux, drives have no letters: a drive is the folder named
after it where the system mounts it (`/Volumes` on a Mac; `/media`,
`/run/media` or `/mnt` on Linux). The destination asks for the drive's name
only, which picking a folder on it fills in, and Backspace finds the drive by
that name wherever it is mounted. While it isn't plugged in, its backups are
skipped and say so; nothing is written to a folder of that name on the
computer's own disk.

A destination folder may be inside a folder you back up (all of `D:\` to
`D:\Backups`): the backup leaves out what it stores there, and its log says so.
Your own files in that folder are backed up. A copy on the same drive is lost
with the drive, though: keep another one elsewhere.

Every password field has an eye that shows what you typed or pasted.

Backspace never starts a backup over on the wrong drive or network share. The
first backup to one runs when you start it (**Run now** or **Save & Run**);
until then, scheduled runs fail with "Waiting for you: … has not backed up to …
yet", naming the folder on the drive they found. After that, a run goes ahead only if the drive or share holds the backup. If
it doesn't (another drive with the same name, a replaced or erased NAS, or
the same drive erased), **Run now** asks: **Start a new backup here**, **Don't
use this drive** (or share), or **Not now**, and scheduled runs fail with
"Waiting for you" (so failure alerts reach you) until you answer. **Don't use this drive** leaves a
small hidden file named `.backspace.<backup ID>.declined` at the drive's or
share's root (beside the backup's folder when the share's root is read-only),
so it is skipped for that backup only, on any computer, without asking again;
other backups still use it. Choose **Run now** again, or delete the file, to
use it after all. On macOS and Linux, a network share that isn't mounted is an
ordinary folder on the computer's own disk: its backups wait and say that
nothing is mounted there, instead of filling the disk.

For cloud storage, choose **Connect** and approve your own account. Backspace
ships its application registrations, so you don't need to create one. Dropbox
and OneDrive use Backspace's own app folder. Google uses a private app-data
folder that is hidden from the Drive file list; browse and restore those
backups in Backspace. Your account tokens stay in your local encrypted vault.

Each cloud destination knows which account it is in. Connecting it to
**another** account (another Dropbox, Google or OneDrive account) says so
before you save: backups then start afresh in that account's folder, the
earlier ones stay in the other account, and Restore shows the new account's
backups. Connecting the **same** account again changes nothing: if its
backups have gone missing there, Backspace reports it rather than starting
an empty backup. Dropbox and Google destinations connected before 1.1.80
learn their account at their next backup.
See the [registration guide](OAUTH_REGISTRATION.md) for provider setup and
testing requirements.

### How long backups take

One measurement on a home connection (2 November 2026), backing up 10,000
files totalling 1 GiB, then again after rewriting a quarter of them, then once
more with nothing changed:

| Destination | First backup | 25% rewritten | Nothing changed |
|---|---|---|---|
| Local SSD | 14 s | 8 s | 7 s |
| Google Drive | 7 min 2 s | 2 min 32 s | 39 s |
| OneDrive | 9 min 45 s | 3 min 36 s | 1 min 28 s |
| Dropbox | 10 min 49 s | 4 min 51 s | 41 s |

The first backup to a cloud is mostly upload time, so your connection's upload
speed sets the pace; later backups send only what changed. A backup with
nothing new still has to list the cloud copy, which is why it takes tens of
seconds rather than the local disk's few. Treat these figures as a guide,
give or take 20%.

## Schedules, the tray icon and Quit

Backspace works like Dropbox and other sync apps. It starts when you sign in
and sits in the tray, and its schedules run while it does. You can turn this
off in **Settings → Startup and tray**.

The same place has **Older versions** in the right-click menu (Explorer shows it with Backspace's icon): in
Explorer on Windows, under Quick Actions in Finder on a Mac, and in GNOME
Files (under Scripts), Dolphin, Nemo and Caja on Linux. Right-click a file or
folder and Backspace lists its older versions, newest first: a file's versions
by when it was changed, with its size, versions that didn't change between
backups shown once; a folder's by backup. The newest version that differs from
the file you have is picked. Choose where it goes: **beside it** under a new
name with the version's date (for example "report (2026-12-05 14.02).docx", so
nothing is replaced), **in place** (after a confirmation), or **in another
folder** (with a number added if the name is taken). **Browse all files of
this backup** opens the full restore instead. An item no backup holds says so.

- **Without administrator access**, backups run on schedule while you are
  signed in and Backspace is in the tray. Before you sign in and after you
  sign out, nothing runs.
- **With administrator access**, Backspace's background service keeps the
  schedule. It starts with the computer, so backups also run before anyone
  signs in (on macOS and Linux too: see
  [On macOS and Linux](#on-macos-and-linux)). The tray icon appears when you sign in. Backups to an external drive
  run in the service too, whenever the drive is plugged in, and are skipped
  while it is not. Backups to a network share run in the service too: it
  runs as Windows itself, so it cannot use your mapped drive letters or the
  password Windows remembers for you, and signs in to the share with the user
  name and password saved with the destination. With access on, the
  destination editor requires them, **Run now** opens the destination to enter
  them when they are missing, and Settings → Administrator access names any
  share still without them. A share that can't be used keeps only its own part
  from running: while it is off or out of reach its backup, checks and cleanup
  wait for it, and without a user name and password (or with a refused one)
  that destination fails, saying what to enter. The backup's other
  destinations get their copy either way.

A backup runs daily, weekly or every few hours at the time you set, or on a
**Custom** schedule: **Every 3 days**, **every 2 weeks** or **every 5 hours**,
starting on the day you pick (today by default). Custom keeps a fixed
calendar, like the others: a run that started late, or caught up after the
computer was off, doesn't move the next ones. The first backup is the
exception: run on the day of its first time, before that time (made and run
at 16:00 for 20:00), it stands for that day's run. A daily, weekly, monthly
or custom backup then runs next on a later day, a custom one a full step
later; a backup every few hours keeps its times. Every few hours means day and
night: every 4 hours from 20:00 also runs at 00:00, 04:00, 08:00, 12:00 and
16:00.
The editor shows when it runs
next, for example "Next: Tonight 20:00 (Every 3 days)".

The tray icon's check mark means the backups ran successfully; a backup that
failed shows an exclamation mark, and one that hasn't completed a run yet a
grey dash. A backup that has never run has nothing to restore yet, so its
Mount, Restore files and Verify are greyed out.

**More** on a backup's card stays available while it backs up or runs a check.
**Edit backup settings** then shows its settings read-only, with a line saying
it is running and a **Stop the run** button; the window unlocks by itself once
the run has ended, so you can wait with it open. **Move up** and **Move down**
work as usual; only **Remove backup…** waits for the run to end. The other way
round, while a backup's settings are open for editing, nothing of that backup
starts: not its schedule, not the background service, not the tray or the
command line. A run that falls due waits, the window says so, and it starts
once you save or close the window, with the settings as you saved them. Other
backups keep their schedules meanwhile.

Closing the window keeps Backspace in the tray, so schedules keep running.
A click on the tray icon opens the window and brings it to the front. A
double-click does the same when the window is in the background, and puts it
away to the tray when it already has the focus (with an editor or a question
open over it, the windows are minimized instead, so nothing you typed is lost).
**Quit** from the tray menu stops Backspace completely, including the
background service: active work stops and nothing runs until you open
Backspace again, sign out or sign in again, or start Windows again (a
restart, or switching the computer on after **Shut down**, Fast Startup
included). With administrator access, backups then run on schedule even
while nobody is signed in. Sleep, waking, hibernation and locking or
unlocking the screen don't bring it back, and don't start anything you would
see in Task Manager. Scheduled backups don't run while Backspace is quit.

A failed run is red straight away. A skipped run (the drive not plugged in, no
network, on battery), one that such a condition stopped after part of it was
backed up, or one that never happened because the computer was off
or asleep or Backspace was quit, stays quiet for the backup's grace period
(**Edit → Schedule**, 7 days unless you change it, counted from its last backup,
or for a skipped run from **Reset**): the tile keeps showing the last backup in
green, its hover says what was skipped or missed and until when it stays quiet,
and neither a notification, the banner nor the tray warns. A scheduled time
that Backspace passes over because the backup ran shortly before it (less than
half its period: 12 hours for a daily backup), to every destination, was not missed. A check
falling due meanwhile is not flagged either, nor one that waits for the drive
while every check has passed (its hover says it waits). A check that could not
reach its destination at all (no network, a name that did not resolve) found
nothing about the backup: it is not a failure. A check of a network or cloud
destination runs again when the network changes, or a day later, as a waiting
cleanup does; a drive's, right after the next backup there. Once the period ends, the tile
turns orange and the notification says it was skipped, never that it failed.
A backup that has never stored anything is different: a day after it was made,
its tile turns orange ("Not backed up yet"), and the banner and the tray say it
needs attention, whatever its grace period, since nothing can be restored yet.

The **Last backup** line keeps to when and what: a run's duration, and the time
it waited for its turn, are on its hover, for a failed or skipped run too.
When a log explains the tile (a run with warnings, a failed run, a failed
check), **Retry** and **View logs** sit under its line, in the tile's colour.
View logs opens the run the line describes: the backup under Last backup, the
check under Backup health, even when another run came after it.
Retry under Last backup runs the backup again, as **Run now**; under Backup
health it runs the check that failed again, at once, with the same choices
(a restore check of all files compared with today's originals runs as that
again, not as the backup's sample check); a check the backup no longer has
runs once.

The **Backup health** hover starts with what the tile says: the check, its
result, when, and how long it took. Then what it found, then what to do (for a
failure: Retry, or View logs), then the latest result of each of the backup's
checks. A failed check stays red until a later check that passes covers at
least as much: the same check again, or a deeper one of its family (a data
check reads the structure too; a restore check of all files covers a sample).
Every check the backup runs on its schedule passing after it clears it too: a
check of every file you ran once by hand doesn't keep the backup red for good.
The hover then still mentions that earlier failure.
A check whose background worker stopped before it could report did not
finish: it is orange ("incomplete"), not a failure of the backup.

Backspace doesn't use Windows' Task Scheduler for backups. With administrator
access it registers one task there, "Backspace background service": a large
Windows upgrade removes the background service of a program kept in your own
folders, and this task puts it back. The task runs once each time Windows
starts, and ends at once when the service is there. Turning administrator
access off removes both. If you delete Backspace's folder without doing that,
Windows deletes the task by itself within 60 days. Between runs the background
service only waits for the next due time, so it uses no CPU while idle. The backup engine runs only
while needed. Backups, their cleanup and checks, listing, browsing and
restoring backups run restic (and rclone, for a cloud destination), which end
with them; nothing of the engine stays running in between.

After each backup (or on its own schedule, if the backup has one), the
cleanup removes the snapshots its keep policy no longer
keeps and deletes the stored data only they used. It also runs a full prune
after a backup that follows one cut short, and at least once a week, which
deletes data no snapshot uses, such as the first copy of what an interrupted
backup sent again. While it runs, the storage can't be used by another
operation: a backup that starts meanwhile, on this computer or another one,
waits for it, up to three hours. A cleanup with its own schedule whose drive
was not connected runs right after the next backup there.

### Many backups: the list

**Backups** shows a card for each backup. With many of them, choose **List**
beside **Add a backup**: one row each, with its last backup, health,
destination and next run, and buttons to run or stop it, restore its files and
edit it. **More**, or a right click, has the rest. Under **Health**, a green
tick and an age say when the last check passed. Backspace remembers the
choice. In a small window, health and destination leave the rows; when a check
failed or is overdue, or one runs, the row says so in place of a good last
backup.

A backup whose last destination was removed can't run: its row says **No
destination**, and it counts as Needs attention, also in the notice above the
cards.

- **Click a row** to open its card beneath it, with everything the card says
  and does. One is open at a time.
- **The counts above the list** (All, Failed, Needs attention, Running, Queued,
  Not run yet, No problems) show only those backups. A check that failed counts
  as Failed, one that is overdue as Needs attention. A failed backup that runs
  again counts as both Failed and Running until it ends. A backup you act on
  stays in view until you choose another count or search. In a small window,
  longer languages show some counts as their icons.
- **Click a column's title** to sort by it and to choose what it shows:
  - **Backup** has the search, which finds backups by name, destination or
    folder. `Ctrl+F` (`Cmd+F` on a Mac) opens it from anywhere on the page.
  - **Last backup** and **Health** filter by result and by age, for example
    those last made over 7 days ago.
  - **Destination** shows the backups of any of the destinations you pick.
  - **Next run** filters by when and how often: weekly, manual only.

  Each choice says how many backups it has with the other filters as they are.
  A title that filters is tinted, and **Clear filters** appears beside
  **Select**. In a small window, the filters of the two hidden columns are
  under **Backup** and **Last backup**. Click the chosen sorting again for your
  own order; Move up and Move down work in your own order.
- **Select** runs several at once: tick them, or **Select all shown**, then
  **Run now**. You can search and filter in between: what you ticked stays
  ticked, and the bar says how many of them aren't shown. If one needs its
  destination set up first, Backspace opens it; left undone, that backup says
  **Needs setup** and stays ticked. If some may not run now, for example on battery, Backspace asks
  once for all of them. Backups sharing a destination still take turns.
- **From the keyboard**, the arrow keys, Home and End go from row to row, Enter
  opens one, and the right arrow reaches its buttons.

### Retention policy (which old backups are kept)

The **Retention policy** box in the backup editor takes `n:m`
rules: for backups older than m days, keep one every n days; `0:m` deletes
backups older than m days; everything younger than the smallest m is kept.
`0:365 30:180 7:90 1:14` keeps every backup of the last 14 days, the last
backup of each day up to 90 days, of each week up to 180 days, of each month
up to 365 days, and nothing older. A single number N keeps the latest N
backups; an empty box keeps everything. The editor explains the rule as it
runs, under the box.

Backspace applies it with restic's keep-within options
(`--keep-within=14d --keep-within-daily=90d --keep-within-weekly=180d
--keep-within-monthly=365d` for the example). Two things to know:

- Ages count back from the **latest backup**, not from today. If backups
  stop, for a holiday or an unplugged drive, nothing more is deleted.
- Backspace keeps the last backup of each calendar day, week, month or year,
  rather than one every n days counted from the oldest. Over a year that is
  about the same number (a month band can hold one more or one fewer, as
  months have 28 to 31 days). An n other than 1, 7, 30 or 365
  uses the next shorter period (one every 10 days is kept as one per week),
  so it never keeps fewer than the rule asks; the editor says so.

A policy the editor refuses (two rules with the same age, a `0:m` rule that
is not the oldest, `0:0`) deletes nothing: the cleanup keeps every backup and
says why in the log.

Three more rules apply to every policy:

- **A backup that could not read every file never replaces a complete one.**
  While the latest backups ended with warnings (a file in use, a shadow copy
  Windows deleted), the cleanup also keeps the latest backup that read every
  file, whatever the policy says: one extra backup at most. Once a backup
  reads every file again, the policy applies as usual.
- **Neither does one of a folder that has become empty.** When a source is
  there but holds no file, and its backup before had some (its disk isn't
  connected, or the files were moved), the backup ends with a warning and
  the cleanup keeps the last backup that has the files, and the last one
  that read every file.
- **A folder removed from a backup loses its backups at the next run.** Its
  backups at each destination are removed by the next backup there (the
  storage is freed by the next cleanup). A folder re-added with another
  spelling of the same path (`D:\photos` for `D:\Photos` on Windows) is the
  same folder: its earlier backups join it at its next backup, and Restore
  lists them with it. After **Make this my computer**, the other computer's
  folders that aren't on this one are kept for a while first (see "On another
  computer").
  Removing a whole backup erases every copy it stored, and removing a
  destination (Destinations page) erases what its backups stored there, both
  after you type OK. Removing a destination from one backup (the trash button
  in its editor) asks whether to erase what that backup stored there (then
  type OK) or keep it. Only snapshots are removed, inside the backup's storage:
  never your files, and never other folders, even with the same name.

The log ends the cleanup with what it removed ("[cleanup] 2 old backups removed
· 1.3 GB freed in the storage"), and the backup’s **History** adds "1.3 GB
freed" to its run when something was freed. With what each backup added, it
shows why the storage doesn’t only grow.

**Edit → Schedule** opens with a summary of the backup's timing, one line each for its backups, its cleanup and each check (click one to open its tab), above three tabs: **Backups** (how often, the time and the conditions), **Cleanup** and **Checks**.

A backup has two conditions, in **Edit → Schedule → Backups → Conditions**. Each is a
wait and a stop: a run waits until it is met, stops if it no longer is, and
then runs again as soon as it is.

- **Run only while on AC power**: a run due on battery waits until the
  computer is plugged in; a run that is going stops if it stays on battery
  for a minute. A shorter switch (a loose plug, a dock, a power blip)
  doesn't stop it, and its log notes that it carried on.
- **Run only while on an unmetered connection**: the same for a metered
  connection (a phone's hotspot, a capped mobile plan). On macOS a hotspot,
  a cellular connection or Low Data Mode counts; on Linux the answer comes
  from NetworkManager (without it the box is greyed and says why). It concerns only the
  backup's cloud and network destinations (cloud, SFTP, S3, a network share):
  a destination on this computer (a folder or an external drive) never waits
  for the network. A network share reached through a VPN such as Tailscale
  over a metered connection counts as metered, the safe answer.

They apply to the backup, its cleanup and its checks. A check can have its
own instead: untick **Same conditions as the backup** in its entry.

A run you start yourself (**Run now**, **Verify**) while a condition isn't
met asks first, listing each one on its own: on battery, **Run on battery
anyway**; on a metered connection, **Use this metered connection anyway**.
What you tick is ignored until that run ends; nothing else is. What you leave
unticked holds the run back: **Run when ready** queues it, the card says
Queued, its hover "waiting for AC power since 14:02", and it starts by itself
once the condition is met. The queue is kept in Backspace.config, so it
survives closing the window and restarting Backspace or Windows; **Stop** on
the card cancels it. A backup with a drive and a cloud destination is backed
up to the drive now either way: only its cloud part waits for an unmetered
connection.

A run you started pauses if a condition you didn't ignore stops holding while
it runs: unplugged, it stops; on a metered connection, its cloud part waits.
Backspace says so in a notification: click it to continue anyway until the
run ends, or let it wait, and it runs again by itself once the condition is
met. A backup only sends what changed.

There is no setting for the internet. A backup with a destination on this
computer and one in the cloud backs up the local one on schedule, even when
the cloud can't be reached: offline for a week, the drive still gets each
day's backup. Its cloud part waits, and runs on its own as soon as the
network allows: when the connection comes back or stops being metered
(Windows tells Backspace at once). A network destination that can't be
reached although the network seems fine is tried again when the network
changes, or a day later, never in a loop. A backup whose destinations are all
in the cloud simply waits for the network. Checks work the same way: a
check of a backup with a local destination checks it, and its network
destinations wait: they are checked when the network changes, a day later, or
after the next backup there, whichever comes first.

A run missed while the computer was off, asleep or signed out happens once,
as soon as Backspace is running again. A backup never overlaps itself: if it
is still running when its next run is due, the next is skipped.

### Simultaneous backups

Backups that are due together, or that you start one after the other, run
together up to two limits, in **Settings › Simultaneous backups**:

- **Per destination** (1 by default): backups to the same
  destination share its connection, so with 1 they take turns and the first
  one isn't slowed down by the second.
- **In total** (2 by default): all destinations together, so
  the computer's disk isn't overloaded.

A backup that has to wait says **Queued** on its card instead of **Running**.
Hovering it shows why, for example "Queued: waiting for local_c (same
destination)" or "Queued: 2 backups already running". It starts as soon as its turn comes; **Stop** ends the wait. The time
running shown once it starts leaves out the time it waited, and so does the
finished run's duration ("in 10m 02s"); a wait of a minute or more is listed
apart ("waited 51m 46s"), and the card's hover says "waited 51m 46s for its
turn before that". A backup can also
wait briefly for "another backup's Windows snapshot": Windows makes one
snapshot at a time, and each backup that uses Windows snapshots waits for its
own rather than back up without one.

**Who goes first.** Backups waiting for the same destination start in the
order shown in **Backups**, whoever asked first ("Queued: waiting for local_c,
earlier in Backups (same destination)"). This holds for backups due at the
same time too: one that gets to the destination a few seconds earlier, while
another higher in the list is still preparing its Windows snapshot, lets that
one go first. It waits for it at most a minute and a half, so a backup busy
elsewhere doesn't hold the others back. A backup already running is never
interrupted. To change the order, use **More › Move up** or **Move down** on a
backup's card; until you do, backups are listed alphabetically. Sorting the list by a column
doesn't change this order. Restore and Activity list backups in the same order.

Backups run from the window to different destinations run together, up to
the limits. Two backups to the same destination take turns in the window even
when the per-destination limit allows more ("Queued: waiting for the backup
engine to finish another task on this destination"). With administrator
access, the background service runs each backup on its own, so those run
together too. Backups with several destinations take their turn for each
destination in order.

The limits apply to backups run from the window, scheduled backups and, with
administrator access, backups the background service runs, together. Cleanup
and checks of a destination always run alone on it, whatever the limits: a
backup reaching its cleanup waits for the other backups on that destination
to finish ("Queued: waiting for local_d (same destination) before cleanup and
checks"). Backups go first: while a backup waits for a destination, no cleanup
or check starts there, and a running check gives way. It stops, says "paused
for local_d's backup", waits its turn ("Queued: waiting for local_d to back up
first"), and runs again from the start right after the backup; it is not
recorded as failed or stopped. Backups go first only once, so a backup that
runs back to back, or a daily backup with a check longer than a day, can't
push a check back forever: a cleanup or check lets the backups already
running or waiting go first, then holds its place, and a backup arriving after
it waits for it ("Queued: waiting for local_c's data check to finish first"), even
when **Simultaneous backups** would let it start. A
check that has given way once is not interrupted again. A cleanup already running is not interrupted,
since stopping one halfway would waste its slowest part. Two checks of one
destination never run at the same time either: each waits for the other.
Restore checks are checks too, scheduled or started with **Verify**: they also
run alone on their destination, so two restore checks of one destination take
turns. Only restoring your files is never held back: it only reads, so it can
run while a backup does. A check or a scheduled cleanup that finds the
repository in use by such a restore (or by another computer) waits for it, trying again each minute for up to three
hours, and says "Waiting: another operation is using the repository"; it no
longer fails. With more than one backup
per destination, a new backup's first moments (while the engine prepares the
storage) are still taken one backup at a time.

While a backup runs on mains power, the computer doesn't go to sleep by
itself (on Windows a power request, which **powercfg /requests** lists as
"Backspace is running a backup"; on macOS `caffeinate`; on Linux systemd's
idle inhibitor, where `systemd-inhibit` is installed). Only the sleep that
comes when the computer is idle is held off: closing the lid, the power button
or choosing Sleep still put it to sleep at once. On battery nothing is held, and
unplugging lets it sleep again within a minute. Backspace never holds back
restarts, including those Windows Update schedules. When the computer sleeps or hibernates (on Windows, macOS or Linux), a backup pauses and
carries on when it wakes. Windows' Modern Standby, the sleep of most recent
laptops, counts too: Backspace reads its periods from Windows' own record
when an attempt has lasted more than two minutes. If its connection broke meanwhile, it waits for the
network to come back (up to 15 minutes) and goes on, without counting a
failure; the time asleep doesn't count toward a scheduled run's time limit
either. When the connection to the destination fails for about 20 minutes
during a backup, restic stops it to keep the storage safe (it can no longer
renew its lock there); Backspace waits 5 minutes and tries again, up to three
times, then reports the run as failed with that reason. The cleanup after a
backup (removing the backups its keep rules no longer keep) is tried again too
when the destination's service answers with an error of its own (such as
Google Drive's "500 Internal Server Error"): after 30 seconds, 2 minutes and
10 minutes. If it still can't reach the destination, or the computer has no
network, the backup still ends well, since what it saved is stored: the
cleanup waits, and the log says so ("The cleanup waits: … could not be
reached"). It runs on its own once the network comes back, or a day later, or
with the next backup, whichever comes first; the destination keeps its older
backups meanwhile. Only a cleanup that has waited longer than the backup's
quiet period for skipped runs (or at once, without one) is reported as a
warning. Errors waiting can't fix, such as a wrong password, a missing
storage or a full disk, are reported at once. A backup cut short instead (by a restart, Windows shutting down, a
power loss, a crash, an update of Backspace or Quit) starts again by itself
when Backspace runs again, even with "Run missed backups as soon as possible" off. What it had
already stored is reused, except what it sent in its last few minutes: the
engine records what it stored every 10 minutes, so that part is sent again, and
the cleanup after the next backup deletes the first copy. Its history says "Interrupted", and you get no
notification, since there is nothing to do. This applies to scheduled
backups, to backups started with **Run now** (from the window, or by the
background service), and with administrator access to `Backspace --run` from the
command line as well. A backup with automatic backups off (or snoozed) that
you started is resumed too, as a run you queued: it starts once Backspace
opens and its conditions allow. A resume stopped by Windows or an update
resumes again; one ended by a crash or a power loss doesn't, so a backup
that brings the computer down doesn't start at every launch: the next
scheduled time is the next try (or, with automatic backups off, your next
Run now), and you are notified. **Stop** ends a backup
without resuming it. A backup of several sources goes on where it stopped: a source it had
finished isn't backed up again, until the backup's next scheduled
time (or a day later with automatic backups off); its history says "Already
backed up at 22:14 by the run cut short".

On macOS and Linux, Backspace starts as a login item and keeps the schedule
the same way while you are logged in, or its background service runs it
([On macOS and Linux](#on-macos-and-linux)).

## Administrator access and files in use

New backups use Windows snapshots (VSS) by default. VSS includes files other
programs have open and captures everything at one point in time.

VSS needs Backspace's administrator access. Creating a backup includes
**Allow administrator access**, ticked by default; Windows asks you to approve
it when you save, before the first run (a standard account enters an
administrator's password). That installs Backspace's background service, one
per Windows account. It runs as Windows itself, from the portable
`Backspace.exe` wherever you keep it, so there is no second copy, and Backspace
changes no file or folder permission anywhere. Its working files stay in
`Backspace.config\service`. Like other backup programs it uses Windows' backup
rights, so it reads every file you choose whatever its permissions. Network
drives can't hold Backspace for this. You can turn access on in Settings before
creating any backup; backups added later run in the service too.

Because the service runs `Backspace.exe` as Windows itself, anyone who can
replace that file can run programs with full control of this computer. Keep
Backspace in a folder only you (or administrators) can change, as your user
profile and Dropbox folder are. For the same reason, an update is trusted on
GitHub's own checksum and a secure connection: `Backspace.exe` is not
code-signed, so someone who took over the project's GitHub releases could
publish an update the service would then run.

With access on, **Run now** (and saving with "run after save") goes through the
same service and includes files in use without another prompt. This includes
backups with automatic backups off: they get the same snapshot, but still run
only when you ask. With access on, no backup runs in the window: one the
service can't run fails with the reason instead of running without a
snapshot (a network share without its user name and password, for example). Adding, editing or removing a backup asks
nothing either: the service reads your saved settings within a minute. Updating
Backspace asks nothing too: the service stops while `Backspace.exe` is
replaced and starts again. **Settings → Administrator access** keeps **Remove
access**, which asks Windows once and removes it. The service's history stays
in Backspace.

The service reads the same saved passwords as the app (see **Saved passwords**
below). When you set it up, and whenever you open Backspace afterwards, the app
gives it this computer's key to them; nothing is copied. If it has no key yet
(for example, right after you started over with new saved passwords), its
backups fail with "Open Backspace on this computer and enter your password once."
Opening Backspace does that.

Without access, a backup runs without VSS and says so; no Windows prompt
appears per run. An orange **Files that are open may be skipped** badge at the
bottom of the sidebar explains why and how to fix it.

Turning snapshots off for a backup requires acknowledging the risk of missing
or inconsistent files, and the sidebar shows **Limited protection** until they
are back on. NAS folders and filesystems that VSS doesn't support may need
this exception. Backspace never reads the files without the snapshot a backup
asks for. If Windows deletes it while the backup reads it, or can't make
one, because its storage could not keep up with a busy disk, Backspace
stops reading and backs up again from a new snapshot a minute later, as
often as needed until the backup's next scheduled time; nothing is shown
unless it never succeeds. If Windows has no room for snapshots, the backup
is skipped at once and says to free space on the drive or give shadow
copies more room (System Protection, Configure, Max Usage).

Backups the background service runs share shadow copies: one made in the
last 5 minutes is read by every backup of that drive that starts meanwhile,
so three backups scheduled at the same time make one shadow copy instead of
three (each one briefly holds writes to the drive). The backup is dated when
the shadow copy was made, and the run's log says whether it made the copy or
shared one. Backups run from the window without the background service take
their own shadow copy each. On macOS and Linux, backups share the snapshot
helper's snapshots of a filesystem in the same way.

Access to network shares and encrypted source files depends on the account
that runs the backup. See
[unattended Windows access](GOTCHAS.md#unattended-windows-access).

### On macOS and Linux

**Settings → Administrator access** sets up the same background service:
**Allow administrator access** asks for your password once (macOS's own
prompt; on Linux, the system's, through polkit). It runs the portable
Backspace itself, from wherever you keep it, as your own account, with the
settings beside it: nothing is copied. From then on your scheduled backups run
whether or not you are signed in or Backspace is open, and the window leaves
the schedules to it.

- **Linux:** a systemd service that starts with the computer. It may read
  every file, whatever its permissions, as Windows' backup rights do.
- **macOS:** a launch daemon that starts with the Mac. macOS keeps
  Documents, Desktop, Mail and other protected folders from it until you give
  Backspace **Full Disk Access** (System Settings → Privacy & Security).

Quit pauses it for your sign-in session, as on Windows; logging out,
restarting or opening Backspace resumes it. Changing your backups asks nothing:
it reads the saved settings. After Backspace updates itself, the service
restarts on the new version between runs. **Remove access** asks for your
password once and removes it; **Remove Backspace from this computer** removes
it too.

Its runs appear in the history when they end; the window doesn't show their
progress while they run.

**Snapshots of open files.** The same password also sets up a small helper
that runs as root beside the service. When a backup starts, it takes a
read-only snapshot of the source's disk, and the backup reads the files from
it: a file that changes while the backup runs is saved whole, as it was when
the backup started. The backup keeps the files' own paths, and the snapshot is
deleted when the backup ends. The backup's **Use APFS snapshots** (macOS) or
**Use snapshots (btrfs, ZFS, LVM, blksnap)** (Linux) option, on by default, turns this on.

- **macOS:** an APFS snapshot of the volume, like Time Machine's local
  snapshots. Every Mac disk formatted APFS has them; other disks (exFAT, for
  example) are read as they are.
- **Linux:** a btrfs snapshot (Fedora's and openSUSE's default), a ZFS
  snapshot (Ubuntu's ZFS install, Proxmox, NixOS) or an LVM snapshot (ext4 or
  xfs on LVM, with some space left unallocated in the volume group). ext4 and
  xfs without LVM, Ubuntu's and Debian's default, have no snapshots of their
  own: where a backup's source is on one, **Settings → Administrator access**
  offers **Install snapshot support**, which installs Veeam's open-source
  blksnap module (the one Veeam's own backup agent uses) through your package
  manager after one password prompt. With Secure Boot on, restart once and
  approve the module's key in the blue screen, with the password Settings
  shows. Until then, those files are read as they are.

The backup's log says which it was. Without administrator access, a backup
whose disk has snapshots ends with a warning that names the fix.

## Filters

**Picking folders.** **Change sources…** (**Add sources…** while there
are none) opens the folder tree with the backup's sources ticked: tick or
untick drives and folders there, or folders inside a source, to change them.
A ticked drive or folder is one
source with everything in it, including folders created later. Untick a
folder inside it to leave just that folder out: Backspace writes one rule for
it, from its drive letter (`C:/Windows/`), in a block of its own at the end
of the filters (`# === Folders unticked in the folder list — start ===`), so
no other rule can bring it back in. The source then says **Except …** under
its size. A folder ticked again inside an unticked one leaves out only the
folders still unticked beside it. Folders you tick one by one, with nothing
ticked above them, are separate sources: a folder created later beside them
is not backed up. Removing a source removes its rules. One click ticks or
unticks a box; the dash (partly ticked) only shows that something inside is
unticked. Unticking every folder inside a ticked one, even its only folder,
leaves it partly ticked: its own files and folders created later are still
backed up. Untick the folder itself to leave it out.

A backup's filters are a restic exclude file, and Backspace hands that text to
restic as it is: `restic backup --iexclude-file` on Windows (upper and lower
case don't matter) and `--exclude-file` on macOS and Linux. Nothing is
rewritten on the way, so the same file gives the same backup with restic
alone. **Filters → Advanced → Rules** shows the text across the whole window;
**Left out**, the tab beside it, lists what the rules leave out before you run
(see [What these rules leave out](#what-these-rules-leave-out)).

How restic reads the rules, one per line (`#` starts a comment):

- A rule is matched against the full path. On Windows that path starts with
  its drive (`C:/Users/me/…`), so `?:/` means the top of any drive:
  `?:/Users/*/AppData/Local/Temp/` is each profile's Temp folder and nothing
  deeper down. A rule starting with a plain `/` matches nothing on Windows. On
  macOS and Linux `/` is the top of the file system: write the full path
  (`/home/*/.cache/`).
- A rule without `?:/` or `/` matches at any depth, including the backed-up
  folder itself and the folders above it: `node_modules/` anywhere.
- `*` matches within one name, `**` any number of folders, and a rule also
  covers everything inside what it matches. A trailing `/` changes nothing for
  restic: `Cache/` also leaves out a file named Cache.
- `$NAME` is an environment variable, so a literal `$` is written `$$`
  (`?:/$$RECYCLE.BIN/`). Written `?:/$WinREAgent/`, an unset variable would
  leave `?://`: the whole drive.

A rule starting with `!` is an exception, and the last rule that matches a
path decides. The engine never goes into a folder it excludes, so an
exception below a folder excluded whole keeps nothing: `cache/` then
`!cache/keep/` backs up nothing from `cache`. Exclude the folder's contents
instead (`cache/*` then `!cache/keep/`). **Filters → Advanced** warns about
such an exception and shows the fix, and about a rule restic can't read (such
as an unclosed `[`): restic refuses the whole list, so the backup would stop.

The engine checks every rule against every file and folder it looks at. With
hundreds of rules that used to take most of a large backup's time; on Windows,
Backspace's build of the engine skips a rule at once when a path can't match it,
which makes this about 5 times faster.

**Filters → Recommended** groups the suggested exclusions in three groups you
tick or untick: **Essentials** (first, ticked for every new backup), **Windows
system files** and **App caches and temporary files**, then the cloud-synced
folders. There is no separate Apply: ticking or unticking a group changes the
backup's rules at once, and the window's **Save** keeps the change, as on
every other tab (**Cancel** leaves the backup as it was). Beside each group a
label says where it stands:

- **In place** (green check): the saved backup already has this group;
  nothing to do.
- **Will be added when you save**, **Will be removed when you save** or
  **Will change when you save** (amber): the tick, or a suggestion you used,
  differs from what is saved.
- **Off: these files are backed up**: unticked, and saved that way.

A line at the top of the page says **Saved** (green) when the page is what the
backup uses, or **Not saved yet** (amber) when something waits for Save; the
same "Filter changes not saved yet" note stands beside the Save button
whichever tab is open. Under each group, **Its N rules** opens the exact lines
it puts in this backup's filters (for an unticked group, **Its N rules, if
ticked**). A group with no rule that fits the backup's folders says
**Nothing to leave out in this backup's folders** instead. A tick rewrites only
its group's part of the recommended block, below your own rules, with the
group's rules from the top of the drive first, then those that match at any
depth, each sorted by path; the other groups, and any rule you wrote into the
block, stay as they are. **Estimate savings** reads the backup's folders and
says how much the ticked recommendations leave out of them; **Filters →
Advanced → Left out** shows what all the rules leave out, your own included.

### Folders marked as caches

Some apps (package managers, machine learning tools, build tools) put a file
named `CACHEDIR.TAG` in their cache folders, to tell backup programs that they
can be left out. With **App caches and temporary files** ticked, everything in
such a folder is left out except that file. The group's list shows this first,
as a **special rule**, because it isn't a pattern: an exception starting with
`!` can't bring such a folder back. To back these folders up, untick the group.
The sizes, the savings, the progress and **Left out** all follow the box.

Up to version 1.28.8 these folders were left out of every backup, whatever was
ticked. A backup without the group now includes them, so its next run can be
larger.

### What these rules leave out

**Filters → Advanced → Left out** shows nothing until you click **Run**. It
then reads the backup's folders with the rules as they are on the Rules tab,
the way the backup reads them (the same matching as restic: full paths, the
last matching rule decides, an excluded folder is never looked inside), with a
progress line; **Stop** ends it. The result:

- One row per topmost item left out, largest first: a folder once, with how
  many files it holds and their size, never its contents; a file alone only
  when its folder is kept. Each row names the rule responsible (the last one
  that matched). Click the rule to see it selected on the **Rules** tab.
- Items of one folder left out by the same rule share a row: a rule such as
  `?:/Users/*/Dropbox/*` leaves out what Dropbox holds but keeps the folder
  itself, so the row reads "Dropbox\…: 14 folders and 3 files inside, the
  folder itself kept". **Show** lists them one by one, each with Keep this.
  Folders like that gather in turn: with `?:/Program Files*/*/*`, Program
  Files is one row ("What 80 folders inside hold, those folders kept") and
  Program Files (x86) another. Rows share a row only where the rule takes any
  name at that level (a lone `*`); `*.tmp` or `Program Files*` name what they
  take, so their matches stay one row each.
- A total ("5 items (16 files), 5.3 MB left out") and a search box for paths
  and rules. There is no cap: folders are collapsed, so even a whole drive
  gives a short list.
- **By rule** groups the same result per rule, with what each leaves out.
  **Delete**, beside a rule's size (and beside each rule that matches nothing),
  deletes that rule from the backup's rules;
  Save keeps it, and **Run** again shows what is left out then.
- **Keep this** adds an exception (`!` and the item's full path) at the end of
  the rules, so the backup keeps it whatever rule left it out. Like any edit,
  Save keeps it.
- While the rules differ from the saved ones, a run compares the two: rows
  your edits newly leave out are marked **New with your edits**, and **Back in
  the backup with your edits** lists what the saved rules leave out and the
  edited ones keep.
- **Rules that match nothing here** lists your rules that leave nothing out of
  these folders; a rule starting with `/` on Windows says why it never can.
  Recommended rules that match nothing today are counted in one line.
- Folders that couldn't be read are listed apart, and online-only files that
  the backup skips are counted apart. Links are never followed.

When the rules change after a run, an amber line says so; run it again.

In Easy mode the same lists are one box, **Skip junk for me**: ticked, the
backup gets the Essentials, the app caches and Windows' own files, plus the
cloud-synced folders inside it; unticked, the recommended block is removed
and only your own rules stay.

Recommended rules start at the top of the drive (`?:/Windows/`,
`?:/Users/*/AppData/**/Cache/`), so a folder you made deeper down, such as an
old PC's copied profile, is never matched. Rules useful wherever they are
(`node_modules/`, `__pycache__/`, `*.tmp`, `*.temp`, `.DS_Store`, thumbnail
caches) match at any depth. Only cloud-synced folders inside the backup's
folders are offered, and only rules that can match there: a backup of
C:\Users\me gets the profile rules, a backup of a Dropbox folder is not offered
the Windows folder or the profiles' AppData rules, and no rule is offered that
would leave out a whole backed-up folder. A ticked group writes only its rules
that can match in the backup's folders, and takes the others when a folder
they fit is added (by itself in Easy mode, offered on the card in Advanced).
A rule left out could never have matched a file there. The rules that match
at any depth always apply: in a folder like Documents, **Windows system
files** leaves out only `thumbs.db` and `IconCache.db` (Windows' thumbnail
and icon caches) and folders named `Temporary Internet Files`.

Recommendations only name things that can be rebuilt or downloaded again:
app and browser caches (including INetCache and WebCache, Edge and Explorer's
locked history database), Windows' own temp folder for each account, the TEMP
and Logs folders at the top of a drive, `.tmp` and
`.temp` files, package caches (npm, NuGet, Gradle, pip, Go), thumbnail caches,
`node_modules`, and, in the Windows group, the Windows folder, Windows.old, the
Recycle Bin and installer folders. Folders named temp or tmp elsewhere,
`.dump` and `.dmp` files, apps' Logs folders, Store apps' LocalCache and the
registry files are not recommended: they can hold someone's own work or
settings. On macOS and Linux the profile rules start at `/home/*/` or
`/Users/*/`, and the Windows ones are not offered.

## Files kept only in the cloud

Dropbox, OneDrive and Google Drive can keep a file "online-only": it appears in
the folder, but its content stays in the cloud until you open it (iCloud Drive
too, on a Mac). On Windows and macOS, **Skip cloud-only placeholders** (on by
default, in the backup's options) leaves those files out of the backup without
opening them, so nothing is downloaded. Backspace recognises them by the marks
the system puts on such a file: on Windows a placeholder marked offline, or
downloaded when opened or read; on macOS a "dataless" file of a cloud app
(File Provider). Linux cloud apps don't make such files, so the option isn't
shown there. An
ordinary file that some program merely marked offline is backed up: its
content is on this computer. Online-only files are not errors and do
not turn the backup into a warning; the run's log and the **Last backup** hover
say how many were left out ("8,335 online-only files skipped"), and **Left out**
says so too. The log names them: up to five on that line, and every one with
**Verbose**. A file that is skipped this way cannot be restored
from this backup. Make it available offline in the cloud app if you want it
backed up.

With the option off, Backspace reads online-only files as before: the cloud
app may download them and keep them on this computer, and some placeholders
cannot be read at all and are reported as errors.

## Sizes and logs

Before a backup's first run, each source on its card shows the size of what
that backup will hold ("~812 GB", "~" for an estimate): its exclusion rules are applied, and
excluded folders aren't even read. Files kept only in the cloud (Dropbox,
OneDrive or Google Drive placeholders) aren't counted: they aren't on the
computer, and backups skip them (see
[Files kept only in the cloud](#files-kept-only-in-the-cloud)). Hover the size
for how it was measured.
Backspace reads several folders at once, without opening each file. A
source too big to read within three minutes shows what was read with "+"
("812+ GB");
a whole drive with no exclusion rules shows the space used on the drive
instead. After a backup runs, the card shows the size that backup read. With
administrator access on, the background service does the counting, with the
rights of its backups, and its backups reuse that count to show their
percentage from the start: a folder isn't counted twice. A count is reused for
at most 10 minutes; after that the folder is counted again, which takes seconds.

Some folders can't be opened from your account, such as another account's
profile. With administrator access on, backups include them and the size
counts them. Without it, backups leave them out, and so does the size; the
settings window then says how many folders won't be backed up, naming one.

The **Essentials** group holds only what no restore can use, and a folder
counted before its backup exists leaves it out too: the page, swap and
hibernation files (pagefile.sys, swapfile.sys, hiberfil.sys, DumpStack.log.tmp),
System Volume Information (shadow copies and restore points), the Recycle Bin,
the temporary folders of Windows Update, upgrades, resets and installers
(Config.Msi, $WinREAgent, $GetCurrent, $SysReset, $Windows.~BT, $Windows.~WS,
Windows10Upgrade, OneDriveTemp), the previous installation an upgrade leaves
(Windows.old), PerfLogs, the boot files at the top of the drive (bootmgr,
BOOTNXT, BOOTSECT.BAK, the Boot folder), Windows' container and Sandbox images
(ProgramData\Microsoft\Windows\Containers, a copy of Windows that Windows
rebuilds), and in every profile Windows' app shortcuts
(AppData\Local\Microsoft\WindowsApps). Those images and shortcuts are links the
engine can't store: with the Essentials unticked, each one is an error and a
backup of a drive or a profile ends as a warning. The Windows folder and the registry hives are
in other groups or not recommended at all, and the Recovery folder is never
excluded: a manufacturer may keep recovery files there. Before 9 November
2026 these files were a separate block at the end of every backup's rules
that couldn't be unticked; Backspace moved its rules into the Essentials
group of each saved backup when it first started, leaving out the same files.

After a backup, its card's **Last backup** says when and how much was
uploaded, for example **15m ago · 27.4 MB uploaded** (with the number of
warnings, if any; a failed or skipped backup says why). Under 1 MB it counts
files instead, for example **3h ago · no changes** or **2 files changed**.
A backup or check you stop yourself does not change the colour: the line says
**Stopped by you · 3m ago** with a stop sign, and the last completed one
is under it with its own mark. Hovering it shows when
it finished, how long it took, and how many files were new, changed and
deleted; **Activity** lists them too. While a backup or a check runs, the
card's **Activity** starts with it ("Running") and **Open live log**, which
opens Activity & logs on its live output.

While a backup runs, its card says **Running** with a turning icon and the
time the run has taken so far, for example **Running · 12m** (counted from
the run's start, for a backup run by the background service too, without the
time it spent queued: see [Simultaneous backups](#simultaneous-backups)). Each source
and the strip below show the percentage, and the line under the strip says
what is done, in the order it happens, the same for one source as for several:
the files checked, the size read, the upload's speed while new data is sent,
and the time left, for example "88,211 of ~109,320 files checked · 30 of
~178 GB · 5.7 MB/s · 40m left". A time left is an estimate, shown without
"about". Hovering it shows everything, one item per line, the new data
uploaded ("2.6 GB of new data uploaded, 5.7 MB/s") too. The totals, marked "~", are Backspace's own listing
of the source with the backup's rules, made as the backup starts (seconds for
a whole drive). The engine doesn't count the source itself: its separate
counting pass looked every file up a second time and took as long as the backup
walk. Until the listing is done, the size is the last backup's, the percentage
is of that size, and no time left is shown.
The speed is of the data actually sent to the storage, over the last half
minute, and shows whenever new data is being sent, however slowly. Files that
need nothing sent (unchanged, or already stored) are checked quickly and don't
count, nor does the engine's own bookkeeping (its folder lists and index), so
while the engine reads files the storage already holds, the amount sent hardly
grows and no speed is shown. That
happens when a backup starts again after an interruption, or has no earlier
backup to compare with: the engine reads every file to find what the storage
already holds. On a first backup the time left follows the pace of the last
half hour: everything is read in full, and folders of small files are read
much more slowly than folders of large ones, so a shorter pace swung the
estimate from hours to days within minutes. A first backup that was
interrupted first reads again what it had stored, at the disk's pace and
without upload: that is how the engine confirms what the storage already
holds, so it never sends it twice. The hover and the run's log say
"confirming what the interrupted attempt already uploaded, without sending it
again" (the card's line stays short), and its time left counts that part at the disk's pace and the rest at the pace of
new data the earlier attempt measured (Backspace notes how far each attempt
read). Without that note, no time left is shown until new data is sent. On later backups it follows the
pace of the last five minutes, or of the last minute when that is slower: the engine can't tell which of the
remaining files are new, so a large changed file lengthens the estimate, and
it shortens again when the pace picks up. The time shown eases towards each new
estimate over about two minutes, so a burst of small files or one large file
no longer swings it from hours to days and back. Once the source is listed,
its size next to the folder is the size counted by this run. A backup of
several folders or drives backs them up one after the other. Each source's
own percentage is beside it, so the one in progress is the one not yet at
100%; the line under the bar is the whole backup's: the files and the size
done of all the sources, the upload's speed while data is sent, and the time
left for all of them, for example "321,000 of ~458,000 files backed up · 264
of ~768 GB · 5.1 MB/s · 1d 4h left". The files show once every source's
count is known (counted as the backup starts, like the sizes). That time left
is the running source's own estimate plus the sources still to come at the
pace of new data over the last half hour; once only one source is left, it is
that source's own. The bar's percentage weighs
each source by its size (the last backup's, or the estimate; on a first backup,
counted as it starts, usually in seconds). The bar never goes back, except
when a size becomes known or is corrected: then it shows the true share at
once. Hovering the bar
shows the source's own files, sizes and time left too. Only progress counts
towards the bar: a file whose name has a percentage in it ("100%_Opaque.myb")
no longer moves it.

**After a first backup, the progress follows the changes.** Once a backup has
succeeded, Backspace keeps a list of the source's files with their size and
date (in `%LOCALAPPDATA%\Backspace\change-lists`; a cache it rebuilds when
missing). At the start of the next backup it lists the source again (seconds)
and compares: a file whose size or date differs is one the engine will read,
as the engine itself decides. The line then reads, for example, "504,701 of 601,922 files checked ·
3.1 of ~9.0 GB of changes backed up · 3.8 MB/s · 25m left" (or "no changed
files" when nothing changed); the hover adds the size (190 GB) and "881 MB of
new data uploaded, 3.8 MB/s". The percentage and the time left are of
the work: checking the unchanged files counts for a small part, reading and
sending the changes for the rest, each at the pace this backup measures (the
last backup's pace is the first guess). The engine names each file as it
finishes it, so the changes backed up are counted from those and from what it
has read of the files it is on; they never go back. Folders marked as caches,
when the backup [leaves them out](#folders-marked-as-caches), and files it could
not read don't count. So a backup no longer races to 99% on
unchanged files and then waits; the size next to the source stays the
source's. The new data uploaded is usually much less than the changed files
backed up: only data the backup doesn't already hold is uploaded, compressed,
as hovering the line recalls. Without the list (a first
backup, or a list made for another snapshot), progress is shown as above.

The **Run** picker lists a backup's runs, newest first. Each reads as what it
was (Backup, Data check (1 GiB sample), Restore check, Cleanup), when ("Today
14:38"), a coloured pill with how it ended and how long it took, and one line
of detail; hover it for the whole summary. A run going on now has a blue dot
and "Running". A restore check is listed once, as its check. A run of the
background service, picked while it runs, shows that run's own output, and the
header names it ("local_d · Restore check … (2 of 2)"). **Open live log** in a
backup's Activity picks its running run, even while Activity & logs showed
another backup. While you read the newest run or the live output, a run that
ends is picked as it ends; a run you opened from Activity or picked further
down the list stays shown, and the new one is listed above it.

Each check and cleanup keeps a log: where it starts, its steps with their
progress (a line at each step and each further tenth), what it met (a lock
left by an operation that no longer runs is a warning: Backspace removes such
locks, never one in use, and tries again), and how it ended, last. A restore
check's log says what it picks and restores; the list of every file checked
shows with **Verbose**, its result after it. Checks run before version 1.1.40
kept no log: picking one shows what it recorded. restic's own lines are shown
without their UTC time; the line's local time is in the **Timestamps** column.

**Activity & logs** shows each run as phases. A backup opens with what it
starts from: the previous backup to that destination (date and snapshot), the
number of exclusion rules, and whether a shadow copy is used. Progress follows
every 10 seconds (percent, bytes and files done, data sent and its speed,
and an estimate of the time left once the files are counted); with **Verbose**,
each new or changed file is named as it is backed up ("New · C:\Users\…\model.gguf ·
6.1 GB"), the first 100,000 of a run. Then a closing recap: files checked, new, changed and
unchanged, data added to the storage, duration and the snapshot made.
Lines are coloured by what they are: setup lines dim, progress lines muted
with their percentage bright, warnings and retries amber, errors red, and the recap and
summaries (online-only files skipped, what a cleanup removed) in the accent
colour (also semibold, so it stands out whatever the accent); file paths are
a shade brighter. Where a backup, a check, a cleanup or a restore
starts, a thin rule and a bold header ("local_c · backup · 20:00", where it
ran on the right) keep several runs apart, and the header's **Copy**
copies just that part. Tick **Timestamps** to show the time each line was
written in a narrow column on the left; Backspace remembers the choice (logs
written by earlier versions did not record times, so their column stays
empty). Drag over lines to select them (dragging past the edge scrolls on),
or press Ctrl+A, then Ctrl+C to copy them; Escape clears the selection.
**Copy** in the console's header copies the whole log as shown.
**Open log file** opens a saved run's log in your text editor. A failed run
lists its errors above its log: click one to scroll to its line. Long logs
scroll smoothly, since only the lines on screen are drawn.
A file or folder the engine couldn't read is one amber line in plain words,
for example **Couldn't read C:\Users\me\Searches: the shadow copy it was
read from was gone (Windows deleted it during the backup)** or **…: another
program has it open**, and the run's result says how many there were, with
the first one and why. The engine's own record of each (JSON, with Windows'
exact error) shows with **Verbose**.

Long lines wrap. Tick **Verbose** to also show the engine's debug lines,
the engine's own records of files it couldn't read and how it ended,
and status polls, and the run log's own bookkeeping (the fields the header
already sums up, the attempt count, the end time in UTC). Run logs always record every line, so ticking it shows the
details of past runs too. It is the same setting as **Settings → Logs &
diagnostics → Show verbose diagnostic logs**, which also makes Backspace's own
app log record debug lines from then on. While Verbose is on, each backup
also names every file it added or changed, with its full path, as it backs
it up, then, compared with the previous backup, the files it removed. The
removed files are read from the two snapshots right after the backup, so
that adds a little time, and only Verbose shows it. Past 100,000 new or
changed files in one run, the full list comes after the backup instead. **Clear view** appears on the live
view only; a saved run's log can't be cleared.

A backup's **History** lists its runs, each backup with what it added
("14,145 new · 239 changed · 12 GB added · 1.3 GB freed", the last part
only when its cleanup freed space); a cleanup on its own schedule lists what
it removed and freed. It keeps a year of runs: **Settings → Logs & diagnostics
→ Keep run history for** sets how many days (30 days to 10 years). A run's full
log goes sooner, after **Keep logs for**. However old they are, the latest run
of each kind, the latest complete backup and each check's latest pass stay.
**Files added** shows those files
without Verbose: a map of the folders they are in, each box sized by the bytes
of its new and changed files, like WinDirStat, and the largest files. Click a
folder to open it; **Up** goes back. It compares the backup's snapshot with
the one before, by size and date, reading only their file lists (cached on
this computer), so it works as long as both snapshots are kept. Sizes are of
the files; the storage received less where parts were already stored.
To stop backing up a folder you opened there (a build output, a cache), click
**Exclude this folder** beside its path. Backspace shows the rule it will add
to the backup's own filter rules, written from its drive
(`C:/Users/you/Projects/app/bin/`), and how much the folder holds now. Confirm
with **Exclude from next backups**: the rule goes at the end of the backup's
custom rules, the settings are saved (the background service uses them too),
and the path shows **Excluded from the next backup** with **Undo**, which takes
that rule out again. Backups already made keep the folder, so it can still be
restored from them. A folder an existing rule already leaves out says so
instead, and when an exception (`!` rule) further down would keep the folder
in, Backspace names it and adds nothing. The backed-up folders themselves
can't be excluded this way; change the backup's folders in its settings.
**Open log** shows the run's log. Runs the background service made are read
from its history and logs in the portable folder, in full, even while the
service is stopped; the app never asks the service for them.

A backup that gets stuck fails instead of running forever. If the engine
leaves every status check unanswered for 10 minutes, or a backup's counts
(files and bytes found and done) don't move for 60 minutes, Backspace stops it
and the run fails with that reason and the usual alerts; the next scheduled
run tries again. A busy engine that answers slowly, or a backup that keeps
moving however slowly, is left alone.

## Restoring files

The restore wizard takes you through it step by step: pick the backup, choose
a moment in time, tick the files you want and choose where they go. You decide
whether to replace existing files and whether to keep their original folder
structure.

The revisions a destination held when it was last read are listed at once,
while it answers; Next waits for its own list. When it can't be read, the page
says why in plain words, with the one thing to do about it: a drive that isn't
connected, no network, a folder that is gone (**Try again**), a sign-in that has
expired (**Sign in again**), a password or an address to correct (**Open this
destination**). What it held then stays listed below the reason with its date;
you can restore from it once it can be read again. Plug the drive in or connect
the network, and Backspace reads it by itself. The older versions of a file and
Mount say the same, and a restore that failed for one of these reasons takes
you back to its last step, with everything chosen as it was.

The revision's files show as a tree, as the folders of a backup's sources
do: tick a folder to bring back everything in it, open it to tick or untick
what it holds, and a folder holding some of each shows a partly filled box.
Its top level shows at once; the rest of the revision is read in the
background (the bar under the tree says how far), and until then a folder you
open is read on its own. With the background service on, it reads the
revision for you: its backups have already downloaded the revisions' folder
lists, so a big cloud revision opens sooner (874,597 files on Google Drive:
about 32 seconds instead of 87 the first time). It only reads, and only a
backup it has; otherwise Backspace reads the revision itself, as before.
Once read, each folder shows how many files it holds
and their size, and the line beside Next counts what is ticked. Ticking a
folder costs nothing however many files it holds: Backspace keeps the choices
you make, not a list of files, and restores the folder as one path. The
arrow keys open and close folders, and Space ticks.

The search box above the tree searches the whole revision, not only what has
been read when you type: every word must appear in the path, in any case, and
one of them in the name (`photos 2024` finds the folder Photos/2024 rather
than each photo in it); a word with `*` or `?` matches names (`*.pdf`,
`report-202?`). What it finds shows as the tree does, in the folders it is
in, those folders open and nothing else in them, so you see where each result
is and can tick its folder whole. A folder found opens on everything it
holds. Results come as it goes, with how much of the revision it has searched
so far (**Searched 312,000 of 747,512 files: 214 found so far**). Tick
results one by one, or all of them with the box beside the count; **Show in
its folder** opens the whole tree on one; **Back to the folders** clears the
search, keeping what is ticked. However many files you tick, only those are
downloaded.

Restores run as you, so you own the files you restore. **Keep the files' permissions**
(under **How should they be restored?**) gives them back who may read and change them, as when they
were backed up; unticked, they get the permissions of the folder they land in,
like files you copy there. It is ticked by default only when restoring to their
original place on the computer that backed them up: elsewhere, saved
permissions may name accounts that don't exist there. It is the files' own
permissions that are kept: the folders a restore makes take those of the folder
they are made in. A folder your account
can't write to (Program Files, Windows, another account's folders) is said
before anything starts; restore elsewhere instead. Being able to add files there
is enough: a new folder on another drive or directly under C:\ works. Restoring
to the original place looks at the folder each item goes back to, so your own
files in a backup of all of C:\ can go back without administrator rights. If only a folder's date or
permissions could not be set, the files are still restored and the restore
says which folder.

A link (a symbolic link, or on Windows a junction such as Documents\My Music)
is backed up as a link, never as the files it leads to, like other backup
programs do, and it is restored as it was, wherever you restore to. A link
that leads outside the folder you restore to still leads to the same place
as before, so to your current files, not the backup's. Deleting the link
(in Explorer, Finder or with rm) removes only the link. On Windows, making a link
takes administrator rights or Developer Mode; without them, the links are
named and everything else is restored.

A revision whose backup couldn't read some files or folders (another program
had them open, access was denied) carries an orange mark beside its date, for
example **Incomplete: 3 not saved**. Choose it, and a note below the list says
what happened: while that revision was being made, those files or folders
couldn't be saved because another program had them open or Backspace wasn't
allowed to read them, so the revision lacks them or holds only part of them,
and an earlier revision may have them whole. The
note lists them (the first eight, then how many more). The number and the list
are saved in the revision itself, so any computer restoring from that
destination sees them. Revisions made before Backspace 1.13.0 aren't marked;
those made before 1.14.0 give the number only, and that backup's log names
the files; those made by 1.14 name the first 1,000, since 1.15.0 every one.

When the revision you restore lists what it lacks and has revisions before it,
the tree shows each of those files and folders in its folder, first among its
items, marked **Not saved** and never ticked by default. Tick the ones you
want back, or all of them at once with the box under the orange note above
the tree (**Bring all … back from earlier revisions**); **Show them** lists
them together. **Select all** ticks them too, with everything else (with a
search typed, only what it found), and the count of ticked files says how many
come from earlier revisions: Backspace looks for each in every revision before it,
newest first, and restores the newest copy it finds beside the rest; you can
tick them alone, without anything the revision holds. Such an older copy
never replaces a file already there. While it looks, the restore says how many
earlier revisions it has looked in, and **Pause** holds the search too. The
summary says how many came back, and the restore's log says which revision
each came from, or that none of them had it. If the newest of those copies can't
be read, because its stored data is damaged, Backspace takes the one before
it, and tells you: the restore ends with **Restore needs attention**, and an
orange box names each file that is older than you'd expect, with the revision
and date it came from. The same box names what did not come back, and why: in
no earlier revision, no copy that can be read, already in the target folder,
or the reason the disk gave. Restoring several sources at once restores every
file of each source's revision, without a list of files; a source whose
revision lacks some offers, under it, to **Also bring back, from earlier
revisions,** what its backup couldn't read, unticked, and ticked it brings back
all of them the same way. Since 1.12.0, a backup that asks for shadow
copies never reads files without one, so a busy disk no longer leaves such
gaps. Mounted snapshots show the same mark beside the revision's date.

You can leave the wizard and return through **Restores**, pause and resume,
or cancel safely while other work continues. Cancel removes files copied by
that attempt and puts replaced originals back. If another program edited a
restored file meanwhile, Backspace keeps both versions and shows where to find
the original. An unexpected process exit during final file placement can leave
recovery copies beside the destination; automatic recovery from that
interruption is not provided yet.

While a restore runs, its files first arrive in a temporary folder named
`.backspace-restore-…` inside the folder you restore to. Backspace moves them
into place only when the restore finishes. The restore's progress, both in the
wizard and on its **Restores** card, names that folder and offers **Open
folder** so you can watch files arrive. Those files aren't final yet: if you
cancel, the folder is deleted. The line disappears once the restore finishes.
If the computer loses power or Backspace is ended meanwhile, the folder is
deleted the next time Backspace starts.

The engine downloads your backup in parts of up to 32 MB, several at a time,
and writes files only once a whole part has arrived. While it downloads, the
restore says how much has arrived, of how much, how fast and how long is
left, for example **Downloading from Google Drive · 120 MB of 380 MB · 2 MB/s ·
3m left**. The bar counts half for what has arrived and half for what has
been written, so it moves from the start and ends when the last file is in
place. After **Pause** and **Resume** the amounts start again from what is
left; the bar doesn't go back. A restore check says **Downloading the files to
check · …**; the time it gives is the whole check's, not the part being
downloaded, for example **1h 5m left**. It appears once the check
has run for a minute, at the pace measured since it started (or since
**Resume**), counting the files checked as much as their size, since many
small files take about as long as a few large ones.
Restore checks don't show it; they check copies in Backspace's own folder.

## Browsing and mounting snapshots

**Browse snapshot** on a backup card walks the snapshot's tree inline, without
starting a restore.

**Mount** opens the snapshot as a read-only drive: in File Explorer on Windows,
in Finder on a Mac, in the file manager on Linux. Open files in your usual
apps, compare them with your current copies, or drag files out.

- **Windows**: a drive letter, through the WinFsp filesystem. Mounting needs
  the WinFsp driver: Backspace checks for it and asks for administrator
  approval to install it when it's missing. Backspace itself stays portable,
  and normal restores don't need the driver.
- **macOS**: a volume named after the backup, served by Backspace through
  FUSE-T, a small add-on with no kernel extension and no restart. The first
  Mount offers to install it (macOS asks for your password). FUSE-T is free
  for personal use; a business needs a licence from its authors. Choose
  **Use WebDAV** instead and Backspace mounts through macOS's own WebDAV
  client, which needs nothing installed but lists folders more slowly; it
  doesn't ask again. FUSE-T serves one backup at a time: a second backup
  mounted while the first is open goes through WebDAV.
- **Linux**: a folder served by Backspace through FUSE. Most desktops have
  it; if not, the first Mount asks, then installs it (the `fuse3` package)
  with your system's package manager, and Linux asks for your password, as
  Windows does for WinFsp.

On macOS and Linux the folder is in Backspace's own folder
(`mounts/<backup name>`) and opens by itself; the card shows where.

Mount first asks which revision the drive should show. The backup's
revisions are listed newest first with their date, time and, when the
snapshot recorded them, its number of files and size; the latest is ticked.
Tick another one instead to look at an older state, or tick several (or
**Select all**) to compare them; **Enter** mounts what is ticked. With one
revision, its files are at the root of the drive. With several, the drive has
one folder per revision, named by its date and time (`2026-11-05 09-12`). A
backup with several source folders has a folder per source, each following
the same rule.

From then on the card says **Mounting** and what it is doing. Before the drive
appears, Backspace loads the list of files and folders of each chosen revision:
for a large backup in the cloud this can take a while per revision (the card
says which revision and counts the files it has loaded), and **Cancel** stops it.
When the revisions recorded their number of files (the number the picker
shows), the bar fills with a percentage for the whole mount, for example
**Reading the backup's folders, revision 2 of 3: 41%**; a larger revision
counts for more of the bar. The percentage is an estimate: it never goes
backwards and only reaches 100% once everything has been read. For an older
revision that recorded no file count, Backspace estimates from another chosen
revision of the same folder, or the bar keeps moving without a percentage
while that revision is read.
After that, browsing the drive is instant, because a snapshot never changes.
When the drive is ready, Explorer opens it and the card says **Mounted as Z:**
and which revision it shows, with **Open in Explorer** (**Open in Finder** on a
Mac, **Open folder** on Linux). A file is downloaded
only when it's used: opened, previewed, or shown as a thumbnail. Copying a
file out of the drive works like copying from a slow network share: the copy
starts as soon as the first bytes arrive and its progress bar follows the
download, while the rest of the drive stays responsive. Copying a large folder out of the drive fetches its files
one by one: **Restore files** is faster for that. To see another revision,
**Unmount** and mount again.

Two files whose names differ only in upper and lower case (`README` and
`readme`, from Linux or a case-sensitive folder) can't be in one folder on
Windows and most Macs. A restore of both leaves them out and names them;
restore each on its own, to a different folder. On the mounted drive each
opens as itself.

While a snapshot is mounted, and while a restore or a restore check runs,
Backspace changes nothing in that backup's storage: cleanup after a backup
waits ("Cleanup waits: a snapshot of this backup is mounted as a drive") and
runs after a later backup, and removing snapshots, erasing the storage or
changing its password say they have to wait. Backups keep running: they only
add a new snapshot, and the drive keeps showing the one it opened.

Backspace removes the drive when you unmount or quit; if Backspace stops any
other way, Windows removes it with it (on macOS and Linux the folder
stays but can no longer be read, and Backspace removes it the next time it
mounts that backup). Closing the window to the tray keeps
the drive, like backups keep running.

## Checks and Verify

A successful backup run is a claim: bytes were uploaded and the engine
reported success. Checks turn that claim into proof. There are three kinds,
each answering one question:

- **Structure check** — *is the backup complete?* It reads the backup's
  records and confirms that every piece of data they point to is still
  there (`restic check`). It reads no file contents, so it is quick.
- **Data check** — *is the stored data intact?* It checks the structure
  first, then downloads stored data, from any backup old or new, and checks
  each piece against its fingerprint. It reads a **sample** (1% of the stored
  data, up to its limit: 1 GiB by default) or, with **All data** ticked, all
  of it: the most thorough check of the storage, and the slowest. It doesn't
  rebuild any file.
- **Restore check** — *can your files come back?* It rebuilds real files
  from the latest backup into a temporary folder, the way a restore does:
  following the folder list, unlocking them with your password and writing
  them to disk. Each time it takes files never tested first, then those
  tested longest ago, so over time it goes through the whole backup.

Names Windows itself would change are backed up and restored as they are:
a file named `nul` (Windows' name for its null device, which a script's
`> nul` run by a Unix-style shell can leave behind), a name ending in a dot or
a space (`notes.`), or a folder named `...`.

A backup's checks are a list in **Edit → Schedule → Checks**: one entry per
check, each with its own frequency (after each backup, daily, weekly, monthly
or yearly) and time of day. It follows the backup's conditions, unless you
untick **Same conditions as the backup** to give it its own (**Run only while
on AC power**, **Run only while on an unmetered connection**). **+
Structure check**, **+ Data check** and **+ Restore check** add one;
**Remove** removes it. Cleanup (removing old copies and freeing their space)
stays its own setting above, under **Cleanup**.

New backups get a weekly cleanup, a weekly data check of a 1 GiB sample
(which checks the structure too, so no separate structure check) and a
monthly restore check (1% of files, at most 1 GiB), at 3 AM (Sunday for the
weekly ones, the 1st for the monthly one). Easy mode shows this as one
sentence and no settings.

Every check runs once right after the backup's first successful run, in the
backup's own turn, cheapest first, whatever its schedule; a check you add later
runs after the next backup. **Backup health** is green only once every check
has passed at least once: until then it says which hasn't ("Restore check not
run yet"), in grey, then in orange if it still hasn't passed a day after the
first backup (calmly while the backup's drive is away within its grace period,
and never for a backup with automatic backups off).

Scheduled checks and cleanups wait until the backup's first backup has run to
its end, every source and destination having had its turn: a first backup
stopped after its first source has stored something, but no check runs on it
yet. A check you start yourself with **Verify** only needs something stored.

A scheduled check also runs right after its backup's next successful run, in
the backup's own turn, instead of waiting for its next time (a backup stopped
before every source and destination had its turn doesn't count), when its last run didn't finish
(stopped, skipped, cut short), didn't pass, or it is overdue: once per backup,
whatever it finds, so a check that keeps failing doesn't run in a loop. Its
scheduled time stays as it is. And a check that passed less than half its
period before its scheduled time, one you ran with **Verify** included, makes
that scheduled run unnecessary: it is passed over (3½ days for a weekly
check, about two weeks for a monthly one). A check that was stopped, skipped
or failed doesn't count. A deeper check counts for a lighter one (a full data
read for a data sample), not the other way round.

**Settings › Longest run** (7 days unless you change it, up to 365) stops a
scheduled backup or check still running after that many days. A backup's next
run reuses most of what it already sent. A check stopped this way shows as
incomplete and runs again at its next scheduled time, not after the next
backup, so a check too long for the limit is never cut again and again. Runs
you start yourself are not limited.

### Verify

Choose **Verify** on a backup card. Its window lists the backup's own checks,
ticked, each with its latest result ("Passed 2d ago"), then the other kinds
to run once without adding them to the backup. **Run** runs the ticked ones
one after another; they show under Backup health like scheduled checks, and
**Stop** ends them. A restore check run once comes last and runs like the
others: it waits its turn on the destination, shows on the card with
**Stop**, and its result goes to the backup's Activity. Choose its scope:

- **Check a sample** defaults to 1% of the stored file sizes and a 1 GiB
  download budget. It uses the smaller limit, shared across source and
  destination pairs. Whole files are selected, and the budget is never
  exceeded: a file larger than what is left of it is passed over for a
  smaller one. When every file is larger than the budget, nothing is restored
  and the result says so: raise the budget to test that backup. These sizes
  describe recovered files, not exact network traffic: compression, caching
  and repeated destinations affect transfers.
- **Check every file** recovers the latest snapshot of every source at every
  destination, including empty files. Large cloud backups can take hours or
  days. A successful sample never claims this full coverage.

restic validates the data a restore check reads, and Backspace checks the
recovered files and their sizes; your current originals aren't needed.
**Also compare with today's originals** is optional. Matching size and
modification date make an original eligible for this byte-for-byte
comparison; they don't prove it never changed. A difference fails the
comparison but doesn't establish which copy changed. An original that
another program has open (a database, for example) is still read, as
Explorer would copy it. An original that can't be compared is not a failure:
it changed since the backup, is gone, or another program lets nobody read
it. A SQLite database's -shm file that differs is not compared either: SQLite
changes it in memory without changing its date, and rebuilds it from the
database. Backspace goes by the files' contents, not their names: the -shm
file must start as SQLite's index does, and the database beside it as a SQLite
database (or its -wal file as SQLite's log). The check then ends with a warning that counts these files; a sample
picks other files instead where it can. The end of the check's log lists
each file that failed, then each one that wasn't compared, with the date and
size the backup recorded, today's original's date and size, the recovered
copy's size, and why, so you can tell at a glance whether it matters. The
result itself names the first three files that failed. With every file
selected, it also looks for unchanged, included local files that are missing
from the snapshot. A restore check can use substantial bandwidth and
temporary disk space.

### While checks run, and their results

Checks due at the same time run one after another, never together, cheapest
first, and backups wait for them on that destination. Each check's run in
**Activity** says what happened in plain words, such as "Data check (1 GiB
sample) passed in 7 min 50 s". The card's **Backup health** line names the
latest result by the same names ("Data check passed · 4m ago"; a failure
stays shown until that check passes again), and its hover lists each check's
latest result and how long it took. While a check runs, **Backup health** says so with a turning
icon and the check's name, such as "Data check (1 of 2) · 7 min". Its bar and current
step ("Reading the data sample · 20 of 64 packs", or "Restoring and comparing
files · 120 of 400 files") show below the sources and destinations, where a
backup's progress shows. The bar follows restic's own counts, so it is
approximate in time. Its hover has the check's full name and size, the
destination, the time running, what the check does and the latest result.
**Last backup** keeps showing the last backup's result meanwhile. A backup
that has not stored anything yet says "No checks yet: nothing backed up so
far".

A restore check shows on its backup's card, not in **Restores**, which lists
only the restores of your files. **Stop** removes its temporary copies. If
the app closes unexpectedly, reopening it resumes it; completed batches are
kept, and an unfinished batch may be downloaded again. Changed source or
destination settings prevent resuming, and the backup's Activity says why.

A restore check's temporary copies are made in Backspace's own working
folder (under LocalAppData, never in Backspace.config or a synced folder) and
take that folder's permissions, not the ones saved with each file: a copy of
a system folder that only Windows may open would otherwise be unreadable to
you, and impossible for Backspace to delete. Restoring your files keeps their
saved permissions. If Windows still refuses to delete a temporary copy for
two minutes, Backspace stops waiting and says where it was left; a file
another program has open is waited for as long as it takes. Copies are
removed after each batch of up to 16,384 files or 4 GiB (less when the disk
has less than 24 GiB free); a larger file is handled alone. Each batch is one
run of the engine, which opens the destination again: on a cloud drive that
alone takes 10 seconds or more. The next batch is downloaded while the one
before it is compared, and several files of a batch are compared at once.
The check's log says how long each batch took to recover and to compare.
Before each batch, Backspace checks for space for two copies plus 64 MiB of
reserve. Original files are never replaced.

A data check's sample is an approximate budget: restic selects whole packs,
at least one when data exists. Metadata and retries add traffic, and cloud
providers may charge for these reads. A random sample can miss damaged data
and doesn't guarantee that every pack is eventually covered. Download speed
follows the backup's limit.

None of the checks proves that every file you meant to protect was selected
for backup.

### A check that finds the drive unplugged

When a scheduled check comes due while its destination can't be reached (an
external drive not connected or not the expected one, or a network share
offline), it isn't a failure: that destination's part is skipped and stays
overdue. It runs by itself right after the next backup that reaches the
destination, once, whether the tray app or the background service runs the
backup. Each check waits on its own. Meanwhile the card's check line reads
"Restore check overdue: waits for the drive" (or "Checks overdue: …"
when several wait), and its hover says when the check was missed and that
nothing else is needed. A backup that doesn't reach the drive (still
unplugged, or failed) leaves the check waiting. A cloud destination that
stops answering while a check runs (a laptop's Wi-Fi coming back from
sleep, the service answering with an error of its own) is tried again after
30 seconds, 2 minutes and 10 minutes; if it still can't be reached, the
check waits in the same way. A check that fails for any other reason is
reported as before and waits for its next scheduled time.

For a drive you connect rarely, a monthly check thus runs the first time the
drive is back and backed up to.

## Alerts, email and Healthchecks.io

- **Alerts**: a notification and a sound for failures, which can bypass Focus
  Assist. Choose per event (success, skipped, failure) in Settings. The sound is
  the system's own alert: Windows' sounds, macOS's (Basso for a failure), or
  the desktop's sound theme on Linux.
- **Email**: optional, through [Resend](https://resend.com) or Mailgun, using
  the provider's HTTP API and an API key. Tick **Include details of warnings
  and failures** and an email about a warning or a failure says what went
  wrong: the files not in the backup, grouped by reason and folder with a few
  examples each ("3,972 in C:\ProgramData\Microsoft\Windows\Containers\BaseImages:
  it isn't a file or folder restic can save"), and the log's error lines, each
  once. However many files are affected, the details stay within 50 lines.
  Off by default; the details can include file and folder names.
- **How often**: a backup that runs daily or less often tells you of every
  run. One that runs every few hours tells you of the same result (alert and
  email) once per day, by the computer's calendar, so an hourly backup that
  keeps failing doesn't send 24 emails; a different result, such as a failure
  after a success, is always told at once.
- **Healthchecks.io**: paste your API key and Backspace creates and names one
  check per backup for you (when you save the key, and for a backup added
  later when Backspace starts). Each backup run pings its check when it
  succeeds or fails, not when it starts: after a "started" ping,
  Healthchecks.io says the backup is down if no result follows within the
  grace, so a computer turned off during a backup would be reported down
  after 3 days whatever the period. A backup with checks gets a second
  check, "<name> · checks", pinged when a check passes or fails. Each
  check expects a ping within the backup's quiet skipped-run alerts period
  (for the checks' check, the longest time between two of its checks, if
  longer), then waits a grace of 3 days, 7 from a month, 14 from six months,
  before Healthchecks.io says it is down. Changing the backup's settings
  updates them. Every integration of your project,
  its email included, is on for these checks, so Healthchecks.io tells you
  when a backup stops pinging. Settings says in green that the key works, or
  in red what is wrong with it. Removing a backup removes its check too; a
  check you linked yourself is kept.
  A ping that can't get through for want of a network (right after the
  computer wakes, say) or because Healthchecks.io is itself in trouble is
  sent again after 5, 20 and 60 seconds, then once a minute for up to a day
  until it gets through, unless a newer ping of the same check goes first.
  None of this holds back the backup's own notification.

## Removing a backup

Removing a backup deletes every copy it stored at its destinations. Other
backups' data is untouched, and its run history is deleted once its copies are
gone. If a destination can't be reached, such as an unplugged drive, Backspace
remembers it in `Backspace.config/pending-removals.json` and finishes the
deletion the next time it can reach that destination while Backspace is open.

**Prune** frees space at once without changing a backup's own retention
rules: in a backup's settings (Destinations tab) for that backup on one
destination, or in Destinations for every backup stored there. It keeps
either only the latest revision, or the revisions of the last few days you
choose (30 by default), for example to erase everything older than a month
as a one-off cleanup. The latest revision of each backup is always kept,
however old. So is what a cleanup keeps whatever the policy says: the latest
complete backup while newer ones missed files, the latest one with files while
a folder is empty, and an earlier computer's last backup until **Stop keeping
it**. Backups stored elsewhere, and the same backups on other
destinations, keep all their revisions. Prune also frees what a backup that
failed or was stopped part-way had stored, for example because the destination
was full.

"Erase destination" and Prune sit behind a type-to-confirm dialog.

## Metered networks

If your laptop switches to a metered connection mid-backup, the run stops
cleanly instead of eating your data plan. The same guard covers standalone
prune and check runs; the interruption and any completed work are recorded in
**Activity & logs**. What counts as metered is what the system says: on
Windows, a connection set as metered; on macOS, a phone's hotspot or cellular
connection, or a network with Low Data Mode on; on Linux, NetworkManager's
answer (set per connection, or guessed for a phone's hotspot). On Linux
without NetworkManager the option is greyed, with the reason.

## App updates

**Settings → App updates** checks GitHub for stable releases: weekly by
default, or daily, monthly or never, or manually. **Install updates
automatically** (on by default) installs what an automatic check finds: the
update downloads, then Backspace restarts into it once no backup, check,
cleanup or restore runs (here or in the background service), no backup is
mounted and its window is closed, and reopens in the tray (the menu bar on
macOS). It works the same on Windows, macOS and Linux. While it waits,
App updates says what it waits for and offers **Restart now**; checking for
updates and skipping the version wait until it has restarted or you cancel.

When work runs as you install an update, Backspace asks: **Restart when done**
(the default), **Stop it and restart now**, or **Not now**. Stopping
interrupts a backup rather than stopping it: it shows no warning, and it
resumes by itself once Backspace has restarted, going on from the sources it
had finished. Nothing new starts while Backspace stops for the update (the
background service stops too, as the update itself would stop it). With
**Restart when done**, once what it waited for has ended, work that started
meanwhile (a data check after the backup, another scheduled backup) is
interrupted the same way instead of waited for. **Cancel the restart** lets
everything go on, the background service included, and so does Backspace by
itself if it can't restart. A skipped
version isn't installed. With the option off, or after a check you start, read
the release notes, skip a version, or download and restart when you're ready. Installation waits for
active work, verifies the complete Windows bundle and keeps the portable
configuration folder. A recovery launcher (`Recover Backspace.cmd`) and the
previous application files remain available in `Backspace.config/updates` if
the new version won't start (about the size of Backspace.exe, until the next
update); downloads never installed and older updates are removed. Nothing
else is ever written beside the app. Development builds,
folders without write access and linked folders (a symbolic link or a
junction) offer a manual download instead; a folder kept by OneDrive or
Dropbox updates like any other. When Backspace can't replace its file, App
updates says what Windows refused (a read-only Backspace.exe, a folder this
account can't add files to, or a Backspace.exe it can't move), and the log
records it. A failed **Download and restart** says why in App updates. An
update interrupted after all its files were in place is finished when
Backspace next starts, not undone; one interrupted halfway is undone, with the
background service stopped meanwhile. A file a sync client (OneDrive,
Dropbox) refuses for a moment while it syncs is retried, like a file another
program has open, and each update’s steps and failures are in the log. The app and its background service can
briefly run different versions during an update; each reads what the other
reports, even fields added in a newer version.

## Portability

Everything Backspace keeps lives in **one folder** next to the executable:
`Backspace.config/`. It holds `config.json`, run history and logs, and your
saved passwords (`vault.bin`).

**Updating from an older version.** A new version reads the settings of every
older one, so you can update from any version straight to the latest. When a
version changes how the settings are written, it first keeps a copy beside
them (`config.json.format-1`, named after the old format). Settings saved by a
newer version than the one you open are left untouched: Backspace says which
version to install and runs nothing. If your settings are ever too old for a
version to update, it names the version to install first.

**Opened from Downloads.** The first time Backspace opens from your Downloads
folder, a folder people clear out (and Windows can empty by itself), it offers
to move itself to **Documents\Backspace**. If your Documents folder is synced
to OneDrive, Dropbox or another cloud, that's a good thing: your settings are
kept there too, and after losing a computer you find Backspace again once the
sync is set up. **Change…** picks another folder, and Backspace moves straight
into it, beside whatever is already there: no Backspace folder is made inside
it, and the line under the folder says so. A folder that already has a
Backspace or its settings is refused. **Keep it here** keeps it.
Only Backspace and Backspace.config move; nothing else in Downloads is
touched. Whatever you answer, closing the question included, it is asked
only once. The folders are the ones your system names, in any language (a
French Windows or Linux "Téléchargements" included). On Linux the same
question comes up for the Backspace program; on a Mac, an app opened where it
was downloaded can't keep anything beside it, so Backspace asks before it
opens, moves Backspace.app to Documents/Backspace (or a folder you choose)
and opens from there.

Copy the executable and `Backspace.config/` to a new computer (or let Dropbox
do it) and everything comes with them: backup definitions, history and saved
passwords. On the new computer Backspace asks for your saved-passwords password
once, the first time something needs it; until then the Backups page shows a
banner, and scheduled backups wait. Don't remember it? Choose **I don't
remember it** in that window: Backspace starts new, empty saved passwords,
keeps the old file, lists what it will ask for again (each cloud's sign-in,
each backup's own password) and asks for each the first time it's needed.

### On another computer

One computer backs up from a Backspace folder. Backspace notes which one (a
fingerprint of the ID Windows, Linux or macOS gives the installation, and the
computer's name) in `Backspace.config/computer.json`. Opened on any other
computer, a new laptop after a theft or a borrowed one, it first asks:

- **Get my files back**: restore, mount and verify work; nothing is backed up
  from this computer, backups can't be run or changed from it, nor what they
  stored erased or pruned in Destinations, and nothing is
  set up to start with it. The Backups page says "Restore only on this
  computer" with a **Make this my computer** button, and each backup reads
  "Next: none, this computer only restores".
- **Make this my computer**: backups run from here from now on, on their
  usual schedules, with nothing to set up again. When backed-up folders aren't
  on this computer, Backspace first asks, folder by folder, what each backup
  does with them: back up the same folder in this account instead (when
  `C:\Users\old\Documents` was backed up and `C:\Users\new\Documents` is
  here), keep it in the backup (backed up again when it's back, a drive
  plugged in later, say; until then each backup reports it missing), or stop
  backing it up. A backup is never left without a folder. Folders that exist
  are left as they are.

**What is kept of the other computer.** Make this my computer keeps the other
computer's backups for 6 months, whatever the backup's keep settings say:

- **Its last backup of each folder still in the backup** stays beside this
  computer's new ones. Afterwards the keep settings decide, as for every other
  backup.
- **A folder you said is the same one here** (the old account's Documents
  replaced by this account's) keeps its backups as that folder's history: the
  keep settings thin the old and new backups together, as if the folder had
  never moved, so you can still get an earlier version of a file back. Its
  last backup from the other computer stays the 6 months whatever they say.
  Restore files, the older versions of a file and Mount show them in that
  folder's own list of revisions, marked "on STUDY-PC", and under the list
  until when STUDY-PC's last one is kept. "The original folder" for them is
  this account's.
- **A folder you stopped backing up** keeps all its backups as they are.
  Restore files lists it as "STUDY-PC's folder, not on this computer · kept
  until …". Afterwards its backups are removed at the next cleanup, like any
  folder taken out of a backup.

Removing a backup from a destination removes the backups of every folder it
ever held there, the other computer's included.

So that this never takes up space unnoticed, the backup's card says it, for
example "STUDY-PC's last backup is kept until 10 June 2027 · about 48 GB of
files. With it, its backups of 1 folder not on this computer, in Restore
files." (the size is what the other computer last measured; most of that
space is usually shared with this computer's backups). Two buttons stand
beside it: **Keep longer** (6 more months) and **Stop keeping it** (the keep
settings decide from the next cleanup, after a question saying what goes).
Two weeks before the end, the line turns amber and says what happens then,
and a notification says it once.

The question also says when the other computer last backed up. The
computer that backed up before, if it comes back, only restores until it is
chosen again with the same button.

Reinstalling Windows or Linux counts as another computer (a Mac keeps its
identity), so Backspace always asks this question once, even when you put your
files back yourself and copied the Backspace folder too. Then choose **Make
this my computer**: backups continue into the same history. When this computer
has the same name as the one that backed up, Backspace lists that choice first
and says why.
On a new computer whose files aren't back yet, the usual order is: install
Dropbox (or copy the folder), open Backspace, choose **Get my files back**,
restore your files to their original places, then choose **Make this my
computer**. The first backup after that reads every file once, because
restored files look new to it, but uploads only what changed.

Running backups while nobody is signed in belongs to each computer, not to
the Backspace folder. After **Make this my computer**, when it isn't set up on
this computer, Backspace offers to set it up (**Set it up** or **Not now**).

### When the Backspace folder is gone too

After each backup, Backspace keeps **a copy of your settings with your
backups**: a file named `backspace-settings-….bin` beside each destination's
backup storage (in Backspace's own folder on Google Drive, Dropbox or
OneDrive, in the bucket on S3, or in the folder on a drive). It holds your
backups, destinations, options and which computer backs up.

It is locked the way the backups beside it are, so getting it back never
needs a password you don't already need:

- **Backups without a password**: the copy has none either. Anyone who can
  read those backups can read it, as they can read the backups themselves.
- **Backups with a password**: the copy is locked with that same password,
  the one you need to restore them anyway.
- **Your saved passwords** (other clouds' sign-ins, other backups' passwords,
  email keys) ride along only when they have a password of their own, still
  sealed with it. Typing that password when you bring the settings back is
  optional.

Each computer with its own settings keeps its own copy, so two computers never
replace each other's. Someone who gets into your cloud account or finds the
drive could try guesses against a password-locked copy on their own computer,
as they could against the backups: choose long passwords.

On a computer where Backspace starts with nothing set up, choose **Get my
backups back** on the Backups page:

1. Choose where your backups are: Google Drive, Dropbox, OneDrive, OneDrive
   for work or school, a drive or folder, or S3-compatible storage. For a
   cloud, sign in in your browser; Backspace only reads its own folder there.
   For a drive, choose the drive or a folder on it: Backspace looks a few
   folders deep.
2. Backspace lists the settings it found, newest first: the computer they
   come from, when they were saved and how many backups. When several
   computers keep settings there (yours and a family member's), choose yours.
   When only one is there and its backups have no password, Backspace goes
   straight to step 4.
3. When those backups have a password, type it. A wrong password changes
   nothing. A password that opens another computer's settings in the list
   goes on with those, and the next page names that computer.
4. Backspace shows what comes back: the backups and destinations, and the
   computer they're from, then what it will ask for when first needed (for
   example "Google Drive: sign in again, its backups' password"). If you
   remember the password of your saved passwords, you can type it to bring
   them all back at once; otherwise leave it empty. Nothing runs yet.
   **Bring back these settings** puts them in place. The sign-in you just
   made and the backups' password you typed are kept for that destination;
   on a computer without saved passwords yet, Backspace first asks you to
   choose a password for them (or none).
5. Backspace then asks **Get my files back** or **Make this my computer**,
   as above:
   - **Just restoring a few files on a borrowed or second laptop**: choose
     Get my files back. Restore as usual; nothing is backed up from it, and
     the computer that backs up carries on as before.
   - **A new computer after the old one was lost or stolen**: choose Make this
     my computer (after restoring your files, if you like). Backups run from
     here; folders that aren't on this computer are asked about one by one.
     If the old computer ever backs up again, it finds at the destination that
     another computer took over, and from then on it only restores.
   - **The same computer after reinstalling the system**: it counts as another
     computer. Put your files back where they were (Get my files back, then
     restore), then choose Make this my computer: the folders are where they
     were, so nothing is asked.

Restoring from a destination whose sign-in or password wasn't brought back
opens that destination first, asking only for what is missing (for a backup
with a password, its own password: a new one wouldn't open it). Run history
comes back from the backups themselves, not from the copy. If Backspace finds
nothing, the backups may be somewhere else, or were last made by a version
before 1.6.1; you can still set up a backup and connect its destination again:
everything backed up there can be restored.

### Saved passwords

Storage passwords, cloud sign-ins and email or Healthchecks.io keys are kept
in `vault.bin`, locked with a password you choose. Backspace asks you to
choose it the first time it saves one of them, not before, and remembers it on
each computer after you enter it there once. You can leave it empty: then the
saved passwords are only **obscured, not protected**. Anyone who gets a copy of
the Backspace folder (for example from your Dropbox) can read them, and with
them your backups. Choose or change the password in **Settings → Saved
passwords**; other computers that already use the folder keep working.

If you forget the password, the saved passwords can't be recovered. Choose
**I don't remember it** when Backspace asks for it, or, in **Settings → Saved
passwords**, **Forgot the password? Start over**:
Backspace keeps the old file beside the new one (`vault.bin.forgotten-…`,
which the old password still opens), then you enter your storage passwords and
sign in to cloud destinations again.

When two computers back up to the same storage and **Change password…** is used
on one, the other's backups fail and say to check the password in Destinations.
Open the destination there and type the storage's password: Backspace saves it
once it opens the storage.

Files that would show a password in readable form are kept on each computer,
not in the folder: the engines' working files (cloud connection files) in
`%LOCALAPPDATA%\Backspace\engine`, rebuilt when missing, and each computer's key
in `%LOCALAPPDATA%\Backspace\keys`. Your run history lives in
`Backspace.config` and travels with it.

Settings outside that folder are ones Backspace can recreate: the sign-in start
entry, the optional background service, the WinFsp driver for mounting, and
`%LOCALAPPDATA%\Backspace`, which holds the engines (downloaded from the same
GitHub release and checked against fingerprints built into `Backspace.exe`)
and caches, the engines' working files and this computer's key to your saved
passwords.

Backspace keeps one copy per Windows account. Opening another copy, such as a
new download, while Backspace is set up elsewhere offers **Update that copy**
(this version replaces the other `Backspace.exe`), **Move Backspace here**
(settings, history and saved sign-ins move to this folder and the other
`Backspace.exe` is deleted; the background service stops and starts again from
here, which Windows approves once) or **Cancel**.

A copy you moved yourself, its `Backspace.config` included, finds the
background service still running the folder it left. Until the service runs
the new folder, a backup you start runs in the window and nothing runs on
schedule. The service can't follow by itself: its program moved too, so it
doesn't start any more. Backspace notices when it opens from the new folder
and asks Windows for its approval straight away; once given, backups run in
the background service again. If the old folder was on a drive that isn't
connected (a USB drive), it may still hold the copy that backs up: Backspace
first says it was moved, and **Continue** asks for the approval.

**Settings → Remove Backspace from this PC** removes everything Backspace
added to Windows: the background service,
the sign-in entry, the Explorer menu entry, `%LOCALAPPDATA%\Backspace` and tasks
left by older versions. WinFsp is uninstalled only if you tick it, since other
apps may use it. Backspace then quits; `Backspace.exe`, your settings and your
backups stay, so deleting that folder removes the rest. This computer's key to
your saved passwords goes too: if you open Backspace here again, it asks for
their password once.

On a Mac or Linux it is **Remove Backspace from this computer**: the sign-in
entry, the right-click entries (Finder's Quick Action, or the GNOME Files,
Dolphin, Nemo and Caja entries) and Backspace's local folder
(`~/Library/Application Support/Backspace` on a Mac,
`~/.local/share/Backspace` on Linux), the same way.

## When the recommended lists change

When a Backspace update changes the recommended lists, what happens depends
on the backup's **Keep this backup's lists up to date automatically**
box (Filters → Recommended, under the groups):

- **On** (every backup set up only in Easy mode): when Backspace starts, and
  when its background service starts, each new or changed rule of a group the
  backup ticked is added to its rules, and a rule no longer recommended is
  removed, without asking. Rules of your own, above or below the recommended
  block, are never touched, so writing them leaves the box on. Opening
  **Advanced** leaves it as it is; editing a rule by hand inside the
  recommended block (between its two marker lines) turns the box off,
  since an update would undo the edit (putting the block back as it was
  turns it on again), and you can tick it again there. Ticking groups,
  choosing folders, schedules and destinations leave it alone.
- **Off** (backups set up in Advanced mode, or whose recommended block you edited by hand): the backup keeps its
  rules, and its card says **New filter suggestions: Review** when changes
  concern a group it ticked. **Review** opens Filters → Recommended at **New
  filter suggestions**: each rule with its group and what it changes in this
  backup, measured on its folders ("Leaves out 2 files (41.0 KB) of this
  backup", "Matches nothing here today", or for a removal "Removing it backs up
  …"). Suggestions also cover rules missing from the backup's block (one you
  deleted is offered again) and rules that can't match in the backup's folders
  (offered again if you add a whole drive).

**Use ticked suggestions** puts the ticked suggestions in the rules (Save keeps them, like any change); the unticked ones are
hidden for that backup, and **Hide all** hides them all. A hidden suggestion
stays hidden: neither automatic updates nor ticking its group again
bring it back. Hidden suggestions are counted below the list; **Show hidden
suggestions** lists them again, unticked. A hidden suggestion that Backspace
no longer recommends is dropped, so it never comes back.

## Language

The window is in English, French, Spanish, Italian, German or Brazilian
Portuguese. It follows the computer's language (a computer set to
Portuguese from Portugal gets Brazilian Portuguese), and English for any
other. **Settings > Appearance > Language** picks one instead, and
Backspace offers to restart to show it (**Later** shows it the next time
Backspace starts). Backups run by the background service go on through the
restart. If a backup, restore or check runs in the window itself, Backspace
offers to restart as soon as it ends instead. Only the texts change: dates, times
and numbers keep the computer's format. Logs and the commands for scripts
stay in English, so anyone helping you can read them; emails are written in
the language set when they are sent.

## Command line

```
Backspace                          # open the app
Backspace --background             # start in the tray only (used at sign-in)
Backspace --run <backup-name>      # run one backup now, without the app
Backspace --run-all                # run every enabled backup
Backspace --prune <backup-name>    # apply the backup's retention policy
Backspace --check <backup-name>    # run every check of the backup, one after another
Backspace --version
Backspace --help
```

They print what they do and their result in the Command Prompt or
PowerShell window they were started from. Backspace is a Windows program, so
Command Prompt shows its prompt again at once and the result follows a moment
later; to wait for it, use `start /wait Backspace --check <backup-name>`. In
PowerShell, add `| Out-Host` to wait.

While the background service runs a command, the window it was started from shows what it does: each check or backup as a heading, its steps and its result, then its summary.

With the background service set up, these commands run in it. After **Quit**
they still run: the service starts for that command only, keeps scheduled
backups stopped and stops again when the command is done, so Quit still holds.
If the service can't start, the command says so and what to do, naming the
command (backup, check or cleanup).

### For scripts and AI agents

These commands print one JSON document in UTF-8, also when they fail, so a
script or an AI agent can set up and look after backups for you:

```
Backspace --status                      # every backup: last result, last check, running, schedule
Backspace --backups                     # backups and destinations as saved (no passwords)
Backspace --history <backup-name>       # its runs, newest first
Backspace --snapshots <backup-name>     # its snapshots at each destination
Backspace --restore <backup-name> --to <folder> [--snapshot <id>] [--source <folder>] [--path <path>]... [--overwrite]
Backspace --add-destination <file.json> # a folder, drive, network share, S3 or cloud destination
Backspace --add-backup <file.json>      # a backup, and what runs it on schedule
```

- **Adding.** The JSON file has the fields `Backspace --backups` shows, less
  the id. Passwords and keys never go in the file or on the command line:
  pipe them in as one JSON object, such as
  `{"storagePassword": "…"}`, `{"networkPassword": "…"}`, or
  `{"s3AccessKey": "…", "s3SecretKey": "…"}`. An `s3Endpoint` starting with
  `http://` also needs `"s3PlainHttp": true` in the file. Without a storage password,
  Backspace makes one and prints it once, as the window does. Close standard
  input once the passwords are sent; with nothing to send, give it nothing
  (`< /dev/null`, or `< NUL` on Windows). On a computer where Backspace has
  saved no password yet, the first destination also creates its saved
  passwords: add `"vaultPassword": "…"` to give them a password of their own,
  or leave it out, as the window allows. Where they exist but haven't been
  opened on this computer yet, `--add-destination`, `--snapshots` and
  `--restore` take that `vaultPassword` the same way. A backup names
  its destinations by name or id; it gets the recommended exclusions unless
  the file has its own `filtersText`.
- **Signing in to Google Drive, OneDrive or Dropbox.** Adding one of these
  (`"kind": "GoogleDrive"`, `"OneDrivePersonal"` or `"DropboxAppScoped"`)
  needs the person to sign in. Backspace opens no browser: it writes the
  address on standard error, as one JSON line
  (`{"signInUrl": "…", "waitingSeconds": 300, "message": "…"}`), and waits.
  The program that started it decides what to do with it: open it, or show it
  to the person. The browser must be on the same computer, because the
  sign-in comes back to Backspace there. After 5 minutes without a sign-in
  the command fails (exit code 1) and saves nothing. The JSON answer on
  standard output comes once the sign-in is done and the account checked, as
  in the window. Whole-Dropbox and OneDrive for work or school destinations
  aren't supported yet.
- **Restoring.** Without `--snapshot`, the latest at any of the backup's
  destinations is restored; give at least 8
  characters of a snapshot's id to choose another. `--path` restores one file
  or folder (a path inside the source, such as `letters/to-the-bank.txt`, or
  the same path in full, such as `C:\Users\me\letters\to-the-bank.txt`) and
  can be repeated. The target must be outside the backup's sources and empty,
  unless you add `--overwrite`. On Windows, restored files take the permissions of the
  folder they go to, not the ones saved with them. The answer names the
  destination and the snapshot used, and `unreadDestinations` lists those that
  couldn't be read: a newer snapshot may be there.
- **Running** a backup or a check uses `--run` and `--check` above. They
  return once it has ended.
- **Waiting for the answer.** Every command returns once its work has ended.
  Programs that start it (Python, Node.js, a bash or zsh shell) wait for it and
  get its exit code. On Windows, Backspace is a windowed program, so a shell
  waits only when it reads the output: in PowerShell, pipe it, as in
  `$status = Backspace --status | Out-String | ConvertFrom-Json` (then
  `$LASTEXITCODE` holds the exit code); in Command Prompt, use
  `cmd /c "Backspace --status > status.json"` (a batch file waits by itself).
  Assigning it directly (`$status = Backspace --status`) does not wait.
- **Accents on Windows.** Backspace reads and writes UTF-8. In Windows
  PowerShell, first run
  `$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)`:
  without it, PowerShell sends a `?` for each accent, also in a password. In
  Command Prompt, write them as JSON does (`\u00e9` for é).

Exit codes, for these and the commands above: **0** done (a backup or check
with warnings too, or one with nothing to do); **1** the backup, check, cleanup
or restore ran and failed, or was stopped; **2** wrong arguments, or no backup of that
name; **3** the settings can't be read or come from another version; **4** the
saved passwords are unavailable, or the background service couldn't run it;
**5** the JSON given was refused, and nothing was saved.
