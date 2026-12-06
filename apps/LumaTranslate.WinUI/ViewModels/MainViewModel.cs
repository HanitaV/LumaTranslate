using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using LumaTranslate_WinUI.Overlays;
using LumaTranslate_WinUI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LumaTranslate_WinUI.ViewModels;

public sealed record LanguageOption(string Code, string DisplayVi)
{
    public override string ToString() => DisplayVi;
}

public sealed record ProviderOption(string Id, string DisplayVi)
{
    public override string ToString() => DisplayVi;
}

public sealed record TtsModeOption(string Id, string DisplayVi)
{
    public override string ToString() => DisplayVi;
}

public sealed record TtsOverlapOption(string Id, string DisplayVi)
{
    public override string ToString() => DisplayVi;
}

public sealed record OverlayThemeOption(string Id, string DisplayVi)
{
    public override string ToString() => DisplayVi;
}

public sealed record OverlayTextColorOption(string Id, string DisplayVi)
{
    public override string ToString() => DisplayVi;
}

public sealed record AudioOutputOption(string Id, string DisplayVi)
{
    public override string ToString() => DisplayVi;
}

public sealed class RegionItemViewModel : INotifyPropertyChanged
{
    private CaptureRegionDto _dto;

    public RegionItemViewModel(CaptureRegionDto dto)
    {
        _dto = dto;
    }

    public CaptureRegionDto Dto => _dto;
    public string Id => _dto.Id;
    public string Name => _dto.Name;
    public bool Enabled
    {
        get => _dto.Enabled;
        set
        {
            if (_dto.Enabled != value)
            {
                _dto.Enabled = value;
                OnPropertyChanged();
            }
        }
    }

    public string SourceLanguage => _dto.SourceLanguage;
    public IReadOnlyList<LanguageOption> AvailableLanguages => MainViewModel.SupportedLanguages;
    public LanguageOption SelectedLanguageOption =>
        MainViewModel.SupportedLanguages.FirstOrDefault(
            l => string.Equals(l.Code, _dto.SourceLanguage, StringComparison.OrdinalIgnoreCase))
        ?? MainViewModel.SupportedLanguages[0];
    public string LanguageDisplay => MainViewModel.FormatLanguageVi(_dto.SourceLanguage);
    public string GeometrySummary => $"Tọa độ ({_dto.X}, {_dto.Y}) • Kích thước {_dto.Width}×{_dto.Height} px";

