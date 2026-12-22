//! Bounded recording: one thread acquires frames, one encodes and writes the file. Neither blocks the
//! caller, and at most one frame waits for the encoder: a frame captured while that slot is full is
//! dropped and counted, so a slow encoder lowers the frame rate instead of growing a queue.
pub(crate) mod convert;
pub(crate) mod mux;

use crate::{CaptureRegion, DesktopError, RawFrame, RecordingOutcome, RecordingRequest, RecordingSession};
use convert::{I420, downscale_rgba, fit_even};
use harness_companion_protocol::errors;
use mux::{Fmp4Writer, TIMESCALE, annexb_to_avcc};
use openh264::OpenH264API;
use openh264::encoder::{BitRate, Encoder, EncoderConfig, FrameRate, IntraFramePeriod, RateControlMode, UsageType, VuiConfig};
use openh264::formats::YUVSlices;
use std::fs::File;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, SyncSender, TrySendError, sync_channel};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

const MP4: &str = "video/mp4";
/// A frame equal to the last one encoded extends its duration until this much time has passed, then
/// it is encoded anyway so a player's position keeps moving and rate control keeps state.
const MAX_REPEAT: Duration = Duration::from_secs(1);
/// Bits per pixel at which screen content has no visible loss worth more bytes.
const CEILING_BITS_PER_PIXEL: f64 = 0.3;
/// Seek points and recovery from a damaged sample; more cost bytes on a mostly static screen.
const KEYFRAME_SECONDS: u32 = 5;
/// Share of the cap the encoder aims for; the rest absorbs rate-control overshoot and container cost.
const BUDGET_SHARE: f64 = 0.85;
/// The smallest side OpenH264 accepts, measured: it refuses a smaller picture on its first frame.
const MIN_ENCODED_SIDE: u32 = 16;

/// Acquires one frame. Implemented by each backend's shared state.
pub(crate) trait FrameSource: Send + Sync + 'static {
    fn grab(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError>;
}

/// Limits a request can break before anything starts.
fn validate(request: &RecordingRequest) -> Result<(), DesktopError> {
    let problem = if request.fps == 0 || request.fps > 120 {
        Some("fps must be between 1 and 120")
    } else if request.max_duration.is_zero() {
        Some("duration must be positive")
    } else if request.byte_cap == 0 {
        Some("byte cap must be positive")
    } else if request.max_width < 2 || request.max_height < 2 {
        Some("maximum dimensions are too small")
    } else {
        None
    };
    problem.map_or(Ok(()), |message| Err(DesktopError::Failed { code: errors::RECORDING_FAILED, message: message.into() }))
}

/// A frame the pipeline can use. Every step after this indexes by its dimensions, and a release build
/// aborts on a panic, so a backend's bad frame must not get that far.
fn frame_problem(frame: &RawFrame) -> Option<String> {
    let expected = u64::from(frame.width) * u64::from(frame.height) * 4;
    (expected == 0 || frame.rgba.len() as u64 != expected).then(|| format!("the desktop returned an inconsistent {}x{} frame of {} bytes", frame.width, frame.height, frame.rgba.len()))
}

pub(crate) fn target_bitrate(cap: u64, duration: Duration, width: u32, height: u32, fps: u32) -> u32 {
    let budget = cap as f64 * 8.0 * BUDGET_SHARE / duration.as_secs_f64().max(0.1);
    let ceiling = f64::from(width) * f64::from(height) * f64::from(fps) * CEILING_BITS_PER_PIXEL;
    budget.min(ceiling).clamp(16_000.0, 200_000_000.0) as u32
}

pub(crate) fn start(source: Arc<dyn FrameSource>, request: RecordingRequest) -> Result<Box<dyn RecordingSession>, DesktopError> {
    start_with_bitrate(source, request, None)
}

