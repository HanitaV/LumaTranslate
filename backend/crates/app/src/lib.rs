//! Real-time pipeline coordinator and IPC command handler for LumaTranslate.Backend.

use async_trait::async_trait;
use chrono::Utc;
use luma_audio::AudioPlayer;
use luma_capture::{CaptureError, ScreenCapturer};
use luma_core::{
    AppSettings, AppStateSnapshot, CaptureRegion, IpcRequest, IpcServerMessage, MonitorInfo,
    OcrStabilizer, StabilizerConfig, StageLatenciesMs, SubtitleEvent, TranslationTestResult,
    TtsOverlapPolicy,
};
use luma_ipc::IpcCommandHandler;
use luma_ocr_client::OcrBackend;
use luma_regions::{validate_and_clamp_region, FrameDiffDetector, RectPx};
use luma_storage::LumaStore;
use luma_translation::{CloudTranslationManager, TranslationError};
use luma_tts_client::{SpeechSynthesizer, SpeechTimingReport};
use parking_lot::{Mutex, RwLock};
use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::sync::{broadcast, mpsc, Notify, Semaphore};
use tokio_util::sync::CancellationToken;

const MAX_CONCURRENT_TRANSLATIONS: usize = 4;
const MAX_TTS_WAIT_QUEUE: usize = 4;

#[derive(Debug, Clone)]
struct QueuedTtsItem {
    region_id: String,
    sequence: u64,
    vietnamese_text: String,
    latencies: StageLatenciesMs,
}

#[derive(Debug, Clone, Default)]
struct OverlayWindowInfo {
    hwnd: u64,
    capture_excluded: bool,
    bounds: Option<RectPx>,
}

pub struct PipelineCoordinator {
    store: Arc<LumaStore>,
    capturer: Arc<dyn ScreenCapturer>,
    ocr: Arc<dyn OcrBackend>,
    translator: Arc<CloudTranslationManager>,
    tts: Arc<dyn SpeechSynthesizer>,
    events_tx: broadcast::Sender<IpcServerMessage>,
    root_shutdown: CancellationToken,

    settings: RwLock<AppSettings>,
    regions: RwLock<Vec<CaptureRegion>>,
    current_subtitle: RwLock<Option<SubtitleEvent>>,
    provider_status: RwLock<String>,
    overlay_info: RwLock<OverlayWindowInfo>,

    monitoring_active: AtomicBool,
    monitoring_cancel: Mutex<Option<CancellationToken>>,

    stabilizer: Mutex<OcrStabilizer>,
    frame_diff: Mutex<FrameDiffDetector>,
    region_ocr_sequence: Mutex<HashMap<String, u64>>,
    latest_stabilized_seq: Mutex<HashMap<String, u64>>,
    latest_displayed_seq: Mutex<HashMap<String, u64>>,
    ocr_inflight_regions: Mutex<HashSet<String>>,
    translation_semaphore: Arc<Semaphore>,
    utterance_to_subtitle: Mutex<HashMap<u64, (String, u64, StageLatenciesMs)>>,
    tts_wait_queue: Mutex<VecDeque<QueuedTtsItem>>,
    tts_wait_notify: Arc<Notify>,
}

