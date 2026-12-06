using LumaTranslate_WinUI.Services;
using LumaTranslate_WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace LumaTranslate_WinUI.Views;

public sealed partial class SettingsPage : Page
{
    private bool _loadingForm = true;
    private CancellationTokenSource? _autoSaveDebounceCts;
    private bool _hasPendingDebouncedSave;

    public MainViewModel ViewModel => App.ViewModel;

    public SettingsPage()
    {
        InitializeComponent();
        DefaultLangCombo.ItemsSource = MainViewModel.SupportedLanguages;
        ProviderCombo.ItemsSource = MainViewModel.SupportedProviders;
        TtsModeCombo.ItemsSource = MainViewModel.SupportedTtsModes;
        TtsOverlapCombo.ItemsSource = MainViewModel.SupportedTtsOverlapPolicies;
        AudioOutputDeviceCombo.ItemsSource = ViewModel.AudioDevices;
        OverlayThemeCombo.ItemsSource = MainViewModel.SupportedOverlayThemes;
        OverlayTextColorCombo.ItemsSource = MainViewModel.SupportedOverlayTextColors;
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        ViewModel.AudioDevicesUpdated -= OnAudioDevicesUpdated;
        ViewModel.AudioDevicesUpdated += OnAudioDevicesUpdated;

        PopulateFormFromSettings();
        _ = ViewModel.RefreshAudioDevicesAsync();
        _ = RefreshStorageUsageSummaryAsync();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.AudioDevicesUpdated -= OnAudioDevicesUpdated;
        _autoSaveDebounceCts?.Cancel();
        _autoSaveDebounceCts?.Dispose();
        _autoSaveDebounceCts = null;

        if (_hasPendingDebouncedSave)
        {
            _hasPendingDebouncedSave = false;
            _ = ViewModel.SaveSettingsAsync(CollectSettingsFromForm());
        }
    }

    private void OnAudioDevicesUpdated()
    {
        if (_loadingForm)
        {
            return;
        }
        _loadingForm = true;
        try
        {
            string desiredId = (AudioOutputDeviceCombo.SelectedItem as AudioOutputOption)?.Id
                ?? ViewModel.Settings.AudioOutputDevice
                ?? string.Empty;
            AudioOutputDeviceCombo.SelectedItem = ViewModel.AudioDevices
                .FirstOrDefault(d => string.Equals(d.Id, desiredId, StringComparison.OrdinalIgnoreCase))
                ?? ViewModel.AudioDevices.FirstOrDefault();
        }
        finally
        {
            _loadingForm = false;
        }
    }

