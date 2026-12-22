using System;
using System.Collections.Generic;


namespace Backspace.Services;

/// <summary>
/// One rule of an exclude file, matched against a path as restic matches it
/// (internal/filter/filter.go and Go's <c>filepath.Match</c>):
///
/// • The rule is cleaned as Go's <c>filepath.Clean</c> does (doubled slashes,
///   <c>.</c>, <c>..</c> and a trailing <c>/</c>) and split at each slash. A
///   leading <c>/</c> ties it to the top; otherwise it may start at any name.
/// • It matches a run of whole names, and everything below them.
/// • In a name, <c>*</c> is any characters, <c>?</c> one of them and
///   <c>[…]</c> one of a class (<c>[^…]</c> one not in it). A name that is
///   <c>**</c> is zero or more names.
///
/// <para>It was a regular expression per rule until U438 (22 December 2026).
/// The engine that can't be slowed down by a pathological rule (U152) keeps
/// about 0.7 MB of tables per rule: with some 250 rules, 190 of the 265 MB
/// Backspace held while it waited, and as much again in each process of the
/// background service. This one keeps the rule's text. Its time is bounded by
/// the length of the name times that of the rule: only the last <c>*</c> of a
/// name is ever tried again.</para>
/// </summary>
internal sealed class ResticGlob
{
    private enum Kind : byte { Text, Any, Star, Class }

    /// <param name="Ranges">For a class: its characters, from and to.</param>
    private readonly record struct Token(Kind Kind, string Text = "", bool Negated = false, (int From, int To)[]? Ranges = null);

    /// <summary>The names between the rule's <c>**</c>: each run is found
    /// after the one before it.</summary>
    private readonly Token[][][] _runs;
    private readonly bool _rooted;
    /// <summary>The rule can't match anything ("." or an empty rule).</summary>
    private readonly bool _never;

    private ResticGlob(bool rooted, bool never, Token[][][] runs) { _rooted = rooted; _never = never; _runs = runs; }

    /// <summary>A rule that matches nothing.</summary>
    internal static readonly ResticGlob Nothing = new(false, true, []);

    /// <summary>Reads a rule (without its <c>!</c>). Null when restic refuses
    /// it: an unclosed or malformed <c>[…]</c>.</summary>
    /// <param name="ignoreCase">The rule is compared with lowercase paths, as
    /// restic does for <c>--iexclude-file</c>.</param>
    internal static ResticGlob? Parse(string? glob, bool ignoreCase)
    {
        if (string.IsNullOrEmpty(glob)) return Nothing;
        if (ignoreCase) glob = glob.ToLowerInvariant();
        var rooted = glob[0] is '/' or '\\';
        var names = Clean(glob, rooted);
        // "/" is the top and everything below it; "." is never a path's name.
        if (names.Count == 0) return rooted ? new(true, false, [[]]) : Nothing;
        var runs = new List<Token[][]>();
        var run = new List<Token[]>();
        foreach (var name in names)
        {
            if (name == "**") { runs.Add(run.ToArray()); run.Clear(); continue; }
            if (ParseName(name) is not { } tokens) return null;
            run.Add(tokens);
        }
        runs.Add(run.ToArray());
        return new(rooted, false, runs.ToArray());
    }

