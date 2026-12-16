using System;
using System.Globalization;
using Backspace.Services.Platform.Windows;
using Microsoft.Win32;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U410 (owner, 16 December 2026): "The context menu item is not
/// translated … Please make sure it respects chosen language." Written in a
/// registry key of the test's own, never the person's own entry.</summary>
public sealed class WindowsShellEntryTests
{
    private static string Label(string path)
    {
        using var key = WindowsShellIntegration.Root.OpenSubKey(path)!;
        return (string)key.GetValue("")!;
    }

    [Fact]
    public void The_entry_is_named_in_the_language_shown_and_renamed_when_it_changes()
    {
        var keyName = @"Software\BackspaceTests\shell-" + Guid.NewGuid().ToString("N");
        var saved = WindowsShellIntegration.Root;
        var culture = CultureInfo.CurrentUICulture;
        using var root = Registry.CurrentUser.CreateSubKey(keyName)!;
        try
        {
            WindowsShellIntegration.Root = root;
            const string files = @"Software\Classes\*\shell\BackspaceRestore";
            const string background = @"Software\Classes\Directory\Background\shell\BackspaceRestore";

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
            Assert.True(WindowsShellIntegration.Install());
            Assert.Equal("Restaurer une version antérieure (Backspace)", Label(files));

            // The language changed: the entry follows as Backspace starts.
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de");
            Assert.True(WindowsShellIntegration.Relabel());
            Assert.Equal("Ältere Version wiederherstellen (Backspace)", Label(files));
            Assert.Equal("Ältere Version wiederherstellen (Backspace)", Label(background));
            Assert.False(WindowsShellIntegration.Relabel()); // Already so: nothing written.

            // Another copy's entry (another folder) is left as it is.
            using (var command = root.OpenSubKey(files + @"\command", writable: true)!)
                command.SetValue("", "\"C:\\Elsewhere\\Backspace.exe\" --restore-prompt \"%1\"");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            Assert.False(WindowsShellIntegration.Relabel());
            Assert.Equal("Ältere Version wiederherstellen (Backspace)", Label(files));

            Assert.True(WindowsShellIntegration.Uninstall());
            Assert.False(WindowsShellIntegration.IsInstalled());
            Assert.False(WindowsShellIntegration.Relabel()); // Not there: not added.
            Assert.False(WindowsShellIntegration.IsInstalled());
        }
        finally
        {
            WindowsShellIntegration.Root = saved;
            CultureInfo.CurrentUICulture = culture;
            Registry.CurrentUser.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
        }
    }
}
