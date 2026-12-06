//! Comprehensive integration tests covering all required real-time pipeline scenarios:
//! - English, Japanese, Chinese, and Korean subtitle streams
//! - Gradually appearing typewriter text
//! - Repeated subtitles (cache hit without re-querying cloud provider)
//! - Multiple concurrent regions
//! - Rapid subtitle replacement & out-of-order cloud response stale protection
//! - Translation timeout, offline error, and cloud quota exhaustion
//! - OCR worker crash & automatic recovery
//! - Immediate stop during active TTS playback

use async_trait::async_trait;
use luma_app::{CoordinatorIpcAdapter, PipelineCoordinator};
use luma_capture::{CaptureError, CroppedFrame, ScreenCapturer};
use luma_core::{
    AppSettings, CaptureRegion, GpuTelemetry, IpcRequest, IpcServerMessage, MonitorInfo,
    OcrRecognitionOutput, TranslationProviderKind, TtsExecutionMode, TtsOverlapPolicy,
    WorkerRuntimeState,
};
use luma_ipc::IpcCommandHandler;
use luma_ocr_client::{OcrBackend, OcrClientError};
use luma_storage::LumaStore;
use luma_translation::{CloudTranslationManager, TranslationError, TranslationProvider};
use luma_tts_client::{SpeechSynthesizer, TtsClientError};
use parking_lot::Mutex;
use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;

struct ScriptedCapturer {
    frames: Mutex<HashMap<String, VecDeque<u8>>>,
    last_seed: Mutex<HashMap<String, u8>>,
}

impl ScriptedCapturer {
    fn new() -> Self {
        Self {
            frames: Mutex::new(HashMap::new()),
            last_seed: Mutex::new(HashMap::new()),
        }
    }

    fn push_frame_seed(&self, region_id: &str, seed: u8) {
        self.frames
            .lock()
            .entry(region_id.to_string())
            .or_default()
            .push_back(seed);
    }
}

impl ScreenCapturer for ScriptedCapturer {
    fn list_monitors(&self) -> Result<Vec<MonitorInfo>, CaptureError> {
        Ok(vec![MonitorInfo {
            id: "mon-primary".into(),
            name: "Primary 1920x1080".into(),
            x: 0,
            y: 0,
            width: 1920,
            height: 1080,
            dpi_scale: 1.0,
            is_primary: true,
        }])
    }

    fn capture_region(&self, region: &CaptureRegion) -> Result<CroppedFrame, CaptureError> {
        let seed = {
            let mut map = self.frames.lock();
            if let Some(q) = map.get_mut(&region.id) {
                if let Some(next) = q.pop_front() {
                    self.last_seed.lock().insert(region.id.clone(), next);
                    next
                } else {
                    *self.last_seed.lock().get(&region.id).unwrap_or(&0)
                }
            } else {
                0
            }
        };

        let w = 64u32;
        let h = 32u32;
        // Encode seed in first byte for OCR lookup, and fill remaining bytes with high-contrast
        // distinct luma (`seed.wrapping_mul(47)`) so FrameDiffDetector sees real visual changes.
        let fill = seed.wrapping_mul(47);
        let mut bgra = vec![fill; (w * h * 4) as usize];
        bgra[0] = seed;
        Ok(CroppedFrame {
            width: w,
            height: h,
            stride: w * 4,
            bgra8: bgra,
            capture_latency_ms: 2,
        })
    }

    fn release_unused_monitors(&self, _active_monitor_ids: &[String]) {}
    fn shutdown(&self) {}
}

struct ScriptedOcrBackend {
    seed_to_text: Mutex<HashMap<u8, (String, String)>>,
    fail_next: AtomicBool,
    restarts: AtomicUsize,
}

impl ScriptedOcrBackend {
    fn new() -> Self {
        Self {
            seed_to_text: Mutex::new(HashMap::new()),
            fail_next: AtomicBool::new(false),
            restarts: AtomicUsize::new(0),
        }
    }

    fn map_seed(&self, seed: u8, text: &str, lang: &str) {
        self.seed_to_text
            .lock()
            .insert(seed, (text.to_string(), lang.to_string()));
    }
}

#[async_trait]
impl OcrBackend for ScriptedOcrBackend {
    async fn recognize_bgra8(
        &self,
        region_id: &str,
        sequence: u64,
        source_language: &str,
        _width: u32,
        _height: u32,
        _stride: u32,
        bgra_bytes: &[u8],
    ) -> Result<OcrRecognitionOutput, OcrClientError> {
        if self.fail_next.swap(false, Ordering::SeqCst) {
            self.restarts.fetch_add(1, Ordering::SeqCst);
            return Err(OcrClientError::Ipc("Simulated worker crash".into()));
        }
        let seed = bgra_bytes.first().copied().unwrap_or(0);
        let (text, lang) = self
            .seed_to_text
            .lock()
            .get(&seed)
            .cloned()
            .unwrap_or_else(|| (String::new(), source_language.to_string()));

        Ok(OcrRecognitionOutput {
            region_id: region_id.to_string(),
            sequence,
            source_language: lang,
            text,
            confidence: 0.98,
            inference_device: "cuda".into(),
            latency_ms: 15,
        })
    }

