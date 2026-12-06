using System;
using System.IO;

namespace Backspace.Services;

internal static class FileReplacementErrors
{
    // ReplaceFileW retains both original names for 1175. In contrast, 1176
    // and 1177 can mean the old file has already been renamed: do not replay.
    // A sync client's file (OneDrive, Dropbox) can also be refused for a
    // moment while it syncs: its provider is busy, restarting or offline
    // (U329, 6 December 2026: the owner, "you should have retried as we
    // usually do"). A failed rename or replacement changes nothing.
    internal static bool CanRetry(Exception error) => OperatingSystem.IsWindows()
        && error is IOException or UnauthorizedAccessException
        && (error.HResult & 0xffff) is 5 or 32 or 33 or 1175
            // ERROR_CLOUD_FILE_PROVIDER_NOT_RUNNING, _INSUFFICIENT_RESOURCES,
            // _NETWORK_UNAVAILABLE, _UNSUCCESSFUL, _IN_USE, _REQUEST_ABORTED,
            // _PROPERTY_LOCK_CONFLICT, _REQUEST_CANCELED, _PROVIDER_TERMINATED,
            // _REQUEST_TIMEOUT.
            or 362 or 387 or 388 or 389 or 391 or 393 or 397 or 398 or 404 or 426;
}
