using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Projections;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;

namespace PhotoBooth.App.Controls;

public sealed record PhotoCluster(
    PhotoItem CoverPhoto,
    int Count,
    double CenterX,
    double CenterY,
    MRect Bounds);

/// <summary>
/// 纯原生 Mapsui 地图视图：4 套底图切换、暗黑模式瓦片同步、网格空间聚合 + 44px 圆形缩略图标记、点击聚合放大 / 点击单图进大图。
/// </summary>
public sealed partial class NativeMapView : UserControl
{
    public const double DefaultClusterCellPx = 56.0;
    private const double FitMaxResolution = 4.78; // 对应 Leaflet zoom 15

    private AppServices? _services;
    private IReadOnlyList<PhotoItem> _photos = [];
    private HashSet<string> _visibleThumbKeys = new(StringComparer.Ordinal);
    private int _totalInScope;
    private bool _isOverview;
    private string _basemapId = "amap";
    private bool _isDark = true;
    private string _osmProxyMode = "system";
    private string _osmProxyUrl = "";
    private string? _fittedLayoutKey;
    private bool _pendingFit;
    private bool _clusterRefreshQueued;
    private bool _dirtyWhileHidden;
    private bool _hasState;
    private bool _noteDismissed;

    private MemoryLayer? _markerLayer;
    private double _lastClusterResolution = -1;
    private bool _refreshQueued;
    private bool _detached;

    public event Action<string>? BasemapChanged;
    public event Action<PhotoItem>? PhotoClicked;

    public NativeMapView()
    {
        InitializeComponent();
        BuildBasemapSwitch();
        MapCtrl.Info += OnMapInfo;
    }

