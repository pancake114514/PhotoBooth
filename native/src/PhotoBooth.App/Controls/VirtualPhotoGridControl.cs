using System.Diagnostics;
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
/// 单画布 Skia GPU 虚拟照片网格控件：
/// - 万张照片恒定 1 个 Avalonia 控件节点，零 XAML 视觉树回收卡顿；
/// - 两级渲染：先秒出 96px 单文件微缩略图，再无缝替换为 384px 高清缩略图；
/// - 窗口/侧边栏水平拖动冻结 200ms 后一次性锚定重排；
/// - Ctrl + 滚轮与宽度重排支持 280ms GPU FLIP 丝滑补间动画（连续缩放可打断无缝衔接）；
/// - 普通鼠标滚轮采用 VSync 帧率无关指数阻尼平滑滚动（60/120/144/240Hz 手感一致）。
/// </summary>
public sealed class VirtualPhotoGridControl : Control
{
    private const double ZoomRate = 0.0014;
    private const double BottomPadding = 44.0;
    private const double WheelScrollStep = 135.0;
    private const double TouchpadDeltaThreshold = 0.75;

    private TwoTierThumbManager? _thumbs;
    private Func<int, GridIndexItem?>? _getIndex;
    private Func<int, PhotoItem?>? _getPhoto;
    private Action<int, int>? _ensureRange;

    private int _totalCount;
    private int _cellSize = GridGeometry.CellDefault;
    private double _zoomFloat = GridGeometry.CellDefault;
    private double _layoutWidth;
    private double _latestWidth;
    private bool _widthInitialized;

    private double _scrollTop;
    private double _targetScrollTop;
    private int _hoverIndex = -1;
    private Point? _lastPointerPos;
    private int _lastStartIndex;
    private int _scrollDir = 1;
    private long _lastFastScrollTick;
    private long _lastScrollToTick;
    private long _lastThumbRedrawTick;
    private int _redrawQueued;
    private volatile bool _thumbnailReadyDuringAnim;
    private int _hdHealQueued;
    private bool _scrubFramePending;
    private readonly List<string> _scrubKeyBuffer = new(256);
    private CancellationTokenSource _viewportCts = new();

