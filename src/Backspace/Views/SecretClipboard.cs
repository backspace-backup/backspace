using System;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace Backspace.Views;

/// <summary>Copies a password so that it stays on the clipboard only. Windows
/// keeps what is copied in its clipboard history (Win+V) and, where that is
/// on, sends it to the person's other computers; clipboard managers on macOS
/// and KDE keep a list too. Each has a mark that password managers put on a
/// secret so it is left out (U438). Emptying the clipboard afterwards does not
/// reach those copies.</summary>
internal static class SecretClipboard
{
    internal const string WindowsExclude = "ExcludeClipboardContentFromMonitorProcessing";
    internal const string WindowsHistory = "CanIncludeInClipboardHistory";
    internal const string WindowsCloud = "CanUploadToCloudClipboard";
    internal const string MacConcealed = "org.nspasteboard.ConcealedType";
    internal const string KdeHint = "x-kde-passwordManagerHint";

    internal static async Task SetAsync(IClipboard clipboard, string secret)
    {
        try { await clipboard.SetDataAsync(Transfer(secret)); }
        // A clipboard that takes only text still gets the password: it has to
        // be saved somewhere before the window closes.
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            await clipboard.SetTextAsync(secret);
        }
    }

    internal static DataTransfer Transfer(string secret)
    {
        var item = DataTransferItem.CreateText(secret);
        if (OperatingSystem.IsWindows())
        {
            item.Set(DataFormat.CreateBytesPlatformFormat(WindowsExclude), new byte[4]);
            item.Set(DataFormat.CreateBytesPlatformFormat(WindowsHistory), new byte[4]); // DWORD 0: no
            item.Set(DataFormat.CreateBytesPlatformFormat(WindowsCloud), new byte[4]);
        }
        else if (OperatingSystem.IsMacOS()) item.Set(DataFormat.CreateBytesPlatformFormat(MacConcealed), Array.Empty<byte>());
        else item.Set(DataFormat.CreateBytesPlatformFormat(KdeHint), "secret"u8.ToArray());
        var transfer = new DataTransfer();
        transfer.Add(item);
        return transfer;
    }
}
