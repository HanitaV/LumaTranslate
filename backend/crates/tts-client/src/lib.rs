//! Hybrid TTS client & latest-subtitle-wins speech scheduler:
//! - Online pure-Rust Microsoft Edge TTS (`vi-VN-HoaiMyNeural` / `vi-VN-NamMinhNeural`, 0 MB VRAM)
//! - Local supervised VieNeu-TTS v3 Turbo worker (48 kHz `f32le` PCM)

pub mod edge;

use async_trait::async_trait;
use crate::edge::EdgeTtsClient;
use luma_audio::AudioPlayer;
use luma_core::{
    read_worker_frame, write_worker_frame, TtsExecutionMode, WorkerRuntimeState,
};
use parking_lot::RwLock;
use std::path::PathBuf;
use std::process::Stdio;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};
use thiserror::Error;
use tokio::io::{AsyncBufReadExt, BufReader};
use tokio::process::{Child, ChildStdin, Command};
use tokio::sync::{mpsc, watch, Mutex};

#[derive(Debug, Error)]
pub enum TtsClientError {
    #[error("TTS worker launch failed: {0}")]
    LaunchFailed(String),
    #[error("TTS worker IPC error: {0}")]
    Ipc(String),
    #[error("TTS worker error: {0}")]
    WorkerError(String),
}

#[derive(Debug, Clone)]
pub struct SpeechTimingReport {
    pub utterance_id: u64,
    pub first_audio_ms: u64,
    pub total_synthesis_ms: u64,
    pub inference_device: String,
}

#[async_trait]
pub trait SpeechSynthesizer: Send + Sync {
    /// Queue Vietnamese subtitle text for immediate synthesis & playback using
    /// `latest-subtitle-wins` semantics.
    async fn speak_latest(&self, vietnamese_text: &str) -> Result<u64, TtsClientError>;
    async fn stop_all(&self);
    fn is_busy(&self) -> bool {
        false
    }
    async fn set_execution_mode(&self, mode: TtsExecutionMode) -> Result<(), TtsClientError>;
    fn set_volume(&self, volume: f32);
    fn set_output_device(&self, _device_name: Option<String>) {}
    fn play_test_chime(
        &self,
        _device_override: Option<String>,
        _volume_override: Option<f32>,
    ) -> Result<(), TtsClientError> {
        Ok(())
    }
    async fn speak_test_voice(
        &self,
        mode: TtsExecutionMode,
        vietnamese_text: &str,
        device_override: Option<String>,
        volume_override: Option<f32>,
    ) -> Result<u64, TtsClientError> {
        if let Some(dev) = device_override {
            let normalized = Some(dev.trim().to_string())
                .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"));
            self.set_output_device(normalized);
        }
        if let Some(vol) = volume_override {
            self.set_volume(vol);
        }
        self.set_execution_mode(mode).await?;
        self.speak_latest(vietnamese_text).await
    }
    fn runtime_state(&self) -> WorkerRuntimeState;
    async fn shutdown(&self);
}

#[derive(Debug, Clone)]
pub struct TtsWorkerConfig {
    pub python_exe: PathBuf,
    pub worker_script: PathBuf,
    pub models_dir: PathBuf,
    pub execution_mode: TtsExecutionMode,
    pub voice: String,
    pub min_free_vram_mb: u64,
}

pub struct SupervisedTtsClient {
    config: RwLock<TtsWorkerConfig>,
    audio: Arc<AudioPlayer>,
    stdin_tx: Mutex<Option<ChildStdin>>,
    child_proc: Arc<Mutex<Option<Child>>>,
    state: Arc<RwLock<WorkerRuntimeState>>,
    latest_utterance_id: Arc<AtomicU64>,
    active_synthesis_id: Arc<AtomicU64>,
    next_request_id: AtomicU64,
    last_spoken_text: RwLock<Option<String>>,
    timing_tx: Option<mpsc::Sender<SpeechTimingReport>>,
}

impl SupervisedTtsClient {
    pub fn new(
        config: TtsWorkerConfig,
        audio: Arc<AudioPlayer>,
        timing_tx: Option<mpsc::Sender<SpeechTimingReport>>,
    ) -> Self {
        Self::with_shared_utterance(
            config,
            audio,
            Arc::new(AtomicU64::new(0)),
            Arc::new(AtomicU64::new(0)),
            timing_tx,
        )
    }

