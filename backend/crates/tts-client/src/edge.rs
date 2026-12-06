//! Pure-Rust Microsoft Edge Read Aloud WebSocket TTS client.
//! Supports `vi-VN-HoaiMyNeural` (Female) and `vi-VN-NamMinhNeural` (Male)
//! with Sec-MS-GEC v2 DRM token generation, clock-skew recovery, MP3->f32 PCM
//! decoding via `luma_audio`, and `latest-subtitle-wins` cancellation.

use crate::{SpeechTimingReport, TtsClientError};
use chrono::{DateTime, Utc};
use futures_util::{SinkExt, StreamExt};
use luma_audio::{decode_mp3_to_f32, AudioPlayer};
use luma_core::{TtsExecutionMode, WorkerRuntimeState};
use parking_lot::RwLock;
use std::sync::atomic::{AtomicI64, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};
use tokio::sync::{mpsc, watch};
use tokio_tungstenite::client_async_tls_with_config;
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tokio_tungstenite::tungstenite::http::HeaderValue;
use tokio_tungstenite::tungstenite::{Error as WsError, Message};
use uuid::Uuid;

const TRUSTED_CLIENT_TOKEN: &str = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
const CHROMIUM_MAJOR_VERSION: &str = "143";
const SEC_MS_GEC_VERSION: &str = "2-143.0.3650.75";
const WSS_BASE_URL: &str =
    "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
const SEGMENT_TIMEOUT: Duration = Duration::from_secs(20);
const MAX_SEGMENT_CHARS: usize = 1200;

const WIN_EPOCH: i64 = 11_644_473_600;

const SHA256_INITIAL: [u32; 8] = [
    0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
];
const SHA256_STATE: [u32; 8] = [
    0xFD9FBEA2, 0x91243CE7, 0xBE499094, 0xCD2E1E0A, 0x6C006F49, 0x04BD35AB, 0xFEB0A7E4, 0x03EFFBD2,
];
const SHA256_SCHEDULE: [u32; 14] = [
    0xEB24BF9E, 0x1558691F, 0xA0C09EE2, 0x0CFA32BA, 0xA622EE8C, 0xD1DD9491, 0xC0DD25A0, 0xF9E70AB6,
    0xF0C31573, 0x7058CE4E, 0x7188E606, 0x00E5AB33, 0xD258B060, 0x72766564,
];
const SHA256_ROUND_CONSTANTS: [u32; 64] = [
    0x428A2F98, 0x71374491, 0xB5C0FBCF, 0xE9B5DBA5, 0x3956C25B, 0x59F111F1, 0x923F82A4, 0xAB1C5ED5,
    0xD807AA98, 0x12835B01, 0x243185BE, 0x550C7DC3, 0x72BE5D74, 0x80DEB1FE, 0x9BDC06A7, 0xC19BF174,
    0xE49B69C1, 0xEFBE4786, 0x0FC19DC6, 0x240CA1CC, 0x2DE92C6F, 0x4A7484AA, 0x5CB0A9DC, 0x76F988DA,
    0x983E5152, 0xA831C66D, 0xB00327C8, 0xBF597FC7, 0xC6E00BF3, 0xD5A79147, 0x06CA6351, 0x14292967,
    0x27B70A85, 0x2E1B2138, 0x4D2C6DFC, 0x53380D13, 0x650A7354, 0x766A0ABB, 0x81C2C92E, 0x92722C85,
    0xA2BFE8A1, 0xA81A664B, 0xC24B8B70, 0xC76C51A3, 0xD192E819, 0xD6990624, 0xF40E3585, 0x106AA070,
    0x19A4C116, 0x1E376C08, 0x2748774C, 0x34B0BCB5, 0x391C0CB3, 0x4ED8AA4A, 0x5B9CCA4F, 0x682E6FF3,
    0x748F82EE, 0x78A5636F, 0x84C87814, 0x8CC70208, 0x90BEFFFA, 0xA4506CEB, 0xBEF9A3F7, 0xC67178F2,
];
const SHA256_ADJUSTMENT: u32 = 0xC9DC06A7;
const SHA256_SIGMA0_ADJUSTMENT: u32 = 0x059C0B80;
const SHA256_SIGMA1_ADJUSTMENT: u32 = 0x000B92C0;