impl PipelineCoordinator {
    pub fn new(
        store: Arc<LumaStore>,
        capturer: Arc<dyn ScreenCapturer>,
        ocr: Arc<dyn OcrBackend>,
        translator: Arc<CloudTranslationManager>,
        tts: Arc<dyn SpeechSynthesizer>,
        events_tx: broadcast::Sender<IpcServerMessage>,
        root_shutdown: CancellationToken,
        mut timing_rx: Option<mpsc::Receiver<SpeechTimingReport>>,
    ) -> Arc<Self> {
        let loaded_settings = store.load_settings().ok().flatten().unwrap_or_default();
        let loaded_regions = store.load_regions().unwrap_or_default();
        tts.set_volume(loaded_settings.tts_volume);

        let mut initial_stabilizer = OcrStabilizer::new(StabilizerConfig::default());
        initial_stabilizer.set_instant_mode(loaded_settings.instant_stabilization);

        let initial_provider_status = format!(
            "Sẵn sàng ({})",
            loaded_settings.active_provider.display_name()
        );

        let coord = Arc::new(Self {
            store,
            capturer,
            ocr,
            translator,
            tts,
            events_tx,
            root_shutdown,
            settings: RwLock::new(loaded_settings),
            regions: RwLock::new(loaded_regions),
            current_subtitle: RwLock::new(None),
            provider_status: RwLock::new(initial_provider_status),
            overlay_info: RwLock::new(OverlayWindowInfo {
                hwnd: 0,
                capture_excluded: true,
                bounds: None,
            }),
            monitoring_active: AtomicBool::new(false),
            monitoring_cancel: Mutex::new(None),
            stabilizer: Mutex::new(initial_stabilizer),
            frame_diff: Mutex::new(FrameDiffDetector::default()),
            region_ocr_sequence: Mutex::new(HashMap::new()),
            latest_stabilized_seq: Mutex::new(HashMap::new()),
            latest_displayed_seq: Mutex::new(HashMap::new()),
            ocr_inflight_regions: Mutex::new(HashSet::new()),
            translation_semaphore: Arc::new(Semaphore::new(MAX_CONCURRENT_TRANSLATIONS)),
            utterance_to_subtitle: Mutex::new(HashMap::new()),
            tts_wait_queue: Mutex::new(VecDeque::new()),
            tts_wait_notify: Arc::new(Notify::new()),
        });

        // Background consumer for `TtsOverlapPolicy::WaitFinish` sequential playback
        {
            let weak_coord = Arc::downgrade(&coord);
            let notify = Arc::clone(&coord.tts_wait_notify);
            let shutdown_tok = coord.root_shutdown.clone();
            tokio::spawn(async move {
                loop {
                    tokio::select! {
                        _ = shutdown_tok.cancelled() => break,
                        _ = notify.notified() => {}
                    }
                    loop {
                        if shutdown_tok.is_cancelled() {
                            break;
                        }
                        let Some(c) = weak_coord.upgrade() else {
                            return;
                        };
                        if c.tts.is_busy() {
                            drop(c);
                            tokio::select! {
                                _ = shutdown_tok.cancelled() => return,
                                _ = tokio::time::sleep(Duration::from_millis(25)) => continue,
                            }
                        }
                        let next_item = c.tts_wait_queue.lock().pop_front();
                        let Some(item) = next_item else {
                            break;
                        };
                        c.dispatch_tts_immediately(
                            &item.region_id,
                            item.sequence,
                            &item.vietnamese_text,
                            item.latencies,
                        )
                        .await;
                    }
                }
            });
        }

        if let Some(mut rx) = timing_rx.take() {
            let weak_coord = Arc::downgrade(&coord);
            tokio::spawn(async move {
                while let Some(report) = rx.recv().await {
                    let Some(c) = weak_coord.upgrade() else {
                        break;
                    };
                    let mapped = c
                        .utterance_to_subtitle
                        .lock()
                        .remove(&report.utterance_id);
                    if let Some((region_id, sequence, mut latencies)) = mapped {
                        latencies.first_audio_ms = Some(report.first_audio_ms);
                        latencies.tts_synthesis_ms = Some(report.total_synthesis_ms);
                        {
                            let mut sub_guard = c.current_subtitle.write();
                            if let Some(ref mut cur) = *sub_guard {
                                if cur.region_id == region_id && cur.sequence == sequence {
                                    cur.latencies = latencies.clone();
                                    cur.tts_device = report.inference_device.clone();
                                }
                            }
                        }
                        let _ = c.events_tx.send(IpcServerMessage::SpeechLatencyUpdated {
                            region_id,
                            sequence,
                            latencies,
                        });
                    }
                }
            });
        }

        coord
    }

    pub fn snapshot(&self) -> AppStateSnapshot {
        let monitors = self.capturer.list_monitors().unwrap_or_default();
        AppStateSnapshot {
            monitoring_active: self.monitoring_active.load(Ordering::Acquire),
            regions: self.regions.read().clone(),
            monitors,
            settings: self.settings.read().clone(),
            gpu: self.ocr.gpu_telemetry(),
            ocr_worker: self.ocr.runtime_state(),
            tts_worker: self.tts.runtime_state(),
            current_subtitle: self.current_subtitle.read().clone(),
            provider_status: self.provider_status.read().clone(),
            overlay_capture_excluded: self.overlay_info.read().capture_excluded,
            audio_devices: luma_audio::list_output_devices(),
        }
    }

    pub fn broadcast_snapshot(&self) {
        let _ = self.events_tx.send(IpcServerMessage::StateSnapshot {
            state: self.snapshot(),
        });
    }

    fn reset_pipeline_tracking(&self) {
        self.frame_diff.lock().reset();
        self.stabilizer.lock().reset_all();
        self.ocr_inflight_regions.lock().clear();
        self.latest_stabilized_seq.lock().clear();
        self.latest_displayed_seq.lock().clear();
        self.utterance_to_subtitle.lock().clear();
    }

    fn reset_region_tracking(&self, region_id: &str, remove_completely: bool) {
        self.frame_diff.lock().remove_region(region_id);
        if remove_completely {
            self.stabilizer.lock().remove_region(region_id);
        } else {
            self.stabilizer.lock().reset_region(region_id);
        }
        self.ocr_inflight_regions.lock().remove(region_id);
        self.latest_stabilized_seq.lock().remove(region_id);
        self.latest_displayed_seq.lock().remove(region_id);
    }

