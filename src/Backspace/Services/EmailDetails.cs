using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// What an email about a warning or a failure adds when you chose to include
/// details (Settings → Email, U419, owner 18 December 2026: "enough details so
/// he doesn't need to open backspace to check if the error can be ignored",
/// but never huge). The files not saved, grouped by reason and folder; then
/// the error lines of the run's log, repeats merged. At most
/// <see cref="MaxLines"/> lines and <see cref="MaxBytes"/> bytes.
/// </summary>
internal static class EmailDetails
{
    internal const int MaxLines = 50;
    internal const int MaxBytes = 20 * 1024;
    private const int MaxLogLines = 15;
    private const int MaxLineLength = 300;
    /// <summary>Only the end of a long log is read.</summary>
    private const int LogTail = 2 * 1024 * 1024;

    internal static string? Text(RunRecord r)
    {
        var parts = new List<string>();
        var problems = ProblemDigest.EmailText(r.Problems, maxLines: 34);
        if (problems is not null) parts.Add(problems);
        // The log's own error lines: why a run failed, or which files a check
        // found wrong. Not repeated after the grouped files.
        var lines = problems is null || r.Status == BackupRunStatus.Failed ? ErrorLines(r.LogPath, MaxLogLines) : [];
        if (lines.Count > 0)
            parts.Add("From the log:" + Environment.NewLine + string.Join(Environment.NewLine, lines.Select(l => "  " + l)));
        if (parts.Count == 0) return null;
        return Bounded("Details" + Environment.NewLine + string.Join(Environment.NewLine + Environment.NewLine, parts));
    }

    /// <summary>The log's error lines, the same line once with how often it
    /// came, the last <paramref name="max"/> of them.</summary>
    internal static List<string> ErrorLines(string? path, int max)
    {
        if (string.IsNullOrEmpty(path)) return [];
        string text;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > LogTail) stream.Seek(-LogTail, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var line in ConsoleLogParser.ParseText(text).Where(l => l.Kind == ConsoleLineKind.Error))
        {
            var said = ConsoleLineClassifier.WithoutRecordTime(line.Text).Trim();
            if (said.Length == 0) continue;
            if (said.Length > MaxLineLength) said = said[..(MaxLineLength - 1)] + "…";
            if (counts.TryGetValue(said, out var n)) { counts[said] = n + 1; order.Remove(said); }
            else counts[said] = 1;
            order.Add(said);
        }
        return order.TakeLast(max).Select(l => counts[l] > 1 ? $"{l} (×{counts[l]:N0})" : l).ToList();
    }

    /// <summary>Within <see cref="MaxLines"/> lines and <see cref="MaxBytes"/> bytes.</summary>
    internal static string Bounded(string text)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var cut = false;
        if (lines.Count > MaxLines) { lines = lines.Take(MaxLines).ToList(); cut = true; }
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (Encoding.UTF8.GetByteCount(sb.ToString()) + Encoding.UTF8.GetByteCount(line) + 2 > MaxBytes) { cut = true; break; }
            sb.AppendLine(line);
        }
        if (cut) sb.AppendLine("(shortened: Activity & logs has everything)");
        return sb.ToString().TrimEnd();
    }
}
