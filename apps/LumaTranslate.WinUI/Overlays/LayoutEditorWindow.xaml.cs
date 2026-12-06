using LumaTranslate_WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace LumaTranslate_WinUI.Overlays;

public sealed record LayoutEditorResult(
    bool Saved,
    List<CaptureRegionDto> Regions,
    List<string> DeletedRegionIds,
    OverlaySettingsDto Overlay);

public sealed partial class LayoutEditorWindow : Window
{
    private static readonly (string Code, string ShortLabel)[] LanguageCycle =
    [
        ("auto", "🌐 Tự động"),
        ("en", "🇬🇧 Anh"),
        ("ja", "🇯🇵 Nhật"),
        ("zh", "🇨🇳 Trung"),
        ("ko", "🇰🇷 Hàn"),
    ];

    private static readonly (string Id, string ShortLabel)[] ThemeCycle =
    [
        ("classic_dark", "Cổ điển"),
        ("transparent_clean", "Trong suốt"),
        ("anime_cute", "Anime 🌸"),
        ("cyber_neon", "Neon ⚡"),
        ("cinema_gold", "Điện ảnh 🎬"),
    ];

    private static readonly string[] HandleDirections = ["NW", "N", "NE", "E", "SE", "S", "SW", "W"];

    private readonly nint _hwnd;
    private readonly int _virtualX;
    private readonly int _virtualY;
    private readonly int _virtualW;
    private readonly int _virtualH;
    private readonly List<MonitorInfoDto> _monitors;
    private readonly List<CaptureRegionDto> _workingRegions;
    private readonly List<string> _deletedRegionIds = [];
    private readonly OverlaySettingsDto _workingOverlay;
    private readonly TaskCompletionSource<LayoutEditorResult> _tcs = new();

    private readonly Dictionary<string, Grid> _regionVisuals = [];
    private Grid? _overlayVisual;
    private TextBlock? _overlayTitleBadge;
    private TextBlock? _overlayPreviewText;
    private Button? _overlayThemeBtn;
    private Button? _overlayBorderBtn;
    private Border? _overlayInnerCard;

    private bool _drawingNewRegion;
    private Point _drawStartDip;
    private bool _populated;

    public LayoutEditorWindow(
        IEnumerable<CaptureRegionDto> existingRegions,
        OverlaySettingsDto currentOverlay,
        IEnumerable<MonitorInfoDto> monitors)
    {
        InitializeComponent();
        SystemBackdrop = new TransparentWindowBackdrop();

        _monitors = [.. monitors];
        _workingRegions = [.. existingRegions.Select(CloneRegion)];
        _workingOverlay = currentOverlay.Clone();

        _hwnd = WindowNative.GetWindowHandle(this);
        (_virtualX, _virtualY, _virtualW, _virtualH) = Win32WindowInterop.GetVirtualScreenBounds();

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(true, false);
        }

        nint style = Win32WindowInterop.GetWindowLongPtr(_hwnd, Win32WindowInterop.GWL_STYLE);
        style &= ~(Win32WindowInterop.WS_CAPTION | Win32WindowInterop.WS_THICKFRAME | Win32WindowInterop.WS_SYSMENU);
        style |= Win32WindowInterop.WS_POPUP;
        Win32WindowInterop.SetWindowLongPtr(_hwnd, Win32WindowInterop.GWL_STYLE, style);

        nint exStyle = Win32WindowInterop.GetWindowLongPtr(_hwnd, Win32WindowInterop.GWL_EXSTYLE);
        exStyle |= Win32WindowInterop.WS_EX_TOPMOST | Win32WindowInterop.WS_EX_TOOLWINDOW | Win32WindowInterop.WS_EX_LAYERED;
        Win32WindowInterop.SetWindowLongPtr(_hwnd, Win32WindowInterop.GWL_EXSTYLE, exStyle);
        Win32WindowInterop.SetLayeredWindowAttributes(_hwnd, 0, 255, Win32WindowInterop.LWA_ALPHA);
        Win32WindowInterop.EnablePerPixelTransparentWindow(_hwnd);
        Win32WindowInterop.TryExcludeFromCapture(_hwnd);