    pub fn with_shared_utterance(
        config: TtsWorkerConfig,
        audio: Arc<AudioPlayer>,
        latest_utterance_id: Arc<AtomicU64>,
        active_synthesis_id: Arc<AtomicU64>,
        timing_tx: Option<mpsc::Sender<SpeechTimingReport>>,
    ) -> Self {
        Self {
            config: RwLock::new(config),
            audio,
            stdin_tx: Mutex::new(None),
            child_proc: Arc::new(Mutex::new(None)),
            state: Arc::new(RwLock::new(WorkerRuntimeState::default())),
            latest_utterance_id,
            active_synthesis_id,
            next_request_id: AtomicU64::new(1),
            last_spoken_text: RwLock::new(None),
            timing_tx,
        }
    }

    /// Gracefully stop and kill the Python TTS worker without shutting down the shared `AudioPlayer`.
    /// Kills `child_proc` FIRST so any in-progress 180-second `read_worker_frame` initialization
    /// breaks immediately on pipe EOF instead of deadlocking `stdin_tx.lock()`!
    pub async fn suspend_worker(&self) {
        self.stop_all().await;
        self.kill_existing_child().await;
        if let Ok(mut guard) =
            tokio::time::timeout(Duration::from_millis(250), self.stdin_tx.lock()).await
        {
            if let Some(mut stdin) = guard.take() {
                let req = serde_json::json!({
                    "cmd": "shutdown",
                    "request_id": self.next_request_id.fetch_add(1, Ordering::Relaxed),
                });
                let _ = write_worker_frame(&mut stdin, &req, &[]).await;
            }
        }
        self.state.write().ready = false;
    }

    /// Switch local execution mode and ensure the worker is initialized.
    pub async fn set_execution_mode_and_init(
        &self,
        mode: TtsExecutionMode,
    ) -> Result<(), TtsClientError> {
        let changed = {
            let mut cfg = self.config.write();
            if cfg.execution_mode == mode {
                false
            } else {
                cfg.execution_mode = mode;
                true
            }
        };
        if !changed && self.state.read().ready && self.stdin_tx.lock().await.is_some() {
            return Ok(());
        }
        self.stop_all().await;
        let mut guard = self.stdin_tx.lock().await;
        if let Some(mut old_stdin) = guard.take() {
            let req = serde_json::json!({"cmd": "shutdown", "request_id": 0});
            let _ = write_worker_frame(&mut old_stdin, &req, &[]).await;
        }
        self.spawn_worker_locked(&mut guard, false).await
    }

    async fn speak_utterance_with_id(
        &self,
        utterance_id: u64,
        cleaned: &str,
    ) -> Result<u64, TtsClientError> {
        *self.last_spoken_text.write() = Some(cleaned.to_string());
        self.active_synthesis_id.store(utterance_id, Ordering::Release);

        let mut guard = self.stdin_tx.lock().await;
        if guard.is_none() || !self.state.read().ready {
            let is_restart = guard.is_some();
            if let Err(e) = self.spawn_worker_locked(&mut guard, is_restart).await {
                let _ = self.active_synthesis_id.compare_exchange(
                    utterance_id,
                    0,
                    Ordering::AcqRel,
                    Ordering::Acquire,
                );
                return Err(e);
            }
        }

        let req = serde_json::json!({
            "cmd": "synthesize",
            "request_id": self.next_request_id.fetch_add(1, Ordering::Relaxed),
            "utterance_id": utterance_id,
            "text": cleaned,
        });

        let send_res = if let Some(ref mut stdin) = *guard {
            write_worker_frame(stdin, &req, &[]).await
        } else {
            Err(luma_core::FramingError::Eof)
        };

        if send_res.is_err() {
            tracing::warn!("TTS worker pipe broken; restarting worker and retrying utterance");
            if let Err(e) = self.spawn_worker_locked(&mut guard, true).await {
                let _ = self.active_synthesis_id.compare_exchange(
                    utterance_id,
                    0,
                    Ordering::AcqRel,
                    Ordering::Acquire,
                );
                return Err(e);
            }
            if let Some(ref mut stdin) = *guard {
                if let Err(e) = write_worker_frame(stdin, &req, &[]).await {
                    let _ = self.active_synthesis_id.compare_exchange(
                        utterance_id,
                        0,
                        Ordering::AcqRel,
                        Ordering::Acquire,
                    );
                    return Err(TtsClientError::Ipc(e.to_string()));
                }
            }
        }

        Ok(utterance_id)
    }