    fn runtime_state(&self) -> WorkerRuntimeState {
        WorkerRuntimeState {
            ready: true,
            execution_device: "cuda".into(),
            fallback_reason: None,
            restart_count: self.restarts.load(Ordering::SeqCst) as u32,
            last_error: None,
        }
    }

    fn gpu_telemetry(&self) -> GpuTelemetry {
        GpuTelemetry {
            gpu_available: true,
            gpu_name: Some("RTX 3060 Test".into()),
            driver_version: Some("621.01".into()),
            vram_total_mb: 6144,
            vram_used_mb: 800,
            vram_free_mb: 5344,
            gpu_utilization_pct: Some(12),
        }
    }

    async fn shutdown(&self) {}
}

struct ControlledCloudProvider {
    delays_ms: Mutex<HashMap<String, u64>>,
    errors: Mutex<HashMap<String, TranslationError>>,
    translations: Mutex<HashMap<String, String>>,
    call_count: AtomicUsize,
}

impl ControlledCloudProvider {
    fn new() -> Self {
        let mut map = HashMap::new();
        map.insert(
            "Hello! Welcome back.".to_string(),
            "Xin chào! Chào mừng quay trở lại.".to_string(),
        );
        map.insert(
            "また会えて嬉しい。".to_string(),
            "Rất vui khi được gặp lại bạn.".to_string(),
        );
        map.insert(
            "很高兴再次见到你。".to_string(),
            "Rất vui được gặp lại bạn lần nữa.".to_string(),
        );
        map.insert(
            "다시 만나서 반가워요.".to_string(),
            "Rất vui được gặp lại bạn.".to_string(),
        );
        map.insert("Old slow subtitle".to_string(), "Phụ đề cũ bị trễ".to_string());
        map.insert("New fast subtitle".to_string(), "Phụ đề mới nhanh hơn".to_string());
        Self {
            delays_ms: Mutex::new(HashMap::new()),
            errors: Mutex::new(HashMap::new()),
            translations: Mutex::new(map),
            call_count: AtomicUsize::new(0),
        }
    }
}

#[async_trait]
impl TranslationProvider for ControlledCloudProvider {
    async fn translate(
        &self,
        source_text: &str,
        _source_language: Option<&str>,
    ) -> Result<String, TranslationError> {
        self.call_count.fetch_add(1, Ordering::SeqCst);
        let delay = self.delays_ms.lock().get(source_text).copied().unwrap_or(5);
        tokio::time::sleep(Duration::from_millis(delay)).await;
        if let Some(err) = self.errors.lock().get(source_text).cloned() {
            return Err(err);
        }
        Ok(self
            .translations
            .lock()
            .get(source_text)
            .cloned()
            .unwrap_or_else(|| format!("VI({source_text})")))
    }
}

struct RecordingTtsMock {
    spoken: Mutex<Vec<String>>,
    spoken_timestamps: Mutex<Vec<(String, std::time::Instant)>>,
    busy_until: Mutex<Option<std::time::Instant>>,
    utterance_duration_ms: AtomicU64,
    interrupted_while_busy: AtomicUsize,
    stop_calls: AtomicUsize,
    next_id: AtomicU64,
    active_playing: AtomicBool,
}

impl RecordingTtsMock {
    fn new() -> Self {
        Self {
            spoken: Mutex::new(Vec::new()),
            spoken_timestamps: Mutex::new(Vec::new()),
            busy_until: Mutex::new(None),
            utterance_duration_ms: AtomicU64::new(0),
            interrupted_while_busy: AtomicUsize::new(0),
            stop_calls: AtomicUsize::new(0),
            next_id: AtomicU64::new(1),
            active_playing: AtomicBool::new(false),
        }
    }
}

#[async_trait]
impl SpeechSynthesizer for RecordingTtsMock {
    async fn speak_latest(&self, vietnamese_text: &str) -> Result<u64, TtsClientError> {
        let now = std::time::Instant::now();
        {
            let mut busy = self.busy_until.lock();
            if busy.is_some_and(|deadline| now < deadline) {
                self.interrupted_while_busy.fetch_add(1, Ordering::SeqCst);
            }
            let dur_ms = self.utterance_duration_ms.load(Ordering::SeqCst);
            if dur_ms > 0 {
                *busy = Some(now + Duration::from_millis(dur_ms));
            } else {
                *busy = None;
            }
        }
        self.active_playing.store(true, Ordering::SeqCst);
        self.spoken.lock().push(vietnamese_text.to_string());
        self.spoken_timestamps
            .lock()
            .push((vietnamese_text.to_string(), now));
        Ok(self.next_id.fetch_add(1, Ordering::SeqCst))
    }

