using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using PhotoBooth.App.Controls;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using PhotoBooth.Windows;

namespace PhotoBooth.App;

public sealed partial class MainWindow : Window
{
    private const int PageSize = 120;
    private const double SidebarMinWidth = 200.0;
    private const double SidebarMaxWidth = 400.0;
    private const double SidebarCollapsedWidth = 20.0;
    private const double SidebarCollapseDragThreshold = 110.0;

    private readonly AppServices _services;
    private readonly NativeUiState _uiState;
    private readonly DispatcherTimer _searchDebounce;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _scrollIndicatorHideTimer;
    private readonly TranslateTransform _scrollIndicatorTransform = new();
    private string _lastScrollIndicatorLabel = "";

    private List<FolderItem> _folders = [];
    private bool _isOverview = true;
    private long? _activeFolderId;
    private string _currentView = "grid";
    private bool _favoriteOnly;
    private int _exactRating;
    private int? _gtRating;
    private SortBy _sortBy = SortBy.TakenDesc;
    private string _searchQuery = "";

    private readonly Dictionary<int, IReadOnlyList<PhotoItem>> _photoPages = [];
    private List<GridIndexItem> _gridIndex = [];
    private readonly HashSet<int> _inflightPages = [];
    private readonly SemaphoreSlim _pageFetchGate = new(2);
    private volatile int _wantedStartPage;
    private volatile int _wantedEndPage = 2;
    private readonly ConcurrentDictionary<long, ScanProgress> _scanMap = new();
    private List<PhotoItem> _gpsPhotos = [];
    private int _gpsTotal;
    private int _loadSeq;
    private int _gpsSeq;
    private int _totalCount;
    private bool _sidebarCollapsed;
    private double _expandedSidebarWidth = 220;
    private bool _draggingSidebarSplitter;
    private double _sidebarWidthBeforeDrag = 220;
    private WindowState _preFullscreenState = WindowState.Normal;
    private string? _sessionBasemapOverride;
    private string _sessionBasemapDefaultBase = "";
    private string _lightboxSource = "grid";
    private PhotoItem? _currentLightboxPhoto;
    private bool _mapFilterDirty;
    private readonly MiniPhotoMapControl _miniMap = new();

    // 仅供 XAML 设计器使用的无参构造
    public MainWindow() : this(new AppServices()) { }

    public MainWindow(AppServices services)
    {
        _services = services;
        _uiState = NativeUiStateStore.Load(_services.UserDataDir);
        InitializeComponent();

        Width = _uiState.Width;
        Height = _uiState.Height;
        if (_uiState.IsMaximized) WindowState = WindowState.Maximized;
        _expandedSidebarWidth = _uiState.SidebarWidth;
        _sidebarCollapsed = _uiState.SidebarCollapsed;
        PhotoGrid.CellSize = _uiState.Cell;

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            var next = (SearchBox.Text ?? "").Trim();
            if (next != _searchQuery)
            {
                _searchQuery = next;
                ReloadCurrentView(clearImmediately: true);
            }
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            NoticeToast.IsVisible = false;
        };

        ScrollIndicatorBadge.RenderTransform = _scrollIndicatorTransform;
        _scrollIndicatorHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _scrollIndicatorHideTimer.Tick += (_, _) =>
        {
            _scrollIndicatorHideTimer.Stop();
            if (!GridScrollbar.IsDragging)
            {
                ScrollIndicatorBadge.Opacity = 0;
            }
        };

        BuildStarFilterButtons();
        ApplySidebarState();

        // 侧边栏分隔条：支持向左拖过最小宽度阈值（120px）时自动吸附收起，并记住拖拽前的展开宽度
        SidebarSplitter.DragStarted += (_, _) =>
        {
            if (_sidebarCollapsed) return;
            _draggingSidebarSplitter = true;
            _sidebarWidthBeforeDrag = Math.Clamp(
                MainSplitGrid.ColumnDefinitions[0].Width.Value,
                SidebarMinWidth,
                SidebarMaxWidth);
        };
        SidebarSplitter.DragCompleted += (_, _) =>
        {
            if (!_draggingSidebarSplitter) return;
            _draggingSidebarSplitter = false;
            if (!_sidebarCollapsed)
            {
                _expandedSidebarWidth = Math.Clamp(
                    MainSplitGrid.ColumnDefinitions[0].Width.Value,
                    SidebarMinWidth,
                    SidebarMaxWidth);
            }
        };
        SidebarSplitter.AddHandler(
            PointerMovedEvent,
            OnSidebarSplitterPointerMoved,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
            handledEventsToo: true);
        SidebarSplitter.AddHandler(
            PointerCaptureLostEvent,
            (_, _) => _draggingSidebarSplitter = false,
            RoutingStrategies.Bubble,
            handledEventsToo: true);

        // 绑定 Skia GPU 虚拟照片网格与悬浮滚动条
        PhotoGrid.Bind(_services.Thumbs, GetGridIndex, GetGridPhoto, EnsureGridRange);
        PhotoGrid.ScrollMetricsChanged += (top, vh, ch, reveal) =>
        {
            GridScrollbar.UpdateMetrics(top, vh, ch, reveal);
            if (GridScrollbar.IsDragging) UpdateScrollIndicator(top, show: true);
        };
        GridScrollbar.DragStarted += () => UpdateScrollIndicator(PhotoGrid.ScrollTop, show: true);
        GridScrollbar.ScrollRequested += top => PhotoGrid.ScrollTo(top, revealScrollbar: true, fromScrollbarDrag: true);
        GridScrollbar.DragEnded += () =>
        {
            PhotoGrid.NotifyScrollbarDragEnded();
            HideScrollIndicator(immediate: false);
        };
        PhotoGrid.CellSizeChanged += cell => _uiState.Cell = cell;
        PhotoGrid.PhotoActivated += OnPhotoActivated;
        PhotoGrid.PhotoContextMenuRequested += OnPhotoContextMenuRequested;

