using System.Text;
using LumaTranslate_WinUI.Services;
using LumaTranslate_WinUI.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LumaTranslate_WinUI.Views;

public sealed partial class SetupWizardPage : Page
{
    private readonly StringBuilder _logBuffer = new();
    private CancellationTokenSource? _installCts;
    private bool _autoTriggered;
    private bool _initializedCombos;

    public MainViewModel ViewModel => App.ViewModel;

    public SetupWizardPage()
    {
        InitializeComponent();

        SetupProviderCombo.ItemsSource = MainViewModel.SupportedProviders;
        SetupTtsModeCombo.ItemsSource = MainViewModel.SupportedTtsModes;
        SetupTtsOverlapCombo.ItemsSource = MainViewModel.SupportedTtsOverlapPolicies;
        SetupOverlayThemeCombo.ItemsSource = MainViewModel.SupportedOverlayThemes;
        SetupAudioDeviceCombo.ItemsSource = ViewModel.AudioDevices;

        SetupProviderCombo.SelectedIndex = 0;
        SetupTtsModeCombo.SelectedIndex = 0;
        SetupTtsOverlapCombo.SelectedIndex = 0;
        SetupOverlayThemeCombo.SelectedIndex = 0;
        SetupAudioDeviceCombo.SelectedIndex = 0;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        ViewModel.AudioDevicesUpdated -= OnAudioDevicesUpdated;
        ViewModel.AudioDevicesUpdated += OnAudioDevicesUpdated;

        SyncFormWithCurrentSettings();

        ResolvedEnvironmentPaths env = EnvironmentBootstrapService.InspectEnvironment();
        EnvironmentStateText.Text = env.MissingReasonVi;
        SkipToAppBtn.Content = !string.IsNullOrWhiteSpace(env.OcrPythonExe)
            ? "Lưu tùy chọn & Mở ứng dụng ngay"
            : "⚡ Mở ngay chế độ Online (Windows OCR • Không cần tải Python)";

        _ = ViewModel.RefreshAudioDevicesAsync();

        DetectedGpuInfo gpu = await EnvironmentBootstrapService.DetectGpuAsync();
        HardwareSummaryText.Text = gpu.HasNvidiaGpu
            ? $"GPU phát hiện: {gpu.GpuName} • VRAM trống {gpu.VramFreeMb}/{gpu.VramTotalMb} MB • Driver {gpu.DriverVersion}"
            : "Không phát hiện GPU NVIDIA (Trình cài đặt sẽ cấu hình chế độ CPU tự động)";

        if (!_autoTriggered && App.AutoRunSetupOnLaunch)
        {
            _autoTriggered = true;
            await RunInstallationFlowAsync();
        }
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.AudioDevicesUpdated -= OnAudioDevicesUpdated;
    }

    private void OnAudioDevicesUpdated()
    {
        string desiredId = (SetupAudioDeviceCombo.SelectedItem as AudioOutputOption)?.Id
            ?? ViewModel.Settings.AudioOutputDevice
            ?? string.Empty;

        AudioOutputOption? match = ViewModel.AudioDevices.FirstOrDefault(
            d => string.Equals(d.Id, desiredId, StringComparison.OrdinalIgnoreCase));
        SetupAudioDeviceCombo.SelectedItem = match ?? ViewModel.AudioDevices.FirstOrDefault();
    }

    private void SyncFormWithCurrentSettings()
    {
        if (_initializedCombos)
        {
            return;
        }
        _initializedCombos = true;

        AppSettingsDto s = ViewModel.Settings;
        SetupVolumeSlider.Value = Math.Clamp(Math.Round(s.TtsVolume * 100.0), 10.0, 150.0);

        SetupProviderCombo.SelectedItem = MainViewModel.SupportedProviders
            .FirstOrDefault(p => p.Id == s.ActiveProvider)
            ?? MainViewModel.SupportedProviders[0];

        SetupTtsModeCombo.SelectedItem = MainViewModel.SupportedTtsModes
            .FirstOrDefault(m => m.Id == s.TtsExecutionMode)
            ?? MainViewModel.SupportedTtsModes[0];

        SetupTtsOverlapCombo.SelectedItem = MainViewModel.SupportedTtsOverlapPolicies
            .FirstOrDefault(o => string.Equals(o.Id, s.TtsOverlapPolicy, StringComparison.OrdinalIgnoreCase))
            ?? MainViewModel.SupportedTtsOverlapPolicies[0];

        SetupOverlayThemeCombo.SelectedItem = MainViewModel.SupportedOverlayThemes
            .FirstOrDefault(t => string.Equals(t.Id, s.Overlay.Theme, StringComparison.OrdinalIgnoreCase))
            ?? MainViewModel.SupportedOverlayThemes[0];

        OnAudioDevicesUpdated();
    }

