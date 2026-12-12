using System;
using Avalonia.Markup.Xaml;

namespace Backspace.Localization;

/// <summary>A window text in the person's language (P011):
/// <c>Text="{l:Tr Settings_Title}"</c>, with
/// <c>xmlns:l="using:Backspace.Localization"</c>. Read when the window is
/// made; the language is chosen as Backspace starts.</summary>
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }
    public TrExtension(string key) { Key = key; }

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => Tr.Get(Key);
}