    async fn stop_all(&self) {
        *self.busy_until.lock() = None;
        self.active_playing.store(false, Ordering::SeqCst);
        self.stop_calls.fetch_add(1, Ordering::SeqCst);
    }

    fn is_busy(&self) -> bool {
        self.busy_until
            .lock()
            .is_some_and(|deadline| std::time::Instant::now() < deadline)
    }

    async fn set_execution_mode(&self, _mode: TtsExecutionMode) -> Result<(), TtsClientError> {
        Ok(())
    }

    fn set_volume(&self, _volume: f32) {}

    fn set_output_device(&self, _device_id: Option<String>) {}

    fn play_test_chime(
        &self,
        _device_override: Option<String>,
        _volume_override: Option<f32>,
    ) -> Result<(), TtsClientError> {
        Ok(())
    }

    fn runtime_state(&self) -> WorkerRuntimeState {
        WorkerRuntimeState {
            ready: true,
            execution_device: "cuda".into(),
            fallback_reason: None,
            restart_count: 0,
            last_error: None,
        }
    }

    async fn shutdown(&self) {
        self.stop_all().await;
    }
}

#[tokio::test]
async fn multilingual_regions_typewriter_cache_reuse_and_stop_playback_work() {
    let db_path = std::env::temp_dir().join(format!("luma_int_1_{}.db", std::process::id()));
    let _ = std::fs::remove_file(&db_path);
    let store = Arc::new(LumaStore::open_at_path(db_path.clone(), 128).unwrap());

    let capturer = Arc::new(ScriptedCapturer::new());
    let ocr = Arc::new(ScriptedOcrBackend::new());
    let cloud = Arc::new(ControlledCloudProvider::new());
    let translator = Arc::new(CloudTranslationManager::new(Arc::clone(&store)));
    translator.register_custom_provider(TranslationProviderKind::Edge, cloud.clone());
    translator.register_custom_provider(TranslationProviderKind::MyMemory, cloud.clone());
    let tts = Arc::new(RecordingTtsMock::new());

    // Map pixel seeds to EN, JA (typewriter + full), ZH, KO, and blank
    ocr.map_seed(0, "", "auto");
    ocr.map_seed(10, "また", "ja");
    ocr.map_seed(11, "また会えて嬉しい。", "ja");
    ocr.map_seed(20, "Hello! Welcome back.", "en");
    ocr.map_seed(30, "很高兴再次见到你。", "zh");
    ocr.map_seed(40, "다시 만나서 반가워요.", "ko");

    let (events_tx, mut events_rx) = broadcast::channel(128);
    let shutdown = CancellationToken::new();
    let coord = PipelineCoordinator::new(
        Arc::clone(&store),
        capturer.clone(),
        ocr.clone(),
        translator,
        tts.clone(),
        events_tx,
        shutdown.clone(),
        None,
    );
    let adapter = CoordinatorIpcAdapter(Arc::clone(&coord));

    // Configure consent + 100ms interval
    let settings = AppSettings {
        monitoring_interval_ms: 100,
        cloud_consent_granted: true,
        tts_enabled: true,
        ..Default::default()
    };
    adapter
        .handle_request(IpcRequest::UpdateSettings {
            request_id: 1,
            settings,
        })
        .await;

    // Add 2 regions simultaneously (Region 1: Japanese/Chinese, Region 2: English/Korean)
    for (id, lang, y) in [("r-cjk", "ja", 700), ("r-enko", "en", 860)] {
        adapter
            .handle_request(IpcRequest::UpsertRegion {
                request_id: 2,
                region: CaptureRegion {
                    id: id.into(),
                    name: id.into(),
                    monitor_id: "mon-primary".into(),
                    x: 100,
                    y,
                    width: 600,
                    height: 100,
                    dpi_scale: 1.0,
                    source_language: lang.into(),
                    enabled: true,
                },
            })
            .await;
    }

    // Queue frames:
    // r-cjk: partial "また" (1 frame) -> full JA (2 frames) -> blank (1 frame) -> repeated JA (2 frames) -> ZH (2 frames)
    for seed in [10u8, 11, 11, 0, 11, 11, 30, 30] {
        capturer.push_frame_seed("r-cjk", seed);
    }
    // r-enko: EN (2 frames) -> KO (2 frames)
    for seed in [20u8, 20, 40, 40] {
        capturer.push_frame_seed("r-enko", seed);
    }

    adapter
        .handle_request(IpcRequest::StartMonitoring { request_id: 3 })
        .await;

    let mut received_vi = Vec::new();
    let deadline = tokio::time::Instant::now() + Duration::from_secs(4);
    while received_vi.len() < 5 && tokio::time::Instant::now() < deadline {
        if let Ok(Ok(msg)) =
            tokio::time::timeout(Duration::from_millis(200), events_rx.recv()).await
        {
            if let IpcServerMessage::SubtitleUpdated { subtitle } = msg {
                received_vi.push((subtitle.original_text, subtitle.vietnamese_text, subtitle.from_cache));
            }
        }
    }

    // Verify all 4 languages + repeated JA line were emitted, partial "また" was NOT emitted!
    assert_eq!(received_vi.len(), 5, "Got subtitles: {received_vi:?}");
    assert!(!received_vi.iter().any(|(orig, _, _)| orig == "また"));
    // Repeated "また会えて嬉しい。" hit SQLite/memory cache on its 2nd appearance!
    assert!(received_vi.iter().any(|(orig, _, cached)| orig == "また会えて嬉しい。" && *cached));
    // Cloud provider was called only 4 times (EN, JA once, ZH, KO), NOT 5!
    assert_eq!(cloud.call_count.load(Ordering::SeqCst), 4);

    // Stop during active TTS playback must immediately stop audio & cancel pending TTS
    assert!(tts.active_playing.load(Ordering::SeqCst));
    adapter
        .handle_request(IpcRequest::StopMonitoring { request_id: 4 })
        .await;
    assert!(!tts.active_playing.load(Ordering::SeqCst));
    assert!(tts.stop_calls.load(Ordering::SeqCst) >= 1);

    // History persisted all 5 dialogue occurrences
    let hist = store.query_history(None, 50, 0).unwrap();
    assert_eq!(hist.len(), 5);

    coord.shutdown_all().await;
    let _ = std::fs::remove_file(&db_path);
}

