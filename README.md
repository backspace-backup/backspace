<p align="center">
  <img src="docs/logo.svg" width="96" height="96" alt="Backspace logo">
</p>

<h1 align="center">Backspace</h1>

<p align="center">
  <strong>Set-and-forget encrypted backups, powered by restic.</strong><br>
  Back up in three steps. Restore any file from any day. Know that your backups actually work.
</p>

<p align="center">
  <a href="https://github.com/backspace-backup/backspace/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/backspace-backup/backspace?style=flat-square&color=0061FF"></a>
  <a href="LICENSE"><img alt="License: BSD-2-Clause" src="https://img.shields.io/badge/license-BSD--2--Clause-0061FF?style=flat-square"></a>
  <img alt="Windows 11: stable" src="https://img.shields.io/badge/Windows%2011-stable-0061FF?style=flat-square">
  <img alt="Linux and macOS: beta" src="https://img.shields.io/badge/Linux%20%26%20macOS-beta-F59E0B?style=flat-square">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?style=flat-square">
  <a href="https://restic.net"><img alt="Powered by restic" src="https://img.shields.io/badge/powered%20by-restic-2E7D32?style=flat-square"></a>
</p>

<p align="center">
  <a href="https://github.com/backspace-backup/backspace/releases/latest/download/Backspace.exe"><strong>Download for Windows</strong></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/backspace-backup/backspace/releases/latest">Linux &amp; macOS (beta)</a>
  &nbsp;·&nbsp;
  <a href="https://backspace-backup.github.io">Website</a>
  &nbsp;·&nbsp;
  <a href="docs/USER-GUIDE.md">User guide</a>
</p>

<p align="center">
  <img src="docs/screenshots/01-backups-running.png" alt="Backspace showing a backup in progress" width="860">
</p>

