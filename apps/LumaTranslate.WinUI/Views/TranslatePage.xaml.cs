using LumaTranslate_WinUI.Controls;
using LumaTranslate_WinUI.Overlays;
using LumaTranslate_WinUI.Services;
using LumaTranslate_WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace LumaTranslate_WinUI.Views;

public sealed partial class TranslatePage : Page
{
    private bool _resizingRegionsBox;
    private double _regionsStartHeight;
    private Win32WindowInterop.POINT _regionsDragStartPt;

    private bool _resizingTranslationBox;
    private double _translationStartHeight;
    private Win32WindowInterop.POINT _translationDragStartPt;

    public MainViewModel ViewModel => App.ViewModel;

    public TranslatePage()
    {
        InitializeComponent();
    }

    private async void SelectRegionBtn_Click(object sender, RoutedEventArgs e)
    {
        var selector = new RegionSelectorWindow();
        RectInt32? picked = await selector.PickRegionAsync();
        if (picked is null)
        {
            return;
        }

        int nextIndex = ViewModel.Regions.Count + 1;
        string monId = ViewModel.Monitors.FirstOrDefault(m => m.IsPrimary)?.Id
            ?? ViewModel.Monitors.FirstOrDefault()?.Id
            ?? string.Empty;

        var seed = new CaptureRegionDto
        {
            Id = $"region-{Guid.NewGuid():N}"[..15],
            Name = $"Vùng {nextIndex}",
            MonitorId = monId,
            X = picked.Value.X,
            Y = picked.Value.Y,
            Width = (uint)picked.Value.Width,
            Height = (uint)picked.Value.Height,
            DpiScale = 1.0,
            SourceLanguage = ViewModel.DefaultNewRegionLanguage,
            Enabled = true,
        };

        CaptureRegionDto? confirmed = await RegionEditDialog.ShowAsync(
            XamlRoot,
            seed,
            ViewModel.Monitors,
            isNew: true);
        if (confirmed is not null)
        {
            ViewModel.DefaultNewRegionLanguage = confirmed.SourceLanguage;
            await ViewModel.AddOrUpdateRegionAsync(confirmed);
        }
    }