#[tokio::test]
async fn prevents_stale_out_of_order_translations_and_handles_errors_and_worker_crash() {
    let db_path = std::env::temp_dir().join(format!("luma_int_2_{}.db", std::process::id()));
    let _ = std::fs::remove_file(&db_path);
    let store = Arc::new(LumaStore::open_at_path(db_path.clone(), 64).unwrap());

    let capturer = Arc::new(ScriptedCapturer::new());
    let ocr = Arc::new(ScriptedOcrBackend::new());
    let cloud = Arc::new(ControlledCloudProvider::new());

    // Make "Old slow subtitle" take 500ms, while "New fast subtitle" takes 10ms!
    cloud
        .delays_ms
        .lock()
        .insert("Old slow subtitle".into(), 550);
    cloud
        .delays_ms
        .lock()
        .insert("New fast subtitle".into(), 10);
    cloud.errors.lock().insert(
        "Quota trigger".into(),
        TranslationError::QuotaExceeded("MyMemory".into(), "Daily limit".into()),
    );
    cloud.errors.lock().insert(
        "Offline trigger".into(),
        TranslationError::Network("MyMemory".into(), "DNS unreachable".into()),
    );
    cloud.errors.lock().insert(
        "Timeout trigger".into(),
        TranslationError::Timeout("MyMemory".into()),
    );

    ocr.map_seed(1, "Old slow subtitle", "en");
    ocr.map_seed(2, "New fast subtitle", "en");
    ocr.map_seed(3, "Quota trigger", "en");
    ocr.map_seed(4, "Offline trigger", "en");
    ocr.map_seed(5, "Timeout trigger", "en");

    let translator = Arc::new(CloudTranslationManager::new(Arc::clone(&store)));
    translator.register_custom_provider(TranslationProviderKind::Edge, cloud.clone());
    translator.register_custom_provider(TranslationProviderKind::MyMemory, cloud);
    let tts = Arc::new(RecordingTtsMock::new());

    let (events_tx, mut events_rx) = broadcast::channel(128);
    let shutdown = CancellationToken::new();
    let coord = PipelineCoordinator::new(
        Arc::clone(&store),
        capturer.clone(),
        ocr.clone(),
        translator,
        tts,
        events_tx,
        shutdown,
        None,
    );
    let adapter = CoordinatorIpcAdapter(Arc::clone(&coord));

    adapter
        .handle_request(IpcRequest::UpdateSettings {
            request_id: 1,
            settings: AppSettings {
                monitoring_interval_ms: 100,
                cloud_consent_granted: true,
                tts_enabled: true,
                ..Default::default()
            },
        })
        .await;
    adapter
        .handle_request(IpcRequest::UpsertRegion {
            request_id: 2,
            region: CaptureRegion {
                id: "r1".into(),
                name: "R1".into(),
                monitor_id: "mon-primary".into(),
                x: 50,
                y: 50,
                width: 400,
                height: 80,
                dpi_scale: 1.0,
                source_language: "en".into(),
                enabled: true,
            },
        })
        .await;

    // Inject simulated worker crash on very first frame, then rapid subtitle replacement
    // ("Old slow subtitle" takes 550ms; 200ms later "New fast subtitle" stabilizes & finishes in 10ms;
    // when "Old slow subtitle" returns 340ms after that, stale sequence protection discards it!),
    // followed by quota, offline, and timeout errors.
    ocr.fail_next.store(true, Ordering::SeqCst);
    for seed in [1u8, 1, 1, 2, 2, 2, 2, 2, 2, 3, 3, 4, 4, 5, 5] {
        capturer.push_frame_seed("r1", seed);
    }

    adapter
        .handle_request(IpcRequest::StartMonitoring { request_id: 3 })
        .await;

    let mut subtitles = Vec::new();
    let mut errors = Vec::new();
    let deadline = tokio::time::Instant::now() + Duration::from_secs(3);
    while tokio::time::Instant::now() < deadline {
        if let Ok(Ok(msg)) =
            tokio::time::timeout(Duration::from_millis(150), events_rx.recv()).await
        {
            match msg {
                IpcServerMessage::SubtitleUpdated { subtitle } => {
                    subtitles.push(subtitle.vietnamese_text);
                }
                IpcServerMessage::PipelineError { code, .. } => {
                    errors.push(code);
                }
                _ => {}
            }
        }
        if errors.len() >= 4 {
            break;
        }
    }

    // Old slow subtitle MUST NEVER overwrite New fast subtitle!
    assert_eq!(subtitles, vec!["Phụ đề mới nhanh hơn".to_string()]);
    assert!(errors.contains(&"OCR_ERROR".to_string()));
    assert!(errors.iter().filter(|c| *c == "TRANSLATION_ERROR").count() >= 3);

    // RegisterOverlayWindow must acknowledge without echoing a full state snapshot
    // (prevents IPC <-> UI overlay registration feedback loops).
    let reg_resp = adapter
        .handle_request(IpcRequest::RegisterOverlayWindow {
            request_id: 99,
            hwnd: 0x123456,
            capture_excluded: true,
            x: 260,
            y: 780,
            width: 960,
            height: 150,
        })
        .await;
    match reg_resp {
        IpcServerMessage::Response {
            request_id,
            ok,
            state,
            ..
        } => {
            assert_eq!(request_id, 99);
            assert!(ok);
            assert!(state.is_none(), "RegisterOverlayWindow should not echo state snapshot");
        }
        other => panic!("Unexpected response for RegisterOverlayWindow: {other:?}"),
    }

    coord.shutdown_all().await;
    let _ = std::fs::remove_file(&db_path);
}

