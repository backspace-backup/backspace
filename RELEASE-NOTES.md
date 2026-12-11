## What's new in 1.6.8

- **While a backup runs, the banner keeps its last result.** A backup that finished with warnings stays a warning until its new run ends, instead of dropping out of the banner, which then said "All 2 backups are healthy" of 3. **Last successful run** is the last run that succeeded, never "now" for one still running.
- **A check that failed once no longer keeps a backup red for good.** If a check you ran by hand (for example a restore check of every file) failed, the backup turns green again once every check it runs on its schedule has passed since. Until then it stays red, and the hover on Backup health still mentions the earlier failure.
- **Settings are kept safe across versions.** Before an update changes the settings' format, Backspace keeps a copy of them. Settings saved by a newer version are never rewritten in an older format: Backspace says which version to install and leaves them untouched. If settings are ever too old for a version to update, it names the version to install first.

### From 1.6.7

- **Fixed: when Windows deleted a backup's shadow copy partway, Backspace didn't back up again.** It should start again at once from a new shadow copy, but it looked for the engine's "couldn't read" messages in the wrong place, so the backup ended with a warning and without the files it hadn't read yet (about half of a C: drive in one case). Windows deletes a shadow copy when the disk is too busy for it to grow in time.
- **The log says in plain words which files couldn't be read, and why.** Each is one amber line, such as **Couldn't read C:\Users\me\Searches: the shadow copy it was read from was gone (Windows deleted it during the backup)** or **…: another program has it open**, and the run's result gives how many there were, with the first and its reason, instead of "Partial backup, some files may not have been read completely". The engine's own records show with **Verbose**.
- **A backup with no sources yet shows Add sources… again,** with the + icon; once it has sources the button is **Change sources…** with a pencil.
- **Restores and checks give the time left the way backups do:** **under a minute left**, then **about 3m left**, rounded up, instead of counting down seconds.
