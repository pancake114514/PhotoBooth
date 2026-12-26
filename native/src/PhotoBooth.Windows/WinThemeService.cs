using System.Runtime.InteropServices;

namespace PhotoBooth.Windows;

/// <summary>
/// Windows 原生窗口主题适配：通过 DWM API 实时切换深浅色沉浸式标题栏
/// </summary>
public static partial class WinThemeService
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(
        nint hwnd,
        int attr,
        ref int attrValue,
        int attrSize);

    public static void ApplyTitleBarTheme(nint hwnd, bool isDark)
    {
        if (hwnd == 0) return;

        int useDark = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));

        // Windows 11 标题栏颜色精确贴合应用底色（COLORREF 格式为 0x00BBGGRR）
        int captionColor = isDark ? 0x00131212 : 0x00EFECEC;
        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
    }
}
