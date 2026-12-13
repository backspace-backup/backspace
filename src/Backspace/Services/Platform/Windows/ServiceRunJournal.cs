using System;
using System.IO;
using System.Text.Json;

namespace Backspace.Services.Platform.Windows;

/// <summary>Retain terminal run receipts so a quick subsequent run cannot
/// replace the result a scheduled dispatcher is still waiting to collect.</summary>
internal sealed class ServiceRunJournal(string dataDirectory)
{
    internal void Save(byte[] bytes)
    {
        var result = Parse(bytes);
        if (result.RunId is not null && IsTerminal(result.State))
        {
            var directory = Path.Combine(dataDirectory, "service-run-receipts");
            Directory.CreateDirectory(directory);
            WriteAtomic(Path.Combine(directory, result.RunId + ".json"), bytes);
            PruneOldReceipts(directory);
        }
        WriteAtomic(Path.Combine(dataDirectory, "service-run-status.json"), bytes);
    }

    internal byte[]? ReadFinished(string runId)
    {
        if (!Guid.TryParseExact(runId, "N", out _)) throw new InvalidDataException("Invalid run identity.");
        var path = Path.Combine(dataDirectory, "service-run-receipts", runId + ".json");
        using var file = OpenIfPresent(path);
        if (file is null) return null;
        if (file.Length is <= 0 or > 4096) throw new InvalidDataException("Invalid run receipt size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var result = Parse(bytes);
        if (result.RunId != runId || !IsTerminal(result.State))
            throw new InvalidDataException("The saved receipt does not match this finished run.");
        return bytes;
    }

    /// <summary>How long a finished run's receipt waits to be collected: the
    /// window or command line asks within moments of the run's end.</summary>
    internal static readonly TimeSpan ReceiptKept = TimeSpan.FromDays(7);

    /// <summary>One receipt per run piled up for ever in the portable folder
    /// (review, 30 November 2026): one a week old has long been collected or
    /// never will be.</summary>
    internal static void PruneOldReceipts(string directory)
    {
        try
        {
            var cutoff = DateTime.UtcNow - ReceiptKept;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) continue;
                try { if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            // A receipt whose writing was cut short leaves its temporary file
            // ("<run>.json….tmp"): a week old, it is never finished (U390).
            foreach (var file in Directory.EnumerateFiles(directory, "*.tmp"))
            {
                var name = Path.GetFileName(file);
                if (name.Length < 37 || !Guid.TryParseExact(name[..32], "N", out _) || !name[32..].StartsWith(".json", StringComparison.Ordinal)) continue;
                try { if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static FileStream? OpenIfPresent(string path)
    {
        try { return FileAccessRetry.Get(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    private static bool IsTerminal(string state) => state is "completed" or "failed" or "failed-to-start" or "interrupted";
    private static ServiceScheduledRun.Response Parse(byte[] bytes)
    {
        var result = JsonSerializer.Deserialize<ServiceScheduledRun.Response>(bytes, ServiceRunAuthorization.Tolerant)
            ?? throw new InvalidDataException("Missing run receipt.");
        if (result.Version != 1 || result.Error is not null
            || (result.RunId is not null && !Guid.TryParseExact(result.RunId, "N", out _)))
            throw new InvalidDataException("Invalid run receipt.");
        return result;
    }
    private static void WriteAtomic(string path, byte[] bytes) => ServiceNotificationQueue.WriteRecord(path, bytes);
}
