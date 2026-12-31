using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace PhotoBooth.App.Controls;

/// <summary>
/// 悬浮半透明细滚动条（叠在网格最右侧，静止 1 秒自动淡出，支持拖拽滑块与点击轨道跳转）
/// </summary>
public sealed class OverlayScrollbar : Control
{
    private const double MinThumb = 32.0;
    private const double TrackPad = 4.0;

    private double _scrollTop;
    private double _viewportHeight;
    private double _contentHeight;
    private bool _hovering;
    private bool _dragging;
    private double _dragStartY;
    private double _dragStartScroll;
    private double _thumbTop;
    private double _thumbHeight = MinThumb;
    private bool _revealed;
    private readonly DispatcherTimer _hideTimer;
    private long _lastTimerResetTick;

    public bool IsDragging => _dragging;
    public double ThumbTop => _thumbTop;
    public double ThumbHeight => _thumbHeight;
    public double ThumbCenterY => _thumbTop + _thumbHeight / 2.0;

    public event Action<double>? ScrollRequested;
    public event Action? DragStarted;
    public event Action? DragEnded;

    public OverlayScrollbar()
    {
        Width = 14;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        Opacity = 0;
        Transitions =
        [
            new Avalonia.Animation.DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(220)
            }
        ];

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!_hovering && !_dragging)
            {
                _revealed = false;
                Opacity = 0;
            }
        };
    }

    public void UpdateMetrics(double scrollTop, double viewportHeight, double contentHeight, bool reveal = false)
    {
        _scrollTop = scrollTop;
        _viewportHeight = viewportHeight;
        _contentHeight = contentHeight;
        RecalcThumb();
        var scrollable = _contentHeight - _viewportHeight > 1.0;
        IsHitTestVisible = scrollable;
        if (!scrollable)
        {
            _hideTimer.Stop();
            _revealed = false;
            Opacity = 0;
        }
        else if (reveal)
        {
            Reveal();
        }
        InvalidateVisual();
    }

    private void Reveal()
    {
        if (_contentHeight - _viewportHeight <= 1.0) return;
        _revealed = true;
        if (Opacity < 1) Opacity = 1;
        if (_hovering || _dragging)
        {
            _hideTimer.Stop();
            return;
        }
        // 连续平滑滚动期间节流重置定时器，避免每 VSync 帧反复重建 Win32 定时器
        var now = Environment.TickCount64;
        if (!_hideTimer.IsEnabled || now - _lastTimerResetTick >= 250)
        {
            _lastTimerResetTick = now;
            _hideTimer.Stop();
            _hideTimer.Start();
        }
    }

    private void RecalcThumb()
    {
        var trackH = Math.Max(1.0, Bounds.Height - TrackPad * 2);
        var maxScroll = Math.Max(0.0, _contentHeight - _viewportHeight);
        if (maxScroll <= 1.0 || _contentHeight <= 0)
        {
            _thumbHeight = trackH;
            _thumbTop = TrackPad;
            return;
        }
        _thumbHeight = Math.Clamp(_viewportHeight / _contentHeight * trackH, MinThumb, trackH);
        var maxThumbTop = Math.Max(0.0, trackH - _thumbHeight);
        _thumbTop = TrackPad + Math.Clamp(_scrollTop / maxScroll, 0.0, 1.0) * maxThumbTop;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_contentHeight - _viewportHeight <= 1.0 || !_revealed) return;
        RecalcThumb();

        var active = _hovering || _dragging;
        var w = active ? 7.0 : 5.0;
        var x = Bounds.Width - w - (active ? 2.0 : 3.0);
        var rect = new Rect(x, _thumbTop, w, _thumbHeight);
        var radius = w / 2.0;

        var isDark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var fill = isDark
            ? Color.FromArgb((byte)(active ? 185 : 115), 255, 255, 255)
            : Color.FromArgb((byte)(active ? 155 : 95), 0, 0, 0);
        var ring = isDark
            ? Color.FromArgb((byte)(active ? 120 : 88), 0, 0, 0)
            : Color.FromArgb((byte)(active ? 185 : 140), 255, 255, 255);

        context.DrawRectangle(
            new SolidColorBrush(fill),
            new Pen(new SolidColorBrush(ring), 1),
            rect,
            radius,
            radius);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovering = true;
        Reveal();
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovering = false;
        if (!_dragging)
        {
            _hideTimer.Stop();
            _hideTimer.Start();
        }
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var maxScroll = Math.Max(0.0, _contentHeight - _viewportHeight);
        if (maxScroll <= 1.0) return;

        var y = e.GetPosition(this).Y;
        var trackH = Math.Max(1.0, Bounds.Height - TrackPad * 2);
        var maxThumbTop = Math.Max(1.0, trackH - _thumbHeight);

        if (y >= _thumbTop && y <= _thumbTop + _thumbHeight)
        {
            _dragging = true;
            _dragStartY = y;
            _dragStartScroll = _scrollTop;
            e.Pointer.Capture(this);
            Reveal();
            DragStarted?.Invoke();
            InvalidateVisual();
        }
        else
        {
            // 点击轨道直接跳转到对应比例
            var ratio = Math.Clamp((y - TrackPad - _thumbHeight / 2.0) / maxThumbTop, 0.0, 1.0);
            _dragging = true;
            _dragStartY = y;
            _dragStartScroll = ratio * maxScroll;
            e.Pointer.Capture(this);
            Reveal();
            DragStarted?.Invoke();
            ScrollRequested?.Invoke(ratio * maxScroll);
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        var maxScroll = Math.Max(0.0, _contentHeight - _viewportHeight);
        var trackH = Math.Max(1.0, Bounds.Height - TrackPad * 2);
        var maxThumbTop = Math.Max(1.0, trackH - _thumbHeight);
        var dy = e.GetPosition(this).Y - _dragStartY;
        var next = Math.Clamp(_dragStartScroll + dy / maxThumbTop * maxScroll, 0.0, maxScroll);
        ScrollRequested?.Invoke(next);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        DragEnded?.Invoke();
        if (!_hovering)
        {
            _hideTimer.Stop();
            _hideTimer.Start();
        }
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_dragging) return;
        _dragging = false;
        DragEnded?.Invoke();
        if (!_hovering)
        {
            _hideTimer.Stop();
            _hideTimer.Start();
        }
        InvalidateVisual();
    }
}
