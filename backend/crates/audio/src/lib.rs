//! Low-latency in-memory Windows WASAPI audio player coordinated by the Rust backend.
//! Supports enumerating output devices, live device switching, streaming mono/stereo `f32` PCM,
//! built-in offline chime testing, volume control, and instant interruption.

use luma_core::AudioOutputDeviceInfo;
use parking_lot::Mutex;
use rodio::cpal::traits::{DeviceTrait, HostTrait};
use rodio::{buffer::SamplesBuffer, Decoder, OutputStream, OutputStreamHandle, Sink, Source};
use std::collections::HashSet;
use std::io::Cursor;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{mpsc, Arc};
use std::thread;
use std::time::{Duration, Instant};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum AudioError {
    #[error("Audio playback thread is unavailable")]
    PlaybackUnavailable,
    #[error("Audio decode error: {0}")]
    DecodeFailed(String),
}

/// Enumerate all active Windows WASAPI audio output devices via `rodio::cpal`.
pub fn list_output_devices() -> Vec<AudioOutputDeviceInfo> {
    let host = rodio::cpal::default_host();
    let default_name = host
        .default_output_device()
        .and_then(|d| d.name().ok())
        .unwrap_or_default();

    let mut seen = HashSet::new();
    let mut list = Vec::new();

    if let Ok(devices) = host.output_devices() {
        for dev in devices {
            if let Ok(name) = dev.name() {
                let trimmed = name.trim().to_string();
                if trimmed.is_empty() || !seen.insert(trimmed.clone()) {
                    continue;
                }
                let is_default = !default_name.is_empty() && trimmed == default_name.trim();
                list.push(AudioOutputDeviceInfo {
                    id: trimmed.clone(),
                    name: trimmed,
                    is_default,
                });
            }
        }
    }

    list.sort_by(|a, b| b.is_default.cmp(&a.is_default).then_with(|| a.name.cmp(&b.name)));
    list
}

/// Synthesize a warm, pleasant 4-note stereo chime (`C5 - E5 - G5 - C6`) in pure Rust (0 network/Python needed).
pub fn synthesize_pleasant_test_chime(sample_rate: u32) -> Vec<f32> {
    let sr = sample_rate.max(24000) as f32;
    let total_secs = 0.92f32;
    let total_samples = (sr * total_secs) as usize;
    let notes: [(f32, f32, f32); 4] = [
        (523.25, 0.00, 0.34), // C5
        (659.25, 0.13, 0.36), // E5
        (783.99, 0.26, 0.38), // G5
        (1046.50, 0.39, 0.50), // C6
    ];

    let mut pcm = vec![0.0f32; total_samples];
    for (idx, sample_slot) in pcm.iter_mut().enumerate() {
        let t = idx as f32 / sr;
        let mut acc = 0.0f32;
        for &(freq, start, dur) in &notes {
            if t >= start && t <= start + dur {
                let dt = t - start;
                let attack = (dt / 0.012).min(1.0);
                let decay = (-dt * 6.2).exp();
                let env = attack * decay;
                let fundamental = (2.0 * std::f32::consts::PI * freq * dt).sin();
                let overtone = 0.22 * (2.0 * std::f32::consts::PI * (freq * 2.0) * dt).sin();
                acc += 0.28 * env * (fundamental + overtone);
            }
        }
        *sample_slot = acc.clamp(-0.95, 0.95);
    }
    pcm
}

fn current_default_output_device_name() -> Option<String> {
    rodio::cpal::default_host()
        .default_output_device()
        .and_then(|d| d.name().ok())
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
}

fn open_output_stream_by_name(
    device_id: Option<&str>,
) -> Option<(OutputStream, OutputStreamHandle, Option<String>)> {
    let requested = device_id
        .map(str::trim)
        .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"));

    if let Some(target_name) = requested {
        let host = rodio::cpal::default_host();
        if let Ok(mut devices) = host.output_devices() {
            if let Some(matched) = devices.find(|d| {
                d.name()
                    .map(|n| n.trim().eq_ignore_ascii_case(target_name))
                    .unwrap_or(false)
            }) {
                let resolved_name = matched.name().ok().map(|s| s.trim().to_string());
                if let Ok((stream, handle)) = OutputStream::try_from_device(&matched) {
                    return Some((stream, handle, resolved_name));
                }
            }
        }
        tracing::warn!(
            device = target_name,
            "Requested audio output device unavailable; falling back to Windows system default"
        );
    }

    let def_name = current_default_output_device_name();
    OutputStream::try_default()
        .ok()
        .map(|(stream, handle)| (stream, handle, def_name))
}