const CS64_COEFFICIENTS: [(u32, u32); 14] = [
    (0xE82E91B1, 0xB32700D0),
    (0x44DE24C6, 0x88DFF51D),
    (0x3BEB65BC, 0x29514038),
    (0xC89C5933, 0xB328CBDF),
    (0x8D1EC211, 0xD405B4D5),
    (0x314EF5D5, 0x26E55F3C),
    (0xE92491B1, 0x607801C6),
    (0xF0A5B9D5, 0x82B2C1FB),
    (0x06064CF3, 0xFA51A3DA),
    (0xDA79FA60, 0x207CC464),
    (0xBED20560, 0x3C3C74F3),
    (0x89F9C9F8, 0xD2D14B61),
    (0x35FA38C6, 0xBB04A2C1),
    (0xCB49E3C6, 0xC5626167),
];
const CS64_FACTOR: u32 = 0x82893933;
const CS64_ADJUSTMENT0: u32 = 0xF2F90B1A;
const CS64_ADJUSTMENT1: u32 = 0x0B1A0000;

#[inline]
fn sigma0(v: u32) -> u32 {
    v.rotate_right(7) ^ v.rotate_right(18) ^ (v >> 3)
}

#[inline]
fn sigma1(v: u32) -> u32 {
    v.rotate_right(17) ^ v.rotate_right(19) ^ (v >> 10)
}

fn sha256_rounds(state: [u32; 8], words: &[u32; 64], first_round: usize) -> [u32; 8] {
    let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut h] = state;
    for index in first_round..64 {
        let round_k = if first_round == 14 && index == 14 {
            SHA256_ADJUSTMENT
        } else {
            SHA256_ROUND_CONSTANTS[index]
        };
        let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
        let ch = g ^ (e & (f ^ g));
        let t1 = h
            .wrapping_add(s1)
            .wrapping_add(ch)
            .wrapping_add(round_k)
            .wrapping_add(words[index]);
        let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
        let maj = (a & b) | (c & (a | b));
        let t2 = s0.wrapping_add(maj);

        h = g;
        g = f;
        f = e;
        e = d.wrapping_add(t1);
        d = c;
        c = b;
        b = a;
        a = t1.wrapping_add(t2);
    }
    [a, b, c, d, e, f, g, h]
}

fn expand_sha256_schedule(words: &mut [u32; 64], first_word: usize) {
    for index in first_word..64 {
        let s1 = sigma1(words[index - 2]);
        let s0 = sigma0(words[index - 15]);
        words[index] = s1
            .wrapping_add(words[index - 7])
            .wrapping_add(s0)
            .wrapping_add(words[index - 16]);
    }
}

fn sha256_init(prefix7: &[u8]) -> [u32; 8] {
    let mut words = [0u32; 64];
    words[14] = ((prefix7[0] as u32) << 16) | ((prefix7[1] as u32) << 8) | (prefix7[2] as u32);
    words[15] = u32::from_be_bytes([prefix7[3], prefix7[4], prefix7[5], prefix7[6]]);

    for index in 16..30 {
        let mut value = SHA256_SCHEDULE[index - 16];
        if index - 2 >= 14 {
            let s1 = sigma1(words[index - 2]);
            value = value.wrapping_add(if index == 16 {
                s1 ^ SHA256_SIGMA1_ADJUSTMENT
            } else {
                s1
            });
        }
        if index - 7 >= 14 {
            value = value.wrapping_add(words[index - 7]);
        }
        if index - 15 >= 14 {
            let s0 = sigma0(words[index - 15]);
            value = value.wrapping_add(if index == 29 {
                s0 ^ SHA256_SIGMA0_ADJUSTMENT
            } else {
                s0
            });
        }
        words[index] = value;
    }

    words[30] = sigma1(words[28])
        .wrapping_add(words[23])
        .wrapping_add(sigma0(words[15]))
        .wrapping_add(words[14])
        .wrapping_add(SHA256_ADJUSTMENT)
        .wrapping_sub(SHA256_ROUND_CONSTANTS[14]);

    expand_sha256_schedule(&mut words, 31);
    let working = sha256_rounds(SHA256_STATE, &words, 14);
    let mut out = [0u32; 8];
    for i in 0..8 {
        out[i] = SHA256_INITIAL[i].wrapping_add(working[i]);
    }
    out
}

