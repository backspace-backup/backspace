using System;
using System.IO;

namespace Backspace.Services;

/// <summary>A backup's run history is there but can't be read now (another
/// program damaged it, or the drive fails). It is not an empty history: the
/// cards say it couldn't be read, never that the backup never ran (U433,
/// owner, 20 December 2026: "just assumes there where no backups!").</summary>
internal sealed class HistoryUnreadableException(string message, Exception inner) : IOException(message, inner);
