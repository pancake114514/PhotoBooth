# PhotoBooth (Windows Native)

高性能 Windows 原生桌面相册管理工具：面向数万张本地照片（含机械硬盘冷库与苹果 HEIC/HDR），提供手机原生相册级的流畅网格浏览、GPU 硬件直绘大图、EXIF/GPS 解析、星级收藏与纯原生交互地图。

基于 **.NET 9 + Avalonia UI + SkiaSharp GPU + Mapsui + Windows 原生 WIC COM** 构建（无浏览器内核 / 无 Electron 开销）。

## 功能特性

- **极速虚拟网格（单画布 Skia GPU）**：
  - 2 万+ 照片恒定单画布渲染，零控件树回收卡顿
  - **64×64 RGB565 单文件纹理图集（`atlas.db`）+ 常驻轻量索引**：狂拖进度条全程零 SQLite `OFFSET` 查询、零逐图解码，极低 CPU 占用且实时满屏出图；停手瞬间无缝升级为 384px 高清缩略图
  - **Ctrl + 滚轮缩放卡片大小**（96~320px，指针锚定 + 280ms GPU FLIP 丝滑重排），支持 VSync 帧率无关指数阻尼平滑滚动
  - 侧边栏支持“全部照片”时间轴总览与多文件夹相册管理，可折叠为窄条并自由拖拽宽度
- **GPU 大图预览（Lightbox）**：
  - Windows 原生 **WIC COM** 硬件直解 HEIC/HEIF/AVIF/TIFF + **libjpeg-turbo SIMD** 解码 JPG/PNG/WebP，自动按 EXIF 方向旋正，无浏览器分块黑线
  - 支持以鼠标为中心的平滑缩放、1:1 原始像素查看、适应屏幕切换（切图默认复位适应屏幕）、全屏模式、幻灯片播放、右键定位到资源管理器 / 复制图片与路径
  - 右侧可收起 EXIF 信息栏，含拍摄参数、文件路径右键定位与**内置迷你地图**
- **纯原生交互地图（Mapsui）**：
  - 圆形缩略图标记与实时屏幕空间聚合，支持 **高德 / 高德卫星 / OSM / ArcGIS** 四套底图一键切换（国内底图自动 WGS-84 → GCJ-02 纠偏）
  - 暗黑模式自动适配暗色调地图瓦片，OSM 支持独立 HTTP/SOCKS5 代理配置
- **主题与数据安全**：
  - 支持明亮 / 暗黑 / 跟随系统，同步适配 Windows 11 DWM 沉浸式标题栏、大图底栏与地图底图
  - 索引数据库（`%APPDATA%\photobooth\photobooth.db`）与设置（`settings.json`）外置管理，**绝不修改或删除原始照片文件**；支持自定义缓存路径与原子迁移、评分/收藏 JSON 备份导入导出

## 技术栈

| 层 | 选型 |
| --- | --- |
| 运行时与 UI | .NET 9 (`net9.0-windows`) + Avalonia UI 11.2 |
| 渲染引擎 | SkiaSharp GPU（单画布虚拟网格 + 大图舞台 + 64px RGB565 纹理图集） |
| 图像解码 | Windows 原生 WIC COM (`IWICImagingFactory`) + SkiaSharp `SKCodec` |
| EXIF / 数据库 | MetadataExtractor（含苹果 10-bit HDR HEIC 兜底）+ Microsoft.Data.Sqlite (WAL) |
| 地图 | Mapsui.Avalonia 4.1 + BruTile（高德 / 卫星 / OSM / ArcGIS） |
| 打包分发 | 自包含便携版 `.zip` + Inno Setup Windows 安装包 `.exe` |

## 项目结构

```text
native/
├─ PhotoBooth.sln
├─ Directory.Build.props
├─ build-release.ps1                  # 一键发布 win-x64 便携版 .zip 与安装包 .exe
├─ installer/
│  └─ PhotoBooth.iss                  # Inno Setup 安装脚本
├─ src/
│  ├─ PhotoBooth.Core/                # SQLite、设置、EXIF、坐标纠偏、网格几何/动效、图集与两级缓存、增量扫描
│  ├─ PhotoBooth.Windows/             # 纯 COM WIC 解码器、Explorer 定位与 CF_DIB 剪贴板、DWM 标题栏主题
│  └─ PhotoBooth.App/                 # Avalonia 界面、Skia 虚拟网格、大图预览、Mapsui 地图与设置弹窗
└─ tests/
   └─ PhotoBooth.Tests/               # xUnit 单元测试（核心、解码/图集/迁移、地图聚合与坐标）
```

## 开发与构建

环境要求：Windows 10/11 (x64) + [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)（打包 `.exe` 安装程序另需 [Inno Setup](https://jrsoftware.org/isinfo.php)）。

```powershell
# 运行（Release 模式，推荐用于性能与流畅度测试）
dotnet run --project native\src\PhotoBooth.App -c Release

# 编译全部项目
dotnet build native\PhotoBooth.sln -c Release

# 运行单元测试
dotnet test native\PhotoBooth.sln -c Debug

# 打包自包含便携版 .zip（以及本地安装 Inno Setup 时的 .exe 安装包）
powershell -ExecutionPolicy Bypass -File native\build-release.ps1 -Version 2.0.0
```

## License

[MIT](LICENSE) © 2026 pancake114514