fn sha256_token_digest(data: &[u8]) -> [u8; 32] {
    let length = 57 + data.len();
    let pad_zeros = (55_isize - (length as isize)).rem_euclid(64) as usize;

    let mut padded = Vec::with_capacity(data.len().saturating_sub(7) + 1 + pad_zeros + 8);
    padded.extend_from_slice(&data[7..]);
    padded.push(0x80);
    padded.resize(padded.len() + pad_zeros, 0);
    padded.extend_from_slice(&((length as u64) * 8).to_be_bytes());

    let mut state = sha256_init(&data[..7]);
    for block in padded.chunks_exact(64) {
        let mut words = [0u32; 64];
        for i in 0..16 {
            let off = i * 4;
            words[i] = u32::from_be_bytes([block[off], block[off + 1], block[off + 2], block[off + 3]]);
        }
        expand_sha256_schedule(&mut words, 16);
        let working = sha256_rounds(state, &words, 0);
        for i in 0..8 {
            state[i] = state[i].wrapping_add(working[i]);
        }
    }

    let mut digest = [0u8; 32];
    for i in 0..8 {
        digest[i * 4..i * 4 + 4].copy_from_slice(&state[i].to_be_bytes());
    }
    digest
}

fn cs64_digest(data: &[u8], digest: &[u8; 32]) -> (u32, u32) {
    let key_a = u32::from_le_bytes([digest[0], digest[1], digest[2], digest[3]]) | 1;
    let key_b = u32::from_le_bytes([digest[4], digest[5], digest[6], digest[7]]) | 1;
    let factors = [
        key_a.wrapping_mul(CS64_FACTOR),
        key_b.wrapping_mul(CS64_FACTOR),
    ];

    let mut terms = Vec::with_capacity(14 + (data.len() / 4) + 4);
    let mut offsets = Vec::with_capacity(14 + (data.len() / 4) + 4);

    for (index, &(coeff, off)) in CS64_COEFFICIENTS.iter().enumerate() {
        terms.push(coeff.wrapping_mul(factors[index % 2]));
        offsets.push(off);
    }

    let mut prefixed = Vec::with_capacity(1 + data.len() + 8);
    prefixed.push(0);
    prefixed.extend_from_slice(data);
    while prefixed.len() % 4 != 0 {
        prefixed.push(0);
    }
    let mut words: Vec<u32> = prefixed
        .chunks_exact(4)
        .map(|c| u32::from_le_bytes([c[0], c[1], c[2], c[3]]))
        .collect();
    if words.len() % 2 != 0 {
        words.push(0);
    }

    for (index, &word) in words.iter().enumerate() {
        let mut term = word.wrapping_mul(if index % 2 == 0 { key_a } else { key_b });
        let mut offset = word
            .rotate_left(16)
            .wrapping_mul(if index % 2 == 0 { 0xEF0569FB } else { 0xC31713DB });
        if index == 0 {
            term = term.wrapping_add(CS64_ADJUSTMENT0.wrapping_mul(factors[0]));
            offset = offset.wrapping_add(CS64_ADJUSTMENT1);
        }
        terms.push(term);
        offsets.push(offset);
    }

    let mut swap_acc: u32 = 0;
    let mut swap_last: u32 = 0;
    let mut state: u32 = 0;
    let mut acc: u32 = 0;

    for index in (0..terms.len()).step_by(2) {
        let x = terms[index];
        let y = terms[index + 1];

        let t = offsets[index].wrapping_add(x).rotate_left(16);
        let q = t.wrapping_mul(0x76F50F34);
        swap_acc = swap_acc.wrapping_add(q.rotate_left(16).wrapping_mul(0xC3EFEA97).wrapping_add(q));

        let t = offsets[index + 1].wrapping_add(y).rotate_left(16);
        let q = t.wrapping_mul(0x1881CE3C);
        swap_last = q.rotate_left(16).wrapping_mul(0x35BD1EC9).wrapping_add(q);
        swap_acc = swap_acc.wrapping_add(swap_last);

        state = state.wrapping_mul(key_a).wrapping_add(x);
        state = state.rotate_left(16).wrapping_mul(0xCF98B111);
        state = state.rotate_left(16).wrapping_mul(0x87085B9F);
        state = state.rotate_left(16).wrapping_mul(0x12CEB96D);
        state = state.rotate_left(16).wrapping_mul(0x257E1D83);
        acc = acc.wrapping_add(state);

        let t = state.wrapping_mul(key_b).wrapping_add(y);
        let t = t.rotate_left(16).wrapping_mul(0xA27416F5);
        let t = t.rotate_left(16).wrapping_mul(0xD38396FF);
        state = t
            .rotate_left(16)
            .wrapping_mul(0x7C932B89)
            .rotate_left(16)
            .wrapping_mul(0xBFA49F69);
        acc = acc.wrapping_add(state);
    }

    (swap_last ^ state, swap_acc ^ acc)
}

