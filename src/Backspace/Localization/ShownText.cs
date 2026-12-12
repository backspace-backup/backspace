using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;

namespace Backspace.Localization;

/// <summary>
/// Texts that reach the window from the services in English (a check's
/// result, a restore's progress, an error's message) are shown in the
/// person's language as they appear: every text block, run and window title
/// goes through <see cref="Tr.Shown"/>. In English nothing is touched, so
/// English screens stay exactly as they were. A part of the window that
/// shows raw logs (the Activity and logs console) sets <c>Keep</c> so its
/// lines stay as written, for support.
/// </summary>
public static class ShownText
{
    /// <summary>Set on a control whose texts, and its children's, stay as written.</summary>
    public static readonly AttachedProperty<bool> KeepProperty =
        AvaloniaProperty.RegisterAttached<StyledElement, bool>("Keep", typeof(ShownText), inherits: true);

    public static bool GetKeep(AvaloniaObject element) => element.GetValue(KeepProperty);
    public static void SetKeep(AvaloniaObject element, bool value) => element.SetValue(KeepProperty, value);

    private static bool _started;
    [ThreadStatic] private static bool _setting;

    /// <summary>Starts translating, once, when the window's language isn't English.</summary>
    public static void Start()
    {
        var english = !Tr.Pseudo && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
        if (_started || (english && UntranslatedFile is null)) return;
        _started = true;
        // In English with BACKSPACE_TEST_UNTRANSLATED set, texts are only
        // looked up (in French), never changed: the English tests run whole.
        _lookOnly = english;
        TextBlock.TextProperty.Changed.AddClassHandler<TextBlock>((block, e) => Translate(block, TextBlock.TextProperty, e.NewValue as string));
        // A run made in code before it is placed (the console's) is left as written.
        Run.TextProperty.Changed.AddClassHandler<Run>((run, e) => { if (run.Parent is not null) Translate(run, Run.TextProperty, e.NewValue as string); });
        Window.TitleProperty.Changed.AddClassHandler<Window>((window, e) => Translate(window, Window.TitleProperty, e.NewValue as string));
    }

    private static void Translate(StyledElement element, StyledProperty<string?> property, string? text)
    {
        if (_setting || string.IsNullOrEmpty(text) || element.GetValue(KeepProperty)) return;
        if (_lookOnly) { LookUp(text); return; }
        var shown = Tr.Shown(text);
        if (string.Equals(shown, text, StringComparison.Ordinal)) { NoteUntranslated(text); return; }
        _setting = true;
        try { element.SetCurrentValue(property, shown); }
        finally { _setting = false; }
    }

    // For the tests (P011): BACKSPACE_TEST_UNTRANSLATED names a file that
    // collects every text shown without a translation, once each, so English
    // left on a screen can be found without looking at every picture.
    private static readonly string? UntranslatedFile = Environment.GetEnvironmentVariable("BACKSPACE_TEST_UNTRANSLATED");
    private static readonly System.Collections.Generic.HashSet<string> Untranslated = new(StringComparer.Ordinal);

    private static bool _lookOnly;

    private static void LookUp(string text)
    {
        var english = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
            if (string.Equals(Tr.Shown(text), text, StringComparison.Ordinal)) NoteUntranslated(text);
        }
        finally { CultureInfo.CurrentUICulture = english; }
    }

    private static void NoteUntranslated(string text)
    {
        if (UntranslatedFile is null) return;
        lock (Untranslated)
            if (Untranslated.Add(text))
                System.IO.File.AppendAllText(UntranslatedFile, text.Replace("\r", "").Replace("\n", "\\n") + "\n");
    }
}
