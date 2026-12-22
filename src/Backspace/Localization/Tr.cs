using System;
using System.Collections.Generic;
using System.Globalization;
using System.Resources;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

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
        InUse = culture;
        return culture;
    }

    /// <summary>The language the window's texts are in: the one
    /// <see cref="Use"/> applied as it started.</summary>
    public static CultureInfo InUse { get; private set; } = Choose(null, CultureInfo.CurrentUICulture);

    /// <summary>True when <paramref name="chosen"/> (a Settings choice) is
    /// another language than the one shown: Backspace restarts to show it (U388).</summary>
    public static bool ChangesLanguage(string? chosen) => !Choose(chosen, Computer).Name.Equals(InUse.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The culture for day and month names in texts: the window's
    /// language, and the invariant (English) names in English as before.</summary>
    public static CultureInfo NamesCulture => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en" ? CultureInfo.InvariantCulture : CultureInfo.CurrentUICulture;

    /// <summary>The culture for a date shown as a text: the computer's in
    /// English, as before, otherwise the window's language, so French never
    /// reads "Tue 22 Dec".</summary>
    public static CultureInfo DatesCulture => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en" ? CultureInfo.CurrentCulture : CultureInfo.CurrentUICulture;

    /// <summary>The text for <paramref name="key"/>.</summary>
    public static string Get(string key)
    {
        var text = Resources.GetString(key, CultureInfo.CurrentUICulture)
            ?? throw new KeyNotFoundException("No text named " + key + " in Strings.resx.");
        return Pseudo ? Pseudolocalize(text) : text;
    }

    /// <summary>The text for <paramref name="key"/> in <paramref name="culture"/>,
    /// whatever the window shows: the right-click entry's names in every
    /// language, to find one written in another (U410).</summary>
    public static string In(string key, CultureInfo culture)
        => Resources.GetString(key, culture) ?? throw new KeyNotFoundException("No text named " + key + " in Strings.resx.");

    /// <summary>The text for <paramref name="key"/> with its {0}, {1}… filled in.</summary>
    public static string Format(string key, params object?[] values)
        => string.Format(CultureInfo.CurrentCulture, Get(key), values);

    /// <summary>A text Backspace keeps in English because it is also data:
    /// saved in the run history, written by the background service, or read
    /// back by Backspace itself (progress lines, run results). Shown in the
    /// person's language when Strings.resx has it as a <c>Shown_</c> entry,
    /// exact or with {0}… parts; a line of several parts joined by " · " or
    /// line breaks is translated part by part. In English it is returned
    /// unchanged.</summary>
    public static string Shown(string? english)
    {
        if (string.IsNullOrEmpty(english)) return english ?? "";
        var culture = CultureInfo.CurrentUICulture;
        if (!Pseudo && culture.TwoLetterISOLanguageName == "en") return english;
        // Progress lines come back every second: each text is worked out once.
        var cacheKey = culture.Name + "\u0000" + english;
        lock (ShownCache)
            if (ShownCache.TryGetValue(cacheKey, out var known)) return known;
        var shown = ShownCore(english, 0);
        lock (ShownCache)
        {
            if (ShownCache.Count > 4096) ShownCache.Clear();
            ShownCache[cacheKey] = shown;
        }
        return shown;
    }

    private static readonly Dictionary<string, string> ShownCache = new(StringComparer.Ordinal);
    private static readonly string Verbatim = new('\u0000', 1);

    private static string ShownCore(string text, int depth)
    {
        var (exact, patterns) = ShownEntries.Value;
        if (exact.TryGetValue(text, out var key)) return Entry(key);
        if (depth > 6) return text;
        foreach (var (pattern, holes, specs, patternKey, longest) in patterns)
        {
            // Most texts are far from most patterns: a quick look first.
            if (!text.Contains(longest, StringComparison.Ordinal)) continue;
            var m = pattern.Match(text);
            if (!m.Success) continue;
            var values = new object?[holes];
            for (var i = 0; i < holes; i++)
            {
                if (m.Groups["h" + i] is not { Success: true, Length: > 0 } g) { values[i] = ""; continue; }
                // A number written with a format ({0:N0}) is written again in
                // the person's format; any other part is translated in turn.
                values[i] = ReferenceEquals(specs[i], Verbatim) ? g.Value
                    : specs[i] is not null && decimal.TryParse(g.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                    ? number
                    : ShownCore(g.Value, depth + 1);
            }
            return string.Format(CultureInfo.CurrentCulture, Entry(patternKey), values);
        }
        if (text.Contains('\n')) return string.Join("\n", text.Split('\n').Select(line => ShownCore(line, depth + 1)));
        // A label ended with a full stop ("Restore check not run yet.").
        if (text.Length > 1 && text[^1] == '.' && text[^2] != '.' && ShownCore(text[..^1], depth + 1) is var bare && bare != text[..^1])
            return bare + ".";
        if (text.Contains(" · ", StringComparison.Ordinal)) return string.Join(" · ", text.Split(" · ").Select(part => ShownCore(part, depth + 1)));
        // Sentences put together from several texts: each on its own.
        var sentences = Sentence.Split(text);
        if (sentences.Length > 1) return string.Join(" ", sentences.Select(part => ShownCore(part, depth + 1)));
        // A list of known words inside a text ("Weekly (Mon, Fri)", "a folder
        // and a password"): each word.
        if (depth > 0 && (text.Contains(", ", StringComparison.Ordinal) || text.Contains(" and ", StringComparison.Ordinal)))
        {
            var items = text.Split(", ");
            var last = items[^1].Split(" and ");
            if (last.Length == 2 && items[..^1].Concat(last).All(exact.ContainsKey))
                return List(items[..^1].Concat(last).Select(item => Entry(exact[item])).ToArray());
            if (items.All(exact.ContainsKey)) return string.Join(", ", items.Select(item => Entry(exact[item])));
        }
        return text;
    }

    /// <summary>"a, b and c" in the person's language.</summary>
    public static string List(IReadOnlyList<string> items)
        => items.Count < 2 ? string.Concat(items) : string.Join(", ", items.Take(items.Count - 1)) + Get("Code_BackupEditor_And") + items[^1];

    private static readonly Regex Sentence = new(@"(?<=[.!?…])\s+(?=[A-Z“""«(])", RegexOptions.CultureInvariant);

    private static readonly Lazy<(Dictionary<string, string> Exact, List<(Regex Pattern, int Holes, string?[] Specs, string Key, string Longest)> Patterns)> ShownEntries = new(() =>
    {
        var exact = new Dictionary<string, string>(StringComparer.Ordinal);
        var patterns = new List<(Regex, int, string?[], string, int, string)>();
        var set = Resources.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: true);
        var entries = new List<(string Key, string English)>();
        if (set is not null)
            foreach (System.Collections.DictionaryEntry entry in set)
            {
                if (entry.Key is not string key || !key.StartsWith("Shown_", StringComparison.Ordinal) || entry.Value is not string english) continue;
                entries.Add((key, english));
                // A part of a sentence (" · about {0} of files", "\n\nLatest
                // check: {0}") is also found on its own once the text is cut
                // at its " · ", lines or sentences: without its edges.
                var trimmed = english.Trim(Edges);
                if (trimmed.Length > 0 && trimmed.Length != english.Length) entries.Add((key + Trimmed, trimmed));
            }
        foreach (var (key, english) in entries)
            {
                var marked = english.Replace("{{", "\u0001").Replace("}}", "\u0002");
                var found = Hole.Matches(marked);
                if (found.Count == 0) { exact[english.Replace("{{", "{").Replace("}}", "}")] = key; continue; }
                var regex = new StringBuilder("^");
                var holes = 0; var literal = 0; var longest = ""; var seen = new HashSet<int>(); var specs = new Dictionary<int, string?>();
                var at = 0;
                foreach (Match hole in found)
                {
                    var lit = marked[at..hole.Index].Replace('\u0001', '{').Replace('\u0002', '}');
                    literal += lit.Length;
                    if (lit.Length > longest.Length) longest = lit;
                    regex.Append(Regex.Escape(lit));
                    var n = int.Parse(hole.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (!specs.ContainsKey(n) || specs[n] is null) specs[n] = hole.Groups[2].Success ? hole.Groups[2].Value : null;
                    // A name in quotes («{0}», '{0}') is the person's own: kept as written.
                    if (lit.EndsWith('«') || lit.EndsWith('“') || lit.EndsWith('"') || lit.EndsWith('\'')) specs[n] = Verbatim;
                    holes = Math.Max(holes, n + 1);
                    // A number's place ({0:N0} files) takes only a number, so
                    // "Selected files" is not read as a count of files.
                    var number = hole.Groups[2].Success && NumberSpec.IsMatch(hole.Groups[2].Value);
                    regex.Append(seen.Add(n) ? "(?<h" + n + ">" + (number ? "~?[0-9][0-9.,]*" : ".*?") + ")" : "\\k<h" + n + ">");
                    at = hole.Index + hole.Length;
                }
                var tail = marked[at..].Replace('\u0001', '{').Replace('\u0002', '}');
                literal += tail.Length;
                if (tail.Length > longest.Length) longest = tail;
                regex.Append(Regex.Escape(tail));
                var specList = new string?[holes];
                foreach (var (n, spec) in specs) specList[n] = spec;
                patterns.Add((new Regex(regex.Append('$').ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant), holes, specList, key, literal, longest));
            }
        return (exact, patterns.OrderByDescending(p => p.Item5).Select(p => (p.Item1, p.Item2, p.Item3, p.Item4, p.Item6)).ToList());
    });

    private static readonly char[] Edges = [' ', '\n', '\r'];
    private const string Trimmed = "\u0001";

    // An entry found without its edges is shown without them too.
    private static string Entry(string key) => key.EndsWith(Trimmed, StringComparison.Ordinal) ? Get(key[..^1]).Trim(Edges) : Get(key);

    private static readonly Regex NumberSpec = new(@"^(?:[NnFfPp]\d*|[0#.,]+)$", RegexOptions.CultureInvariant);

    private static readonly Regex Hole = new(@"\{(\d+)(?:,-?\d+)?(?::([^}]*))?\}", RegexOptions.CultureInvariant);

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
