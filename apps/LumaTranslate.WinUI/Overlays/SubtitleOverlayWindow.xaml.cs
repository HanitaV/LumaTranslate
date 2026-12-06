using LumaTranslate_WinUI.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace LumaTranslate_WinUI.Overlays;

public sealed partial class TransparentWindowBackdrop : SystemBackdrop
{
    private static Windows.UI.Composition.Compositor? s_sysCompositor;
    private Windows.UI.Composition.CompositionColorBrush? _transparentBrush;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        s_sysCompositor ??= new Windows.UI.Composition.Compositor();
        _transparentBrush ??= s_sysCompositor.CreateColorBrush(Color.FromArgb(0, 0, 0, 0));
        connectedTarget.SystemBackdrop = _transparentBrush;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        disconnectedTarget.SystemBackdrop = null;
        _transparentBrush?.Dispose();
        _transparentBrush = null;
        base.OnTargetDisconnected(disconnectedTarget);
    }
}

public sealed partial class SubtitleOverlayWindow : Window
{
    private static readonly string[] ThemeCycleOrder =
    [
        "classic_dark",
        "transparent_clean",
        "anime_cute",
        "cyber_neon",
        "cinema_gold",
    ];

    private readonly nint _hwnd;
    private OverlaySettingsDto _lastSettings = new();
    private bool _lockedClickThrough;
    private bool _captureExcluded;
    private bool _isApplyingSettings;
    private bool _isPointerHovering;
    private string _currentTheme = "classic_dark";
    private string _lastOriginalText = string.Empty;

    private bool _isDraggingMove;
    private string? _activeResizeTag;
    private FrameworkElement? _capturedResizeElement;
    private Win32WindowInterop.POINT _dragStartCursor;
    private PointInt32 _dragStartPos;
    private SizeInt32 _dragStartSize;

    public ulong HwndValue => (ulong)_hwnd;
    public bool IsCaptureExcluded => _captureExcluded;

    public event Action<int, int, uint, uint>? BoundsChangedByUser;
    public event Action? LockRequestedByUser;
    public event Action? BorderToggleRequestedByUser;
    public event Action<string>? ThemeCycleRequestedByUser;

    public SubtitleOverlayWindow()
    {
        InitializeComponent();
        SystemBackdrop = new TransparentWindowBackdrop();

        _hwnd = WindowNative.GetWindowHandle(this);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(true, false);
        }
        AppWindow.Changed += OnAppWindowChanged;

