using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Backspace.Services;

namespace Backspace.Tests.TestHelpers;

/// <summary>The window saves settings on another thread (U433): tests that
/// look at what was saved right after changing a control wait here first.</summary>
internal static class SettingsSaves
{
    /// <summary>Waits until every save asked for has ended and the window knows.</summary>
    internal static async Task DoneAsync()
    {
        do
        {
            await ServiceLocator.Config.WhenSaved();
            Dispatcher.UIThread.RunJobs();
        } while (ServiceLocator.Config.HasSavesUnderWay);
    }

    /// <summary>The same from a test that isn't async.</summary>
    internal static void Done()
    {
        var limit = DateTime.UtcNow.AddSeconds(30);
        do
        {
            while (ServiceLocator.Config.HasSavesUnderWay)
            {
                if (DateTime.UtcNow > limit) throw new TimeoutException("The settings were not saved within 30 seconds.");
                Thread.Sleep(5);
                Dispatcher.UIThread.RunJobs();
            }
            Dispatcher.UIThread.RunJobs();
        } while (ServiceLocator.Config.HasSavesUnderWay);
    }
}
