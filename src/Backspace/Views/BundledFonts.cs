using System;
using Avalonia.Controls;
using Avalonia.Media;

namespace Backspace.Views;

/// <summary>
/// The same type on every system (U336; owner, 7 December 2026: "I hate the
/// fonts on Linux and MacOS, can't you enforce using the exact same fonts as on
/// Windows?"). Windows draws text in Segoe UI Variable, which Microsoft doesn't
/// allow to be shipped with an app. macOS and Linux draw it in Selawik, the
/// open-source font Microsoft made to stand in for Segoe UI (same widths and
/// line heights), and logs and rules in Cascadia Mono, the very monospace font
/// Windows uses, which is open source. Both are bundled (SIL Open Font
/// License, Assets/Fonts), so nothing depends on the fonts installed.
/// </summary>
internal static class BundledFonts
{
    internal const string Text = "avares://Backspace/Assets/Fonts#Selawik";
    internal const string Mono = "avares://Backspace/Assets/Fonts#Cascadia Mono";

    /// <summary>Test-only: apply as on macOS and Linux.</summary>
    internal static bool? Override;

    internal static bool Used => Override ?? !OperatingSystem.IsWindows();

    internal static void Apply(IResourceDictionary resources)
    {
        if (!Used) return;
        resources["BS.Font.Display"] = new FontFamily(Text);
        resources["BS.Font.Body"] = new FontFamily(Text);
        resources["BS.Font.Mono"] = new FontFamily(Mono);
    }
}
