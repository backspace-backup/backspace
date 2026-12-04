using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Backspace.Views;

/// <summary>Asked once when Backspace first opens from the Downloads folder
/// (U301): move it to its own folder, to one the person chooses, or keep it
/// where it is. Closing the window counts as keeping it.</summary>
internal sealed class DownloadsMoveWindow : Window
{
    internal enum Choice { Keep, Move, Choose }
    private Choice _choice = Choice.Keep;

    internal DownloadsMoveWindow(string currentFolder, string recommended, string? reason)
    {
        Title = "Backspace";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BS.Brush.BgBase");

        var title = new TextBlock { Text = "Move Backspace out of Downloads?", TextWrapping = TextWrapping.Wrap };
        title.Classes.Add("card-title");
        var body = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"Backspace is running from {currentFolder}. It keeps its settings, backup history and saved sign-ins "
                + "in a Backspace.config folder beside Backspace.exe, and Downloads is a folder people clear out "
                + "(Windows can also be set to empty it by itself).\n\n"
                + $"Recommended: {recommended}" + (reason is null ? "" : $"\n{reason}") + "\n\n"
                + "Backspace moves itself there and opens again. Only Backspace's own files move; nothing else in Downloads is touched. "
                + "This question is asked only once.",
        };
        body.Classes.Add("body");

        var keep = new Button { Content = "Keep it here", IsCancel = true };
        keep.Classes.Add("ghost");
        keep.Click += (_, _) => { _choice = Choice.Keep; Close(_choice); };
        var choose = new Button { Content = "Choose another folder…" };
        choose.Classes.Add("ghost");
        choose.Click += (_, _) => { _choice = Choice.Choose; Close(_choice); };
        var move = new Button { Content = "Move it there", IsDefault = true };
        move.Classes.Add("primary");
        move.Click += (_, _) => { _choice = Choice.Move; Close(_choice); };

        Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(34, 32, 34, 28),
            Spacing = 18,
            Children =
            {
                new StackPanel { Spacing = 8, Children = { title, body } },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10,
                    Children = { keep, choose, move } },
            },
        };
    }
}
