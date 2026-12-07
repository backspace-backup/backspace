using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// "Run only while on AC power" and "Run only while on an unmetered
/// connection" on macOS and Linux (U331, owner, 6 December 2026: "It is a
/// systemic failure that you did not ensure feature parity across platforms").
/// Both boxes were shown there and did nothing: the computer was never seen on
/// battery, nor a connection metered.
/// <list type="bullet">
/// <item>Power, Linux: the power supplies the kernel lists
/// (<c>/sys/class/power_supply</c>); macOS: <c>pmset -g ps</c>.</item>
/// <item>Metered, Linux: NetworkManager's own answer (its <c>Metered</c>
/// property, set by the person or guessed from a phone's hotspot); macOS: its
/// Network framework (an expensive or constrained path, <see cref="MacNetworkPath"/>).
/// On Linux without NetworkManager the box is greyed with the reason
/// (<see cref="CanTellMetered"/>).</item>
/// </list>
/// Null means "can't be told": treated as plugged in and unmetered.
/// </summary>
internal static class UnixConditions
{
    internal static string PowerSupplyRoot = "/sys/class/power_supply";

    /// <summary>Whether this computer runs on its battery now.</summary>
    internal static bool? OnBattery()
    {
        if (OperatingSystem.IsLinux()) return LinuxOnBattery(PowerSupplyRoot);
        if (OperatingSystem.IsMacOS()) return Run("pmset", "-g", "ps") is { } ps ? MacOnBattery(ps) : null;
        return null;
    }

    /// <summary>From the kernel's power supplies: on battery when a battery
    /// of the computer's own is there and no charger is online.</summary>
    internal static bool? LinuxOnBattery(string root)
    {
        if (!Directory.Exists(root)) return null;
        bool battery = false, discharging = false, charger = false, online = false;
        foreach (var supply in Directory.EnumerateDirectories(root))
        {
            var type = Read(supply, "type");
            if (type == "Battery")
            {
                // A mouse's or a headset's battery says nothing of the computer.
                if (Read(supply, "scope") == "Device") continue;
                battery = true;
                if (Read(supply, "status") == "Discharging") discharging = true;
            }
            else if (type is not null && Read(supply, "online") is { } state)
            {
                charger = true;
                if (state == "1") online = true;
            }
        }
        if (!battery) return false; // A desktop: always on mains.
        return charger ? !online : discharging;
    }

    /// <summary>From <c>pmset -g ps</c>: "Now drawing from 'Battery Power'".</summary>
    internal static bool MacOnBattery(string pmset) => pmset.Contains("'Battery Power'", StringComparison.Ordinal);

    /// <summary>Whether the connection is metered now; null when this computer
    /// doesn't say.</summary>
    internal static bool? Metered()
    {
        if (OperatingSystem.IsMacOS()) return MacNetworkPath.Metered();
        if (!OperatingSystem.IsLinux()) return null;
        return Run("dbus-send", "--system", "--print-reply", "--reply-timeout=3000", "--dest=org.freedesktop.NetworkManager",
            "/org/freedesktop/NetworkManager", "org.freedesktop.DBus.Properties.Get",
            "string:org.freedesktop.NetworkManager", "string:Metered") is { } reply ? NetworkManagerMetered(reply) : null;
    }

    /// <summary>NetworkManager's Metered: 1 yes, 3 guessed yes; 2 and 4 no;
    /// 0 unknown.</summary>
    internal static bool? NetworkManagerMetered(string reply)
    {
        var at = reply.LastIndexOf("uint32", StringComparison.Ordinal);
        if (at < 0 || !int.TryParse(reply[(at + 6)..].Trim(), out var value)) return null;
        return value switch { 1 or 3 => true, 2 or 4 => false, _ => null };
    }

    /// <summary>This computer says whether its connection is metered.</summary>
    internal static bool CanTellMetered => _canTell ??= Metered() is not null;
    private static bool? _canTell;

    private static string? Read(string folder, string name)
    {
        try { return File.ReadAllText(Path.Combine(folder, name)).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? Run(string program, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5_000)) { try { p.Kill(); } catch (InvalidOperationException) { } return null; }
            return p.ExitCode == 0 && output.Wait(1_000) ? output.Result : null;
        }
        // Not installed (no NetworkManager, say): can't be told.
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    private static string Why() => OperatingSystem.IsMacOS() ? "macOS says: " + MacNetworkPath.Detail : "NetworkManager says the connection is metered";

    /// <summary>The metered watch of a running backup: a look every
    /// <see cref="MeteredNetworkWatchdog.PollWhenUnmeteredSeconds"/>, as on
    /// Windows between its notifications.</summary>
    internal static async Task WatchMeteredAsync(MeteredNetworkWatchdog host, System.Threading.CancellationToken ct)
    {
        bool? last = null;
        while (!ct.IsCancellationRequested)
        {
            var now = Metered() ?? false;
            var source = OperatingSystem.IsMacOS() ? "macOS: " + MacNetworkPath.Detail : now ? "NetworkManager: metered" : "NetworkManager: not metered";
            host.RaiseStatus(source);
            if (now != last)
            {
                last = now;
                if (now)
                {
                    host.Logger.Warning("Metered network detected — backup will be aborted: {Detail}", Why());
                    host.RaiseMeteredDetected(Why());
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(now ? host.PollWhenMeteredSeconds : host.PollWhenUnmeteredSeconds), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
}
