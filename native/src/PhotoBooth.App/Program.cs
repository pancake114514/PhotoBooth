using Avalonia;

namespace PhotoBooth.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions
            {
                // 默认 28MB 远小于 2K/4K 屏一屏 200+ 张 384px 缩略图+Mipmap 的显存占用，提升至 384MB 彻底消除纹理反复上传掉帧
                MaxGpuResourceSizeBytes = 384L * 1024 * 1024
            })
            .WithInterFont()
            .LogToTrace();
}