    private static readonly Dictionary<long, GridRect> EmptyFlipRects = [];
    // 复用 DirectWrite 系统字体句柄，绝对禁止在每帧 Render 中调用 SKTypeface.FromFamilyName（单次耗时 3-12ms 会直接掉帧）。
    // Skia 的 DrawText 不会像 Avalonia 文字控件那样自动回退字体，标题与"共 N 张"、中文文件名必须用带中文字形的字体。
    private static readonly SKTypeface CaptionTypeface = CreateCaptionTypeface(SKFontStyle.Normal);
    private static readonly SKTypeface BoldTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);

    private static SKTypeface CreateCaptionTypeface(SKFontStyle style)
    {
        foreach (var family in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimSun" })
        {
            var typeface = SKTypeface.FromFamilyName(family, style);
            if (typeface is not null && string.Equals(typeface.FamilyName, family, StringComparison.OrdinalIgnoreCase))
            {
                return typeface;
            }
        }
        return SKTypeface.FromFamilyName("Segoe UI", style);
    }

    // FLIP 重排动画状态（基于照片 Id，支持连滚打断无缝衔接；字典不可变替换以保证渲染线程安全）
    private bool _flipActive;
    private long _flipStartTicks;
    private double _flipScrollAtStart;
    private Dictionary<long, GridRect> _flipFromRects = EmptyFlipRects;

    // 统一 VSync 动画循环、宽度拖拽防抖与高清升级定时器
    private volatile bool _animLoopRunning;
    private long _lastAnimTicks;
    private (int Start, int End, int Count, int Cell) _lastPrefetchWindow = (-1, -1, -1, -1);
    private readonly DispatcherTimer _resizeSettleTimer;
    private readonly DispatcherTimer _scrubSettleTimer;
    private readonly DispatcherTimer _thumbRedrawTimer;

    public event Action<int>? PhotoActivated;
    public event Action<int>? CellSizeChanged;
    public event Action<double, double, double, bool>? ScrollMetricsChanged;
    public event Action<PhotoItem, Point>? PhotoContextMenuRequested;

    public double ScrollTop => _scrollTop;

    /// <summary>根据滚动位置 O(1) 反查当前对应的照片下标（按滚动比例线性覆盖首张到末张）</summary>
    public int GetAnchorIndexForScroll(double scrollTop)
    {
        if (_totalCount <= 0 || ActiveLayoutWidth <= 0) return -1;
        var m = GridGeometry.ComputeMetrics(ActiveLayoutWidth, _cellSize);
        if (m.Cols <= 0 || m.Stride <= 0) return -1;
        var totalRows = (int)Math.Ceiling((double)_totalCount / m.Cols);
        if (totalRows <= 0) return -1;

        var maxScroll = ComputeCurrentMaxScroll();
        var clamped = Math.Clamp(scrollTop, 0.0, maxScroll);
        var ratio = maxScroll > 1.0 ? clamped / maxScroll : 0.0;
        var sampleY = clamped + ratio * Math.Max(0.0, Bounds.Height - BottomPadding);
        var row = Math.Clamp((int)Math.Floor(sampleY / m.Stride), 0, totalRows - 1);
        var col = (row == totalRows - 1 && ratio > 0.995)
            ? (_totalCount - 1) % m.Cols
            : 0;
        return Math.Clamp(row * m.Cols + col, 0, _totalCount - 1);
    }

    public int CellSize
    {
        get => _cellSize;
        set
        {
            var clamped = GridGeometry.ClampCell(value);
            if (_cellSize == clamped) return;
            _cellSize = clamped;
            _zoomFloat = clamped;
            CancelFlip();
            ClampScroll(syncTarget: true);
            RequestViewportDataAndRedraw(revealScrollbar: false);
        }
    }

    private double ActiveLayoutWidth => _widthInitialized && _layoutWidth > 0 ? _layoutWidth : Bounds.Width;

    public VirtualPhotoGridControl()
    {
        ClipToBounds = true;
        Focusable = true;
        _resizeSettleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(GridMotion.ResizeSettleMilliseconds)
        };
        _resizeSettleTimer.Tick += (_, _) =>
        {
            _resizeSettleTimer.Stop();
            SettleLayoutWidth();
        };
        _scrubSettleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _scrubSettleTimer.Tick += (_, _) =>
        {
            _scrubSettleTimer.Stop();
            _thumbs?.SetScrubMode(false);
            _lastPrefetchWindow = (-1, -1, -1, -1);
            RequestViewportDataAndRedraw(revealScrollbar: false);
        };
        _thumbRedrawTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _thumbRedrawTimer.Tick += (_, _) =>
        {
            _thumbRedrawTimer.Stop();
            _lastThumbRedrawTick = Environment.TickCount64;
            InvalidateVisual();
        };
    }

    public void Bind(
        TwoTierThumbManager thumbs,
        Func<int, GridIndexItem?> getIndex,
        Func<int, PhotoItem?> getPhoto,
        Action<int, int> ensureRange)
    {
        if (_thumbs is not null) _thumbs.ThumbnailReady -= OnThumbnailReady;
        _thumbs = thumbs;
        _getIndex = getIndex;
        _getPhoto = getPhoto;
        _ensureRange = ensureRange;
        _thumbs.ThumbnailReady += OnThumbnailReady;
    }

    public void Detach()
    {
        _resizeSettleTimer.Stop();
        _scrubSettleTimer.Stop();
        _thumbRedrawTimer.Stop();
        _scrubFramePending = false;
        CancelFlip();
        _animLoopRunning = false;
        _thumbnailReadyDuringAnim = false;
        _lastAnimTicks = 0;
        if (_thumbs is not null)
        {
            _thumbs.SetScrubMode(false);
            _thumbs.ThumbnailReady -= OnThumbnailReady;
            _thumbs = null;
        }
        ResetViewportCts();
    }

    public void SetTotalCount(int total, bool resetScroll)
    {
        _totalCount = Math.Max(0, total);
        _lastPrefetchWindow = (-1, -1, -1, -1);
        if (resetScroll)
        {
            CancelFlip();
            _scrollTop = 0;
            _targetScrollTop = 0;
            _hoverIndex = -1;
            _lastStartIndex = 0;
            _scrollDir = 1;
            ResetViewportCts();
        }
        else
        {
            ClampScroll(syncTarget: false);
        }
        RequestViewportDataAndRedraw(revealScrollbar: false);
    }

    public void NotifyPagesUpdated()
    {
        _lastPrefetchWindow = (-1, -1, -1, -1);
        RequestViewportDataAndRedraw(revealScrollbar: false);
    }

    /// <summary>直接定位滚动（供拖动悬浮滚动条 / 精密触控板使用，1:1 零延迟跟手；高回报率拖动按 VSync 合批避免 CPU 风暴）</summary>
    public void ScrollTo(double top, bool revealScrollbar = true, bool fromScrollbarDrag = false)
    {
        var maxScroll = ComputeCurrentMaxScroll();
        var next = Math.Clamp(top, 0.0, maxScroll);
        var delta = Math.Abs(next - _scrollTop);
        _targetScrollTop = next;
        if (delta < 0.5) return;

        var now = Environment.TickCount64;
        var dtMs = Math.Max(1L, now - _lastScrollToTick);
        _lastScrollToTick = now;
        var velocityPxPerSec = delta * 1000.0 / dtMs;

        // 拖动滚动条或高速掠过时进入 2 核低开销 scrub 模式：边拖边批量出 96px 微缩略图，避免高回报率鼠标引发多核满载
        var fastMove = fromScrollbarDrag || delta > Bounds.Height * 0.6 || velocityPxPerSec > 3200.0;
        if (fastMove)
        {
            _lastFastScrollTick = now;
            _thumbs?.SetScrubMode(true);
        }

        _scrollTop = next;
        if (_lastPointerPos.HasValue) UpdateHover(_lastPointerPos.Value, redraw: false);

        if (fastMove)
        {
            // 先即时同步滚动条滑块位置（1:1 跟手），再把整屏布局计算与缩略图调度合批到下一帧 VSync（500-1000Hz -> 屏幕刷新率）
            if (ActiveLayoutWidth > 0 && Bounds.Height > 0)
            {
                var metrics = GridGeometry.ComputeMetrics(ActiveLayoutWidth, _cellSize);
                var range = GridGeometry.ComputeVirtualRange(_totalCount, metrics, _scrollTop, Bounds.Height, overscanRows: 0);
                var totalHeight = range.ContentHeight + (_totalCount > 0 ? BottomPadding : 0.0);
                ScrollMetricsChanged?.Invoke(_scrollTop, Bounds.Height, totalHeight, revealScrollbar);
            }

            if (!_scrubFramePending)
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel is not null)
                {
                    _scrubFramePending = true;
                    topLevel.RequestAnimationFrame(_ =>
                    {
                        _scrubFramePending = false;
                        RequestViewportDataAndRedraw(revealScrollbar: true);
                    });
                    return;
                }
            }
            else
            {
                return;
            }
        }

        RequestViewportDataAndRedraw(revealScrollbar);
    }

    /// <summary>拖动滚动条松手后立即退出 2 核快拖模式并补齐整屏 384px 高清图</summary>
    public void NotifyScrollbarDragEnded()
    {
        _scrubSettleTimer.Stop();
        _lastFastScrollTick = 0;
        _thumbs?.SetScrubMode(false);
        _thumbs?.AdvanceViewportGeneration();
        _lastPrefetchWindow = (-1, -1, -1, -1);
        RequestViewportDataAndRedraw(revealScrollbar: true);
    }

    // ---------- 尺寸变化：高度即时响应，宽度拖动期冻结 200ms 后锚定 + FLIP 重排 ----------

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var width = Bounds.Width;
        if (width <= 0) return;

        if (!_widthInitialized)
        {
            _widthInitialized = true;
            _layoutWidth = width;
            _latestWidth = width;
            ClampScroll(syncTarget: true);
            RequestViewportDataAndRedraw(revealScrollbar: false);
            return;
        }

        var widthChanged = Math.Abs(width - _latestWidth) >= 0.5;
        _latestWidth = width;

        if (widthChanged && Math.Abs(width - _layoutWidth) >= 0.5)
        {
            // 拖动窗口或侧边栏期间冻结 _layoutWidth，避免每像素抖动重排；停手 200ms 后一次性丝滑重排
            _resizeSettleTimer.Stop();
            _resizeSettleTimer.Start();
            // 高度可能同步在变，仅按冻结宽度更新视口高度与滚动条
            ClampScroll(syncTarget: false);
            RequestViewportDataAndRedraw(revealScrollbar: false);
            return;
        }

        ClampScroll(syncTarget: false);
        RequestViewportDataAndRedraw(revealScrollbar: false);
    }

    private void SettleLayoutWidth()
    {
        var nextWidth = _latestWidth;
        if (nextWidth <= 0 || Math.Abs(nextWidth - _layoutWidth) < 0.5) return;

        var curM = GridGeometry.ComputeMetrics(ActiveLayoutWidth, _cellSize);
        var topRow = Math.Max(0, (int)Math.Floor(_scrollTop / curM.Stride));
        var topIdx = _totalCount > 0 ? Math.Min(_totalCount - 1, topRow * curM.Cols) : -1;
        GridAnchor? anchor = topIdx >= 0
            ? new GridAnchor(topIdx, 0.0, topRow * curM.Stride - _scrollTop)
            : null;

        var snapshot = CaptureCurrentVisualRects();
        var nextM = GridGeometry.ComputeMetrics(nextWidth, _cellSize);
        var nextScroll = GridGeometry.ComputeAnchoredScrollTop(anchor, _totalCount, nextM, _scrollTop, Bounds.Height);

        _layoutWidth = nextWidth;
        _scrollTop = nextScroll;
        _targetScrollTop = nextScroll;

        StartFlip(snapshot);
        if (_lastPointerPos.HasValue) UpdateHover(_lastPointerPos.Value, redraw: false);
        RequestViewportDataAndRedraw(revealScrollbar: false);
        EnsureAnimationLoop();
    }

    // ---------- FLIP 动画与统一 VSync 帧循环 ----------

    private double GetFlipEasedProgress()
    {
        if (!_flipActive) return 1.0;
        var elapsedSec = (Stopwatch.GetTimestamp() - _flipStartTicks) / (double)Stopwatch.Frequency;
        if (elapsedSec >= GridMotion.FlipDurationSeconds)
        {
            CancelFlip();
            return 1.0;
        }
        return GridMotion.EvaluateFlipEasing(elapsedSec / GridMotion.FlipDurationSeconds);
    }

    private void CancelFlip()
    {
        _flipActive = false;
        _flipFromRects = EmptyFlipRects;
    }

    private void StartFlip(Dictionary<long, GridRect> snapshot)
    {
        if (snapshot.Count == 0)
        {
            CancelFlip();
            return;
        }
        _flipFromRects = snapshot;
        _flipScrollAtStart = _scrollTop;
        _flipStartTicks = Stopwatch.GetTimestamp();
        _flipActive = true;
    }

    /// <summary>
    /// 捕获当前视口及缓冲行内每张卡片的实时屏幕视觉矩形：
    /// 若上一轮 FLIP 动画尚未结束，直接取当前插值位置作为新起点，实现连续缩放无缝衔接。
    /// </summary>
    private Dictionary<long, GridRect> CaptureCurrentVisualRects()
    {
        var map = new Dictionary<long, GridRect>();
        if (_totalCount <= 0 || (_getIndex is null && _getPhoto is null) || ActiveLayoutWidth <= 0 || Bounds.Height <= 0) return map;

        var curM = GridGeometry.ComputeMetrics(ActiveLayoutWidth, _cellSize);
        var curRange = GridGeometry.ComputeVirtualRange(_totalCount, curM, _scrollTop, Bounds.Height, overscanRows: GridGeometry.OverscanRows + 2);
        var prevFlipActive = _flipActive;
        var prevEased = prevFlipActive ? GetFlipEasedProgress() : 1.0;
        var prevScrollDelta = _flipScrollAtStart - _scrollTop;

        for (var i = curRange.StartIndex; i < curRange.EndIndex; i++)
        {
            long photoId;
            if (_getIndex?.Invoke(i) is { } idxItem) photoId = idxItem.Id;
            else if (_getPhoto?.Invoke(i) is { } photo) photoId = photo.Id;
            else continue;

            var row = i / curM.Cols;
            var col = i % curM.Cols;
            var target = new GridRect(
                GridGeometry.GridGap + col * curM.Stride,
                row * curM.Stride - _scrollTop,
                curM.TileSize);

            if (prevFlipActive && _flipActive && _flipFromRects.TryGetValue(photoId, out var oldFrom))
            {
                var adjusted = oldFrom with { Y = oldFrom.Y + prevScrollDelta };
                map[photoId] = GridRect.Lerp(adjusted, target, prevEased);
            }
            else
            {
                map[photoId] = target;
            }
        }
        return map;
    }

    private void EnsureAnimationLoop()
    {
        if (_animLoopRunning) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            // 未挂入视觉树时直接吸附，避免状态悬挂
            _scrollTop = _targetScrollTop;
            CancelFlip();
            InvalidateVisual();
            return;
        }

        _animLoopRunning = true;
        _lastAnimTicks = Stopwatch.GetTimestamp();
        topLevel.RequestAnimationFrame(OnAnimationFrame);
    }

    private void OnAnimationFrame(TimeSpan _)
    {
        if (!_animLoopRunning) return;

        var nowTicks = Stopwatch.GetTimestamp();
        var dt = _lastAnimTicks > 0
            ? (nowTicks - _lastAnimTicks) / (double)Stopwatch.Frequency
            : 1.0 / 60.0;
        _lastAnimTicks = nowTicks;

        // 1. 步进平滑滚动
        var (nextScroll, scrollActive) = GridMotion.StepSmoothScroll(_scrollTop, _targetScrollTop, dt);
        var scrollMoved = Math.Abs(nextScroll - _scrollTop) > 0.01;
        _scrollTop = nextScroll;

        // 2. 检查 FLIP 动画是否仍在进行
        var flipEased = GetFlipEasedProgress();
        var flipActive = _flipActive && flipEased < 1.0;

        if (scrollMoved)
        {
            if (_lastPointerPos.HasValue) UpdateHover(_lastPointerPos.Value, redraw: false);
            RequestViewportDataAndRedraw(revealScrollbar: true);
        }
        else
        {
            InvalidateVisual();
        }

        if (scrollActive || flipActive)
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is not null)
            {
                topLevel.RequestAnimationFrame(OnAnimationFrame);
                return;
            }
        }

        _animLoopRunning = false;
        _lastAnimTicks = 0;
        if (_thumbnailReadyDuringAnim)
        {
            _thumbnailReadyDuringAnim = false;
            InvalidateVisual();
        }
    }

    // ---------- 视口切片、数据预取与滚动边界 ----------

    private double ComputeCurrentMaxScroll()
    {
        if (ActiveLayoutWidth <= 0 || Bounds.Height <= 0) return 0.0;
        var metrics = GridGeometry.ComputeMetrics(ActiveLayoutWidth, _cellSize);
        return Math.Max(0.0, GridGeometry.ComputeMaxScroll(_totalCount, metrics, Bounds.Height) + (_totalCount > 0 ? BottomPadding : 0.0));
    }

    private void ClampScroll(bool syncTarget)
    {
        if (ActiveLayoutWidth <= 0 || Bounds.Height <= 0) return;
        var maxScroll = ComputeCurrentMaxScroll();
        _scrollTop = Math.Clamp(_scrollTop, 0.0, maxScroll);
        _targetScrollTop = syncTarget ? _scrollTop : Math.Clamp(_targetScrollTop, 0.0, maxScroll);
    }

    private void ResetViewportCts()
    {
        _thumbs?.AdvanceViewportGeneration();
        var old = Interlocked.Exchange(ref _viewportCts, new CancellationTokenSource());
        // 异步取消旧视口任务，绝不在 UI 线程上同步执行数百个 CancellationToken 回调导致掉帧或卡顿
        _ = Task.Run(() =>
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        });
    }

    private void OnThumbnailReady(string _)
    {
        // VSync 动画循环运行期间每帧都在重绘，仅记录脏标记待动画收尾补绘，绝不漏掉最后一张 HD 升级
        if (_animLoopRunning)
        {
            _thumbnailReadyDuringAnim = true;
            return;
        }
        if (Interlocked.Exchange(ref _redrawQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _redrawQueued, 0);
            var now = Environment.TickCount64;
            if (now - _lastThumbRedrawTick >= 16)
            {
                _thumbRedrawTimer.Stop();
                _lastThumbRedrawTick = now;
                InvalidateVisual();
            }
            else if (!_thumbRedrawTimer.IsEnabled)
            {
                _thumbRedrawTimer.Start();
            }
        }, DispatcherPriority.Render);
    }

    private void ScheduleVisibleHdHeal(List<(string Key, string? Path)> missingHdVisible)
    {
        if (missingHdVisible.Count == 0 || _thumbs is null) return;
        if (Interlocked.Exchange(ref _hdHealQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _hdHealQueued, 0);
            if (_thumbs is null) return;
            if (Environment.TickCount64 - _lastFastScrollTick < 120) return;
            var ct = _viewportCts.Token;
            var gen = _thumbs.CurrentViewportGeneration;
            foreach (var (key, path) in missingHdVisible)
            {
                if (!_thumbs.IsHdUnavailable(key))
                {
                    _thumbs.RequestLoad(key, path, loadHd: true, ct, highPriority: true, generation: gen);
                }
            }
        }, DispatcherPriority.Background);
    }

    private string? TryResolveThumbKey(int index, out string? originalPath)
    {
        var p = _getPhoto?.Invoke(index);
        if (p is not null)
        {
            originalPath = p.Path;
            return p.ThumbPath ?? ThumbPaths.ComputeThumbFileName(p.Path);
        }
        originalPath = null;
        return _getIndex?.Invoke(index)?.ThumbKey;
    }

    private void RequestViewportDataAndRedraw(bool revealScrollbar)
    {
        var w = ActiveLayoutWidth;
        var h = Bounds.Height;
        if (w <= 0 || h <= 0)
        {
            InvalidateVisual();
            return;
        }

        var metrics = GridGeometry.ComputeMetrics(w, _cellSize);
        var visRange = GridGeometry.ComputeVirtualRange(_totalCount, metrics, _scrollTop, h, overscanRows: 0);
        // 缩略图 HD 解码缓冲控制在上下各 2 行（足够丝滑滚动，不浪费显存与 LRU）；SQLite 分页数据仍提前 120 条预取
        var range = GridGeometry.ComputeVirtualRange(_totalCount, metrics, _scrollTop, h, overscanRows: 2);
        var totalHeight = range.ContentHeight + (_totalCount > 0 ? BottomPadding : 0.0);
        ScrollMetricsChanged?.Invoke(_scrollTop, h, totalHeight, revealScrollbar);

        if (_totalCount > 0 && range.EndIndex > range.StartIndex)
        {
            // 若平滑滚动正在滑向 _targetScrollTop，一并覆盖目标视口提前预取分页与缩略图
            var reqRange = range;
            var reqVisRange = visRange;
            if (Math.Abs(_targetScrollTop - _scrollTop) > 1.0)
            {
                var targetRange = GridGeometry.ComputeVirtualRange(_totalCount, metrics, _targetScrollTop, h, overscanRows: 2);
                reqRange = range with
                {
                    StartIndex = Math.Min(range.StartIndex, targetRange.StartIndex),
                    EndIndex = Math.Max(range.EndIndex, targetRange.EndIndex)
                };
                var targetVis = GridGeometry.ComputeVirtualRange(_totalCount, metrics, _targetScrollTop, h, overscanRows: 0);
                reqVisRange = visRange with
                {
                    StartIndex = Math.Min(visRange.StartIndex, targetVis.StartIndex),
                    EndIndex = Math.Max(visRange.EndIndex, targetVis.EndIndex)
                };
            }

            // 行内平滑滑行时窗口起止索引不变，直接跳过全部锁竞争与预取遍历（0 UI 线程开销）
            var windowKey = (reqRange.StartIndex, reqRange.EndIndex, _totalCount, _cellSize);
            if (windowKey != _lastPrefetchWindow)
            {
                _lastPrefetchWindow = windowKey;

                var deltaIdx = reqRange.StartIndex - _lastStartIndex;
                if (deltaIdx != 0) _scrollDir = deltaIdx > 0 ? 1 : -1;
                _lastStartIndex = reqRange.StartIndex;

                var isScrubbing = Environment.TickCount64 - _lastFastScrollTick < 120;
                // 有轻量常驻索引时，快拖期间完全不需要触发 SQLite OFFSET 分页查询（悬停或松手后才拉取完整元数据页）
                if (!isScrubbing)
                {
                    const int lookahead = 120;
                    const int lookbehind = 48;
                    var reqStart = Math.Max(0, reqRange.StartIndex - (_scrollDir < 0 ? lookahead : lookbehind));
                    var reqEnd = Math.Min(_totalCount, reqRange.EndIndex + (_scrollDir > 0 ? lookahead : lookbehind));
                    _ensureRange?.Invoke(reqStart, reqEnd);
                }

                if (_thumbs is not null && (_getIndex is not null || _getPhoto is not null))
                {
                    if (isScrubbing)
                    {
                        _scrubSettleTimer.Stop();
                        _scrubSettleTimer.Start();
                        _thumbs.SetScrubMode(true);
                        // O(1) 换代；已常驻内存的 64px RGB565 图集直接 0 开销命中，未入图集的新图才走 2 核批量微缩略图
                        var scrubGen = _thumbs.AdvanceViewportGeneration();
                        _scrubKeyBuffer.Clear();
                        for (var i = reqVisRange.StartIndex; i < reqVisRange.EndIndex; i++)
                        {
                            var key = TryResolveThumbKey(i, out _);
                            if (!string.IsNullOrEmpty(key)) _scrubKeyBuffer.Add(key);
                        }
                        if (_scrubKeyBuffer.Count > 0)
                        {
                            _thumbs.RequestMicroBatch(_scrubKeyBuffer, scrubGen);
                        }
                    }
                    else
                    {
                        _thumbs.SetScrubMode(false);
                        var ct = _viewportCts.Token;
                        var gen = _thumbs.CurrentViewportGeneration;
                        var preCount = Math.Min(32, Math.Max(metrics.Cols * 2, 16));
                        // 动态保证 HD LRU 足以容纳整个可见视口 + 上下缓冲 + 预取，绝不发生预取反噬淘汰可见卡片
                        _thumbs.EnsureHdCacheForTiles((reqRange.EndIndex - reqRange.StartIndex) + preCount + metrics.Cols * 4);

                        // 1. 屏幕内严格可见卡片：最高优先级立即加载并升级 384px 高清（直接用轻索引 ThumbKey，0ms 等 SQLite！）
                        for (var i = reqVisRange.StartIndex; i < reqVisRange.EndIndex; i++)
                        {
                            var key = TryResolveThumbKey(i, out var path);
                            if (string.IsNullOrEmpty(key)) continue;
                            _thumbs.RequestLoad(key, path, loadHd: true, ct, highPriority: true, generation: gen);
                        }

                        // 2. 视口外上下 2 行缓冲 + 滚动方向预取：低优先级后台解码，绝不阻塞首屏变清晰
                        for (var i = reqRange.StartIndex; i < reqVisRange.StartIndex; i++)
                        {
                            var key = TryResolveThumbKey(i, out var path);
                            if (string.IsNullOrEmpty(key)) continue;
                            _thumbs.RequestLoad(key, path, loadHd: true, ct, highPriority: false, generation: gen);
                        }
                        for (var i = reqVisRange.EndIndex; i < reqRange.EndIndex; i++)
                        {
                            var key = TryResolveThumbKey(i, out var path);
                            if (string.IsNullOrEmpty(key)) continue;
                            _thumbs.RequestLoad(key, path, loadHd: true, ct, highPriority: false, generation: gen);
                        }

                        if (_scrollDir > 0)
                        {
                            var end = Math.Min(_totalCount, reqRange.EndIndex + preCount);
                            for (var i = reqRange.EndIndex; i < end; i++)
                            {
                                var key = TryResolveThumbKey(i, out _);
                                if (!string.IsNullOrEmpty(key)) _thumbs.RequestLoad(key, null, loadHd: true, ct, highPriority: false, generation: gen);
                            }
                        }
                        else
                        {
                            var start = Math.Max(0, reqRange.StartIndex - preCount);
                            for (var i = reqRange.StartIndex - 1; i >= start; i--)
                            {
                                var key = TryResolveThumbKey(i, out _);
                                if (!string.IsNullOrEmpty(key)) _thumbs.RequestLoad(key, null, loadHd: true, ct, highPriority: false, generation: gen);
                            }
                        }
                    }
                }
            }
        }

        InvalidateVisual();
    }

    // ---------- 交互：平滑滚轮、Ctrl+滚轮锚定 FLIP 缩放、悬停、点击与右键 ----------

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Math.Abs(e.Delta.Y) < 0.0001) return;

        var pos = e.GetPosition(this);
        _lastPointerPos = pos;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Ctrl + 滚轮缩放卡片边长：指针下照片精确锚定 + 280ms GPU FLIP 丝滑动画
            var deltaPx = -e.Delta.Y * 100.0;
            var nextZoom = Math.Clamp(_zoomFloat * Math.Exp(-deltaPx * ZoomRate), GridGeometry.CellMin, GridGeometry.CellMax);
            var nextCell = GridGeometry.ClampCell(nextZoom);
            _zoomFloat = nextZoom;

            // 若窗口水平拖动正处于冻结中，立刻解冻同步宽度
            _resizeSettleTimer.Stop();
            var targetWidth = _latestWidth > 0 ? _latestWidth : Bounds.Width;
            var widthChanged = Math.Abs(targetWidth - ActiveLayoutWidth) >= 0.5;

            if (nextCell != _cellSize || widthChanged)
            {
                var curM = GridGeometry.ComputeMetrics(ActiveLayoutWidth, _cellSize);
                var anchor = HitTestAnchor(pos, curM);
                var snapshot = CaptureCurrentVisualRects();

                var nextM = GridGeometry.ComputeMetrics(targetWidth, nextCell);
                var nextScroll = GridGeometry.ComputeAnchoredScrollTop(anchor, _totalCount, nextM, _scrollTop, Bounds.Height);

                _layoutWidth = targetWidth;
                _cellSize = nextCell;
                _scrollTop = nextScroll;
                _targetScrollTop = nextScroll;

                StartFlip(snapshot);
                CellSizeChanged?.Invoke(nextCell);
                UpdateHover(pos, redraw: false);
                RequestViewportDataAndRedraw(revealScrollbar: true);
                EnsureAnimationLoop();
            }
            e.Handled = true;
            return;
        }

        // 精密触控板（细碎小增量）保持 1:1 零延迟直跟；常规鼠标滚轮走 VSync 指数阻尼平滑滑行
        if (Math.Abs(e.Delta.Y) < TouchpadDeltaThreshold)
        {
            ScrollTo(_scrollTop - e.Delta.Y * WheelScrollStep, revealScrollbar: true);
        }
        else
        {
            var maxScroll = ComputeCurrentMaxScroll();
            var delta = -e.Delta.Y * WheelScrollStep;
            // 若用户突然反向滚动，立即从当前位置反向起步，不拖泥带水
            if ((delta > 0 && _targetScrollTop < _scrollTop) || (delta < 0 && _targetScrollTop > _scrollTop))
            {
                _targetScrollTop = _scrollTop;
            }
            _targetScrollTop = Math.Clamp(_targetScrollTop + delta, 0.0, maxScroll);
            _scrollDir = delta > 0 ? 1 : -1;
            RequestViewportDataAndRedraw(revealScrollbar: true);
            EnsureAnimationLoop();
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        _lastPointerPos = pos;
        UpdateHover(pos, redraw: true);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _lastPointerPos = null;
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var pos = e.GetPosition(this);
        _lastPointerPos = pos;
        var idx = HitTestIndex(pos);
        if (idx < 0 || idx >= _totalCount) return;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsLeftButtonPressed)
        {
            PhotoActivated?.Invoke(idx);
            e.Handled = true;
        }
        else if (props.IsRightButtonPressed && _getPhoto is not null)
        {
            var photo = _getPhoto(idx);
            if (photo is not null)
            {
                PhotoContextMenuRequested?.Invoke(photo, pos);
                e.Handled = true;
            }
        }
    }

    private void UpdateHover(Point pos, bool redraw)
    {
        var idx = HitTestIndex(pos);
        if (idx == _hoverIndex) return;
        _hoverIndex = idx;
        Cursor = idx >= 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        if (redraw) InvalidateVisual();
    }

    private int HitTestIndex(Point pos)
    {
        if (_totalCount <= 0 || ActiveLayoutWidth <= 0) return -1;
        var m = GridGeometry.ComputeMetrics(ActiveLayoutWidth, _cellSize);
        var relX = pos.X - GridGeometry.GridGap;
        var relY = pos.Y + _scrollTop;
        if (relX < 0 || relY < 0) return -1;
        var col = (int)Math.Floor(relX / m.Stride);
        var row = (int)Math.Floor(relY / m.Stride);
        if (col < 0 || col >= m.Cols || row < 0) return -1;
        var idx = row * m.Cols + col;
        return idx >= 0 && idx < _totalCount ? idx : -1;
    }

    private GridAnchor? HitTestAnchor(Point pos, GridMetrics curM)
    {
        if (_totalCount <= 0 || curM.Stride <= 0 || curM.TileSize <= 0) return null;
        var relX = pos.X - GridGeometry.GridGap;
        var relY = pos.Y + _scrollTop;
        var col = Math.Clamp((int)Math.Floor(relX / curM.Stride), 0, curM.Cols - 1);
        var row = Math.Max(0, (int)Math.Floor(relY / curM.Stride));
        var idx = row * curM.Cols + col;
        if (idx < 0 || idx >= _totalCount) return null;
        var frac = Math.Clamp((relY - row * curM.Stride) / curM.TileSize, 0.0, 1.0);
        return new GridAnchor(idx, frac, pos.Y);
    }

    // ---------- Skia GPU 直接绘制（支持静止密铺与 FLIP 补间飞行） ----------

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var isDark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var flipEased = GetFlipEasedProgress();
        var flipActive = _flipActive && flipEased < 1.0;

        var isScrubbing = Environment.TickCount64 - _lastFastScrollTick < 120;
        context.Custom(new GridDrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            ActiveLayoutWidth,
            _totalCount,
            _cellSize,
            _scrollTop,
            _hoverIndex,
            isDark,
            flipActive,
            flipEased,
            _flipScrollAtStart - _scrollTop,
            flipActive ? _flipFromRects : null,
            _getIndex,
            _getPhoto,
            _thumbs,
            isScrubbing ? null : ScheduleVisibleHdHeal));
    }

    private sealed class GridPaintSet
    {
        public SKColor BgApp { get; }
        public SKPaint SeamPaint { get; }
        public SKPaint TilePaint { get; }
        public SKPaint TileSeamStroke { get; }
        public SKPaint ImgPaint { get; }
        public SKPaint MicroPaint { get; }
        public SKPaint BadgeBgPaint { get; }
        public SKPaint FavPaint { get; }
        public SKPaint StarPaint { get; }
        public SKPaint HoverRingPaint { get; }
        public SKPaint BadgeTextPaint { get; }
        public SKPaint WhiteTextPaint { get; }
        public SKPaint SubTextPaint { get; }
        public SKPaint EndPaint { get; }

        public GridPaintSet(bool isDark)
        {
            BgApp = isDark ? new SKColor(0x0c, 0x0c, 0x0d) : new SKColor(0xf5, 0xf5, 0xf7);
            var bgSeam = isDark ? new SKColor(0x1d, 0x1d, 0x1e) : new SKColor(0xe1, 0xe1, 0xe3);
            var bgTile = isDark ? new SKColor(0x1a, 0x1a, 0x1c) : new SKColor(0xe4, 0xe4, 0xe8);
            var textMuted = isDark ? new SKColor(255, 255, 255, 118) : new SKColor(0, 0, 0, 115);

            SeamPaint = new SKPaint { Color = bgSeam, Style = SKPaintStyle.Fill };
            TilePaint = new SKPaint { Color = bgTile, Style = SKPaintStyle.Fill };
            TileSeamStroke = new SKPaint { Color = bgSeam, Style = SKPaintStyle.Stroke, StrokeWidth = (float)GridGeometry.GridGap };
            ImgPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
            MicroPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Low };
            BadgeBgPaint = new SKPaint { Color = new SKColor(0, 0, 0, 125), IsAntialias = true };
            FavPaint = new SKPaint { Color = new SKColor(0xff, 0x45, 0x3a), IsAntialias = true };
            StarPaint = new SKPaint { Color = new SKColor(0xff, 0xd6, 0x0a), IsAntialias = true };
            HoverRingPaint = new SKPaint
            {
                Color = isDark ? new SKColor(255, 255, 255, 64) : new SKColor(0, 0, 0, 64),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1f
            };
            BadgeTextPaint = new SKPaint { Color = new SKColor(0xff, 0xd6, 0x0a), IsAntialias = true, TextSize = 11f, Typeface = BoldTypeface };
            WhiteTextPaint = new SKPaint { Color = SKColors.White, IsAntialias = true, TextSize = 11f, Typeface = CaptionTypeface };
            SubTextPaint = new SKPaint { Color = new SKColor(255, 255, 255, 195), IsAntialias = true, TextSize = 11f, Typeface = CaptionTypeface };
            EndPaint = new SKPaint { Color = textMuted, IsAntialias = true, TextSize = 12f, Typeface = CaptionTypeface };
        }
    }

    private static readonly GridPaintSet DarkPaints = new(isDark: true);
    private static readonly GridPaintSet LightPaints = new(isDark: false);

    private sealed class GridDrawOp : ICustomDrawOperation
    {
        private readonly double _layoutWidth;
        private readonly int _totalCount;
        private readonly int _cellSize;
        private readonly double _scrollTop;
        private readonly int _hoverIndex;
        private readonly bool _isDark;
        private readonly bool _flipActive;
        private readonly double _flipEased;
        private readonly double _flipScrollDelta;
        private readonly Dictionary<long, GridRect>? _flipFromRects;
        private readonly Func<int, GridIndexItem?>? _getIndex;
        private readonly Func<int, PhotoItem?>? _getPhoto;
        private readonly TwoTierThumbManager? _thumbs;
        private readonly Action<List<(string Key, string? Path)>>? _onMissingVisibleHd;

        public Rect Bounds { get; }

        public GridDrawOp(
            Rect bounds,
            double layoutWidth,
            int totalCount,
            int cellSize,
            double scrollTop,
            int hoverIndex,
            bool isDark,
            bool flipActive,
            double flipEased,
            double flipScrollDelta,
            Dictionary<long, GridRect>? flipFromRects,
            Func<int, GridIndexItem?>? getIndex,
            Func<int, PhotoItem?>? getPhoto,
            TwoTierThumbManager? thumbs,
            Action<List<(string Key, string? Path)>>? onMissingVisibleHd)
        {
            Bounds = bounds;
            _layoutWidth = layoutWidth;
            _totalCount = totalCount;
            _cellSize = cellSize;
            _scrollTop = scrollTop;
            _hoverIndex = hoverIndex;
            _isDark = isDark;
            _flipActive = flipActive;
            _flipEased = flipEased;
            _flipScrollDelta = flipScrollDelta;
            _flipFromRects = flipFromRects;
            _getIndex = getIndex;
            _getPhoto = getPhoto;
            _thumbs = thumbs;
            _onMissingVisibleHd = onMissingVisibleHd;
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
            var paints = _isDark ? DarkPaints : LightPaints;

            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height));
            canvas.Clear(paints.BgApp);

            if (_totalCount <= 0 || _layoutWidth <= 0)
            {
                canvas.Restore();
                return;
            }

            var m = GridGeometry.ComputeMetrics(_layoutWidth, _cellSize);
            // FLIP 期间多取 2 行缓冲，确保正在飞入/飞出视口的卡片顺滑可见
            var overscan = _flipActive ? 3 : 1;
            var range = GridGeometry.ComputeVirtualRange(_totalCount, m, _scrollTop, Bounds.Height, overscanRows: overscan);

            // 非 FLIP 静止/滚动态铺统一 2px 缝隙底色；FLIP 飞行期间改由每张卡片自带 2px 边缝，避免拖出大块灰底。
            // 最后一行未铺满时仅在有卡片的列范围内铺缝隙底色，避免右侧空白区域露出灰色背景块。
            if (!_flipActive)
            {
                var viewH = (float)Bounds.Height;
                var lastRowCount = _totalCount % m.Cols;
                var fullRows = lastRowCount == 0 ? range.TotalRows : range.TotalRows - 1;
                var fullBottomY = fullRows > 0
                    ? (float)(fullRows * m.Stride - GridGeometry.GridGap - _scrollTop)
                    : 0f;

                if (fullRows > 0 && fullBottomY > 0f)
                {
                    var topY = Math.Max(0f, (float)-_scrollTop);
                    var botY = Math.Min(viewH, fullBottomY);
                    if (botY > topY)
                    {
                        canvas.DrawRect(0f, topY, (float)_layoutWidth, botY - topY, paints.SeamPaint);
                    }
                }

                if (lastRowCount > 0)
                {
                    var lastTopRaw = fullRows > 0
                        ? fullBottomY - 1f
                        : (float)-_scrollTop;
                    var lastBotRaw = (float)(range.ContentHeight - _scrollTop);
                    var topY = Math.Max(0f, lastTopRaw);
                    var botY = Math.Min(viewH, lastBotRaw);
                    if (botY > topY)
                    {
                        var lastRowWidth = (float)(lastRowCount * m.Stride);
                        canvas.DrawRect(0f, topY, lastRowWidth, botY - topY, paints.SeamPaint);
                    }
                }
            }

            var tilePaint = paints.TilePaint;
            var tileSeamStroke = paints.TileSeamStroke;
            var imgPaint = paints.ImgPaint;
            var microPaint = paints.MicroPaint;
            var badgeBgPaint = paints.BadgeBgPaint;
            var favPaint = paints.FavPaint;
            var starPaint = paints.StarPaint;
            var hoverRingPaint = paints.HoverRingPaint;
            var badgeTextPaint = paints.BadgeTextPaint;
            var whiteTextPaint = paints.WhiteTextPaint;
            var subTextPaint = paints.SubTextPaint;
            var endPaint = paints.EndPaint;

            List<(string Key, string? Path)>? missingHdVisible = null;
            HashSet<int>? missingAtlasPages = null;
            for (var i = range.StartIndex; i < range.EndIndex; i++)
            {
                var row = i / m.Cols;
                var col = i % m.Cols;
                var targetRect = new GridRect(
                    GridGeometry.GridGap + col * m.Stride,
                    row * m.Stride - _scrollTop,
                    m.TileSize);

                var idxItem = _getIndex?.Invoke(i);
                var photo = idxItem.HasValue ? null : _getPhoto?.Invoke(i);
                long? itemId = idxItem.HasValue ? idxItem.Value.Id : photo?.Id;

                var draw = targetRect;
                if (_flipActive && itemId.HasValue && _flipFromRects is not null &&
                    _flipFromRects.TryGetValue(itemId.Value, out var fromRect))
                {
                    var adjustedFrom = fromRect with { Y = fromRect.Y + _flipScrollDelta };
                    draw = GridRect.Lerp(adjustedFrom, targetRect, _flipEased);
                }

                var x = (float)draw.X;
                var y = (float)draw.Y;
                var size = (float)draw.Size;
                if (y + size < -2 || y > Bounds.Height + 2 || x + size < -2 || x > Bounds.Width + 2) continue;

                var tileRect = new SKRect(x, y, x + size, y + size);
                if (_flipActive)
                {
                    // 飞行卡片外圈 2px 缝隙，保证相邻卡片边缘干净
                    canvas.DrawRect(new SKRect(x - 1f, y - 1f, x + size + 1f, y + size + 1f), tileSeamStroke);
                }
                canvas.DrawRect(tileRect, tilePaint);

                if (!idxItem.HasValue && photo is null) continue;

                var isHover = !_flipActive && i == _hoverIndex;
                var key = idxItem.HasValue
                    ? idxItem.Value.ThumbKey
                    : (photo!.ThumbPath ?? ThumbPaths.ComputeThumbFileName(photo.Path));
                var isFavorite = idxItem.HasValue ? idxItem.Value.IsFavorite : photo!.IsFavorite;
                var rating = idxItem.HasValue ? idxItem.Value.Rating : photo!.Rating;

                if (_thumbs is not null)
                {
                    var (shared, atlasSrcRect, isHd, missingAtlasPageId) = _thumbs.TryGetRenderImage(key);
                    if (missingAtlasPageId >= 0)
                    {
                        (missingAtlasPages ??= []).Add(missingAtlasPageId);
                    }
                    if (!isHd && _onMissingVisibleHd is not null && y + size > 0 && y < Bounds.Height && !_thumbs.IsHdUnavailable(key))
                    {
                        var origPath = photo?.Path ?? _getPhoto?.Invoke(i)?.Path;
                        (missingHdVisible ??= []).Add((key, origPath));
                    }
                    if (shared is not null)
                    {
                        var skImg = shared.TryAcquire(out var acquired);
                        if (acquired && skImg is not null)
                        {
                            try
                            {
                                var zoom = isHover ? 1.03f : 1.0f;
                                if (atlasSrcRect.HasValue)
                                {
                                    DrawAtlasTile(canvas, skImg, atlasSrcRect.Value, tileRect, zoom, microPaint);
                                }
                                else
                                {
                                    DrawCoverImage(canvas, skImg, tileRect, zoom, isHd ? imgPaint : microPaint);
                                }
                            }
                            finally
                            {
                                shared.Release();
                            }
                        }
                    }
                }

                // 收藏 & 星级胶囊角标
                if (isFavorite || rating > 0)
                {
                    var bx = x + 6f;
                    var by = y + 6f;
                    if (isFavorite)
                    {
                        var favPill = new SKRect(bx, by, bx + 20f, by + 20f);
                        canvas.DrawRoundRect(favPill, 10f, 10f, badgeBgPaint);
                        DrawHeart(canvas, bx + 10f, by + 10.5f, 4.6f, favPaint);
                        bx += 24f;
                    }
                    if (rating > 0)
                    {
                        var ratingText = rating.ToString();
                        const float pillW = 28f;
                        var ratePill = new SKRect(bx, by, bx + pillW, by + 20f);
                        canvas.DrawRoundRect(ratePill, 10f, 10f, badgeBgPaint);
                        DrawStar(canvas, bx + 9.5f, by + 10f, 4.6f, starPaint);
                        canvas.DrawText(ratingText, bx + 16.5f, by + 14f, badgeTextPaint);
                    }
                }

                // 悬停时显示底部渐变标题与内描边（仅对单张悬停卡片查询完整元数据）
                if (isHover)
                {
                    photo ??= _getPhoto?.Invoke(i);
                    if (photo is not null)
                    {
                        var gradTop = y + Math.Max(0f, size - 46f);
                        using var gradShader = SKShader.CreateLinearGradient(
                            new SKPoint(x, gradTop),
                            new SKPoint(x, y + size),
                            [new SKColor(0, 0, 0, 0), new SKColor(0, 0, 0, 188)],
                            SKShaderTileMode.Clamp);
                        using var gradPaint = new SKPaint { Shader = gradShader };
                        canvas.DrawRect(new SKRect(x, gradTop, x + size, y + size), gradPaint);

                        canvas.Save();
                        canvas.ClipRect(new SKRect(x + 6f, gradTop, x + size - 6f, y + size - 4f));
                        var hasDate = photo.TakenAt.HasValue;
                        var nameY = hasDate ? y + size - 20f : y + size - 8f;
                        canvas.DrawText(TrimText(photo.Filename, whiteTextPaint, size - 14f), x + 7f, nameY, whiteTextPaint);
                        if (hasDate)
                        {
                            var dateStr = DateTimeOffset.FromUnixTimeMilliseconds(photo.TakenAt!.Value)
                                .ToLocalTime().ToString("yyyy-MM-dd");
                            canvas.DrawText(dateStr, x + 7f, y + size - 7f, subTextPaint);
                        }
                        canvas.Restore();
                    }

                    canvas.DrawRect(new SKRect(x + 0.5f, y + 0.5f, x + size - 0.5f, y + size - 0.5f), hoverRingPaint);
                }
            }

            // 底部“共 N 张”提示
            var endY = (float)(range.ContentHeight - _scrollTop + 26.0);
            if (endY > 0 && endY < Bounds.Height + 20)
            {
                var label = $"共 {_totalCount} 张";
                var tw = endPaint.MeasureText(label);
                canvas.DrawText(label, (float)(Bounds.Width - tw) / 2f, endY, endPaint);
            }

            canvas.Restore();
            if (missingAtlasPages is not null && _thumbs is not null)
            {
                foreach (var pid in missingAtlasPages) _thumbs.RequestAtlasPage(pid);
            }
            if (missingHdVisible is { Count: > 0 })
            {
                _onMissingVisibleHd?.Invoke(missingHdVisible);
            }
        }

        private static void DrawAtlasTile(SKCanvas canvas, SKImage atlasImg, SKRect src, SKRect dst, float zoom, SKPaint paint)
        {
            if (zoom > 1.001f)
            {
                var insetX = src.Width * (1f - 1f / zoom) * 0.5f;
                var insetY = src.Height * (1f - 1f / zoom) * 0.5f;
                src = new SKRect(src.Left + insetX, src.Top + insetY, src.Right - insetX, src.Bottom - insetY);
            }
            canvas.DrawImage(atlasImg, src, dst, paint);
        }

        private static void DrawCoverImage(SKCanvas canvas, SKImage img, SKRect dst, float zoom, SKPaint paint)
        {
            float sw = img.Width;
            float sh = img.Height;
            if (sw <= 0 || sh <= 0) return;

            var cropSize = Math.Min(sw, sh) / zoom;
            var sx = (sw - cropSize) / 2f;
            var sy = (sh - cropSize) / 2f;
            var src = new SKRect(sx, sy, sx + cropSize, sy + cropSize);
            canvas.DrawImage(img, src, dst, paint);
        }

        private static string TrimText(string text, SKPaint paint, float maxWidth)
        {
            if (paint.MeasureText(text) <= maxWidth) return text;
            var lo = 0;
            var hi = text.Length;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (paint.MeasureText(text[..mid] + "…") <= maxWidth) lo = mid;
                else hi = mid - 1;
            }
            return lo > 0 ? text[..lo] + "…" : "…";
        }

        private static void DrawHeart(SKCanvas canvas, float cx, float cy, float r, SKPaint paint)
        {
            using var path = new SKPath();
            path.MoveTo(cx, cy + r * 0.85f);
            path.CubicTo(cx - r * 1.4f, cy, cx - r * 1.1f, cy - r * 1.05f, cx, cy - r * 0.35f);
            path.CubicTo(cx + r * 1.1f, cy - r * 1.05f, cx + r * 1.4f, cy, cx, cy + r * 0.85f);
            path.Close();
            canvas.DrawPath(path, paint);
        }

        private static void DrawStar(SKCanvas canvas, float cx, float cy, float r, SKPaint paint)
        {
            using var path = new SKPath();
            for (var k = 0; k < 10; k++)
            {
                var angle = -MathF.PI / 2f + k * MathF.PI / 5f;
                var rad = k % 2 == 0 ? r : r * 0.44f;
                var px = cx + MathF.Cos(angle) * rad;
                var py = cy + MathF.Sin(angle) * rad;
                if (k == 0) path.MoveTo(px, py);
                else path.LineTo(px, py);
            }
            path.Close();
            canvas.DrawPath(path, paint);
        }
    }
}