    pub async fn initialize(&self) -> Result<(), TtsClientError> {
        let mut stdin_guard = self.stdin_tx.lock().await;
        if stdin_guard.is_some() && self.state.read().ready {
            return Ok(());
        }
        self.spawn_worker_locked(&mut stdin_guard, false).await
    }

    async fn kill_existing_child(&self) {
        if let Some(mut old_child) = self.child_proc.lock().await.take() {
            let _ = old_child.kill().await;
            let _ = old_child.wait().await;
        }
    }

    async fn spawn_worker_locked(
        &self,
        stdin_slot: &mut Option<ChildStdin>,
        is_restart: bool,
    ) -> Result<(), TtsClientError> {
        *stdin_slot = None;
        self.kill_existing_child().await;

        let cfg = self.config.read().clone();
        let mut cmd = Command::new(&cfg.python_exe);
        cmd.arg("-u")
            .arg(&cfg.worker_script)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .kill_on_drop(true)
            .env("PYTHONUTF8", "1")
            .env("PYTHONIOENCODING", "utf-8")
            .env("HF_HUB_DISABLE_SYMLINKS_WARNING", "1");

        #[cfg(windows)]
        {
            const CREATE_NO_WINDOW: u32 = 0x08000000;
            cmd.creation_flags(CREATE_NO_WINDOW);
        }

        let mut child = cmd
            .spawn()
            .map_err(|e| TtsClientError::LaunchFailed(format!("{}: {e}", cfg.python_exe.display())))?;

        let mut stdin = child
            .stdin
            .take()
            .ok_or_else(|| TtsClientError::LaunchFailed("Missing TTS worker stdin".into()))?;
        let mut stdout = child
            .stdout
            .take()
            .ok_or_else(|| TtsClientError::LaunchFailed("Missing TTS worker stdout".into()))?;

        if let Some(stderr) = child.stderr.take() {
            tokio::spawn(async move {
                let mut lines = BufReader::new(stderr).lines();
                while let Ok(Some(line)) = lines.next_line().await {
                    tracing::debug!(target: "tts_worker_stderr", "{line}");
                }
            });
        }

        // Store `child` immediately so `suspend_worker` / `kill_existing_child` can abort a stuck
        // initialization (e.g. offline HuggingFace DNS retries) in <5ms without waiting 180s!
        *self.child_proc.lock().await = Some(child);

        let init_req = serde_json::json!({
            "cmd": "init",
            "request_id": self.next_request_id.fetch_add(1, Ordering::Relaxed),
            "execution_mode": cfg.execution_mode.as_str(),
            "models_dir": cfg.models_dir.to_string_lossy(),
            "voice": cfg.voice,
            "min_free_vram_mb": cfg.min_free_vram_mb,
        });

        if let Err(e) = write_worker_frame(&mut stdin, &init_req, &[]).await {
            self.kill_existing_child().await;
            return Err(TtsClientError::Ipc(e.to_string()));
        }

        let init_read = tokio::time::timeout(
            Duration::from_secs(45),
            read_worker_frame(&mut stdout),
        )
        .await;

        let (resp, _) = match init_read {
            Ok(Ok(pair)) => pair,
            Ok(Err(e)) => {
                self.kill_existing_child().await;
                return Err(TtsClientError::Ipc(e.to_string()));
            }
            Err(_) => {
                self.kill_existing_child().await;
                return Err(TtsClientError::Ipc("TTS worker initialization timed out".into()));
            }
        };

        if resp.get("ok").and_then(|v| v.as_bool()) != Some(true) {
            let err = resp
                .get("error")
                .and_then(|v| v.as_str())
                .unwrap_or("TTS init failed")
                .to_string();
            self.kill_existing_child().await;
            let mut st = self.state.write();
            st.ready = false;
            st.execution_device = "error".to_string();
            st.last_error = Some(err.clone());
            return Err(TtsClientError::WorkerError(err));
        }

        {
            let mut st = self.state.write();
            st.ready = true;
            st.execution_device = resp
                .get("device")
                .and_then(|v| v.as_str())
                .unwrap_or("cpu")
                .to_string();
            st.fallback_reason = resp
                .get("fallback_reason")
                .and_then(|v| v.as_str())
                .map(ToString::to_string);
            if is_restart {
                st.restart_count += 1;
            }
            st.last_error = None;
        }

        // Spawn asynchronous stdout reader streaming chunks directly to AudioPlayer
        let audio = Arc::clone(&self.audio);
        let state = Arc::clone(&self.state);
        let latest_id = Arc::clone(&self.latest_utterance_id);
        let active_synth = Arc::clone(&self.active_synthesis_id);
        let timing_tx = self.timing_tx.clone();

        tokio::spawn(async move {
            let mut first_audio_timers: std::collections::HashMap<u64, Instant> =
                std::collections::HashMap::new();
            loop {
                match read_worker_frame(&mut stdout).await {
                    Ok((header, payload)) => {
                        let event = header.get("event").and_then(|v| v.as_str()).unwrap_or("");
                        let utt_id = header
                            .get("utterance_id")
                            .and_then(|v| v.as_u64())
                            .unwrap_or(0);

                        match event {
                            "audio_chunk" => {
                                // Discard stale audio chunks if a newer subtitle has superseded this utterance!
                                if utt_id == 0 || utt_id < latest_id.load(Ordering::Acquire) {
                                    continue;
                                }
                                let chunk_idx = header
                                    .get("chunk_index")
                                    .and_then(|v| v.as_u64())
                                    .unwrap_or(0);
                                let sr = header
                                    .get("sample_rate")
                                    .and_then(|v| v.as_u64())
                                    .unwrap_or(48000) as u32;
                                let channels = header
                                    .get("channels")
                                    .and_then(|v| v.as_u64())
                                    .unwrap_or(1) as u16;
                                if chunk_idx == 0 {
                                    first_audio_timers.insert(utt_id, Instant::now());
                                    let _ = audio.begin_utterance(utt_id);
                                }
                                let _ = audio.append_f32_le_bytes(utt_id, sr, channels, &payload);
                            }
                            "done" => {
                                let _ = active_synth.compare_exchange(
                                    utt_id,
                                    0,
                                    Ordering::AcqRel,
                                    Ordering::Acquire,
                                );
                                first_audio_timers.remove(&utt_id);
                                let first_ms = header
                                    .get("first_chunk_latency_ms")
                                    .and_then(|v| v.as_u64())
                                    .unwrap_or(0);
                                let total_ms = header
                                    .get("latency_ms")
                                    .and_then(|v| v.as_u64())
                                    .unwrap_or(0);
                                let dev = header
                                    .get("inference_device")
                                    .and_then(|v| v.as_str())
                                    .unwrap_or("cuda")
                                    .to_string();
                                if let Some(fb) =
                                    header.get("fallback_reason").and_then(|v| v.as_str())
                                {
                                    let mut st = state.write();
                                    st.execution_device = dev.clone();
                                    st.fallback_reason = Some(fb.to_string());
                                }
                                if let Some(ref tx) = timing_tx {
                                    let _ = tx.try_send(SpeechTimingReport {
                                        utterance_id: utt_id,
                                        first_audio_ms: first_ms,
                                        total_synthesis_ms: total_ms,
                                        inference_device: dev,
                                    });
                                }
                            }
                            "cancelled" => {
                                let _ = active_synth.compare_exchange(
                                    utt_id,
                                    0,
                                    Ordering::AcqRel,
                                    Ordering::Acquire,
                                );
                                first_audio_timers.remove(&utt_id);
                            }
                            _ => {
                                if header.get("ok").and_then(|v| v.as_bool()) == Some(false) {
                                    active_synth.store(0, Ordering::Release);
                                    if let Some(err_str) =
                                        header.get("error").and_then(|v| v.as_str())
                                    {
                                        tracing::error!("TTS synthesis worker error: {err_str}");
                                        state.write().last_error = Some(err_str.to_string());
                                    }
                                }
                            }
                        }
                    }
                    Err(err) => {
                        active_synth.store(0, Ordering::Release);
                        tracing::warn!("TTS worker stdout closed/broken: {err}");
                        let mut st = state.write();
                        st.ready = false;
                        break;
                    }
                }
            }
        });

        *stdin_slot = Some(stdin);
        Ok(())
    }
}

