# Windows runtime packaging

Windows releases are framework-dependent single-file applications. Do not
bundle .NET, including indirectly inside an embedded helper. Backspace and
Backspace.config remain in the user's chosen folder. The Microsoft .NET 10
x64 runtime is a separate Windows prerequisite; Avalonia does not require
the Windows Desktop runtime.

## Startup and missing runtime

The small native host is built from `src/Backspace.Host/host.c`. It uses the
SDK's normal apphost and single-file bundle markers, then calls the matching
hostfxr entry point in the same process. This preserves Backspace.exe as the
process identity, which matters for portable paths, updates, single-instance
handling and Windows services. It does not extract a second managed program
into a data folder or wrap the service in a child process.

Runtime discovery uses the machine-wide x64 registration, which .NET's
installers write in the 32-bit view of the registry only, then the standard
Program Files location. On Windows on ARM only the registration is right: the
x64 runtime has a folder of its own there (U463). It does not accept DOTNET_ROOT or the current
directory as a runtime source. In particular, a privileged service must not
load a runtime selected by an unprivileged client's environment.

### Libraries beside the program (U438)

A portable program often runs from Downloads, where a web page can leave a
file. Windows looks for a program's libraries in its own folder first, and so
does .NET for every one it calls, `kernel32.dll` included. A DLL left there
would run inside Backspace, and as the system inside its background service.
Three protections in `host.c`, all before .NET is loaded:

- The host's own libraries come from System32 only
  (`DependentLoadFlags` in its load configuration).
- Backspace doesn't start, and says which file, when its folder holds a DLL
  without a trusted signature named like one in System32, like a Windows API
  set, or like a library a release carries inside its file. Other files, and
  signed ones, change nothing. The program's window and the sign-in start say it
  in a message; the service and commands say it on standard error.
- The libraries inside the file are unpacked by .NET to
  `%TEMP%\.net\Backspace\<id>`. For the service that is
  `C:\Windows\SystemTemp`, which only the system can write to. A Windows
  without that folder (no `GetTempPath2W`) would use `C:\Windows\TEMP`, open to
  every account: the host names the system account's own folder instead.

What each user's own temporary folder holds is trusted like the rest of that
user's profile. `NativeLibraryCopies` removes the copies versions no longer in
use left there.

When a normal interactive launch needs the runtime, Backspace offers setup.
It downloads the pinned official Microsoft installer, checks its SHA-512
against Microsoft's release metadata and verifies its Windows signature.
The verified file remains locked against modification or replacement until
the installer exits; verification and elevation cannot use different bytes.
The installer runs with `/install /passive /norestart`, started from its own
temporary folder (an elevated process cannot see a user's mapped network
drives) on a thread with COM initialized, as ShellExecuteEx requires. Windows
asks for administrator approval; Backspace itself never runs elevated for this.
Setup's messages open on top of other windows, because after the approval
prompt and the installer Backspace no longer has the foreground. Each step
and its Windows error code is appended to
`Backspace.config\logs\runtime-setup.log` beside the program, so a setup that
stops without a visible message can be explained afterwards (U358). Only an
interactive launch writes it. After success, Backspace starts again without
moving its executable or changing its data. A retry marker prevents repeated
automatic setup if installation completes but the runtime still cannot load.
Downloads and installers are disposable and removed after the attempt.
Removing the runtime makes this setup available again on a later launch.
The application itself runs as the signed-in user. Normal use and manual
backups do not require administrator access when .NET 10 is available. The
missing-runtime setup may request administrator approval; optional VSS
snapshots and backups before sign-in also need approval and remain unavailable
without it.

Scheduled operations, service startup, update recovery and other noninteractive
commands must return failure promptly when the runtime is missing. They must
never wait for invisible installation prompts. The missing-executable fallback
is also native, so it can record its warning without .NET.

## Build and maintenance

`scripts/build-native-host.ps1` builds the native host and fallback using the
pinned portable Zig C compiler. The compiler archive's SHA-256 is checked
before extraction. The default development cache is inside the repository's
ignored obj directory; set BACKSPACE_NATIVE_COMPILER to an existing verified
zig.exe to reuse it. No developer tool installation is required.

`src/Backspace.Host/runtime.json` pins the x64 runtime installer URL, version,
release date and SHA-512 from Microsoft's official release metadata. Review
that pin when preparing a release. Download URLs cannot be supplied by the
user or by an update server response at runtime. Runtime updates remain
Microsoft's responsibility once installed; Backspace does not replace an
existing compatible runtime merely to match its installer pin.

Releases are compiled ahead of time (`PublishReadyToRun` in
`Backspace.csproj`, U438) with the runtime still separate: Backspace's own code
and its libraries carry native code beside their usual form, so a start no
longer compiles it. The window first shows about 40% sooner, and the executable
is larger. This does not make the release self-contained.

The Windows release target rejects SelfContained=true. Release scripts and
GitHub Actions must use `--self-contained false`. The unsupported macOS/Linux
publish examples do not use this Windows host.

## Required acceptance

Use an isolated Windows VM, never uninstall a runtime on the developer's
laptop. Test a machine without .NET, a cancelled download, declined UAC,
failed/offline download, an existing compatible runtime, removal followed by
reinstallation, and a damaged download that must not execute. Check that
unattended launches fail without dialogs. Also repeat the actual packaged
update/recovery tests and service startup with this host. A working build or
an existing-runtime launch is not proof of the missing-runtime setup flow.

Run `scripts/test-native-host.ps1 -OutputDirectory <scratch-folder>` for
the native verification checks. It downloads the pinned installer but never
executes it. The actual production verification function must accept the
authentic file, prevent writes and deletion while its lock is held, release
that lock, and reject the deliberately damaged copy. The fixture is deleted
after the test. Use a repository-local scratch folder for review work.

The bundle marker and apphost binding contract are described in Microsoft's
[apphost implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/native/corehost/corehost.cpp)
and [bundle marker](https://github.com/dotnet/runtime/blob/v10.0.0/src/native/corehost/apphost/bundle_marker.cpp).
Their MIT notice is retained in src/Backspace.Host/THIRD-PARTY-NOTICES.