/// `bitrate` overrides the target derived from the request; tests use it to overrun the byte cap.
fn start_with_bitrate(source: Arc<dyn FrameSource>, request: RecordingRequest, bitrate: Option<u32>) -> Result<Box<dyn RecordingSession>, DesktopError> {
    validate(&request)?;
    let first = source.grab(&request.region)?;
    if let Some(problem) = frame_problem(&first) {
        return Err(DesktopError::Failed { code: errors::RECORDING_FAILED, message: problem });
    }
    let (width, height) = fit_even(first.width, first.height, request.max_width, request.max_height);
    if width < MIN_ENCODED_SIDE || height < MIN_ENCODED_SIDE {
        return Err(DesktopError::Failed {
            code: errors::RECORDING_FAILED,
            message: format!("this region fits to {width}x{height}, and a recording is at least {MIN_ENCODED_SIDE} pixels on each side"),
        });
    }
    let bitrate = bitrate.unwrap_or_else(|| target_bitrate(request.byte_cap, request.max_duration, width, height, request.fps));
    // Last of what can fail before the threads, so a refused start leaves no file behind.
    let encoder = VideoEncoder::new(bitrate, request.fps)?;
    let file = File::create(&request.output).map_err(|error| storage_error(&request.output, &error))?;

    let shared = Arc::new(Shared::default());
    let (frames_tx, frames_rx) = sync_channel(1);
    let started = Instant::now();
    let generation = first.generation;
    let (src_width, src_height) = (first.width, first.height);
    frames_tx.try_send(Timed { frame: first, at: Duration::ZERO }).expect("empty channel");

    {
        let shared = shared.clone();
        let (fps, limit, region) = (request.fps, request.max_duration, request.region.clone());
        std::thread::Builder::new()
            .name("recording-capture".into())
            .spawn(move || acquire(&*source, &region, fps, limit, started, (src_width, src_height), generation, frames_tx, &shared))
            .map_err(|error| thread_error(error, &request.output))?;
    }
    {
        let shared = shared.clone();
        let job = EncodeJob { width, height, byte_cap: request.byte_cap, output: request.output.clone(), fps: request.fps };
        std::thread::Builder::new()
            .name("recording-encode".into())
            .spawn(move || {
                let outcome = encode(job, file, encoder, frames_rx, &shared);
                shared.finish(outcome);
            })
            .map_err(|error| thread_error(error, &request.output))?;
    }
    Ok(Box::new(Session { shared, finished: None, output: request.output }))
}

fn thread_error(error: std::io::Error, output: &std::path::Path) -> DesktopError {
    let _ = std::fs::remove_file(output);
    DesktopError::Failed { code: errors::RECORDING_FAILED, message: format!("cannot start a recording thread: {error}") }
}

fn storage_error(path: &std::path::Path, error: &std::io::Error) -> DesktopError {
    DesktopError::Failed { code: errors::STORAGE_LIMIT, message: format!("cannot create {}: {error}", path.display()) }
}

struct Timed {
    frame: RawFrame,
    at: Duration,
}

#[derive(Default)]
struct Shared {
    /// Asks acquisition to stop; encoding drains what it holds and finalizes.
    stop: AtomicBool,
    /// Past the stop deadline: drop everything and delete the file.
    abort: AtomicBool,
    /// Why acquisition ended early, if it did.
    capture_failure: Mutex<Option<String>>,
    dropped_frames: AtomicU64,
    stop_lock: Mutex<()>,
    stop_signal: Condvar,
    outcome: Mutex<Option<RecordingOutcome>>,
    outcome_signal: Condvar,
}

impl Shared {
    fn request_stop(&self) {
        self.stop.store(true, Ordering::SeqCst);
        let _guard = self.stop_lock.lock().unwrap();
        self.stop_signal.notify_all();
    }

    /// Sleeps until `wake` or a stop request; true when stopping.
    fn sleep_until(&self, wake: Instant) -> bool {
        let mut guard = self.stop_lock.lock().unwrap();
        loop {
            if self.stop.load(Ordering::SeqCst) {
                return true;
            }
            let now = Instant::now();
            if now >= wake {
                return false;
            }
            guard = self.stop_signal.wait_timeout(guard, wake - now).unwrap().0;
        }
    }

    fn finish(&self, outcome: RecordingOutcome) {
        *self.outcome.lock().unwrap() = Some(outcome);
        self.outcome_signal.notify_all();
    }
}

