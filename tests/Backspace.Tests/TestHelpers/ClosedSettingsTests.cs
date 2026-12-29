using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.TestHelpers;

public sealed class ClosedSettingsTests
{
    [AvaloniaFact]
    public void A_closed_settings_page_no_longer_follows_its_view_model()
    {
        using var vm = new SettingsViewModel();
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Content = view, Width = 900, Height = 600 };
        window.Show();
        Assert.Same(vm, view.DataContext);
        window.Close();
        Assert.Null(view.DataContext);
    }
}
