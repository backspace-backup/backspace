using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Backspace.Tests.TestHelpers;

/// <summary>
/// An online-only file as Windows shows it to most processes (U279): a
/// reparse point marked OFFLINE, whose data cannot be read. Dropbox's read
/// 0x1620 (ARCHIVE | SPARSE_FILE | REPARSE_POINT | OFFLINE). A third-party
/// reparse tag stands in for the Cloud Files one; setting it needs no
/// administrator rights. A plain file marked OFFLINE is not online-only:
/// any program can set that attribute on a local file.
/// </summary>
internal static class CloudPlaceholder
{
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const uint SetReparsePoint = 0x000900A4;
    /// <summary>A non-Microsoft tag: no filter driver handles it.</summary>
    private const uint TestTag = 0x00000777;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputLength, IntPtr output, int outputLength, out int returned, IntPtr overlapped);

    /// <summary>Writes <paramref name="bytes"/> bytes to <paramref name="path"/>
    /// and turns it into a placeholder: a reparse point marked OFFLINE.</summary>
    internal static void Make(string path, int bytes)
    {
        File.WriteAllBytes(path, new byte[bytes]);
        using (var handle = CreateFileW(path, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero))
        {
            if (handle.IsInvalid) throw new IOException("Could not open " + path, Marshal.GetHRForLastWin32Error());
            // REPARSE_GUID_DATA_BUFFER: tag, data length, reserved, GUID, data.
            var buffer = new byte[24 + 4];
            BitConverter.GetBytes(TestTag).CopyTo(buffer, 0);
            BitConverter.GetBytes((ushort)4).CopyTo(buffer, 4);
            Guid.NewGuid().ToByteArray().CopyTo(buffer, 8);
            BitConverter.GetBytes(42).CopyTo(buffer, 24);
            if (!DeviceIoControl(handle, SetReparsePoint, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new IOException("Could not make " + path + " a reparse point", Marshal.GetHRForLastWin32Error());
        }
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);
    }
}