    private void PopulateFormFromSettings()
    {
        _loadingForm = true;
        try
        {
            AppSettingsDto s = ViewModel.Settings;

            DefaultLangCombo.SelectedItem = MainViewModel.SupportedLanguages
                .FirstOrDefault(l => string.Equals(l.Code, ViewModel.DefaultNewRegionLanguage, StringComparison.OrdinalIgnoreCase))
                ?? MainViewModel.SupportedLanguages[0];

            IntervalNumberBox.Value = s.MonitoringIntervalMs;
            InstantStabilizationCheckBox.IsChecked = s.InstantStabilization;
            CloudConsentCheckBox.IsChecked = s.CloudConsentGranted;

            ProviderCombo.SelectedItem = MainViewModel.SupportedProviders
                .FirstOrDefault(p => p.Id == s.ActiveProvider)
                ?? MainViewModel.SupportedProviders[0];

            MyMemoryEmailBox.Text = s.Credentials.MyMemoryEmail ?? string.Empty;
            AzureKeyBox.Password = s.Credentials.AzureApiKey ?? string.Empty;
            AzureRegionBox.Text = s.Credentials.AzureRegion ?? string.Empty;
            AzureEndpointBox.Text = s.Credentials.AzureEndpoint ?? string.Empty;
            GoogleKeyBox.Password = s.Credentials.GoogleApiKey ?? string.Empty;

            FallbackEdgeCheck.IsChecked = s.FallbackProviders.Contains("edge");
            FallbackMyMemoryCheck.IsChecked = s.FallbackProviders.Contains("mymemory");
            FallbackAzureCheck.IsChecked = s.FallbackProviders.Contains("azure");
            FallbackGoogleCheck.IsChecked = s.FallbackProviders.Contains("google");

            TtsAutoSwitch.IsOn = s.TtsEnabled;
            VolumeSlider.Value = Math.Round(s.TtsVolume * 100.0);
            TtsModeCombo.SelectedItem = MainViewModel.SupportedTtsModes
                .FirstOrDefault(m => m.Id == s.TtsExecutionMode)
                ?? MainViewModel.SupportedTtsModes[0];

            TtsOverlapCombo.SelectedItem = MainViewModel.SupportedTtsOverlapPolicies
                .FirstOrDefault(o => string.Equals(o.Id, s.TtsOverlapPolicy, StringComparison.OrdinalIgnoreCase))
                ?? MainViewModel.SupportedTtsOverlapPolicies[0];

            string savedDevice = s.AudioOutputDevice ?? string.Empty;
            AudioOutputDeviceCombo.SelectedItem = ViewModel.AudioDevices
                .FirstOrDefault(d => string.Equals(d.Id, savedDevice, StringComparison.OrdinalIgnoreCase))
                ?? ViewModel.AudioDevices.FirstOrDefault();

            OverlayThemeCombo.SelectedItem = MainViewModel.SupportedOverlayThemes
                .FirstOrDefault(t => string.Equals(t.Id, s.Overlay.Theme, StringComparison.OrdinalIgnoreCase))
                ?? MainViewModel.SupportedOverlayThemes[0];

            OverlayTextColorCombo.SelectedItem = MainViewModel.SupportedOverlayTextColors
                .FirstOrDefault(c => string.Equals(c.Id, s.Overlay.TextColor, StringComparison.OrdinalIgnoreCase))
                ?? MainViewModel.SupportedOverlayTextColors[0];

            OverlayBgOpacitySlider.Value = Math.Round(Math.Clamp(s.Overlay.BackgroundOpacity, 0.0, 1.0) * 100.0);
            OverlayShowBorderSwitch.IsOn = s.Overlay.ShowBorder;
            OverlayShowOriginalSwitch.IsOn = s.Overlay.ShowOriginalText;
            OverlayFontSizeBox.Value = s.Overlay.FontSize;
            OverlayOpacityBox.Value = Math.Round(s.Overlay.Opacity * 100.0);
            OverlayXBox.Value = s.Overlay.X;
            OverlayYBox.Value = s.Overlay.Y;
            ClickThroughSwitch.IsOn = s.Overlay.LockedClickThrough;

            UpdatePreferences upPrefs = AppUpdateService.LoadPreferences();
            AutoCheckUpdatesCheckBox.IsChecked = upPrefs.AutoCheckOnStartup;
            IncludePrereleaseUpdatesCheckBox.IsChecked = upPrefs.IncludePrereleases;
        }
        finally
        {
            _loadingForm = false;
        }
    }

    private async Task RefreshStorageUsageSummaryAsync()
    {
        try
        {
            UninstallInspection info = await UninstallService.InspectAsync();
            StorageUsageSummaryText.Text =
                $"Thư mục cục bộ ({info.AppDataRoot}): Môi trường AI & mô hình {UninstallService.FormatBytesVi(info.AiEnvironmentBytes)} • " +
                $"Dữ liệu cá nhân & lịch sử {UninstallService.FormatBytesVi(info.UserDataBytes)}";
        }
        catch
        {
            StorageUsageSummaryText.Text = $"Thư mục cục bộ: {EnvironmentBootstrapService.AppLocalDataRoot}";
        }
    }