#[async_trait]
impl SpeechSynthesizer for SupervisedTtsClient {
    async fn speak_latest(&self, vietnamese_text: &str) -> Result<u64, TtsClientError> {
        let cleaned = vietnamese_text.trim();
        if cleaned.is_empty() {
            return Ok(0);
        }

        // Latest-subtitle-wins: immediately stop obsolete playback and advance utterance ID.
        let utterance_id = self.latest_utterance_id.fetch_add(1, Ordering::AcqRel) + 1;
        self.audio.stop_immediately();
        self.speak_utterance_with_id(utterance_id, cleaned).await
    }

    async fn stop_all(&self) {
        let new_floor = self.latest_utterance_id.fetch_add(1, Ordering::AcqRel) + 1;
        self.active_synthesis_id.store(0, Ordering::Release);
        self.audio.stop_immediately();
        *self.last_spoken_text.write() = None;

        if let Ok(mut guard) =
            tokio::time::timeout(Duration::from_millis(200), self.stdin_tx.lock()).await
        {
            if let Some(ref mut stdin) = *guard {
                let cancel_req = serde_json::json!({
                    "cmd": "cancel",
                    "request_id": self.next_request_id.fetch_add(1, Ordering::Relaxed),
                    "utterance_id": new_floor,
                });
                let _ = write_worker_frame(stdin, &cancel_req, &[]).await;
            }
        }
    }