    pub async fn start_monitoring(self: &Arc<Self>) -> Result<(), String> {
        {
            let settings = self.settings.read();
            if !settings.cloud_consent_granted {
                return Err(
                    "Vui lòng xác nhận đồng ý gửi văn bản OCR lên dịch vụ dịch đám mây trước khi bắt đầu."
                        .to_string(),
                );
            }
        }
        let has_enabled = self.regions.read().iter().any(|r| r.enabled);
        if !has_enabled {
            return Err("Chưa có vùng màn hình nào được bật để theo dõi.".to_string());
        }

        if self
            .monitoring_active
            .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return Ok(());
        }

        // Cancel any lingering token from a prior run before resetting pipeline state
        if let Some(prev_tok) = self.monitoring_cancel.lock().take() {
            prev_tok.cancel();
        }
        self.reset_pipeline_tracking();

        let run_token = self.root_shutdown.child_token();
        *self.monitoring_cancel.lock() = Some(run_token.clone());

        let coord = Arc::clone(self);
        let warm_translator = Arc::clone(&self.translator);
        let warm_provider = self.settings.read().active_provider;
        tokio::spawn(async move {
            warm_translator.warm_connection(warm_provider).await;
        });
        tokio::spawn(async move {
            coord.monitoring_loop(run_token).await;
        });

