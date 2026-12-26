using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PhotoBooth.Core.Models;
using PhotoBooth.Core.Services;
using PhotoBooth.Windows;

namespace PhotoBooth.App.Controls;

public sealed partial class LightboxOverlay : UserControl
{
    private AppServices? _services;
    private Func<int, PhotoItem?>? _getPhoto;
    private Action<int>? _ensureIndex;
    private int _index;
    private int _total;
    private bool _sideOpen = true;
    private bool _isFullscreen;
    private bool _slideshow;
    private int _slideshowIntervalMs = 3000;
    private bool _slideshowLoop;
    private bool _hoveringControl;
    private long _slideshowTickStart;

    private readonly DispatcherTimer _controlsHideTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _slideshowTimer;

    public event Action? Closed;
    public event Action<bool>? ToggleFullscreenRequested;
    public event Action<bool>? SideOpenChanged;
    public event Action<PhotoItem, int>? RatingChanged;
    public event Action<PhotoItem, bool>? FavoriteChanged;
    public event Action<PhotoItem?>? CurrentPhotoChanged;

    public Border MiniMapContainer => MiniMapHost;

    public LightboxOverlay()
    {
        InitializeComponent();

        _controlsHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _controlsHideTimer.Tick += (_, _) =>
        {
            _controlsHideTimer.Stop();
            if (!_hoveringControl) SetFloatingControlsVisible(false);
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.IsVisible = false;
        };

        _slideshowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _slideshowTimer.Tick += OnSlideshowTick;

        foreach (var btn in new[] { CloseBtn, ExpandSideBtn, PrevFloatBtn, NextFloatBtn })
        {
            btn.PointerEntered += (_, _) =>
            {
                _hoveringControl = true;
                _controlsHideTimer.Stop();
                SetFloatingControlsVisible(true);
            };
            btn.PointerExited += (_, _) =>
            {
                _hoveringControl = false;
                ScheduleHideControls(1000);
            };
        }

        Canvas.ViewStateChanged += OnCanvasViewStateChanged;
        Canvas.FullResDimensionsReady += (photo, w, h) =>
        {
            var cur = _getPhoto?.Invoke(_index);
            if (cur is not null && cur.Id == photo.Id && w > 0 && h > 0)
            {
                ValDims.Text = $"{w} × {h} px";
            }
        };
        Canvas.NavigatePrevRequested += NavigatePrev;
        Canvas.NavigateNextRequested += NavigateNext;
        Canvas.CloseRequested += RequestCloseOrExitFullscreen;
        Canvas.ToggleFullscreenRequested += () => ToggleFullscreenRequested?.Invoke(!_isFullscreen);
        Canvas.ToastRequested += ShowToast;
        Canvas.ContextMenuRequested += OpenPhotoContextMenu;
        Canvas.StagePointerMoved += () =>
        {
            SetFloatingControlsVisible(true);
            ScheduleHideControls(1600);
        };
        Canvas.StagePointerLeft += () => ScheduleHideControls(260);
        Canvas.DragStarted += () =>
        {
            _controlsHideTimer.Stop();
            SetFloatingControlsVisible(false);
        };

        BuildSideStarButtons();
    }

    public void Open(
        AppServices services,
        Func<int, PhotoItem?> getPhoto,
        Action<int>? ensureIndex,
        int startIndex,
        int total,
        bool isFullscreen)
    {
        _services = services;
        _getPhoto = getPhoto;
        _ensureIndex = ensureIndex;
        _index = Math.Clamp(startIndex, 0, Math.Max(0, total - 1));
        _total = total;
        _isFullscreen = isFullscreen;

        var s = services.Settings.Get();
        Canvas.Attach(services);
        Canvas.WheelMode = s.LightboxWheelMode;
        Canvas.DoubleClickMode = s.LightboxDoubleClick;
        Canvas.IsFullscreen = isFullscreen;
        _slideshowIntervalMs = s.SlideshowInterval;
        _slideshowLoop = s.SlideshowLoop;

        _sideOpen = s.LightboxSidePanelMode switch
        {
            "open" => true,
            "closed" => false,
            _ => s.LightboxSideOpen
        };

        StopSlideshow();
        SetFloatingControlsVisible(false);
        ApplyPanelVisibility();
        LoadCurrentPhoto();
        Focus();
    }

    public void RefreshCurrentPhoto()
    {
        LoadCurrentPhoto(reloadImage: false);
    }