/// Decode an in-memory MP3 buffer into `(sample_rate, channels, f32_samples)` using pure-Rust `rodio`/`symphonia`.
pub fn decode_mp3_to_f32(mp3_bytes: Vec<u8>) -> Result<(u32, u16, Vec<f32>), AudioError> {
    if mp3_bytes.is_empty() {
        return Err(AudioError::DecodeFailed("Empty MP3 payload".into()));
    }
    let decoder = Decoder::new_mp3(Cursor::new(mp3_bytes))
        .map_err(|e| AudioError::DecodeFailed(e.to_string()))?;
    let sample_rate = decoder.sample_rate();
    let channels = decoder.channels();
    let samples: Vec<f32> = decoder
        .convert_samples::<f32>()
        .map(|s| if s.is_finite() { s.clamp(-1.0, 1.0) } else { 0.0 })
        .collect();
    if samples.is_empty() {
        return Err(AudioError::DecodeFailed("Decoded 0 PCM samples".into()));
    }
    Ok((sample_rate, channels, samples))
}

enum AudioCmd {
    BeginUtterance {
        utterance_id: u64,
        volume: f32,
    },
    AppendSamples {
        utterance_id: u64,
        sample_rate: u32,
        channels: u16,
        samples: Vec<f32>,
    },
    PlayTestChime {
        device_override: Option<String>,
        volume: f32,
        reply: mpsc::SyncSender<Result<(), String>>,
    },
    PlayTestSamples {
        device_override: Option<String>,
        volume: f32,
        sample_rate: u32,
        channels: u16,
        samples: Vec<f32>,
        reply: mpsc::SyncSender<Result<(), String>>,
    },
    SetOutputDevice(Option<String>),
    SetVolume(f32),
    StopCurrent,
    Shutdown,
}

pub struct AudioPlayer {
    tx: mpsc::Sender<AudioCmd>,
    active_utterance: Mutex<u64>,
    playing_utterance: Arc<AtomicU64>,
    volume: Mutex<f32>,
    selected_device: Mutex<Option<String>>,
    has_device: bool,
}

impl AudioPlayer {
    pub fn new(initial_volume: f32) -> Self {
        Self::new_with_device(initial_volume, None)
    }

