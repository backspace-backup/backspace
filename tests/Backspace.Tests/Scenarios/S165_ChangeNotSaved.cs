using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U463 (code review, 29 December 2026): a newer Backspace saved the settings
/// (or the disk is full) while this window was open. Move down closed
/// Backspace without a word, and so did every other button that saves a
/// setting. The change is refused with the reason and Backspace goes on.
/// "Stop waiting", while another program holds the settings, ended it the
/// same way: only that change is given up.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S165_ChangeNotSaved : ScenarioBase
{
    protected override string ScenarioName => "S165-change-not-saved";

    [AvaloniaFact] public async Task Run_S165() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Backups.Add(new Backup { Name = "Documents", SourcePaths = { ctx.MakeSource("documents", targetBytes: 2_000) } });
            cfg.Backups.Add(new Backup { Name = "Photos", SourcePaths = { ctx.MakeSource("photos", targetBytes: 2_000) } });
        });
        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 700, DataContext = main });
        await ctx.Driver.PumpAsync(300);
        var backups = host.GetVisualDescendants().OfType<Control>().Select(c => c.DataContext).OfType<BackupsViewModel>().First();
        string[] Names() => ServiceLocator.Config.Current.Backups.Select(b => b.Name).Where(n => n is "Documents" or "Photos").ToArray();
        Assert.Equal(["Documents", "Photos"], Names());

        // A change that itself goes wrong is a fault of Backspace's own: not this message.
        Assert.False(ConfigStore.IsNotSaved(Assert.Throws<IOException>(() => ServiceLocator.Config.Update(_ => throw new IOException("ours")))));

        DestructiveConfirmWindow? message = null;
        var opened = 0;
        using var watching = Window.WindowOpenedEvent.AddClassHandler<DestructiveConfirmWindow>((w, _) => { message = w; opened++; });
        var kept = File.ReadAllText(AppPaths.ConfigFile);
        try
        {
            var format = System.Text.RegularExpressions.Regex.Replace(kept, "\"schemaVersion\": \\d+", "\"schemaVersion\": 99");
            Assert.NotEqual(kept, format);
            File.WriteAllText(AppPaths.ConfigFile, format);
            var card = backups.Cards.First(c => c.Name == "Documents");
            backups.MoveDownCommand.Execute(card);
            Assert.True(ctx.Driver.WaitFor(() => message is not null, 10_000));
            await ctx.Driver.PumpAsync(200);
            var texts = string.Join("\n", message!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            Assert.Contains("Your change was not saved", texts);
            Assert.Contains("Backspace could not save its settings", texts);
            Assert.Equal(format, File.ReadAllText(AppPaths.ConfigFile));
            Assert.Equal(["Documents", "Photos"], Names());
            ctx.Snapshot(message, "the change was not saved",
                "\"Your change was not saved\": Backspace could not save its settings, so they are as they were before, with the reason (saved by a newer version). One button, OK; Backspace stays open.");
            message.Close();
            await ctx.Driver.PumpAsync(100);
            Assert.Equal(1, opened);
        }
        finally { File.WriteAllText(AppPaths.ConfigFile, kept); }

        // Once it can be saved again, the same button works.
        ServiceLocator.Config.Load();
        backups.MoveDownCommand.Execute(backups.Cards.First(c => c.Name == "Documents"));
        Assert.True(ctx.Driver.WaitFor(() => Names() is ["Photos", "Documents"], 10_000));
        Assert.Equal(1, opened);

        // Another program holds the settings; "Stop waiting" gives up that change only.
        var delay = FileAccessRetry.NoticeDelay;
        FileAccessRetry.NoticeDelay = TimeSpan.FromMilliseconds(200);
        Exception? stopped = null;
        void Unhandled(object? sender, Avalonia.Threading.DispatcherUnhandledExceptionEventArgs e) => stopped = e.Exception;
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += Unhandled;
        try
        {
            using (new FileStream(AppPaths.ConfigFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                backups.MoveDownCommand.Execute(backups.Cards.First(c => c.Name == "Photos"));
                Assert.True(ctx.Driver.WaitFor(() => FileAccessRetry.Snapshot().Any(n => n.Path == AppPaths.ConfigFile), 10_000));
                await ctx.Driver.PumpAsync(300);
                ctx.Snapshot(host, "the settings are held by another program",
                    "Moving a backup while another program holds the settings: \"Waiting for a Backspace file another program is using\", with Stop waiting. Clicked, only the move is given up; Backspace stays open.");
                FileAccessRetry.Snapshot().First(n => n.Path == AppPaths.ConfigFile).StopCommand.Execute(null);
                Assert.True(ctx.Driver.WaitFor(() => stopped is not null, 10_000));
                foreach (var other in FileAccessRetry.Snapshot()) other.StopCommand.Execute(null);
            }
            Assert.IsAssignableFrom<OperationCanceledException>(stopped);
            await ctx.Driver.PumpAsync(300);
            Assert.Equal(["Photos", "Documents"], Names());
            Assert.Equal(1, opened); // They chose it: nothing more is said.
            backups.MoveDownCommand.Execute(backups.Cards.First(c => c.Name == "Photos"));
            Assert.True(ctx.Driver.WaitFor(() => Names() is ["Documents", "Photos"], 10_000));
        }
        finally { FileAccessRetry.NoticeDelay = delay; Avalonia.Threading.Dispatcher.UIThread.UnhandledException -= Unhandled; }
        host.Close();
    }
}