pub fn generate_sec_ms_gec_v2(unix_timestamp_secs: i64) -> String {
    let mut ticks = unix_timestamp_secs + WIN_EPOCH;
    ticks -= ticks.rem_euclid(300);
    let ticks_100ns = (ticks as i128) * 10_000_000_i128;
    let str_to_hash = format!("{ticks_100ns}{TRUSTED_CLIENT_TOKEN}");
    let data = str_to_hash.as_bytes();
    let digest = sha256_token_digest(data);
    let (c0, c1) = cs64_digest(data, &digest);

    let mut cs64_bytes = [0u8; 8];
    cs64_bytes[..4].copy_from_slice(&c0.to_le_bytes());
    cs64_bytes[4..].copy_from_slice(&c1.to_le_bytes());

    format!("{}-{}", encode_upper_hex(&cs64_bytes), encode_upper_hex(&digest))
}

fn encode_upper_hex(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789ABCDEF";
    let mut out = String::with_capacity(bytes.len() * 2);
    for &b in bytes {
        out.push(HEX[(b >> 4) as usize] as char);
        out.push(HEX[(b & 0x0F) as usize] as char);
    }
    out
}

fn sanitize_and_escape_ssml(text: &str) -> String {
    let mut out = String::with_capacity(text.len() + 16);
    for ch in text.chars() {
        let code = ch as u32;
        if (code <= 0x08) || (0x0B..=0x0C).contains(&code) || (0x0E..=0x1F).contains(&code) {
            out.push(' ');
            continue;
        }
        match ch {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&apos;"),
            _ => out.push(ch),
        }
    }
    out
}

fn split_text_segments(text: &str) -> Vec<String> {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return Vec::new();
    }
    if trimmed.chars().count() <= MAX_SEGMENT_CHARS {
        return vec![trimmed.to_string()];
    }

    let mut segments = Vec::new();
    let mut current = String::new();
    for ch in trimmed.chars() {
        current.push(ch);
        let at_boundary = matches!(ch, '.' | '!' | '?' | '。' | '！' | '？' | '\n');
        if (at_boundary && current.chars().count() >= 180)
            || current.chars().count() >= MAX_SEGMENT_CHARS
        {
            let part = current.trim();
            if !part.is_empty() {
                segments.push(part.to_string());
            }
            current.clear();
        }
    }
    let tail = current.trim();
    if !tail.is_empty() {
        segments.push(tail.to_string());
    }
    segments
}

fn js_utc_timestamp() -> String {
    Utc::now()
        .format("%a %b %d %Y %H:%M:%S GMT+0000 (Coordinated Universal Time)")
        .to_string()
}

fn extract_header_value<'a>(header_text: &'a str, key: &str) -> Option<&'a str> {
    for line in header_text.split("\r\n") {
        if let Some((k, v)) = line.split_once(':') {
            if k.trim().eq_ignore_ascii_case(key) {
                return Some(v.trim());
            }
        }
    }
    None
}

async fn connect_edge_ws(
    req: tokio_tungstenite::tungstenite::handshake::client::Request,
) -> Result<
    (
        tokio_tungstenite::WebSocketStream<tokio_tungstenite::MaybeTlsStream<tokio::net::TcpStream>>,
        tokio_tungstenite::tungstenite::handshake::client::Response,
    ),
    WsError,
