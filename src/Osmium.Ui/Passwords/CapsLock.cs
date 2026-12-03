using System.Runtime.InteropServices;

namespace Osmium.Ui.Passwords;

/// <summary>Whether Caps Lock is on: Windows' key state (Avalonia's key modifiers do not carry it); false elsewhere.</summary>
internal static partial class CapsLock
{
    private const int VkCapital = 0x14;

    /// <summary>Tests: the state to report instead of the keyboard's (null: the keyboard's).</summary>
    internal static bool? Override { get; set; }

    public static bool IsOn
    {
        get
        {
            if (Override is { } forced) return forced;
            if (!OperatingSystem.IsWindows()) return false;
            return (GetKeyState(VkCapital) & 1) != 0;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int virtualKey);
}
