namespace Backspace.Services;

/// <summary>
/// Pairs the tray icon's clicks into double-clicks (U300, 4 December 2026).
/// Avalonia reports each left click on the icon, never the double-click, so
/// a double-click arrives as two clicks. The first click acts at once: it
/// shows and focuses the window (Refocus when it already had the focus,
/// which the taskbar took when the icon was pressed). The second click, if
/// it comes within the system's double-click time, puts the window away to
/// the tray, but only when the window had the focus before the first click;
/// otherwise it does nothing, so a double-click on a window in the
/// background brings it forward and leaves it there.
/// </summary>
internal sealed class TrayClickGesture
{
    public enum Action { Show, Refocus, HideToTray, None }

    /// <summary>How long after a Backspace window lost the focus a click on
    /// the icon still counts as made while it had it: pressing the icon gives
    /// the focus to the taskbar before the click arrives.</summary>
    public const long FocusGraceMs = 700;

    private long _firstAt;
    private bool _pending;
    private bool _firstHadFocus;

    public Action Click(long nowMs, bool windowHadFocus, long doubleClickMs)
    {
        if (_pending && nowMs - _firstAt <= doubleClickMs)
        {
            _pending = false;
            return _firstHadFocus ? Action.HideToTray : Action.None;
        }
        _pending = true;
        _firstAt = nowMs;
        _firstHadFocus = windowHadFocus;
        return windowHadFocus ? Action.Refocus : Action.Show;
    }
}