    pub fn new_with_device(initial_volume: f32, initial_device: Option<String>) -> Self {
        let (tx, rx) = mpsc::channel::<AudioCmd>();
        let (init_tx, init_rx) = mpsc::sync_channel::<bool>(1);
        let start_dev = initial_device.clone();
        let playing_utterance = Arc::new(AtomicU64::new(0));
        let playing_thread_ref = Arc::clone(&playing_utterance);

        thread::Builder::new()
            .name("luma-wasapi-audio".to_string())
            .spawn(move || {
                let mut active_device_name: Option<String> = start_dev
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"));
                let mut opened = open_output_stream_by_name(active_device_name.as_deref());
                let mut opened_device_label: Option<String> =
                    opened.as_ref().and_then(|(_, _, lbl)| lbl.clone());
                let mut stream_pair: Option<(OutputStream, OutputStreamHandle)> =
                    opened.take().map(|(s, h, _)| (s, h));
                let _ = init_tx.send(stream_pair.is_some());

                let mut current_sink: Option<Sink> = None;
                let mut current_utterance: u64 = 0;
                let mut sink_has_samples = false;
                let mut utterance_started_at: Option<Instant> = None;
                let mut current_volume: f32 = initial_volume.clamp(0.0, 1.5);

                loop {
                    let monitoring_playback =
                        current_sink.is_some() || playing_thread_ref.load(Ordering::Acquire) != 0;

                    let cmd = if monitoring_playback {
                        match rx.recv_timeout(Duration::from_millis(25)) {
                            Ok(c) => c,
                            Err(mpsc::RecvTimeoutError::Timeout) => {
                                let finished = match current_sink {
                                    Some(ref sink) => {
                                        (sink_has_samples && sink.empty())
                                            || (!sink_has_samples
                                                && utterance_started_at.is_some_and(|t| {
                                                    t.elapsed() > Duration::from_secs(3)
                                                }))
                                    }
                                    None => utterance_started_at
                                        .is_some_and(|t| t.elapsed() > Duration::from_secs(2)),
                                };
                                if finished {
                                    current_sink = None;
                                    sink_has_samples = false;
                                    utterance_started_at = None;
                                    let _ = playing_thread_ref.compare_exchange(
                                        current_utterance,
                                        0,
                                        Ordering::AcqRel,
                                        Ordering::Acquire,
                                    );
                                }
                                continue;
                            }
                            Err(mpsc::RecvTimeoutError::Disconnected) => break,
                        }
                    } else {
                        match rx.recv() {
                            Ok(c) => c,
                            Err(_) => break,
                        }
                    };

                    match cmd {
                        AudioCmd::BeginUtterance {
                            utterance_id,
                            volume,
                        } => {
                            if let Some(old_sink) = current_sink.take() {
                                old_sink.stop();
                            }
                            current_utterance = utterance_id;
                            sink_has_samples = false;
                            utterance_started_at = Some(Instant::now());
                            current_volume = volume.clamp(0.0, 1.5);

                            let default_switched = active_device_name.is_none()
                                && current_default_output_device_name() != opened_device_label;
                            if stream_pair.is_none() || default_switched {
                                if let Some((s, h, lbl)) =
                                    open_output_stream_by_name(active_device_name.as_deref())
                                {
                                    opened_device_label = lbl;
                                    stream_pair = Some((s, h));
                                } else {
                                    stream_pair = None;
                                }
                            }

                            let mut created_sink = stream_pair
                                .as_ref()
                                .and_then(|(_, handle)| Sink::try_new(handle).ok());
                            if created_sink.is_none() {
                                // Recover from invalidated WASAPI session (e.g. FxSound / USB headset reconnect)
                                if let Some((s, h, lbl)) =
                                    open_output_stream_by_name(active_device_name.as_deref())
                                {
                                    created_sink = Sink::try_new(&h).ok();
                                    opened_device_label = lbl;
                                    stream_pair = Some((s, h));
                                }
                            }

                            if let Some(sink) = created_sink {
                                sink.set_volume(current_volume);
                                current_sink = Some(sink);
                            } else {
                                let _ = playing_thread_ref.compare_exchange(
                                    utterance_id,
                                    0,
                                    Ordering::AcqRel,
                                    Ordering::Acquire,
                                );
                            }
                        }
                        AudioCmd::AppendSamples {
                            utterance_id,
                            sample_rate,
                            channels,
                            samples,
                        } => {
                            if utterance_id != current_utterance || samples.is_empty() {
                                continue;
                            }
                            if current_sink.is_none() {
                                if let Some((_, ref handle)) = stream_pair {
                                    if let Ok(sink) = Sink::try_new(handle) {
                                        sink.set_volume(current_volume);
                                        current_sink = Some(sink);
                                    }
                                }
                            }
                            if let Some(ref sink) = current_sink {
                                let buf = SamplesBuffer::new(
                                    channels.max(1),
                                    sample_rate.max(8000),
                                    samples,
                                );
                                sink.append(buf);
                                sink_has_samples = true;
                                playing_thread_ref.store(utterance_id, Ordering::Release);
                            }
                        }
                        AudioCmd::PlayTestChime {
                            device_override,
                            volume,
                            reply,
                        } => {
                            if let Some(old_sink) = current_sink.take() {
                                old_sink.stop();
                            }
                            sink_has_samples = false;
                            utterance_started_at = None;
                            playing_thread_ref.store(0, Ordering::Release);
                            let target_dev = device_override
                                .map(|s| s.trim().to_string())
                                .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"))
                                .or_else(|| active_device_name.clone());
                            // Always refresh WASAPI output stream during explicit speaker test so device switches take effect immediately
                            stream_pair = None;
                            if let Some((s, h, lbl)) =
                                open_output_stream_by_name(target_dev.as_deref())
                            {
                                active_device_name = target_dev;
                                opened_device_label = lbl;
                                match Sink::try_new(&h) {
                                    Ok(sink) => {
                                        sink.set_volume(volume.clamp(0.05, 1.5));
                                        let chime = synthesize_pleasant_test_chime(48000);
                                        sink.append(SamplesBuffer::new(1, 48000, chime));
                                        current_sink = Some(sink);
                                        stream_pair = Some((s, h));
                                        sink_has_samples = true;
                                        let _ = reply.send(Ok(()));
                                    }
                                    Err(e) => {
                                        stream_pair = Some((s, h));
                                        let _ = reply.send(Err(format!(
                                            "Không thể tạo luồng phát âm thanh: {e}"
                                        )));
                                    }
                                }
                            } else {
                                let _ = reply.send(Err(
                                    "Không tìm thấy thiết bị loa/tai nghe khả dụng trên Windows."
                                        .into(),
                                ));
                            }
                        }
                        AudioCmd::PlayTestSamples {
                            device_override,
                            volume,
                            sample_rate,
                            channels,
                            samples,
                            reply,
                        } => {
                            if let Some(old_sink) = current_sink.take() {
                                old_sink.stop();
                            }
                            sink_has_samples = false;
                            utterance_started_at = None;
                            playing_thread_ref.store(0, Ordering::Release);
                            let target_dev = device_override
                                .map(|s| s.trim().to_string())
                                .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"))
                                .or_else(|| active_device_name.clone());

                            stream_pair = None;
                            if let Some((s, h, lbl)) =
                                open_output_stream_by_name(target_dev.as_deref())
                            {
                                active_device_name = target_dev;
                                opened_device_label = lbl;
                                match Sink::try_new(&h) {
                                    Ok(sink) => {
                                        sink.set_volume(volume.clamp(0.05, 1.5));
                                        sink.append(SamplesBuffer::new(
                                            channels.max(1),
                                            sample_rate.max(8000),
                                            samples,
                                        ));
                                        current_sink = Some(sink);
                                        stream_pair = Some((s, h));
                                        sink_has_samples = true;
                                        let _ = reply.send(Ok(()));
                                    }
                                    Err(e) => {
                                        stream_pair = Some((s, h));
                                        let _ = reply.send(Err(format!(
                                            "Không thể phát giọng đọc ra thiết bị âm thanh: {e}"
                                        )));
                                    }
                                }
                            } else {
                                let _ = reply.send(Err(
                                    "Không tìm thấy thiết bị loa/tai nghe khả dụng trên Windows."
                                        .into(),
                                ));
                            }
                        }
                        AudioCmd::SetOutputDevice(new_dev) => {
                            let normalized = new_dev
                                .map(|s| s.trim().to_string())
                                .filter(|s| !s.is_empty() && !s.eq_ignore_ascii_case("default"));
                            if normalized != active_device_name {
                                if let Some(old_sink) = current_sink.take() {
                                    old_sink.stop();
                                }
                                sink_has_samples = false;
                                utterance_started_at = None;
                                playing_thread_ref.store(0, Ordering::Release);
                                active_device_name = normalized;
                                if let Some((s, h, lbl)) =
                                    open_output_stream_by_name(active_device_name.as_deref())
                                {
                                    opened_device_label = lbl;
                                    stream_pair = Some((s, h));
                                } else {
                                    stream_pair = None;
                                }
                            }
                        }
                        AudioCmd::SetVolume(vol) => {
                            current_volume = vol.clamp(0.0, 1.5);
                            if let Some(ref sink) = current_sink {
                                sink.set_volume(current_volume);
                            }
                        }
                        AudioCmd::StopCurrent => {
                            current_utterance = 0;
                            sink_has_samples = false;
                            utterance_started_at = None;
                            playing_thread_ref.store(0, Ordering::Release);
                            if let Some(old_sink) = current_sink.take() {
                                old_sink.stop();
                            }
                        }
                        AudioCmd::Shutdown => {
                            playing_thread_ref.store(0, Ordering::Release);
                            if let Some(old_sink) = current_sink.take() {
                                old_sink.stop();
                            }
                            break;
                        }
                    }
                }
            })
            .expect("Failed to spawn audio thread");

        let has_device = init_rx.recv().unwrap_or(false);
        if !has_device {
            tracing::warn!("No default Windows audio output device detected; running in silent audio mode");
        }

        Self {
            tx,
            active_utterance: Mutex::new(0),
            playing_utterance,
            volume: Mutex::new(initial_volume.clamp(0.0, 1.5)),
            selected_device: Mutex::new(initial_device),
            has_device,
        }
    }

