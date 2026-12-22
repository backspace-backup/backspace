using System;
using System.Linq;
using Avalonia.Input;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Views;

/// <summary>A generated password is copied for the person, but stays out of
/// Windows' clipboard history and the cloud clipboard, and out of the lists
/// clipboard managers keep on macOS and KDE (U438).</summary>
public sealed class SecretClipboardTests
{
    [Fact]
    public void A_copied_password_carries_the_systems_mark_for_secrets()
    {
        var transfer = SecretClipboard.Transfer("correct horse battery staple");
        Assert.Equal("correct horse battery staple", transfer.TryGetText());

        string[] marks = OperatingSystem.IsWindows()
            ? [SecretClipboard.WindowsExclude, SecretClipboard.WindowsHistory, SecretClipboard.WindowsCloud]
            : OperatingSystem.IsMacOS() ? [SecretClipboard.MacConcealed] : [SecretClipboard.KdeHint];
        foreach (var mark in marks)
            Assert.NotNull(transfer.TryGetValue(DataFormat.CreateBytesPlatformFormat(mark)));
        // "No" is the number 0: Windows reads four bytes.
        if (OperatingSystem.IsWindows())
            Assert.True(transfer.TryGetValue(DataFormat.CreateBytesPlatformFormat(SecretClipboard.WindowsHistory))!.SequenceEqual(new byte[4]));
    }
}