    public void Initialize(AppServices services)
    {
        if (_services is not null) return;
        _services = services;
        _services.Thumbs.ThumbnailReady += OnThumbReady;

        MapCtrl.Renderer.StyleRenderers[typeof(PhotoMarkerStyle)] =
            new PhotoMarkerStyleRenderer(_services.Thumbs);

        var map = MapCtrl.Map;
        map.Widgets.Clear();
        map.Navigator.ViewportChanged += OnNavigatorViewportChanged;

        var center = SphericalMercator.FromLonLat(105.0, 32.0);
        map.Home = n => n.CenterOnAndZoomTo(new MPoint(center.x, center.y), 9000);
        RebuildLayers(fitToPhotos: false);
    }

    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        if (_services is not null)
        {
            _services.Thumbs.ThumbnailReady -= OnThumbReady;
        }
        MapCtrl.Map.Navigator.ViewportChanged -= OnNavigatorViewportChanged;
        MapCtrl.Info -= OnMapInfo;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible)
        {
            _noteDismissed = false;
            if (_hasState) UpdateNotePill();
            if (_dirtyWhileHidden)
            {
                _dirtyWhileHidden = false;
                MapCtrl.RefreshGraphics();
            }
        }
    }

    public void ResetNoteDismissed()
    {
        _noteDismissed = false;
        if (_hasState && IsVisible) UpdateNotePill();
    }

    public void UpdateState(
        IReadOnlyList<PhotoItem> gpsPhotos,
        int totalInScope,
        bool isOverview,
        string basemapId,
        bool isDark,
        string osmProxyMode,
        string osmProxyUrl)
    {
        var basemapDirty = _basemapId != basemapId || _isDark != isDark ||
                           _osmProxyMode != osmProxyMode || _osmProxyUrl != osmProxyUrl;
        _photos = gpsPhotos;
        _visibleThumbKeys = gpsPhotos
            .Select(p => p.ThumbPath ?? ThumbPaths.ComputeThumbFileName(p.Path))
            .ToHashSet(StringComparer.Ordinal);
        _totalInScope = totalInScope;
        _isOverview = isOverview;
        _basemapId = basemapId;
        _isDark = isDark;
        _osmProxyMode = osmProxyMode;
        _osmProxyUrl = osmProxyUrl;
        _hasState = true;

        SyncBasemapButtons();
        UpdateNotePill();

        var layoutKey = gpsPhotos.Count == 0 ? null : ComputeLayoutKey(gpsPhotos);
        var shouldFit = layoutKey is not null && _fittedLayoutKey != layoutKey;
        _fittedLayoutKey = layoutKey;

        if (basemapDirty || _markerLayer is null)
        {
            RebuildLayers(fitToPhotos: shouldFit);
        }
        else
        {
            if (shouldFit) FitToPhotos();
            RebuildClusters(force: true);
        }
    }

    private static string ComputeLayoutKey(IReadOnlyList<PhotoItem> photos)
    {
        // O(N) 64-bit FNV-1a 签名：区分照片集合、坐标与缩略图变化，避免 Count:first:last 碰撞
        unchecked
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            var hash = offset;
            void Mix(long v)
            {
                for (var i = 0; i < 8; i++)
                {
                    hash ^= (byte)((ulong)v >> (i * 8));
                    hash *= prime;
                }
            }
            void MixStr(string? s)
            {
                if (s is null) { Mix(0); return; }
                foreach (var ch in s)
                {
                    hash ^= ch;
                    hash *= prime;
                }
                Mix(s.Length);
            }

            Mix(photos.Count);
            foreach (var p in photos)
            {
                Mix(p.Id);
                Mix(p.GpsLat.HasValue ? BitConverter.DoubleToInt64Bits(p.GpsLat.Value) : -1);
                Mix(p.GpsLng.HasValue ? BitConverter.DoubleToInt64Bits(p.GpsLng.Value) : -1);
                MixStr(p.ThumbPath);
            }
            return $"{photos.Count}:{hash:X16}";
        }
    }

    private void RebuildLayers(bool fitToPhotos)
    {
        if (_services is null) return;
        var map = MapCtrl.Map;
        map.Layers.Clear();

        foreach (var tileLayer in NativeMapTileFactory.CreateBasemapLayers(_basemapId, _isDark, _osmProxyMode, _osmProxyUrl))
        {
            map.Layers.Add(tileLayer);
        }

        _markerLayer = new MemoryLayer
        {
            Name = "Photos",
            Style = null,
            IsMapInfoLayer = true
        };
        map.Layers.Add(_markerLayer);

        if (fitToPhotos) FitToPhotos();
        RebuildClusters(force: true);
        MapCtrl.Refresh();
    }

    private void FitToPhotos()
    {
        if (_photos.Count == 0)
        {
            _pendingFit = false;
            return;
        }

        var vp = MapCtrl.Map.Navigator.Viewport;
        if (!double.IsFinite(vp.Width) || !double.IsFinite(vp.Height) || vp.Width <= 1 || vp.Height <= 1)
        {
            // 控件尚未完成首次布局时延迟自适应视野，避免 ZoomToBox 失败后永久跳过
            _pendingFit = true;
            return;
        }

        _pendingFit = false;
        var info = NativeMapTileFactory.GetBasemapInfo(_basemapId);
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in _photos)
        {
            if (!NativeMapTileFactory.TryPhotoToMercator(p, info.Gcj02, out var x, out var y)) continue;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }
        if (minX > maxX) return;

        var minRes = Math.Max(FitMaxResolution, NativeMapTileFactory.GetMinResolution(_basemapId, _isDark));
        if (Math.Abs(maxX - minX) < 100 && Math.Abs(maxY - minY) < 100)
        {
            MapCtrl.Map.Navigator.CenterOnAndZoomTo(new MPoint((minX + maxX) / 2, (minY + maxY) / 2), minRes);
        }
        else
        {
            var padX = Math.Max(300, (maxX - minX) * 0.15);
            var padY = Math.Max(300, (maxY - minY) * 0.15);
            var box = new MRect(minX - padX, minY - padY, maxX + padX, maxY + padY);
            var targetRes = Math.Max(box.Width / vp.Width, box.Height / vp.Height);
            if (targetRes < minRes)
            {
                MapCtrl.Map.Navigator.CenterOnAndZoomTo(box.Centroid, minRes);
            }
            else
            {
                MapCtrl.Map.Navigator.ZoomToBox(box);
            }
        }
    }

    private void OnNavigatorViewportChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnViewportChanged();
    }

    private void OnViewportChanged()
    {
        if (_pendingFit)
        {
            var vp = MapCtrl.Map.Navigator.Viewport;
            if (double.IsFinite(vp.Width) && double.IsFinite(vp.Height) && vp.Width > 1 && vp.Height > 1)
            {
                if (_clusterRefreshQueued) return;
                _clusterRefreshQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _clusterRefreshQueued = false;
                    if (_pendingFit)
                    {
                        FitToPhotos();
                        RebuildClusters(force: true);
                    }
                }, DispatcherPriority.Background);
                return;
            }
        }

        var res = MapCtrl.Map.Navigator.Viewport.Resolution;
        if (!double.IsFinite(res) || res <= 0) return;
        if (_lastClusterResolution <= 0 || Math.Abs(res - _lastClusterResolution) / _lastClusterResolution > 0.22)
        {
            if (_clusterRefreshQueued) return;
            _clusterRefreshQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _clusterRefreshQueued = false;
                RebuildClusters(force: false);
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// O(N) 屏幕像素网格空间聚合（半径约 56px），万张带 GPS 照片也可在 2ms 内完成实时重聚
    /// </summary>
    public static List<PhotoCluster> BuildClusters(
        IReadOnlyList<PhotoItem> photos,
        bool gcj02,
        double resolution,
        double cellPx = DefaultClusterCellPx)
    {
        if (photos.Count == 0) return [];
        var safeRes = double.IsFinite(resolution) && resolution > 0 ? resolution : 1000.0;
        var safeCell = double.IsFinite(cellPx) && cellPx > 1 ? cellPx : DefaultClusterCellPx;
        var cellWorld = Math.Max(1.0, safeRes * safeCell);
        var buckets = new Dictionary<(long Cx, long Cy), List<(PhotoItem Photo, double X, double Y)>>();

        foreach (var p in photos)
        {
            if (!NativeMapTileFactory.TryPhotoToMercator(p, gcj02, out var x, out var y)) continue;
            var key = ((long)Math.Floor(x / cellWorld), (long)Math.Floor(y / cellWorld));
            if (!buckets.TryGetValue(key, out var list))
            {
                list = [];
                buckets[key] = list;
            }
            list.Add((p, x, y));
        }

        var clusters = new List<PhotoCluster>(buckets.Count);
        foreach (var bucket in buckets.Values)
        {
            double sx = 0, sy = 0;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var (_, x, y) in bucket)
            {
                sx += x;
                sy += y;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
            clusters.Add(new PhotoCluster(
                CoverPhoto: bucket[0].Photo,
                Count: bucket.Count,
                CenterX: sx / bucket.Count,
                CenterY: sy / bucket.Count,
                Bounds: new MRect(minX, minY, maxX, maxY)));
        }
        return clusters;
    }

    private void RebuildClusters(bool force)
    {
        if (_markerLayer is null) return;
        var res = MapCtrl.Map.Navigator.Viewport.Resolution;
        if (!double.IsFinite(res) || res <= 0) res = 1000;
        if (!force && _lastClusterResolution > 0 && Math.Abs(res - _lastClusterResolution) / _lastClusterResolution <= 0.22)
            return;

        _lastClusterResolution = res;
        var info = NativeMapTileFactory.GetBasemapInfo(_basemapId);
        var clusters = BuildClusters(_photos, info.Gcj02, res, DefaultClusterCellPx);

        var features = new List<IFeature>(clusters.Count);
        foreach (var cluster in clusters)
        {
            var pf = new PointFeature(new MPoint(cluster.CenterX, cluster.CenterY));
            pf["photo"] = cluster.CoverPhoto;
            pf["count"] = cluster.Count;
            pf["bounds"] = cluster.Bounds;
            pf.Styles.Add(new PhotoMarkerStyle
            {
                CoverPhoto = cluster.CoverPhoto,
                ClusterCount = cluster.Count
            });
            features.Add(pf);
        }

        _markerLayer.Features = features;
        _markerLayer.DataHasChanged();
        MapCtrl.Refresh();
    }

    private void OnMapInfo(object? sender, MapInfoEventArgs e)
    {
        var feature = e.MapInfo?.Feature;
        if (feature is null) return;
        var count = feature["count"] is int c ? c : 1;
        if (count > 1 && feature["bounds"] is MRect rect)
        {
            if (rect.Width < 20 && rect.Height < 20)
            {
                // 同地点多张照片：直接打开封面照片进大图
                if (feature["photo"] is PhotoItem p) PhotoClicked?.Invoke(p);
            }
            else
            {
                var padX = Math.Max(80, rect.Width * 0.25);
                var padY = Math.Max(80, rect.Height * 0.25);
                var box = new MRect(rect.MinX - padX, rect.MinY - padY, rect.MaxX + padX, rect.MaxY + padY);
                var vp = MapCtrl.Map.Navigator.Viewport;
                var minRes = NativeMapTileFactory.GetMinResolution(_basemapId, _isDark);
                if (vp.Width > 1 && vp.Height > 1)
                {
                    var targetRes = Math.Max(box.Width / vp.Width, box.Height / vp.Height);
                    if (targetRes < minRes)
                    {
                        MapCtrl.Map.Navigator.CenterOnAndZoomTo(box.Centroid, minRes, duration: 220);
                        return;
                    }
                }
                MapCtrl.Map.Navigator.ZoomToBox(box);
            }
            return;
        }

        if (feature["photo"] is PhotoItem single)
        {
            PhotoClicked?.Invoke(single);
        }
    }

    private void OnThumbReady(string thumbKey)
    {
        if (!_visibleThumbKeys.Contains(thumbKey)) return;
        if (!IsVisible)
        {
            _dirtyWhileHidden = true;
            return;
        }
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued || !IsVisible) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (IsVisible) MapCtrl.RefreshGraphics();
        }, DispatcherPriority.Background);
    }

    private void BuildBasemapSwitch()
    {
        BasemapSwitchPanel.Children.Clear();
        foreach (var bm in NativeMapTileFactory.Basemaps)
        {
            var id = bm.Id;
            var btn = new Button
            {
                Content = bm.Name,
                Tag = id
            };
            btn.Classes.Add("map-seg-btn");
            btn.Click += (_, _) =>
            {
                if (_basemapId == id) return;
                _basemapId = id;
                SyncBasemapButtons();
                RebuildLayers(fitToPhotos: false);
                BasemapChanged?.Invoke(id);
            };
            BasemapSwitchPanel.Children.Add(btn);
        }
        SyncBasemapButtons();
    }

    private void SyncBasemapButtons()
    {
        foreach (var btn in BasemapSwitchPanel.Children.OfType<Button>())
        {
            var on = (btn.Tag as string) == _basemapId;
            if (on) { if (!btn.Classes.Contains("on")) btn.Classes.Add("on"); }
            else btn.Classes.Remove("on");
        }
    }

    private void UpdateNotePill()
    {
        if (_noteDismissed)
        {
            NotePill.IsVisible = false;
            return;
        }

        if (_photos.Count == 0)
        {
            NoteText.Text = _isOverview ? "暂无带位置信息的照片" : "该文件夹暂无带位置信息的照片";
            NotePill.IsVisible = true;
        }
        else if (_totalInScope > _photos.Count)
        {
            NoteText.Text = $"{_totalInScope - _photos.Count} 张照片没有位置信息，未在地图上显示";
            NotePill.IsVisible = true;
        }
        else
        {
            NotePill.IsVisible = false;
        }
    }

    private void OnCloseNoteClick(object? sender, RoutedEventArgs e)
    {
        _noteDismissed = true;
        NotePill.IsVisible = false;
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => MapCtrl.Map.Navigator.ZoomIn(duration: 180);
    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => MapCtrl.Map.Navigator.ZoomOut(duration: 180);
}