        _services.Scanner.ProgressChanged += OnScanProgress;

        // 挂载原生 Mapsui 主地图与大图右侧迷你地图
        NativeMap.Initialize(_services);
        NativeMap.BasemapChanged += OnMapBasemapChanged;
        NativeMap.PhotoClicked += OnMapPhotoClicked;

        _miniMap.Initialize(_services);
        Lightbox.MiniMapContainer.Child = _miniMap;
        Lightbox.Closed += OnLightboxClosed;
        Lightbox.ToggleFullscreenRequested += OnLightboxToggleFullscreen;
        Lightbox.SideOpenChanged += open => _services.Settings.Update(s => s.LightboxSideOpen = open);
        Lightbox.RatingChanged += OnLightboxRatingChanged;
        Lightbox.FavoriteChanged += OnLightboxFavoriteChanged;
        Lightbox.CurrentPhotoChanged += OnLightboxPhotoChanged;

        SettingsModal.Closed += () => SettingsModal.IsVisible = false;
        SettingsModal.DataImported += () => ReloadCurrentView(clearImmediately: true);
        SettingsModal.SettingsUpdated += OnSettingsUpdated;

        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        ActualThemeVariantChanged += (_, _) =>
        {
            SyncNativeTitleBar();
            if (_currentView == "map") PushMapState();
            if (Lightbox.IsVisible && _currentLightboxPhoto is { HasGps: true }) PushMiniMapState(_currentLightboxPhoto);
        };
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        SyncNativeTitleBar();
        RefreshFoldersAndLoad();

        if (_services.CacheDirFellBack)
        {
            ShowNotice("自定义缓存目录当前不可用，已临时回退到默认目录");
        }