    public void SetFullscreenState(bool isFullscreen)
    {
        _isFullscreen = isFullscreen;
        Canvas.IsFullscreen = isFullscreen;
        FullscreenBtn.Content = isFullscreen ? "⤢" : "⛶";
        ToolTip.SetTip(FullscreenBtn, isFullscreen ? "退出全屏" : "全屏");
        ApplyPanelVisibility();
    }

    public void CloseAndCleanup()
    {
        StopSlideshow();
        _controlsHideTimer.Stop();
        _toastTimer.Stop();
        Canvas.Cleanup();
        CurrentPhotoChanged?.Invoke(null);
    }

    private void LoadCurrentPhoto(bool reloadImage = true)
    {
        _ensureIndex?.Invoke(_index);
        var photo = _getPhoto?.Invoke(_index);

        if (reloadImage)
        {
            var neighbors = new List<PhotoItem?>(2);
            if (_index + 1 < _total) neighbors.Add(_getPhoto?.Invoke(_index + 1));
            if (_index - 1 >= 0) neighbors.Add(_getPhoto?.Invoke(_index - 1));
            Canvas.SetPhoto(photo, neighbors);
        }

        var canPrev = _index > 0;
        var canNext = _index < _total - 1;
        PrevFloatBtn.IsEnabled = canPrev;
        NextFloatBtn.IsEnabled = canNext;
        CounterText.Text = $"{_index + 1} / {_total}";

        if (photo is null)
        {
            SideFileName.Text = "加载中…";
            MiniMapHost.IsVisible = false;
            CurrentPhotoChanged?.Invoke(null);
            return;
        }

        SideFileName.Text = photo.Filename;
        ToolTip.SetTip(SideFileName, photo.Path);
        UpdateMetaDisplay(photo);
        CurrentPhotoChanged?.Invoke(photo);
    }

    private void UpdateMetaDisplay(PhotoItem p)
    {
        FavGlyph.Foreground = this.FindResource(p.IsFavorite ? "FavBrush" : "Text3Brush") as IBrush;
        ToolTip.SetTip(FavBtn, p.IsFavorite ? "取消收藏" : "收藏");

        foreach (var btn in SideStarsPanel.Children.OfType<Button>())
        {
            var n = (int)(btn.Tag ?? 0);
            if (n <= p.Rating) { if (!btn.Classes.Contains("on")) btn.Classes.Add("on"); }
            else btn.Classes.Remove("on");
        }

        ValTakenAt.Text = p.TakenAt.HasValue
            ? DateTimeOffset.FromUnixTimeMilliseconds(p.TakenAt.Value).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "—";
        ValDevice.Text = !string.IsNullOrEmpty(p.Make)
            ? (string.IsNullOrEmpty(p.Model) ? p.Make : $"{p.Make} {p.Model}")
            : "—";
        ValLens.Text = p.Lens ?? "—";
        ValFocal.Text = p.FocalLength.HasValue ? $"{p.FocalLength.Value} mm" : "—";
        ValAperture.Text = p.FNumber.HasValue ? $"f/{p.FNumber.Value:F2}" : "—";
        ValExposure.Text = p.Exposure ?? "—";
        ValIso.Text = p.Iso.HasValue ? p.Iso.Value.ToString() : "—";
        ValDims.Text = p.Width.HasValue && p.Height.HasValue ? $"{p.Width.Value} × {p.Height.Value} px" : "—";
        ValSize.Text = TwoTierThumbManager.FormatBytes(p.Size);
        ValPath.Text = p.Path;
        ToolTip.SetTip(ValPath, $"{p.Path}\n右键可在资源管理器中定位或复制路径");

        if (p.HasGps)
        {
            var altStr = p.GpsAlt.HasValue ? $"，海拔 {p.GpsAlt.Value:F1}m" : "";
            ValGps.Text = $"{p.GpsLat!.Value:F6}, {p.GpsLng!.Value:F6}{altStr}";
            MiniMapHost.IsVisible = true;
        }
        else
        {
            ValGps.Text = "无 GPS 信息";
            MiniMapHost.IsVisible = false;
        }
    }