    public void UpdateFrom(CaptureRegionDto updated)
    {
        _dto = updated;
        OnPropertyChanged(string.Empty);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class HistoryItemViewModel
{
    public HistoryItemViewModel(HistoryEntryDto dto)
    {
        Id = dto.Id;
        TimestampText = dto.TimestampUtc.ToLocalTime().ToString("HH:mm:ss dd/MM/yyyy");
        RegionId = dto.RegionId;
        LanguageDisplay = MainViewModel.FormatLanguageVi(dto.SourceLanguage);
        OcrText = dto.OcrText;
        VietnameseTranslation = dto.VietnameseTranslation;
        Provider = dto.Provider;
    }

    public long Id { get; }
    public string TimestampText { get; }
    public string RegionId { get; }
    public string LanguageDisplay { get; }
    public string OcrText { get; }
    public string VietnameseTranslation { get; }
    public string Provider { get; }
}

public sealed class LiveSubtitleLineViewModel
{
    public LiveSubtitleLineViewModel(SubtitleEventDto sub)
    {
        Sequence = sub.Sequence;
        TimeBadge = sub.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
        OriginalText = sub.OriginalText;
        VietnameseText = sub.VietnameseText;
        MetaBadge = sub.FromCache
            ? $"{sub.Provider} • Cache 0ms"
            : $"{sub.Provider} • {sub.Latencies.OcrMs + sub.Latencies.TranslationMs}ms";
    }

    public ulong Sequence { get; }
    public string TimeBadge { get; }
    public string OriginalText { get; }
    public string VietnameseText { get; }
    public string MetaBadge { get; }
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    public static IReadOnlyList<LanguageOption> SupportedLanguages { get; } =
    [
        new("auto", "Tự động nhận diện (Anh / Nhật / Trung / Hàn)"),
        new("en", "Tiếng Anh (English)"),
        new("ja", "Tiếng Nhật (Japanese)"),
        new("zh", "Tiếng Trung giản thể"),
        new("zh-Hant", "Tiếng Trung phồn thể"),
        new("ko", "Tiếng Hàn (Korean)"),
        new("latin", "Hệ chữ Latinh (Pháp / Đức / TBN / BĐN)"),
    ];

    public static IReadOnlyList<ProviderOption> SupportedProviders { get; } =
    [
        new("edge", "Microsoft Edge Translate (Mặc định • Nhanh, không cần khóa API)"),
        new("mymemory", "MyMemory (Miễn phí • Không cần khóa API)"),
        new("azure", "Azure Translator (REST v3.0 • Hỗ trợ gói F0)"),
        new("google", "Google Cloud Translation (REST v2)"),
    ];

    public static IReadOnlyList<TtsModeOption> SupportedTtsModes { get; } =
    [
        new("edge_hoaimy", "Edge TTS Trực tuyến — Nữ Hoài Mỹ (Mặc định • Không tốn VRAM)"),
        new("edge_namminh", "Edge TTS Trực tuyến — Nam Nam Minh (Không tốn VRAM)"),
        new("auto", "VieNeu-TTS Cục bộ — Tự động (Ưu tiên CUDA, dự phòng CPU)"),
        new("cuda", "VieNeu-TTS Cục bộ — CUDA (PyTorch GPU)"),
        new("cpu", "VieNeu-TTS Cục bộ — CPU (ONNX Runtime)"),
    ];

    public static IReadOnlyList<TtsOverlapOption> SupportedTtsOverlapPolicies { get; } =
    [
        new("skip_to_latest", "⏭️ Ngắt câu cũ, đọc ngay bản dịch mới (Skip • Mặc định)"),
        new("wait_finish", "⏳ Đợi đọc xong câu hiện tại rồi mới đọc bản dịch mới"),
    ];

    public static IReadOnlyList<OverlayThemeOption> SupportedOverlayThemes { get; } =
    [
        new("classic_dark", "Cổ điển tối giản (Nền tối dịu mắt)"),
        new("transparent_clean", "Trong suốt hoàn toàn (Bỏ hộp đen xung quanh)"),
        new("anime_cute", "Cuti Anime / Kawaii 🌸✨ (Viền hồng phấn dễ thương)"),
        new("cyber_neon", "Neon Gaming ⚡ (Viền phát sáng Cyberpunk)"),
        new("cinema_gold", "Điện ảnh Vàng ấm 🎬 (Chữ vàng rạp phim)"),
    ];

    public static IReadOnlyList<OverlayTextColorOption> SupportedOverlayTextColors { get; } =
    [
        new("white", "Trắng sáng sắc nét (Mặc định)"),
        new("warm_gold", "Vàng ấm điện ảnh"),
        new("sakura_pink", "Hồng phấn Kawaii"),
        new("mint_cyan", "Xanh ngọc dịu mắt"),
    ];

    private readonly BackendProcessManager _processManager = new();
    private readonly BackendIpcClient _ipcClient = new();
    private DispatcherQueue? _dispatcher;
    private AppSettingsDto _settings = new();
    private OverlaySettingsDto? _lastAppliedOverlaySettings;
    private List<MonitorInfoDto> _monitors = [];
    private bool _shutdownCompleted;

    private bool _isConnected;
    private bool _monitoringActive;
    private bool _togglingMonitoring;
    private string _currentOriginalText = "Chưa có văn bản nhận dạng.";
    private string _currentVietnameseText = "Chọn một vùng màn hình và nhấn \"Bắt đầu dịch\" để dịch phụ đề sang tiếng Việt.";
    private string _latencySummary = "Độ trễ: —";
    private string _ocrStatusText = "Đang khởi tạo...";
    private string _ttsStatusText = "Edge TTS: Sẵn sàng...";
    private string _gpuSummaryText = "Đang kiểm tra GPU NVIDIA...";
    private string _providerStatusText = "Microsoft Edge Translate (Chưa bắt đầu)";
    private string _monitoringStatusText = "Đã dừng";
    private string? _bannerMessage;
    private bool _bannerIsError;
    private bool _overlayVisible = true;
    private string _defaultNewRegionLanguage = "auto";
    private bool _checkingUpdate;
    private ReleaseUpdateInfo? _latestAvailableUpdate;
    private string _lastUpdateCheckStatusText = $"Phiên bản đang chạy: {AppUpdateService.CurrentVersionTag}";
    private double _previewVietnameseFontSize = 21.0;

    public ObservableCollection<RegionItemViewModel> Regions { get; } = [];
    public ObservableCollection<HistoryItemViewModel> HistoryItems { get; } = [];
    public ObservableCollection<LiveSubtitleLineViewModel> LiveDialogueLines { get; } = [];
    public ObservableCollection<AudioOutputOption> AudioDevices { get; } =
    [
        new(string.Empty, "Thiết bị mặc định của Windows"),
    ];

    public MainViewModel()
    {
        Regions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(EmptyRegionsVisibility));
            OnPropertyChanged(nameof(RegionsListVisibility));
        };
        LiveDialogueLines.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(EmptyLiveLinesVisibility));
            OnPropertyChanged(nameof(LiveLinesListVisibility));
        };
    }

    public event Action<SubtitleEventDto>? SubtitleChangedForOverlay;
    public event Action<OverlaySettingsDto>? OverlaySettingsChanged;
    public event Action? AudioDevicesUpdated;

    public BackendIpcClient Ipc => _ipcClient;
    public IReadOnlyList<MonitorInfoDto> Monitors => _monitors;
    public AppSettingsDto Settings => _settings;

    public bool IsConnected
    {
        get => _isConnected;
        private set => SetField(ref _isConnected, value);
    }

    public bool MonitoringActive
    {
        get => _monitoringActive;
        private set
        {
            if (SetField(ref _monitoringActive, value))
            {
                OnPropertyChanged(nameof(StartStopButtonText));
                MonitoringStatusText = value ? "Đang theo dõi liên tục" : "Đã dừng";
            }
        }
    }

    public string StartStopButtonText => _monitoringActive ? "■ Dừng dịch" : "▶ Bắt đầu dịch";

    public string CurrentOriginalText
    {
        get => _currentOriginalText;
        private set => SetField(ref _currentOriginalText, value);
    }

    public string CurrentVietnameseText
    {
        get => _currentVietnameseText;
        private set => SetField(ref _currentVietnameseText, value);
    }

    public string LatencySummary
    {
        get => _latencySummary;
        private set => SetField(ref _latencySummary, value);
    }

    public string OcrStatusText
    {
        get => _ocrStatusText;
        private set => SetField(ref _ocrStatusText, value);
    }

    public string TtsStatusText
    {
        get => _ttsStatusText;
        private set => SetField(ref _ttsStatusText, value);
    }

    public string GpuSummaryText
    {
        get => _gpuSummaryText;
        private set => SetField(ref _gpuSummaryText, value);
    }

    public string ProviderStatusText
    {
        get => _providerStatusText;
        private set => SetField(ref _providerStatusText, value);
    }

    public string MonitoringStatusText
    {
        get => _monitoringStatusText;
        private set => SetField(ref _monitoringStatusText, value);
    }

    public bool NeedsCloudConsent => !_settings.CloudConsentGranted;
    public Visibility EmptyRegionsVisibility => Regions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RegionsListVisibility => Regions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyLiveLinesVisibility => LiveDialogueLines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LiveLinesListVisibility => LiveDialogueLines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool IsOverlayMoveMode => !_settings.Overlay.LockedClickThrough;
    public string MoveOverlayButtonText => IsOverlayMoveMode ? "✓ Khóa vị trí" : "✥ Di chuyển";
    public bool IsOverlayBorderVisible => _settings.Overlay.ShowBorder;
    public string ToggleOverlayBorderButtonText => _settings.Overlay.ShowBorder ? "🖼️ Ẩn khung rìa" : "🖼️ Hiện khung rìa";
    public bool IsBilingualOverlay => _settings.Overlay.ShowOriginalText;
    public bool IsInstantLowLatencyMode => _settings.InstantStabilization;
    public string InstantModeButtonText => _settings.InstantStabilization ? "⚡ Siêu tốc: Bật" : "⚡ Siêu tốc: Chuẩn";
    public bool IsTtsEnabled => _settings.TtsEnabled;

    public double PreviewVietnameseFontSize
    {
        get => _previewVietnameseFontSize;
        set
        {
            double clamped = Math.Clamp(value, 14.0, 38.0);
            if (SetField(ref _previewVietnameseFontSize, clamped))
            {
                OnPropertyChanged(nameof(PreviewOriginalFontSize));
            }
        }
    }

    public double PreviewOriginalFontSize => Math.Max(12.0, Math.Round(_previewVietnameseFontSize * 0.74));

    public void AdjustPreviewFontSize(double delta)
    {
        PreviewVietnameseFontSize += delta;
    }

    public void ClearLiveLines()
    {
        LiveDialogueLines.Clear();
    }

    public bool OverlayVisible
    {
        get => _overlayVisible;
        set => SetField(ref _overlayVisible, value);
    }

    public string DefaultNewRegionLanguage
    {
        get => _defaultNewRegionLanguage;
        set => SetField(ref _defaultNewRegionLanguage, value);
    }

    public string? BannerMessage
    {
        get => _bannerMessage;
        private set
        {
            if (SetField(ref _bannerMessage, value))
            {
                OnPropertyChanged(nameof(HasBanner));
            }
        }
    }

    public bool HasBanner => !string.IsNullOrWhiteSpace(_bannerMessage);

    public bool BannerIsError
    {
        get => _bannerIsError;
        private set => SetField(ref _bannerIsError, value);
    }

    public void Initialize(DispatcherQueue dispatcher)
    {
        if (_dispatcher is not null)
        {
            return;
        }
        _dispatcher = dispatcher;

        _ipcClient.ConnectionStateChanged += connected => EnqueueUi(() =>
        {
            IsConnected = connected;
            if (connected)
            {
                _ = RefreshStateAsync();
            }
            else
            {
                MonitoringStatusText = "Đang kết nối tiến trình nền...";
                if (!_shutdownCompleted)
                {
                    _ = Task.Run(() => _processManager.EnsureBackendRunning());
                }
            }
        });

        _ipcClient.StateSnapshotReceived += snap => EnqueueUi(() => ApplyStateSnapshot(snap));
        _ipcClient.SubtitleUpdated += sub => EnqueueUi(() => ApplySubtitleUpdate(sub));
        _ipcClient.WorkerStatusUpdated += (ocr, tts) => EnqueueUi(() => ApplyWorkerStates(ocr, tts));
        _ipcClient.SpeechLatencyUpdated += (regId, seq, lat) => EnqueueUi(() =>
        {
            LatencySummary = FormatLatencies(lat, cached: false);
        });
        _ipcClient.PipelineErrorReceived += (code, msgVi) => EnqueueUi(() =>
        {
            ShowBanner(msgVi, isError: true);
        });

        bool launched = _processManager.EnsureBackendRunning();
        if (!launched)
        {
            ShowBanner("Không tìm thấy tệp thực thi LumaTranslate.Backend.exe. Hãy chạy scripts\\build.ps1.", isError: true);
        }
        _ipcClient.StartBackgroundConnection();
    }

    public async Task RefreshStateAsync()
    {
        try
        {
            await _ipcClient.GetStateAsync();
        }
        catch (Exception ex)
        {
            ShowBanner($"Không thể tải trạng thái từ tiến trình nền: {ex.Message}", isError: true);
        }
    }

    private void ApplyStateSnapshot(AppStateSnapshotDto snap)
    {
        MonitoringActive = snap.MonitoringActive;
        _monitors = snap.Monitors;
        _settings = snap.Settings;
        SyncAudioDevices(snap.AudioDevices);
        OnPropertyChanged(nameof(NeedsCloudConsent));
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(IsOverlayMoveMode));
        OnPropertyChanged(nameof(MoveOverlayButtonText));
        OnPropertyChanged(nameof(IsOverlayBorderVisible));
        OnPropertyChanged(nameof(ToggleOverlayBorderButtonText));
        OnPropertyChanged(nameof(IsBilingualOverlay));
        OnPropertyChanged(nameof(IsInstantLowLatencyMode));
        OnPropertyChanged(nameof(InstantModeButtonText));
        OnPropertyChanged(nameof(IsTtsEnabled));
        OnPropertyChanged(nameof(SelectedTtsModeOption));
        OnPropertyChanged(nameof(TtsOverlapQuickButtonText));
        OnPropertyChanged(nameof(CurrentOverlayThemeDisplay));

        // Sync region collection preserving UI selection where possible
        var incomingById = snap.Regions.ToDictionary(r => r.Id);
        for (int i = Regions.Count - 1; i >= 0; i--)
        {
            if (!incomingById.ContainsKey(Regions[i].Id))
            {
                Regions.RemoveAt(i);
            }
        }
        foreach (var dto in snap.Regions)
        {
            var existing = Regions.FirstOrDefault(r => r.Id == dto.Id);
            if (existing is not null)
            {
                existing.UpdateFrom(dto);
            }
            else
            {
                Regions.Add(new RegionItemViewModel(dto));
            }
        }

        ProviderStatusText = string.IsNullOrWhiteSpace(snap.ProviderStatus)
            ? FormatProviderName(_settings.ActiveProvider)
            : snap.ProviderStatus;

        if (snap.Gpu.GpuAvailable)
        {
            GpuSummaryText =
                $"{snap.Gpu.GpuName} • VRAM trống {snap.Gpu.VramFreeMb}/{snap.Gpu.VramTotalMb} MB (Driver {snap.Gpu.DriverVersion})";
        }
        else
        {
            GpuSummaryText = "Không phát hiện GPU NVIDIA (Đang dùng chế độ dự phòng CPU)";
        }

        ApplyWorkerStates(snap.OcrWorker, snap.TtsWorker);

        if (snap.CurrentSubtitle is not null)
        {
            ApplySubtitleUpdate(snap.CurrentSubtitle, notifyOverlay: false);
        }

        if (_lastAppliedOverlaySettings is null || !_settings.Overlay.ContentEquals(_lastAppliedOverlaySettings))
        {
            _lastAppliedOverlaySettings = _settings.Overlay.Clone();
            OverlaySettingsChanged?.Invoke(_settings.Overlay.Clone());
        }
    }

    public void UpdateOverlayBoundsFromUser(int x, int y, uint width, uint height)
    {
        _settings.Overlay.X = x;
        _settings.Overlay.Y = y;
        _settings.Overlay.Width = width;
        _settings.Overlay.Height = height;
        _lastAppliedOverlaySettings = _settings.Overlay.Clone();
    }

    private void ApplyWorkerStates(WorkerRuntimeStateDto ocr, WorkerRuntimeStateDto tts)
    {
        string ocrDev = (ocr.ExecutionDevice ?? string.Empty).Trim().ToLowerInvariant();
        if (ocrDev == "windows-ocr-warming-paddle")
        {
            OcrStatusText = "Windows 11 OCR (Đọc tức thì • Đang nạp thêm PP-OCRv5 GPU...)";
        }
        else if (ocrDev == "windows-ocr")
        {
            OcrStatusText = "Windows 11 OCR Tích hợp (Sẵn sàng tức thì • Chế độ Online không cần Python)";
        }
        else
        {
            OcrStatusText = FormatWorkerStateVi("PP-OCRv5 Mobile", ocr);
        }

        string ttsDev = (tts.ExecutionDevice ?? string.Empty).Trim().ToLowerInvariant();
        if (ttsDev.StartsWith("edge"))
        {
            if (!string.IsNullOrWhiteSpace(tts.LastError))
            {
                TtsStatusText = $"Edge TTS Trực tuyến (Lỗi: {tts.LastError})";
            }
            else if (ttsDev == "edge-namminh")
            {
                TtsStatusText = "Edge TTS Trực tuyến (Giọng Nam: Nam Minh • Sẵn sàng tức thì)";
            }
            else
            {
                TtsStatusText = "Edge TTS Trực tuyến (Giọng Nữ: Hoài Mỹ • Sẵn sàng tức thì)";
            }
        }
        else
        {
            TtsStatusText = FormatWorkerStateVi("VieNeu-TTS v3 Turbo", tts);
        }
    }

    private static string FormatWorkerStateVi(string modelTitle, WorkerRuntimeStateDto state)
    {
        if (!string.IsNullOrWhiteSpace(state.LastError))
        {
            return $"{modelTitle} (Lỗi: {state.LastError})";
        }
        string devLower = (state.ExecutionDevice ?? "initializing").Trim().ToLowerInvariant();
        if (!state.Ready || devLower == "initializing")
        {
            return $"{modelTitle} (Đang nạp mô hình AI...)";
        }
        string devUpper = devLower.ToUpperInvariant();
        return state.FallbackReason is null
            ? $"{modelTitle} ({devUpper} • Sẵn sàng)"
            : $"{modelTitle} ({devUpper} • Dự phòng: {state.FallbackReason})";
    }

    private void ApplySubtitleUpdate(SubtitleEventDto sub, bool notifyOverlay = true)
    {
        CurrentOriginalText = sub.OriginalText;
        CurrentVietnameseText = sub.VietnameseText;
        ProviderStatusText = sub.FromCache
            ? $"{sub.Provider} (Bộ nhớ đệm)"
            : sub.Provider;
        LatencySummary = FormatLatencies(sub.Latencies, sub.FromCache);

        if (!string.IsNullOrWhiteSpace(sub.VietnameseText)
            && (LiveDialogueLines.Count == 0 || LiveDialogueLines[0].Sequence != sub.Sequence))
        {
            LiveDialogueLines.Insert(0, new LiveSubtitleLineViewModel(sub));
            while (LiveDialogueLines.Count > 25)
            {
                LiveDialogueLines.RemoveAt(LiveDialogueLines.Count - 1);
            }
        }

        if (notifyOverlay)
        {
            SubtitleChangedForOverlay?.Invoke(sub);
        }
    }

    private static string FormatLatencies(StageLatenciesDto lat, bool cached)
    {
        string transTag = cached ? "0ms (cache)" : $"{lat.TranslationMs}ms";
        string ttsTag = lat.FirstAudioMs.HasValue
            ? $" • Âm thanh đầu: {lat.FirstAudioMs.Value}ms"
            : string.Empty;
        return $"Chụp: {lat.CaptureMs}ms • OCR: {lat.OcrMs}ms • Ổn định: {lat.StabilizationMs}ms • Dịch: {transTag}{ttsTag}";
    }

    public async Task GrantCloudConsentAsync()
    {
        _settings.CloudConsentGranted = true;
        await SaveSettingsAsync(_settings, "Đã xác nhận quyền riêng tư cho dịch đám mây.");
    }

    public async Task SaveSettingsAsync(AppSettingsDto updated, string? successNotice = null)
    {
        try
        {
            IpcServerEnvelope resp = await _ipcClient.UpdateSettingsAsync(updated);
            if (resp.Ok == false)
            {
                ShowBanner(resp.Error ?? "Không thể lưu cài đặt.", isError: true);
                return;
            }
            if (!string.IsNullOrWhiteSpace(successNotice))
            {
                ShowBanner(successNotice, isError: false);
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi lưu cài đặt: {ex.Message}", isError: true);
        }
    }

    public async Task AddOrUpdateRegionAsync(CaptureRegionDto region)
    {
        try
        {
            IpcServerEnvelope resp = await _ipcClient.UpsertRegionAsync(region);
            if (resp.Ok == false)
            {
                ShowBanner(resp.Error ?? "Vùng chọn không hợp lệ.", isError: true);
            }
            else
            {
                ClearBanner();
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi cập nhật vùng màn hình: {ex.Message}", isError: true);
        }
    }

    public async Task DeleteRegionAsync(string regionId)
    {
        try
        {
            await _ipcClient.DeleteRegionAsync(regionId);
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi xóa vùng: {ex.Message}", isError: true);
        }
    }

    public async Task SetRegionEnabledAsync(string regionId, bool enabled)
    {
        try
        {
            await _ipcClient.SetRegionEnabledAsync(regionId, enabled);
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi bật/tắt vùng: {ex.Message}", isError: true);
        }
    }

    public async Task SetRegionLanguageAsync(string regionId, string languageCode)
    {
        RegionItemViewModel? existing = Regions.FirstOrDefault(r => r.Id == regionId);
        if (existing is null || string.Equals(existing.SourceLanguage, languageCode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        CaptureRegionDto src = existing.Dto;
        var updated = new CaptureRegionDto
        {
            Id = src.Id,
            Name = src.Name,
            MonitorId = src.MonitorId,
            X = src.X,
            Y = src.Y,
            Width = src.Width,
            Height = src.Height,
            DpiScale = src.DpiScale,
            SourceLanguage = languageCode,
            Enabled = src.Enabled,
        };
        DefaultNewRegionLanguage = languageCode;
        await AddOrUpdateRegionAsync(updated);
    }

    public string CurrentOverlayThemeDisplay =>
        SupportedOverlayThemes
            .FirstOrDefault(t => string.Equals(t.Id, _settings.Overlay.Theme, StringComparison.OrdinalIgnoreCase))
            ?.DisplayVi
        ?? SupportedOverlayThemes[0].DisplayVi;

    public string AppVersionText => AppUpdateService.CurrentVersionTag;
    public ReleaseUpdateInfo? LatestAvailableUpdate => _latestAvailableUpdate;
    public bool HasAvailableUpdate => _latestAvailableUpdate is not null;
    public Visibility AvailableUpdateButtonVisibility =>
        _latestAvailableUpdate is not null ? Visibility.Visible : Visibility.Collapsed;

    public string TopBarUpdateButtonText => _checkingUpdate
        ? "⏳ Kiểm tra..."
        : (_latestAvailableUpdate is not null
            ? $"⬆️ {_latestAvailableUpdate.TagName}"
            : $"🔄 {AppVersionText}");

    public string LastUpdateCheckStatusText
    {
        get => _lastUpdateCheckStatusText;
        private set => SetField(ref _lastUpdateCheckStatusText, value);
    }

    public async Task<UpdateCheckResult> CheckForAppUpdatesAsync(
        bool interactiveFeedback = true,
        bool? includePrereleasesOverride = null)
    {
        _checkingUpdate = true;
        OnPropertyChanged(nameof(TopBarUpdateButtonText));
        LastUpdateCheckStatusText = "Đang kết nối GitHub Releases để kiểm tra phiên bản mới...";

        try
        {
            UpdateCheckResult res = await AppUpdateService.CheckForUpdatesAsync(includePrereleasesOverride);
            EnqueueUi(() =>
            {
                _latestAvailableUpdate = res.IsUpdateAvailable ? res.LatestRelease : null;
                LastUpdateCheckStatusText = res.StatusMessageVi;
                OnPropertyChanged(nameof(LatestAvailableUpdate));
                OnPropertyChanged(nameof(HasAvailableUpdate));
                OnPropertyChanged(nameof(AvailableUpdateButtonVisibility));
                OnPropertyChanged(nameof(TopBarUpdateButtonText));

                if (interactiveFeedback && !res.IsUpdateAvailable)
                {
                    ShowBanner(res.StatusMessageVi, isError: !res.Success);
                }
                else if (!interactiveFeedback && res.IsUpdateAvailable && res.LatestRelease is not null)
                {
                    ShowBanner(
                        $"Đã có phiên bản mới {res.LatestRelease.TagName}! Nhấn nút '⬆️ Bản mới {res.LatestRelease.TagName}' ở góc phải trên cùng để xem chi tiết & cập nhật tự động.",
                        isError: false);
                }
            });
            return res;
        }
        finally
        {
            EnqueueUi(() =>
            {
                _checkingUpdate = false;
                OnPropertyChanged(nameof(TopBarUpdateButtonText));
            });
        }
    }

    private void SyncAudioDevices(IReadOnlyList<AudioOutputDeviceDto>? devices)
    {
        var desired = new List<AudioOutputOption>
        {
            new(string.Empty, "Thiết bị mặc định của Windows"),
        };

        if (devices is not null)
        {
            foreach (var d in devices)
            {
                if (string.IsNullOrWhiteSpace(d.Id))
                {
                    continue;
                }
                string label = d.IsDefault
                    ? $"🔊 {d.Name} (Đang là mặc định hệ thống)"
                    : $"🔈 {d.Name}";
                desired.Add(new AudioOutputOption(d.Id, label));
            }
        }

        // Preserve any saved device name even if temporarily unplugged
        if (!string.IsNullOrWhiteSpace(_settings.AudioOutputDevice)
            && !desired.Any(o => string.Equals(o.Id, _settings.AudioOutputDevice, StringComparison.OrdinalIgnoreCase)))
        {
            desired.Add(new AudioOutputOption(_settings.AudioOutputDevice, $"🔈 {_settings.AudioOutputDevice} (Đã lưu)"));
        }

        bool changed = desired.Count != AudioDevices.Count
            || desired.Zip(AudioDevices).Any(pair => pair.First != pair.Second);

        if (changed)
        {
            AudioDevices.Clear();
            foreach (var item in desired)
            {
                AudioDevices.Add(item);
            }
        }
        AudioDevicesUpdated?.Invoke();
    }

    public async Task RefreshAudioDevicesAsync()
    {
        try
        {
            IpcServerEnvelope resp = await _ipcClient.ListAudioDevicesAsync();
            if (resp.Ok == true && resp.AudioDevices is not null)
            {
                EnqueueUi(() => SyncAudioDevices(resp.AudioDevices));
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Không thể làm mới danh sách loa/tai nghe: {ex.Message}", isError: true);
        }
    }

    public async Task RestartBackendIfEnvironmentChangedAsync()
    {
        await _processManager.RestartIfEnvironmentChangedAsync(_ipcClient);
    }

    public void PreviewOverlaySettings(OverlaySettingsDto preview)
    {
        App.MainWindowInstance?.SetSubtitleOverlayVisibility(true);
        _lastAppliedOverlaySettings = preview.Clone();
        OverlaySettingsChanged?.Invoke(preview.Clone());
    }

    public async Task SetOverlayThemeQuickAsync(string themeId)
    {
        _settings.Overlay.Theme = themeId;
        App.MainWindowInstance?.SetSubtitleOverlayVisibility(true);
        _lastAppliedOverlaySettings = _settings.Overlay.Clone();
        OnPropertyChanged(nameof(CurrentOverlayThemeDisplay));
        OverlaySettingsChanged?.Invoke(_settings.Overlay.Clone());

        string themeLabel = SupportedOverlayThemes
            .FirstOrDefault(t => string.Equals(t.Id, themeId, StringComparison.OrdinalIgnoreCase))
            ?.DisplayVi ?? themeId;
        await SaveSettingsAsync(_settings, $"Đã đổi phong cách khung Vietsub: {themeLabel}");
    }

    public async Task CycleOverlayThemeQuickAsync()
    {
        int idx = 0;
        for (int i = 0; i < SupportedOverlayThemes.Count; i++)
        {
            if (string.Equals(SupportedOverlayThemes[i].Id, _settings.Overlay.Theme, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        string nextTheme = SupportedOverlayThemes[(idx + 1) % SupportedOverlayThemes.Count].Id;
        await SetOverlayThemeQuickAsync(nextTheme);
    }

    public async Task ToggleOverlayBorderQuickAsync()
    {
        _settings.Overlay.ShowBorder = !_settings.Overlay.ShowBorder;
        App.MainWindowInstance?.SetSubtitleOverlayVisibility(true);
        _lastAppliedOverlaySettings = _settings.Overlay.Clone();
        OnPropertyChanged(nameof(IsOverlayBorderVisible));
        OnPropertyChanged(nameof(ToggleOverlayBorderButtonText));
        OverlaySettingsChanged?.Invoke(_settings.Overlay.Clone());

        string msg = _settings.Overlay.ShowBorder
            ? "Đã hiện lại khung rìa của ô phụ đề Vietsub."
            : "Đã ẩn khung rìa của ô phụ đề Vietsub! (Mẹo: Đổi kiểu sang 'Trong suốt hoàn toàn' nếu bạn muốn bỏ cả nền mờ đen).";
        await SaveSettingsAsync(_settings, msg);
    }

    public async Task ToggleBilingualOverlayQuickAsync()
    {
        _settings.Overlay.ShowOriginalText = !_settings.Overlay.ShowOriginalText;
        App.MainWindowInstance?.SetSubtitleOverlayVisibility(true);
        _lastAppliedOverlaySettings = _settings.Overlay.Clone();
        OnPropertyChanged(nameof(IsBilingualOverlay));
        OverlaySettingsChanged?.Invoke(_settings.Overlay.Clone());

        string msg = _settings.Overlay.ShowOriginalText
            ? "Đã bật chế độ Song ngữ trên ô Vietsub (hiện cả câu gốc và câu dịch)."
            : "Đã tắt dòng chữ gốc trên ô Vietsub (chỉ hiện tiếng Việt gọn gàng).";
        await SaveSettingsAsync(_settings, msg);
    }

    public async Task ToggleInstantLowLatencyQuickAsync()
    {
        _settings.InstantStabilization = !_settings.InstantStabilization;
        if (_settings.InstantStabilization && _settings.MonitoringIntervalMs > 100)
        {
            _settings.MonitoringIntervalMs = 80;
        }
        OnPropertyChanged(nameof(IsInstantLowLatencyMode));
        OnPropertyChanged(nameof(InstantModeButtonText));

        string msg = _settings.InstantStabilization
            ? "⚡ Đã bật Chế độ Siêu tốc (0ms chờ ổn định • Chu kỳ quét 80ms) — dịch ngay từ khung hình đầu tiên!"
            : "Đã chuyển về Chế độ Ổn định Chuẩn (chống dịch dở câu khi game chạy hiệu ứng chữ chạy từ từ).";
        await SaveSettingsAsync(_settings, msg);
    }

    public async Task TranslateOnceQuickAsync()
    {
        try
        {
            ClearBanner();
            IpcServerEnvelope resp = await _ipcClient.TranslateOnceAsync();
            if (resp.Ok == false)
            {
                ShowBanner(resp.Error ?? "Không thể chụp và dịch tức thì.", isError: true);
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi dịch tức thì: {ex.Message}", isError: true);
        }
    }

    public async Task ApplyLayoutEditorChangesAsync(LayoutEditorResult result)
    {
        if (!result.Saved)
        {
            return;
        }

        try
        {
            foreach (string delId in result.DeletedRegionIds.Distinct())
            {
                await _ipcClient.DeleteRegionAsync(delId);
            }

            foreach (CaptureRegionDto region in result.Regions)
            {
                await _ipcClient.UpsertRegionAsync(region);
            }

            _settings.Overlay = result.Overlay.Clone();
            _lastAppliedOverlaySettings = _settings.Overlay.Clone();
            OnPropertyChanged(nameof(IsOverlayBorderVisible));
            OnPropertyChanged(nameof(ToggleOverlayBorderButtonText));
            OnPropertyChanged(nameof(CurrentOverlayThemeDisplay));
            OnPropertyChanged(nameof(IsOverlayMoveMode));
            OnPropertyChanged(nameof(MoveOverlayButtonText));
            OverlaySettingsChanged?.Invoke(_settings.Overlay.Clone());

            await SaveSettingsAsync(
                _settings,
                $"✓ Đã lưu bố cục trực quan ({result.Regions.Count} chỗ đọc OCR & ô hiện bản dịch Vietsub)!");
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi lưu bố cục trực quan: {ex.Message}", isError: true);
        }
    }

    public async Task ResetOverlayPositionToBottomCenterAsync()
    {
        MonitorInfoDto? primary = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();
        int monX;
        int monY;
        int monW;
        int monH;
        if (primary is not null && primary.Width > 200 && primary.Height > 200)
        {
            monX = primary.X;
            monY = primary.Y;
            monW = (int)primary.Width;
            monH = (int)primary.Height;
        }
        else
        {
            (monX, monY, monW, monH) = Win32WindowInterop.GetVirtualScreenBounds();
        }

        uint targetW = (uint)Math.Clamp(monW - 360, 520, 960);
        uint targetH = 152u;
        int targetX = monX + Math.Max(20, (monW - (int)targetW) / 2);
        int targetY = monY + Math.Max(60, monH - (int)targetH - 110);

        _settings.Overlay.X = targetX;
        _settings.Overlay.Y = targetY;
        _settings.Overlay.Width = targetW;
        _settings.Overlay.Height = targetH;
        _settings.Overlay.LockedClickThrough = false;

        App.MainWindowInstance?.SetSubtitleOverlayVisibility(true);
        _lastAppliedOverlaySettings = _settings.Overlay.Clone();
        OnPropertyChanged(nameof(IsOverlayMoveMode));
        OnPropertyChanged(nameof(MoveOverlayButtonText));
        OverlaySettingsChanged?.Invoke(_settings.Overlay.Clone());

        await SaveSettingsAsync(
            _settings,
            "Đã đưa khung Vietsub về chính giữa phía dưới màn hình và mở khóa để bạn tự do kéo thả!");
    }

    public async Task SetOverlayMoveModeAsync(bool allowMove)
    {
        _settings.Overlay.LockedClickThrough = !allowMove;
        if (allowMove)
        {
            App.MainWindowInstance?.SetSubtitleOverlayVisibility(true);
        }
        _lastAppliedOverlaySettings = _settings.Overlay.Clone();
        OnPropertyChanged(nameof(IsOverlayMoveMode));
        OnPropertyChanged(nameof(MoveOverlayButtonText));
        OverlaySettingsChanged?.Invoke(_settings.Overlay.Clone());

        string notice = allowMove
            ? "Đã mở khóa khung Vietsub: giữ chuột bất kỳ đâu trên khung để kéo di chuyển hoặc kéo góc ↘ để đổi cỡ!"
            : "Đã khóa cố định vị trí khung Vietsub (chế độ xuyên chuột).";
        await SaveSettingsAsync(_settings, notice);
    }

    public TtsModeOption SelectedTtsModeOption =>
        SupportedTtsModes.FirstOrDefault(
            m => string.Equals(m.Id, _settings.TtsExecutionMode, StringComparison.OrdinalIgnoreCase))
        ?? SupportedTtsModes[0];

    public async Task SetTtsModeQuickAsync(string modeId)
    {
        if (string.IsNullOrWhiteSpace(modeId)
            || string.Equals(_settings.TtsExecutionMode, modeId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _settings.TtsExecutionMode = modeId;
        OnPropertyChanged(nameof(SelectedTtsModeOption));

        string modeLabel = SupportedTtsModes
            .FirstOrDefault(m => string.Equals(m.Id, modeId, StringComparison.OrdinalIgnoreCase))
            ?.DisplayVi ?? modeId;
        await SaveSettingsAsync(_settings, $"Đã lưu giọng đọc TTS mặc định: {modeLabel}");
    }

    public async Task SetTtsEnabledQuickAsync(bool enabled)
    {
        if (_settings.TtsEnabled == enabled)
        {
            return;
        }
        _settings.TtsEnabled = enabled;
        OnPropertyChanged(nameof(IsTtsEnabled));
        await SaveSettingsAsync(_settings);
    }

    public string TtsOverlapQuickButtonText =>
        string.Equals(_settings.TtsOverlapPolicy, "wait_finish", StringComparison.OrdinalIgnoreCase)
            ? "⏳ Đợi đọc xong"
            : "⏭️ Skip đọc câu mới";

    public async Task ToggleTtsOverlapPolicyQuickAsync()
    {
        bool currentlyWait = string.Equals(
            _settings.TtsOverlapPolicy,
            "wait_finish",
            StringComparison.OrdinalIgnoreCase);

        _settings.TtsOverlapPolicy = currentlyWait ? "skip_to_latest" : "wait_finish";
        OnPropertyChanged(nameof(TtsOverlapQuickButtonText));

        string notice = currentlyWait
            ? "Chế độ đọc TTS: Ngắt câu cũ để đọc ngay bản dịch mới nhất."
            : "Chế độ đọc TTS: Đợi đọc hết câu hiện tại rồi mới đọc bản dịch tiếp theo.";
        await SaveSettingsAsync(_settings, notice);
    }

    public async Task<(bool Ok, string MessageVi)> TestTtsPlaybackAsync(
        string? sampleText = null,
        string? deviceOverride = null,
        float? volumeOverride = null,
        string? modeOverride = null,
        bool chimeOnly = false)
    {
        try
        {
            if (!_ipcClient.IsConnected && !_shutdownCompleted)
            {
                _processManager.EnsureBackendRunning();
                for (int i = 0; i < 20 && !_ipcClient.IsConnected; i++)
                {
                    await Task.Delay(100);
                }
            }

            string? wireDevice = deviceOverride is null
                ? null
                : (string.IsNullOrWhiteSpace(deviceOverride) ? "default" : deviceOverride);

            IpcServerEnvelope resp = await _ipcClient.TestTtsAsync(
                sampleText,
                wireDevice,
                volumeOverride,
                modeOverride,
                chimeOnly);

            if (resp.Ok == true)
            {
                string targetLabel = string.IsNullOrWhiteSpace(deviceOverride)
                    ? "thiết bị mặc định của Windows"
                    : deviceOverride;
                return chimeOnly
                    ? (true, $"✓ Đang phát âm báo kiểm tra ra: {targetLabel}.")
                    : (true, $"✓ Đang phát giọng đọc tiếng Việt ra: {targetLabel}.");
            }
            return (false, resp.Error ?? "Không thể phát âm thanh thử nghiệm.");
        }
        catch (Exception ex)
        {
            return (false, $"Lỗi kiểm tra âm thanh đầu ra: {ex.Message}");
        }
    }

    public async Task ToggleMonitoringAsync()
    {
        if (_togglingMonitoring)
        {
            return;
        }
        _togglingMonitoring = true;
        try
        {
            ClearBanner();
            if (MonitoringActive)
            {
                await _ipcClient.StopMonitoringAsync();
            }
            else
            {
                IpcServerEnvelope resp = await _ipcClient.StartMonitoringAsync();
                if (resp.Ok == false)
                {
                    ShowBanner(resp.Error ?? "Không thể bắt đầu dịch.", isError: true);
                }
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi điều khiển theo dõi: {ex.Message}", isError: true);
        }
        finally
        {
            _togglingMonitoring = false;
        }
    }

    public async Task LoadHistoryAsync(string? searchQuery = null)
    {
        try
        {
            IpcServerEnvelope resp = await _ipcClient.QueryHistoryAsync(searchQuery, 200, 0);
            if (resp.Ok == true && resp.History is not null)
            {
                EnqueueUi(() =>
                {
                    HistoryItems.Clear();
                    foreach (var item in resp.History)
                    {
                        HistoryItems.Add(new HistoryItemViewModel(item));
                    }
                });
            }
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi tải lịch sử hội thoại: {ex.Message}", isError: true);
        }
    }

    public async Task ClearHistoryAsync()
    {
        try
        {
            await _ipcClient.ClearHistoryAsync();
            EnqueueUi(() => HistoryItems.Clear());
            ShowBanner("Đã xóa toàn bộ lịch sử hội thoại.", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi xóa lịch sử: {ex.Message}", isError: true);
        }
    }

    public async Task ClearCacheAsync()
    {
        try
        {
            await _ipcClient.ClearCacheAsync();
            ShowBanner("Đã xóa bộ nhớ đệm bản dịch.", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"Lỗi xóa bộ nhớ đệm: {ex.Message}", isError: true);
        }
    }

    public async Task<(bool Ok, string MessageVi)> TestProviderConnectionAsync(
        string providerId,
        AppSettingsDto draftSettings)
    {
        try
        {
            IpcServerEnvelope resp = await _ipcClient.TestTranslationAsync(providerId, draftSettings);
            if (resp.Ok == true && resp.TestTranslationResult is not null)
            {
                var r = resp.TestTranslationResult;
                return (true, $"Kết nối {r.Provider} thành công ({r.LatencyMs} ms): \"{r.VietnameseOutput}\"");
            }
            return (false, resp.Error ?? "Kiểm tra kết nối thất bại.");
        }
        catch (Exception ex)
        {
            return (false, $"Lỗi kiểm tra kết nối: {ex.Message}");
        }
    }

    public void ShowBanner(string message, bool isError)
    {
        EnqueueUi(() =>
        {
            BannerIsError = isError;
            BannerMessage = message;
        });
    }

    public void ClearBanner() => EnqueueUi(() => BannerMessage = null);

    public async Task ShutdownAsync()
    {
        if (_shutdownCompleted)
        {
            return;
        }
        _shutdownCompleted = true;
        await _ipcClient.RequestBackendShutdownAsync();
        await _ipcClient.DisposeAsync();
        await _processManager.ShutdownAsync();
    }

    public static string FormatLanguageVi(string code) =>
        code.ToLowerInvariant() switch
        {
            "ja" or "japan" => "Tiếng Nhật",
            "en" or "english" => "Tiếng Anh",
            "zh" or "zh-cn" or "ch" => "Tiếng Trung (Giản thể)",
            "zh-hant" or "zh-tw" or "chinese_cht" => "Tiếng Trung (Phồn thể)",
            "ko" or "korean" => "Tiếng Hàn",
            "latin" => "Hệ chữ Latinh",
            _ => "Tự động",
        };

    public static string FormatProviderName(string id) =>
        id.ToLowerInvariant() switch
        {
            "edge" => "Microsoft Edge Translate",
            "azure" => "Azure Translator",
            "google" => "Google Cloud Translation",
            _ => "MyMemory",
        };

    private void EnqueueUi(DispatcherQueueHandler callback)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            callback();
        }
        else
        {
            _dispatcher.TryEnqueue(callback);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
