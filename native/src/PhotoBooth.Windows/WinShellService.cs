using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace PhotoBooth.Windows;

/// <summary>
/// Windows 原生 Shell 与剪贴板互操作（资源管理器定位文件、默认程序打开、剪贴板复制带方向图片）
/// </summary>
public static partial class WinShellService
{
    private const uint CfUnicodeText = 13;
    private const uint CfDib = 8;
    private const uint GmemMoveable = 0x0002;
    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;
    private const uint MbSetForeground = 0x00010000;

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHParseDisplayName(
        string pszName,
        nint pbc,
        out nint ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [LibraryImport("shell32.dll")]
    private static partial int SHOpenFolderAndSelectItems(
        nint pidlFolder,
        uint cidl,
        nint apidl,
        uint dwFlags);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint pv);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint hWndNewOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint hWnd, string lpText, string lpCaption, uint uType);

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint uFormat, nint hMem);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint hMem);

    public static void ShowInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        var full = Path.GetFullPath(filePath);
        if (SHParseDisplayName(full, 0, out var pidl, 0, out _) == 0 && pidl != 0)
        {
            try
            {
                if (SHOpenFolderAndSelectItems(pidl, 0, 0, 0) == 0) return;
            }
            finally
            {
                CoTaskMemFree(pidl);
            }
        }

        // 回退方案
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
        }
        catch { }
    }

    public static void OpenPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    public static bool CopyText(string text)
    {
        if (!OpenClipboard(0)) return false;
        try
        {
            EmptyClipboard();
            var bytes = (text.Length + 1) * 2;
            var hMem = GlobalAlloc(GmemMoveable, (nuint)bytes);
            if (hMem == 0) return false;
            var ptr = GlobalLock(hMem);
            if (ptr == 0)
            {
                GlobalFree(hMem);
                return false;
            }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * 2, 0);
            }
            finally
            {
                GlobalUnlock(hMem);
            }

            if (SetClipboardData(CfUnicodeText, hMem) == 0)
            {
                GlobalFree(hMem);
                return false;
            }
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>将已按 EXIF 旋正的 SKBitmap 写入 Windows 原生 CF_DIB 剪贴板（微信/QQ/PS/画图通用）</summary>
    public static unsafe bool CopyBitmap(SKBitmap bitmap)
    {
        if (bitmap.Width <= 0 || bitmap.Height <= 0) return false;

        SKBitmap? converted = null;
        try
        {
            var src = bitmap;
            if (src.ColorType != SKColorType.Bgra8888)
            {
                converted = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
                using var c = new SKCanvas(converted);
                c.Clear(SKColors.White);
                c.DrawBitmap(src, 0, 0);
                src = converted;
            }

            var w = src.Width;
            var h = src.Height;
            var pixelBytes = (nuint)(w * h * 4);
            const nuint headerSize = 40;
            var totalBytes = headerSize + pixelBytes;

            var hMem = GlobalAlloc(GmemMoveable, totalBytes);
            if (hMem == 0) return false;
            var ptr = GlobalLock(hMem);
            if (ptr == 0)
            {
                GlobalFree(hMem);
                return false;
            }

            try
            {
                // BITMAPINFOHEADER（biHeight 为正表示自底向上存储，兼容性最佳）
                var hdr = (byte*)ptr;
                new Span<byte>(hdr, 40).Clear();
                *(int*)(hdr + 0) = 40;          // biSize
                *(int*)(hdr + 4) = w;           // biWidth
                *(int*)(hdr + 8) = h;           // biHeight (bottom-up)
                *(short*)(hdr + 12) = 1;        // biPlanes
                *(short*)(hdr + 14) = 32;       // biBitCount
                *(int*)(hdr + 16) = 0;          // biCompression = BI_RGB
                *(int*)(hdr + 20) = w * h * 4;  // biSizeImage

                var dstPixels = hdr + 40;
                var srcPixels = (byte*)src.GetPixels();
                var rowBytes = w * 4;
                var srcStride = src.RowBytes;
                for (var y = 0; y < h; y++)
                {
                    Buffer.MemoryCopy(
                        srcPixels + (long)(h - 1 - y) * srcStride,
                        dstPixels + (long)y * rowBytes,
                        rowBytes,
                        rowBytes);
                }
            }
            finally
            {
                GlobalUnlock(hMem);
            }

            if (!OpenClipboard(0))
            {
                GlobalFree(hMem);
                return false;
            }
            try
            {
                EmptyClipboard();
                if (SetClipboardData(CfDib, hMem) == 0)
                {
                    GlobalFree(hMem);
                    return false;
                }
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        finally
        {
            converted?.Dispose();
        }
    }

    /// <summary>在 Avalonia 尚未初始化或主循环崩溃时，弹出不依赖任何 UI 框架的原生 Windows 错误提示框</summary>
    public static void ShowErrorMessageBox(string title, string message)
    {
        try
        {
            _ = MessageBoxW(0, message, title, MbOk | MbIconError | MbSetForeground);
        }
        catch
        {
            // 极端无桌面会话场景下静默跳过弹窗，日志与 stderr 仍已输出
        }
    }
}