    /// <summary>The rule's names, as Go's <c>filepath.Clean</c> leaves them.</summary>
    private static List<string> Clean(string glob, bool rooted)
    {
        var names = new List<string>();
        foreach (var name in glob.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == ".") continue;
            if (name != "..") { names.Add(name); continue; }
            var drive = names.Count == 1 && names[0].Length == 2 && names[0][1] == ':' && char.IsAsciiLetter(names[0][0]);
            if (names.Count > 0 && names[^1] != ".." && !drive) names.RemoveAt(names.Count - 1);
            // Above the top there is nothing; a relative rule keeps it, and
            // no path has a name "..".
            else if (!rooted && !drive) names.Add(name);
        }
        return names;
    }

    private static Token[]? ParseName(string name)
    {
        var tokens = new List<Token>();
        var from = 0;
        for (var i = 0; i < name.Length;)
        {
            var c = name[i];
            if (c is not ('*' or '?' or '[')) { i++; continue; }
            if (i > from) tokens.Add(new(Kind.Text, name[from..i]));
            if (c == '[')
            {
                if (ParseClass(name, ref i) is not { } group) return null;
                tokens.Add(group);
            }
            else
            {
                if (c == '?') tokens.Add(new(Kind.Any));
                else if (tokens.Count == 0 || tokens[^1].Kind != Kind.Star) tokens.Add(new(Kind.Star));
                i++;
            }
            from = i;
        }
        if (name.Length > from) tokens.Add(new(Kind.Text, name[from..]));
        return tokens.ToArray();
    }

    /// <summary>Go's syntax: an optional <c>^</c>, then one or more characters
    /// or ranges, none of them a bare <c>-</c> or a first <c>]</c>.</summary>
    private static Token? ParseClass(string name, ref int i)
    {
        i++; // [
        var negated = i < name.Length && name[i] == '^';
        if (negated) i++;
        var ranges = new List<(int, int)>();
        while (true)
        {
            if (i < name.Length && name[i] == ']' && ranges.Count > 0) { i++; break; }
            if (ReadOne(name, ref i) is not { } low) return null;
            var high = low;
            if (name[i] == '-')
            {
                i++;
                if (ReadOne(name, ref i) is not { } to) return null;
                high = to;
            }
            ranges.Add((low, high));
        }
        return new(Kind.Class, "", negated, ranges.ToArray());

        static int? ReadOne(string name, ref int i)
        {
            if (i >= name.Length || name[i] is '-' or ']') return null;
            var width = Width(name, i);
            var value = width == 2 ? char.ConvertToUtf32(name[i], name[i + 1]) : name[i];
            i += width;
            return i < name.Length ? value : null; // the class must still be closed
        }
    }

    /// <summary>A character beyond the first 65,536 takes two places.</summary>
    private static int Width(ReadOnlySpan<char> text, int i) =>
        i + 1 < text.Length && char.IsHighSurrogate(text[i]) && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;

    /// <summary>Whether the rule matches a path.</summary>
    /// <param name="path">The path without a leading or trailing <c>/</c>, in
    /// lowercase when the rule ignores case.</param>
    /// <param name="names">Where each of its names is (<see cref="SplitNames"/>).</param>
    internal bool IsMatch(ReadOnlySpan<char> path, ReadOnlySpan<Range> names)
    {
        if (_never) return false;
        // Each run of names as early as it fits leaves the most room for the
        // next; what follows the last one is below what the rule matches.
        var at = 0;
        for (var r = 0; r < _runs.Length; r++)
        {
            var run = _runs[r];
            var last = names.Length - run.Length;
            if (last > 0 && _rooted && r == 0) last = 0;
            for (; ; at++)
            {
                if (at > last) return false;
                if (Fits(run, path, names, at)) break;
            }
            at += run.Length;
        }
        return true;
    }

    private static bool Fits(Token[][] run, ReadOnlySpan<char> path, ReadOnlySpan<Range> names, int at)
    {
        // The last names first: the most specific, so most paths fail at once.
        for (var k = run.Length - 1; k >= 0; k--)
            if (!NameMatches(run[k], path[names[at + k]])) return false;
        return true;
    }

    private static bool NameMatches(Token[] tokens, ReadOnlySpan<char> name)
    {
        int t = 0, i = 0, star = -1, tried = 0;
        while (i < name.Length)
        {
            if (t < tokens.Length)
            {
                if (tokens[t].Kind == Kind.Star)
                {
                    if (t == tokens.Length - 1) return true;
                    star = t++; tried = i;
                    continue;
                }
                if (Take(tokens[t], name, i) is > 0 and var width) { i += width; t++; continue; }
            }
            // The last "*" takes one more character; an earlier one never
            // needs to: what lies between them was found as early as it can be.
            if (star < 0) return false;
            tried += Width(name, tried);
            i = tried; t = star + 1;
        }
        while (t < tokens.Length && tokens[t].Kind == Kind.Star) t++;
        return t == tokens.Length;
    }

    /// <summary>How much of the name the token takes at <paramref name="i"/>; 0 when it doesn't match.</summary>
    private static int Take(in Token token, ReadOnlySpan<char> name, int i)
    {
        if (token.Kind == Kind.Text) return name[i..].StartsWith(token.Text) ? token.Text.Length : 0;
        var width = Width(name, i);
        if (token.Kind == Kind.Any) return width;
        var value = width == 2 ? char.ConvertToUtf32(name[i], name[i + 1]) : name[i];
        var found = false;
        foreach (var (from, to) in token.Ranges!) if (value >= from && value <= to) { found = true; break; }
        return found != token.Negated ? width : 0;
    }

    /// <summary>Whether the rule matches one name on its own.</summary>
    internal bool MatchesName(string name, bool ignoreCase)
        => IsMatch(ignoreCase ? name.ToLowerInvariant() : name, [new Range(0, name.Length)]);

    /// <summary>Where each name of <paramref name="path"/> is; returns how many
    /// there are, or -1 when <paramref name="into"/> is too small.</summary>
    internal static int SplitNames(ReadOnlySpan<char> path, Span<Range> into)
    {
        int count = 0, from = 0;
        while (true)
        {
            var slash = path[from..].IndexOf('/');
            var to = slash < 0 ? path.Length : from + slash;
            if (count == into.Length) return -1;
            into[count++] = from..to;
            if (slash < 0) return count;
            from = to + 1;
        }
    }
}
