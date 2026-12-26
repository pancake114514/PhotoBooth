namespace PhotoBooth.Core;

public static class Constants
{
    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".gif",
        ".avif",
        ".heic",
        ".heif",
        ".bmp",
        ".tif",
        ".tiff"
    };

    public static bool IsSupportedImage(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// 与现有 Electron 版共享同一用户数据目录（%APPDATA%\photobooth），实现无缝读取 photobooth.db 与 settings.json
    /// </summary>
    public static string GetDefaultUserDataDir()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "photobooth");
    }
}
