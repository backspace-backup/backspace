using System;
using System.Collections.Generic;
using System.Globalization;
using System.Resources;
using System.Text;

[assembly: System.Resources.NeutralResourcesLanguage("en")]

namespace Backspace.Localization;

/// <summary>
/// The window's texts in the person's language (P011, owner, 11 December
/// 2026: "I want French, Spanish, Italian, Portuguese, German. Make sure the
/// localization has zero impact on screens of the English version"). English
/// is the source: <c>Strings.resx</c> holds each text exactly as the window
/// showed it before, so English screens stay pixel for pixel the same; the
/// other languages are <c>Strings.fr.resx</c>, <c>Strings.es.resx</c>,
/// <c>Strings.it.resx</c>, <c>Strings.pt-BR.resx</c> and <c>Strings.de.resx</c>.
/// A text missing from a language shows in English.
///
/// <para>Portuguese is Brazilian Portuguese, pt-BR (owner, 11 December 2026:
/// "Brazilian for now (but document it so we know it is pt-BR)"). A computer
/// set to Portuguese of Portugal (pt-PT) gets it too until pt-PT exists.</para>
///
/// <para>Log lines, file names and what the command line prints for scripts
/// stay English, so support can read them.</para>
/// </summary>
public static class Tr
{
    private static readonly ResourceManager Resources = new("Backspace.Localization.Strings", typeof(Tr).Assembly);

    /// <summary>The languages Backspace is translated into, with their own names.</summary>
    public static readonly IReadOnlyList<(string Code, string Name)> Languages =
    [
        ("en", "English"), ("fr", "Français"), ("es", "Español"), ("it", "Italiano"), ("pt-BR", "Português (Brasil)"), ("de", "Deutsch"),
    ];

    /// <summary>Set to show every translated text in a made-up language,
    /// longer and accented (tests: anything still in plain English was not
    /// translated, anything cut off has no room for a longer language).</summary>
    public static bool Pseudo { get; set; } = Environment.GetEnvironmentVariable("BACKSPACE_PSEUDO_LANGUAGE") == "1";

    /// <summary>The language the window uses: the one chosen in Settings, or
    /// the computer's when it is one Backspace has, else English.</summary>
    public static CultureInfo Choose(string? chosen, CultureInfo computer)
    {
        var code = string.IsNullOrWhiteSpace(chosen) ? computer.TwoLetterISOLanguageName : chosen.Trim();
        // Portuguese is pt-BR, whichever Portuguese the computer uses.
        if (code.Equals("pt", StringComparison.OrdinalIgnoreCase) || code.StartsWith("pt-", StringComparison.OrdinalIgnoreCase)) code = "pt-BR";
        foreach (var (known, _) in Languages)
            if (string.Equals(known, code, StringComparison.OrdinalIgnoreCase))
                return CultureInfo.GetCultureInfo(known);
        return CultureInfo.GetCultureInfo("en");
    }

    /// <summary>The computer's own language, as it was before <see cref="Use"/>.</summary>
    public static CultureInfo Computer { get; private set; } = CultureInfo.CurrentUICulture;

    /// <summary>Shows the window in <paramref name="chosen"/> (empty: the
    /// computer's language) from now on. Called once as the window starts:
    /// layouts read their texts when they are made. Numbers and dates keep
    /// the computer's format.</summary>
    public static CultureInfo Use(string? chosen)
    {
        var culture = Choose(chosen, Computer);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        return culture;
    }

    /// <summary>The text for <paramref name="key"/>.</summary>
    public static string Get(string key)
    {
        var text = Resources.GetString(key, CultureInfo.CurrentUICulture)
            ?? throw new KeyNotFoundException("No text named " + key + " in Strings.resx.");
        return Pseudo ? Pseudolocalize(text) : text;
    }

    /// <summary>The text for <paramref name="key"/> with its {0}, {1}… filled in.</summary>
    public static string Format(string key, params object?[] values)
        => string.Format(CultureInfo.CurrentCulture, Get(key), values);

    /// <summary>The text for a number of things: <c>key_one</c> or
    /// <c>key_other</c>, as the language says (French counts 0 and 1 as one).</summary>
    public static string Plural(string key, long count, params object?[] values)
    {
        var form = One(CultureInfo.CurrentUICulture, count) ? "_one" : "_other";
        var all = new object?[values.Length + 1];
        all[0] = count;
        Array.Copy(values, 0, all, 1, values.Length);
        return string.Format(CultureInfo.CurrentCulture, Get(key + form), all);
    }

    /// <summary>CLDR's "one" for the languages here: 0 and 1 in French and
    /// Brazilian Portuguese, only 1 in the others.</summary>
    internal static bool One(CultureInfo culture, long count) => culture.TwoLetterISOLanguageName switch
    {
        "fr" => count is 0 or 1,
        "pt" => culture.Name == "pt-PT" ? count == 1 : count is 0 or 1,
        _ => count == 1,
    };

    private static readonly Dictionary<char, char> Accented = new()
    {
        ['a'] = 'á', ['e'] = 'ë', ['i'] = 'ï', ['o'] = 'ö', ['u'] = 'ü', ['c'] = 'ç', ['n'] = 'ñ', ['y'] = 'ý',
        ['A'] = 'Å', ['E'] = 'É', ['I'] = 'Î', ['O'] = 'Ø', ['U'] = 'Û', ['C'] = 'Ç', ['N'] = 'Ñ', ['Y'] = 'Ý',
    };

    /// <summary>"Back up now" → "[Ƀáçk üp ñöŵ·····]": accented, a third longer,
    /// placeholders ({0}) kept.</summary>
    internal static string Pseudolocalize(string text)
    {
        var result = new StringBuilder("[");
        var inPlaceholder = 0;
        foreach (var c in text)
        {
            if (c == '{') inPlaceholder++;
            result.Append(inPlaceholder == 0 && Accented.TryGetValue(c, out var a) ? a : c);
            if (c == '}' && inPlaceholder > 0) inPlaceholder--;
        }
        result.Append(new string('·', Math.Max(1, text.Length / 3)));
        return result.Append(']').ToString();
    }
}