    private void BuildSideStarButtons()
    {
        SideStarsPanel.Children.Clear();
        for (var n = 1; n <= 5; n++)
        {
            var star = n;
            var btn = new Button
            {
                Content = new TextBlock { Text = "★", FontSize = 15 },
                Tag = star
            };
            btn.Classes.Add("star-btn");
            btn.Click += (_, _) =>
            {
                var p = _getPhoto?.Invoke(_index);
                if (p is null) return;
                var next = p.Rating == star ? 0 : star;
                RatingChanged?.Invoke(p, next);
            };
            SideStarsPanel.Children.Add(btn);
        }
    }

    private void ApplyPanelVisibility()
    {
        SidePanel.IsVisible = _sideOpen && !_isFullscreen;
        ExpandSideBtn.IsVisible = !_sideOpen && !_isFullscreen;
    }

    private void SetFloatingControlsVisible(bool visible)
    {
        foreach (var btn in new[] { CloseBtn, ExpandSideBtn, PrevFloatBtn, NextFloatBtn })
        {
            var isDisabledNav = (btn == PrevFloatBtn || btn == NextFloatBtn) && !btn.IsEnabled;
            btn.Opacity = visible ? (isDisabledNav ? 0.24 : 1.0) : 0.0;
            btn.IsHitTestVisible = visible;
        }
    }

    private void ScheduleHideControls(int delayMs)
    {
        _controlsHideTimer.Stop();
        if (_hoveringControl) return;
        _controlsHideTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _controlsHideTimer.Start();
    }

    private void OnCanvasViewStateChanged(double naturalScale, bool isFitMode, bool isActualOneToOne)
    {
        ZoomBadge.IsVisible = naturalScale > 0;
        ZoomBadgeText.Text = $"{Math.Max(1, (int)Math.Round(naturalScale * 100))}%";
        ActualBadge.IsVisible = isActualOneToOne;

        if (isFitMode)
        {
            ActualBtn.Classes.Remove("on");
            if (!FitBtn.Classes.Contains("on")) FitBtn.Classes.Add("on");
        }
        else if (isActualOneToOne)
        {
            FitBtn.Classes.Remove("on");
            if (!ActualBtn.Classes.Contains("on")) ActualBtn.Classes.Add("on");
        }
        else
        {
            FitBtn.Classes.Remove("on");
            ActualBtn.Classes.Remove("on");
        }
    }

    public void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBorder.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ---------- 导航与幻灯片 ----------

    private void NavigatePrev()
    {
        if (_index <= 0) return;
        _index--;
        LoadCurrentPhoto();
    }

    private void NavigateNext()
    {
        if (_index >= _total - 1) return;
        _index++;
        LoadCurrentPhoto();
    }

    private void GoFirst()
    {
        if (_index <= 0) return;
        _index = 0;
        LoadCurrentPhoto();
    }

    private void GoLast()
    {
        if (_index >= _total - 1) return;
        _index = _total - 1;
        LoadCurrentPhoto();
    }

    private void StopSlideshow()
    {
        _slideshow = false;
        _slideshowTimer.Stop();
        SlideshowProgress.IsVisible = false;
        SlideshowBtn.Content = "▶";
        ToolTip.SetTip(SlideshowBtn, "开始幻灯片播放");
    }

    private void OnToggleSlideshowClick(object? sender, RoutedEventArgs e)
    {
        if (_slideshow)
        {
            StopSlideshow();
            return;
        }
        _slideshow = true;
        _slideshowTickStart = Environment.TickCount64;
        SlideshowProgress.Value = 0;
        SlideshowProgress.IsVisible = true;
        SlideshowBtn.Content = "❚❚";
        ToolTip.SetTip(SlideshowBtn, "停止幻灯片");
        _slideshowTimer.Start();
    }

    private void OnSlideshowTick(object? sender, EventArgs e)
    {
        var elapsed = Environment.TickCount64 - _slideshowTickStart;
        var pct = Math.Clamp(elapsed * 100.0 / _slideshowIntervalMs, 0, 100);
        SlideshowProgress.Value = pct;
        if (elapsed < _slideshowIntervalMs) return;

        _slideshowTickStart = Environment.TickCount64;
        if (_index >= _total - 1)
        {
            if (_slideshowLoop && _total > 1) GoFirst();
            else StopSlideshow();
        }
        else
        {
            NavigateNext();
        }
    }

    private void RequestCloseOrExitFullscreen()
    {
        if (_isFullscreen)
        {
            ToggleFullscreenRequested?.Invoke(false);
            return;
        }
        CloseAndCleanup();
        Closed?.Invoke();
    }

