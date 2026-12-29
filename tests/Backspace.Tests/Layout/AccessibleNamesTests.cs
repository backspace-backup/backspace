using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Layout;

/// <summary>U463: a screen reader said "Avalonia.Controls.StackPanel" for a
/// button holding an icon and a text, and nothing for a field under its
/// caption or the boxes of the lists of files. Everything one can press or
/// fill says what a person sees on it or beside it.</summary>
public sealed class AccessibleNamesTests
{
    private static List<string> Unnamed(Window window)
    {
        window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        return window.GetVisualDescendants().OfType<Control>()
            .Where(c => c.IsEffectivelyVisible && c.TemplatedParent is null && c is Button or TextBox or NumericUpDown or ComboBox)
            .Where(c => c.TemplatedParent is null)
            .Select(c => (Control: c, Name: ControlAutomationPeer.CreatePeerForElement(c).GetName()))
            .Where(x => string.IsNullOrWhiteSpace(x.Name) || x.Name.StartsWith("Avalonia.", StringComparison.Ordinal))
            .Select(x => $"{x.Control.GetType().Name} \"{x.Control.Name}\" [{string.Join(' ', x.Control.Classes)}] in {string.Join(" < ", x.Control.GetVisualAncestors().Take(5).Select(a => a.GetType().Name))}: \"{x.Name}\"")
            .ToList();
    }

    [AvaloniaTheory]
    [InlineData("main")]
    [InlineData("backups")]
    [InlineData("destinations")]
    [InlineData("logs")]
    [InlineData("restore")]
    [InlineData("settings")]
    [InlineData("editor")]
    [InlineData("folders")]
    [InlineData("onboarding")]
    public void Everything_to_press_or_fill_has_a_name(string where)
    {
        using var workspace = new TempWorkspace("names");
        File.WriteAllText(Path.Combine(workspace.Sub("source"), "a.txt"), "a");
        var destination = new Destination { Name = "Backup drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("repository") };
        // One the backup doesn't use: the editor then offers it in a list.
        var unused = new Destination { Name = "Another drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("another") };
        var backup = new Backup { Name = "Documents", SourcePaths = { workspace.Sub("source") }, Targets = { new() { DestinationId = destination.Id } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Destinations.Add(unused); c.Backups.Add(backup); });
        Window? window = null;
        try
        {
            window = where switch
            {
                "main" => new MainWindow { DataContext = new MainWindowViewModel() },
                "editor" => new BackupEditorWindow(backup, isNew: true),
                "folders" => new SourceTreePickerWindow([workspace.Sub("source")]),
                "onboarding" => new OnboardingWindow(),
                _ => new Window { Content = where switch
                {
                    "backups" => new BackupsView { DataContext = new BackupsViewModel() },
                    "destinations" => new DestinationsView { DataContext = new DestinationsViewModel() },
                    "logs" => new LogsView { DataContext = new LogsViewModel() },
                    "restore" => new RestoreView { DataContext = new RestoreViewModel() },
                    _ => new SettingsView { DataContext = new SettingsViewModel() },
                } },
            };
            (window.Width, window.Height) = (1240, 2400);
            window.Show();
            var unnamed = Unnamed(window);
            foreach (var tabs in window.GetVisualDescendants().OfType<TabControl>().ToList())
                for (var i = 0; i < tabs.ItemCount; i++) { tabs.SelectedIndex = i; unnamed.AddRange(Unnamed(window)); }
            Assert.True(unnamed.Count == 0, string.Join("\n", unnamed.Distinct()));
        }
        finally
        {
            window?.Close();
            ServiceLocator.Config.Update(c => { c.Destinations.RemoveAll(d => d.Id == destination.Id || d.Id == unused.Id); c.Backups.RemoveAll(b => b.Id == backup.Id); });
        }
    }
}
