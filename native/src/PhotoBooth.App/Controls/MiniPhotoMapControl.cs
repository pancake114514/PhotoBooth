using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Mapsui;
using Mapsui.Layers;
using Mapsui.UI.Avalonia;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;

namespace PhotoBooth.App.Controls;

/// <summary>
/// 大图右侧信息栏迷你地图（纯原生 Mapsui，复用 44px 圆形照片标记、暗黑瓦片与当前底图设置）
/// </summary>
public sealed class MiniPhotoMapControl : UserControl
{
    private const double StreetResolution = 4.78; // 对应 Leaflet zoom 15

    private readonly MapControl _mapCtrl;
    private AppServices? _services;
    private MemoryLayer? _markerLayer;
    private PhotoItem? _photo;
    private string? _photoThumbKey;
    private MPoint? _currentPoint;
    private MPoint? _pendingCenter;
    private string _basemapId = "amap";
    private bool _isDark = true;
    private string _osmProxyMode = "system";
    private string _osmProxyUrl = "";
    private bool _refreshQueued;
    private bool _detached;

    public MiniPhotoMapControl()
    {
        _mapCtrl = new MapControl();
        _mapCtrl.Map.Widgets.Clear();
        // 覆写默认 Home（默认会缩放到全球范围）：首次布局触发 SetSize 时直接定焦到当前照片街道级别
        _mapCtrl.Map.Home = n =>
        {
            var pt = _pendingCenter ?? _currentPoint;
            if (pt is null) return;
            n.CenterOnAndZoomTo(pt, GetTargetResolution());
            _pendingCenter = null;
        };
        _mapCtrl.Map.Navigator.ViewportChanged += OnNavigatorViewportChanged;
        _mapCtrl.Info += OnMapInfo;
        DoubleTapped += OnControlDoubleTapped;
        Content = _mapCtrl;
    }

