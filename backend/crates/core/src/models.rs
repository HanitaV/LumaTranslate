use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum TranslationProviderKind {
    Edge,
    MyMemory,
    Azure,
    Google,
}

impl Default for TranslationProviderKind {
    fn default() -> Self {
        Self::Edge
    }
}

impl TranslationProviderKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Edge => "edge",
            Self::MyMemory => "mymemory",
            Self::Azure => "azure",
            Self::Google => "google",
        }
    }

    pub fn display_name(self) -> &'static str {
        match self {
            Self::Edge => "Microsoft Edge Translate",
            Self::MyMemory => "MyMemory",
            Self::Azure => "Azure Translator",
            Self::Google => "Google Cloud Translation",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum TtsExecutionMode {
    #[serde(rename = "edge_hoaimy")]
    EdgeHoaiMy,
    #[serde(rename = "edge_namminh")]
    EdgeNamMinh,
    #[serde(rename = "auto")]
    Auto,
    #[serde(rename = "cuda")]
    Cuda,
    #[serde(rename = "cpu")]
    Cpu,
}

impl Default for TtsExecutionMode {
    fn default() -> Self {
        Self::EdgeHoaiMy
    }
}

impl TtsExecutionMode {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::EdgeHoaiMy => "edge_hoaimy",
            Self::EdgeNamMinh => "edge_namminh",
            Self::Auto => "auto",
            Self::Cuda => "cuda",
            Self::Cpu => "cpu",
        }
    }

    pub fn is_edge_online(self) -> bool {
        matches!(self, Self::EdgeHoaiMy | Self::EdgeNamMinh)
    }

    pub fn edge_voice_name(self) -> Option<&'static str> {
        match self {
            Self::EdgeHoaiMy => Some("vi-VN-HoaiMyNeural"),
            Self::EdgeNamMinh => Some("vi-VN-NamMinhNeural"),
            _ => None,
        }
    }

    pub fn edge_device_label(self) -> Option<&'static str> {
        match self {
            Self::EdgeHoaiMy => Some("edge-hoaimy"),
            Self::EdgeNamMinh => Some("edge-namminh"),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum TtsOverlapPolicy {
    /// Interrupt current speech immediately and speak the newest translation (`latest-subtitle-wins`).
    #[default]
    SkipToLatest,
    /// Wait until the current translation finishes playing before speaking the next translation.
    WaitFinish,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CaptureRegion {
    pub id: String,
    pub name: String,
    pub monitor_id: String,
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub dpi_scale: f64,
    pub source_language: String,
    pub enabled: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct MonitorInfo {
    pub id: String,
    pub name: String,
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub dpi_scale: f64,
    pub is_primary: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AudioOutputDeviceInfo {
    pub id: String,
    pub name: String,
    pub is_default: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct OverlaySettings {
    pub font_size: f64,
    pub opacity: f64,
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub locked_click_through: bool,
    pub theme: String,
    pub background_opacity: f64,
    pub show_border: bool,
    pub text_color: String,
    #[serde(default)]
    pub show_original_text: bool,
}

impl Default for OverlaySettings {
    fn default() -> Self {
        Self {
            font_size: 24.0,
            opacity: 0.95,
            x: 260,
            y: 780,
            width: 960,
            height: 155,
            locked_click_through: false,
            theme: "classic_dark".to_string(),
            background_opacity: 0.78,
            show_border: true,
            text_color: "white".to_string(),
            show_original_text: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct ProviderCredentials {
    pub mymemory_email: Option<String>,
    pub azure_api_key: Option<String>,
    pub azure_region: Option<String>,
    pub azure_endpoint: Option<String>,
    pub google_api_key: Option<String>,
}

impl Default for ProviderCredentials {
    fn default() -> Self {
        Self {
            mymemory_email: None,
            azure_api_key: None,
            azure_region: None,
            azure_endpoint: None,
            google_api_key: None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct AppSettings {
    pub monitoring_interval_ms: u64,
    #[serde(default)]
    pub instant_stabilization: bool,
    pub active_provider: TranslationProviderKind,
    pub fallback_providers: Vec<TranslationProviderKind>,
    pub credentials: ProviderCredentials,
    pub cloud_consent_granted: bool,
    pub tts_enabled: bool,
    pub tts_volume: f32,
    pub tts_execution_mode: TtsExecutionMode,
    #[serde(default)]
    pub tts_overlap_policy: TtsOverlapPolicy,
    #[serde(default)]
    pub audio_output_device: Option<String>,
    pub overlay: OverlaySettings,
}

impl Default for AppSettings {
    fn default() -> Self {
        Self {
            monitoring_interval_ms: 100, // 10 checks/sec low-latency default (FrameDiff skips static frames in <0.1ms)
            instant_stabilization: false,
            active_provider: TranslationProviderKind::Edge,
            fallback_providers: vec![TranslationProviderKind::MyMemory],
            credentials: ProviderCredentials::default(),
            cloud_consent_granted: false,
            tts_enabled: true,
            tts_volume: 1.0,
            tts_execution_mode: TtsExecutionMode::EdgeHoaiMy,
            tts_overlap_policy: TtsOverlapPolicy::SkipToLatest,
            audio_output_device: None,
            overlay: OverlaySettings::default(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, Default)]
pub struct GpuTelemetry {
    pub gpu_available: bool,
    pub gpu_name: Option<String>,
    pub driver_version: Option<String>,
    pub vram_total_mb: u64,
    pub vram_used_mb: u64,
    pub vram_free_mb: u64,
    pub gpu_utilization_pct: Option<u32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WorkerRuntimeState {
    pub ready: bool,
    pub execution_device: String,
    pub fallback_reason: Option<String>,
    pub restart_count: u32,
    pub last_error: Option<String>,
}

impl Default for WorkerRuntimeState {
    fn default() -> Self {
        Self {
            ready: false,
            execution_device: "initializing".to_string(),
            fallback_reason: None,
            restart_count: 0,
            last_error: None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, Default)]
pub struct StageLatenciesMs {
    pub capture_ms: u64,
    pub ocr_ms: u64,
    pub stabilization_ms: u64,
    pub translation_ms: u64,
    pub tts_synthesis_ms: Option<u64>,
    pub first_audio_ms: Option<u64>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct OcrRecognitionOutput {
    pub region_id: String,
    pub sequence: u64,
    pub source_language: String,
    pub text: String,
    pub confidence: f32,
    pub inference_device: String,
    pub latency_ms: u64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SubtitleEvent {
    pub region_id: String,
    pub sequence: u64,
    pub source_language: String,
    pub original_text: String,
    pub vietnamese_text: String,
    pub provider: String,
    pub from_cache: bool,
    pub ocr_device: String,
    pub tts_device: String,
    pub latencies: StageLatenciesMs,
    pub timestamp_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HistoryEntry {
    pub id: i64,
    pub timestamp_utc: DateTime<Utc>,
    pub region_id: String,
    pub source_language: String,
    pub ocr_text: String,
    pub vietnamese_translation: String,
    pub provider: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AppStateSnapshot {
    pub monitoring_active: bool,
    pub regions: Vec<CaptureRegion>,
    pub monitors: Vec<MonitorInfo>,
    pub settings: AppSettings,
    pub gpu: GpuTelemetry,
    pub ocr_worker: WorkerRuntimeState,
    pub tts_worker: WorkerRuntimeState,
    pub current_subtitle: Option<SubtitleEvent>,
    pub provider_status: String,
    pub overlay_capture_excluded: bool,
    #[serde(default)]
    pub audio_devices: Vec<AudioOutputDeviceInfo>,
}
