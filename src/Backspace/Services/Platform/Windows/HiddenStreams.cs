using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Backspace.Services.Platform.Windows;

/// <summary>A file's hidden streams (NTFS and ReFS): "Meeting 10:30.txt" is
/// the stream "30.txt" of a file "Meeting 10" to Windows (U463).</summary>
[SupportedOSPlatform("windows")]
internal static class HiddenStreams
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }

    private static readonly IntPtr Invalid = new(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstStreamW(string name, int level, out StreamData data, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextStreamW(IntPtr find, out StreamData data);
    [DllImport("kernel32.dll")]
    private static extern bool FindClose(IntPtr find);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteFileW(string name);

    /// <summary>The names of the streams beside the file's own contents; none
    /// where the drive has no streams, or for what can't be opened.</summary>
    internal static IReadOnlyList<string> Of(string path)
    {
        const string data = ":$DATA";
        var find = FindFirstStreamW(ResticEngine.ToLiteral(path), 0, out var stream, 0);
        if (find == Invalid) return [];
        List<string>? names = null;
        try
        {
            do
            {
                // ":name:$DATA"; the contents themselves are "::$DATA".
                if (stream.Name is not [':', ..]) continue;
                var name = stream.Name.EndsWith(data, StringComparison.Ordinal) ? stream.Name[1..^data.Length] : stream.Name[1..];
                if (name.Length > 0) (names ??= []).Add(name);
            } while (FindNextStreamW(find, out stream));
        }
        finally { FindClose(find); }
        return names ?? (IReadOnlyList<string>)[];
    }

    internal static void Delete(string path, string stream)
    {
        if (!DeleteFileW(ResticEngine.ToLiteral(path) + ":" + stream))
            throw new IOException($"The hidden stream {stream} of {path} could not be removed (Windows error {Marshal.GetLastWin32Error()}).");
    }
}
