using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Backspace.Localization;
using Xunit;

namespace Backspace.Tests.Localization;

/// <summary>P011: every text of the window layouts comes from Strings.resx,
/// English exactly as the layouts had it, so other languages can replace it
/// and the English screens stay the same.</summary>
public sealed class LayoutTextsTests
{
    private static readonly Regex Literal = new(
        "\\s(Text|Content|ToolTip\\.Tip|PlaceholderText|Header|AutomationProperties\\.Name|Title|Watermark)=\"([^\"]*)\"",
        RegexOptions.CultureInvariant);
    private static readonly Regex Key = new("\\{l:Tr ([A-Za-z0-9_]+)\\}", RegexOptions.CultureInvariant);

    private static string Source()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Backspace", "Backspace.csproj"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "Backspace");
    }

    private static IEnumerable<string> Layouts() => Directory.EnumerateFiles(Source(), "*.axaml", SearchOption.AllDirectories)
        .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));

    private static Dictionary<string, string> English() => XDocument.Load(Path.Combine(Source(), "Localization", "Strings.resx"))
        .Root!.Elements("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);

    [Fact]
    public void No_layout_writes_a_text_itself()
    {
        var left = Layouts().SelectMany(f => Literal.Matches(File.ReadAllText(f))
                .Where(m => !m.Groups[2].Value.StartsWith('{') && m.Groups[2].Value.Any(char.IsAsciiLetter))
                .Select(m => Path.GetFileName(f) + ": " + m.Value.Trim()))
            .ToList();
        Assert.True(left.Count == 0, "Texts written in the layout instead of Strings.resx (P011):\n" + string.Join("\n", left));
    }

    // A binding's StringFormat='Next: {0}' is a text too: {l:Tr Key} instead.
    [Fact]
    public void No_binding_formats_a_text_itself()
    {
        var format = new Regex("StringFormat='([^']*)'", RegexOptions.CultureInvariant);
        var left = Layouts().SelectMany(f => format.Matches(File.ReadAllText(f))
                // A date or number format ({0:yyyy-MM-dd}) is not a text.
                .Where(m => Regex.IsMatch(Regex.Replace(m.Groups[1].Value, "\\{\\d+:[^}]*\\}", ""), "[A-Za-z]{2,}"))
                .Select(m => Path.GetFileName(f) + ": " + m.Value))
            .ToList();
        Assert.True(left.Count == 0, "Texts written in a binding's StringFormat instead of Strings.resx (P011):\n" + string.Join("\n", left));
    }

    [Fact]
    public void Every_text_a_layout_names_is_in_Strings_resx_and_every_entry_is_used()
    {
        var english = English();
        var used = Layouts().SelectMany(f => Key.Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).ToHashSet();
        Assert.NotEmpty(used);
        Assert.Empty(used.Where(k => !english.ContainsKey(k)));
        // Code_ entries are the program's own sentences, Shown_ the texts it
        // keeps in English as data and shows translated (Tr.Shown).
        Assert.Empty(english.Keys.Where(k => !used.Contains(k) && !k.StartsWith("Code_", StringComparison.Ordinal) && !k.StartsWith("Shown_", StringComparison.Ordinal)));
    }

    [Fact]
    public void In_English_each_text_is_exactly_what_the_layout_had()
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            foreach (var (key, text) in English()) Assert.Equal(text, Tr.Get(key));
            // A sample the layouts showed before P011, character for character.
            Assert.Equal("Snapshots are off.\nOpen files may be missed.", Tr.Get("MainWindow_SnapshotsAreOffOpenFiles"));
            Assert.Equal("Activity & logs", Tr.Get("MainWindow_ActivityLogs"));
        }
        finally { CultureInfo.CurrentUICulture = before; }
    }

    // A line break typed into a Strings file becomes \r\n in a Windows
    // checkout and \n elsewhere; written &#10; it is \n on every system.
    [Fact]
    public void Line_breaks_in_texts_are_written_as_10_so_every_system_reads_the_same()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Source(), "Localization"), "Strings*.resx"))
        {
            var raw = File.ReadAllText(file);
            var broken = Regex.Matches(raw, "<value>[^<]*[\r\n][^<]*</value>").Select(m => m.Value).ToList();
            Assert.True(broken.Count == 0, Path.GetFileName(file) + " has a text with a typed line break: " + string.Join(" | ", broken));
        }
    }

    [Fact]
    public void Portuguese_is_Brazilian_whatever_Portuguese_the_computer_uses()
    {
        Assert.Equal("pt-BR", Tr.Choose(null, CultureInfo.GetCultureInfo("pt-BR")).Name);
        Assert.Equal("pt-BR", Tr.Choose(null, CultureInfo.GetCultureInfo("pt-PT")).Name);
        Assert.Equal("pt-BR", Tr.Choose("pt", CultureInfo.GetCultureInfo("en-US")).Name);
        Assert.Equal("fr", Tr.Choose(null, CultureInfo.GetCultureInfo("fr-CA")).Name);
        Assert.Equal("en", Tr.Choose(null, CultureInfo.GetCultureInfo("ja-JP")).Name);
        Assert.Contains(Tr.Languages, l => l.Code == "pt-BR");
        Assert.DoesNotContain(Tr.Languages, l => l.Code == "pt");
    }
}