    pub fn has_audio_device(&self) -> bool {
        self.has_device
    }

    pub fn is_playing(&self) -> bool {
        self.playing_utterance.load(Ordering::Acquire) != 0
    }

    pub fn set_output_device(&self, device_name: Option<String>) {
        *self.selected_device.lock() = device_name.clone();
        let _ = self.tx.send(AudioCmd::SetOutputDevice(device_name));
    }

    pub fn play_test_chime(
        &self,
        device_override: Option<String>,
        volume_override: Option<f32>,
    ) -> Result<(), String> {
        let vol = volume_override.unwrap_or_else(|| *self.volume.lock());
        let (reply_tx, reply_rx) = mpsc::sync_channel(1);
        self.tx
            .send(AudioCmd::PlayTestChime {
                device_override,
                volume: vol,
                reply: reply_tx,
            })
            .map_err(|_| "Luồng âm thanh nền không phản hồi.".to_string())?;
        reply_rx
            .recv()
            .map_err(|_| "Không nhận được phản hồi từ luồng âm thanh.".to_string())?
    }

    pub fn play_test_samples(
        &self,
        device_override: Option<String>,
        volume_override: Option<f32>,
        sample_rate: u32,
        channels: u16,
        samples: Vec<f32>,
    ) -> Result<(), String> {
        if samples.is_empty() {
            return Err("Dữ liệu âm thanh thử nghiệm trống.".to_string());
        }
        let vol = volume_override.unwrap_or_else(|| *self.volume.lock());
        let (reply_tx, reply_rx) = mpsc::sync_channel(1);
        self.tx
            .send(AudioCmd::PlayTestSamples {
                device_override,
                volume: vol,
                sample_rate,
                channels,
                samples,
                reply: reply_tx,
            })
            .map_err(|_| "Luồng âm thanh nền không phản hồi.".to_string())?;
        reply_rx
            .recv()
            .map_err(|_| "Không nhận được phản hồi từ luồng âm thanh.".to_string())?
    }

