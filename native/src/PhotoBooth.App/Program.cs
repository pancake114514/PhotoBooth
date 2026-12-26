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
                // 容纳全库 64px RGB565 图集页（2 万张 ≈ 160MB）+ 首屏 384px 高清纹理+Mipmap，确保狂拖与首屏零纹理颠簸
                MaxGpuResourceSizeBytes = 512L * 1024 * 1024
            })
            .WithInterFont()
            .LogToTrace();
}
