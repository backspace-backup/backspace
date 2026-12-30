using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Backspace.Localization;
using Backspace.Services;

namespace Backspace.Views;

/// <summary>Says that a change of the settings couldn't be saved. A button
/// that saves a setting closed Backspace without a word when the disk was full
/// or a newer version had saved the settings (review, 29 December 2026, U463).
/// Any other error nobody expected still ends Backspace.</summary>
internal static class UnsavedSettings
{
    private static bool s_shown;

    internal static void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Something was stopped, by "Stop waiting" while another program holds
        // the settings for one, and nothing expected it. Only that ends: it
        // closed Backspace without a word, with what ran in it (review,
        // 30 December 2026, U463).
        if (e.Exception is OperationCanceledException)
        {
            e.Handled = true;
            AppLogger.For(nameof(UnsavedSettings)).Warning(e.Exception, "What was under way in the window was stopped");
            return;
        }
        if (!ConfigStore.IsNotSaved(e.Exception)) return;
        e.Handled = true;
        Show(e.Exception);
    }

    /// <summary>One message at a time: a second change that fails for the
    /// same reason adds nothing.</summary>
    internal static async void Show(Exception error, Window? owner = null)
    {
        AppLogger.For(nameof(UnsavedSettings)).Error(error, "A change of the settings could not be saved");
        if (s_shown) return;
        s_shown = true;
        try
        {
            var message = new DestructiveConfirmWindow(Tr.Get("Code_UnsavedSettings_Title"), Tr.Format("Code_UnsavedSettings_Text", Tr.Shown(error.Message)), "");
            var windows = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows ?? [];
            owner ??= windows.LastOrDefault(w => w.IsActive) ?? windows.LastOrDefault(w => w.IsVisible);
            if (owner is { IsVisible: true }) { await message.ShowDialog(owner); return; }
            var closed = new System.Threading.Tasks.TaskCompletionSource();
            message.Closed += (_, _) => closed.TrySetResult();
            message.Show();
            await closed.Task;
        }
        catch (Exception ex) { AppLogger.For(nameof(UnsavedSettings)).Error(ex, "The message about it could not be shown"); }
        finally { s_shown = false; }
    }
}
