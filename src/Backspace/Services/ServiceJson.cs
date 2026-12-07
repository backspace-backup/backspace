using System.Text.Json;
using System.Text.Json.Serialization;

namespace Backspace.Services;

/// <summary>The background service's JSON rules, on every system: strict for
/// what is asked of it, tolerant for what one version reads that another wrote
/// (U328: an app and its service run different versions during an update).</summary>
internal static class ServiceJson
{
    internal static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    internal static readonly JsonSerializerOptions Tolerant = new(Strict) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };
}