    private void SetupModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (CustomOptionsPanel is null)
        {
            return;
        }

        if (CustomModeRadio.IsChecked == true)
        {
            CustomOptionsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            CustomOptionsPanel.Visibility = Visibility.Collapsed;
            if (OfflineModeRadio.IsChecked == true)
            {
                InstallLocalTtsCheckBox.IsChecked = true;
                SetupTtsModeCombo.SelectedItem = MainViewModel.SupportedTtsModes
                    .FirstOrDefault(m => m.Id == "auto") ?? MainViewModel.SupportedTtsModes[0];
            }
            else if (OnlineModeRadio.IsChecked == true)
            {
                InstallLocalTtsCheckBox.IsChecked = false;
                SetupTtsModeCombo.SelectedItem = MainViewModel.SupportedTtsModes
                    .FirstOrDefault(m => m.Id == "edge_hoaimy") ?? MainViewModel.SupportedTtsModes[0];
            }
        }
    }

    private async void RefreshSetupAudioBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshSetupAudioBtn.IsEnabled = false;
        SetupAudioTestStatusText.Text = "Đang làm mới danh sách thiết bị âm thanh...";
        try
        {
            await ViewModel.RefreshAudioDevicesAsync();
            SetupAudioTestStatusText.Text = $"Đã tìm thấy {Math.Max(1, ViewModel.AudioDevices.Count - 1)} thiết bị âm thanh đầu ra.";
        }
        finally
        {
            RefreshSetupAudioBtn.IsEnabled = true;
        }
    }

    private async void TestSetupChimeBtn_Click(object sender, RoutedEventArgs e)
    {
        TestSetupChimeBtn.IsEnabled = false;
        string selectedDevice = (SetupAudioDeviceCombo.SelectedItem as AudioOutputOption)?.Id ?? string.Empty;
        float vol = (float)Math.Clamp(SetupVolumeSlider.Value / 100.0, 0.05, 1.5);
        SetupAudioTestStatusText.Text = "Đang phát chuông kiểm tra loa/tai nghe...";
        try
        {
            var (_, msgVi) = await ViewModel.TestTtsPlaybackAsync(
                deviceOverride: selectedDevice,
                volumeOverride: vol,
                chimeOnly: true);
            SetupAudioTestStatusText.Text = msgVi;
        }
        finally
        {
            TestSetupChimeBtn.IsEnabled = true;
        }
    }

    private async void TestSetupVoiceBtn_Click(object sender, RoutedEventArgs e)
    {
        TestSetupVoiceBtn.IsEnabled = false;
        string selectedDevice = (SetupAudioDeviceCombo.SelectedItem as AudioOutputOption)?.Id ?? string.Empty;
        float vol = (float)Math.Clamp(SetupVolumeSlider.Value / 100.0, 0.05, 1.5);
        string ttsMode = ResolveChosenTtsMode();
        // During initial setup before local VieNeu-TTS is installed, test voice via Edge TTS online (with offline chime fallback)
        string testMode = ttsMode.StartsWith("edge", StringComparison.OrdinalIgnoreCase) ? ttsMode : "edge_hoaimy";

        SetupAudioTestStatusText.Text = "Đang phát thử giọng đọc tiếng Việt...";
        try
        {
            var (ok, msgVi) = await ViewModel.TestTtsPlaybackAsync(
                sampleText: "Xin chào! Âm thanh của LumaTranslate đang phát qua thiết bị bạn đã chọn.",
                deviceOverride: selectedDevice,
                volumeOverride: vol,
                modeOverride: testMode,
                chimeOnly: false);
            if (!ok)
            {
                var (chimeOk, _) = await ViewModel.TestTtsPlaybackAsync(
                    deviceOverride: selectedDevice,
                    volumeOverride: vol,
                    chimeOnly: true);
                SetupAudioTestStatusText.Text = chimeOk
                    ? $"Không kết nối được giọng đọc trực tuyến ({msgVi}); đã phát chuông kiểm tra loa thay thế."
                    : msgVi;
            }
            else
            {
                SetupAudioTestStatusText.Text = msgVi;
            }
        }
        finally
        {
            TestSetupVoiceBtn.IsEnabled = true;
        }
    }

    private string ResolveChosenTtsMode()
    {
        if (OnlineModeRadio.IsChecked == true)
        {
            return "edge_hoaimy";
        }
        if (OfflineModeRadio.IsChecked == true)
        {
            return "auto";
        }
        return (SetupTtsModeCombo.SelectedItem as TtsModeOption)?.Id ?? "edge_hoaimy";
    }

    private bool ResolveInstallLocalTts()
    {
        if (OnlineModeRadio.IsChecked == true)
        {
            return false;
        }
        if (OfflineModeRadio.IsChecked == true)
        {
            return true;
        }
        string customTts = (SetupTtsModeCombo.SelectedItem as TtsModeOption)?.Id ?? "edge_hoaimy";
        return InstallLocalTtsCheckBox.IsChecked == true
            || !customTts.StartsWith("edge", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ApplySetupPreferencesToBackendAsync()
    {
        AppSettingsDto cur = ViewModel.Settings;
        string selectedDevice = (SetupAudioDeviceCombo.SelectedItem as AudioOutputOption)?.Id ?? string.Empty;
        float vol = (float)Math.Clamp(SetupVolumeSlider.Value / 100.0, 0.05, 1.5);

        string providerId = CustomModeRadio.IsChecked == true
            ? ((SetupProviderCombo.SelectedItem as ProviderOption)?.Id ?? "edge")
            : "edge";

        string ttsMode = ResolveChosenTtsMode();
        string ttsOverlap = CustomModeRadio.IsChecked == true
            ? ((SetupTtsOverlapCombo.SelectedItem as TtsOverlapOption)?.Id ?? cur.TtsOverlapPolicy)
            : cur.TtsOverlapPolicy;
        string overlayTheme = CustomModeRadio.IsChecked == true
            ? ((SetupOverlayThemeCombo.SelectedItem as OverlayThemeOption)?.Id ?? cur.Overlay.Theme)
            : cur.Overlay.Theme;

        OverlaySettingsDto overlay = cur.Overlay.Clone();
        overlay.Theme = overlayTheme;
        overlay.LockedClickThrough = false; // Unlocked on startup so user can immediately drag the Vietsub box!

        var fallbacks = cur.FallbackProviders is { Count: > 0 }
            ? new List<string>(cur.FallbackProviders)
            : new List<string> { "edge", "mymemory" };

        var updated = new AppSettingsDto
        {
            MonitoringIntervalMs = cur.MonitoringIntervalMs,
            ActiveProvider = providerId,
            FallbackProviders = fallbacks,
            CloudConsentGranted = true,
            Credentials = cur.Credentials,
            TtsEnabled = cur.TtsEnabled,
            TtsVolume = vol,
            TtsExecutionMode = ttsMode,
            TtsOverlapPolicy = ttsOverlap,
            AudioOutputDevice = string.IsNullOrWhiteSpace(selectedDevice) ? null : selectedDevice,
            Overlay = overlay,
        };

        for (int attempt = 0; attempt < 25 && !ViewModel.Ipc.IsConnected; attempt++)
        {
            await Task.Delay(100);
        }
        if (ViewModel.Ipc.IsConnected)
        {
            await ViewModel.SaveSettingsAsync(updated);
        }
    }

    private async void StartInstallBtn_Click(object sender, RoutedEventArgs e)
    {
        await RunInstallationFlowAsync();
    }

    private async Task RunInstallationFlowAsync()
    {
        SetFormInteractive(false);

        _logBuffer.Clear();
        InstallLogTextBlock.Text = string.Empty;
        _installCts = new CancellationTokenSource();

        bool installLocalTts = ResolveInstallLocalTts();
        bool downloadModels = CustomModeRadio.IsChecked != true || DownloadModelsCheckBox.IsChecked == true;
        bool forceReinstall = CustomModeRadio.IsChecked == true && ForceReinstallCheckBox.IsChecked == true;

        var progress = new Progress<SetupProgressUpdate>(update =>
        {
            InstallProgressBar.Value = update.Percent;
            PercentText.Text = $"{Math.Round(update.Percent)}%";
            CurrentStepText.Text = update.StepTitleVi;

            if (!string.IsNullOrWhiteSpace(update.LogLine))
            {
                if (_logBuffer.Length > 28000)
                {
                    _logBuffer.Remove(0, 8000);
                }
                _logBuffer.AppendLine(update.LogLine);
                InstallLogTextBlock.Text = _logBuffer.ToString();
                LogScrollViewer.ChangeView(null, LogScrollViewer.ScrollableHeight, null, disableAnimation: true);
            }
        });

        try
        {
            await ApplySetupPreferencesToBackendAsync();

            await EnvironmentBootstrapService.ProvisionEnvironmentAsync(
                downloadModels,
                forceReinstall,
                progress,
                _installCts.Token,
                installLocalTts);

            if (App.ExitAfterSetup)
            {
                App.MainWindowInstance?.Close();
                return;
            }

            App.MainWindowInstance?.CompleteSetupAndLaunchMainShell();
        }
        catch (OperationCanceledException)
        {
            CurrentStepText.Text = "Đã hủy quá trình cài đặt.";
        }
        catch (Exception ex)
        {
            CurrentStepText.Text = $"Lỗi cài đặt: {ex.Message}";
            _logBuffer.AppendLine($"[ERROR] {ex}");
            InstallLogTextBlock.Text = _logBuffer.ToString();
        }
        finally
        {
            _installCts?.Dispose();
            _installCts = null;
            SetFormInteractive(true);

            ResolvedEnvironmentPaths refreshed = EnvironmentBootstrapService.InspectEnvironment();
            EnvironmentStateText.Text = refreshed.MissingReasonVi;
            SkipToAppBtn.Content = !string.IsNullOrWhiteSpace(refreshed.OcrPythonExe)
                ? "Lưu tùy chọn & Mở ứng dụng ngay"
                : "⚡ Mở ngay chế độ Online (Windows OCR • Không cần tải Python)";
        }
    }

    private void SetFormInteractive(bool enabled)
    {
        StartInstallBtn.IsEnabled = enabled;
        SkipToAppBtn.IsEnabled = enabled;
        UninstallFromSetupBtn.IsEnabled = enabled;
        OnlineModeRadio.IsEnabled = enabled;
        OfflineModeRadio.IsEnabled = enabled;
        CustomModeRadio.IsEnabled = enabled;
        InstallLocalTtsCheckBox.IsEnabled = enabled;
        DownloadModelsCheckBox.IsEnabled = enabled;
        ForceReinstallCheckBox.IsEnabled = enabled;
        SetupProviderCombo.IsEnabled = enabled;
        SetupTtsModeCombo.IsEnabled = enabled;
        SetupTtsOverlapCombo.IsEnabled = enabled;
        SetupOverlayThemeCombo.IsEnabled = enabled;
        CancelSetupBtn.IsEnabled = !enabled;
    }

    private void CancelSetupBtn_Click(object sender, RoutedEventArgs e)
    {
        _installCts?.Cancel();
    }

    private async void SkipToAppBtn_Click(object sender, RoutedEventArgs e)
    {
        EnvironmentBootstrapService.SetOnlineWindowsOcrModeMarker(true);
        await ApplySetupPreferencesToBackendAsync();
        App.MainWindowInstance?.CompleteSetupAndLaunchMainShell();
    }

    private async void UninstallFromSetupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.TriggerUninstallFlowAsync();
        }
    }
}