    private async void EditorModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.OpenLayoutEditorAsync();
        }
    }

    private async void AddManualRegionBtn_Click(object sender, RoutedEventArgs e)
    {
        int nextIndex = ViewModel.Regions.Count + 1;
        var seed = new CaptureRegionDto
        {
            Id = $"region-{Guid.NewGuid():N}"[..15],
            Name = $"Vùng {nextIndex}",
            X = 200,
            Y = 720,
            Width = 900,
            Height = 140,
            SourceLanguage = ViewModel.DefaultNewRegionLanguage,
            Enabled = true,
        };

        CaptureRegionDto? edited = await RegionEditDialog.ShowAsync(
            XamlRoot,
            seed,
            ViewModel.Monitors,
            isNew: true);
        if (edited is not null)
        {
            ViewModel.DefaultNewRegionLanguage = edited.SourceLanguage;
            await ViewModel.AddOrUpdateRegionAsync(edited);
        }
    }

    private async void StartStopBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleMonitoringAsync();
    }

    private async void TranslateOnceBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.TranslateOnceQuickAsync();
    }

    private async void InstantLowLatencyToggle_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleInstantLowLatencyQuickAsync();
    }

    private void ShowOverlayToggle_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.SetSubtitleOverlayVisibility(ShowOverlayToggle.IsChecked == true);
    }

    private async void ToggleOverlayBorderBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleOverlayBorderQuickAsync();
    }

    private async void BilingualOverlayToggle_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleBilingualOverlayQuickAsync();
    }

    private async void MoveOverlayToggle_Click(object sender, RoutedEventArgs e)
    {
        bool nextAllowMove = !ViewModel.IsOverlayMoveMode;
        await ViewModel.SetOverlayMoveModeAsync(nextAllowMove);
    }

    private async void CycleOverlayThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.CycleOverlayThemeQuickAsync();
    }

    private async void ResetOverlayPosBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ResetOverlayPositionToBottomCenterAsync();
    }

    private async void QuickTtsToggle_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.SetTtsEnabledQuickAsync(!ViewModel.IsTtsEnabled);
    }

    private async void QuickTtsOverlapBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ToggleTtsOverlapPolicyQuickAsync();
    }

    private async void QuickTtsVoiceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QuickTtsVoiceCombo.SelectedItem is TtsModeOption selected
            && !string.Equals(selected.Id, ViewModel.Settings.TtsExecutionMode, StringComparison.OrdinalIgnoreCase))
        {
            await ViewModel.SetTtsModeQuickAsync(selected.Id);
        }
    }

    private void QuickGuideToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        InlineQuickGuideCard.Visibility = QuickGuideToggleBtn.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OpenFullGuideBtn_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToTab("guide");
    }

    private void PreviewFontMinusBtn_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.AdjustPreviewFontSize(-2.0);
    }

    private void PreviewFontPlusBtn_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.AdjustPreviewFontSize(2.0);
    }

    private void CopyCurrentTranslationBtn_Click(object sender, RoutedEventArgs e)
    {
        string text = ViewModel.CurrentVietnameseText;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        var pkg = new DataPackage();
        pkg.SetText(text);
        Clipboard.SetContent(pkg);
        ViewModel.ShowBanner("📋 Đã sao chép câu bản dịch tiếng Việt vào bộ nhớ tạm!", isError: false);
    }

    private void ClearLiveLinesBtn_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearLiveLines();
    }

    // -------------------------------------------------------------------------
    // Drag-to-Resize Splitter for OCR Regions Box Height
    // -------------------------------------------------------------------------

    private void RegionsSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(RegionsHeightSplitter).Properties.IsLeftButtonPressed
            || !Win32WindowInterop.GetCursorPos(out _regionsDragStartPt))
        {
            return;
        }
        _resizingRegionsBox = true;
        _regionsStartHeight = RegionsResizableHost.ActualHeight > 0 ? RegionsResizableHost.ActualHeight : RegionsResizableHost.Height;
        RegionsHeightSplitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void RegionsSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizingRegionsBox || !Win32WindowInterop.GetCursorPos(out var cur))
        {
            return;
        }
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        double deltaDip = (cur.Y - _regionsDragStartPt.Y) / Math.Max(scale, 0.5);
        RegionsResizableHost.Height = Math.Clamp(_regionsStartHeight + deltaDip, 110.0, 540.0);
        e.Handled = true;
    }

    private void RegionsSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizingRegionsBox)
        {
            return;
        }
        _resizingRegionsBox = false;
        RegionsHeightSplitter.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    // -------------------------------------------------------------------------
    // Drag-to-Resize Splitter for Live Translation Lines Viewer Box Height
    // -------------------------------------------------------------------------

    private void TranslationSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(TranslationHeightSplitter).Properties.IsLeftButtonPressed
            || !Win32WindowInterop.GetCursorPos(out _translationDragStartPt))
        {
            return;
        }
        _resizingTranslationBox = true;
        _translationStartHeight = TranslationViewerBox.ActualHeight > 0 ? TranslationViewerBox.ActualHeight : TranslationViewerBox.Height;
        TranslationHeightSplitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void TranslationSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizingTranslationBox || !Win32WindowInterop.GetCursorPos(out var cur))
        {
            return;
        }
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        double deltaDip = (cur.Y - _translationDragStartPt.Y) / Math.Max(scale, 0.5);
        TranslationViewerBox.Height = Math.Clamp(_translationStartHeight + deltaDip, 185.0, 680.0);
        e.Handled = true;
    }

    private void TranslationSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_resizingTranslationBox)
        {
            return;
        }
        _resizingTranslationBox = false;
        TranslationHeightSplitter.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private async void GrantConsentBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.GrantCloudConsentAsync();
    }

    private void StatusBanner_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ViewModel.ClearBanner();
    }

    private async void RegionEnabledCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is string regionId)
        {
            await ViewModel.SetRegionEnabledAsync(regionId, cb.IsChecked == true);
        }
    }

    private async void RegionLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo
            && combo.Tag is string regionId
            && combo.SelectedItem is LanguageOption selected)
        {
            await ViewModel.SetRegionLanguageAsync(regionId, selected.Code);
        }
    }

    private async void RepickRegionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string regionId)
        {
            RegionItemViewModel? item = ViewModel.Regions.FirstOrDefault(r => r.Id == regionId);
            if (item is null)
            {
                return;
            }

            var selector = new RegionSelectorWindow();
            RectInt32? picked = await selector.PickRegionAsync();
            if (picked is null)
            {
                return;
            }

            CaptureRegionDto prev = item.Dto;
            var updated = new CaptureRegionDto
            {
                Id = prev.Id,
                Name = prev.Name,
                MonitorId = prev.MonitorId,
                X = picked.Value.X,
                Y = picked.Value.Y,
                Width = (uint)picked.Value.Width,
                Height = (uint)picked.Value.Height,
                DpiScale = prev.DpiScale,
                SourceLanguage = prev.SourceLanguage,
                Enabled = prev.Enabled,
            };
            await ViewModel.AddOrUpdateRegionAsync(updated);
        }
    }

    private async void EditRegionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string regionId)
        {
            RegionItemViewModel? item = ViewModel.Regions.FirstOrDefault(r => r.Id == regionId);
            if (item is null)
            {
                return;
            }
            CaptureRegionDto? updated = await RegionEditDialog.ShowAsync(
                XamlRoot,
                item.Dto,
                ViewModel.Monitors,
                isNew: false);
            if (updated is not null)
            {
                await ViewModel.AddOrUpdateRegionAsync(updated);
            }
        }
    }

    private async void DeleteRegionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string regionId)
        {
            await ViewModel.DeleteRegionAsync(regionId);
        }
    }
}
