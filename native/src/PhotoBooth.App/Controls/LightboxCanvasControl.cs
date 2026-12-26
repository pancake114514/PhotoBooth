using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using SkiaSharp;

namespace PhotoBooth.App.Controls;

/// <summary>
/// 大图预览 Skia GPU 舞台控件：
/// - 直接在 GPU 画布绘制原图，无浏览器 GPU 分块黑线、无 VRAM 爆炸、高倍缩放锐利清晰；
/// - 切图时先瞬间展示已缓存缩略图，同时后台解码全分辨率原图（支持 WIC 硬件直解 HEIC）；
/// - 支持鼠标指针中心 1x-8x 无跳变缩放、1:1 原始像素模式、边界夹紧拖拽平移、双击与右键菜单。
/// </summary>
public sealed class LightboxCanvasControl : Control
{
    private const double MaxScale = 8.0;
    private const double ZoomStep = 1.1;

    private AppServices? _services;
    private readonly SkImageLruCache _fullResCache = new(180L * 1024 * 1024);
    private CancellationTokenSource _loadCts = new();

    private PhotoItem? _photo;
    private SharedSkImage? _activeImage;
    private bool _isFullRes;
    // 统一采用相对原图 1:1 像素尺寸的绝对缩放倍率（如 0.26 = 26%，1.0 = 100% 原始尺寸，8.0 = 800%）
    private double _scale = 1.0;
    private bool _isFitMode = true;
    private double _offsetX;
    private double _offsetY;
    private bool _dragging;
    private Point _dragStart;
    private double _dragOriginX;
    private double _dragOriginY;
    private bool _didDrag;
    private long _lastWheelNavTick;
    private readonly DispatcherTimer _backdropClickTimer;

    public bool IsFullscreen { get; set; }
    public string WheelMode { get; set; } = "zoom";
    public string DoubleClickMode { get; set; } = "fullscreen";

    /// <summary>(相对原图 1:1 缩放倍率, 是否处于适应窗口态, 是否处于 1:1 原始像素态)</summary>
    public event Action<double, bool, bool>? ViewStateChanged;
    public event Action<PhotoItem, int, int>? FullResDimensionsReady;
    public event Action? NavigatePrevRequested;
    public event Action? NavigateNextRequested;
    public event Action? CloseRequested;
    public event Action? ToggleFullscreenRequested;
    public event Action<string>? ToastRequested;
    public event Action<PhotoItem>? ContextMenuRequested;
    public event Action? StagePointerMoved;
    public event Action? StagePointerLeft;
    public event Action? DragStarted;

