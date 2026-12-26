using PhotoBooth.Core;
using PhotoBooth.Core.Services;
using PhotoBooth.Windows;

namespace PhotoBooth.App;

/// <summary>
/// 应用核心服务容器：统一初始化数据库、设置、WIC 解码器、两级微缩略图缓存与增量扫描器。
/// 直接复用 %APPDATA%\photobooth 下的 photobooth.db 与 settings.json，与 Electron 版无缝衔接。
/// </summary>
public sealed class AppServices : IDisposable
{
    public string UserDataDir { get; }
    public SqliteRepository Repo { get; }
    public SettingsService Settings { get; }
    public WicImageDecoder Decoder { get; }
    public TwoTierThumbManager Thumbs { get; }
    public FolderScanner Scanner { get; }
    public bool CacheDirFellBack { get; }

    public AppServices()
    {
        UserDataDir = Constants.GetDefaultUserDataDir();
        Directory.CreateDirectory(UserDataDir);

        Settings = new SettingsService();
        Settings.Initialize(UserDataDir);

        Repo = new SqliteRepository(Path.Combine(UserDataDir, "photobooth.db"));
        Decoder = new WicImageDecoder();
        Thumbs = new TwoTierThumbManager(Decoder);

        var curSettings = Settings.Get();
        var (_, fellBack) = Thumbs.InitWithFallback(curSettings.CacheDir, UserDataDir);
        CacheDirFellBack = fellBack;
        Thumbs.SetDiskIoMode(curSettings.DiskIoMode);

        Scanner = new FolderScanner(Repo, Thumbs);

        Settings.SettingsChanged += s =>
        {
            Thumbs.SetDiskIoMode(s.DiskIoMode);
        };

        // 后台低优先级从现有 thumbs/*.jpg 极速回填 96px 单文件微缩略图包，并预热/构建 64px RGB565 纹理图集（atlas.db）
        Thumbs.StartBackfillMicroThumbs();
        Thumbs.StartAtlasWarmupAndBuild(() => Repo.ListOrderedThumbKeys());
    }

    public void Dispose()
    {
        Scanner.CancelAllScans();
        Thumbs.Dispose();
        Repo.Dispose();
    }
}
