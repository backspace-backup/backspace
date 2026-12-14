using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Backspace.Services;

/// <summary>
/// Whether Windows deleted a shadow copy since a moment: the System log's
/// volsnap events 25 (its storage could not grow in time), 35 (not enough
/// storage) and 36 (storage limit). Read with wevtutil, which every Windows
/// has, as XML, so the answer doesn't depend on Windows' language (owner, 2
/// December 2026: local_c's backup lost its shadow copy to event 25 and
/// missed about 30% of its files).
/// </summary>
internal static class WindowsShadowCopyLoss
{
    internal sealed record Loss(string Volume, string Reason, DateTime AtUtc, int EventId = 0);

    /// <summary>Event IDs and what they mean, in the backup's words.</summary>
    internal static string? ReasonOf(int eventId) => eventId switch
    {
        25 => "its storage could not grow in time while the disk was busy",
        35 => "there was not enough room for shadow copies",
        36 => "the space allowed for shadow copies was full",
        _ => null,
    };

    /// <summary>The first loss since <paramref name="sinceUtc"/>, or null
    /// (none, or the log could not be read).</summary>
    internal static Loss? Since(DateTime sinceUtc)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var since = sinceUtc.AddSeconds(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in new[] { "qe", "System",
                $"/q:*[System[Provider[@Name='volsnap'] and (EventID=25 or EventID=35 or EventID=36) and TimeCreated[@SystemTime>='{since}']]]",
                "/c:5", "/f:xml" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000)) { try { process.Kill(); } catch (InvalidOperationException) { } return null; }
            return process.ExitCode == 0 ? Parse(output.Result) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppLogger.For(nameof(WindowsShadowCopyLoss)).Information(ex, "Could not read whether Windows deleted a shadow copy");
            return null;
        }
    }

    /// <summary>The first loss in wevtutil's XML events (not one document: one
    /// &lt;Event&gt; after another).</summary>
    internal static Loss? Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var root = XElement.Parse("<Events>" + xml + "</Events>");
            XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
            foreach (var e in root.Elements(ns + "Event"))
            {
                var system = e.Element(ns + "System");
                if (!int.TryParse(system?.Element(ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                    || ReasonOf(id) is not { } reason) continue;
                var volume = e.Element(ns + "EventData")?.Elements(ns + "Data").FirstOrDefault(d => (string?)d.Attribute("Name") == "VolumeName")?.Value;
                var at = DateTime.TryParse((string?)system!.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when) ? when : DateTime.UtcNow;
                return new(string.IsNullOrWhiteSpace(volume) ? "a disk" : volume.Trim(), reason, at, id);
            }
        }
        catch (System.Xml.XmlException) { }
        return null;
    }
}