    public void Initialize(AppServices services)
    {
        if (_services is not null) return;
        _services = services;
        _services.Thumbs.ThumbnailReady += OnThumbReady;
        _mapCtrl.Renderer.StyleRenderers[typeof(PhotoMarkerStyle)] =
            new PhotoMarkerStyleRenderer(_services.Thumbs, QueueRefresh);
    }

    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        if (_services is not null)
        {
            _services.Thumbs.ThumbnailReady -= OnThumbReady;
        }
        _mapCtrl.Map.Navigator.ViewportChanged -= OnNavigatorViewportChanged;
        _mapCtrl.Info -= OnMapInfo;
        DoubleTapped -= OnControlDoubleTapped;
    }

    public void Update(PhotoItem? photo, string basemapId, bool isDark, string osmProxyMode, string osmProxyUrl)
    {
        var prevPhoto = _photo;
        var prevBasemap = _basemapId;
        var prevGcj02 = NativeMapTileFactory.GetBasemapInfo(prevBasemap).Gcj02;
        var tilesDirty = prevBasemap != basemapId || _isDark != isDark ||
                         _osmProxyMode != osmProxyMode || _osmProxyUrl != osmProxyUrl ||
                         _markerLayer is null;

        _basemapId = basemapId;
        _isDark = isDark;
        _osmProxyMode = osmProxyMode;
        _osmProxyUrl = osmProxyUrl;

        if (photo is null || !photo.HasGps || _services is null)
        {
            _photo = null;
            _photoThumbKey = null;
            _currentPoint = null;
            _pendingCenter = null;
            if (_markerLayer is not null)
            {
                _markerLayer.Features = [];
                _markerLayer.DataHasChanged();
            }
            return;
        }

        var info = NativeMapTileFactory.GetBasemapInfo(_basemapId);
        if (!NativeMapTileFactory.TryPhotoToMercator(photo, info.Gcj02, out var x, out var y))
        {
            _photo = null;
            _photoThumbKey = null;
            _currentPoint = null;
            _pendingCenter = null;
            if (_markerLayer is not null)
            {
                _markerLayer.Features = [];
                _markerLayer.DataHasChanged();
            }
            return;
        }

        var photoOrPosChanged = prevPhoto is null ||
                                prevPhoto.Id != photo.Id ||
                                prevPhoto.GpsLat != photo.GpsLat ||
                                prevPhoto.GpsLng != photo.GpsLng ||
                                prevGcj02 != info.Gcj02;

        _photo = photo;
        _photoThumbKey = photo.ThumbPath ?? ThumbPaths.ComputeThumbFileName(photo.Path);

        if (tilesDirty)
        {
            var map = _mapCtrl.Map;
            map.Layers.Clear();
            foreach (var layer in NativeMapTileFactory.CreateBasemapLayers(_basemapId, _isDark, _osmProxyMode, _osmProxyUrl))
            {
                map.Layers.Add(layer);
            }
            _markerLayer = new MemoryLayer
            {
                Name = "MiniMarker",
                Style = null,
                IsMapInfoLayer = true
            };
            map.Layers.Add(_markerLayer);
        }

        var pt = new MPoint(x, y);
        _currentPoint = pt;
        var pf = new PointFeature(pt);
        pf.Styles.Add(new PhotoMarkerStyle { CoverPhoto = photo, ClusterCount = 1 });

        _markerLayer!.Features = [pf];
        _markerLayer.DataHasChanged();
        // 仅在切图、坐标/坐标系变更或首次加载时重新居中缩放，避免点星标/收藏重置用户平移缩放
        if (tilesDirty || photoOrPosChanged)
        {
            _pendingCenter = pt;
            ApplyPendingCenterIfReady();
        }
        _mapCtrl.Refresh();
    }

    private double GetTargetResolution() =>
        Math.Max(StreetResolution, NativeMapTileFactory.GetMinResolution(_basemapId, _isDark));

    private bool HasValidViewport()
    {
        var vp = _mapCtrl.Map.Navigator.Viewport;
        return IsVisible && Bounds.Width > 1 && Bounds.Height > 1 && vp.Width > 1 && vp.Height > 1;
    }

    private void ApplyPendingCenterIfReady()
    {
        var pt = _pendingCenter;
        if (pt is null || !HasValidViewport()) return;
        _pendingCenter = null;
        _mapCtrl.Map.Navigator.CenterOnAndZoomTo(pt, GetTargetResolution());
        _mapCtrl.Refresh();
    }

    private void OnNavigatorViewportChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_pendingCenter is null) return;
        Dispatcher.UIThread.Post(ApplyPendingCenterIfReady, DispatcherPriority.Render);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_pendingCenter is not null && e.NewSize.Width > 1 && e.NewSize.Height > 1)
        {
            Dispatcher.UIThread.Post(ApplyPendingCenterIfReady, DispatcherPriority.Render);
        }
    }

    // 拦截冒泡到右侧 EXIF ScrollViewer 与 LightboxOverlay 的滚轮/点击/双击事件（不影响内部 MapControl 先行处理）
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        e.Handled = true;
    }

    private static void OnControlDoubleTapped(object? sender, TappedEventArgs e) => e.Handled = true;

    private void OnMapInfo(object? sender, MapInfoEventArgs e)
    {
        // 点击照片圆形标记时平滑复位回照片位置
        if (_photo is null || !_photo.HasGps || e.MapInfo?.Feature is null) return;
        var info = NativeMapTileFactory.GetBasemapInfo(_basemapId);
        if (!NativeMapTileFactory.TryPhotoToMercator(_photo, info.Gcj02, out var x, out var y)) return;
        _mapCtrl.Map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), GetTargetResolution(), duration: 220);
    }

    private void OnThumbReady(string thumbKey)
    {
        if (!IsVisible || _photo is null || thumbKey != _photoThumbKey) return;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued || !IsVisible) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (IsVisible) _mapCtrl.RefreshGraphics();
        }, DispatcherPriority.Background);
    }
}