> {
    let mut addrs: Vec<std::net::SocketAddr> =
        tokio::net::lookup_host(("speech.platform.bing.com", 443))
            .await
            .map_err(WsError::Io)?
            .collect();
    // Prefer IPv4 first so broken ISP IPv6 routes never add a 4-5s TCP SYN blackhole delay!
    addrs.sort_by_key(|a| if a.is_ipv4() { 0u8 } else { 1u8 });

    let mut last_io_err = None;
    for addr in addrs {
        match tokio::time::timeout(
            Duration::from_millis(1800),
            tokio::net::TcpStream::connect(addr),
        )
        .await
        {
            Ok(Ok(stream)) => {
                let _ = stream.set_nodelay(true);
                return client_async_tls_with_config(req, stream, None, None).await;
            }
            Ok(Err(e)) => last_io_err = Some(e),
            Err(_) => {
                last_io_err = Some(std::io::Error::new(
                    std::io::ErrorKind::TimedOut,
                    "Edge TTS TCP connect timed out",
                ));
            }
        }
    }

    Err(WsError::Io(last_io_err.unwrap_or_else(|| {
        std::io::Error::new(
            std::io::ErrorKind::NotFound,
            "No DNS addresses resolved for speech.platform.bing.com",
        )
    })))
}

struct ActiveSynthesisGuard(Arc<AtomicU64>, u64);

impl Drop for ActiveSynthesisGuard {
    fn drop(&mut self) {
        let _ = self
            .0
            .compare_exchange(self.1, 0, Ordering::AcqRel, Ordering::Acquire);
    }
}

pub struct EdgeTtsClient {
    audio: Arc<AudioPlayer>,
    latest_utterance_id: Arc<AtomicU64>,
    active_synthesis_id: Arc<AtomicU64>,
    utterance_watch_tx: watch::Sender<u64>,
    clock_skew_secs: Arc<AtomicI64>,
    mode: RwLock<TtsExecutionMode>,
    state: Arc<RwLock<WorkerRuntimeState>>,
    timing_tx: Option<mpsc::Sender<SpeechTimingReport>>,
}

impl EdgeTtsClient {
    pub fn new(
        initial_mode: TtsExecutionMode,
        audio: Arc<AudioPlayer>,
        latest_utterance_id: Arc<AtomicU64>,
        active_synthesis_id: Arc<AtomicU64>,
        utterance_watch_tx: watch::Sender<u64>,
        timing_tx: Option<mpsc::Sender<SpeechTimingReport>>,
    ) -> Self {
        let effective_mode = if initial_mode.is_edge_online() {
            initial_mode
        } else {
            TtsExecutionMode::EdgeHoaiMy
        };
        let state = WorkerRuntimeState {
            ready: true,
            execution_device: effective_mode
                .edge_device_label()
                .unwrap_or("edge-hoaimy")
                .to_string(),
            fallback_reason: None,
            restart_count: 0,
            last_error: None,
        };
        Self {
            audio,
            latest_utterance_id,
            active_synthesis_id,
            utterance_watch_tx,
            clock_skew_secs: Arc::new(AtomicI64::new(0)),
            mode: RwLock::new(effective_mode),
            state: Arc::new(RwLock::new(state)),
            timing_tx,
        }
    }

    pub fn set_mode(&self, mode: TtsExecutionMode) {
        if !mode.is_edge_online() {
            return;
        }
        *self.mode.write() = mode;
        let mut st = self.state.write();
        st.ready = true;
        st.execution_device = mode
            .edge_device_label()
            .unwrap_or("edge-hoaimy")
            .to_string();
        st.fallback_reason = None;
        st.last_error = None;
    }

    pub fn runtime_state(&self) -> WorkerRuntimeState {
        self.state.read().clone()
    }