    private OverlaySettingsDto CollectOverlayFromForm()
    {
        string themeId = (OverlayThemeCombo.SelectedItem as OverlayThemeOption)?.Id ?? "classic_dark";
        string textColor = (OverlayTextColorCombo.SelectedItem as OverlayTextColorOption)?.Id ?? "white";

        return new OverlaySettingsDto
        {
            FontSize = double.IsNaN(OverlayFontSizeBox.Value) ? 24.0 : Math.Clamp(OverlayFontSizeBox.Value, 14.0, 56.0),
            Opacity = double.IsNaN(OverlayOpacityBox.Value) ? 0.92 : Math.Clamp(OverlayOpacityBox.Value / 100.0, 0.30, 1.0),
            X = double.IsNaN(OverlayXBox.Value) ? ViewModel.Settings.Overlay.X : (int)Math.Round(OverlayXBox.Value),
            Y = double.IsNaN(OverlayYBox.Value) ? ViewModel.Settings.Overlay.Y : (int)Math.Round(OverlayYBox.Value),
            Width = ViewModel.Settings.Overlay.Width,
            Height = ViewModel.Settings.Overlay.Height,
            LockedClickThrough = ClickThroughSwitch.IsOn,
            Theme = themeId,
            BackgroundOpacity = Math.Clamp(OverlayBgOpacitySlider.Value / 100.0, 0.0, 1.0),
            ShowBorder = OverlayShowBorderSwitch.IsOn,
            TextColor = textColor,
            ShowOriginalText = OverlayShowOriginalSwitch.IsOn,
        };
    }

    private AppSettingsDto CollectSettingsFromForm()
    {
        var fallbacks = new List<string>();
        if (FallbackEdgeCheck.IsChecked == true) fallbacks.Add("edge");
        if (FallbackMyMemoryCheck.IsChecked == true) fallbacks.Add("mymemory");
        if (FallbackAzureCheck.IsChecked == true) fallbacks.Add("azure");
        if (FallbackGoogleCheck.IsChecked == true) fallbacks.Add("google");

        string providerId = (ProviderCombo.SelectedItem as ProviderOption)?.Id ?? "edge";
        string ttsMode = (TtsModeCombo.SelectedItem as TtsModeOption)?.Id ?? "edge_hoaimy";
        string ttsOverlap = (TtsOverlapCombo.SelectedItem as TtsOverlapOption)?.Id ?? "skip_to_latest";
        string? audioDevice = NullIfBlank((AudioOutputDeviceCombo.SelectedItem as AudioOutputOption)?.Id);

        return new AppSettingsDto
        {
            MonitoringIntervalMs = double.IsNaN(IntervalNumberBox.Value)
                ? 100ul
                : (ulong)Math.Clamp(Math.Round(IntervalNumberBox.Value), 50.0, 2000.0),
            InstantStabilization = InstantStabilizationCheckBox.IsChecked == true,
            ActiveProvider = providerId,
            FallbackProviders = fallbacks,
            CloudConsentGranted = CloudConsentCheckBox.IsChecked == true,
            Credentials = new ProviderCredentialsDto
            {
                MyMemoryEmail = NullIfBlank(MyMemoryEmailBox.Text),
                AzureApiKey = NullIfBlank(AzureKeyBox.Password),
                AzureRegion = NullIfBlank(AzureRegionBox.Text),
                AzureEndpoint = NullIfBlank(AzureEndpointBox.Text),
                GoogleApiKey = NullIfBlank(GoogleKeyBox.Password),
            },
            TtsEnabled = TtsAutoSwitch.IsOn,
            TtsVolume = (float)Math.Clamp(VolumeSlider.Value / 100.0, 0.0, 1.5),
            TtsExecutionMode = ttsMode,
            TtsOverlapPolicy = ttsOverlap,
            AudioOutputDevice = audioDevice,
            Overlay = CollectOverlayFromForm(),
        };
    }

