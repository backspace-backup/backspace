using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Backspace.Services;

/// <summary>
/// How long Windows spent in Modern Standby (S0 low power idle) between two
/// moments: the System log's Kernel-Power events 506 (entering) and 507
/// (exiting), read with wevtutil as XML, so the answer doesn't depend on
/// Windows' language. Most laptops sold since 2020 sleep this way instead of
/// S3, and Windows counts that time as awake in both clocks
/// <see cref="SleepWake"/> compares: on this computer, 39 hours of standby in
/// 28 periods since its start read as 0 minutes asleep (14 December 2026).
/// A backup on a second laptop then advanced a few files at each wake-up every
/// 28 minutes for hours, and its log said the computer had slept 1 minute (U387).
/// </summary>
internal static class WindowsModernStandby
{
    internal const int Entering = 506, Exiting = 507;

    /// <summary>Time in Modern Standby between <paramref name="fromUtc"/> and
    /// <paramref name="toUtc"/>; zero when none, or the log could not be read.</summary>
    internal static TimeSpan Between(DateTime fromUtc, DateTime toUtc)
    {
        if (!OperatingSystem.IsWindows() || toUtc <= fromUtc) return TimeSpan.Zero;
        try
        {
            // From a day before: a standby that began before the attempt (not
            // possible while it ran, but harmless) is cut at its start.
            var since = fromUtc.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in new[] { "qe", "System",
                $"/q:*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID={Entering} or EventID={Exiting}) and TimeCreated[@SystemTime>='{since}']]]",
                "/c:2000", "/f:xml" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return TimeSpan.Zero;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000)) { try { process.Kill(); } catch (InvalidOperationException) { } return TimeSpan.Zero; }
            return process.ExitCode == 0 ? Total(Parse(output.Result), fromUtc, toUtc) : TimeSpan.Zero;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppLogger.For(nameof(WindowsModernStandby)).Information(ex, "Could not read Windows' standby times");
            return TimeSpan.Zero;
        }
    }

    /// <summary>The entering and exiting events in wevtutil's XML (one
    /// &lt;Event&gt; after another, not one document), oldest first.</summary>
    internal static List<(int Id, DateTime AtUtc)> Parse(string xml)
    {
        var events = new List<(int, DateTime)>();
        if (string.IsNullOrWhiteSpace(xml)) return events;
        try
        {
            var root = XElement.Parse("<Events>" + xml + "</Events>");
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
            foreach (var e in root.Elements(ns + "Event"))
            {
                var system = e.Element(ns + "System");
                if (!int.TryParse(system?.Element(ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                    || id is not (Entering or Exiting)) continue;
                if (!DateTime.TryParse((string?)system!.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) continue;
                events.Add((id, at));
            }
        }
        catch (System.Xml.XmlException) { }
        return events.OrderBy(e => e.Item2).ToList();
    }

    /// <summary>The standby periods (an entering event up to the next exiting
    /// one), each cut to the window. An entering event without its exit is
    /// not counted: the computer is awake now, so the log missed it.</summary>
    internal static TimeSpan Total(IReadOnlyList<(int Id, DateTime AtUtc)> events, DateTime fromUtc, DateTime toUtc)
    {
        var total = TimeSpan.Zero;
        DateTime? entered = null;
        foreach (var (id, at) in events)
        {
            if (id == Entering) entered ??= at;
            else if (entered is { } began)
            {
                var from = began < fromUtc ? fromUtc : began;
                var to = at > toUtc ? toUtc : at;
                if (to > from) total += to - from;
                entered = null;
            }
        }
        return total;
    }
}
