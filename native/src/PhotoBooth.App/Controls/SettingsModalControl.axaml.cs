using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using PhotoBooth.Windows;

namespace PhotoBooth.App.Controls;

public sealed partial class SettingsModalControl : UserControl
{
    private AppServices? _services;
    private TopLevel? _topLevel;
    private AppSettings _settings = new();
    private bool _suppressSwitch;
    private bool _busy;

    public event Action? Closed;
    public event Action? DataImported;
    public event Action<AppSettings>? SettingsUpdated;

    public SettingsModalControl()
    {
        InitializeComponent();
    }

    public void Open(AppServices services, TopLevel topLevel)
    {
        _services = services;
        _topLevel = topLevel;
        _settings = services.Settings.Get();
        StorageMsgText.IsVisible = false;
        MigrationBox.IsVisible = false;

        RenderControls();
        RefreshStatsAsync();
        Focus();
    }

    private void RenderControls()
    {
        BuildSeg(ThemeSegPanel,
            [("system", "跟随系统"), ("light", "明亮"), ("dark", "暗黑")],
            _settings.Theme,
            v => UpdateSetting(s => s.Theme = v));

        BuildSeg(WheelSegPanel,
            [("zoom", "缩放"), ("navigate", "翻页")],
            _settings.LightboxWheelMode,
            v => UpdateSetting(s => s.LightboxWheelMode = v));
        WheelDescText.Text = _settings.LightboxWheelMode == "navigate"
            ? "普通滚轮翻页，按住 Ctrl + 滚轮缩放"
            : "普通滚轮直接缩放，使用左右方向键或按钮翻页";

        BuildSeg(DoubleClickSegPanel,
            [("fullscreen", "切换全屏"), ("actual", "切换 1:1")],
            _settings.LightboxDoubleClick,
            v => UpdateSetting(s => s.LightboxDoubleClick = v));
        DoubleClickDescText.Text = _settings.LightboxDoubleClick == "fullscreen"
            ? "双击图片切换窗口全屏"
            : "双击图片在适应窗口与 1:1 原始尺寸之间切换";

        BuildSeg(IntervalSegPanel,
            [("2000", "2 秒"), ("3000", "3 秒"), ("5000", "5 秒"), ("8000", "8 秒")],
            _settings.SlideshowInterval.ToString(),
            v => UpdateSetting(s => s.SlideshowInterval = int.Parse(v)));

        _suppressSwitch = true;
        LoopSwitch.IsChecked = _settings.SlideshowLoop;
        _suppressSwitch = false;

        BuildSeg(SidePanelSegPanel,
            [("open", "默认展开"), ("closed", "默认收起"), ("remember", "记住上次")],
            _settings.LightboxSidePanelMode,
            v => UpdateSetting(s => s.LightboxSidePanelMode = v));

        BuildSeg(AutoScanSegPanel,
            [("off", "关闭"), ("active", "当前相册"), ("all", "全部相册")],
            _settings.AutoScanOnStartup,
            v => UpdateSetting(s => s.AutoScanOnStartup = v));

        BuildSeg(DiskIoSegPanel,
            [("hdd", "机械硬盘"), ("balanced", "标准"), ("ssd", "固态硬盘")],
            _settings.DiskIoMode,
            v => UpdateSetting(s => s.DiskIoMode = v));
        DiskIoDescText.Text = _settings.DiskIoMode switch
        {
            "hdd" => "机械硬盘模式：限制为 2 并发顺序读取，避免磁头频繁寻道抖动",
            "ssd" => "固态硬盘模式：最高 8 并发加速扫描与缩略图重建",
            _ => "标准模式：4 并发均衡调度"
        };

        BuildSeg(BasemapSegPanel,
            [("amap", "高德"), ("amap-sat", "卫星"), ("osm", "OSM"), ("arcgis", "ArcGIS"), ("remember", "记住上次")],
            _settings.DefaultBasemap,
            v => UpdateSetting(s => s.DefaultBasemap = v));

        BuildSeg(ProxyModeSegPanel,
            [("system", "跟随系统"), ("custom", "自定义代理")],
            _settings.OsmProxyMode,
            v =>
            {
                if (v == "system")
                {
                    UpdateSetting(s => s.OsmProxyMode = "system");
                }
                else
                {
                    var curUrl = (ProxyInput.Text ?? _settings.OsmProxyUrl).Trim();
                    UpdateSetting(s =>
                    {
                        s.OsmProxyMode = "custom";
                        s.OsmProxyUrl = curUrl;
                    });
                }
            });

        ProxyBox.IsVisible = _settings.OsmProxyMode == "custom";
        ProxyInput.Text = _settings.OsmProxyUrl;
        ProxyHintText.Foreground = this.FindResource("Text3Brush") as IBrush;
        ProxyHintText.Text = "支持 http / https / socks5 / socks4；填写主机与端口后点击「应用」立即生效";
    }