    private static string? NullIfBlank(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private void PushLiveOverlayPreview(bool immediateSave)
    {
        if (_loadingForm)
        {
            return;
        }
        ViewModel.PreviewOverlaySettings(CollectOverlayFromForm());
        if (immediateSave)
        {
            _ = AutoSaveSettingsQuietlyAsync(showTtsSavedHint: false);
        }
        else
        {
            ScheduleDebouncedAutoSave(showTtsSavedHint: false);
        }
    }

    private async Task AutoSaveSettingsQuietlyAsync(bool showTtsSavedHint)
    {
        if (_loadingForm)
        {
            return;
        }
        _hasPendingDebouncedSave = false;
        if (DefaultLangCombo.SelectedItem is LanguageOption lang)
        {
            ViewModel.DefaultNewRegionLanguage = lang.Code;
        }
        AppSettingsDto updated = CollectSettingsFromForm();
        await ViewModel.SaveSettingsAsync(updated);
        if (showTtsSavedHint && TestTtsResultText is not null)
        {
            TestTtsResultText.Text = "✓ Đã tự động lưu tùy chọn giọng đọc & âm thanh cho mọi lần khởi chạy sau.";
        }
    }

    private void ScheduleDebouncedAutoSave(bool showTtsSavedHint)
    {
        if (_loadingForm)
        {
            return;
        }
        _hasPendingDebouncedSave = true;
        _autoSaveDebounceCts?.Cancel();
        _autoSaveDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _autoSaveDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, cts.Token).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(() => _ = AutoSaveSettingsQuietlyAsync(showTtsSavedHint));
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _ = AutoSaveSettingsQuietlyAsync(showTtsSavedHint: false);

    private void ProviderOrConsent_Changed(object sender, RoutedEventArgs e) =>
        _ = AutoSaveSettingsQuietlyAsync(showTtsSavedHint: false);

    private void TtsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _ = AutoSaveSettingsQuietlyAsync(showTtsSavedHint: true);

    private void TtsToggle_Toggled(object sender, RoutedEventArgs e) =>
        _ = AutoSaveSettingsQuietlyAsync(showTtsSavedHint: true);

    private void TtsVolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        ScheduleDebouncedAutoSave(showTtsSavedHint: true);

    private void OverlayDecoration_Changed(object sender, SelectionChangedEventArgs e) => PushLiveOverlayPreview(immediateSave: true);
    private void OverlayBgOpacitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) => PushLiveOverlayPreview(immediateSave: false);
    private void OverlayDecorationSwitch_Toggled(object sender, RoutedEventArgs e) => PushLiveOverlayPreview(immediateSave: true);
    private void OverlayNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => PushLiveOverlayPreview(immediateSave: false);

