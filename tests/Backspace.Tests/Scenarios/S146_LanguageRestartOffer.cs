using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U388 (owner, 12 December 2026): "Why can't the language selector
/// just reload the languages on the app without a restart? If too complex at
/// the very least it should offer a popup to restart now (like when
/// updating)". Choosing another language in Settings asks this at once.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S146_LanguageRestartOffer : ScenarioBase
{
    protected override string ScenarioName => "S146-language-restart-offer";

    [AvaloniaFact] public async Task Run_S146() => await Run();

    protected override Task RunAsync(ScenarioContext ctx)
    {
        var dialog = SettingsViewModel.LanguageRestartDialog("Français");
        dialog.Width = 560; dialog.Height = 200;
        ctx.Driver.Show(dialog);
        Assert.Equal("Restart now", dialog.ProceedButton.Content);
        Assert.Equal("Later", dialog.CancelButton.Content);
        Assert.True(dialog.CancelButton.IsVisible);
        ctx.Snapshot(dialog, "restart for the new language",
            "Restart Backspace now?: it shows its texts in Français once it starts again; Restart now and Later.");
        dialog.Close();
        return Task.CompletedTask;
    }
}
