using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Backspace.Models;

namespace Backspace.Services.Platform.Windows;

/// <summary>The background service's strict JSON rules and the run it was
/// asked for. The desktop supplies only a backup ID and an operation, never
/// configuration bytes, a command line, a working directory or a restore
/// target; the service reads the saved settings itself (SystemServiceRuns).</summary>
internal static class ServiceRunAuthorization
{
    internal const int MaximumApprovalBytes = 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    /// <summary>What one version reads that another may have written: the
    /// service's replies and activity read by the app, the service's own
    /// records, and the saved settings. The app and its service run different
    /// versions while an update is installed or rolled back, and a field the
    /// newer one added must not stop the older one (U328, the owner's copy,
    /// 5 December 2026: 1.1.89 could neither quit nor update because the 1.1.91
    /// service's progress had a new "whole" field). Requests to the service
    /// stay strict.</summary>
    internal static readonly JsonSerializerOptions Tolerant = new(Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    internal sealed record AuthorizedRun(string Revision, Backup Backup, AppConfig Configuration, RunKind Kind);

    internal static void RejectDuplicateProperties(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        var objects = new System.Collections.Generic.Stack<System.Collections.Generic.HashSet<string>>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
            else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
            else if (reader.TokenType == JsonTokenType.PropertyName && !objects.Peek().Add(reader.GetString()!))
                throw new InvalidDataException("Duplicate JSON properties are not permitted in service requests or approvals.");
        }
    }
}