#[tokio::test]
async fn resumes_translation_cleanly_after_stop_and_start_and_region_edit() {
    let db_path = std::env::temp_dir().join(format!("luma_int_3_{}.db", std::process::id()));
    let _ = std::fs::remove_file(&db_path);
    let store = Arc::new(LumaStore::open_at_path(db_path.clone(), 64).unwrap());

    let capturer = Arc::new(ScriptedCapturer::new());
    let ocr = Arc::new(ScriptedOcrBackend::new());
    let cloud = Arc::new(ControlledCloudProvider::new());
    let translator = Arc::new(CloudTranslationManager::new(Arc::clone(&store)));
    translator.register_custom_provider(TranslationProviderKind::Edge, cloud.clone());
    translator.register_custom_provider(TranslationProviderKind::MyMemory, cloud);
    let tts = Arc::new(RecordingTtsMock::new());

    ocr.map_seed(20, "Hello! Welcome back.", "en");
    ocr.map_seed(11, "また会えて嬉しい。", "ja");
    ocr.map_seed(30, "很高兴再次见到你。", "zh");

    let (events_tx, mut events_rx) = broadcast::channel(128);
    let shutdown = CancellationToken::new();
    let coord = PipelineCoordinator::new(
        Arc::clone(&store),
        capturer.clone(),
        ocr,
        translator,
        tts,
        events_tx,
        shutdown,
        None,
    );
    let adapter = CoordinatorIpcAdapter(Arc::clone(&coord));

    adapter
        .handle_request(IpcRequest::UpdateSettings {
            request_id: 1,
            settings: AppSettings {
                monitoring_interval_ms: 100,
                cloud_consent_granted: true,
                tts_enabled: true,
                ..Default::default()
            },
        })
        .await;

    let region = CaptureRegion {
        id: "r-resume".into(),
        name: "Vùng chính".into(),
        monitor_id: "mon-primary".into(),
        x: 100,
        y: 700,
        width: 600,
        height: 100,
        dpi_scale: 1.0,
        source_language: "auto".into(),
        enabled: true,
    };
    adapter
        .handle_request(IpcRequest::UpsertRegion {
            request_id: 2,
            region: region.clone(),
        })
        .await;

    // Session 1: emit 2 subtitles (sequence 1 and 2)
    for seed in [20u8, 20, 11, 11] {
        capturer.push_frame_seed("r-resume", seed);
    }
    adapter
        .handle_request(IpcRequest::StartMonitoring { request_id: 3 })
        .await;

    let mut session1_subs = Vec::new();
    let deadline1 = tokio::time::Instant::now() + Duration::from_secs(3);
    while session1_subs.len() < 2 && tokio::time::Instant::now() < deadline1 {
        if let Ok(Ok(IpcServerMessage::SubtitleUpdated { subtitle })) =
            tokio::time::timeout(Duration::from_millis(200), events_rx.recv()).await
        {
            session1_subs.push(subtitle.vietnamese_text);
        }
    }
    assert_eq!(session1_subs.len(), 2, "Session 1 subtitles: {session1_subs:?}");

    // User clicks "Dừng dịch" (StopMonitoring)
    adapter
        .handle_request(IpcRequest::StopMonitoring { request_id: 4 })
        .await;

    // Drain any residual events from Session 1
    while events_rx.try_recv().is_ok() {}

    // User clicks "Bắt đầu dịch" (StartMonitoring) again!
    // Even with the SAME static subtitle still on screen (seed 11) followed by a new one (seed 30),
    // BOTH must translate and emit immediately without being dropped by stale sequence counters!
    for seed in [11u8, 11, 30, 30] {
        capturer.push_frame_seed("r-resume", seed);
    }
    adapter
        .handle_request(IpcRequest::StartMonitoring { request_id: 5 })
        .await;

    let mut session2_subs = Vec::new();
    let deadline2 = tokio::time::Instant::now() + Duration::from_secs(3);
    while session2_subs.len() < 2 && tokio::time::Instant::now() < deadline2 {
        if let Ok(Ok(IpcServerMessage::SubtitleUpdated { subtitle })) =
            tokio::time::timeout(Duration::from_millis(200), events_rx.recv()).await
        {
            session2_subs.push(subtitle.vietnamese_text);
        }
    }
    assert_eq!(
        session2_subs,
        vec![
            "Rất vui khi được gặp lại bạn.".to_string(),
            "Rất vui được gặp lại bạn lần nữa.".to_string(),
        ],
        "Session 2 must immediately resume translating after Stop -> Start!"
    );

    coord.shutdown_all().await;
    let _ = std::fs::remove_file(&db_path);
}

