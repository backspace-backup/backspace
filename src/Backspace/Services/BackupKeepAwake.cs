using System;
using System.Diagnostics;
using System.Threading;

namespace Backspace.Services;

/// <summary>
/// U387 A (owner, 14 December 2026, "A OK for your proposal"): while a
/// backup runs, and only on mains power, the computer doesn't go to sleep by
/// itself. Only the sleep a computer starts when idle is held off: closing
/// the lid, the power button or choosing Sleep still sleep at once, and
/// Backspace carries on after waking as before. On battery nothing is held,
/// and a hold taken on mains is let go within a minute of unplugging.
/// <list type="bullet">
/// <item>Windows: a system-required power request (<c>WindowsKeepAwake</c>).</item>
/// <item>macOS: <c>caffeinate -i</c>, tied to Backspace's process.</item>
/// <item>Linux: systemd-logind's idle inhibitor (<c>systemd-inhibit --what=idle</c>),
/// tied to Backspace's process; where systemd-inhibit is missing nothing is
/// held, and the run's log says so once.</item>
/// </list>
/// </summary>
internal sealed class BackupKeepAwake
{
    /// <summary>The one every backup of this process shares.</summary>
    internal static readonly BackupKeepAwake Shared = new(ScheduleConditions.OnBattery, HoldOnThisSystem, TimeSpan.FromMinutes(1));

    private readonly object Gate = new();
    private int _runs;
    private IDisposable? _hold;
    private Timer? _timer;
    private bool _unavailableLogged;
    private readonly Func<bool> OnBattery;
    private readonly Func<string, IDisposable?> Hold;
    private readonly TimeSpan LookEvery;

    /// <param name="onBattery">On battery now.</param>
    /// <param name="hold">Takes the system's hold; null when the system has none.</param>
    /// <param name="lookEvery">How often the power source is looked at while a backup runs.</param>
    internal BackupKeepAwake(Func<bool> onBattery, Func<string, IDisposable?> hold, TimeSpan lookEvery)
        => (OnBattery, Hold, LookEvery) = (onBattery, hold, lookEvery);

    /// <summary>The reason shown by the system (<c>powercfg /requests</c>, <c>pmset -g assertions</c>, <c>systemd-inhibit --list</c>).</summary>
    internal const string Reason = "Backspace is running a backup";

    /// <summary>Held while a backup runs; dispose when it ends. Several
    /// backups at once share one hold.</summary>
    internal static IDisposable Begin() => Shared.Start();

    /// <summary>Held until disposed (see <see cref="Begin"/>).</summary>
    internal IDisposable Start()
    {
        lock (Gate)
        {
            if (++_runs == 1) _timer = new Timer(_ => Refresh(), null, TimeSpan.Zero, LookEvery);
        }
        return new Run(this);
    }

    /// <summary>A hold is taken now (for tests and the log).</summary>
    internal bool Holding { get { lock (Gate) return _hold is not null; } }

    /// <summary>Takes or lets go of the hold as the power source says.</summary>
    internal void Refresh()
    {
        lock (Gate)
        {
            var wanted = _runs > 0 && !SafeOnBattery();
            if (wanted && _hold is null)
            {
                try { _hold = Hold(Reason); }
                catch (Exception ex) { AppLogger.For(nameof(BackupKeepAwake)).Debug(ex, "Keeping the computer awake failed"); }
                if (_hold is null && !_unavailableLogged)
                {
                    _unavailableLogged = true;
                    AppLogger.For(nameof(BackupKeepAwake)).Information("This system offers no way to keep the computer from sleeping by itself during a backup; a backup cut by sleep carries on after waking.");
                }
            }
            else if (!wanted && _hold is not null)
            {
                _hold.Dispose();
                _hold = null;
            }
        }
    }

    private bool SafeOnBattery()
    {
        try { return OnBattery(); }
        catch (Exception) { return false; }
    }

    private void End()
    {
        Timer? timer = null;
        lock (Gate)
        {
            if (_runs == 0 || --_runs > 0) return;
            timer = _timer;
            _timer = null;
            _hold?.Dispose();
            _hold = null;
        }
        timer?.Dispose();
    }

    private sealed class Run(BackupKeepAwake owner) : IDisposable
    {
        private int _ended;
        public void Dispose() { if (Interlocked.Exchange(ref _ended, 1) == 0) owner.End(); }
    }

    /// <summary>The system's own hold; null where it has none.</summary>
    internal static IDisposable? HoldOnThisSystem(string reason)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return Platform.Windows.WindowsKeepAwake.Start(reason);
#endif
        var pid = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Both end by themselves when Backspace does, so a hold never outlives it.
        if (OperatingSystem.IsMacOS()) return HelperProcess.Start("caffeinate", "-i", "-w", pid);
        if (OperatingSystem.IsLinux())
            return HelperProcess.Start("systemd-inhibit", "--what=idle", "--who=Backspace", "--why=" + reason, "--mode=block",
                "tail", "--pid=" + pid, "-f", "/dev/null");
        return null;
    }

    /// <summary>A helper program that holds the computer awake for as long as it runs.</summary>
    private sealed class HelperProcess : IDisposable
    {
        private readonly Process _process;
        private HelperProcess(Process process) => _process = process;

        internal static HelperProcess? Start(string program, params string[] args)
        {
            try
            {
                var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in args) start.ArgumentList.Add(a);
                var process = Process.Start(start);
                if (process is null) return null;
                _ = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
                // Refused at once (no session bus, not allowed): nothing held.
                if (process.WaitForExit(300)) { process.Dispose(); return null; }
                return new HelperProcess(process);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _process.Dispose();
        }
    }
}