        self.broadcast_snapshot();
        Ok(())
    }

    pub async fn stop_monitoring(&self) {
        self.monitoring_active.store(false, Ordering::Release);
        if let Some(tok) = self.monitoring_cancel.lock().take() {
            tok.cancel();
        }
        self.capturer.release_unused_monitors(&[]);
        self.reset_pipeline_tracking();
        self.tts_wait_queue.lock().clear();
        self.tts.stop_all().await;
        self.broadcast_snapshot();
    }

    async fn monitoring_loop(self: Arc<Self>, cancel: CancellationToken) {
        loop {
            if cancel.is_cancelled() || !self.monitoring_active.load(Ordering::Acquire) {
                break;
            }

            let interval_ms = self
                .settings
                .read()
                .monitoring_interval_ms
                .clamp(50, 2000);

            let enabled_regions: Vec<CaptureRegion> = self
                .regions
                .read()
                .iter()
                .filter(|r| r.enabled)
                .cloned()
                .collect();

            let active_monitors: Vec<String> = enabled_regions
                .iter()
                .map(|r| r.monitor_id.clone())
                .collect();
            self.capturer.release_unused_monitors(&active_monitors);

            for region in enabled_regions {
                if cancel.is_cancelled() {
                    break;
                }

                // Never queue unbounded OCR requests per region: skip if previous frame still running.
                if self.ocr_inflight_regions.lock().contains(&region.id) {
                    continue;
                }

                {
                    let ov = self.overlay_info.read();
                    if !ov.capture_excluded && ov.hwnd != 0 {
                        if let Some(ov_bounds) = ov.bounds {
                            let reg_rect = RectPx {
                                x: region.x,
                                y: region.y,
                                width: region.width,
                                height: region.height,
                            };
                            if ov_bounds.intersects(reg_rect) {
                                tracing::debug!(
                                    region = %region.id,
                                    hwnd = ov.hwnd,
                                    "Overlay overlaps capture region while WGC exclusion is unsupported; stabilizer feedback guard active"
                                );
                            }
                        }
                    }
                }
                let capturer = Arc::clone(&self.capturer);
                let reg_for_cap = region.clone();
                let cap_res =
                    tokio::task::spawn_blocking(move || capturer.capture_region(&reg_for_cap))
                        .await;

                if cancel.is_cancelled() || !self.monitoring_active.load(Ordering::Acquire) {
                    break;
                }

                let frame = match cap_res {
                    Ok(Ok(f)) => f,
                    Ok(Err(CaptureError::FramePending(_))) => continue,
                    Ok(Err(err)) => {
                        tracing::debug!(region = %region.id, "Capture error: {err}");
                        continue;
                    }
                    Err(_) => continue,
                };

                let pending_confirm = self.stabilizer.lock().has_pending_candidate(&region.id);
                let pixel_changed = self.frame_diff.lock().has_changed(
                    &region.id,
                    frame.width,
                    frame.height,
                    &frame.bgra8,
                );

                if !pixel_changed && !pending_confirm {
                    continue;
                }

                self.ocr_inflight_regions.lock().insert(region.id.clone());
                let raw_seq = {
                    let mut seq_map = self.region_ocr_sequence.lock();
                    let entry = seq_map.entry(region.id.clone()).or_insert(0);
                    *entry += 1;
                    *entry
                };

                let coord_ocr = Arc::clone(&self);
                let cancel_ocr = cancel.clone();
                tokio::spawn(async move {
                    coord_ocr
                        .process_region_frame(region, raw_seq, frame, cancel_ocr, false)
                        .await;
                });
            }

            // Fast confirmation tick: when a subtitle candidate was just detected on Frame #1,
            // re-verify after 45ms instead of waiting a full 100-200ms cycle!
            let sleep_ms = if self.stabilizer.lock().has_any_pending_candidate() {
                interval_ms.min(45)
            } else {
                interval_ms
            };

            tokio::select! {
                _ = cancel.cancelled() => break,
                _ = tokio::time::sleep(Duration::from_millis(sleep_ms)) => {}
            }
        }
    }

    pub async fn translate_once(self: &Arc<Self>) -> Result<(), String> {
        let enabled_regions: Vec<CaptureRegion> = self
            .regions
            .read()
            .iter()
            .filter(|r| r.enabled)
            .cloned()
            .collect();

        if enabled_regions.is_empty() {
            return Err("Chưa có khu vực đọc nào được bật. Hãy nhấn 'Chọn vùng đọc' hoặc mở 'Editor Mode' trước.".into());
        }
        if !self.settings.read().cloud_consent_granted {
            return Err("Vui lòng bật xác nhận quyền riêng tư dịch trực tuyến trước khi dịch.".into());
        }

        let one_shot_cancel = self.root_shutdown.child_token();
        let mut tasks = Vec::with_capacity(enabled_regions.len());

        for region in enabled_regions {
            let capturer = Arc::clone(&self.capturer);
            let coord_clone = Arc::clone(self);
            let cancel_clone = one_shot_cancel.clone();
            tasks.push(tokio::spawn(async move {
                let reg_for_cap = region.clone();
                // Retry once if WGC monitor session was just created and first frame wasn't ready yet
                let mut captured = None;
                for attempt in 0..2 {
                    let cap = Arc::clone(&capturer);
                    let r = reg_for_cap.clone();
                    match tokio::task::spawn_blocking(move || cap.capture_region(&r)).await {
                        Ok(Ok(f)) => {
                            captured = Some(f);
                            break;
                        }
                        Ok(Err(CaptureError::FramePending(_))) if attempt == 0 => {
                            tokio::time::sleep(Duration::from_millis(45)).await;
                        }
                        _ => break,
                    }
                }

                if let Some(frame) = captured {
                    let raw_seq = {
                        let mut seq_map = coord_clone.region_ocr_sequence.lock();
                        let entry = seq_map.entry(region.id.clone()).or_insert(0);
                        *entry += 1;
                        *entry
                    };
                    coord_clone
                        .process_region_frame(region, raw_seq, frame, cancel_clone, true)
                        .await;
                }
            }));
        }

        for t in tasks {
            let _ = t.await;
        }
        Ok(())
    }

    async fn process_region_frame(
        self: Arc<Self>,
        region: CaptureRegion,
        raw_seq: u64,
        frame: luma_capture::CroppedFrame,
        cancel: CancellationToken,
        immediate_one_shot: bool,
    ) {
        let ocr_res = self
            .ocr
            .recognize_bgra8(
                &region.id,
                raw_seq,
                &region.source_language,
                frame.width,
                frame.height,
                frame.stride,
                &frame.bgra8,
            )
            .await;

        self.ocr_inflight_regions.lock().remove(&region.id);

        if cancel.is_cancelled() {
            return;
        }

        let ocr_out = match ocr_res {
            Ok(o) => o,
            Err(err) => {
                // Invalidate cached frame luma so the next tick retries OCR after worker recovery.
                self.frame_diff.lock().remove_region(&region.id);
                let _ = self.events_tx.send(IpcServerMessage::PipelineError {
                    code: "OCR_ERROR".into(),
                    message_vi: format!("Lỗi nhận dạng OCR cục bộ: {err}"),
                    detail: Some(err.to_string()),
                });
                return;
            }
        };

        let stabilized = {
            let mut stab = self.stabilizer.lock();
            if immediate_one_shot {
                stab.observe_immediate(&region.id, &ocr_out.text, ocr_out.confidence)
            } else {
                stab.observe(&region.id, &ocr_out.text, ocr_out.confidence)
            }
        };

        let Some(stab_sub) = stabilized else {
            return;
        };

        {
            let mut latest_stab = self.latest_stabilized_seq.lock();
            let cur = latest_stab.entry(region.id.clone()).or_insert(0);
            if stab_sub.sequence < *cur {
                return;
            }
            *cur = stab_sub.sequence;
        }

        let permit = match Arc::clone(&self.translation_semaphore).try_acquire_owned() {
            Ok(p) => p,
            Err(_) => {
                // Bounded translation concurrency: wait briefly or drop if superseded
                match tokio::time::timeout(
                    Duration::from_secs(2),
                    Arc::clone(&self.translation_semaphore).acquire_owned(),
                )
                .await
                {
                    Ok(Ok(p)) => p,
                    _ => return,
                }
            }
        };

        // Re-check staleness before calling cloud translation
        if cancel.is_cancelled() {
            drop(permit);
            return;
        }
        if self
            .latest_stabilized_seq
            .lock()
            .get(&region.id)
            .copied()
            .unwrap_or(0)
            > stab_sub.sequence
        {
            drop(permit);
            return;
        }

        let settings_snapshot = self.settings.read().clone();
        let trans_res = self
            .translator
            .translate_with_cache(
                &stab_sub.text,
                Some(&region.source_language),
                &settings_snapshot,
                &cancel,
            )
            .await;
        drop(permit);

        if cancel.is_cancelled() {
            return;
        }

        let trans_ok = match trans_res {
            Ok(ok) => {
                *self.provider_status.write() = format!("Hoạt động ({})", ok.provider_used);
                ok
            }
            Err(TranslationError::Cancelled) => return,
            Err(err) => {
                let msg_vi = err.user_message_vi();
                *self.provider_status.write() = format!("Lỗi: {msg_vi}");
                let _ = self.events_tx.send(IpcServerMessage::PipelineError {
                    code: "TRANSLATION_ERROR".into(),
                    message_vi: msg_vi,
                    detail: Some(err.to_string()),
                });
                return;
            }
        };

        // Strict out-of-order / stale sequence protection:
        // NEVER allow an older sequence translation to overwrite a newer subtitle!
        {
            let latest_stab_now = self
                .latest_stabilized_seq
                .lock()
                .get(&region.id)
                .copied()
                .unwrap_or(0);
            if stab_sub.sequence < latest_stab_now {
                tracing::debug!(
                    region = %region.id,
                    seq = stab_sub.sequence,
                    latest = latest_stab_now,
                    "Discarding stale out-of-order translation response"
                );
                return;
            }
            let mut disp_map = self.latest_displayed_seq.lock();
            let prev_disp = disp_map.entry(region.id.clone()).or_insert(0);
            if stab_sub.sequence <= *prev_disp {
                return;
            }
            *prev_disp = stab_sub.sequence;
        }

        self.stabilizer
            .lock()
            .set_displayed_overlay_text(Some(&trans_ok.vietnamese_text));

        let latencies = StageLatenciesMs {
            capture_ms: frame.capture_latency_ms,
            ocr_ms: ocr_out.latency_ms,
            stabilization_ms: stab_sub.stabilization_ms,
            translation_ms: trans_ok.latency_ms,
            tts_synthesis_ms: None,
            first_audio_ms: None,
        };

        let tts_dev = self.tts.runtime_state().execution_device;
        let event = SubtitleEvent {
            region_id: region.id.clone(),
            sequence: stab_sub.sequence,
            source_language: region.source_language.clone(),
            original_text: stab_sub.text.clone(),
            vietnamese_text: trans_ok.vietnamese_text.clone(),
            provider: trans_ok.provider_used.clone(),
            from_cache: trans_ok.from_cache,
            ocr_device: ocr_out.inference_device.clone(),
            tts_device: tts_dev,
            latencies: latencies.clone(),
            timestamp_utc: Utc::now(),
        };

        *self.current_subtitle.write() = Some(event.clone());
        let _ = self.store.append_history(
            &event.region_id,
            &event.source_language,
            &event.original_text,
            &event.vietnamese_text,
            &event.provider,
        );

        let _ = self.events_tx.send(IpcServerMessage::SubtitleUpdated {
            subtitle: event.clone(),
        });

        if settings_snapshot.tts_enabled {
            match settings_snapshot.tts_overlap_policy {
                TtsOverlapPolicy::SkipToLatest => {
                    self.tts_wait_queue.lock().clear();
                    self.dispatch_tts_immediately(
                        &event.region_id,
                        event.sequence,
                        &event.vietnamese_text,
                        latencies,
                    )
                    .await;
                }
                TtsOverlapPolicy::WaitFinish => {
                    let queued = {
                        let mut q = self.tts_wait_queue.lock();
                        if !self.tts.is_busy() && q.is_empty() {
                            false
                        } else {
                            if q.len() >= MAX_TTS_WAIT_QUEUE {
                                q.pop_front();
                            }
                            q.push_back(QueuedTtsItem {
                                region_id: event.region_id.clone(),
                                sequence: event.sequence,
                                vietnamese_text: event.vietnamese_text.clone(),
                                latencies: latencies.clone(),
                            });
                            true
                        }
                    };
                    if queued {
                        self.tts_wait_notify.notify_one();
                    } else {
                        self.dispatch_tts_immediately(
                            &event.region_id,
                            event.sequence,
                            &event.vietnamese_text,
                            latencies,
                        )
                        .await;
                    }
                }
            }
        }
    }

    async fn dispatch_tts_immediately(
        &self,
        region_id: &str,
        sequence: u64,
        vietnamese_text: &str,
        latencies: StageLatenciesMs,
    ) {
        {
            let mut map = self.utterance_to_subtitle.lock();
            if map.len() > 64 {
                map.clear();
            }
        }

        match self.tts.speak_latest(vietnamese_text).await {
            Ok(utt_id) if utt_id > 0 => {
                self.utterance_to_subtitle.lock().insert(
                    utt_id,
                    (region_id.to_string(), sequence, latencies),
                );
            }
            Ok(_) => {}
            Err(err) => {
                let _ = self.events_tx.send(IpcServerMessage::PipelineError {
                    code: "TTS_ERROR".into(),
                    message_vi: format!("Lỗi đọc giọng nói (TTS): {err}"),
                    detail: Some(err.to_string()),
                });
            }
        }
    }

    pub async fn shutdown_all(&self) {
        self.stop_monitoring().await;
        self.capturer.shutdown();
        self.ocr.shutdown().await;
        self.tts.shutdown().await;
        self.root_shutdown.cancel();
    }
}

