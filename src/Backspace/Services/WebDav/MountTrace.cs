using System;
using System.Threading;

namespace Backspace.Services.WebDav;

/// <summary>Where a request to the mount's WebDAV server has got to (U333):
/// the server's list of requests in flight shows each one's last step, so a
/// read that never answers says what it waits for.</summary>
internal static class MountTrace
{
    private static readonly AsyncLocal<Action<string>?> _current = new();

    /// <summary>Steps noted in this flow go to <paramref name="sink"/>.</summary>
    internal static void Begin(Action<string> sink) => _current.Value = sink;

    internal static void Note(string step) => _current.Value?.Invoke(step);
}
