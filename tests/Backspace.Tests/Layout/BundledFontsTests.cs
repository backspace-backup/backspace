using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Layout;

/// <summary>U336 (owner, 7 December 2026: "I hate the fonts on Linux and
/// MacOS, can't you enforce using the exact same fonts as on Windows?"):
/// macOS and Linux draw text in the bundled Selawik and Cascadia Mono, not the
/// system's fonts.</summary>
public sealed class BundledFontsTests
{
    [AvaloniaFact]
    public void The_bundled_faces_load_with_their_weights()
    {
        foreach (var (family, weight, name) in new[]
        {
            (BundledFonts.Text, FontWeight.Normal, "Selawik"), (BundledFonts.Text, FontWeight.SemiBold, "Selawik"),
            (BundledFonts.Text, FontWeight.Bold, "Selawik"), (BundledFonts.Mono, FontWeight.Normal, "Cascadia Mono"),
            (BundledFonts.Mono, FontWeight.SemiBold, "Cascadia Mono"),
        })
        {
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(new FontFamily(family), FontStyle.Normal, weight), out var face), family + " " + weight);
            // Selawik names its semibold "Selawik Semibold" for older programs.
            Assert.StartsWith(name, face!.FamilyName);
            // The face of that weight, not a synthesized one.
            Assert.Equal(weight, face.Weight);
        }
    }

    [AvaloniaFact]
    public void On_macOS_and_Linux_the_text_and_mono_tokens_are_the_bundled_fonts_and_on_Windows_Segoe()
    {
        var saved = BundledFonts.Override;
        try
        {
            var resources = new ResourceDictionary();
            BundledFonts.Override = true;
            BundledFonts.Apply(resources);
            Assert.Equal(new FontFamily(BundledFonts.Text), resources["BS.Font.Body"]);
            Assert.Equal(new FontFamily(BundledFonts.Text), resources["BS.Font.Display"]);
            Assert.Equal(new FontFamily(BundledFonts.Mono), resources["BS.Font.Mono"]);
            var windows = new ResourceDictionary();
            BundledFonts.Override = false;
            BundledFonts.Apply(windows);
            Assert.Empty(windows);
        }
        finally { BundledFonts.Override = saved; }
        // The running app: what this system uses.
        var body = Application.Current!.FindResource("BS.Font.Body") as FontFamily;
        if (OperatingSystem.IsWindows()) Assert.Contains("Segoe UI Variable Text", body!.ToString());
        else Assert.Equal(new FontFamily(BundledFonts.Text), body);
    }

    /// <summary>The same lines in Windows' fonts and in the bundled ones, side
    /// by side, for the owner to compare (drawn on Windows, where both exist).</summary>
    [AvaloniaFact]
    public void Side_by_side_Windows_fonts_and_the_bundled_ones()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Segoe UI is only on Windows.");
        static StackPanel Column(string title, string text, string mono) => new()
        {
            Spacing = 6, Margin = new Thickness(24), Width = 420,
            Children =
            {
                new TextBlock { Text = title, FontSize = 12, Foreground = Brushes.Gray, FontFamily = new FontFamily(text) },
                new TextBlock { Text = "Family photos", FontSize = 18, FontWeight = FontWeight.SemiBold, FontFamily = new FontFamily(text) },
                new TextBlock { Text = "Last backup 14:32 · 12,408 files checked · 3 new", FontSize = 14, FontFamily = new FontFamily(text), TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Run only while on AC power", FontSize = 14, FontFamily = new FontFamily(text) },
                new TextBlock { Text = "Scheduled backups run whether or not you're signed in.", FontSize = 12, FontFamily = new FontFamily(text), TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "/Users/bob/Documents/**/node_modules", FontSize = 13, FontFamily = new FontFamily(mono) },
            },
        };
        var window = new Window
        {
            Width = 940, Height = 260, Background = Brushes.White,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    Column("Windows: Segoe UI Variable, Cascadia Mono", "Segoe UI Variable Text, Segoe UI", "Cascadia Mono, Consolas"),
                    Column("macOS and Linux: Selawik, Cascadia Mono (bundled)", BundledFonts.Text, BundledFonts.Mono),
                },
            },
        };
        window.Show();
        var dir = Path.Combine(RepoRoot(), "tests", "Backspace.Tests", "artifacts", "screenshots");
        Directory.CreateDirectory(dir);
        using var bitmap = new RenderTargetBitmap(new PixelSize(940, 260), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(dir, "fonts-windows-and-bundled.png"));
        window.Close();
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Backspace"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
