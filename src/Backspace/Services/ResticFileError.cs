using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Backspace.Services;

/// <summary>
/// restic's record of a file or folder it could not read or write, in plain
/// words (U375, owner 11 December 2026: the log showed restic's own records,
/// "{"message_type":"error","error":{"message":"C:\…: CreateFile
/// \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy8\…: A device which does
/// not exist was specified."}…}", without Verbose). The log keeps restic's
/// record for Verbose and writes this line before it:
/// "[skip] Couldn't read C:\Users\me\Searches: the shadow copy it was read
/// from was gone (Windows deleted it during the backup)".
/// </summary>
internal static class ResticFileError
{
    internal const string Prefix = "[skip] ";

    internal readonly record struct Described(string Item, string Reason, bool ShadowCopyGone, bool IsFile = true, bool ShadowCopyRefused = false)
    {
        public override string ToString() => Item.Length > 0 ? Item + ": " + Reason : Reason;
    }

    /// <summary>The readable line for restic's error record, or null when
    /// the record isn't one.</summary>
    internal static string? Line(JsonElement json)
        => Describe(json) is not { } d ? null : d.IsFile ? Prefix + Verb(json) + " " + d : Prefix + d.Reason;

    private static string Verb(JsonElement json)
        => (json.TryGetProperty("during", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null) switch
        {
            "archival" or "scan" => "Couldn't read",
            "restore" => "Couldn't restore",
            _ => "Problem with",
        };

    internal static Described? Describe(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return null;
        // restic 0.18 and later: {"error":{"message":…}}; earlier: {"message":…}.
        string? message = null;
        if (json.TryGetProperty("error", out var e))
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
            else if (e.ValueKind == JsonValueKind.String) message = e.GetString();
        }
        if (message is null && json.TryGetProperty("message", out var top) && top.ValueKind == JsonValueKind.String) message = top.GetString();
        if (string.IsNullOrWhiteSpace(message)) return null;
        var item = json.TryGetProperty("item", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
        return Describe(item, message.Trim());
    }

    internal static Described Describe(string item, string message)
    {
        // restic couldn't make its shadow copy (U402: Windows deleted it while
        // making it, VSS_E_PROVIDER_VETO): restic reads the files from the
        // disk itself, so files other programs have open can't be read.
        if (message.StartsWith("failed to create snapshot for", StringComparison.OrdinalIgnoreCase))
            return new("", ShadowCopyRefusedText(item, Regex.Match(message, "VSS_E_[A-Z_]+").Value), false, IsFile: false, ShadowCopyRefused: true);
        // Ending the backup, restic deletes its shadow copy: Windows may have
        // deleted it already.
        if (message.StartsWith("failed to delete VSS snapshot", StringComparison.OrdinalIgnoreCase))
            return new("", "The shadow copy of " + item.ToUpperInvariant() + " couldn't be deleted when the backup ended: "
                + (message.Contains("OBJECT_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ? "Windows had already deleted it" : OsError(message)),
                true, IsFile: false);
        if (message.Contains("HarddiskVolumeShadowCopy", StringComparison.OrdinalIgnoreCase)
            && (Has(message, "device which does not exist") || Has(message, "cannot find the path") || Has(message, "cannot find the file")
                || Has(message, "device is not ready") || Has(message, "no such device")))
            return new(item, "the shadow copy it was read from was gone (Windows deleted it during the backup)", true);
        var os = OsError(message);
        var reason = Has(os, "access is denied") || Has(os, "permission denied") ? "access denied"
            : Has(os, "being used by another process") ? "another program has it open"
            : Has(os, "locked a portion of the file") ? "another program has locked part of it"
            : Has(os, "unsupported file type") ? "it isn't a file or folder restic can save (" + os + ")"
            : os;
        return new(item, reason, false);
    }

    /// <summary>"Windows couldn't make a shadow copy of C: (VSS_E_PROVIDER_VETO),
    /// so files were read straight from the disk."</summary>
    internal static string ShadowCopyRefusedText(string item, string code)
    {
        var volume = item.TrimEnd('\\', '/').ToUpperInvariant();
        if (volume.Length == 0) volume = "the disk";
        return code.Length > 0
            ? $"Windows couldn't make a shadow copy of {volume} ({code}), so files were read straight from the disk."
            : $"Windows couldn't make a shadow copy of {volume}, so files were read straight from the disk.";
    }

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

    /// <summary>What the system said, without the paths restic put before it:
    /// "C:\x: CreateFile \\?\…\x: Access is denied." gives "Access is denied".</summary>
    internal static string OsError(string message)
    {
        var text = message.TrimEnd('.', ' ');
        // A Windows path holds ":\", never ": ": the last ": " starts the reason.
        var at = text.LastIndexOf(": ", StringComparison.Ordinal);
        var os = at >= 0 ? text[(at + 2)..].Trim() : text;
        return os.Length == 0 ? text : os;
    }
}
