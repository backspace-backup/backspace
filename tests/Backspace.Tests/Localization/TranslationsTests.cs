using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Localization;
using Backspace.Models;
using Xunit;

namespace Backspace.Tests.Localization;

/// <summary>P011: French, Spanish, Italian, Brazilian Portuguese and German.
/// Each language has every text with the same placeholders as English; texts
/// that come from the services in English are shown translated, except a
/// person's own names and the raw logs; English stays exactly as it was.</summary>
public sealed class TranslationsTests
{
    private static readonly string[] Languages = ["fr", "es", "it", "pt-BR", "de"];
    private static readonly Regex Hole = new(@"\{(\d+)(?:,-?\d+)?(?::[^}]*)?\}", RegexOptions.CultureInvariant);

    private static string Folder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Backspace", "Backspace.csproj"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "Backspace", "Localization");
    }

    private static Dictionary<string, string> Read(string file) => XDocument.Load(Path.Combine(Folder(), file))
        .Root!.Elements("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);

    private static string Holes(string text) => string.Join(",", Hole.Matches(text.Replace("{{", "").Replace("}}", ""))
        .Select(m => m.Value).Distinct().OrderBy(h => h, StringComparer.Ordinal));

    [Fact]
    public void Every_language_has_every_text_with_the_same_placeholders()
    {
        var english = Read("Strings.resx");
        foreach (var language in Languages)
        {
            var other = Read($"Strings.{language}.resx");
            Assert.Empty(english.Keys.Except(other.Keys));
            Assert.Empty(other.Keys.Except(english.Keys));
            var wrong = english.Where(e => Holes(e.Value) != Holes(other[e.Key])).Select(e => e.Key).ToList();
            Assert.True(wrong.Count == 0, language + ": placeholders differ in " + string.Join(", ", wrong));
            var empty = other.Where(e => english[e.Key].Length > 0 && e.Value.Trim().Length == 0).Select(e => e.Key).ToList();
            Assert.True(empty.Count == 0, language + ": empty texts " + string.Join(", ", empty));
        }
    }

    [Fact]
    public void Brazilian_Portuguese_is_the_pt_BR_file_and_there_is_no_other_Portuguese()
    {
        Assert.True(File.Exists(Path.Combine(Folder(), "Strings.pt-BR.resx")));
        Assert.False(File.Exists(Path.Combine(Folder(), "Strings.pt.resx")));
        Assert.False(File.Exists(Path.Combine(Folder(), "Strings.pt-PT.resx")));
    }

    private static T In<T>(string culture, Func<T> work)
    {
        var (ui, format) = (CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture);
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            return work();
        }
        finally { (CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture) = (ui, format); }
    }

    [Fact]
    public void In_English_a_text_from_the_services_is_shown_as_it_is()
    {
        Assert.Equal("Restore cancelled.", In("en-US", () => Tr.Shown("Restore cancelled.")));
        Assert.Equal("Weekly (Mon, Fri)", In("en-US", () => Tr.Shown("Weekly (Mon, Fri)")));
        var backup = new Backup();
        BackupMaintenanceDefaults.ApplyTo(backup);
        Assert.Equal("Every week Backspace removes old copies it no longer needs to keep and checks that the backup is complete, "
            + "reading back 1 GiB of the stored data to make sure it is undamaged; every month it restores some files to a temporary folder "
            + "to prove they come back.", In("en-US", () => BackupCheck.Sentence(backup)));
    }

    [Fact]
    public void In_another_language_a_text_from_the_services_is_translated()
    {
        Assert.Equal("Restauration annulée.", In("fr", () => Tr.Shown("Restore cancelled.")));
        Assert.Equal("Wiederherstellung abgebrochen.", In("de", () => Tr.Shown("Restore cancelled.")));
        Assert.Equal("Restauração cancelada.", In("pt-BR", () => Tr.Shown("Restore cancelled.")));
        // A text nobody translated comes back as it was, never emptied.
        Assert.Equal("Zzz, no such text.", In("fr", () => Tr.Shown("Zzz, no such text.")));
    }

    [Fact]
    public void A_shadow_copy_Windows_refused_reads_in_the_language_with_the_files_after_it()
    {
        // U402: the result of the owner's local_c on 13 December 2026, as a card shows it.
        var english = "Windows couldn't make a shadow copy of C: (VSS_E_PROVIDER_VETO), so files were read straight from the disk. "
            + @"2 files or folders couldn't be read, for example C:\Users\me\ntuser.dat.LOG2 (another program has it open). The rest of the backup is saved; the log lists each one.";
        var french = In("fr", () => Tr.Shown(english));
        Assert.StartsWith("Windows n’a pas pu créer de cliché instantané de C: (VSS_E_PROVIDER_VETO) ; les fichiers ont donc été lus directement sur le disque. ", french);
        Assert.DoesNotContain("couldn't", french);
        Assert.DoesNotContain("another program", french);
    }

    [Fact]
    public void A_number_in_a_text_is_written_the_way_the_language_writes_it()
    {
        var french = In("fr", () => Tr.Shown("1,234 files changed"));
        Assert.Equal(In("fr", () => string.Format(CultureInfo.CurrentCulture, "{0:N0}", 1234m)) + " fichiers modifiés", french);
        Assert.DoesNotContain("1,234", french);
    }

    [Fact]
    public void A_persons_own_name_in_quotes_stays_as_they_wrote_it()
    {
        // "Comparing…" is a text Backspace translates: as a name it must not be.
        Assert.Equal("Comparaison…", In("fr", () => Tr.Shown("Comparing…")));
        Assert.Equal("une autre sauvegarde vers « Comparing… »", In("fr", () => Tr.Shown("another backup to «Comparing…»")));
        Assert.Equal("Aucun lecteur nommé 'Comparing…' n’est monté", In("fr", () => Tr.Shown("No drive named 'Comparing…' is mounted")));
    }

    [Fact]
    public void Days_listed_in_a_schedule_are_each_translated()
    {
        Assert.Equal("Hebdomadaire (lun., ven.)", In("fr", () => Tr.Shown("Weekly (Mon, Fri)")));
        Assert.Equal("Wöchentlich um 20:00 (Mo, Fr)", In("de", () => Tr.Shown("Weekly at 20:00 (Mon, Fri)")));
        // A list of words Backspace doesn't know is left alone.
        Assert.Equal("Hebdomadaire (Mon, Zzz)", In("fr", () => Tr.Shown("Weekly (Mon, Zzz)")));
    }

    // Moving the texts to Strings.resx once turned "$$" into "$" (P011): the
    // help says how to write a $ in a rule, so it must say $$.
    [Fact]
    public void The_rules_help_still_says_to_write_a_dollar_twice()
    {
        foreach (var key in new[] { "Code_BackupEditor_OneResticRulePerLine", "Code_BackupEditor_OneResticRulePerLine2" })
        {
            Assert.EndsWith("Write a $ as $$.", In("en-GB", () => Tr.Get(key)));
            foreach (var language in new[] { "fr", "es", "it", "pt-BR", "de" })
                Assert.EndsWith("$$.", In(language, () => Tr.Get(key)));
        }
    }

    [Fact]
    public void A_count_is_only_read_where_the_text_has_a_number()
    {
        Assert.Equal(In("fr", () => string.Format(CultureInfo.CurrentCulture, "{0:N0} sur {1:N0}", 5310m, 12408m)) + " fichiers vérifiés", In("fr", () => Tr.Shown("5,310 of 12,408 files checked")));
        // Not a number: no count of files, the text stays as it is.
        Assert.Equal("Selected files checked", In("fr", () => Tr.Shown("Selected files checked")));
    }

    /// <summary>U419 and U416: an email's details and a check's new waiting
    /// texts are in the language set in Settings, the paths as written.</summary>
    [Fact]
    public void Email_details_and_network_waits_are_translated()
    {
        var details = "Details\n30,951 files or folders aren't in this backup:\n- 26,977 in C:\\ProgramData\\Containers\\Layers: online-only: kept only in the cloud, not downloaded and not in this backup\n    C:\\ProgramData\\Containers\\Layers\\a.exe\n    and 26,976 more";
        var french = In("fr", () => Tr.Shown(details));
        Assert.Contains("Détails", french);
        Assert.Contains("ne sont pas dans cette sauvegarde", french);
        Assert.Contains("en ligne uniquement", french);
        Assert.Contains("C:\\ProgramData\\Containers\\Layers\\a.exe", french);
        Assert.DoesNotContain("aren't in this backup", french);
        Assert.DoesNotContain("and 26", french);
        foreach (var text in new[]
        {
            "Waits for a network connection; it runs once the network is back, or right after the next backup there.",
            "«Google Drive» could not be reached (no network); it runs again when the network changes, a day later at the latest, or right after the next backup there.",
        })
            Assert.NotEqual(text, In("de", () => Tr.Shown(text)));
    }

    [Fact]
    public void A_line_cut_from_a_longer_text_is_translated_on_its_own()
    {
        // "\n\nLatest check: {0}" is kept with its line breaks; the line alone is found too.
        Assert.Equal("Restore check not run yet.\nEach check runs once right after the first backup; the tile turns green once every check has passed.\n\nLatest check: Data check passed 8h ago.",
            In("en-GB", () => Tr.Shown("Restore check not run yet.\nEach check runs once right after the first backup; the tile turns green once every check has passed.\n\nLatest check: Data check passed 8h ago.")));
        var french = In("fr", () => Tr.Shown("Restore check not run yet.\nEach check runs once right after the first backup; the tile turns green once every check has passed.\n\nLatest check: Data check passed 8h ago."));
        Assert.DoesNotContain("Latest check", french);
        Assert.DoesNotContain("passed", french);
        Assert.DoesNotContain("not run yet", french);
    }

    [Fact]
    public void Settings_choices_named_by_the_program_are_translated()
    {
        Assert.Equal("Système", In("fr", () => Tr.Shown("System")));
        Assert.Equal("Dunkel", In("de", () => Tr.Shown("Dark")));
        Assert.Equal("Esmeralda", In("es", () => Tr.Shown("Emerald")));
        Assert.Equal("Settimane", In("it", () => Tr.Shown("Weeks")));
    }

    [Fact]
    public void The_next_run_on_a_card_is_in_the_persons_language()
    {
        var daily = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) };
        var noon = DateTime.Today.AddHours(12);
        Assert.Equal("Tonight 20:00 (Daily)", In("en-GB", () => daily.DescribeNextRun(noon)));
        Assert.Equal("Ce soir 20:00 (Quotidienne)", In("fr", () => daily.DescribeNextRun(noon)));
        Assert.Equal("Prochaine : Ce soir 20:00 (Quotidienne)", In("fr", () => Tr.Format("BackupCard_Next0", daily.DescribeNextRun(noon))));
    }

    [Fact]
    public void The_checks_sentence_reads_naturally_in_another_language()
    {
        var backup = new Backup();
        backup.PruneSchedule = null;
        backup.Checks = [new BackupCheck { Kind = CheckKind.Structure }];
        Assert.Equal("Après chaque sauvegarde, Backspace supprime les anciennes copies qu’il n’a plus besoin de garder et vérifie que la sauvegarde est complète.",
            In("fr", () => BackupCheck.Sentence(backup)));
        Assert.Equal("After each backup Backspace removes old copies it no longer needs to keep and checks that the backup is complete.",
            In("en-US", () => BackupCheck.Sentence(backup)));
    }

    [AvaloniaFact]
    public void The_window_shows_service_texts_translated_but_keeps_the_raw_logs_as_written()
    {
        var (ui, format) = (CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture);
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr");
            ShownText.Start();
            var shown = new TextBlock { Text = "Restore cancelled." };
            var log = new TextBlock();
            var console = new Border { Child = log };
            ShownText.SetKeep(console, true);
            var window = new Window { Content = new StackPanel { Children = { shown, console } } };
            window.Show();
            log.Text = "Restore cancelled.";
            Assert.Equal("Restauration annulée.", shown.Text);
            Assert.Equal("Restore cancelled.", log.Text);
            window.Close();
        }
        finally { (CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture) = (ui, format); }
    }
}