    private void BuildSeg(Panel panel, (string Val, string Label)[] options, string activeVal, Action<string> onSelect)
    {
        panel.Children.Clear();
        foreach (var (val, label) in options)
        {
            var v = val;
            var btn = new Button { Content = label };
            btn.Classes.Add("seg-btn");
            if (v == activeVal) btn.Classes.Add("on");
            btn.Click += (_, _) => onSelect(v);
            panel.Children.Add(btn);
        }
    }

    private void UpdateSetting(Action<AppSettings> mutator)
    {
        if (_services is null) return;
        var (next, err) = _services.Settings.Update(mutator);
        _settings = next;
        if (err is not null)
        {
            ProxyHintText.Foreground = this.FindResource("FavBrush") as IBrush;
            ProxyHintText.Text = err;
            return;
        }
        RenderControls();
        SettingsUpdated?.Invoke(_settings);
    }

    private void RefreshStatsAsync()
    {
        if (_services is null) return;
        _ = Task.Run(() => _services.Thumbs.GetStorageStats(_services.Repo.DbPath))
            .ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                var stats = t.Result;
                Dispatcher.UIThread.Post(() => ApplyStats(stats));
            });
    }

    private void ApplyStats(StorageStats stats)
    {
        var isCustom = !string.IsNullOrEmpty(_settings.CacheDir) ||
                       !string.Equals(stats.CacheDir, stats.DefaultCacheDir, StringComparison.OrdinalIgnoreCase);
        CacheDirTagText.Text = isCustom ? "自定义" : "默认";
        CacheDirPathText.Text = stats.CacheDir;
        ResetCacheBtn.IsVisible = isCustom;

        ThumbsStatsText.Text =
            $"384px 高清：{stats.ThumbsCount} 张（{TwoTierThumbManager.FormatBytes(stats.ThumbsBytes)}） · " +
            $"96px 微缩略图包：{stats.MicroThumbsCount} 张（{TwoTierThumbManager.FormatBytes(stats.MicroThumbsBytes)}）";
        PreviewsStatsText.Text = $"{stats.PreviewsCount} 张 · {TwoTierThumbManager.FormatBytes(stats.PreviewsBytes)}";
        DbStatsText.Text = $"{TwoTierThumbManager.FormatBytes(stats.DbBytes)}（含评分、收藏与 EXIF 索引）";

        ClearThumbsBtn.IsEnabled = !_busy && (stats.ThumbsCount > 0 || stats.MicroThumbsCount > 0);
        ClearPreviewsBtn.IsEnabled = !_busy && stats.PreviewsCount > 0;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CloseBtn.IsEnabled = !busy;
        ChooseCacheBtn.IsEnabled = !busy;
        SwitchOnlyCacheBtn.IsEnabled = !busy;
        ResetCacheBtn.IsEnabled = !busy;
        OpenCacheBtn.IsEnabled = !busy;
        ClearThumbsBtn.IsEnabled = !busy;
        ClearPreviewsBtn.IsEnabled = !busy;
        ExportBtn.IsEnabled = !busy;
        ImportBtn.IsEnabled = !busy;
    }

    private void ShowStorageMsg(string text, bool isError)
    {
        StorageMsgText.Text = text;
        StorageMsgText.Foreground = this.FindResource(isError ? "FavBrush" : "OkTextColor") is Color c
            ? new SolidColorBrush(c)
            : (this.FindResource(isError ? "FavBrush" : "AccentBrush") as IBrush);
        StorageMsgText.IsVisible = true;
    }

    // ---------- 事件处理 ----------

    private void OnLoopChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressSwitch) return;
        UpdateSetting(s => s.SlideshowLoop = LoopSwitch.IsChecked == true);
    }

    private void OnApplyProxyClick(object? sender, RoutedEventArgs e)
    {
        var raw = (ProxyInput.Text ?? "").Trim();
        var (normalized, err) = SettingsService.ValidateProxyUrl(raw);
        if (err is not null)
        {
            ProxyHintText.Foreground = this.FindResource("FavBrush") as IBrush;
            ProxyHintText.Text = err;
            return;
        }
        UpdateSetting(s =>
        {
            s.OsmProxyMode = "custom";
            s.OsmProxyUrl = normalized!;
        });
        ProxyHintText.Foreground = this.FindResource("AccentBrush") as IBrush;
        ProxyHintText.Text = $"已保存并应用（当前代理：{_settings.OsmProxyUrl}）";
    }

    private async void OnChooseAndMigrateCacheClick(object? sender, RoutedEventArgs e) =>
        await RunChooseCacheDirAsync(migrateFiles: true);

    private async void OnSwitchOnlyCacheClick(object? sender, RoutedEventArgs e) =>
        await RunChooseCacheDirAsync(migrateFiles: false);

    private async Task RunChooseCacheDirAsync(bool migrateFiles)
    {
        if (_services is null || _topLevel is null || _busy) return;
        var picked = await _topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = migrateFiles ? "选择新缓存目录（将迁移现有缓存）" : "选择新缓存目录（仅切换路径）",
            AllowMultiple = false
        });
        if (picked.Count == 0) return;
        var target = picked[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(target)) return;

        var isDefault = string.Equals(
            Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(_services.UserDataDir).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

        await ExecuteCacheMigrationAsync(target, isDefault ? "" : Path.GetFullPath(target), migrateFiles, isReset: isDefault);
    }

    private async void OnResetCacheClick(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _busy) return;
        await ExecuteCacheMigrationAsync(_services.UserDataDir, "", migrateFiles: true, isReset: true);
    }

    private async Task ExecuteCacheMigrationAsync(string targetDir, string persistValue, bool migrateFiles, bool isReset)
    {
        if (_services is null) return;
        var folderPaths = _services.Repo.ListFolders().Select(f => f.Path);
        var (ok, resolved, err) = TwoTierThumbManager.ValidateCacheTargetDir(targetDir, _services.Thumbs.CacheBaseDir, folderPaths);
        if (!ok)
        {
            ShowStorageMsg(err ?? "目录无效", isError: true);
            return;
        }

        SetBusy(true);
        StorageMsgText.IsVisible = false;
        MigrationBox.IsVisible = migrateFiles;
        MigrationBar.Value = 0;
        MigrationText.Text = "正在停止扫描并准备迁移…";

        try
        {
            await _services.Scanner.CancelAllScansAndWaitAsync();

            var res = await _services.Thumbs.MigrateCacheDirectoryAsync(resolved!, migrateFiles, p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    MigrationBox.IsVisible = true;
                    CancelMigrationBtn.IsVisible = p.Phase != "cleaning";
                    MigrationText.Text = p.Phase switch
                    {
                        "preparing" => "正在准备迁移并等待当前任务结束…",
                        "cleaning" => "正在清理旧目录缓存…",
                        _ => $"正在迁移缓存 {p.Done} / {p.Total}（{TwoTierThumbManager.FormatBytes(p.CopiedBytes)} / {TwoTierThumbManager.FormatBytes(p.TotalBytes)}）"
                    };
                    MigrationBar.Value = p.Total > 0 ? Math.Clamp(p.Done * 100.0 / p.Total, 0, 100) : (p.Phase == "cleaning" ? 100 : 12);
                });
            });

            if (res.Canceled)
            {
                ShowStorageMsg("已取消迁移，原缓存目录保持不变", isError: false);
                return;
            }
            if (res.Error is not null)
            {
                ShowStorageMsg(res.Error, isError: true);
                return;
            }

            UpdateSetting(s => s.CacheDir = persistValue);
            if (migrateFiles)
            {
                var skipText = res.SkippedCleanup > 0 ? $"（{res.SkippedCleanup} 个旧文件正被占用已跳过清理）" : "";
                ShowStorageMsg(
                    isReset
                        ? $"已恢复默认缓存路径并迁移 {res.MovedFiles} 个文件（{TwoTierThumbManager.FormatBytes(res.MovedBytes)}）{skipText}"
                        : $"已迁移 {res.MovedFiles} 个缓存文件（{TwoTierThumbManager.FormatBytes(res.MovedBytes)}）到新目录{skipText}",
                    isError: false);
            }
            else
            {
                ShowStorageMsg("已切换缓存路径，浏览照片时将在新目录按需生成缓存", isError: false);
            }
        }
        finally
        {
            MigrationBox.IsVisible = false;
            SetBusy(false);
            RefreshStatsAsync();
        }
    }

    private void OnCancelMigrationClick(object? sender, RoutedEventArgs e) => _services?.Thumbs.CancelMigration();

    private void OnOpenCacheDirClick(object? sender, RoutedEventArgs e)
    {
        if (_services is not null) WinShellService.OpenPath(_services.Thumbs.CacheBaseDir);
    }

    private void OnOpenDataDirClick(object? sender, RoutedEventArgs e)
    {
        if (_services is not null) WinShellService.OpenPath(_services.UserDataDir);
    }

    private async void OnClearThumbsClick(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _busy) return;
        SetBusy(true);
        try
        {
            await Task.Run(() => _services.Thumbs.ClearThumbs());
            ShowStorageMsg("已清空缩略图与微缩略图缓存，浏览时将按需重建", isError: false);
        }
        finally
        {
            SetBusy(false);
            RefreshStatsAsync();
        }
    }

    private async void OnClearPreviewsClick(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _busy) return;
        SetBusy(true);
        try
        {
            await Task.Run(() => _services.Thumbs.ClearPreviews());
            ShowStorageMsg("已清空旧版预览缓存", isError: false);
        }
        finally
        {
            SetBusy(false);
            RefreshStatsAsync();
        }
    }

    private async void OnExportBackupClick(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _topLevel is null || _busy) return;
        var file = await _topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出评分与收藏备份",
            SuggestedFileName = $"photobooth-backup-{DateTime.Now:yyyy-MM-dd}.json",
            FileTypeChoices = [new FilePickerFileType("JSON 备份文件") { Patterns = ["*.json"] }]
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        SetBusy(true);
        try
        {
            var items = await Task.Run(() => _services.Repo.ExportUserMeta());
            var payload = new UserMetaBackupPayload(1, DateTime.UtcNow.ToString("O"), items);
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(path, json);
            ShowStorageMsg($"已导出 {items.Count} 条评分/收藏记录", isError: false);
        }
        catch (Exception ex)
        {
            ShowStorageMsg($"导出失败：{ex.Message}", isError: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnImportBackupClick(object? sender, RoutedEventArgs e)
    {
        if (_services is null || _topLevel is null || _busy) return;
        var files = await _topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "导入评分与收藏备份",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("JSON 备份文件") { Patterns = ["*.json"] }]
        });
        if (files.Count == 0) return;
        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        SetBusy(true);
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > 50L * 1024 * 1024)
            {
                ShowStorageMsg("备份文件过大（超过 50MB），已取消导入", isError: true);
                return;
            }
            var text = await File.ReadAllTextAsync(path);
            var (items, err) = SqliteRepository.ParseBackupJson(text);
            if (err is not null || items is null)
            {
                ShowStorageMsg(err ?? "解析失败", isError: true);
                return;
            }
            var (matched, total) = await Task.Run(() => _services.Repo.ImportUserMeta(items));
            ShowStorageMsg(
                matched < total
                    ? $"已恢复 {matched} / {total} 条记录（其余路径尚未在当前相册索引中）"
                    : $"已恢复全部 {matched} 条评分/收藏记录",
                isError: false);
            if (matched > 0) DataImported?.Invoke();
        }
        catch (Exception ex)
        {
            ShowStorageMsg($"导入失败：{ex.Message}", isError: true);
        }
        finally
        {
            SetBusy(false);
            RefreshStatsAsync();
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (!_busy) Closed?.Invoke();
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_busy) Closed?.Invoke();
    }

    private void OnModalSurfacePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !_busy)
        {
            Closed?.Invoke();
            e.Handled = true;
        }
    }
}
