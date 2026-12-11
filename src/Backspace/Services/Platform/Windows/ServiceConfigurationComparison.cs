using System;
using System.IO;
using System.Text.Json;
using Backspace.Models;

namespace Backspace.Services.Platform.Windows;

/// <summary>The owner's saved settings, as the background service reads them.</summary>
internal static class ServiceConfigurationComparison
{
    internal static AppConfig ReadDesktop(string installation)
    {
        var path = Path.Combine(ServicePortableLayout.Config(installation), "config.json");
        // Shared for writing and deletion, so the app can still save while the
        // service reads; another program holding it is waited out (U135).
        using var source = FileAccessRetry.Get(() => OpenWhileSaved(path), path);
        if (source.Length is <= 0 or > ServiceRunAuthorization.MaximumApprovalBytes)
            throw new InvalidDataException("The saved backup settings could not be checked.");
        SkipByteOrderMark(source);
        // Through the same check as the window (U378 audit): settings this
        // version can't use are refused (as InvalidDataException, so nothing runs),
        // an older format is read as brought up to date.
        using var reader = new StreamReader(source);
        try { return SettingsMigrations.Read(reader.ReadToEnd(), ServiceRunAuthorization.Tolerant).Config; }
        catch (JsonException ex) { throw new InvalidDataException("The saved backup settings could not be read.", ex); }
        catch (SettingsMigrations.RefusedException ex) { throw new InvalidDataException(ex.Message, ex); }
    }

    /// <summary>The app saves by replacing the file, which keeps the old one as
    /// config.json.bak: for a moment there is no config.json. The owner's
    /// service log of 7 December 2026 had three "Scheduled backups wait until
    /// the saved settings can be read" warnings, each at the second Settings
    /// saved. Read it once the save has put it back (the service reads
    /// again every minute anyway).</summary>
    internal static FileStream OpenWhileSaved(string path)
    {
        for (var waited = 0; ; waited += 50)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (FileNotFoundException) when (waited < 5000 && File.Exists(path + ".bak")) { System.Threading.Thread.Sleep(50); }
        }
    }

    /// <summary>Settings saved by an editor that writes a UTF-8 byte order mark
    /// load in Backspace; the service refused them ("'0xEF' is an invalid start
    /// of a value", lab VM, 1 November 2026).</summary>
    internal static void SkipByteOrderMark(Stream source)
    {
        Span<byte> head = stackalloc byte[3];
        var read = source.Read(head);
        if (read != 3 || head[0] != 0xEF || head[1] != 0xBB || head[2] != 0xBF) source.Position = 0;
    }
}