        AppWindow.MoveAndResize(new RectInt32(_virtualX, _virtualY, _virtualW, _virtualH));
        Closed += (_, _) =>
        {
            _tcs.TrySetResult(new LayoutEditorResult(false, [], [], currentOverlay.Clone()));
        };
    }

    public Task<LayoutEditorResult> EditLayoutAsync()
    {
        Activate();
        RootGrid.Focus(FocusState.Programmatic);
        return _tcs.Task;
    }

    private double DpiScale
    {
        get
        {
            double? xamlScale = RootGrid.XamlRoot?.RasterizationScale;
            if (xamlScale is double s && s > 0.1)
            {
                return s;
            }
            double winScale = Win32WindowInterop.GetDpiForWindow(_hwnd) / 96.0;
            return winScale > 0.1 ? winScale : 1.0;
        }
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (_populated)
        {
            return;
        }
        _populated = true;

        foreach (CaptureRegionDto region in _workingRegions)
        {
            AddOrUpdateRegionVisual(region);
        }

        BuildOverlayVisual();
        RefreshTopBarSummary();
        RootGrid.Focus(FocusState.Programmatic);
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Escape or VirtualKey.Enter)
        {
            CompleteAndClose(saved: true);
            e.Handled = true;
        }
    }

    private void CompleteAndClose(bool saved)
    {
        _tcs.TrySetResult(new LayoutEditorResult(
            saved,
            _workingRegions.Select(CloneRegion).ToList(),
            [.. _deletedRegionIds],
            _workingOverlay.Clone()));
        Close();
    }

    private void SaveAndCloseBtn_Click(object sender, RoutedEventArgs e) => CompleteAndClose(saved: true);

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => CompleteAndClose(saved: false);

    private void AddDefaultRegionBtn_Click(object sender, RoutedEventArgs e)
    {
        MonitorInfoDto? primary = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();
        int monX = primary?.X ?? 0;
        int monY = primary?.Y ?? 0;
        int monW = (int)(primary?.Width ?? 1920);
        int monH = (int)(primary?.Height ?? 1080);

        int w = Math.Clamp((int)(monW * 0.48), 320, 1400);
        int h = Math.Clamp((int)(monH * 0.14), 90, 320);
        int offset = (_workingRegions.Count % 4) * 32;
        int x = monX + (monW - w) / 2 + offset;
        int y = monY + (int)(monH * 0.52) + offset;

        CreateNewRegionFromPhysical(new RectInt32(x, y, w, h));
    }

    private void ResetOverlayCenterBtn_Click(object sender, RoutedEventArgs e)
    {
        MonitorInfoDto? primary = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();
        int monX = primary?.X ?? 0;
        int monY = primary?.Y ?? 0;
        int monW = (int)(primary?.Width ?? 1920);
        int monH = (int)(primary?.Height ?? 1080);

        uint width = (uint)Math.Clamp((int)(monW * 0.62), 480, 1500);
        uint height = Math.Max(_workingOverlay.Height, 130u);
        _workingOverlay.Width = width;
        _workingOverlay.Height = height;
        _workingOverlay.X = monX + (monW - (int)width) / 2;
        _workingOverlay.Y = monY + monH - (int)height - 96;

        SyncOverlayVisualPositionAndStyle();
        RefreshTopBarSummary();
    }

    private void EditorToggleBorderBtn_Click(object sender, RoutedEventArgs e)
    {
        _workingOverlay.ShowBorder = !_workingOverlay.ShowBorder;
        SyncOverlayVisualPositionAndStyle();
        RefreshTopBarSummary();
    }

    private void RefreshTopBarSummary()
    {
        EditorToggleBorderBtn.Content = _workingOverlay.ShowBorder
            ? "🖼️ Ẩn khung rìa Vietsub"
            : "🖼️ Hiện khung rìa Vietsub";
        EditorStatusSummaryText.Text =
            $"Đang hiển thị {_workingRegions.Count} chỗ đọc OCR & 1 ô hiện dịch Vietsub • Kéo giữa ô để di chuyển • Kéo 8 chấm góc/cạnh để đổi cỡ • Kéo vùng trống để vẽ thêm chỗ đọc";
    }

    // -------------------------------------------------------------------------
    // Empty Canvas Rubberband Drawing -> Creates New OCR Region Immediately
    // -------------------------------------------------------------------------

    private void EditorCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.OriginalSource is not Canvas sourceCanvas || sourceCanvas != EditorCanvas)
        {
            return;
        }
        PointerPoint pt = e.GetCurrentPoint(EditorCanvas);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            return;
        }

        _drawingNewRegion = true;
        _drawStartDip = pt.Position;
        EditorCanvas.CapturePointer(e.Pointer);

        Canvas.SetLeft(NewRegionRubberband, _drawStartDip.X);
        Canvas.SetTop(NewRegionRubberband, _drawStartDip.Y);
        NewRegionRubberband.Width = 1;
        NewRegionRubberband.Height = 1;
        NewRegionRubberband.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void EditorCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_drawingNewRegion)
        {
            return;
        }

        Point cur = e.GetCurrentPoint(EditorCanvas).Position;
        double left = Math.Min(_drawStartDip.X, cur.X);
        double top = Math.Min(_drawStartDip.Y, cur.Y);
        double width = Math.Max(Math.Abs(cur.X - _drawStartDip.X), 1.0);
        double height = Math.Max(Math.Abs(cur.Y - _drawStartDip.Y), 1.0);

        Canvas.SetLeft(NewRegionRubberband, left);
        Canvas.SetTop(NewRegionRubberband, top);
        NewRegionRubberband.Width = width;
        NewRegionRubberband.Height = height;

        RectInt32 phys = DipToPhysical(left, top, width, height);
        RubberbandSizeText.Text = $"➕ Chỗ đọc mới: {phys.Width} × {phys.Height} px";
        e.Handled = true;
    }

    private void EditorCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_drawingNewRegion)
        {
            return;
        }

        _drawingNewRegion = false;
        EditorCanvas.ReleasePointerCapture(e.Pointer);
        NewRegionRubberband.Visibility = Visibility.Collapsed;

        Point cur = e.GetCurrentPoint(EditorCanvas).Position;
        double left = Math.Min(_drawStartDip.X, cur.X);
        double top = Math.Min(_drawStartDip.Y, cur.Y);
        double width = Math.Abs(cur.X - _drawStartDip.X);
        double height = Math.Abs(cur.Y - _drawStartDip.Y);

        RectInt32 phys = DipToPhysical(left, top, width, height);
        if (phys.Width >= 40 && phys.Height >= 28)
        {
            CreateNewRegionFromPhysical(phys);
        }
        e.Handled = true;
    }

    private void CreateNewRegionFromPhysical(RectInt32 phys)
    {
        MonitorInfoDto? mon = FindContainingMonitor(phys.X + phys.Width / 2, phys.Y + phys.Height / 2);
        var region = new CaptureRegionDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = $"Vùng {_workingRegions.Count + 1}",
            MonitorId = mon?.Id ?? string.Empty,
            X = phys.X,
            Y = phys.Y,
            Width = (uint)Math.Max(phys.Width, 40),
            Height = (uint)Math.Max(phys.Height, 28),
            DpiScale = mon?.DpiScale ?? DpiScale,
            SourceLanguage = "auto",
            Enabled = true,
        };
        _workingRegions.Add(region);
        AddOrUpdateRegionVisual(region);
        RefreshTopBarSummary();
    }

    // -------------------------------------------------------------------------
    // OCR Region Interactive Box Builder
    // -------------------------------------------------------------------------

    private void AddOrUpdateRegionVisual(CaptureRegionDto region)
    {
        if (_regionVisuals.TryGetValue(region.Id, out Grid? existing))
        {
            EditorCanvas.Children.Remove(existing);
            _regionVisuals.Remove(region.Id);
        }

        var root = new Grid
        {
            MinWidth = 60,
            MinHeight = 36,
        };

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x38, 0x06, 0x5F, 0x46)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x10, 0xB9, 0x81)),
            BorderThickness = new Thickness(2.5),
            CornerRadius = new CornerRadius(8),
        };

        var contentGrid = new Grid();
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEA, 0x06, 0x4E, 0x3B)),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Padding = new Thickness(8, 4, 6, 4),
        };

        var headerColumns = new Grid { ColumnSpacing = 6 };
        headerColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xEC, 0xFD, 0xF5)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = FormatRegionHeader(region),
        };
        Grid.SetColumn(titleText, 0);

        var langBtn = new Button
        {
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 11,
            Content = GetLangShortLabel(region.SourceLanguage),
        };
        ToolTipService.SetToolTip(langBtn, "Bấm để đổi ngôn ngữ nguồn của vùng đọc này (Tự động / Anh / Nhật / Trung / Hàn)");
        langBtn.Click += (_, _) =>
        {
            int curIdx = Array.FindIndex(LanguageCycle, x => string.Equals(x.Code, region.SourceLanguage, StringComparison.OrdinalIgnoreCase));
            var next = LanguageCycle[(curIdx + 1) % LanguageCycle.Length];
            region.SourceLanguage = next.Code;
            langBtn.Content = next.ShortLabel;
        };
        Grid.SetColumn(langBtn, 1);

        var deleteBtn = new Button
        {
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 11,
            Content = "🗑️ Xóa",
        };
        ToolTipService.SetToolTip(deleteBtn, "Xóa vùng đọc OCR này");
        deleteBtn.Click += (_, _) =>
        {
            _workingRegions.Remove(region);
            _deletedRegionIds.Add(region.Id);
            if (_regionVisuals.TryGetValue(region.Id, out Grid? vis))
            {
                EditorCanvas.Children.Remove(vis);
                _regionVisuals.Remove(region.Id);
            }
            RefreshTopBarSummary();
        };
        Grid.SetColumn(deleteBtn, 2);

        headerColumns.Children.Add(titleText);
        headerColumns.Children.Add(langBtn);
        headerColumns.Children.Add(deleteBtn);
        headerBar.Child = headerColumns;

        var centerHint = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 2, 8, 4),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(0xDD, 0xD1, 0xFA, 0xE5)),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.WrapWholeWords,
            IsHitTestVisible = false,
            Text = "📖 Kéo ở đây để di chuyển Chỗ đọc chữ • Kéo 8 chấm xanh để co giãn",
        };
        Grid.SetRow(centerHint, 1);

        contentGrid.Children.Add(headerBar);
        contentGrid.Children.Add(centerHint);
        card.Child = contentGrid;
        root.Children.Add(card);

        AttachMoveAnd8WayResize(
            root,
            card,
            handleAccent: Color.FromArgb(0xFF, 0x10, 0xB9, 0x81),
            minDipW: 48,
            minDipH: 32,
            onBoundsUpdated: (left, top, width, height) =>
            {
                RectInt32 phys = DipToPhysical(left, top, width, height);
                MonitorInfoDto? mon = FindContainingMonitor(phys.X + phys.Width / 2, phys.Y + phys.Height / 2);
                region.X = phys.X;
                region.Y = phys.Y;
                region.Width = (uint)Math.Max(phys.Width, 32);
                region.Height = (uint)Math.Max(phys.Height, 24);
                if (mon is not null)
                {
                    region.MonitorId = mon.Id;
                    region.DpiScale = mon.DpiScale;
                }
                titleText.Text = FormatRegionHeader(region);
            });

        PositionElementFromPhysical(root, region.X, region.Y, (int)region.Width, (int)region.Height);
        _regionVisuals[region.Id] = root;
        EditorCanvas.Children.Add(root);
    }

    private static string FormatRegionHeader(CaptureRegionDto r) =>
        $"📖 CHỖ ĐỌC: {r.Name} ({r.Width}×{r.Height} px)";

    private static string GetLangShortLabel(string? lang)
    {
        foreach (var item in LanguageCycle)
        {
            if (string.Equals(item.Code, lang, StringComparison.OrdinalIgnoreCase))
            {
                return item.ShortLabel;
            }
        }
        return LanguageCycle[0].ShortLabel;
    }

    // -------------------------------------------------------------------------
    // Vietsub Overlay Interactive Box Builder
    // -------------------------------------------------------------------------

    private void BuildOverlayVisual()
    {
        if (_overlayVisual is not null)
        {
            EditorCanvas.Children.Remove(_overlayVisual);
        }

        var root = new Grid
        {
            MinWidth = 180,
            MinHeight = 56,
        };

        _overlayInnerCard = new Border
        {
            CornerRadius = new CornerRadius(12),
        };

        var contentGrid = new Grid();
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x3B, 0x07, 0x64)),
            CornerRadius = new CornerRadius(10, 10, 0, 0),
            Padding = new Thickness(10, 4, 6, 4),
        };

        var headerCols = new Grid { ColumnSpacing = 5 };
        headerCols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerCols.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerCols.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerCols.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerCols.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _overlayTitleBadge = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xFD, 0xF2, 0xF8)),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(_overlayTitleBadge, 0);

        var fontMinusBtn = new Button { Padding = new Thickness(7, 2, 7, 2), FontSize = 11, Content = "A-" };
        ToolTipService.SetToolTip(fontMinusBtn, "Giảm cỡ chữ phụ đề Vietsub");
        fontMinusBtn.Click += (_, _) =>
        {
            _workingOverlay.FontSize = Math.Clamp(_workingOverlay.FontSize - 2.0, 14.0, 56.0);
            SyncOverlayVisualPositionAndStyle(reposition: false);
        };
        Grid.SetColumn(fontMinusBtn, 1);

        var fontPlusBtn = new Button { Padding = new Thickness(7, 2, 7, 2), FontSize = 11, Content = "A+" };
        ToolTipService.SetToolTip(fontPlusBtn, "Tăng cỡ chữ phụ đề Vietsub");
        fontPlusBtn.Click += (_, _) =>
        {
            _workingOverlay.FontSize = Math.Clamp(_workingOverlay.FontSize + 2.0, 14.0, 56.0);
            SyncOverlayVisualPositionAndStyle(reposition: false);
        };
        Grid.SetColumn(fontPlusBtn, 2);

        _overlayThemeBtn = new Button { Padding = new Thickness(7, 2, 7, 2), FontSize = 11 };
        ToolTipService.SetToolTip(_overlayThemeBtn, "Đổi kiểu trang trí ô hiện bản dịch Vietsub");
        _overlayThemeBtn.Click += (_, _) =>
        {
            int idx = Array.FindIndex(ThemeCycle, t => string.Equals(t.Id, _workingOverlay.Theme, StringComparison.OrdinalIgnoreCase));
            var next = ThemeCycle[(idx + 1) % ThemeCycle.Length];
            _workingOverlay.Theme = next.Id;
            if (next.Id == "transparent_clean")
            {
                _workingOverlay.ShowBorder = false;
            }
            SyncOverlayVisualPositionAndStyle(reposition: false);
            RefreshTopBarSummary();
        };
        Grid.SetColumn(_overlayThemeBtn, 3);

        _overlayBorderBtn = new Button { Padding = new Thickness(7, 2, 7, 2), FontSize = 11 };
        ToolTipService.SetToolTip(_overlayBorderBtn, "Ẩn hoặc hiện khung rìa của ô phụ đề Vietsub");
        _overlayBorderBtn.Click += (_, _) =>
        {
            _workingOverlay.ShowBorder = !_workingOverlay.ShowBorder;
            SyncOverlayVisualPositionAndStyle(reposition: false);
            RefreshTopBarSummary();
        };
        Grid.SetColumn(_overlayBorderBtn, 4);

        headerCols.Children.Add(_overlayTitleBadge);
        headerCols.Children.Add(fontMinusBtn);
        headerCols.Children.Add(fontPlusBtn);
        headerCols.Children.Add(_overlayThemeBtn);
        headerCols.Children.Add(_overlayBorderBtn);
        headerBar.Child = headerCols;

        _overlayPreviewText = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 8, 16, 10),
            FontFamily = new FontFamily("Segoe UI Variable Display"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC)),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.WrapWholeWords,
            IsHitTestVisible = false,
            Text = "🎬 Ô hiện bản dịch Vietsub — Kéo để đổi vị trí hoặc kéo 8 cạnh/góc để co giãn!",
        };
        Grid.SetRow(_overlayPreviewText, 1);

        contentGrid.Children.Add(headerBar);
        contentGrid.Children.Add(_overlayPreviewText);
        _overlayInnerCard.Child = contentGrid;
        root.Children.Add(_overlayInnerCard);

        AttachMoveAnd8WayResize(
            root,
            _overlayInnerCard,
            handleAccent: Color.FromArgb(0xFF, 0xF4, 0x72, 0xB6),
            minDipW: 190,
            minDipH: 52,
            onBoundsUpdated: (left, top, width, height) =>
            {
                RectInt32 phys = DipToPhysical(left, top, width, height);
                _workingOverlay.X = phys.X;
                _workingOverlay.Y = phys.Y;
                _workingOverlay.Width = (uint)Math.Clamp(phys.Width, 260, 3840);
                _workingOverlay.Height = (uint)Math.Clamp(phys.Height, 68, 900);
                UpdateOverlayLabelsOnly();
            });

        _overlayVisual = root;
        EditorCanvas.Children.Add(root);
        SyncOverlayVisualPositionAndStyle(reposition: true);
    }

    private void SyncOverlayVisualPositionAndStyle(bool reposition = true)
    {
        if (_overlayVisual is null || _overlayInnerCard is null || _overlayPreviewText is null)
        {
            return;
        }

        if (reposition)
        {
            PositionElementFromPhysical(
                _overlayVisual,
                _workingOverlay.X,
                _workingOverlay.Y,
                (int)_workingOverlay.Width,
                (int)_workingOverlay.Height);
        }

        bool showBorder = _workingOverlay.ShowBorder;
        string theme = (_workingOverlay.Theme ?? "classic_dark").ToLowerInvariant();

        Color fill = theme switch
        {
            "transparent_clean" => Color.FromArgb(0x28, 0x1E, 0x29, 0x3B),
            "anime_cute" => Color.FromArgb(0xB8, 0x3B, 0x12, 0x3C),
            "cyber_neon" => Color.FromArgb(0xB8, 0x09, 0x18, 0x32),
            "cinema_gold" => Color.FromArgb(0xA8, 0x14, 0x12, 0x0A),
            _ => Color.FromArgb(0xB8, 0x14, 0x18, 0x24),
        };

        _overlayInnerCard.Background = new SolidColorBrush(fill);
        _overlayInnerCard.BorderBrush = new SolidColorBrush(
            showBorder
                ? Color.FromArgb(0xFF, 0xF4, 0x72, 0xB6)
                : Color.FromArgb(0x99, 0x94, 0xA3, 0xB8));
        _overlayInnerCard.BorderThickness = showBorder ? new Thickness(2.5) : new Thickness(1.2);
        _overlayPreviewText.FontSize = Math.Clamp(_workingOverlay.FontSize, 14.0, 56.0);

        UpdateOverlayLabelsOnly();
    }

    private void UpdateOverlayLabelsOnly()
    {
        if (_overlayTitleBadge is not null)
        {
            string borderState = _workingOverlay.ShowBorder ? "Có viền" : "Đã ẩn khung rìa";
            _overlayTitleBadge.Text =
                $"🎬 CHỖ HIỆN DỊCH VIETSUB ({_workingOverlay.Width}×{_workingOverlay.Height} px • Cỡ {_workingOverlay.FontSize:0} • {borderState})";
        }
        if (_overlayThemeBtn is not null)
        {
            string label = ThemeCycle.FirstOrDefault(
                t => string.Equals(t.Id, _workingOverlay.Theme, StringComparison.OrdinalIgnoreCase)).ShortLabel
                ?? "Cổ điển";
            _overlayThemeBtn.Content = $"🎨 {label}";
        }
        if (_overlayBorderBtn is not null)
        {
            _overlayBorderBtn.Content = _workingOverlay.ShowBorder ? "🖼️ Ẩn viền" : "🖼️ Hiện viền";
        }
    }

    // -------------------------------------------------------------------------
    // Shared Drag-Move + 8-Way Visual Resize Controller on EditorCanvas
    // -------------------------------------------------------------------------

    private void AttachMoveAnd8WayResize(
        Grid container,
        Border dragBody,
        Color handleAccent,
        double minDipW,
        double minDipH,
        Action<double, double, double, double> onBoundsUpdated)
    {
        bool moving = false;
        Point moveStartCanvasPt = default;
        double startLeft = 0, startTop = 0, startW = 0, startH = 0;

        dragBody.PointerPressed += (s, e) =>
        {
            if (e.OriginalSource is FrameworkElement fe && IsInsideButton(fe, dragBody))
            {
                return;
            }
            PointerPoint pt = e.GetCurrentPoint(EditorCanvas);
            if (!pt.Properties.IsLeftButtonPressed)
            {
                return;
            }
            moving = true;
            moveStartCanvasPt = pt.Position;
            startLeft = Canvas.GetLeft(container);
            startTop = Canvas.GetTop(container);
            startW = container.Width;
            startH = container.Height;
            dragBody.CapturePointer(e.Pointer);
            e.Handled = true;
        };

        dragBody.PointerMoved += (s, e) =>
        {
            if (!moving)
            {
                return;
            }
            Point cur = e.GetCurrentPoint(EditorCanvas).Position;
            double newLeft = startLeft + (cur.X - moveStartCanvasPt.X);
            double newTop = startTop + (cur.Y - moveStartCanvasPt.Y);
            Canvas.SetLeft(container, newLeft);
            Canvas.SetTop(container, newTop);
            onBoundsUpdated(newLeft, newTop, container.Width, container.Height);
            e.Handled = true;
        };

        PointerEventHandler stopMove = (s, e) =>
        {
            if (!moving)
            {
                return;
            }
            moving = false;
            dragBody.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        };
        dragBody.PointerReleased += stopMove;
        dragBody.PointerCanceled += stopMove;

        foreach (string dir in HandleDirections)
        {
            var handle = CreateHandleVisual(dir, handleAccent);
            bool resizing = false;

            handle.PointerPressed += (s, e) =>
            {
                PointerPoint pt = e.GetCurrentPoint(EditorCanvas);
                if (!pt.Properties.IsLeftButtonPressed)
                {
                    return;
                }
                resizing = true;
                moveStartCanvasPt = pt.Position;
                startLeft = Canvas.GetLeft(container);
                startTop = Canvas.GetTop(container);
                startW = container.Width;
                startH = container.Height;
                handle.CapturePointer(e.Pointer);
                e.Handled = true;
            };

            handle.PointerMoved += (s, e) =>
            {
                if (!resizing)
                {
                    return;
                }
                Point cur = e.GetCurrentPoint(EditorCanvas).Position;
                double dx = cur.X - moveStartCanvasPt.X;
                double dy = cur.Y - moveStartCanvasPt.Y;

                double right = startLeft + startW;
                double bottom = startTop + startH;

                double newLeft = startLeft;
                double newTop = startTop;
                double newW = startW;
                double newH = startH;

                if (dir.Contains('W'))
                {
                    newW = Math.Max(startW - dx, minDipW);
                    newLeft = right - newW;
                }
                else if (dir.Contains('E'))
                {
                    newW = Math.Max(startW + dx, minDipW);
                }

                if (dir.Contains('N'))
                {
                    newH = Math.Max(startH - dy, minDipH);
                    newTop = bottom - newH;
                }
                else if (dir.Contains('S'))
                {
                    newH = Math.Max(startH + dy, minDipH);
                }

                Canvas.SetLeft(container, newLeft);
                Canvas.SetTop(container, newTop);
                container.Width = newW;
                container.Height = newH;
                onBoundsUpdated(newLeft, newTop, newW, newH);
                e.Handled = true;
            };

            PointerEventHandler stopResize = (s, e) =>
            {
                if (!resizing)
                {
                    return;
                }
                resizing = false;
                handle.ReleasePointerCapture(e.Pointer);
                e.Handled = true;
            };
            handle.PointerReleased += stopResize;
            handle.PointerCanceled += stopResize;

            container.Children.Add(handle);
        }
    }

    private static Border CreateHandleVisual(string dir, Color accent)
    {
        bool isCorner = dir.Length == 2;
        var handle = new Border
        {
            Width = isCorner ? 14 : (dir is "N" or "S" ? 36 : 10),
            Height = isCorner ? 14 : (dir is "W" or "E" ? 36 : 10),
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC)),
            BorderBrush = new SolidColorBrush(accent),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(isCorner ? 4 : 3),
            HorizontalAlignment = dir.Contains('W')
                ? HorizontalAlignment.Left
                : (dir.Contains('E') ? HorizontalAlignment.Right : HorizontalAlignment.Center),
            VerticalAlignment = dir.Contains('N')
                ? VerticalAlignment.Top
                : (dir.Contains('S') ? VerticalAlignment.Bottom : VerticalAlignment.Center),
            Margin = new Thickness(-3),
        };
        ToolTipService.SetToolTip(handle, "Giữ chuột trái và kéo để thay đổi kích thước");
        return handle;
    }

    private static bool IsInsideButton(DependencyObject source, DependencyObject stopAt)
    {
        DependencyObject? cur = source;
        while (cur is not null && cur != stopAt)
        {
            if (cur is Button)
            {
                return true;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void PositionElementFromPhysical(FrameworkElement element, int pxX, int pxY, int pxW, int pxH)
    {
        double scale = DpiScale;
        double left = (pxX - _virtualX) / scale;
        double top = (pxY - _virtualY) / scale;
        double width = Math.Max(pxW / scale, 48.0);
        double height = Math.Max(pxH / scale, 32.0);

        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        element.Width = width;
        element.Height = height;
    }

    private RectInt32 DipToPhysical(double leftDip, double topDip, double widthDip, double heightDip)
    {
        double scale = DpiScale;
        int pxX = _virtualX + (int)Math.Round(leftDip * scale);
        int pxY = _virtualY + (int)Math.Round(topDip * scale);
        int pxW = Math.Max((int)Math.Round(widthDip * scale), 32);
        int pxH = Math.Max((int)Math.Round(heightDip * scale), 24);
        return new RectInt32(pxX, pxY, pxW, pxH);
    }

    private MonitorInfoDto? FindContainingMonitor(int pxX, int pxY)
    {
        foreach (MonitorInfoDto m in _monitors)
        {
            if (pxX >= m.X && pxX < m.X + (int)m.Width && pxY >= m.Y && pxY < m.Y + (int)m.Height)
            {
                return m;
            }
        }
        return _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();
    }

    private static CaptureRegionDto CloneRegion(CaptureRegionDto src) => new()
    {
        Id = src.Id,
        Name = src.Name,
        MonitorId = src.MonitorId,
        X = src.X,
        Y = src.Y,
        Width = src.Width,
        Height = src.Height,
        DpiScale = src.DpiScale,
        SourceLanguage = src.SourceLanguage,
        Enabled = src.Enabled,
    };
}