#[tokio::test]
async fn audio_device_enumeration_chime_test_and_overlay_theme_persistence_work() {
    let db_path = std::env::temp_dir().join(format!("luma_int_4_{}.db", std::process::id()));
    let _ = std::fs::remove_file(&db_path);
    let store = Arc::new(LumaStore::open_at_path(db_path.clone(), 32).unwrap());

    let capturer = Arc::new(ScriptedCapturer::new());
    let ocr = Arc::new(ScriptedOcrBackend::new());
    let cloud = Arc::new(ControlledCloudProvider::new());
    let translator = Arc::new(CloudTranslationManager::new(Arc::clone(&store)));
    translator.register_custom_provider(TranslationProviderKind::Edge, cloud);
    let tts = Arc::new(RecordingTtsMock::new());

    let (events_tx, _) = broadcast::channel(32);
    let coord = PipelineCoordinator::new(
        Arc::clone(&store),
        capturer,
        ocr,
        translator,
        tts,
        events_tx,
        CancellationToken::new(),
        None,
    );
    let adapter = CoordinatorIpcAdapter(Arc::clone(&coord));

    let list_resp = adapter
        .handle_request(IpcRequest::ListAudioDevices { request_id: 10 })
        .await;
    match list_resp {
        IpcServerMessage::Response {
            ok, audio_devices, ..
        } => {
            assert!(ok);
            assert!(audio_devices.is_some());
        }
        other => panic!("Unexpected ListAudioDevices response: {other:?}"),
    }

    let chime_resp = adapter
        .handle_request(IpcRequest::TestTts {
            request_id: 11,
            text: None,
            device_override: Some("default".into()),
            volume_override: Some(0.85),
            mode_override: None,
            chime_only: Some(true),
        })
        .await;
    match chime_resp {
        IpcServerMessage::Response { ok, .. } => assert!(ok),
        other => panic!("Unexpected TestTts chime response: {other:?}"),
    }

    let mut custom_settings = AppSettings::default();
    custom_settings.audio_output_device = Some("Speakers (Realtek Audio)".into());
    custom_settings.overlay.theme = "anime_cute".into();
    custom_settings.overlay.background_opacity = 0.0;
    custom_settings.overlay.text_color = "sakura_pink".into();

    let save_resp = adapter
        .handle_request(IpcRequest::UpdateSettings {
            request_id: 12,
            settings: custom_settings,
        })
        .await;
    match save_resp {
        IpcServerMessage::Response {
            ok, state: Some(s), ..
        } => {
            assert!(ok);
            assert_eq!(
                s.settings.audio_output_device.as_deref(),
                Some("Speakers (Realtek Audio)")
            );
            assert_eq!(s.settings.overlay.theme, "anime_cute");
            assert_eq!(s.settings.overlay.background_opacity, 0.0);
            assert_eq!(s.settings.overlay.text_color, "sakura_pink");
        }
        other => panic!("Unexpected UpdateSettings response: {other:?}"),
    }

    coord.shutdown_all().await;
    let _ = std::fs::remove_file(&db_path);
}