    public LightboxCanvasControl()
    {
        ClipToBounds = true;
        Focusable = true;
        _backdropClickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        _backdropClickTimer.Tick += (_, _) =>
        {
            _backdropClickTimer.Stop();
            if (!IsFullscreen) CloseRequested?.Invoke();
        };
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public void Attach(AppServices services)
    {
        _services = services;
    }

    public void Cleanup()
    {
        _backdropClickTimer.Stop();
        CancelLoads();
        _activeImage?.Release();
        _activeImage = null;
        _fullResCache.Clear();
    }

    public void SetPhoto(PhotoItem? photo, IReadOnlyList<PhotoItem?>? prefetchNeighbors = null)
    {
        _photo = photo;
        // 每次打开或左右切换图片均默认重置为适应屏幕比例
        _isFitMode = true;
        _scale = 1.0;
        _offsetX = 0;
        _offsetY = 0;
        _dragging = false;
        CancelLoads();

        _activeImage?.Release();
        _activeImage = null;
        _isFullRes = false;

        if (photo is null || _services is null)
        {
            NotifyViewState();
            InvalidateVisual();
            return;
        }

        // 1. 先查全分辨率原图 LRU 缓存（切回刚看过的图 0ms 瞬出）
        var cachedFull = _fullResCache.TryGet(photo.Path);
        if (cachedFull is not null && cachedFull.TryAcquire(out var ok) is not null && ok)
        {
            _activeImage = cachedFull;
            _isFullRes = true;
            if (_isFitMode) _scale = GetFitScale();
            ClampOffset();
            UpdateCursor();
            NotifyViewState();
            FullResDimensionsReady?.Invoke(photo, cachedFull.Width, cachedFull.Height);
            InvalidateVisual();
            PrefetchNeighbors(prefetchNeighbors);
            return;
        }

        // 2. 退回已有缩略图占位，切图零黑闪
        var thumbKey = photo.ThumbPath ?? ThumbPaths.ComputeThumbFileName(photo.Path);
        var (thumbImg, _) = _services.Thumbs.TryGetMemoryImage(thumbKey);
        if (thumbImg is not null && thumbImg.TryAcquire(out var tOk) is not null && tOk)
        {
            _activeImage = thumbImg;
        }

        if (_isFitMode) _scale = GetFitScale();
        ClampOffset();
        UpdateCursor();
        NotifyViewState();
        InvalidateVisual();

        // 3. 后台解码全分辨率原图（WIC 硬件直解 HEIC / SKCodec 解码 JPG）
        var ct = _loadCts.Token;
        var targetPath = photo.Path;
        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return;
            var decoded = _services.Decoder.Decode(targetPath, maxLongEdge: null);
            if (decoded is null) return;
            SharedSkImage shared;
            using (decoded.Bitmap)
            {
                shared = new SharedSkImage(decoded.Bitmap);
            }
            _fullResCache.Put(targetPath, shared);

            if (ct.IsCancellationRequested) return;
            if (shared.TryAcquire(out var acquired) is null || !acquired) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _photo?.Path != targetPath)
                {
                    shared.Release();
                    return;
                }
                _activeImage?.Release();
                _activeImage = shared;
                _isFullRes = true;
                if (_isFitMode) _scale = GetFitScale();
                ClampOffset();
                UpdateCursor();
                NotifyViewState();
                if (_photo is not null) FullResDimensionsReady?.Invoke(_photo, shared.Width, shared.Height);
                InvalidateVisual();
                PrefetchNeighbors(prefetchNeighbors);
            });
        }, ct);
    }

    private void PrefetchNeighbors(IReadOnlyList<PhotoItem?>? neighbors)
    {
        if (neighbors is null || _services is null) return;
        var ct = _loadCts.Token;
        foreach (var n in neighbors)
        {
            if (n is null || _fullResCache.TryGet(n.Path) is not null) continue;
            var path = n.Path;
            _ = Task.Run(() =>
            {
                if (ct.IsCancellationRequested) return;
                var decoded = _services.Decoder.Decode(path, maxLongEdge: null);
                if (decoded is null) return;
                using (decoded.Bitmap)
                {
                    _fullResCache.Put(path, new SharedSkImage(decoded.Bitmap));
                }
            }, ct);
        }
    }

    public void SetFitMode(bool actualSize, bool showToast = true)
    {
        if (actualSize)
        {
            _isFitMode = false;
            _scale = 1.0;
            _offsetX = 0;
            _offsetY = 0;
            ClampOffset();
        }
        else
        {
            _isFitMode = true;
            _scale = GetFitScale();
            _offsetX = 0;
            _offsetY = 0;
        }
        UpdateCursor();
        NotifyViewState();
        if (showToast) ToastRequested?.Invoke(actualSize ? "原始尺寸 100%" : "适应窗口");
        InvalidateVisual();
    }

    public void ToggleFitMode()
    {
        var isAtActual = !_isFitMode && Math.Abs(EffectiveScale - 1.0) < 0.01;
        SetFitMode(!isAtActual, showToast: true);
    }

    private void CancelLoads()
    {
        var old = Interlocked.Exchange(ref _loadCts, new CancellationTokenSource());
        try { old.Cancel(); } catch { }
        old.Dispose();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_isFitMode)
        {
            _scale = GetFitScale();
            _offsetX = 0;
            _offsetY = 0;
        }
        else
        {
            var minScale = Math.Min(GetFitScale(), 1.0);
            if (_scale < minScale)
            {
                _scale = minScale;
                if (Math.Abs(_scale - GetFitScale()) < 0.002) _isFitMode = true;
            }
            ClampOffset();
        }
        UpdateCursor();
        NotifyViewState();
        InvalidateVisual();
    }

    private (double NatW, double NatH) GetNaturalSize() =>
        _activeImage is null
            ? (0, 0)
            : ComputeNaturalSize(_activeImage.Width, _activeImage.Height, _isFullRes, _photo?.Width, _photo?.Height);

    /// <summary>
    /// 计算逻辑原始像素尺寸：
    /// 旧版数据库对带 EXIF 旋转的老照片（如 iPhone XR/12mini 竖拍 JPG）记录了未旋正的 4032×3024，
    /// 而已旋正的占位缩略图是 288×384。占位期必须严格保持 _activeImage 的真实纵横比，仅按原图长边等比估算，
    /// 彻底避免打开老照片时出现横向拉伸变宽。
    /// </summary>
    internal static (double NatW, double NatH) ComputeNaturalSize(
        int activeWidth,
        int activeHeight,
        bool isFullRes,
        int? dbWidth,
        int? dbHeight)
    {
        if (activeWidth <= 0 || activeHeight <= 0) return (0, 0);
        if (!isFullRes && dbWidth is > 0 && dbHeight is > 0)
        {
            var origLong = Math.Max(dbWidth.Value, dbHeight.Value);
            var activeLong = Math.Max(activeWidth, activeHeight);
            if (origLong > activeLong)
            {
                var factor = (double)origLong / activeLong;
                return (activeWidth * factor, activeHeight * factor);
            }
        }
        return (activeWidth, activeHeight);
    }

    private double GetFitScale()
    {
        var (natW, natH) = GetNaturalSize();
        if (natW <= 0 || natH <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return 1.0;
        return Math.Min(1.0, Math.Min(Bounds.Width / natW, Bounds.Height / natH));
    }

    private double EffectiveScale => _isFitMode ? GetFitScale() : _scale;

    private void NotifyViewState()
    {
        var (natW, natH) = GetNaturalSize();
        if (natW <= 0 || natH <= 0)
        {
            ViewStateChanged?.Invoke(0, _isFitMode, false);
            return;
        }
        var scale = EffectiveScale;
        var isActualOneToOne = Math.Abs(scale - 1.0) < 0.005;
        ViewStateChanged?.Invoke(scale, _isFitMode, isActualOneToOne);
    }

    private (double DispW, double DispH) ComputeDisplaySize(double targetScale)
    {
        var (natW, natH) = GetNaturalSize();
        if (natW <= 0 || natH <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0) return (0, 0);
        return (natW * targetScale, natH * targetScale);
    }

    private bool IsPannable()
    {
        var (w, h) = ComputeDisplaySize(EffectiveScale);
        return w > Bounds.Width + 0.5 || h > Bounds.Height + 0.5;
    }

    private void ClampOffset()
    {
        var (w, h) = ComputeDisplaySize(EffectiveScale);
        var sw = Bounds.Width;
        var sh = Bounds.Height;
        _offsetX = w <= sw ? 0 : Math.Clamp(_offsetX, sw / 2.0 - w / 2.0, w / 2.0 - sw / 2.0);
        _offsetY = h <= sh ? 0 : Math.Clamp(_offsetY, sh / 2.0 - h / 2.0, h / 2.0 - sh / 2.0);
    }

    private void UpdateCursor()
    {
        if (_dragging) Cursor = new Cursor(StandardCursorType.SizeAll);
        else if (IsPannable()) Cursor = new Cursor(StandardCursorType.Hand);
        else Cursor = Cursor.Default;
    }

    private Rect GetImageRect()
    {
        var (w, h) = ComputeDisplaySize(EffectiveScale);
        var left = (Bounds.Width - w) / 2.0 + _offsetX;
        var top = (Bounds.Height - h) / 2.0 + _offsetY;
        return new Rect(left, top, w, h);
    }

    // ---------- 交互 ----------

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Math.Abs(e.Delta.Y) < 0.0001) return;

        var shouldZoom = WheelMode == "zoom" || e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (shouldZoom)
        {
            var fitScale = GetFitScale();
            var minScale = Math.Min(fitScale, 1.0);
            var prevScale = EffectiveScale;
            var nextScale = Math.Clamp(
                e.Delta.Y > 0 ? prevScale * ZoomStep : prevScale / ZoomStep,
                minScale,
                MaxScale);

            if (Math.Abs(nextScale - prevScale) > 0.0001)
            {
                if (e.Delta.Y < 0 && nextScale <= fitScale * 1.005)
                {
                    // 缩小回适应窗口比例时自动对齐到适应态
                    _isFitMode = true;
                    _scale = fitScale;
                    _offsetX = 0;
                    _offsetY = 0;
                }
                else
                {
                    var pos = e.GetPosition(this);
                    var cx = pos.X - Bounds.Width / 2.0;
                    var cy = pos.Y - Bounds.Height / 2.0;
                    var ratio = nextScale / prevScale;
                    _isFitMode = false;
                    _scale = nextScale;
                    _offsetX = cx - (cx - _offsetX) * ratio;
                    _offsetY = cy - (cy - _offsetY) * ratio;
                    ClampOffset();
                }
                UpdateCursor();
                NotifyViewState();
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        // 翻页模式滚轮节流
        var now = Environment.TickCount64;
        if (now - _lastWheelNavTick < 320) { e.Handled = true; return; }
        _lastWheelNavTick = now;
        if (e.Delta.Y < 0) NavigateNextRequested?.Invoke();
        else NavigatePrevRequested?.Invoke();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var pos = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsRightButtonPressed && _photo is not null)
        {
            ContextMenuRequested?.Invoke(_photo);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed) return;

        if (e.ClickCount >= 2)
        {
            _backdropClickTimer.Stop();
            if (DoubleClickMode == "actual") ToggleFitMode();
            else ToggleFullscreenRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (IsPannable())
        {
            _dragging = true;
            _didDrag = false;
            _dragStart = pos;
            _dragOriginX = _offsetX;
            _dragOriginY = _offsetY;
            e.Pointer.Capture(this);
            UpdateCursor();
            e.Handled = true;
            return;
        }

        // 点击图片外纯黑背景（非全屏）：延迟 240ms 关闭大图，给双击全屏留出判定窗口
        var imgRect = GetImageRect();
        if (!imgRect.Contains(pos) && !IsFullscreen)
        {
            _backdropClickTimer.Stop();
            _backdropClickTimer.Start();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        if (_dragging)
        {
            var dx = pos.X - _dragStart.X;
            var dy = pos.Y - _dragStart.Y;
            if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3)
            {
                if (!_didDrag) DragStarted?.Invoke();
                _didDrag = true;
            }
            _offsetX = _dragOriginX + dx;
            _offsetY = _dragOriginY + dy;
            ClampOffset();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        StagePointerMoved?.Invoke();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        UpdateCursor();
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        StagePointerLeft?.Invoke();
    }

    // ---------- Skia GPU 直接绘制（零分块缝隙） ----------

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var rect = GetImageRect();
        var isDark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        context.Custom(new LightboxDrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            rect,
            _activeImage,
            isDark ? SKColors.Black : new SKColor(0x2C, 0x2C, 0x2E)));
    }

    private sealed class LightboxDrawOp : ICustomDrawOperation
    {
        private readonly Rect _imgRect;
        private readonly SharedSkImage? _image;
        private readonly SKColor _bgColor;

        public Rect Bounds { get; }

        public LightboxDrawOp(Rect bounds, Rect imgRect, SharedSkImage? image, SKColor bgColor)
        {
            Bounds = bounds;
            _imgRect = imgRect;
            _image = image;
            _bgColor = bgColor;
        }

        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => Bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height));
            canvas.Clear(_bgColor);

            if (_image is not null && _imgRect.Width > 0 && _imgRect.Height > 0)
            {
                var skImg = _image.TryAcquire(out var ok);
                if (ok && skImg is not null)
                {
                    try
                    {
                        var dst = new SKRect(
                            (float)Math.Round(_imgRect.X),
                            (float)Math.Round(_imgRect.Y),
                            (float)Math.Round(_imgRect.Right),
                            (float)Math.Round(_imgRect.Bottom));
                        using var paint = new SKPaint
                        {
                            IsAntialias = true,
                            FilterQuality = SKFilterQuality.High
                        };
                        canvas.DrawImage(skImg, dst, paint);
                    }
                    finally
                    {
                        _image.Release();
                    }
                }
            }

            canvas.Restore();
        }
    }
}