    /// Synchronously synthesize a test sentence via Microsoft Edge TTS, decode MP3 -> `f32` PCM,
    /// and start playback on the requested WASAPI output device without racing with `utterance_id`
    /// cancellations from concurrent settings saves.
    pub async fn speak_test_direct(
        &self,
        mode: TtsExecutionMode,
        text: &str,
        device_override: Option<String>,
        volume_override: Option<f32>,
    ) -> Result<u64, TtsClientError> {
        let segments = split_text_segments(text);
        if segments.is_empty() {
            return Ok(0);
        }

        let voice = mode
            .edge_voice_name()
            .or_else(|| self.mode.read().edge_voice_name())
            .unwrap_or("vi-VN-HoaiMyNeural")
            .to_string();

        let t0 = Instant::now();
        let mut combined_samples: Vec<f32> = Vec::new();
        let mut out_sr = 24000u32;
        let mut out_ch = 1u16;

        for segment in segments {
            let mp3_bytes = match Self::synthesize_segment_mp3(&voice, &segment, &self.clock_skew_secs).await {
                Ok(b) => b,
                Err(err) => {
                    self.state.write().last_error = Some(err.to_string());
                    return Err(err);
                }
            };

            let decoded = tokio::task::spawn_blocking(move || decode_mp3_to_f32(mp3_bytes))
                .await
                .map_err(|e| TtsClientError::WorkerError(format!("Edge TTS decode task failed: {e}")))?
                .map_err(|e| TtsClientError::WorkerError(e.to_string()))?;

            out_sr = decoded.0;
            out_ch = decoded.1;
            combined_samples.extend(decoded.2);
        }

        let elapsed_ms = t0.elapsed().as_millis().max(1) as u64;
        self.audio
            .play_test_samples(device_override, volume_override, out_sr, out_ch, combined_samples)
            .map_err(TtsClientError::WorkerError)?;

        self.state.write().last_error = None;
        Ok(elapsed_ms)
    }

    pub fn speak_utterance(&self, utterance_id: u64, text: &str) -> Result<u64, TtsClientError> {
        let segments = split_text_segments(text);
        if segments.is_empty() {
            return Ok(0);
        }

        let current_mode = *self.mode.read();
        let voice = current_mode
            .edge_voice_name()
            .unwrap_or("vi-VN-HoaiMyNeural")
            .to_string();
        let device_label = current_mode
            .edge_device_label()
            .unwrap_or("edge-hoaimy")
            .to_string();

        let audio = Arc::clone(&self.audio);
        let latest_id = Arc::clone(&self.latest_utterance_id);
        let active_synth = Arc::clone(&self.active_synthesis_id);
        active_synth.store(utterance_id, Ordering::Release);
        let clock_skew = Arc::clone(&self.clock_skew_secs);
        let state = Arc::clone(&self.state);
        let timing_tx = self.timing_tx.clone();
        let mut watch_rx = self.utterance_watch_tx.subscribe();

        tokio::spawn(async move {
            let _synth_guard = ActiveSynthesisGuard(active_synth, utterance_id);
            let t0 = Instant::now();
            let mut first_audio_ms: Option<u64> = None;

            for (seg_idx, segment) in segments.into_iter().enumerate() {
                if latest_id.load(Ordering::Acquire) != utterance_id {
                    return;
                }

                let synth_fut = Self::synthesize_segment_mp3(&voice, &segment, &clock_skew);
                let mp3_res = tokio::select! {
                    res = synth_fut => res,
                    _ = async {
                        loop {
                            if *watch_rx.borrow() != utterance_id {
                                break;
                            }
                            if watch_rx.changed().await.is_err() {
                                break;
                            }
                        }
                    } => {
                        return;
                    }
                };

                let mp3_bytes = match mp3_res {
                    Ok(b) => b,
                    Err(err) => {
                        tracing::warn!(utterance_id, "Edge TTS synthesis failed: {err}");
                        state.write().last_error = Some(err.to_string());
                        return;
                    }
                };

                if latest_id.load(Ordering::Acquire) != utterance_id {
                    return;
                }

                let decode_res = tokio::task::spawn_blocking(move || decode_mp3_to_f32(mp3_bytes)).await;
                let (sr, ch, samples) = match decode_res {
                    Ok(Ok(pcm)) => pcm,
                    Ok(Err(err)) => {
                        tracing::warn!(utterance_id, "Edge TTS MP3 decode failed: {err}");
                        state.write().last_error = Some(err.to_string());
                        return;
                    }
                    Err(err) => {
                        tracing::warn!(utterance_id, "Edge TTS decode task failed: {err}");
                        return;
                    }
                };

                if latest_id.load(Ordering::Acquire) != utterance_id {
                    return;
                }

                if seg_idx == 0 {
                    first_audio_ms = Some(t0.elapsed().as_millis().max(1) as u64);
                    if let Err(err) = audio.begin_utterance(utterance_id) {
                        tracing::warn!(utterance_id, "Audio begin_utterance failed: {err}");
                        return;
                    }
                }
                if let Err(err) = audio.append_f32_samples(utterance_id, sr, ch, samples) {
                    tracing::warn!(utterance_id, "Audio append_f32_samples failed: {err}");
                    return;
                }
            }

            if latest_id.load(Ordering::Acquire) == utterance_id {
                state.write().last_error = None;
                if let Some(ref tx) = timing_tx {
                    let total_ms = t0.elapsed().as_millis().max(1) as u64;
                    let _ = tx.try_send(SpeechTimingReport {
                        utterance_id,
                        first_audio_ms: first_audio_ms.unwrap_or(total_ms),
                        total_synthesis_ms: total_ms,
                        inference_device: device_label,
                    });
                }
            }
        });

        Ok(utterance_id)
    }