#[tokio::test]
async fn tts_overlap_wait_finish_waits_for_current_sentence_while_skip_interrupts() {
    let db_path = std::env::temp_dir().join(format!("luma_int_5_{}.db", std::process::id()));
    let _ = std::fs::remove_file(&db_path);
    let store = Arc::new(LumaStore::open_at_path(db_path.clone(), 32).unwrap());

    let capturer = Arc::new(ScriptedCapturer::new());
    let ocr = Arc::new(ScriptedOcrBackend::new());
    let cloud = Arc::new(ControlledCloudProvider::new());
    let translator = Arc::new(CloudTranslationManager::new(Arc::clone(&store)));
    translator.register_custom_provider(TranslationProviderKind::Edge, cloud);

    // Each spoken sentence takes 420ms to finish playing
    let tts = Arc::new(RecordingTtsMock::new());
    tts.utterance_duration_ms.store(420, Ordering::SeqCst);

    ocr.map_seed(20, "Hello! Welcome back.", "en");
    ocr.map_seed(11, "また会えて嬉しい。", "ja");
    ocr.map_seed(30, "很高兴再次见到你。", "zh");
    ocr.map_seed(40, "다시 만나서 반가워요.", "ko");

    let (events_tx, _) = broadcast::channel(64);
    let coord = PipelineCoordinator::new(
        Arc::clone(&store),
        capturer.clone(),
        ocr,
        translator,
        tts.clone(),
        events_tx,
        CancellationToken::new(),
        None,
    );
    let adapter = CoordinatorIpcAdapter(Arc::clone(&coord));

    adapter
        .handle_request(IpcRequest::UpsertRegion {
            request_id: 1,
            region: CaptureRegion {
                id: "r-tts".into(),
                name: "Vùng TTS".into(),
                monitor_id: "mon-primary".into(),
                x: 100,
                y: 700,
                width: 600,
                height: 100,
                dpi_scale: 1.0,
                source_language: "auto".into(),
                enabled: true,
            },
        })
        .await;

    // 1. Test `WaitFinish`: sentence 2 arrives ~200ms after sentence 1 (while sentence 1 still has ~220ms left).
    // Sentence 1 MUST NOT be interrupted, and sentence 2 MUST start >= 400ms after sentence 1!
    adapter
        .handle_request(IpcRequest::UpdateSettings {
            request_id: 2,
            settings: AppSettings {
                monitoring_interval_ms: 100,
                cloud_consent_granted: true,
                tts_enabled: true,
                tts_overlap_policy: TtsOverlapPolicy::WaitFinish,
                ..Default::default()
            },
        })
        .await;

    for seed in [20u8, 20, 11, 11] {
        capturer.push_frame_seed("r-tts", seed);
    }
    adapter
        .handle_request(IpcRequest::StartMonitoring { request_id: 3 })
        .await;

    let deadline = tokio::time::Instant::now() + Duration::from_secs(4);
    while tts.spoken_timestamps.lock().len() < 2 && tokio::time::Instant::now() < deadline {
        tokio::time::sleep(Duration::from_millis(25)).await;
    }

    let wait_log = tts.spoken_timestamps.lock().clone();
    assert_eq!(wait_log.len(), 2, "Expected both sentences spoken sequentially");
    assert_eq!(
        tts.interrupted_while_busy.load(Ordering::SeqCst),
        0,
        "WaitFinish must NEVER interrupt an active sentence!"
    );
    let gap_ms = wait_log[1].1.duration_since(wait_log[0].1).as_millis();
    assert!(
        gap_ms >= 400,
        "Sentence 2 must wait until Sentence 1 (420ms) finishes; actual gap={gap_ms}ms"
    );

    adapter
        .handle_request(IpcRequest::StopMonitoring { request_id: 4 })
        .await;

    // 2. Test `SkipToLatest`: sentence 4 arrives ~200ms after sentence 3 (while sentence 3 is still playing).
    // Sentence 3 MUST be interrupted immediately (`interrupted_while_busy >= 1`)!
    tts.spoken_timestamps.lock().clear();
    tts.interrupted_while_busy.store(0, Ordering::SeqCst);

    adapter
        .handle_request(IpcRequest::UpdateSettings {
            request_id: 5,
            settings: AppSettings {
                monitoring_interval_ms: 100,
                cloud_consent_granted: true,
                tts_enabled: true,
                tts_overlap_policy: TtsOverlapPolicy::SkipToLatest,
                ..Default::default()
            },
        })
        .await;

    for seed in [30u8, 30, 40, 40] {
        capturer.push_frame_seed("r-tts", seed);
    }
    adapter
        .handle_request(IpcRequest::StartMonitoring { request_id: 6 })
        .await;

    let deadline2 = tokio::time::Instant::now() + Duration::from_secs(3);
    while tts.spoken_timestamps.lock().len() < 2 && tokio::time::Instant::now() < deadline2 {
        tokio::time::sleep(Duration::from_millis(25)).await;
    }

    assert_eq!(tts.spoken_timestamps.lock().len(), 2);
    assert!(
        tts.interrupted_while_busy.load(Ordering::SeqCst) >= 1,
        "SkipToLatest must immediately interrupt the older unfinished sentence!"
    );

    coord.shutdown_all().await;
    let _ = std::fs::remove_file(&db_path);
}