#[allow(clippy::too_many_arguments)]
fn acquire(
    source: &dyn FrameSource,
    region: &CaptureRegion,
    fps: u32,
    limit: Duration,
    started: Instant,
    size: (u32, u32),
    generation: u64,
    frames: SyncSender<Timed>,
    shared: &Shared,
) {
    let interval = Duration::from_secs_f64(1.0 / f64::from(fps));
    let mut next = started + interval;
    let end = started + limit;
    loop {
        if shared.sleep_until(next.min(end)) || Instant::now() >= end {
            return;
        }
        let tick = Instant::now();
        // Late ticks are skipped rather than made up; timestamps keep the file's timing correct.
        while next <= tick {
            next += interval;
        }
        let frame = match source.grab(region) {
            Ok(frame) => frame,
            Err(error) => {
                *shared.capture_failure.lock().unwrap() = Some(error.to_string());
                return;
            }
        };
        if let Some(problem) = frame_problem(&frame) {
            *shared.capture_failure.lock().unwrap() = Some(problem);
            return;
        }
        if frame.generation != generation || (frame.width, frame.height) != size {
            *shared.capture_failure.lock().unwrap() = Some(format!("{}: the display layout changed during the recording", errors::DISPLAY_CHANGED));
            return;
        }
        match frames.try_send(Timed { at: tick - started, frame }) {
            Ok(()) => {}
            Err(TrySendError::Full(_)) => {
                shared.dropped_frames.fetch_add(1, Ordering::Relaxed);
            }
            Err(TrySendError::Disconnected(_)) => return,
        }
    }
}

/// H.264 encoder state; construction proves the encoder initializes before anything is promised.
struct VideoEncoder {
    encoder: Encoder,
}

impl VideoEncoder {
    fn new(bitrate: u32, fps: u32) -> Result<Self, DesktopError> {
        let config = EncoderConfig::new()
            .bitrate(BitRate::from_bps(bitrate))
            .max_frame_rate(FrameRate::from_hz(fps as f32))
            .usage_type(UsageType::ScreenContentRealTime)
            .rate_control_mode(RateControlMode::Bitrate)
            .skip_frames(true)
            .adaptive_quantization(false)
            .background_detection(false)
            .intra_frame_period(IntraFramePeriod::from_num_frames(fps.saturating_mul(KEYFRAME_SECONDS)))
            .vui(VuiConfig::bt709());
        let encoder = Encoder::with_api_config(OpenH264API::from_source(), config)
            .map_err(|error| DesktopError::Failed { code: errors::RECORDING_FAILED, message: format!("H.264 encoder: {error}") })?;
        Ok(Self { encoder })
    }
}

struct EncodeJob {
    width: u32,
    height: u32,
    byte_cap: u64,
    output: PathBuf,
    fps: u32,
}

/// How the encode loop ended, before the file state is known.
enum Ending {
    Finished,
    Capped,
    Failed(String, &'static str),
}

fn encode(job: EncodeJob, file: File, mut encoder: VideoEncoder, frames: Receiver<Timed>, shared: &Shared) -> RecordingOutcome {
    let mut state = EncodeState {
        job: &job,
        picture: I420::new(job.width, job.height),
        writer: None,
        out: Some(file),
        sps: None,
        pps: None,
        previous: Vec::new(),
        last_encoded_at: None,
        last_at: Duration::ZERO,
    };
    let ending = loop {
        if shared.abort.load(Ordering::SeqCst) {
            break Ending::Failed("the stop deadline passed before the file was finished".into(), errors::RECORDING_FAILED);
        }
        // After a stop request, only what already reached the channel is taken.
        let timed = if shared.stop.load(Ordering::SeqCst) {
            match frames.try_recv() {
                Ok(timed) => timed,
                Err(_) => break Ending::Finished,
            }
        } else {
            match frames.recv_timeout(Duration::from_millis(50)) {
                Ok(timed) => timed,
                Err(RecvTimeoutError::Timeout) => continue,
                Err(RecvTimeoutError::Disconnected) => break Ending::Finished,
            }
        };
        match state.encode_frame(&mut encoder, timed) {
            Ok(true) => {}
            Ok(false) => break Ending::Capped,
            Err((message, code)) => break Ending::Failed(message, code),
        }
    };
    drop(frames);
    state.finalize(ending, shared)
}

struct EncodeState<'a> {
    job: &'a EncodeJob,
    picture: I420,
    writer: Option<Fmp4Writer<File>>,
    out: Option<File>,
    sps: Option<Vec<u8>>,
    pps: Option<Vec<u8>>,
    /// Pixels of the last encoded frame, to skip encoding an unchanged screen.
    previous: Vec<u8>,
    last_encoded_at: Option<Duration>,
    last_at: Duration,
}