#[async_trait]
impl IpcCommandHandler for PipelineCoordinator {
    async fn handle_request(&self, req: IpcRequest) -> IpcServerMessage {
        let req_id = req.request_id();
        match req {
            IpcRequest::GetState { .. } => IpcServerMessage::Response {
                request_id: req_id,
                ok: true,
                error: None,
                state: Some(self.snapshot()),
                monitors: None,
                audio_devices: None,
                history: None,
                test_translation_result: None,
            },
            IpcRequest::ListMonitors { .. } => {
                match self.capturer.list_monitors() {
                    Ok(mons) => IpcServerMessage::Response {
                        request_id: req_id,
                        ok: true,
                        error: None,
                        state: None,
                        monitors: Some(mons),
                        audio_devices: None,
                        history: None,
                        test_translation_result: None,
                    },
                    Err(e) => error_response(req_id, e.to_string()),
                }
            }
            IpcRequest::ListAudioDevices { .. } => IpcServerMessage::Response {
                request_id: req_id,
                ok: true,
                error: None,
                state: None,
                monitors: None,
                audio_devices: Some(luma_audio::list_output_devices()),
                history: None,
                test_translation_result: None,
            },
            IpcRequest::UpsertRegion { region, .. } => {
                let mons: Vec<MonitorInfo> = self.capturer.list_monitors().unwrap_or_default();
                let validated = match validate_and_clamp_region(region, &mons) {
                    Ok(r) => r,
                    Err(e) => return error_response(req_id, e.to_string()),
                };
                {
                    let mut list = self.regions.write();
                    if let Some(existing) = list.iter_mut().find(|r| r.id == validated.id) {
                        *existing = validated.clone();
                    } else {
                        list.push(validated.clone());
                    }
                    let _ = self.store.save_regions(&list);
                }
                self.reset_region_tracking(&validated.id, false);
                let snap = self.snapshot();
                ok_state_response(req_id, snap)
            }
            IpcRequest::DeleteRegion { region_id, .. } => {
                {
                    let mut list = self.regions.write();
                    list.retain(|r| r.id != region_id);
                    let _ = self.store.save_regions(&list);
                }
                self.reset_region_tracking(&region_id, true);
                let snap = self.snapshot();
                ok_state_response(req_id, snap)
            }
            IpcRequest::SetRegionEnabled {
                region_id, enabled, ..
            } => {
                {
                    let mut list = self.regions.write();
                    if let Some(r) = list.iter_mut().find(|r| r.id == region_id) {
                        r.enabled = enabled;
                    }
                    let _ = self.store.save_regions(&list);
                }
                self.reset_region_tracking(&region_id, false);
                ok_state_response(req_id, self.snapshot())
            }
            IpcRequest::StartMonitoring { .. } => {
                // Upgrade self via temporary Arc wrapper? Wait: `handle_request` takes `&self`.
                // Let's handle StartMonitoring cleanly via `start_monitoring_from_ref`!
                error_response(req_id, "Internal handler dispatch mismatch".into())
            }
            IpcRequest::StopMonitoring { .. } => {
                self.stop_monitoring().await;
                ok_state_response(req_id, self.snapshot())
            }
            IpcRequest::TranslateOnce { .. } => {
                error_response(req_id, "Internal handler dispatch mismatch".into())
            }
            IpcRequest::UpdateSettings { settings, .. } => {
                let prev = self.settings.read().clone();
                let prev_tts_mode = prev.tts_execution_mode;
                let prev_tts_enabled = prev.tts_enabled;
                let prev_overlap = prev.tts_overlap_policy;
                let prev_audio_dev = prev.audio_output_device.clone();
                let translation_cfg_changed = prev.active_provider != settings.active_provider
                    || prev.fallback_providers != settings.fallback_providers
                    || prev.credentials != settings.credentials
                    || (!prev.cloud_consent_granted && settings.cloud_consent_granted);

                self.tts.set_volume(settings.tts_volume);
                if settings.audio_output_device != prev_audio_dev {
                    self.tts.set_output_device(settings.audio_output_device.clone());
                }
                if translation_cfg_changed {
                    // Re-evaluate current screen subtitle immediately using the newly selected online API!
                    self.reset_pipeline_tracking();
                }
                self.stabilizer
                    .lock()
                    .set_instant_mode(settings.instant_stabilization);
                if prev_tts_enabled && !settings.tts_enabled {
                    self.tts_wait_queue.lock().clear();
                    self.tts.stop_all().await;
                } else if prev_overlap == TtsOverlapPolicy::WaitFinish
                    && settings.tts_overlap_policy == TtsOverlapPolicy::SkipToLatest
                {
                    // If user switches to SkipToLatest while sentences are waiting, jump straight to newest!
                    let newest_queued = {
                        let mut q = self.tts_wait_queue.lock();
                        let last = q.pop_back();
                        q.clear();
                        last
                    };
                    if let Some(item) = newest_queued {
                        self.dispatch_tts_immediately(
                            &item.region_id,
                            item.sequence,
                            &item.vietnamese_text,
                            item.latencies,
                        )
                        .await;
                    }
                }
                *self.provider_status.write() =
                    format!("Sẵn sàng ({})", settings.active_provider.display_name());
                *self.settings.write() = settings.clone();
                let _ = self.store.save_settings(&settings);

                if settings.tts_execution_mode != prev_tts_mode {
                    let tts_bg = Arc::clone(&self.tts);
                    let ocr_bg = Arc::clone(&self.ocr);
                    let ev_tx = self.events_tx.clone();
                    let new_mode = settings.tts_execution_mode;
                    tokio::spawn(async move {
                        if let Err(err) = tts_bg.set_execution_mode(new_mode).await {
                            let _ = ev_tx.send(IpcServerMessage::PipelineError {
                                code: "TTS_ERROR".into(),
                                message_vi: format!("Lỗi khởi động lại thiết bị TTS: {err}"),
                                detail: Some(err.to_string()),
                            });
                        }
                        let _ = ev_tx.send(IpcServerMessage::WorkerStatus {
                            ocr_worker: ocr_bg.runtime_state(),
                            tts_worker: tts_bg.runtime_state(),
                        });
                    });
                }
                ok_state_response(req_id, self.snapshot())
            }
            IpcRequest::RegisterOverlayWindow {
                hwnd,
                capture_excluded,
                x,
                y,
                width,
                height,
                ..
            } => {
                *self.overlay_info.write() = OverlayWindowInfo {
                    hwnd,
                    capture_excluded,
                    bounds: Some(RectPx {
                        x,
                        y,
                        width,
                        height,
                    }),
                };
                {
                    let mut s = self.settings.write();
                    if s.overlay.x != x
                        || s.overlay.y != y
                        || s.overlay.width != width
                        || s.overlay.height != height
                    {
                        s.overlay.x = x;
                        s.overlay.y = y;
                        s.overlay.width = width;
                        s.overlay.height = height;
                        let _ = self.store.save_settings(&s);
                    }
                }
                IpcServerMessage::Response {
                    request_id: req_id,
                    ok: true,
                    error: None,
                    state: None,
                    monitors: None,
                    audio_devices: None,
                    history: None,
                    test_translation_result: None,
                }
            }
            IpcRequest::TestTranslation {
                provider,
                settings_override,
                ..
            } => {
                let eff = settings_override.unwrap_or_else(|| self.settings.read().clone());
                let kind = provider.unwrap_or(eff.active_provider);
                match self
                    .translator
                    .test_provider_connection(kind, &eff.credentials)
                    .await
                {
                    Ok((vi, latency_ms)) => IpcServerMessage::Response {
                        request_id: req_id,
                        ok: true,
                        error: None,
                        state: None,
                        monitors: None,
                        audio_devices: None,
                        history: None,
                        test_translation_result: Some(TranslationTestResult {
                            provider: kind.display_name().to_string(),
                            sample_source: "Hello! Nice to meet you.".to_string(),
                            vietnamese_output: vi,
                            latency_ms,
                        }),
                    },
                    Err(e) => error_response(req_id, e.user_message_vi()),
                }
            }
            IpcRequest::TestTts {
                text,
                device_override,
                volume_override,
                mode_override,
                chime_only,
                ..
            } => {
                if let Some(ref dev) = device_override {
                    let normalized = Some(dev.trim().to_string())
                        .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"));
                    self.tts.set_output_device(normalized);
                }
                if let Some(vol) = volume_override {
                    self.tts.set_volume(vol);
                }
                if let Some(mode) = mode_override {
                    let _ = self.tts.set_execution_mode(mode).await;
                }

                if chime_only == Some(true) {
                    return match self.tts.play_test_chime(device_override, volume_override) {
                        Ok(()) => IpcServerMessage::Response {
                            request_id: req_id,
                            ok: true,
                            error: None,
                            state: None,
                            monitors: None,
                            audio_devices: None,
                            history: None,
                            test_translation_result: None,
                        },
                        Err(e) => error_response(
                            req_id,
                            format!("Không thể phát âm thanh thử nghiệm ra thiết bị đã chọn: {e}"),
                        ),
                    };
                }

                let sample = text
                    .as_deref()
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .unwrap_or("Xin chào! Thiết bị âm thanh đầu ra của LumaTranslate đang hoạt động tốt.");
                match self.tts.speak_latest(sample).await {
                    Ok(_) => IpcServerMessage::Response {
                        request_id: req_id,
                        ok: true,
                        error: None,
                        state: None,
                        monitors: None,
                        audio_devices: None,
                        history: None,
                        test_translation_result: None,
                    },
                    Err(e) => {
                        // If offline during first-run setup, fall back to built-in pure-Rust chime so speaker testing still works!
                        if self.tts.play_test_chime(device_override, volume_override).is_ok() {
                            IpcServerMessage::Response {
                                request_id: req_id,
                                ok: true,
                                error: None,
                                state: None,
                                monitors: None,
                                audio_devices: None,
                                history: None,
                                test_translation_result: None,
                            }
                        } else {
                            error_response(
                                req_id,
                                format!("Không thể phát giọng đọc thử nghiệm: {e}"),
                            )
                        }
                    }
                }
            }
            IpcRequest::QueryHistory {
                search_query,
                limit,
                offset,
                ..
            } => match self
                .store
                .query_history(search_query.as_deref(), limit, offset)
            {
                Ok(entries) => IpcServerMessage::Response {
                    request_id: req_id,
                    ok: true,
                    error: None,
                    state: None,
                    monitors: None,
                    audio_devices: None,
                    history: Some(entries),
                    test_translation_result: None,
                },
                Err(e) => error_response(req_id, e.to_string()),
            },
            IpcRequest::ClearHistory { .. } => match self.store.clear_history() {
                Ok(()) => ok_state_response(req_id, self.snapshot()),
                Err(e) => error_response(req_id, e.to_string()),
            },
            IpcRequest::ClearCache { .. } => match self.store.clear_cache() {
                Ok(()) => ok_state_response(req_id, self.snapshot()),
                Err(e) => error_response(req_id, e.to_string()),
            },
            IpcRequest::Shutdown { .. } => {
                self.shutdown_all().await;
                IpcServerMessage::Response {
                    request_id: req_id,
                    ok: true,
                    error: None,
                    state: None,
                    monitors: None,
                    audio_devices: None,
                    history: None,
                    test_translation_result: None,
                }
            }
        }
    }
}

