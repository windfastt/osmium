using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Tray;

/// <summary>
/// The notification-area menu as a native Win32 popup menu, built from the <see cref="TrayMenu"/> model each time it
/// opens: access keys, check marks, the default item in bold, disabled items and submenus. Shown at the anchor point
/// (Windows keeps it inside the work area of that point's monitor) after the tray window takes the foreground, and
/// followed by a posted <c>WM_NULL</c>, so it closes when the user clicks elsewhere; keyboard navigation, Esc and UI
/// Automation are Windows' own. The chosen item runs after the menu has closed.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class NativeMenu
{
    private const uint MIIM_STATE = 0x1, MIIM_ID = 0x2, MIIM_SUBMENU = 0x4, MIIM_STRING = 0x40, MIIM_FTYPE = 0x100;
    private const uint MFT_SEPARATOR = 0x800, MFS_DISABLED = 0x3, MFS_CHECKED = 0x8, MFS_DEFAULT = 0x1000;
    private const uint TPM_RIGHTBUTTON = 0x2, TPM_RETURNCMD = 0x100, TPM_BOTTOMALIGN = 0x20, TPM_RIGHTALIGN = 0x8, TPM_NONOTIFY = 0x80;

    /// <summary>Shows <paramref name="items"/> at the screen point and runs the one chosen (if any).</summary>
    public static void Show(nint owner, IReadOnlyList<TrayMenuItem> items, int x, int y)
    {
        var actions = new List<Action?>();
        nint menu = Build(items, actions);
        uint chosen;
        try
        {
            if (x == 0 && y == 0 && GetCursorPos(out var p)) (x, y) = (p.X, p.Y);
            SetForegroundWindow(owner);
            chosen = (uint)TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY | TPM_BOTTOMALIGN | TPM_RIGHTALIGN, x, y, owner, 0);
            PostMessageW(owner, 0 /* WM_NULL */, 0, 0);
        }
        finally { DestroyMenu(menu); }
        if (chosen > 0 && chosen <= actions.Count) actions[(int)chosen - 1]?.Invoke();
    }

    private static nint Build(IReadOnlyList<TrayMenuItem> items, List<Action?> actions)
    {
        nint menu = CreatePopupMenu();
        uint position = 0;
        foreach (var item in items)
        {
            var info = new MENUITEMINFOW { cbSize = (uint)sizeof(MENUITEMINFOW) };
            if (item.Text is null)
            {
                info.fMask = MIIM_FTYPE;
                info.fType = MFT_SEPARATOR;
                InsertMenuItemW(menu, position++, true, &info);
                continue;
            }
            info.fMask = MIIM_STRING | MIIM_STATE | MIIM_ID;
            info.fState = (item.Enabled ? 0 : MFS_DISABLED) | (item.Checked ? MFS_CHECKED : 0) | (item.Default ? MFS_DEFAULT : 0);
            actions.Add(item.Invoke);
            info.wID = (uint)actions.Count;
            if (item.Submenu is { } sub)
            {
                info.fMask |= MIIM_SUBMENU;
                info.hSubMenu = Build(sub, actions); // destroyed with its parent
            }
            fixed (char* text = item.Text)
            {
                info.dwTypeData = text;
                info.cch = (uint)item.Text.Length;
                if (!InsertMenuItemW(menu, position++, true, &info)) AppLog.Warn("A menu item could not be added: " + item.Text);
            }
        }
        return menu;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MENUITEMINFOW
    {
        public uint cbSize, fMask, fType, fState, wID;
        public nint hSubMenu, hbmpChecked, hbmpUnchecked;
        public nuint dwItemData;
        public char* dwTypeData;
        public uint cch;
        public nint hbmpItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InsertMenuItemW(nint menu, uint item, [MarshalAs(UnmanagedType.Bool)] bool byPosition, MENUITEMINFOW* info);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT point);
}
