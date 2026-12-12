using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U127 (4 November 2026): exceptions that can never bring anything
/// back, because the folder above them is excluded whole.</summary>
public sealed class DeadExceptionTests
{
    [Fact]
    public void An_exception_under_a_folder_excluded_whole_is_reported_with_the_fix()
    {
        var dead = Assert.Single(FilterTranslator.DeadExceptions("cache/\n!cache/keep/"));
        Assert.Equal("!cache/keep/ can never apply: the backup never looks inside cache, which cache/ excludes. "
            + "To keep it, exclude what cache contains (cache/*) rather than the folder itself.", dead);
        // With wildcards: the Code Cache folder is excluded wherever it is.
        Assert.Single(FilterTranslator.DeadExceptions("?:/Users/*/AppData/**/Code Cache/\n!?:/Users/*/AppData/Roaming/App/Code Cache/keep/"));
    }

    [Theory]
    [InlineData("cache/*\n!cache/keep/")]            // the contents are excluded, not the folder
    [InlineData("*.tmp\n!important.tmp")]             // a file exception at the top
    [InlineData("!?:/Program Files/")]                // nothing above it
    [InlineData("logs/\n!other/keep/")]               // unrelated folder
    [InlineData("")]
    public void Exceptions_that_can_apply_are_not_reported(string rules)
        => Assert.Empty(FilterTranslator.DeadExceptions(rules));

    [Fact]
    public void Exceptions_that_reopen_an_excluded_folder_level_by_level_apply()
    {
        // local_c's Chrome and Program Files rules: Chrome is excluded except
        // its extension settings, each level reopened before the next is
        // emptied, as an import from another backup program writes them.
        const string rules = """
            ?:/Program Files*/*
            !?:/Program Files*
            ?:/Program Files*/*
            !?:/Program Files*/*
            ?:/Program Files*/*/*
            ?:/Users/*/AppData/*/Google/Chrome/*
            !?:/Users/*/AppData/*/Google/Chrome
            ?:/Users/*/AppData/*/Google/Chrome/*
            !?:/Users/*/AppData/*/Google/Chrome/User Data
            ?:/Users/*/AppData/*/Google/Chrome/User Data/*
            !?:/Users/*/AppData/*/Google/Chrome/User Data/*
            ?:/Users/*/AppData/*/Google/Chrome/User Data/*/*
            !?:/Users/*/AppData/*/Google/Chrome/User Data/*/Local Extension Settings
            """;
        Assert.Empty(FilterTranslator.DeadExceptions(rules));
        // Without the levels above it reopened, the same exception is dead.
        Assert.NotEmpty(FilterTranslator.DeadExceptions("!?:/Users/*/AppData/*/Google/Chrome/User Data/*/Local Extension Settings\n?:/Users/*/AppData/*/Google/Chrome/*\n"));
    }
}