impl EncodeState<'_> {
    /// `Ok(false)` means the byte cap was reached.
    fn encode_frame(&mut self, encoder: &mut VideoEncoder, timed: Timed) -> Result<bool, (String, &'static str)> {
        let Timed { frame, at } = timed;
        self.last_at = at;
        let (width, height) = (self.job.width, self.job.height);
        let pixels = if (frame.width, frame.height) == (width, height) {
            frame.rgba
        } else {
            downscale_rgba(&frame.rgba, (frame.width, frame.height), (width, height))
        };
        if let Some(last) = self.last_encoded_at
            && at.saturating_sub(last) < MAX_REPEAT
            && pixels == self.previous
        {
            return Ok(true);
        }
        self.picture.read_rgba(&pixels, width, height);
        let (w, h) = (width as usize, height as usize);
        let source = YUVSlices::new((&self.picture.y, &self.picture.u, &self.picture.v), (w, h), (w, w / 2, w / 2));
        let timestamp = openh264::Timestamp::from_millis(at.as_millis() as u64);
        let stream = encoder
            .encoder
            .encode_at(&source, timestamp)
            .map_err(|error| (format!("H.264 encoder: {error}"), errors::RECORDING_FAILED))?;
        let annexb = stream.to_vec();
        if annexb.is_empty() {
            // Rate control skipped the frame; the previous sample's duration grows to cover it.
            return Ok(true);
        }
        let unit = annexb_to_avcc(&annexb, &mut self.sps, &mut self.pps);
        if unit.data.is_empty() {
            return Ok(true);
        }
        if self.writer.is_none() {
            let (Some(sps), Some(pps)) = (&self.sps, &self.pps) else {
                return Err(("the encoder produced no parameter sets".into(), errors::RECORDING_FAILED));
            };
            let file = self.out.take().expect("file present until the writer exists");
            let created = Fmp4Writer::create(file, width, height, sps, pps, self.job.byte_cap).map_err(|error| io_failure(&error))?;
            let Some(writer) = created else {
                return Ok(false);
            };
            self.writer = Some(writer);
        }
        let pts = ticks(at);
        let writer = self.writer.as_mut().expect("just created");
        if !writer.fits(&unit, pts) {
            return Ok(false);
        }
        writer.push(&unit, pts).map_err(|error| io_failure(&error))?;
        self.last_encoded_at = Some(at);
        self.previous = pixels;
        Ok(true)
    }

    fn finalize(mut self, ending: Ending, shared: &Shared) -> RecordingOutcome {
        let job = self.job;
        let failed = |reason: String| {
            let _ = std::fs::remove_file(&job.output);
            RecordingOutcome { state: "failed", bytes: 0, seconds: 0.0, width: job.width, height: job.height, mime_type: MP4, reason: Some(reason) }
        };
        if shared.abort.load(Ordering::SeqCst) {
            return failed("the stop deadline passed before the file was finished".into());
        }
        let capture_failure = shared.capture_failure.lock().unwrap().take();
        let Some(writer) = self.writer.as_mut() else {
            return match ending {
                Ending::Capped => failed(format!("the byte cap of {} bytes cannot hold even one frame", job.byte_cap)),
                Ending::Failed(reason, code) => failed(format!("{code}: {reason}")),
                Ending::Finished => failed(capture_failure.unwrap_or_else(|| "no frame was encoded".into())),
            };
        };
        // The last sample lasts at least one frame interval, and through any unchanged frames after it.
        let end = ticks(self.last_at).max(writer.last_pts() + ticks(Duration::from_secs_f64(1.0 / f64::from(job.fps))));
        let finish = match &ending {
            Ending::Failed(..) => writer.finish_committed(),
            _ => writer.finish(end).inspect_err(|_| {
                let _ = writer.finish_committed();
            }),
        };
        let writer = self.writer.take().expect("checked above");
        let (bytes, seconds, samples) = (writer.committed_bytes(), writer.committed_seconds(), writer.committed_samples());
        let file = writer.into_inner();
        let truncated = file.set_len(bytes).and_then(|()| file.sync_all());
        drop(file);
        if let Err(error) = truncated {
            return failed(format!("{}: cannot finish the file: {error}", errors::STORAGE_LIMIT));
        }
        if samples == 0 {
            return failed(match (&ending, &finish) {
                (Ending::Failed(reason, code), _) => format!("{code}: {reason}"),
                (_, Err(error)) => described(error),
                (Ending::Capped, _) => format!("the byte cap of {} bytes cannot hold even one frame", job.byte_cap),
                _ => "no frame was encoded".into(),
            });
        }
        let dropped = shared.dropped_frames.load(Ordering::Relaxed);
        let note = |text: String| if dropped > 0 { format!("{text}; {dropped} frames were dropped while the encoder was busy") } else { text };
        let (state, reason) = match (ending, finish, capture_failure) {
            (Ending::Failed(reason, code), _, _) => ("partial", Some(note(format!("{code}: {reason}; the file holds what was written before that")))),
            (_, Err(error), _) => ("partial", Some(note(format!("{}; the file holds what was written before that", described(&error))))),
            (Ending::Capped, ..) => ("capped", Some(note(format!("stopped at the byte cap of {} bytes", job.byte_cap)))),
            (Ending::Finished, _, Some(failure)) => ("partial", Some(note(format!("acquisition stopped: {failure}")))),
            (Ending::Finished, ..) => ("complete", (dropped > 0).then(|| note("recorded".into()))),
        };
        RecordingOutcome { state, bytes, seconds, width: job.width, height: job.height, mime_type: MP4, reason }
    }
}

