namespace Osmium.Tray.Host.Tray;

/// <summary>What reaches the tray host from its hidden window: Explorer restarting, the theme changing, the end of the
/// session, and what happens on the notification-area icon. Called on the tray thread.</summary>
public interface ITrayEvents
{
    /// <summary><c>TaskbarCreated</c>: Explorer restarted; the icon is added again.</summary>
    void OnTaskbarCreated();

    /// <summary>The app theme, high contrast, the system colours, the displays or the DPI changed: the menu and the
    /// frames follow.</summary>
    void OnThemeChanged();

    /// <summary><c>WM_QUERYENDSESSION</c> (also Restart Manager's close request): answers yes and starts the clean stop.</summary>
    bool OnQueryEndSession();

    /// <summary><c>WM_ENDSESSION</c> with the session really ending: stop cleanly within the time Windows gives.</summary>
    void OnEndSession();

    /// <summary>A click, <c>NIN_SELECT</c>, <c>NIN_KEYSELECT</c> or a double-click: open the main window.</summary>
    void OnIconOpen();

    /// <summary><c>WM_CONTEXTMENU</c> on the icon: the menu at the given screen point.</summary>
    void OnIconMenu(int x, int y);

    void OnBalloonShown();

    /// <summary>The balloon was hidden or timed out.</summary>
    void OnBalloonGone();

    void OnBalloonClicked();

    /// <summary><c>WM_POWERBROADCAST</c> with a resume: the PC woke from sleep or hibernation.</summary>
    void OnResumed();
}

/// <summary>
/// Turns the hidden window's messages into <see cref="ITrayEvents"/>: one table both the window procedure and the tests
/// (with a fake message source) go through.
/// </summary>
public static class TrayMessages
{
    public const uint WM_NULL = 0x0000, WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016, WM_SETTINGCHANGE = 0x001A,
        WM_SYSCOLORCHANGE = 0x0015, WM_THEMECHANGED = 0x031A, WM_CONTEXTMENU = 0x007B, WM_LBUTTONUP = 0x0202,
        WM_LBUTTONDBLCLK = 0x0203, WM_TIMER = 0x0113, WM_APP = 0x8000, WM_DISPLAYCHANGE = 0x007E, WM_DPICHANGED = 0x02E0,
        WM_POWERBROADCAST = 0x0218;

    /// <summary><c>WM_POWERBROADCAST</c>'s resume events: after any wake, and after a wake by the user.</summary>
    public const uint PBT_APMRESUMEAUTOMATIC = 0x0012, PBT_APMRESUMESUSPEND = 0x0007;

    public const uint NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401, NIN_BALLOONSHOW = 0x0402, NIN_BALLOONHIDE = 0x0403,
        NIN_BALLOONTIMEOUT = 0x0404, NIN_BALLOONUSERCLICK = 0x0405;

    /// <summary>The icon's callback message (<c>uCallbackMessage</c>).</summary>
    public const uint IconCallback = WM_APP + 1;

    /// <summary>The message the tray's synchronisation context posts to drain its queue.</summary>
    public const uint RunPosted = WM_APP + 2;

    /// <summary><c>ENDSESSION_CLOSEAPP</c>: Restart Manager asks the application to close (an installer update).</summary>
    public const long EndSessionCloseApp = 0x1;

    /// <summary>
    /// Dispatches one message. <paramref name="taskbarCreated"/> is the registered <c>TaskbarCreated</c> message. Returns
    /// the window procedure's result when the message was handled, or null to pass it to <c>DefWindowProc</c>.
    /// </summary>
    public static nint? Dispatch(ITrayEvents events, uint message, nuint wParam, nint lParam, uint taskbarCreated, string? settingName = null)
    {
        if (message == taskbarCreated && taskbarCreated != 0) { events.OnTaskbarCreated(); return 0; }
        switch (message)
        {
            case WM_SETTINGCHANGE:
                // "ImmersiveColorSet" (light or dark), and SPI_SETHIGHCONTRAST (0x0043) in wParam.
                if (settingName == "ImmersiveColorSet" || wParam == 0x0043) events.OnThemeChanged();
                return null;
            case WM_DISPLAYCHANGE:
            case WM_DPICHANGED:
            case WM_SYSCOLORCHANGE:
            case WM_THEMECHANGED:
                events.OnThemeChanged();
                return null;
            case WM_POWERBROADCAST:
                if (wParam is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND) events.OnResumed();
                return null;
            case WM_QUERYENDSESSION:
                return events.OnQueryEndSession() ? 1 : 0;
            case WM_ENDSESSION:
                if (wParam != 0) events.OnEndSession();
                return 0;
            case IconCallback:
                // NOTIFYICON_VERSION_4: the event in LOWORD(lParam), the anchor point in wParam.
                uint what = (uint)(lParam & 0xFFFF);
                int x = (short)(wParam & 0xFFFF), y = (short)((wParam >> 16) & 0xFFFF);
                switch (what)
                {
                    case NIN_SELECT or NIN_KEYSELECT or WM_LBUTTONDBLCLK: events.OnIconOpen(); break;
                    case WM_CONTEXTMENU: events.OnIconMenu(x, y); break;
                    case NIN_BALLOONSHOW: events.OnBalloonShown(); break;
                    case NIN_BALLOONHIDE or NIN_BALLOONTIMEOUT: events.OnBalloonGone(); break;
                    case NIN_BALLOONUSERCLICK: events.OnBalloonClicked(); break;
                }
                return 0;
        }
        return null;
    }
}