    fn is_busy(&self) -> bool {
        self.active_synthesis_id.load(Ordering::Acquire) != 0 || self.audio.is_playing()
    }

    async fn set_execution_mode(&self, mode: TtsExecutionMode) -> Result<(), TtsClientError> {
        let changed = {
            let mut cfg = self.config.write();
            if cfg.execution_mode == mode {
                false
            } else {
                cfg.execution_mode = mode;
                true
            }
        };
        if !changed {
            return Ok(());
        }
        self.stop_all().await;
        let mut guard = self.stdin_tx.lock().await;
        if let Some(mut old_stdin) = guard.take() {
            let req = serde_json::json!({"cmd": "shutdown", "request_id": 0});
            let _ = write_worker_frame(&mut old_stdin, &req, &[]).await;
        }
        self.spawn_worker_locked(&mut guard, false).await
    }

    fn set_volume(&self, volume: f32) {
        self.audio.set_volume(volume);
    }

    fn set_output_device(&self, device_name: Option<String>) {
        self.audio.set_output_device(device_name);
    }

    fn play_test_chime(
        &self,
        device_override: Option<String>,
        volume_override: Option<f32>,
    ) -> Result<(), TtsClientError> {
        self.audio
            .play_test_chime(device_override, volume_override)
            .map_err(TtsClientError::WorkerError)
    }

    fn runtime_state(&self) -> WorkerRuntimeState {
        self.state.read().clone()
    }

    async fn shutdown(&self) {
        self.stop_all().await;
        let mut guard = self.stdin_tx.lock().await;
        if let Some(mut stdin) = guard.take() {
            let req = serde_json::json!({
                "cmd": "shutdown",
                "request_id": self.next_request_id.fetch_add(1, Ordering::Relaxed),
            });
            let _ = write_worker_frame(&mut stdin, &req, &[]).await;
        }
        self.kill_existing_child().await;
        self.audio.shutdown();
        self.state.write().ready = false;
    }
}

/// Hybrid speech synthesizer coordinating instant pure-Rust Microsoft Edge TTS online voices
/// and the optional local VieNeu-TTS v3 Turbo Python worker.
pub struct HybridTtsClient {
    mode: RwLock<TtsExecutionMode>,
    audio: Arc<AudioPlayer>,
    latest_utterance_id: Arc<AtomicU64>,
    active_synthesis_id: Arc<AtomicU64>,
    utterance_watch_tx: watch::Sender<u64>,
    edge: EdgeTtsClient,
    local: Arc<SupervisedTtsClient>,
}

impl HybridTtsClient {
    pub fn new(
        initial_mode: TtsExecutionMode,
        local_config: TtsWorkerConfig,
        audio: Arc<AudioPlayer>,
        timing_tx: Option<mpsc::Sender<SpeechTimingReport>>,
    ) -> Self {
        let latest_utterance_id = Arc::new(AtomicU64::new(0));
        let active_synthesis_id = Arc::new(AtomicU64::new(0));
        let (utterance_watch_tx, _) = watch::channel(0u64);
        let edge = EdgeTtsClient::new(
            initial_mode,
            Arc::clone(&audio),
            Arc::clone(&latest_utterance_id),
            Arc::clone(&active_synthesis_id),
            utterance_watch_tx.clone(),
            timing_tx.clone(),
        );
        let mut adjusted_local_cfg = local_config;
        if initial_mode.is_edge_online() {
            adjusted_local_cfg.execution_mode = TtsExecutionMode::Auto;
        }
        let local = Arc::new(SupervisedTtsClient::with_shared_utterance(
            adjusted_local_cfg,
            Arc::clone(&audio),
            Arc::clone(&latest_utterance_id),
            Arc::clone(&active_synthesis_id),
            timing_tx,
        ));
        Self {
            mode: RwLock::new(initial_mode),
            audio,
            latest_utterance_id,
            active_synthesis_id,
            utterance_watch_tx,
            edge,
            local,
        }
    }