fn ticks(at: Duration) -> u64 {
    (at.as_nanos() * u128::from(TIMESCALE) / 1_000_000_000) as u64
}

fn io_failure(error: &std::io::Error) -> (String, &'static str) {
    (format!("writing the recording failed: {error}"), errors::STORAGE_LIMIT)
}

fn described(error: &std::io::Error) -> String {
    let (message, code) = io_failure(error);
    format!("{code}: {message}")
}

struct Session {
    shared: Arc<Shared>,
    finished: Option<RecordingOutcome>,
    output: PathBuf,
}

impl RecordingSession for Session {
    fn poll(&mut self) -> Option<RecordingOutcome> {
        if self.finished.is_none() {
            self.finished = self.shared.outcome.lock().unwrap().take();
        }
        self.finished.clone()
    }

    fn stop(&mut self, deadline: Duration) -> RecordingOutcome {
        if let Some(outcome) = self.poll() {
            return outcome;
        }
        self.shared.request_stop();
        let until = Instant::now() + deadline;
        let mut guard = self.shared.outcome.lock().unwrap();
        loop {
            if let Some(outcome) = guard.take() {
                self.finished = Some(outcome.clone());
                return outcome;
            }
            let now = Instant::now();
            if now >= until {
                break;
            }
            guard = self.shared.outcome_signal.wait_timeout(guard, until - now).unwrap().0;
        }
        drop(guard);
        // Force-stop: the encode thread sees the flag at its next step and removes the file.
        self.shared.abort.store(true, Ordering::SeqCst);
        let outcome = RecordingOutcome {
            state: "failed",
            bytes: 0,
            seconds: 0.0,
            width: 0,
            height: 0,
            mime_type: MP4,
            reason: Some(format!("finalizing {} did not finish within the stop deadline", self.output.display())),
        };
        self.finished = Some(outcome.clone());
        outcome
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        self.shared.request_stop();
    }
}

#[cfg(test)]
mod tests;