    pub fn begin_utterance(&self, utterance_id: u64) -> Result<(), AudioError> {
        let vol = *self.volume.lock();
        *self.active_utterance.lock() = utterance_id;
        if self.has_device {
            self.playing_utterance.store(utterance_id, Ordering::Release);
        }
        self.tx
            .send(AudioCmd::BeginUtterance {
                utterance_id,
                volume: vol,
            })
            .map_err(|_| {
                let _ = self.playing_utterance.compare_exchange(
                    utterance_id,
                    0,
                    Ordering::AcqRel,
                    Ordering::Acquire,
                );
                AudioError::PlaybackUnavailable
            })
    }

    pub fn append_f32_le_bytes(
        &self,
        utterance_id: u64,
        sample_rate: u32,
        channels: u16,
        pcm_bytes: &[u8],
    ) -> Result<(), AudioError> {
        if *self.active_utterance.lock() != utterance_id {
            return Ok(());
        }
        let sample_count = pcm_bytes.len() / 4;
        if sample_count == 0 {
            return Ok(());
        }
        let mut samples = Vec::with_capacity(sample_count);
        for chunk in pcm_bytes.chunks_exact(4) {
            let val = f32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]);
            samples.push(if val.is_finite() {
                val.clamp(-1.0, 1.0)
            } else {
                0.0
            });
        }
        self.append_f32_samples(utterance_id, sample_rate, channels, samples)
    }

    pub fn append_f32_samples(
        &self,
        utterance_id: u64,
        sample_rate: u32,
        channels: u16,
        samples: Vec<f32>,
    ) -> Result<(), AudioError> {
        if *self.active_utterance.lock() != utterance_id || samples.is_empty() {
            return Ok(());
        }
        self.tx
            .send(AudioCmd::AppendSamples {
                utterance_id,
                sample_rate,
                channels,
                samples,
            })
            .map_err(|_| AudioError::PlaybackUnavailable)
    }

    pub fn set_volume(&self, volume: f32) {
        let clamped = volume.clamp(0.0, 1.5);
        *self.volume.lock() = clamped;
        let _ = self.tx.send(AudioCmd::SetVolume(clamped));
    }

    pub fn stop_immediately(&self) {
        *self.active_utterance.lock() = 0;
        self.playing_utterance.store(0, Ordering::Release);
        let _ = self.tx.send(AudioCmd::StopCurrent);
    }

    pub fn shutdown(&self) {
        *self.active_utterance.lock() = 0;
        self.playing_utterance.store(0, Ordering::Release);
        let _ = self.tx.send(AudioCmd::Shutdown);
    }
}

impl Drop for AudioPlayer {
    fn drop(&mut self) {
        let _ = self.tx.send(AudioCmd::Shutdown);
    }
}