        _captureExcluded = Win32WindowInterop.TryExcludeFromCapture(_hwnd);
        Win32WindowInterop.ConfigureSubtitleOverlayStyles(_hwnd, clickThrough: false, opacity: 0.95);
    }

    public void ApplySettings(OverlaySettingsDto settings)
    {
        _isApplyingSettings = true;
        try
        {
            _lastSettings = settings.Clone();
            _lockedClickThrough = settings.LockedClickThrough;
            if (_lockedClickThrough)
            {
                _isPointerHovering = false;
            }
            _currentTheme = string.IsNullOrWhiteSpace(settings.Theme) ? "classic_dark" : settings.Theme.Trim().ToLowerInvariant();

            double fontSize = Math.Clamp(settings.FontSize, 14.0, 56.0);
            VietnameseSubtitleText.FontSize = fontSize;
            OutlineTopLeft.FontSize = fontSize;
            OutlineBottomRight.FontSize = fontSize;
            OutlineTopRight.FontSize = fontSize;
            OutlineBottomLeft.FontSize = fontSize;
            OriginalSubtitleText.FontSize = Math.Clamp(Math.Round(fontSize * 0.66), 12.0, 32.0);

            ToggleBorderInlineBtn.Content = settings.ShowBorder ? "🖼️ Ẩn khung rìa" : "🖼️ Hiện khung rìa";
            RefreshOriginalBadgeVisibility();

            OuterHitSurface.Background = new SolidColorBrush(
                _lockedClickThrough ? Color.FromArgb(0x00, 0, 0, 0) : Color.FromArgb(0x02, 0, 0, 0));

            RefreshInteractiveChromeAndTheme();

            int targetW = (int)Math.Clamp(settings.Width, 260u, 3840u);
            int targetH = (int)Math.Clamp(settings.Height, 68u, 900u);
            PointInt32 curPos = AppWindow.Position;
            SizeInt32 curSize = AppWindow.Size;
            if (curPos.X != settings.X || curPos.Y != settings.Y || curSize.Width != targetW || curSize.Height != targetH)
            {
                AppWindow.MoveAndResize(new RectInt32(settings.X, settings.Y, targetW, targetH));
            }

            _captureExcluded = Win32WindowInterop.TryExcludeFromCapture(_hwnd);
            Win32WindowInterop.ConfigureSubtitleOverlayStyles(
                _hwnd,
                clickThrough: _lockedClickThrough,
                opacity: Math.Clamp(settings.Opacity, 0.35, 1.0));
        }
        finally
        {
            _isApplyingSettings = false;
        }
    }

    private void RefreshInteractiveChromeAndTheme()
    {
        bool showEditChrome = !_lockedClickThrough
            && (_isPointerHovering || _isDraggingMove || !string.IsNullOrEmpty(_activeResizeTag));

        DragToolbar.Visibility = _lockedClickThrough ? Visibility.Collapsed : Visibility.Visible;
        DragToolbar.Opacity = showEditChrome ? 1.0 : 0.0;
        DragToolbar.IsHitTestVisible = showEditChrome;

        ResizeHandlesLayer.Visibility = _lockedClickThrough ? Visibility.Collapsed : Visibility.Visible;
        ResizeHandlesLayer.Opacity = showEditChrome ? 1.0 : 0.0;
        ResizeHandlesLayer.IsHitTestVisible = !_lockedClickThrough;

        ApplyVisualTheme(_lastSettings, showEditChrome);
    }

    private void ApplyVisualTheme(OverlaySettingsDto settings, bool showEditChrome)
    {
        double bgOpacity = Math.Clamp(settings.BackgroundOpacity, 0.0, 1.0);
        byte bgAlpha = (byte)Math.Clamp(Math.Round(bgOpacity * 255.0), 0.0, 255.0);
        bool showBorder = settings.ShowBorder;

        Color textColor = ResolveTextColor(settings.TextColor, _currentTheme);
        VietnameseSubtitleText.Foreground = new SolidColorBrush(textColor);

        switch (_currentTheme)
        {
            case "transparent_clean":
                OverlayRoot.Background = new SolidColorBrush(
                    showEditChrome ? Color.FromArgb(0x22, 0x0F, 0x17, 0x2A) : Color.FromArgb(0x00, 0, 0, 0));
                OverlayRoot.BorderBrush = new SolidColorBrush(
                    showEditChrome ? Color.FromArgb(0xAA, 0x38, 0xBD, 0xF8) : Color.FromArgb(0x00, 0, 0, 0));
                OverlayRoot.BorderThickness = showEditChrome ? new Thickness(1.5) : new Thickness(0);
                OverlayRoot.CornerRadius = new CornerRadius(12);
                DecorAccentsLayer.Visibility = Visibility.Collapsed;
                SetOutlineColor(Color.FromArgb(0xF4, 0x05, 0x07, 0x0B));
                break;

            case "anime_cute":
                byte animeAlpha = bgAlpha == 0 ? (byte)0x00 : Math.Max(bgAlpha, (byte)0x78);
                OverlayRoot.Background = new SolidColorBrush(Color.FromArgb(animeAlpha, 0x2A, 0x16, 0x30));
                OverlayRoot.BorderBrush = new SolidColorBrush(
                    showBorder
                        ? Color.FromArgb(0xEE, 0xF4, 0x72, 0xB6)
                        : (showEditChrome ? Color.FromArgb(0x99, 0x38, 0xBD, 0xF8) : Color.FromArgb(0x00, 0, 0, 0)));
                OverlayRoot.BorderThickness = showBorder
                    ? new Thickness(2.5)
                    : (showEditChrome ? new Thickness(1.5) : new Thickness(0));
                OverlayRoot.CornerRadius = new CornerRadius(20);
                DecorAccentsLayer.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                DecorLeftBadge.Background = new SolidColorBrush(Color.FromArgb(0xE6, 0xEC, 0x48, 0x99));
                DecorLeftBadgeText.Text = "🌸 Vietsub ✦";
                DecorRightSparkle.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xF9, 0xA8, 0xD4));
                DecorRightSparkle.Text = "✧ ♡ ✧";
                DecorBottomCorner.Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xF9, 0xA8, 0xD4));
                DecorBottomCorner.Text = "✦ ── ❀";
                SetOutlineColor(Color.FromArgb(0xE0, 0x23, 0x09, 0x26));
                break;

            case "cyber_neon":
                byte cyberAlpha = bgAlpha == 0 ? (byte)0x00 : Math.Max(bgAlpha, (byte)0x70);
                OverlayRoot.Background = new SolidColorBrush(Color.FromArgb(cyberAlpha, 0x09, 0x11, 0x22));
                OverlayRoot.BorderBrush = new SolidColorBrush(
                    showBorder
                        ? Color.FromArgb(0xF0, 0x22, 0xD3, 0xEE)
                        : (showEditChrome ? Color.FromArgb(0x99, 0x38, 0xBD, 0xF8) : Color.FromArgb(0x00, 0, 0, 0)));
                OverlayRoot.BorderThickness = showBorder
                    ? new Thickness(2)
                    : (showEditChrome ? new Thickness(1.5) : new Thickness(0));
                OverlayRoot.CornerRadius = new CornerRadius(8);
                DecorAccentsLayer.Visibility = showBorder ? Visibility.Visible : Visibility.Collapsed;
                DecorLeftBadge.Background = new SolidColorBrush(Color.FromArgb(0xDD, 0x02, 0x84, 0xC7));
                DecorLeftBadgeText.Text = "⚡ LIVE SUB";
                DecorRightSparkle.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x67, 0xE8, 0xF9));
                DecorRightSparkle.Text = "◈ ── ◈";
                DecorBottomCorner.Foreground = new SolidColorBrush(Color.FromArgb(0xBB, 0x38, 0xBD, 0xF8));
                DecorBottomCorner.Text = "◢◤";
                SetOutlineColor(Color.FromArgb(0xEB, 0x02, 0x06, 0x17));
                break;

            case "cinema_gold":
                OverlayRoot.Background = new SolidColorBrush(Color.FromArgb((byte)(bgAlpha * 0.55), 0x0A, 0x0A, 0x0C));
                OverlayRoot.BorderBrush = new SolidColorBrush(
                    showEditChrome
                        ? Color.FromArgb(0xBB, 0xFA, 0xCC, 0x15)
                        : (showBorder ? Color.FromArgb(0x55, 0xFA, 0xCC, 0x15) : Color.FromArgb(0x00, 0, 0, 0)));
                OverlayRoot.BorderThickness = (showBorder || showEditChrome) ? new Thickness(1.2) : new Thickness(0);
                OverlayRoot.CornerRadius = new CornerRadius(10);
                DecorAccentsLayer.Visibility = Visibility.Collapsed;
                SetOutlineColor(Color.FromArgb(0xF5, 0x00, 0x00, 0x00));
                break;

            default: // classic_dark
                OverlayRoot.Background = new SolidColorBrush(Color.FromArgb(bgAlpha, 0x14, 0x18, 0x21));
                OverlayRoot.BorderBrush = new SolidColorBrush(
                    showEditChrome
                        ? Color.FromArgb(0xDD, 0x38, 0xBD, 0xF8)
                        : (showBorder ? Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x00, 0, 0, 0)));
                OverlayRoot.BorderThickness = showEditChrome
                    ? new Thickness(1.5)
                    : (showBorder ? new Thickness(1) : new Thickness(0));
                OverlayRoot.CornerRadius = new CornerRadius(12);
                DecorAccentsLayer.Visibility = Visibility.Collapsed;
                SetOutlineColor(Color.FromArgb(0xE8, 0x05, 0x07, 0x0B));
                break;
        }
    }

    private static Color ResolveTextColor(string? colorId, string theme)
    {
        string key = (colorId ?? string.Empty).Trim().ToLowerInvariant();
        return key switch
        {
            "warm_gold" => Color.FromArgb(0xFF, 0xFD, 0xE0, 0x47),
            "sakura_pink" => Color.FromArgb(0xFF, 0xFD, 0xE7, 0xF3),
            "mint_cyan" => Color.FromArgb(0xFF, 0xA5, 0xF3, 0xFC),
            "white" => theme == "cinema_gold"
                ? Color.FromArgb(0xFF, 0xFD, 0xE0, 0x47)
                : Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC),
            _ => Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC),
        };
    }

    private void SetOutlineColor(Color outline)
    {
        var brush = new SolidColorBrush(outline);
        OutlineTopLeft.Foreground = brush;
        OutlineBottomRight.Foreground = brush;
        OutlineTopRight.Foreground = brush;
        OutlineBottomLeft.Foreground = brush;
    }

    public void ShowWithoutStealingFocus()
    {
        Win32WindowInterop.ShowWindow(_hwnd, Win32WindowInterop.SW_SHOWNOACTIVATE);
        Win32WindowInterop.SetWindowPos(
            _hwnd,
            Win32WindowInterop.HWND_TOPMOST,
            0,
            0,
            0,
            0,
            Win32WindowInterop.SWP_NOMOVE
            | Win32WindowInterop.SWP_NOSIZE
            | Win32WindowInterop.SWP_NOACTIVATE
            | Win32WindowInterop.SWP_SHOWWINDOW);
    }

    public void HideOverlay()
    {
        Win32WindowInterop.ShowWindow(_hwnd, Win32WindowInterop.SW_HIDE);
    }

    public void UpdateSubtitleText(string vietnameseText, string? originalText = null)
    {
        string value = string.IsNullOrWhiteSpace(vietnameseText) ? string.Empty : vietnameseText;
        VietnameseSubtitleText.Text = value;
        OutlineTopLeft.Text = value;
        OutlineBottomRight.Text = value;
        OutlineTopRight.Text = value;
        OutlineBottomLeft.Text = value;

        if (originalText is not null)
        {
            _lastOriginalText = originalText.Trim();
            OriginalSubtitleText.Text = _lastOriginalText;
        }
        RefreshOriginalBadgeVisibility();
    }

    private void RefreshOriginalBadgeVisibility()
    {
        bool showOrig = _lastSettings.ShowOriginalText && !string.IsNullOrWhiteSpace(_lastOriginalText);
        OriginalSubtitleBadge.Visibility = showOrig ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleBorderInlineBtn_Click(object sender, RoutedEventArgs e)
    {
        BorderToggleRequestedByUser?.Invoke();
    }

    private void CycleThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        int idx = Array.IndexOf(ThemeCycleOrder, _currentTheme);
        string next = ThemeCycleOrder[(idx + 1) % ThemeCycleOrder.Length];
        ThemeCycleRequestedByUser?.Invoke(next);
    }

    private void LockOverlayBtn_Click(object sender, RoutedEventArgs e)
    {
        LockRequestedByUser?.Invoke();
    }

    private void OuterHitSurface_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_lockedClickThrough)
        {
            _isPointerHovering = true;
            RefreshInteractiveChromeAndTheme();
        }
    }

    private void OuterHitSurface_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_lockedClickThrough)
        {
            _isPointerHovering = false;
            RefreshInteractiveChromeAndTheme();
        }
    }

    private void OverlayRoot_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_lockedClickThrough || !string.IsNullOrEmpty(_activeResizeTag))
        {
            return;
        }
        if (!e.GetCurrentPoint(OuterHitSurface).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (!Win32WindowInterop.GetCursorPos(out _dragStartCursor))
        {
            return;
        }
        _dragStartPos = AppWindow.Position;
        _isDraggingMove = true;
        OuterHitSurface.CapturePointer(e.Pointer);
        RefreshInteractiveChromeAndTheme();
        e.Handled = true;
    }

    private void OverlayRoot_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingMove || _lockedClickThrough)
        {
            return;
        }
        if (!Win32WindowInterop.GetCursorPos(out var cur))
        {
            return;
        }
        int newX = _dragStartPos.X + (cur.X - _dragStartCursor.X);
        int newY = _dragStartPos.Y + (cur.Y - _dragStartCursor.Y);
        AppWindow.Move(new PointInt32(newX, newY));
        e.Handled = true;
    }

    private void OverlayRoot_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingMove)
        {
            return;
        }
        _isDraggingMove = false;
        OuterHitSurface.ReleasePointerCapture(e.Pointer);
        RefreshInteractiveChromeAndTheme();
        NotifyCurrentBounds();
        e.Handled = true;
    }

    private void ResizeHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_lockedClickThrough || sender is not FrameworkElement handle || handle.Tag is not string dirTag)
        {
            return;
        }
        if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (!Win32WindowInterop.GetCursorPos(out _dragStartCursor))
        {
            return;
        }
        _dragStartPos = AppWindow.Position;
        _dragStartSize = AppWindow.Size;
        _activeResizeTag = dirTag;
        _capturedResizeElement = handle;
        handle.CapturePointer(e.Pointer);
        RefreshInteractiveChromeAndTheme();
        e.Handled = true;
    }

    private void ResizeHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_activeResizeTag) || _lockedClickThrough)
        {
            return;
        }
        if (!Win32WindowInterop.GetCursorPos(out var cur))
        {
            return;
        }

        int dx = cur.X - _dragStartCursor.X;
        int dy = cur.Y - _dragStartCursor.Y;

        int right = _dragStartPos.X + _dragStartSize.Width;
        int bottom = _dragStartPos.Y + _dragStartSize.Height;

        int newX = _dragStartPos.X;
        int newY = _dragStartPos.Y;
        int newW = _dragStartSize.Width;
        int newH = _dragStartSize.Height;

        if (_activeResizeTag.Contains('W'))
        {
            newW = Math.Clamp(_dragStartSize.Width - dx, 260, 3840);
            newX = right - newW;
        }
        else if (_activeResizeTag.Contains('E'))
        {
            newW = Math.Clamp(_dragStartSize.Width + dx, 260, 3840);
        }

        if (_activeResizeTag.Contains('N'))
        {
            newH = Math.Clamp(_dragStartSize.Height - dy, 68, 900);
            newY = bottom - newH;
        }
        else if (_activeResizeTag.Contains('S'))
        {
            newH = Math.Clamp(_dragStartSize.Height + dy, 68, 900);
        }

        AppWindow.MoveAndResize(new RectInt32(newX, newY, newW, newH));
        e.Handled = true;
    }

    private void ResizeHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_activeResizeTag))
        {
            return;
        }
        _activeResizeTag = null;
        _capturedResizeElement?.ReleasePointerCapture(e.Pointer);
        _capturedResizeElement = null;
        RefreshInteractiveChromeAndTheme();
        NotifyCurrentBounds();
        e.Handled = true;
    }

    private void NotifyCurrentBounds()
    {
        PointInt32 pos = AppWindow.Position;
        SizeInt32 sz = AppWindow.Size;
        BoundsChangedByUser?.Invoke(
            pos.X,
            pos.Y,
            (uint)Math.Max(sz.Width, 260),
            (uint)Math.Max(sz.Height, 68));
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_isApplyingSettings && !_lockedClickThrough && (args.DidPositionChange || args.DidSizeChange))
        {
            NotifyCurrentBounds();
        }
    }
}