    pub async fn synthesize_segment_mp3(
        voice: &str,
        text: &str,
        clock_skew_secs: &AtomicI64,
    ) -> Result<Vec<u8>, TtsClientError> {
        tokio::time::timeout(
            SEGMENT_TIMEOUT,
            Self::synthesize_segment_mp3_inner(voice, text, clock_skew_secs),
        )
        .await
        .map_err(|_| TtsClientError::WorkerError("Edge TTS request timed out".into()))?
    }

    async fn synthesize_segment_mp3_inner(
        voice: &str,
        text: &str,
        clock_skew_secs: &AtomicI64,
    ) -> Result<Vec<u8>, TtsClientError> {
        let mut retried_skew = false;
        loop {
            let now_secs = Utc::now().timestamp() + clock_skew_secs.load(Ordering::Relaxed);
            let gec = generate_sec_ms_gec_v2(now_secs);
            let conn_id = Uuid::new_v4().simple().to_string();
            let muid = Uuid::new_v4().simple().to_string().to_uppercase();

            let url = format!(
                "{WSS_BASE_URL}?TrustedClientToken={TRUSTED_CLIENT_TOKEN}&ConnectionId={conn_id}&Sec-MS-GEC={gec}&Sec-MS-GEC-Version={SEC_MS_GEC_VERSION}"
            );

            let mut req = url
                .into_client_request()
                .map_err(|e| TtsClientError::WorkerError(format!("Invalid Edge WS URL: {e}")))?;

            let headers = req.headers_mut();
            headers.insert("Pragma", HeaderValue::from_static("no-cache"));
            headers.insert("Cache-Control", HeaderValue::from_static("no-cache"));
            headers.insert(
                "Origin",
                HeaderValue::from_static("chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold"),
            );
            headers.insert(
                "User-Agent",
                HeaderValue::from_str(&format!(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{CHROMIUM_MAJOR_VERSION}.0.0.0 Safari/537.36 Edg/{CHROMIUM_MAJOR_VERSION}.0.0.0"
                ))
                .expect("valid user-agent"),
            );
            headers.insert("Accept-Language", HeaderValue::from_static("en-US,en;q=0.9"));
            headers.insert(
                "Cookie",
                HeaderValue::from_str(&format!("muid={muid};")).expect("valid cookie"),
            );

            match connect_edge_ws(req).await {
                Ok((mut ws, _)) => {
                    let ts = js_utc_timestamp();
                    let config_msg = format!(
                        "X-Timestamp:{ts}\r\nContent-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n{{\"context\":{{\"synthesis\":{{\"audio\":{{\"metadataoptions\":{{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"false\"}},\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}}}}}\r\n"
                    );
                    ws.send(Message::Text(config_msg.into()))
                        .await
                        .map_err(|e| TtsClientError::WorkerError(format!("Edge WS config send: {e}")))?;

                    let req_id = Uuid::new_v4().simple().to_string();
                    let escaped = sanitize_and_escape_ssml(text);
                    let ssml = format!(
                        "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='vi-VN'><voice name='{voice}'><prosody pitch='+0Hz' rate='+0%' volume='+0%'>{escaped}</prosody></voice></speak>"
                    );
                    let ssml_msg = format!(
                        "X-RequestId:{req_id}\r\nContent-Type:application/ssml+xml\r\nX-Timestamp:{ts}Z\r\nPath:ssml\r\n\r\n{ssml}"
                    );
                    ws.send(Message::Text(ssml_msg.into()))
                        .await
                        .map_err(|e| TtsClientError::WorkerError(format!("Edge WS ssml send: {e}")))?;

                    let mut mp3_buf = Vec::with_capacity(32 * 1024);
                    while let Some(msg_res) = ws.next().await {
                        let msg = msg_res.map_err(|e| {
                            TtsClientError::WorkerError(format!("Edge WS recv error: {e}"))
                        })?;
                        match msg {
                            Message::Text(txt) => {
                                if let Some((hdr, _)) = txt.split_once("\r\n\r\n") {
                                    if matches!(extract_header_value(hdr, "Path"), Some("turn.end")) {
                                        break;
                                    }
                                }
                            }
                            Message::Binary(bytes) => {
                                if bytes.len() < 2 {
                                    continue;
                                }
                                let header_len = u16::from_be_bytes([bytes[0], bytes[1]]) as usize;
                                if bytes.len() < 2 + header_len {
                                    continue;
                                }
                                let hdr_str =
                                    std::str::from_utf8(&bytes[2..2 + header_len]).unwrap_or("");
                                let payload = &bytes[2 + header_len..];
                                if matches!(extract_header_value(hdr_str, "Path"), Some("audio"))
                                    && matches!(
                                        extract_header_value(hdr_str, "Content-Type"),
                                        Some("audio/mpeg")
                                    )
                                    && !payload.is_empty()
                                {
                                    mp3_buf.extend_from_slice(payload);
                                }
                            }
                            Message::Close(_) => break,
                            _ => {}
                        }
                    }

                    let _ = ws.close(None).await;
                    if mp3_buf.is_empty() {
                        return Err(TtsClientError::WorkerError(
                            "Edge TTS returned no audio bytes".into(),
                        ));
                    }
                    return Ok(mp3_buf);
                }
                Err(WsError::Http(resp)) if resp.status().as_u16() == 403 && !retried_skew => {
                    retried_skew = true;
                    if let Some(date_hdr) = resp.headers().get("Date").and_then(|v| v.to_str().ok())
                    {
                        if let Ok(server_dt) = DateTime::parse_from_rfc2822(date_hdr) {
                            let diff = server_dt.timestamp() - Utc::now().timestamp();
                            clock_skew_secs.store(diff, Ordering::Relaxed);
                            tracing::info!(clock_skew_secs = diff, "Adjusted Edge TTS clock skew after 403");
                            continue;
                        }
                    }
                    return Err(TtsClientError::WorkerError(
                        "Edge TTS handshake rejected (HTTP 403)".into(),
                    ));
                }
                Err(err) => {
                    return Err(TtsClientError::WorkerError(format!(
                        "Edge TTS WebSocket connect failed: {err}"
                    )));
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sec_ms_gec_v2_matches_upstream_golden_vectors() {
        assert_eq!(
            generate_sec_ms_gec_v2(1_730_000_000),
            "50065ABF67B90F95-49BDAF24D28ECEB38DAEEC84DEAA71E91F92945EA8A47921C58FB4F8F79A4F5E"
        );
        assert_eq!(
            generate_sec_ms_gec_v2(1_796_500_000),
            "D162932542C9D7D6-8C2904055E51D7B9084B658C8532B41C375E1A84E17F643FE9360E930670124D"
        );
    }

    #[tokio::test]
    #[ignore = "Requires live network access to Microsoft Edge TTS"]
    async fn live_edge_tts_synthesizes_and_decodes_vietnamese_pcm() {
        let skew = AtomicI64::new(0);
        let mp3 = EdgeTtsClient::synthesize_segment_mp3(
            "vi-VN-HoaiMyNeural",
            "Xin chào bạn! Giọng đọc Microsoft Edge đang hoạt động tốt.",
            &skew,
        )
        .await
        .expect("Edge TTS synthesis should succeed");
        let (sr, ch, samples) = decode_mp3_to_f32(mp3).expect("MP3 decode should succeed");
        assert_eq!(sr, 24000);
        assert_eq!(ch, 1);
        assert!(samples.len() > 5000, "Expected >5000 PCM samples, got {}", samples.len());
    }
}
