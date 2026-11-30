using Avalonia.Controls;
using System.Runtime.InteropServices;

namespace PathwayDevTool.Services.Ui;

/// <summary>
/// Applies the Windows 11 caption colors to Avalonia windows so the native
/// title bar matches the in-app Fluent theme (Dark or Light).
/// </summary>
internal static class WindowChrome
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    // COLORREF is 0x00BBGGRR; values mirror AppBackgroundBrush / TextPrimaryBrush in Styles/Colors.axaml.
    private const int DarkCaption = 0x000F0C0B;  // #0B0C0F
    private const int DarkText = 0x00F2EDEC;     // #ECEDF2
    private const int LightCaption = 0x00F2EDEB; // #EBEDF2
    private const int LightText = 0x001C1615;    // #15161C

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Styles the title bar using the theme currently applied by <see cref="ThemeService"/>.</summary>
    public static void ApplyTitleBar(Window window) => ApplyTitleBar(window, ThemeService.IsDark);

    public static void ApplyTitleBar(Window window, bool dark)
    {
        if (!OperatingSystem.IsWindows()) return;

        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return;

        int immersive = dark ? 1 : 0;
        if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref immersive, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeLegacy, ref immersive, sizeof(int));

        int caption = dark ? DarkCaption : LightCaption;
        DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref caption, sizeof(int));

        int text = dark ? DarkText : LightText;
        DwmSetWindowAttribute(handle, DwmwaTextColor, ref text, sizeof(int));
    }
}