#[tokio::test]
async fn translate_once_and_instant_stabilization_mode_emit_on_single_frame() {
    let db_path = std::env::temp_dir().join(format!("luma_int_6_{}.db", std::process::id()));
    let _ = std::fs::remove_file(&db_path);
    let store = Arc::new(LumaStore::open_at_path(db_path.clone(), 32).unwrap());

    let capturer = Arc::new(ScriptedCapturer::new());
    let ocr = Arc::new(ScriptedOcrBackend::new());
    let cloud = Arc::new(ControlledCloudProvider::new());
    let translator = Arc::new(CloudTranslationManager::new(Arc::clone(&store)));
    translator.register_custom_provider(TranslationProviderKind::Edge, cloud);
    let tts = Arc::new(RecordingTtsMock::new());

    ocr.map_seed(20, "Hello! Welcome back.", "en");
    ocr.map_seed(40, "다시 만나서 반가워요.", "ko");

    let (events_tx, mut events_rx) = broadcast::channel(64);
    let coord = PipelineCoordinator::new(
        Arc::clone(&store),
        capturer.clone(),
        ocr,
        translator,
        tts,
        events_tx,
        CancellationToken::new(),
        None,
    );
    let adapter = CoordinatorIpcAdapter(Arc::clone(&coord));

    let mut fast_settings = AppSettings {
        monitoring_interval_ms: 50,
        instant_stabilization: true,
        cloud_consent_granted: true,
        tts_enabled: true,
        ..Default::default()
    };
    fast_settings.overlay.show_border = false;
    fast_settings.overlay.show_original_text = true;

    let save_resp = adapter
        .handle_request(IpcRequest::UpdateSettings {
            request_id: 1,
            settings: fast_settings,
        })
        .await;
    if let IpcServerMessage::Response {
        ok,
        state: Some(s),
        ..
    } = save_resp
    {
        assert!(ok);
        assert!(s.settings.instant_stabilization);
        assert_eq!(s.settings.monitoring_interval_ms, 50);
        assert!(!s.settings.overlay.show_border);
        assert!(s.settings.overlay.show_original_text);
    } else {
        panic!("Expected UpdateSettings state snapshot");
    }

    adapter
        .handle_request(IpcRequest::UpsertRegion {
            request_id: 2,
            region: CaptureRegion {
                id: "r-fast".into(),
                name: "Vùng siêu tốc".into(),
                monitor_id: "mon-primary".into(),
                x: 80,
                y: 680,
                width: 640,
                height: 110,
                dpi_scale: 1.0,
                source_language: "auto".into(),
                enabled: true,
            },
        })
        .await;

    // 1. One-shot `TranslateOnce` without StartMonitoring — only ONE frame queued!
    capturer.push_frame_seed("r-fast", 20);
    let once_resp = adapter
        .handle_request(IpcRequest::TranslateOnce { request_id: 3 })
        .await;
    match once_resp {
        IpcServerMessage::Response { ok, .. } => assert!(ok),
        other => panic!("Unexpected TranslateOnce response: {other:?}"),
    }

    let mut got_once = None;
    let deadline = tokio::time::Instant::now() + Duration::from_secs(2);
    while got_once.is_none() && tokio::time::Instant::now() < deadline {
        if let Ok(Ok(IpcServerMessage::SubtitleUpdated { subtitle })) =
            tokio::time::timeout(Duration::from_millis(150), events_rx.recv()).await
        {
            got_once = Some(subtitle);
        }
    }
    let once_sub = got_once.expect("TranslateOnce must emit subtitle from a single frame");
    assert_eq!(once_sub.vietnamese_text, "Xin chào! Chào mừng quay trở lại.");
    assert_eq!(once_sub.latencies.stabilization_ms, 0);

    // 2. Continuous monitoring with `instant_stabilization = true`: single frame (seed 40 -> blank 0) must emit!
    capturer.push_frame_seed("r-fast", 40);
    capturer.push_frame_seed("r-fast", 0);
    adapter
        .handle_request(IpcRequest::StartMonitoring { request_id: 4 })
        .await;

    let mut got_instant = None;
    let deadline2 = tokio::time::Instant::now() + Duration::from_secs(2);
    while got_instant.is_none() && tokio::time::Instant::now() < deadline2 {
        if let Ok(Ok(IpcServerMessage::SubtitleUpdated { subtitle })) =
            tokio::time::timeout(Duration::from_millis(150), events_rx.recv()).await
        {
            got_instant = Some(subtitle);
        }
    }
    assert_eq!(
        got_instant.expect("Instant mode must emit single-frame subtitle").vietnamese_text,
        "Rất vui được gặp lại bạn."
    );

    coord.shutdown_all().await;
    let _ = std::fs::remove_file(&db_path);
}
