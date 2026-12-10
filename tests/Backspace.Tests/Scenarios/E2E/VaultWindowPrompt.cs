using System.Collections.Generic;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Views;

namespace Backspace.Tests.Scenarios.E2E;

// Kept apart from E63 (Windows only) so cross-platform scenarios (S137) use it too.
/// <summary>The real password window, typed into like a person would:
/// each answer is tried in turn (null cancels); each step is captured.</summary>
internal sealed class VaultWindowPrompt(ScenarioContext ctx, string label, params string?[] answers) : IVaultPrompt
{
    private readonly Queue<string?> _answers = new(answers);
    public List<VaultPromptMode> Asked { get; } = new();
    public Task<bool> AskAsync(VaultPromptRequest request)
        => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => AskOnUiThreadAsync(request));

    private async Task<bool> AskOnUiThreadAsync(VaultPromptRequest request)
    {
        Asked.Add(request.Mode);
        var window = new VaultPasswordWindow(request);
        ctx.Driver.Show(window);
        ctx.Driver.Pump();
        ctx.Snapshot(window, $"{label} - {request.Mode.ToString().ToLowerInvariant()} window",
            PromptNote(request.Mode));
        var attempt = 0;
        while (_answers.Count > 0)
        {
            var answer = _answers.Dequeue();
            if (answer is null) { window.Close(); return false; }
            window.EnterPassword(answer);
            ctx.Driver.Pump();
            await window.ConfirmAsync();
            ctx.Driver.Pump();
            if (window.Completed) return true;
            attempt++;
            ctx.Snapshot(window, $"{label} - {request.Mode.ToString().ToLowerInvariant()} refused {attempt}",
                "The password was refused and explained inside the window; nothing was written, the window stays open for another try: " + window.Error);
        }
        window.Close();
        return false;
    }

    private static string PromptNote(VaultPromptMode mode) => mode switch
    {
        VaultPromptMode.Create => "First credential: Backspace asks to choose a password for the saved passwords (none was asked before). With both boxes empty, the window warns that saved passwords would only be obscured.",
        VaultPromptMode.Unlock => "A computer without the key: the password is asked once, only because an action needs a saved password.",
        _ => mode.ToString(),
    };
}
