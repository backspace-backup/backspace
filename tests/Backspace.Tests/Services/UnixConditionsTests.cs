using System;
using System.IO;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U331 (owner, 6 December 2026: feature parity across platforms):
/// "Run only while on AC power" and "Run only while on an unmetered
/// connection" were shown on macOS and Linux and did nothing there.</summary>
public sealed class UnixConditionsTests
{
    private static string Supply(TempWorkspace ws, string name, params (string File, string Text)[] files)
    {
        var folder = Path.Combine(ws.Root, "power_supply", name);
        Directory.CreateDirectory(folder);
        foreach (var (file, text) in files) File.WriteAllText(Path.Combine(folder, file), text + "\n");
        return Path.Combine(ws.Root, "power_supply");
    }

    [Fact]
    public void A_linux_laptop_is_on_battery_when_its_charger_is_unplugged()
    {
        using var ws = new TempWorkspace("power");
        Supply(ws, "BAT0", ("type", "Battery"), ("status", "Discharging"));
        var root = Supply(ws, "AC", ("type", "Mains"), ("online", "0"));
        Assert.True(UnixConditions.LinuxOnBattery(root));
        File.WriteAllText(Path.Combine(root, "AC", "online"), "1\n");
        Assert.False(UnixConditions.LinuxOnBattery(root));
    }

    [Fact]
    public void A_desktop_and_a_mouse_battery_are_never_on_battery()
    {
        using var ws = new TempWorkspace("power-desktop");
        var root = Supply(ws, "hidpp_battery_0", ("type", "Battery"), ("scope", "Device"), ("status", "Discharging"));
        Assert.False(UnixConditions.LinuxOnBattery(root));
        Assert.Null(UnixConditions.LinuxOnBattery(Path.Combine(ws.Root, "missing")));
        // A laptop whose kernel lists no charger: its battery's state decides.
        Supply(ws, "BAT1", ("type", "Battery"), ("status", "Charging"));
        Assert.False(UnixConditions.LinuxOnBattery(root));
        File.WriteAllText(Path.Combine(root, "BAT1", "status"), "Discharging\n");
        Assert.True(UnixConditions.LinuxOnBattery(root));
    }

    [Fact]
    public void Macos_pmset_and_networkmanager_answers_are_read()
    {
        Assert.True(UnixConditions.MacOnBattery("Now drawing from 'Battery Power'\n -InternalBattery-0 (id=1234)\t87%; discharging"));
        Assert.False(UnixConditions.MacOnBattery("Now drawing from 'AC Power'\n -InternalBattery-0 (id=1234)\t100%; charged"));
        Assert.True(UnixConditions.NetworkManagerMetered("method return time=1 sender=:1.5\n   variant       uint32 1\n"));
        Assert.True(UnixConditions.NetworkManagerMetered("   variant       uint32 3"));
        Assert.False(UnixConditions.NetworkManagerMetered("   variant       uint32 4"));
        Assert.False(UnixConditions.NetworkManagerMetered("   variant       uint32 2"));
        Assert.Null(UnixConditions.NetworkManagerMetered("   variant       uint32 0"));
        Assert.Null(UnixConditions.NetworkManagerMetered("Error org.freedesktop.DBus.Error.ServiceUnknown"));
    }

    /// <summary>On GitHub's macOS and Linux machines (plugged in), this
    /// system's own answer is read: macOS's pmset, Linux's kernel list.</summary>
    [Fact]
    public void This_system_s_power_is_read()
    {
        var onBattery = UnixConditions.OnBattery();
        if (OperatingSystem.IsWindows()) { Assert.Null(onBattery); return; }
        Assert.NotNull(onBattery);
    }

    /// <summary>U335: macOS answers through its Network framework (the
    /// callback block built by hand); GitHub's Mac is on an ordinary wired
    /// connection, so not metered, and the answer says why.</summary>
    [Fact]
    public void Macos_says_whether_the_connection_is_metered()
    {
        if (!OperatingSystem.IsMacOS()) { Assert.Null(MacNetworkPath.Metered()); return; }
        Assert.False(UnixConditions.Metered());
        Assert.True(UnixConditions.CanTellMetered);
        Assert.Equal("an ordinary connection", MacNetworkPath.Detail);
        // Asked again, the running monitor answers at once.
        Assert.False(MacNetworkPath.Metered());
    }
}