/// Wrapper holding `Arc<PipelineCoordinator>` so `StartMonitoring` can clone the `Arc` cleanly.
pub struct CoordinatorIpcAdapter(pub Arc<PipelineCoordinator>);

#[async_trait]
impl IpcCommandHandler for CoordinatorIpcAdapter {
    async fn handle_request(&self, req: IpcRequest) -> IpcServerMessage {
        let req_id = req.request_id();
        if matches!(req, IpcRequest::StartMonitoring { .. }) {
            return match self.0.start_monitoring().await {
                Ok(()) => ok_state_response(req_id, self.0.snapshot()),
                Err(msg) => error_response(req_id, msg),
            };
        }
        if matches!(req, IpcRequest::TranslateOnce { .. }) {
            return match self.0.translate_once().await {
                Ok(()) => ok_state_response(req_id, self.0.snapshot()),
                Err(msg) => error_response(req_id, msg),
            };
        }
        self.0.handle_request(req).await
    }
}

fn ok_state_response(request_id: u64, state: AppStateSnapshot) -> IpcServerMessage {
    IpcServerMessage::Response {
        request_id,
        ok: true,
        error: None,
        state: Some(state),
        monitors: None,
        audio_devices: None,
        history: None,
        test_translation_result: None,
    }
}

fn error_response(request_id: u64, message: String) -> IpcServerMessage {
    IpcServerMessage::Response {
        request_id,
        ok: false,
        error: Some(message),
        state: None,
        monitors: None,
        audio_devices: None,
        history: None,
        test_translation_result: None,
    }
}

pub fn create_default_audio_player(
    initial_volume: f32,
    initial_device: Option<String>,
) -> Arc<AudioPlayer> {
    Arc::new(AudioPlayer::new_with_device(initial_volume, initial_device))
}