Backspace is a friendly desktop app for [restic](https://restic.net), the
proven open-source backup engine. Pick your folders, pick where the backups
go, pick a schedule, and forget about it. Your files are encrypted on your
computer before they leave it, and only what changed is uploaded.

It's one portable `Backspace.exe` with its settings in a folder beside it: no
installer, no account, no subscription.

## Why Backspace

<table>
  <tr>
    <td width="33%" valign="top">
      <h3>🔒 Encrypted and private</h3>
      Everything is encrypted with your password before it leaves your computer.
      Your cloud provider stores data it can't read.
    </td>
    <td width="33%" valign="top">
      <h3>☁️ Your storage, your choice</h3>
      Dropbox, OneDrive, Google Drive, S3-compatible storage, a network share,
      an external drive or a local folder. Sign in to cloud accounts with one click.
    </td>
    <td width="33%" valign="top">
      <h3>⚡ Small and fast</h3>
      Deduplication stores each piece of data once, across every version, so
      each new backup only uploads what changed.
    </td>
  </tr>
  <tr>
    <td valign="top">
      <h3>🕰️ Every file, every day</h3>
      Restore one file or a whole folder from any snapshot, or open a snapshot
      as a read-only drive in File Explorer: its folders list instantly, and a
      file downloads only when you open it.
    </td>
    <td valign="top">
      <h3>✅ Backups you can trust</h3>
      Structure, data and restore checks, each on its own schedule. Restore
      checks recover your files for real, so a broken backup doesn't wait for
      the day you need it.
    </td>
    <td valign="top">
      <h3>🪶 Quiet in the background</h3>
      Lives in the tray like Dropbox and uses next to no CPU between backups.
      One click on administrator access and it includes open files (Windows
      snapshots, VSS) and runs before you sign in.
    </td>
  </tr>
  <tr>
    <td valign="top">
      <h3>🔋 Battery and data-plan aware</h3>
      Run only on AC power, only on an unmetered connection, or both. A drive
      on this computer is backed up even offline; the cloud catches up as
      soon as the network allows.
    </td>
    <td valign="top">
      <h3>📋 Logs you can read</h3>
      Every backup, check and cleanup says what it did, step by step, and how
      it ended. restic's full output is one click away.
    </td>
    <td valign="top">
      <h3>🧭 Easy or advanced</h3>
      A three-step wizard for the everyday case; every restic setting, filter
      rule and schedule when you want them.
    </td>
  </tr>
</table>

Scripts and AI agents can set up, check and restore backups too: JSON
commands, passwords on standard input, documented exit codes
([command line](docs/USER-GUIDE.md#for-scripts-and-ai-agents)).

## Set up a backup in three steps

<table>
  <tr>
    <td width="33%"><img src="docs/screenshots/08-onboarding-sources.png" alt="Step 1: choose folders"></td>
    <td width="33%"><img src="docs/screenshots/09-onboarding-destination.png" alt="Step 2: choose a destination"></td>
    <td width="33%"><img src="docs/screenshots/10-onboarding-schedule.png" alt="Step 3: choose a schedule"></td>
  </tr>
  <tr>
    <td align="center"><strong>1.</strong> Choose what to protect</td>
    <td align="center"><strong>2.</strong> Choose where it goes</td>
    <td align="center"><strong>3.</strong> Choose when it runs</td>
  </tr>
</table>

The default schedule runs daily at 8 PM and keeps daily versions for a week,
weekly for a month, monthly for three months and yearly for a year. Change any
of it in the wizard or later.

## Restore exactly what you need

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/04-restore-pick.png" alt="Choose a moment in time"></td>
    <td width="50%"><img src="docs/screenshots/05-restore-files.png" alt="Tick the folders and files to restore"></td>
  </tr>
  <tr>
    <td align="center">Choose a moment in time</td>
    <td align="center">Tick the folders and files you want back, or search the whole revision</td>
  </tr>
</table>

Choose where the files land, whether to replace what's there and whether to
keep the original folders. Pause, resume or cancel at any time: cancelling
puts your original files back.

## Get started

1. [Download `Backspace.exe`](https://github.com/backspace-backup/backspace/releases/latest/download/Backspace.exe). The
   [release page](https://github.com/backspace-backup/backspace/releases/latest) shows its SHA-256.
2. Put it in the folder where you want to keep Backspace, such as your Documents
   folder. Its settings are created beside it.
3. Open `Backspace.exe`. On first start it downloads its engines (restic and
   rclone) from their own projects into `%LOCALAPPDATA%\Backspace\bin`,
   checked against fingerprints built into `Backspace.exe`. The wizard then sets
   up your first backup.

Backspace needs Microsoft .NET 10. If it's missing, Backspace offers to
install it on first launch.

Windows shows "Unknown publisher" when Backspace asks for administrator access,
because `Backspace.exe` isn't code-signed yet.

## How it runs

- **Starts with Windows** and waits in the tray. Close the window and backups
  keep running on schedule.
- **Quit** from the tray stops Backspace completely, background service
  included, until you open it again, sign in again or restart. Nothing runs
  behind your back.
- **Administrator access** (optional, approved when you turn it on) installs a small background
  service that runs as Windows itself and changes no file or folder permission.
  Backups then include files that other programs have open (Windows snapshots,
  VSS) and run even before you sign in. Later changes and updates never ask
  again.
- **Portable**: your settings, history and saved passwords live in
  `Backspace.config` next to the app. Saved passwords are in one file locked
  with a password you choose (Backspace asks for it the first time one is
  saved). Copy both to move to a new computer and enter that password once
  there. If the folder is lost with the computer, **Get my backups back**
  brings your settings back from a copy kept with your backups, asking only
  for those backups' own password when they have one.
- **For two backups or fifty**: a card each, or a list with one row each that
  you can search, filter and sort, and run several from at once.
- **In your language**: English, French, Spanish, Italian, German and
  Brazilian Portuguese. Backspace follows the computer's language, or the one
  you pick in Settings > Appearance.

Read the [user guide](docs/USER-GUIDE.md) for schedules and their conditions,
checks, alerts and every other detail.

## Status

Each release's code runs the full test suite (about 3,000 tests) and a real
20,000-file backup and restore with every file compared. While releases are
fast-tracked, these may finish just after a release is published; any failure
is fixed in the next one. Live backups and restores on Dropbox, OneDrive and
Google Drive, and scheduled backups before sign-in in an isolated Windows 11
virtual machine, have been run on earlier builds.

| | |
|---|---|
| **Windows 11** | Stable: supported, tested, and running real backups every day |
| **Windows 10** | Not tested yet |
| **Windows on ARM** | Not native: Backspace and its backup engine are x64 programs, run by Windows' own emulation. Everything works the same, a little slower. There is no ARM build of Backspace for Windows |
| **Linux, macOS** | Beta. The automated test suite runs on both after every change. Every feature works there too ([what differs](docs/PLATFORM-PARITY.md)). We're looking for early testers: [download it](https://github.com/backspace-backup/backspace/releases/latest) (Linux x64 or ARM, Mac with Apple silicon or Intel; on a Mac, the first time, open it, choose Done, then System Settings > Privacy & Security > Open Anyway; on macOS 14 or older, right-click it and choose Open), try your own backups and restores, and [open an issue](https://github.com/backspace-backup/backspace/issues) with what works and what doesn't |
| **OneDrive for Business** | Not supported yet |
| **Network shares** | Without administrator access, backed up while you are signed in, without Windows snapshots. With it, backed up in the background like other destinations, using the share's user name and password saved with the destination (required then) |

> [!WARNING]
> **No warranty.** Backup software is provided "as is" and may fail to run,
> miss schedules or fail to restore. The authors are not liable for data loss or
> other damage. You are responsible for verifying your backups, testing restores
> and keeping redundant copies of important data (the 3-2-1 rule: three copies,
> two media, one off-site). See [LICENSE](LICENSE).

## Coming from Duplicacy?

[backspace-import](https://github.com/backspace-backup/backspace-import) moves a
Duplicacy setup into Backspace: its folders, destinations, filters (converted
to restic rules with the same meaning) and retention settings. It shows what it
would create first. Your Duplicacy storage and its history stay untouched.

## Building from source

You need the .NET 10 SDK. The build downloads the restic and rclone binaries
it bundles from their official releases (pass `-p:SkipEngineDownload=true` to
build offline with binaries you place under `src/Backspace/Assets/`).

```bash
# Windows, full feature set
dotnet publish src/Backspace -c Release -r win-x64 --self-contained false -f net10.0-windows
# → bin/Release/net10.0-windows/win-x64/publish/Backspace.exe

# macOS (osx-arm64 or osx-x64) and Linux (linux-x64): beta, testers wanted
dotnet publish src/Backspace -c Release -r linux-x64 --self-contained -f net10.0 -p:PublishSingleFile=true
```

`launch-debug.bat` and `launch-release.bat` (or the `.sh` versions) build and
open the app; add `--build-only` to only build. The release script publishes
into `dist` and keeps its portable configuration. The debug launcher turns on
verbose logs under `Backspace.config/logs/app`. If a build reports files in
use, choose **Quit** in the app using that output and retry.

Releases follow [the release checklist](docs/RELEASING.md) for the exact
commit. [Contributing](CONTRIBUTING.md), [architecture](docs/ARCHITECTURE.md)
and [testing](docs/TESTING.md) cover the rest.

## License

Backspace is open source under the [BSD 2-Clause License](LICENSE), the same
license as restic. It covers Backspace's own source code; the bundled restic
and rclone binaries are distributed under their own projects' terms.

## Acknowledgments

Backspace stands on excellent open-source work:

- [restic](https://restic.net) by Alexander Neumann, the backup engine that
  does the hard part.
- [rclone](https://rclone.org) by Nick Craig-Wood, which connects restic to
  Dropbox, OneDrive and Google Drive.
- [Avalonia](https://avaloniaui.net/), the cross-platform UI framework.