    pub async fn initialize(&self) -> Result<(), TtsClientError> {
        let cur = *self.mode.read();
        if cur.is_edge_online() {
            Ok(())
        } else {
            self.local.initialize().await
        }
    }
}

#[async_trait]
impl SpeechSynthesizer for HybridTtsClient {
    async fn speak_latest(&self, vietnamese_text: &str) -> Result<u64, TtsClientError> {
        let cleaned = vietnamese_text.trim();
        if cleaned.is_empty() {
            return Ok(0);
        }

        let utterance_id = self.latest_utterance_id.fetch_add(1, Ordering::AcqRel) + 1;
        let _ = self.utterance_watch_tx.send(utterance_id);
        self.audio.stop_immediately();

        let cur = *self.mode.read();
        if cur.is_edge_online() {
            self.edge.speak_utterance(utterance_id, cleaned)
        } else {
            self.local.speak_utterance_with_id(utterance_id, cleaned).await
        }
    }

    async fn stop_all(&self) {
        let new_floor = self.latest_utterance_id.fetch_add(1, Ordering::AcqRel) + 1;
        let _ = self.utterance_watch_tx.send(new_floor);
        self.active_synthesis_id.store(0, Ordering::Release);
        self.audio.stop_immediately();
        if !self.mode.read().is_edge_online() {
            self.local.stop_all().await;
        }
    }

    fn is_busy(&self) -> bool {
        self.active_synthesis_id.load(Ordering::Acquire) != 0 || self.audio.is_playing()
    }

    async fn set_execution_mode(&self, mode: TtsExecutionMode) -> Result<(), TtsClientError> {
        let prev = *self.mode.read();
        if prev == mode {
            return Ok(());
        }
        *self.mode.write() = mode;

        let new_floor = self.latest_utterance_id.fetch_add(1, Ordering::AcqRel) + 1;
        let _ = self.utterance_watch_tx.send(new_floor);
        self.audio.stop_immediately();

        if mode.is_edge_online() {
            self.edge.set_mode(mode);
            if !prev.is_edge_online() {
                let local_bg = Arc::clone(&self.local);
                tokio::spawn(async move {
                    local_bg.suspend_worker().await;
                });
            }
            Ok(())
        } else {
            self.local.set_execution_mode_and_init(mode).await
        }
    }

    async fn speak_test_voice(
        &self,
        mode: TtsExecutionMode,
        vietnamese_text: &str,
        device_override: Option<String>,
        volume_override: Option<f32>,
    ) -> Result<u64, TtsClientError> {
        let cleaned = vietnamese_text.trim();
        if cleaned.is_empty() {
            return Ok(0);
        }

        // Cancel any active subtitle speech before starting the explicit voice test
        let new_floor = self.latest_utterance_id.fetch_add(1, Ordering::AcqRel) + 1;
        let _ = self.utterance_watch_tx.send(new_floor);
        self.active_synthesis_id.store(0, Ordering::Release);

        if mode.is_edge_online() {
            self.edge
                .speak_test_direct(mode, cleaned, device_override, volume_override)
                .await
        } else {
            if let Some(dev) = device_override {
                let normalized = Some(dev.trim().to_string())
                    .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"));
                self.audio.set_output_device(normalized);
            }
            if let Some(vol) = volume_override {
                self.audio.set_volume(vol);
            }
            self.set_execution_mode(mode).await?;
            self.local.speak_utterance_with_id(new_floor, cleaned).await
        }
    }

    fn set_volume(&self, volume: f32) {
        self.audio.set_volume(volume);
    }

    fn set_output_device(&self, device_name: Option<String>) {
        self.audio.set_output_device(device_name);
    }

    fn play_test_chime(
        &self,
        device_override: Option<String>,
        volume_override: Option<f32>,
    ) -> Result<(), TtsClientError> {
        self.audio
            .play_test_chime(device_override, volume_override)
            .map_err(TtsClientError::WorkerError)
    }

    fn runtime_state(&self) -> WorkerRuntimeState {
        if self.mode.read().is_edge_online() {
            self.edge.runtime_state()
        } else {
            self.local.runtime_state()
        }
    }

    async fn shutdown(&self) {
        let new_floor = self.latest_utterance_id.fetch_add(1, Ordering::AcqRel) + 1;
        let _ = self.utterance_watch_tx.send(new_floor);
        self.local.suspend_worker().await;
        self.audio.shutdown();
    }
}