    private async void RefreshAudioDevicesBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshAudioDevicesBtn.IsEnabled = false;
        TestTtsResultText.Text = "Đang quét lại danh sách thiết bị âm thanh đầu ra...";
        try
        {
            await ViewModel.RefreshAudioDevicesAsync();
            TestTtsResultText.Text = $"Đã cập nhật danh sách ({Math.Max(1, ViewModel.AudioDevices.Count - 1)} thiết bị đầu ra).";
        }
        finally
        {
            RefreshAudioDevicesBtn.IsEnabled = true;
        }
    }

    private async void TestChimeBtn_Click(object sender, RoutedEventArgs e)
    {
        TestChimeBtn.IsEnabled = false;
        string selectedDevice = (AudioOutputDeviceCombo.SelectedItem as AudioOutputOption)?.Id ?? string.Empty;
        float vol = (float)Math.Clamp(VolumeSlider.Value / 100.0, 0.05, 1.5);
        TestTtsResultText.Text = "Đang phát chuông kiểm tra ra thiết bị đã chọn...";
        try
        {
            var (_, msgVi) = await ViewModel.TestTtsPlaybackAsync(
                deviceOverride: selectedDevice,
                volumeOverride: vol,
                chimeOnly: true);
            TestTtsResultText.Text = msgVi;
        }
        finally
        {
            TestChimeBtn.IsEnabled = true;
        }
    }

    private async void TestTtsBtn_Click(object sender, RoutedEventArgs e)
    {
        TestTtsBtn.IsEnabled = false;
        string selectedDevice = (AudioOutputDeviceCombo.SelectedItem as AudioOutputOption)?.Id ?? string.Empty;
        string selectedMode = (TtsModeCombo.SelectedItem as TtsModeOption)?.Id ?? ViewModel.Settings.TtsExecutionMode;
        float vol = (float)Math.Clamp(VolumeSlider.Value / 100.0, 0.05, 1.5);

        TestTtsResultText.Text = selectedMode.StartsWith("edge", StringComparison.OrdinalIgnoreCase)
            ? "Đang tổng hợp và phát giọng đọc Microsoft Edge TTS trực tuyến..."
            : "Đang tổng hợp và phát giọng đọc tiếng Việt (lần đầu có thể mất ~20 giây để nạp mô hình)...";
        try
        {
            var (ok, msgVi) = await ViewModel.TestTtsPlaybackAsync(
                deviceOverride: selectedDevice,
                volumeOverride: vol,
                modeOverride: selectedMode,
                chimeOnly: false);
            TestTtsResultText.Text = ok ? msgVi : $"❌ {msgVi}";
        }
        finally
        {
            TestTtsBtn.IsEnabled = true;
        }
    }

    private async void TestProviderBtn_Click(object sender, RoutedEventArgs e)
    {
        TestProviderBtn.IsEnabled = false;
        TestResultText.Text = "Đang kiểm tra kết nối dịch API...";
        try
        {
            AppSettingsDto draft = CollectSettingsFromForm();
            var (_, msgVi) = await ViewModel.TestProviderConnectionAsync(draft.ActiveProvider, draft);
            TestResultText.Text = msgVi;
        }
        finally
        {
            TestProviderBtn.IsEnabled = true;
        }
    }

    private async void ClickThroughSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingForm)
        {
            return;
        }
        await ViewModel.SetOverlayMoveModeAsync(allowMove: !ClickThroughSwitch.IsOn);
    }

    private async void UnlockOverlayFromSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        _loadingForm = true;
        ClickThroughSwitch.IsOn = false;
        _loadingForm = false;
        await ViewModel.SetOverlayMoveModeAsync(allowMove: true);
    }

    private async void ResetOverlayPositionBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ResetOverlayPositionToBottomCenterAsync();
        _loadingForm = true;
        OverlayXBox.Value = ViewModel.Settings.Overlay.X;
        OverlayYBox.Value = ViewModel.Settings.Overlay.Y;
        ClickThroughSwitch.IsOn = false;
        _loadingForm = false;
    }

    private void UpdatePreferencesCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingForm)
        {
            return;
        }
        UpdatePreferences prefs = AppUpdateService.LoadPreferences();
        prefs.AutoCheckOnStartup = AutoCheckUpdatesCheckBox.IsChecked == true;
        prefs.IncludePrereleases = IncludePrereleaseUpdatesCheckBox.IsChecked == true;
        AppUpdateService.SavePreferences(prefs);
    }

    private async void SettingsCheckUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        SettingsCheckUpdateBtn.IsEnabled = false;
        try
        {
            bool includePre = IncludePrereleaseUpdatesCheckBox.IsChecked == true;
            if (App.MainWindowInstance is not null)
            {
                await App.MainWindowInstance.CheckAndShowUpdateDialogAsync(includePrereleasesOverride: includePre);
            }
            else
            {
                await ViewModel.CheckForAppUpdatesAsync(interactiveFeedback: true, includePrereleasesOverride: includePre);
            }
        }
        finally
        {
            SettingsCheckUpdateBtn.IsEnabled = true;
        }
    }

    private async void SettingsInstallUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.OpenCachedUpdateDialogAsync();
        }
    }

    private void SettingsOpenReleasesBtn_Click(object sender, RoutedEventArgs e)
    {
        AppUpdateService.OpenUrlInBrowser(AppUpdateService.ReleasesPageUrl);
    }

    private async void SaveSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdatePreferencesCheckBox_Click(sender, e);
        if (DefaultLangCombo.SelectedItem is LanguageOption lang)
        {
            ViewModel.DefaultNewRegionLanguage = lang.Code;
        }
        AppSettingsDto updated = CollectSettingsFromForm();
        await ViewModel.SaveSettingsAsync(updated, "Đã lưu cài đặt âm thanh & giao diện thành công.");
    }

    private async void ClearCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ClearCacheAsync();
        UninstallService.InvalidateCache();
        await RefreshStorageUsageSummaryAsync();
    }

    private async void ClearHistoryBtn_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ClearHistoryAsync();
        UninstallService.InvalidateCache();
        await RefreshStorageUsageSummaryAsync();
    }

    private void OpenSetupWizardBtn_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.OpenSetupWizard();
    }

    private void OpenAppDataFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        UninstallService.OpenAppDataFolderInExplorer();
    }

    private async void UninstallAppBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.TriggerUninstallFlowAsync();
        }
    }
}