        // 启动时按配置自动增量扫描
        var autoScan = _services.Settings.Get().AutoScanOnStartup;
        if ((autoScan == "all" || autoScan == "active") && _folders.Count > 0)
        {
            var ids = _folders.Select(f => f.Id).ToArray();
            _ = _services.Scanner.ScanFoldersSequentialAsync(ids);
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _scrollIndicatorHideTimer.Stop();
        _services.Scanner.ProgressChanged -= OnScanProgress;
        PhotoGrid.Detach();
        NativeMap.Detach();
        _miniMap.Detach();
        Lightbox.CloseAndCleanup();
        _uiState.IsMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            _uiState.Width = Width;
            _uiState.Height = Height;
        }
        if (!_sidebarCollapsed && MainSplitGrid.ColumnDefinitions[0].Width.Value >= SidebarMinWidth)
        {
            _expandedSidebarWidth = Math.Clamp(
                MainSplitGrid.ColumnDefinitions[0].Width.Value,
                SidebarMinWidth,
                SidebarMaxWidth);
        }
        _uiState.SidebarCollapsed = _sidebarCollapsed;
        _uiState.SidebarWidth = _expandedSidebarWidth;
        _uiState.Cell = PhotoGrid.CellSize;
        NativeUiStateStore.Save(_services.UserDataDir, _uiState);
    }

    private void SyncNativeTitleBar()
    {
        var handle = TryGetPlatformHandle()?.Handle ?? 0;
        if (handle == 0) return;
        WinThemeService.ApplyTitleBarTheme(handle, ActualThemeVariant == ThemeVariant.Dark);
    }

    // ---------- 数据加载与稀疏分页 ----------

    private void RefreshFoldersAndLoad()
    {
        _folders = _services.Repo.ListFolders();
        if (_folders.Count == 0)
        {
            _isOverview = false;
            _activeFolderId = null;
        }
        else if (!_isOverview && (!_activeFolderId.HasValue || _folders.All(f => f.Id != _activeFolderId.Value)))
        {
            _isOverview = true;
            _activeFolderId = null;
        }
        RebuildSidebarList();
        UpdateHeaderText();
        ReloadCurrentView(clearImmediately: true);
    }

    private PhotoListOptions BuildListOptions(bool skipCount = false) => new(
        FavoriteOnly: _favoriteOnly,
        ExactRating: _exactRating > 0 ? _exactRating : null,
        MinRating: _exactRating == 0 && _gtRating.HasValue ? _gtRating.Value + 1 : null,
        SortBy: _sortBy,
        Search: string.IsNullOrEmpty(_searchQuery) ? null : _searchQuery,
        SkipCount: skipCount);

    private long? EffectiveFolderId => _isOverview ? null : _activeFolderId;

    private void ReloadCurrentView(bool clearImmediately)
    {
        HideScrollIndicator(immediate: true);
        if (_folders.Count == 0 || (!_isOverview && !_activeFolderId.HasValue))
        {
            _loadSeq++;
            _gpsSeq++;
            _photoPages.Clear();
            _gridIndex = [];
            _inflightPages.Clear();
            _totalCount = 0;
            _gpsPhotos.Clear();
            _gpsTotal = 0;
            PhotoGrid.SetTotalCount(0, resetScroll: true);
            if (_currentView == "map") PushMapState();
            UpdateEmptyState();
            UpdateHeaderText();
            return;
        }

        if (_currentView == "map")
        {
            LoadGpsAsync();
            return;
        }

        var seq = ++_loadSeq;
        _inflightPages.Clear();
        _wantedStartPage = 0;
        _wantedEndPage = 2;
        if (clearImmediately)
        {
            _photoPages.Clear();
            _gridIndex = [];
            _totalCount = 0;
            PhotoGrid.SetTotalCount(0, resetScroll: true);
        }

        var folderId = EffectiveFolderId;
        var opts = BuildListOptions(skipCount: false);
        _ = FetchGridPageAsync(folderId, 0, seq, opts, replaceAll: true);
    }

    private async Task FetchGridPageAsync(long? folderId, int pageIndex, int seq, PhotoListOptions opts, bool replaceAll)
    {
        if (pageIndex < 0) return;
        if (!replaceAll && !_inflightPages.Add(pageIndex)) return;
        if (replaceAll) _inflightPages.Add(pageIndex);

        try
        {
            PhotoPage? page;
            List<GridIndexItem>? freshIndex = null;
            if (replaceAll)
            {
                // 首屏加载时同步拉取轻量全量索引（2 万条约 10ms / 1.3MB），后续快拖滚动条全程 0 SQLite OFFSET 查询
                var loaded = await Task.Run(() =>
                {
                    var idx = _services.Repo.ListGridIndex(folderId, opts);
                    var firstPage = _services.Repo.ListPhotos(folderId, pageIndex * PageSize, PageSize, opts with { SkipCount = true });
                    return (idx, firstPage);
                });
                freshIndex = loaded.idx;
                page = new PhotoPage(loaded.firstPage.Photos, loaded.idx.Count);
            }
            else
            {
                await _pageFetchGate.WaitAsync();
                try
                {
                    // 快拖滚动条早已滑过该页时直接跳过，避免数十个过时 SQLite 查询堆积拖慢线程池
                    if (seq != _loadSeq || pageIndex < _wantedStartPage - 1 || pageIndex > _wantedEndPage + 1)
                    {
                        return;
                    }
                    page = await Task.Run(() => _services.Repo.ListPhotos(folderId, pageIndex * PageSize, PageSize, opts));
                }
                finally
                {
                    _pageFetchGate.Release();
                }
            }
            if (seq != _loadSeq || page is null) return;

            if (page.Total >= 0) _totalCount = page.Total;
            if (replaceAll)
            {
                _photoPages.Clear();
                if (freshIndex is not null) _gridIndex = freshIndex;
                _photoPages[pageIndex] = page.Photos;
                PhotoGrid.SetTotalCount(_totalCount, resetScroll: true);
                UpdateEmptyState();
                UpdateHeaderText();

                // 后台预取第 1 页，消除首次下滑跨页停顿
                if (_totalCount > PageSize)
                {
                    _ = FetchGridPageAsync(folderId, 1, seq, BuildListOptions(skipCount: true), replaceAll: false);
                }
            }
            else
            {
                _photoPages[pageIndex] = page.Photos;
                PhotoGrid.NotifyPagesUpdated();
            }
        }
        finally
        {
            if (seq == _loadSeq) _inflightPages.Remove(pageIndex);
        }
    }

    private GridIndexItem? GetGridIndex(int index) =>
        index >= 0 && index < _gridIndex.Count ? _gridIndex[index] : null;

    private string? FormatScrollIndicatorLabel(int anchorIndex)
    {
        if (_gridIndex.Count == 0 || anchorIndex < 0 || anchorIndex >= _gridIndex.Count) return null;

        if (_sortBy == SortBy.Filename)
        {
            var initial = _gridIndex[anchorIndex].SortInitial;
            return initial == '\0' ? "#" : initial.ToString();
        }

        var ym = _gridIndex[anchorIndex].YearMonth;
        if (ym <= 0)
        {
            // 个别照片缺少时间戳时，就近扫描同行及相邻照片避免气泡闪烁
            for (var delta = 1; delta <= 16; delta++)
            {
                if (anchorIndex - delta >= 0 && _gridIndex[anchorIndex - delta].YearMonth > 0)
                {
                    ym = _gridIndex[anchorIndex - delta].YearMonth;
                    break;
                }
                if (anchorIndex + delta < _gridIndex.Count && _gridIndex[anchorIndex + delta].YearMonth > 0)
                {
                    ym = _gridIndex[anchorIndex + delta].YearMonth;
                    break;
                }
            }
        }
        return ym > 0 ? $"{ym / 100}年{ym % 100}月" : "未知日期";
    }

    private void UpdateScrollIndicator(double scrollTop, bool show)
    {
        if (_currentView != "grid" || !GridContainer.IsVisible || _gridIndex.Count == 0)
        {
            HideScrollIndicator(immediate: true);
            return;
        }

        var anchorIndex = PhotoGrid.GetAnchorIndexForScroll(scrollTop);
        var label = FormatScrollIndicatorLabel(anchorIndex);
        if (string.IsNullOrEmpty(label))
        {
            HideScrollIndicator(immediate: true);
            return;
        }

        if (!string.Equals(label, _lastScrollIndicatorLabel, StringComparison.Ordinal))
        {
            _lastScrollIndicatorLabel = label;
            ScrollIndicatorText.Text = label;
        }

        var badgeH = ScrollIndicatorBadge.Bounds.Height > 0 ? ScrollIndicatorBadge.Bounds.Height : 28.0;
        var containerH = GridContainer.Bounds.Height;
        var maxY = Math.Max(8.0, containerH - badgeH - 8.0);
        var y = Math.Clamp(GridScrollbar.ThumbCenterY - badgeH / 2.0, 8.0, maxY);
        _scrollIndicatorTransform.Y = y;

        if (show)
        {
            _scrollIndicatorHideTimer.Stop();
            if (ScrollIndicatorBadge.Opacity < 1) ScrollIndicatorBadge.Opacity = 1;
        }
    }

    private void HideScrollIndicator(bool immediate)
    {
        _scrollIndicatorHideTimer.Stop();
        if (immediate)
        {
            ScrollIndicatorBadge.Opacity = 0;
            return;
        }
        if (ScrollIndicatorBadge.Opacity > 0)
        {
            _scrollIndicatorHideTimer.Start();
        }
    }

    private PhotoItem? GetGridPhoto(int index)
    {
        if (index < 0) return null;
        if (_photoPages.TryGetValue(index / PageSize, out var list))
        {
            var local = index % PageSize;
            if (local < list.Count) return list[local];
        }
        return null;
    }

    private PhotoItem? GetGridPhotoOrFetch(int index)
    {
        var cached = GetGridPhoto(index);
        if (cached is not null) return cached;
        if (index >= 0 && index < _gridIndex.Count)
        {
            return _services.Repo.GetPhotoById(_gridIndex[index].Id);
        }
        return null;
    }

    private void EnsureGridRange(int startIndex, int endIndex)
    {
        if (_totalCount <= 0 || (_folders.Count == 0)) return;
        var s = Math.Clamp(startIndex, 0, _totalCount - 1);
        var e = Math.Clamp(endIndex, s + 1, _totalCount);
        var startPage = s / PageSize;
        var endPage = (e - 1) / PageSize;
        _wantedStartPage = startPage;
        _wantedEndPage = endPage;
        var seq = _loadSeq;
        var folderId = EffectiveFolderId;
        var opts = BuildListOptions(skipCount: true);

        for (var p = startPage; p <= endPage; p++)
        {
            if (!_photoPages.ContainsKey(p) && !_inflightPages.Contains(p))
            {
                _ = FetchGridPageAsync(folderId, p, seq, opts, replaceAll: false);
            }
        }
    }

    // ---------- 侧边栏与工具栏 UI ----------

    private void RebuildSidebarList()
    {
        FolderListPanel.Children.Clear();
        if (_folders.Count == 0)
        {
            FolderListPanel.Children.Add(new TextBlock
            {
                Text = "点击右上角 + 添加相册文件夹",
                FontSize = 12,
                Foreground = this.FindResource("Text3Brush") as IBrush,
                Margin = new Thickness(8, 24),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            });
            return;
        }

        var totalPhotos = _folders.Sum(f => f.PhotoCount);
        var overviewBtn = CreateFolderRow("▦", "全部照片", $"{totalPhotos} 张", isActive: _isOverview, scan: null, onClick: () =>
        {
            _isOverview = true;
            _activeFolderId = null;
            RebuildSidebarList();
            ReloadCurrentView(clearImmediately: true);
        }, onCancelScan: null, contextMenu: null);
        FolderListPanel.Children.Add(overviewBtn);

        FolderListPanel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(10, 4),
            Background = this.FindResource("BorderBrush") as IBrush
        });

        foreach (var folder in _folders)
        {
            _scanMap.TryGetValue(folder.Id, out var scan);
            var isScanning = scan is not null && (scan.Phase == "walking" || scan.Phase == "processing");
            var metaText = isScanning
                ? (scan!.Total > 0 ? $"{(int)Math.Round(scan.Done * 100.0 / scan.Total)}%" : "扫描中")
                : $"{folder.PhotoCount} 张";

            var cm = new ContextMenu();
            var openItem = new MenuItem { Header = "在资源管理器中打开" };
            openItem.Click += (_, _) => WinShellService.OpenPath(folder.Path);
            var rescanItem = new MenuItem { Header = "重新扫描此相册" };
            rescanItem.Click += (_, _) => _ = _services.Scanner.ScanFolderAsync(folder.Id, folder.Path);
            var removeItem = new MenuItem { Header = "移除相册" };
            removeItem.Click += async (_, _) => await RemoveFolderAsync(folder);
            cm.Items.Add(openItem);
            cm.Items.Add(rescanItem);
            cm.Items.Add(new Separator());
            cm.Items.Add(removeItem);

            var row = CreateFolderRow(
                "📁",
                folder.Name,
                metaText,
                isActive: !_isOverview && _activeFolderId == folder.Id,
                scan: isScanning ? scan : null,
                onClick: () =>
                {
                    _isOverview = false;
                    _activeFolderId = folder.Id;
                    RebuildSidebarList();
                    ReloadCurrentView(clearImmediately: true);
                },
                onCancelScan: isScanning ? () => _services.Scanner.CancelScan(folder.Id) : null,
                contextMenu: cm);
            FolderListPanel.Children.Add(row);
        }
    }

    private Button CreateFolderRow(
        string glyph,
        string name,
        string metaText,
        bool isActive,
        ScanProgress? scan,
        Action onClick,
        Action? onCancelScan,
        ContextMenu? contextMenu)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(new TextBlock
        {
            Text = glyph,
            FontSize = 13,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Foreground = this.FindResource(isActive ? "Text1Brush" : "Text3Brush") as IBrush
        });

        var midStack = new StackPanel { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        midStack.Children.Add(new TextBlock
        {
            Text = name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 13
        });

        if (scan is not null && scan.Total > 0)
        {
            var barBg = new Border
            {
                Height = 3,
                Margin = new Thickness(0, 5, 0, 0),
                CornerRadius = new CornerRadius(2),
                Background = this.FindResource("BgSurface2Brush") as IBrush,
                ClipToBounds = true
            };
            var pct = Math.Clamp((double)scan.Done / scan.Total, 0, 1);
            barBg.Child = new Border
            {
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Width = 100 * pct,
                Background = this.FindResource("AccentBrush") as IBrush
            };
            midStack.Children.Add(barBg);
        }
        Grid.SetColumn(midStack, 1);
        grid.Children.Add(midStack);

        var rightPanel = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        rightPanel.Children.Add(new TextBlock
        {
            Text = metaText,
            FontSize = 11.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Foreground = this.FindResource(isActive ? "Text2Brush" : "Text3Brush") as IBrush
        });
        if (onCancelScan is not null)
        {
            var cancelBtn = new Button
            {
                Content = "✕",
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                FontSize = 10,
                CornerRadius = new CornerRadius(9),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0)
            };
            ToolTip.SetTip(cancelBtn, "取消扫描");
            cancelBtn.Click += (s, e) =>
            {
                e.Handled = true;
                onCancelScan();
            };
            rightPanel.Children.Add(cancelBtn);
        }
        Grid.SetColumn(rightPanel, 2);
        grid.Children.Add(rightPanel);

        var btn = new Button
        {
            Content = grid,
            ContextMenu = contextMenu
        };
        btn.Classes.Add("folder-item");
        if (isActive) btn.Classes.Add("active");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static readonly Geometry RescanGlyphGeometry =
        Geometry.Parse("M11.17 8.69 A4.5 4.5 0 1 1 10.97 4.89 M11.2 2.3 L10.97 4.89 L8.3 4.95");

    private static readonly Geometry CancelScanGlyphGeometry =
        Geometry.Parse("M3.5 3.5 L10.5 10.5 M10.5 3.5 L3.5 10.5");

    private void UpdateHeaderText()
    {
        var activeFolder = _activeFolderId.HasValue ? _folders.FirstOrDefault(f => f.Id == _activeFolderId.Value) : null;
        ScopeTitleText.Text = _isOverview ? "全部照片" : (activeFolder?.Name ?? "照片");

        ScanProgress? activeScan = null;
        FolderItem? scanningFolder = null;
        if (_isOverview)
        {
            foreach (var f in _folders)
            {
                if (_scanMap.TryGetValue(f.Id, out var s) && (s.Phase == "walking" || s.Phase == "processing"))
                {
                    activeScan = s;
                    scanningFolder = f;
                    break;
                }
            }
        }
        else if (activeFolder is not null && _scanMap.TryGetValue(activeFolder.Id, out var s) && (s.Phase == "walking" || s.Phase == "processing"))
        {
            activeScan = s;
        }

        var isScanning = activeScan is not null;
        RescanBtn.IsVisible = _folders.Count > 0;
        RescanBtnGlyph.Data = isScanning ? CancelScanGlyphGeometry : RescanGlyphGeometry;
        ToolTip.SetTip(RescanBtn, isScanning ? "取消扫描" : (_isOverview ? "重新扫描全部相册" : "重新扫描"));

        if (isScanning && activeScan is not null)
        {
            ScopeSubText.Text = activeScan.Phase == "walking"
                ? (scanningFolder is not null ? $"正在扫描「{scanningFolder.Name}」…" : "正在扫描…")
                : (scanningFolder is not null ? $"扫描「{scanningFolder.Name}」 {activeScan.Done} / {activeScan.Total}" : $"扫描中 {activeScan.Done} / {activeScan.Total}");
        }
        else
        {
            ScopeSubText.Text = $"{(_currentView == "map" ? _gpsTotal : _totalCount)} 张";
        }
    }

    private void UpdateEmptyState()
    {
        var showEmpty = _currentView == "grid" && _totalCount == 0;
        EmptyStatePanel.IsVisible = showEmpty;
        GridContainer.IsVisible = _currentView == "grid" && !showEmpty;
        NativeMap.IsVisible = _currentView == "map";
    }

    private void OnSidebarSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingSidebarSplitter || _sidebarCollapsed) return;
        if (!e.GetCurrentPoint(MainSplitGrid).Properties.IsLeftButtonPressed)
        {
            _draggingSidebarSplitter = false;
            return;
        }

        if (e.GetPosition(MainSplitGrid).X <= SidebarCollapseDragThreshold)
        {
            _draggingSidebarSplitter = false;
            _expandedSidebarWidth = _sidebarWidthBeforeDrag;
            _sidebarCollapsed = true;
            e.Pointer.Capture(null);
            ApplySidebarState(preserveExpandedWidth: true);
        }
    }

    private void ApplySidebarState(bool preserveExpandedWidth = false)
    {
        _draggingSidebarSplitter = false;
        if (_sidebarCollapsed)
        {
            if (!preserveExpandedWidth && MainSplitGrid.ColumnDefinitions[0].Width.Value >= SidebarMinWidth)
            {
                _expandedSidebarWidth = Math.Clamp(
                    MainSplitGrid.ColumnDefinitions[0].Width.Value,
                    SidebarMinWidth,
                    SidebarMaxWidth);
            }
            SidebarExpanded.IsVisible = false;
            SidebarCollapsedRail.IsVisible = true;
            SidebarSplitter.IsVisible = false;
            MainSplitGrid.ColumnDefinitions[0].Width = new GridLength(SidebarCollapsedWidth);
            MainSplitGrid.ColumnDefinitions[0].MinWidth = SidebarCollapsedWidth;
            MainSplitGrid.ColumnDefinitions[0].MaxWidth = SidebarCollapsedWidth;
            MainSplitGrid.ColumnDefinitions[1].Width = new GridLength(1);
        }
        else
        {
            SidebarExpanded.IsVisible = true;
            SidebarCollapsedRail.IsVisible = false;
            SidebarSplitter.IsVisible = true;
            MainSplitGrid.ColumnDefinitions[0].MinWidth = SidebarMinWidth;
            MainSplitGrid.ColumnDefinitions[0].MaxWidth = SidebarMaxWidth;
            MainSplitGrid.ColumnDefinitions[0].Width = new GridLength(_expandedSidebarWidth);
            MainSplitGrid.ColumnDefinitions[1].Width = new GridLength(4);
        }
    }

    private static readonly Geometry StarGlyphGeometry =
        Geometry.Parse("M6 0.8 L7.55 4.05 L11.1 4.55 L8.5 7.05 L9.15 10.6 L6 8.9 L2.85 10.6 L3.5 7.05 L0.9 4.55 L4.45 4.05 Z");

    private void BuildStarFilterButtons()
    {
        StarButtonsPanel.Children.Clear();
        for (var n = 1; n <= 5; n++)
        {
            var starNum = n;
            var starPath = new Avalonia.Controls.Shapes.Path
            {
                Data = StarGlyphGeometry,
                Width = 11.5,
                Height = 11.5,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var btn = new Button
            {
                Content = starPath,
                Tag = starNum
            };
            starPath.Bind(Avalonia.Controls.Shapes.Shape.FillProperty,
                btn.GetObservable(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty));
            btn.Classes.Add("star-btn");
            ToolTip.SetTip(btn, $"只看 {starNum} 星照片（再点取消）");
            btn.Click += (_, _) =>
            {
                _exactRating = _exactRating == starNum ? 0 : starNum;
                _gtRating = null;
                SyncFilterButtons();
                ReloadCurrentView(clearImmediately: true);
            };
            StarButtonsPanel.Children.Add(btn);
        }
        SyncFilterButtons();
    }

    private void SyncFilterButtons()
    {
        var ratingActive = _exactRating > 0 || _gtRating.HasValue;
        SetClass(FilterAllBtn, "on", !_favoriteOnly && !ratingActive);
        SetClass(FilterFavBtn, "on", _favoriteOnly);
        StarFilterBox.Background = this.FindResource(ratingActive ? "BgActiveBrush" : "BgSurfaceBrush") as IBrush;

        foreach (var child in StarButtonsPanel.Children.OfType<Button>())
        {
            var n = (int)(child.Tag ?? 0);
            SetClass(child, "on", _exactRating > 0 && n <= _exactRating);
        }

        GtRatingGlyph.Fill = this.FindResource(_gtRating.HasValue ? "AccentBrush" : "Text3Brush") as IBrush;
        ToolTip.SetTip(GtRatingBtn, _gtRating.HasValue ? $"大于 {_gtRating.Value} 星" : "筛选星数大于 N 星的照片");
    }

    private static void SetClass(Control c, string cls, bool on)
    {
        if (on) { if (!c.Classes.Contains(cls)) c.Classes.Add(cls); }
        else c.Classes.Remove(cls);
    }

    private void ShowNotice(string text)
    {
        NoticeToastText.Text = text;
        NoticeToast.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ---------- 交互事件 ----------

    private void OnToggleSidebarClick(object? sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        ApplySidebarState();
    }

    private async void OnAddFolderClick(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择照片文件夹",
            AllowMultiple = false
        });
        if (picked.Count == 0) return;
        var dir = picked[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(dir)) return;

        var conflict = _services.Repo.FindNestedFolderConflict(dir);
        if (conflict is not null)
        {
            var msg = conflict.Value.Kind == "ancestor"
                ? $"所选文件夹已被相册「{conflict.Value.Folder.Name}」包含，请直接使用上级相册"
                : $"所选文件夹包含已添加的子相册「{conflict.Value.Folder.Name}」，请先移除子相册";
            ShowNotice(msg);
            return;
        }

        var folder = _services.Repo.AddFolder(dir, Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)));
        _folders = _services.Repo.ListFolders();
        _isOverview = false;
        _activeFolderId = folder.Id;
        RebuildSidebarList();
        ReloadCurrentView(clearImmediately: true);
        _ = _services.Scanner.ScanFolderAsync(folder.Id, folder.Path);
    }

    private async Task RemoveFolderAsync(FolderItem folder)
    {
        await _services.Scanner.CancelScanAndWaitAsync(folder.Id);
        var removedPaths = _services.Repo.RemoveFolder(folder.Id);
        if (removedPaths.Count > 0) _services.Thumbs.RemoveCacheFiles(removedPaths);
        ShowNotice($"已移除相册「{folder.Name}」");
        RefreshFoldersAndLoad();
    }

    private void OnRescanOrCancelClick(object? sender, RoutedEventArgs e)
    {
        var isScanning = _isOverview
            ? _folders.Any(f => _scanMap.TryGetValue(f.Id, out var s) && (s.Phase == "walking" || s.Phase == "processing"))
            : (_activeFolderId.HasValue && _scanMap.TryGetValue(_activeFolderId.Value, out var sc) && (sc.Phase == "walking" || sc.Phase == "processing"));

        if (isScanning)
        {
            if (_isOverview) _services.Scanner.CancelAllScans();
            else if (_activeFolderId.HasValue) _services.Scanner.CancelScan(_activeFolderId.Value);
        }
        else
        {
            if (_isOverview) _ = _services.Scanner.ScanFoldersSequentialAsync(_folders.Select(f => f.Id).ToArray());
            else if (_activeFolderId.HasValue)
            {
                var f = _folders.FirstOrDefault(x => x.Id == _activeFolderId.Value);
                if (f is not null) _ = _services.Scanner.ScanFolderAsync(f.Id, f.Path);
            }
        }
    }

    private void OnScanProgress(ScanProgress p)
    {
        _scanMap[p.FolderId] = p;
        Dispatcher.UIThread.Post(() =>
        {
            if (p.Phase == "done" || p.Phase == "error")
            {
                if (p.Phase == "error") ShowNotice(string.IsNullOrEmpty(p.Message) ? "扫描失败" : $"扫描失败：{p.Message}");
                else if (!string.IsNullOrEmpty(p.Message)) ShowNotice(p.Message);

                _folders = _services.Repo.ListFolders();
                if (_isOverview || _activeFolderId == p.FolderId)
                {
                    ReloadCurrentView(clearImmediately: false);
                }
                if (p.Phase == "done")
                {
                    _services.Thumbs.StartAtlasWarmupAndBuild(initialDelayMs: 600);
                }
            }
            RebuildSidebarList();
            UpdateHeaderText();
        });
    }

    private void OnViewGridClick(object? sender, RoutedEventArgs e)
    {
        _currentView = "grid";
        SetClass(ViewGridBtn, "on", true);
        SetClass(ViewMapBtn, "on", false);
        SortBtn.IsEnabled = true;
        UpdateEmptyState();
        ReloadCurrentView(clearImmediately: false);
    }

    private void OnViewMapClick(object? sender, RoutedEventArgs e)
    {
        HideScrollIndicator(immediate: true);
        _currentView = "map";
        SetClass(ViewGridBtn, "on", false);
        SetClass(ViewMapBtn, "on", true);
        SortBtn.IsEnabled = false;
        NativeMap.ResetNoteDismissed();
        UpdateEmptyState();
        LoadGpsAsync();
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnClearFiltersClick(object? sender, RoutedEventArgs e)
    {
        _favoriteOnly = false;
        _exactRating = 0;
        _gtRating = null;
        SyncFilterButtons();
        ReloadCurrentView(clearImmediately: true);
    }

    private void OnToggleFavoriteFilterClick(object? sender, RoutedEventArgs e)
    {
        _favoriteOnly = !_favoriteOnly;
        SyncFilterButtons();
        ReloadCurrentView(clearImmediately: true);
    }

    private void OnGtRatingButtonClick(object? sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var options = new (int? Val, string Label)[]
        {
            (null, "不限"),
            (0, "大于 0 星"),
            (1, "大于 1 星"),
            (2, "大于 2 星"),
            (3, "大于 3 星"),
            (4, "大于 4 星")
        };
        foreach (var (val, label) in options)
        {
            var mi = new MenuItem { Header = _gtRating == val ? $"✓ {label}" : label };
            mi.Click += (_, _) =>
            {
                _gtRating = val;
                _exactRating = 0;
                SyncFilterButtons();
                ReloadCurrentView(clearImmediately: true);
            };
            menu.Items.Add(mi);
        }
        menu.Open(GtRatingBtn);
    }

    private void OnSortButtonClick(object? sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var options = new (SortBy Val, string Label)[]
        {
            (SortBy.TakenDesc, "最新优先"),
            (SortBy.TakenAsc, "最旧优先"),
            (SortBy.Filename, "按文件名")
        };
        foreach (var (val, label) in options)
        {
            var mi = new MenuItem { Header = _sortBy == val ? $"✓ {label}" : label };
            mi.Click += (_, _) =>
            {
                _sortBy = val;
                SortLabelText.Text = label;
                ReloadCurrentView(clearImmediately: true);
            };
            menu.Items.Add(mi);
        }
        menu.Open(SortBtn);
    }

    // ---------- 地图与底图同步（地图页与大图迷你地图实时共用当前会话底图） ----------

    private string GetEffectiveBasemap()
    {
        var s = _services.Settings.Get();
        if (_sessionBasemapOverride is not null && _sessionBasemapDefaultBase == s.DefaultBasemap)
        {
            return _sessionBasemapOverride;
        }
        return s.DefaultBasemap == "remember" ? s.LastBasemap : s.DefaultBasemap;
    }

    private void LoadGpsAsync()
    {
        var seq = ++_gpsSeq;
        var folderId = EffectiveFolderId;
        var opts = BuildListOptions(skipCount: false);
        _ = Task.Run(() => _services.Repo.ListGpsPhotos(folderId, opts))
            .ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                var res = t.Result;
                Dispatcher.UIThread.Post(() =>
                {
                    if (seq != _gpsSeq) return;
                    _gpsPhotos = res.Photos.ToList();
                    _gpsTotal = res.Total;
                    UpdateHeaderText();
                    PushMapState();
                });
            });
    }

    private void PushMapState()
    {
        var s = _services.Settings.Get();
        NativeMap.UpdateState(
            _gpsPhotos,
            _gpsTotal,
            _isOverview,
            GetEffectiveBasemap(),
            ActualThemeVariant == ThemeVariant.Dark,
            s.OsmProxyMode,
            s.OsmProxyUrl);
    }

    private void OnMapBasemapChanged(string id)
    {
        var s = _services.Settings.Get();
        _sessionBasemapOverride = id;
        _sessionBasemapDefaultBase = s.DefaultBasemap;
        _services.Settings.Update(x => x.LastBasemap = id);
    }

    private void OnMapPhotoClicked(PhotoItem photo)
    {
        var idx = _gpsPhotos.FindIndex(p => p.Id == photo.Id);
        OpenLightbox("map", idx >= 0 ? idx : 0);
    }

    // ---------- 大图预览与元数据实时同步 ----------

    private void OnPhotoActivated(int index) => OpenLightbox("grid", index);

    private void OpenLightbox(string source, int index)
    {
        _lightboxSource = source;
        var total = source == "map" ? _gpsPhotos.Count : _totalCount;
        if (total <= 0) return;

        Func<int, PhotoItem?> getter = source == "map"
            ? i => i >= 0 && i < _gpsPhotos.Count ? _gpsPhotos[i] : null
            : GetGridPhotoOrFetch;
        Action<int>? ensure = source == "map"
            ? null
            : i => EnsureGridRange(Math.Max(0, i - 2), Math.Min(_totalCount, i + 3));

        Lightbox.IsVisible = true;
        Lightbox.Open(_services, getter, ensure, index, total, WindowState == WindowState.FullScreen);
    }

    private void OnLightboxClosed()
    {
        Lightbox.IsVisible = false;
        if (_mapFilterDirty && _currentView == "map")
        {
            _mapFilterDirty = false;
            ReloadCurrentView(clearImmediately: false);
        }
        else
        {
            _mapFilterDirty = false;
        }

        if (_currentView == "map") NativeMap.Focus();
        else PhotoGrid.Focus();
    }

    private void OnLightboxToggleFullscreen(bool enter)
    {
        if (enter)
        {
            if (WindowState != WindowState.FullScreen) _preFullscreenState = WindowState;
            WindowState = WindowState.FullScreen;
        }
        else
        {
            WindowState = _preFullscreenState == WindowState.FullScreen ? WindowState.Normal : _preFullscreenState;
        }
        Lightbox.SetFullscreenState(WindowState == WindowState.FullScreen);
    }

    private void OnLightboxPhotoChanged(PhotoItem? photo)
    {
        _currentLightboxPhoto = photo;
        PushMiniMapState(photo);
    }

    private void PushMiniMapState(PhotoItem? photo)
    {
        var s = _services.Settings.Get();
        _miniMap.Update(
            photo,
            GetEffectiveBasemap(),
            ActualThemeVariant == ThemeVariant.Dark,
            s.OsmProxyMode,
            s.OsmProxyUrl);
    }

    private void OnLightboxRatingChanged(PhotoItem photo, int rating)
    {
        _services.Repo.UpdateRating(photo.Id, rating);
        ApplyMetaPatch(photo.Id, p => p with { Rating = rating });
    }

    private void OnLightboxFavoriteChanged(PhotoItem photo, bool favorite)
    {
        _services.Repo.UpdateFavorite(photo.Id, favorite);
        ApplyMetaPatch(photo.Id, p => p with { Favorite = favorite ? 1 : 0 });
    }

    private void ApplyMetaPatch(long photoId, Func<PhotoItem, PhotoItem> patch)
    {
        foreach (var kv in _photoPages.ToArray())
        {
            var list = kv.Value;
            var changed = false;
            var next = new PhotoItem[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Id == photoId) { next[i] = patch(list[i]); changed = true; }
                else next[i] = list[i];
            }
            if (changed) _photoPages[kv.Key] = next;
        }
        for (var i = 0; i < _gridIndex.Count; i++)
        {
            if (_gridIndex[i].Id == photoId)
            {
                var cur = _gridIndex[i];
                var dummy = new PhotoItem(cur.Id, 0, "", "", null, null, null, null, null, cur.ThumbKey, null, null, null, null, null, null, null, null, null, null, null, cur.Rating, cur.IsFavorite ? 1 : 0);
                var updated = patch(dummy);
                _gridIndex[i] = cur with { Rating = (byte)updated.Rating, IsFavorite = updated.IsFavorite };
                break;
            }
        }
        for (var i = 0; i < _gpsPhotos.Count; i++)
        {
            if (_gpsPhotos[i].Id == photoId) _gpsPhotos[i] = patch(_gpsPhotos[i]);
        }
        PhotoGrid.NotifyPagesUpdated();
        if (Lightbox.IsVisible) Lightbox.RefreshCurrentPhoto();
        if (_favoriteOnly || _exactRating > 0 || _gtRating.HasValue)
        {
            if (_lightboxSource == "grid") ReloadCurrentView(clearImmediately: false);
            else _mapFilterDirty = true;
        }
    }

    private void OnSettingsUpdated(AppSettings s)
    {
        if (_sessionBasemapDefaultBase != s.DefaultBasemap)
        {
            _sessionBasemapOverride = null;
            _sessionBasemapDefaultBase = s.DefaultBasemap;
        }
        if (_currentView == "map") PushMapState();
        if (Lightbox.IsVisible && _currentLightboxPhoto is { HasGps: true }) PushMiniMapState(_currentLightboxPhoto);
    }

    private void OnPhotoContextMenuRequested(PhotoItem photo, Point _)
    {
        var menu = new ContextMenu();
        var reveal = new MenuItem { Header = "在资源管理器中打开" };
        reveal.Click += (_, _) => WinShellService.ShowInExplorer(photo.Path);

        var openSys = new MenuItem { Header = "用系统图片浏览器打开" };
        openSys.Click += (_, _) => WinShellService.OpenPath(photo.Path);

        var copyImg = new MenuItem { Header = "复制图片" };
        copyImg.Click += async (_, _) =>
        {
            var ok = await Task.Run(() =>
            {
                var decoded = _services.Decoder.Decode(photo.Path);
                if (decoded is null) return false;
                using (decoded.Bitmap) return WinShellService.CopyBitmap(decoded.Bitmap);
            });
            ShowNotice(ok ? "已复制图片到剪贴板" : "复制图片失败");
        };

        var copyPath = new MenuItem { Header = "复制文件路径" };
        copyPath.Click += (_, _) =>
        {
            WinShellService.CopyText(photo.Path);
            ShowNotice("已复制文件路径");
        };

        menu.Items.Add(reveal);
        menu.Items.Add(openSys);
        menu.Items.Add(new Separator());
        menu.Items.Add(copyImg);
        menu.Items.Add(copyPath);
        menu.Open(PhotoGrid);
    }

    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        SettingsModal.IsVisible = true;
        SettingsModal.Open(_services, this);
    }
}
