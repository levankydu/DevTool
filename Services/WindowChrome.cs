using Avalonia.Controls;
using System.Runtime.InteropServices;

namespace PathwayDevTool.Services;

/// <summary>
/// Applies the Windows 11 dark caption to Avalonia windows so the native
/// title bar matches the in-app Fluent theme.
/// </summary>
internal static class WindowChrome
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void ApplyDarkTitleBar(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;

        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return;

        int enabled = 1;
        if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeLegacy, ref enabled, sizeof(int));

        // COLORREF is 0x00BBGGRR.
        int caption = 0x0013100E; // #0E1013
        DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref caption, sizeof(int));

        int text = 0x00F7F4F1; // #F1F4F7
        DwmSetWindowAttribute(handle, DwmwaTextColor, ref text, sizeof(int));
    }
}