    // ---------- 键盘快捷键 ----------

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_slideshow)
        {
            StopSlideshow();
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C)
        {
            var p = _getPhoto?.Invoke(_index);
            if (p is not null) _ = CopyPhotoAsync(p);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                RequestCloseOrExitFullscreen();
                e.Handled = true;
                break;
            case Key.Left:
            case Key.PageUp:
                NavigatePrev();
                e.Handled = true;
                break;
            case Key.Right:
            case Key.Space:
            case Key.PageDown:
                NavigateNext();
                e.Handled = true;
                break;
            case Key.Home:
                GoFirst();
                e.Handled = true;
                break;
            case Key.End:
                GoLast();
                e.Handled = true;
                break;
            case Key.D1:
            case Key.NumPad1:
                Canvas.SetFitMode(false);
                e.Handled = true;
                break;
            case Key.D2:
            case Key.NumPad2:
                Canvas.SetFitMode(true);
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                Canvas.ToggleFitMode();
                e.Handled = true;
                break;
            case Key.Tab:
                ToggleSidePanel();
                e.Handled = true;
                break;
            case Key.F11:
                ToggleFullscreenRequested?.Invoke(!_isFullscreen);
                e.Handled = true;
                break;
        }
    }

    // ---------- 按钮与右键菜单 ----------

    private void OnCloseBtnClick(object? sender, RoutedEventArgs e) => RequestCloseOrExitFullscreen();
    private void OnPrevClick(object? sender, RoutedEventArgs e) => NavigatePrev();
    private void OnNextClick(object? sender, RoutedEventArgs e) => NavigateNext();
    private void OnFitClick(object? sender, RoutedEventArgs e) => Canvas.SetFitMode(false);
    private void OnActualClick(object? sender, RoutedEventArgs e) => Canvas.SetFitMode(true);
    private void OnFullscreenClick(object? sender, RoutedEventArgs e) => ToggleFullscreenRequested?.Invoke(!_isFullscreen);

    private void OnToggleSideClick(object? sender, RoutedEventArgs e) => ToggleSidePanel();

    private void ToggleSidePanel()
    {
        _sideOpen = !_sideOpen;
        _hoveringControl = false;
        ApplyPanelVisibility();
        SideOpenChanged?.Invoke(_sideOpen);
        ScheduleHideControls(1200);
    }

    private void OnToggleFavoriteClick(object? sender, RoutedEventArgs e)
    {
        var p = _getPhoto?.Invoke(_index);
        if (p is null) return;
        FavoriteChanged?.Invoke(p, !p.IsFavorite);
    }

    private void OnPathPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed) return;
        var p = _getPhoto?.Invoke(_index);
        if (p is not null)
        {
            OpenPhotoContextMenu(p, ValPath);
            e.Handled = true;
        }
    }

    private void OpenPhotoContextMenu(PhotoItem photo) => OpenPhotoContextMenu(photo, Canvas);

    private void OpenPhotoContextMenu(PhotoItem photo, Control target)
    {
        var menu = new ContextMenu();
        var reveal = new MenuItem { Header = "在资源管理器中打开" };
        reveal.Click += (_, _) => WinShellService.ShowInExplorer(photo.Path);

        var openSys = new MenuItem { Header = "用系统图片浏览器打开" };
        openSys.Click += (_, _) => WinShellService.OpenPath(photo.Path);

        var copyImg = new MenuItem { Header = "复制图片" };
        copyImg.Click += (_, _) => _ = CopyPhotoAsync(photo);

        var copyPath = new MenuItem { Header = "复制文件路径" };
        copyPath.Click += (_, _) =>
        {
            WinShellService.CopyText(photo.Path);
            ShowToast("已复制文件路径");
        };

        menu.Items.Add(reveal);
        menu.Items.Add(openSys);
        menu.Items.Add(new Separator());
        menu.Items.Add(copyImg);
        menu.Items.Add(copyPath);
        menu.Open(target);
    }

    private async Task CopyPhotoAsync(PhotoItem photo)
    {
        if (_services is null) return;
        var ok = await Task.Run(() =>
        {
            var decoded = _services.Decoder.Decode(photo.Path);
            if (decoded is null) return false;
            using (decoded.Bitmap) return WinShellService.CopyBitmap(decoded.Bitmap);
        });
        ShowToast(ok ? "已复制图片到剪贴板" : "复制图片失败");
    }
}
