//! Desktop ownership, frames, batch validation and input execution (spec 14), over the backend
//! interface of the desktop crate. One owner spans screenshot → model → action; frames belong to it.
use crate::artifacts::{ArtifactKind, ArtifactStore, Reservation};
use crate::cancel::CancelToken;
use crate::failure::{CallError, codes, invalid};
use crate::registration::{format_time, now_rfc3339};
use harness_companion_desktop::{Button, CaptureRegion, DesktopBackend, DesktopError, Input, InputAccess, Readiness, RecordingOutcome, RecordingRequest, RecordingSession, ScrollUnit};
use harness_companion_protocol::{
    Action, CANCEL_GRACE_SECONDS, CLICK_COUNT_MAX, CaptureParams, CaptureResult, DESKTOP_BATCH_ACTIONS, DESKTOP_LEASE_SECONDS, DESKTOP_TEXT_BYTES, SCROLL_PIXELS_MAX, SCROLL_TICKS_MAX, DRAG_DURATION_MS_MAX, DRAG_POINTS_MAX, DescribeResult,
    DesktopLostFrame, DesktopReadiness, Display, ErrorBody, HOLD_MS_MAX, Origin, PerformParams, PerformResult, RECORDING_BYTES_MAX, RECORDING_FPS_MAX, RECORDING_HEIGHT_MAX, RECORDING_SECONDS_MAX,
    RECORDING_WIDTH_MAX, RecordingResult, RecordingStartParams, TEXT_TYPE_THRESHOLD_BYTES, WAIT_MS_MAX,
};
use harness_companion_ui::ActivityEvent;
use std::collections::{HashMap, VecDeque};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

const MAX_FRAMES: usize = 64;
const MAX_RECORDINGS: usize = 16;
/// How long a stop waits for an end already under way: the encoder's grace, then a digest of the largest file.
const CONCLUDE_WAIT: Duration = Duration::from_secs(30);
/// Smallest longest side the capture path will shrink to chasing a byte limit.
const CAPTURE_MIN_SIDE: u32 = 256;
/// Allowance per action when prevalidating a batch's duration.
const ACTION_ALLOWANCE_MS: u64 = 10;
const TEXT_CHUNK_CHARS: usize = 64;

// ---- Coordinate mapping ----------------------------------------------------------------------

/// How one returned screenshot's pixels map to OS input units (spec 14.2).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FrameMap {
    pub frame_id: String,
    pub display_id: String,
    pub generation: u64,
    pub origin_x: i32,
    pub origin_y: i32,
    pub source_width: u32,
    pub source_height: u32,
    pub width: u32,
    pub height: u32,
}

impl FrameMap {
    /// Screenshot pixel to OS input units, at the pixel's center. Out-of-range is never clamped.
    pub fn to_os(&self, x: i32, y: i32) -> Result<(i32, i32), CallError> {
        if x < 0 || y < 0 || x as u32 >= self.width || y as u32 >= self.height {
            return Err(CallError::new(codes::COORDINATES_INVALID, format!("({x}, {y}) is outside the {}x{} screenshot.", self.width, self.height)));
        }
        let scale = |value: i32, source: u32, shown: u32| ((2 * i64::from(value) + 1) * i64::from(source)) / (2 * i64::from(shown));
        let os_x = i64::from(self.origin_x) + scale(x, self.source_width, self.width);
        let os_y = i64::from(self.origin_y) + scale(y, self.source_height, self.height);
        Ok((os_x as i32, os_y as i32))
    }
}

/// The largest size within bounds keeping the aspect ratio. Never upscales.
pub fn fit_within(width: u32, height: u32, max_width: Option<i32>, max_height: Option<i32>) -> (u32, u32) {
    let mut scale = 1f64;
    if let Some(limit) = max_width.filter(|l| *l > 0) {
        scale = scale.min(f64::from(limit) / f64::from(width));
    }
    if let Some(limit) = max_height.filter(|l| *l > 0) {
        scale = scale.min(f64::from(limit) / f64::from(height));
    }
    if scale >= 1.0 {
        return (width, height);
    }
    (((f64::from(width) * scale).floor() as u32).max(1), ((f64::from(height) * scale).floor() as u32).max(1))
}

/// Area-averaged downscale of top-left RGBA8. Accuracy matters because models read text from this.
// `as_chunks` made this loop about 5% slower (2560x1440 to 1366x768, rustc 1.101.0, x86-64).
#[expect(clippy::chunks_exact_to_as_chunks)]
pub fn downscale_rgba(pixels: &[u8], width: u32, height: u32, target_width: u32, target_height: u32) -> Vec<u8> {
    if (width, height) == (target_width, target_height) {
        return pixels.to_vec();
    }
    let (w, h, tw, th) = (width as usize, height as usize, target_width as usize, target_height as usize);
    let mut out = vec![0u8; tw * th * 4];
    for ty in 0..th {
        let y0 = ty * h / th;
        let y1 = (((ty + 1) * h).div_ceil(th)).clamp(y0 + 1, h);
        for tx in 0..tw {
            let x0 = tx * w / tw;
            let x1 = (((tx + 1) * w).div_ceil(tw)).clamp(x0 + 1, w);
            let mut sum = [0u32; 4];
            for row in pixels.chunks_exact(w * 4).skip(y0).take(y1 - y0) {
                for pixel in row[x0 * 4..x1 * 4].chunks_exact(4) {
                    for (total, value) in sum.iter_mut().zip(pixel) {
                        *total += u32::from(*value);
                    }
                }
            }
            let count = ((x1 - x0) * (y1 - y0)) as u32;
            let at = (ty * tw + tx) * 4;
            for channel in 0..4 {
                out[at + channel] = ((sum[channel] + count / 2) / count) as u8;
            }
        }
    }
    out
}

pub fn encode_png(rgba: &[u8], width: u32, height: u32) -> Result<Vec<u8>, CallError> {
    let mut out = Vec::new();
    let mut encoder = png::Encoder::new(&mut out, width, height);
    encoder.set_color(png::ColorType::Rgba);
    encoder.set_depth(png::BitDepth::Eight);
    encoder.set_compression(png::Compression::Fast);
    let mut writer = encoder.write_header().map_err(|e| CallError::new(codes::FILE_IO_ERROR, format!("PNG: {e}")))?;
    writer.write_image_data(rgba).map_err(|e| CallError::new(codes::FILE_IO_ERROR, format!("PNG: {e}")))?;
    writer.finish().map_err(|e| CallError::new(codes::FILE_IO_ERROR, format!("PNG: {e}")))?;
    Ok(out)
}

// ---- Batch validation ------------------------------------------------------------------------

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub enum HeldInput {
    Key(String),
    Button(ButtonName),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct ButtonName(pub &'static str);

fn button_of(name: Option<&str>) -> Result<Button, CallError> {
    match name.unwrap_or("left") {
        "left" => Ok(Button::Left),
        "right" => Ok(Button::Right),
        "middle" => Ok(Button::Middle),
        other => Err(invalid(format!("Unknown button {other:?}."))),
    }
}

fn crop_of(x: Option<i32>, y: Option<i32>, width: Option<i32>, height: Option<i32>) -> Result<Option<(i32, i32, u32, u32)>, CallError> {
    match (x, y, width, height) {
        (None, None, None, None) => Ok(None),
        (Some(x), Some(y), Some(w), Some(h)) if w > 0 && h > 0 => Ok(Some((x, y, w as u32, h as u32))),
        _ => Err(invalid("A crop needs x, y and a positive width and height.")),
    }
}

fn scroll_unit_name(unit: ScrollUnit) -> &'static str {
    match unit {
        ScrollUnit::Pixels => "pixels",
        ScrollUnit::WheelTicks => "wheel_ticks",
    }
}

/// A validated action, with coordinates still in screenshot pixels: they are mapped immediately
/// before use, after the geometry is rechecked.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Step {
    Move { x: i32, y: i32 },
    Click { x: i32, y: i32, button: Button, count: u32, modifiers: Vec<String> },
    PointerDown { at: Option<(i32, i32)>, button: Button },
    PointerUp { at: Option<(i32, i32)>, button: Button },
    Drag { path: Vec<(i32, i32)>, button: Button, duration: Duration, modifiers: Vec<String> },
    Scroll { at: Option<(i32, i32)>, dx: i32, dy: i32, unit: ScrollUnit },
    TypeText(String),
    PasteText(String),
    KeyChord(Vec<String>),
    KeyDown(Vec<String>),
    KeyUp(Vec<String>),
    Hold { keys: Vec<String>, duration: Duration },
    Wait(Duration),
}

impl Step {
    fn uses_coordinates(&self) -> bool {
        match self {
            Self::Move { .. } | Self::Click { .. } | Self::Drag { .. } => true,
            Self::PointerDown { at, .. } | Self::PointerUp { at, .. } | Self::Scroll { at, .. } => at.is_some(),
            _ => false,
        }
    }
}

pub struct BatchCaps<'a> {
    pub key_names: &'a [&'a str],
    pub scroll_units: &'a [ScrollUnit],
    pub typing_rate_per_second: u32,
    pub paste_allowance_ms: u64,
}

fn check_keys(keys: &[String], caps: &BatchCaps<'_>) -> Result<(), CallError> {
    for key in keys {
        if !caps.key_names.contains(&key.as_str()) {
            return Err(invalid(format!("Unsupported key name {key:?}.")));
        }
    }
    Ok(())
}

fn required_keys(action: &Action, caps: &BatchCaps<'_>) -> Result<Vec<String>, CallError> {
    let keys = action.keys.clone().unwrap_or_default();
    if keys.is_empty() || keys.len() > 8 {
        return Err(invalid(format!("{} takes 1 to 8 keys.", action.op)));
    }
    check_keys(&keys, caps)?;
    Ok(keys)
}

fn modifiers_of(action: &Action, caps: &BatchCaps<'_>) -> Result<Vec<String>, CallError> {
    let modifiers = action.modifiers.clone().unwrap_or_default();
    if modifiers.len() > 8 {
        return Err(invalid("At most 8 modifiers."));
    }
    check_keys(&modifiers, caps)?;
    Ok(modifiers)
}

fn duration_of(action: &Action, max: i64) -> Result<Duration, CallError> {
    let ms = action.duration_ms.ok_or_else(|| invalid(format!("{} requires duration_ms.", action.op)))?;
    if ms < 0 || i64::from(ms) > max {
        return Err(invalid(format!("{} duration must be 0 to {max} ms.", action.op)));
    }
    Ok(Duration::from_millis(ms as u64))
}

fn point_of(action: &Action, frame: Option<&FrameMap>) -> Result<(i32, i32), CallError> {
    let (x, y) = match (action.x, action.y) {
        (Some(x), Some(y)) => (x, y),
        _ => return Err(invalid(format!("{} requires x and y.", action.op))),
    };
    let frame = frame.ok_or_else(|| CallError::new(codes::FRAME_UNKNOWN, "Coordinates require a frame_id from a capture of this ownership."))?;
    frame.to_os(x, y)?;
    Ok((x, y))
}

fn optional_point(action: &Action, frame: Option<&FrameMap>) -> Result<Option<(i32, i32)>, CallError> {
    match (action.x, action.y) {
        (None, None) => Ok(None),
        _ => point_of(action, frame).map(Some),
    }
}

/// Prevalidates schema, bounds and total duration, including the time text will take (spec 14.3).
/// Nothing executes unless the whole batch passes.
pub fn validate_batch(actions: &[Action], frame: Option<&FrameMap>, caps: &BatchCaps<'_>, available: Duration) -> Result<Vec<Step>, CallError> {
    if actions.is_empty() || actions.len() as i64 > DESKTOP_BATCH_ACTIONS {
        return Err(invalid(format!("A batch has 1 to {DESKTOP_BATCH_ACTIONS} actions.")));
    }
    let rate = u64::from(caps.typing_rate_per_second.max(1));
    let mut steps = Vec::with_capacity(actions.len());
    let mut total_text = 0usize;
    let mut total_ms = 0u64;
    for action in actions {
        total_ms += ACTION_ALLOWANCE_MS;
        let step = match action.op.as_str() {
            "move" => {
                let (x, y) = point_of(action, frame)?;
                Step::Move { x, y }
            }
            "click" => {
                let (x, y) = point_of(action, frame)?;
                let count = action.count.unwrap_or(1);
                if count < 1 || i64::from(count) > CLICK_COUNT_MAX {
                    return Err(invalid(format!("Click count must be 1 to {CLICK_COUNT_MAX}.")));
                }
                Step::Click { x, y, button: button_of(action.button.as_deref())?, count: count as u32, modifiers: modifiers_of(action, caps)? }
            }
            "pointer_down" => Step::PointerDown { at: optional_point(action, frame)?, button: button_of(action.button.as_deref())? },
            "pointer_up" => Step::PointerUp { at: optional_point(action, frame)?, button: button_of(action.button.as_deref())? },
            "drag" => {
                let path = action.path.as_deref().unwrap_or_default();
                if path.len() < 2 || path.len() as i64 > DRAG_POINTS_MAX {
                    return Err(invalid(format!("A drag path has 2 to {DRAG_POINTS_MAX} points.")));
                }
                let frame = frame.ok_or_else(|| CallError::new(codes::FRAME_UNKNOWN, "Coordinates require a frame_id from a capture of this ownership."))?;
                let mut points = Vec::with_capacity(path.len());
                for point in path {
                    frame.to_os(point.x, point.y)?;
                    points.push((point.x, point.y));
                }
                let duration = duration_of(action, DRAG_DURATION_MS_MAX)?;
                total_ms += duration.as_millis() as u64;
                Step::Drag { path: points, button: button_of(action.button.as_deref())?, duration, modifiers: modifiers_of(action, caps)? }
            }
            "scroll" => {
                let unit = match action.unit.as_deref() {
                    Some(name) => caps.scroll_units.iter().copied().find(|u| scroll_unit_name(*u) == name).ok_or_else(|| invalid(format!("Unsupported scroll unit {name:?}.")))?,
                    None => return Err(invalid("scroll requires unit.")),
                };
                let (dx, dy) = (action.dx.unwrap_or(0), action.dy.unwrap_or(0));
                if dx == 0 && dy == 0 {
                    return Err(invalid("scroll requires dx or dy."));
                }
                // X11 sends a wheel tick as its own events, so the size of a scroll is how long it holds the input lock.
                let maximum = match unit {
                    ScrollUnit::WheelTicks => SCROLL_TICKS_MAX,
                    ScrollUnit::Pixels => SCROLL_PIXELS_MAX,
                };
                if i64::from(dx).abs() > maximum || i64::from(dy).abs() > maximum {
                    return Err(invalid(format!("A scroll moves at most {maximum} {} on each axis.", scroll_unit_name(unit))));
                }
                Step::Scroll { at: optional_point(action, frame)?, dx, dy, unit }
            }
            "text" => {
                let text = action.text.clone().ok_or_else(|| invalid("text requires text."))?;
                total_text += text.len();
                if total_text as i64 > DESKTOP_TEXT_BYTES {
                    return Err(CallError::new(codes::REQUEST_TOO_LARGE, format!("A desktop batch carries at most {DESKTOP_TEXT_BYTES} bytes of text.")));
                }
                match action.method.as_deref().unwrap_or("auto") {
                    "paste" => {
                        total_ms += caps.paste_allowance_ms;
                        Step::PasteText(text)
                    }
                    "type" => {
                        total_ms += text.chars().count() as u64 * 1000 / rate;
                        Step::TypeText(text)
                    }
                    "auto" if text.len() as i64 > TEXT_TYPE_THRESHOLD_BYTES => {
                        total_ms += caps.paste_allowance_ms;
                        Step::PasteText(text)
                    }
                    "auto" => {
                        total_ms += text.chars().count() as u64 * 1000 / rate;
                        Step::TypeText(text)
                    }
                    other => return Err(invalid(format!("Unknown text method {other:?}."))),
                }
            }
            "key_chord" => Step::KeyChord(required_keys(action, caps)?),
            "key_down" => Step::KeyDown(required_keys(action, caps)?),
            "key_up" => Step::KeyUp(required_keys(action, caps)?),
            "hold" => {
                let duration = duration_of(action, HOLD_MS_MAX)?;
                total_ms += duration.as_millis() as u64;
                Step::Hold { keys: required_keys(action, caps)?, duration }
            }
            "wait" => {
                let duration = duration_of(action, WAIT_MS_MAX)?;
                total_ms += duration.as_millis() as u64;
                Step::Wait(duration)
            }
            other => return Err(invalid(format!("Unknown action {other:?}."))),
        };
        steps.push(step);
    }
    if Duration::from_millis(total_ms) > available {
        return Err(invalid(format!("This batch needs about {total_ms} ms, more than the {} ms left in its call.", available.as_millis())));
    }
    Ok(steps)
}

// ---- Ownership ------------------------------------------------------------------------------

struct Owner {
    id: String,
    run_id: Option<String>,
    session_id: String,
    agent: Option<String>,
    conversation: Option<String>,
    acquired_at: String,
    lease_until: Instant,
    frames: VecDeque<FrameMap>,
    input: Arc<Mutex<Box<dyn Input>>>,
    /// Agent-held input with when it began; release at most HOLD_MS_MAX later (spec 14.3).
    held: HashMap<HeldInput, Instant>,
    notes: Vec<String>,
    cancel: CancelToken,
}

struct ActiveRecording {
    id: String,
    owner_id: String,
    display: Option<String>,
    started_at: String,
    session: Option<Box<dyn RecordingSession>>,
    output: std::path::PathBuf,
    /// Held until the file is an artifact or removed.
    reservation: Option<Reservation>,
}

/// A recording between its last frame and its result, which are finished off the lock.
struct Concluding {
    id: String,
    /// It may still be capturing, so a next owner waits it out.
    stopping: bool,
}

/// How long the glow stays after an agent's last look or action, so it holds still while the agent decides what to do
/// next. The lease would be too long for this: Harness keeps that alive for as long as the agent works, on anything.
const GLOW_HOLD: Duration = Duration::from_secs(30);

/// The displays an agent uses, which the backend puts the glow on. An owner that ends takes its uses along.
#[derive(Default)]
struct Glow {
    off: bool,
    /// Displays by when each one's glow ends.
    uses: Vec<(String, Instant)>,
    shown: Vec<String>,
}

impl Glow {
    fn keep(&mut self, display: &str, until: Instant) {
        match self.uses.iter_mut().find(|(used, _)| used == display) {
            Some(used) => used.1 = until,
            None => self.uses.push((display.to_string(), until)),
        }
    }

    /// Tells the backend what to light up if that changed, and after each use, which can have put a window in front.
    fn show(&mut self, backend: &Arc<dyn DesktopBackend>, used: bool) {
        let now = Instant::now();
        self.uses.retain(|(_, until)| now < *until);
        let wanted: Vec<String> = if self.off { Vec::new() } else { self.uses.iter().map(|(display, _)| display.clone()).collect() };
        if wanted != self.shown || (used && !wanted.is_empty()) {
            backend.show_glow(&wanted);
            self.shown = wanted;
        }
    }
}

#[derive(Default)]
struct Inner {
    owner: Option<Owner>,
    glow: Glow,
    recording: Option<ActiveRecording>,
    concluding: Vec<Concluding>,
    finished: VecDeque<RecordingResult>,
    last_reported: Option<(bool, Option<String>)>,
}

type LostSink = Arc<dyn Fn(DesktopLostFrame) + Send + Sync>;

pub struct DesktopManager {
    backend: Option<Arc<dyn DesktopBackend>>,
    backend_error: String,
    artifacts: Arc<ArtifactStore>,
    inner: Mutex<Inner>,
    /// A recording left `concluding`.
    concluded: Condvar,
    /// Serializes desktop work within an ownership (spec 14.1).
    work: Mutex<()>,
    lost: LostSink,
    /// What the last periodic check found, for readers that must not wait on the backend.
    known: Mutex<Option<Readiness>>,
}

/// What a caller's association with its ownership must match.
#[derive(Debug, Clone, Copy)]
pub struct Binding<'a> {
    pub session_id: &'a str,
    pub run_id: Option<&'a str>,
}

impl DesktopManager {
    pub fn new(backend: Result<Arc<dyn DesktopBackend>, String>, artifacts: Arc<ArtifactStore>, lost: LostSink) -> Self {
        let (backend, backend_error) = match backend {
            Ok(backend) => (Some(backend), String::new()),
            Err(error) => (None, error),
        };
        Self { backend, backend_error, artifacts, inner: Mutex::new(Inner::default()), concluded: Condvar::new(), work: Mutex::new(()), lost, known: Mutex::new(None) }
    }

    fn backend(&self) -> Result<&Arc<dyn DesktopBackend>, CallError> {
        self.backend.as_ref().ok_or_else(|| CallError::new(codes::CAPABILITY_MISSING, self.backend_error.clone()))
    }

    pub fn readiness(&self) -> DesktopReadiness {
        match &self.backend {
            Some(backend) => {
                let readiness = backend.readiness();
                DesktopReadiness { ready: readiness.ready, backend: Some(readiness.backend.to_string()), reason: readiness.reason }
            }
            None => DesktopReadiness { ready: false, backend: None, reason: Some(self.backend_error.clone()) },
        }
    }

    /// What `tick` last found. The UI reads this: a backend's check can hold its capture lock through
    /// round trips to the display server, and the window's thread is what runs Stop Agent.
    pub fn last_readiness(&self) -> DesktopReadiness {
        if self.backend.is_none() {
            return self.readiness();
        }
        match self.known.lock().expect("readiness lock").as_ref() {
            Some(known) => DesktopReadiness { ready: known.ready, backend: Some(known.backend.to_string()), reason: known.reason.clone() },
            None => DesktopReadiness { ready: false, backend: None, reason: Some("Checking the desktop.".into()) },
        }
    }

    /// Whether the desktop is waiting for a permission a person can give, as `tick` last found.
    pub fn permission_required(&self) -> bool {
        self.known.lock().expect("readiness lock").as_ref().is_some_and(|known| known.code == Some(codes::PERMISSION_REQUIRED))
    }

    /// A person's explicit request, from Settings, to be asked for desktop access now.
    pub fn request_permission(&self) {
        if let Some(backend) = &self.backend {
            backend.request_permission();
        }
    }

    /// The direct control switch, or `None` on a desktop that has no use for it. Read on every tick of the tray.
    pub fn direct_control(&self) -> Option<bool> {
        match self.backend.as_ref()?.input_access() {
            InputAccess::Direct { on } => Some(on),
            InputAccess::Full | InputAccess::None => None,
        }
    }

    pub fn set_direct_control(&self, on: bool) {
        if let Some(backend) = &self.backend {
            backend.set_direct_control(on);
        }
    }

    pub fn describe(&self) -> Result<DescribeResult, CallError> {
        let backend = self.backend()?;
        let takes_input = matches!(backend.input_access(), InputAccess::Full | InputAccess::Direct { on: true });
        let methods = |names: &[&str]| -> Vec<String> { names.iter().filter(|_| takes_input).map(|name| (*name).to_string()).collect() };
        let readiness = backend.readiness();
        let layout = if readiness.ready { backend.layout().ok() } else { None };
        let (displays, generation) = match layout {
            Some(layout) => (
                layout
                    .displays
                    .iter()
                    .map(|d| Display { id: d.id.clone(), x: d.x, y: d.y, width: d.width as i32, height: d.height as i32, scale: d.scale, rotation: d.rotation as i32, primary: d.primary })
                    .collect(),
                layout.generation as i64,
            ),
            None => (Vec::new(), 0),
        };
        Ok(DescribeResult {
            displays,
            generation,
            ready: readiness.ready,
            backend: Some(readiness.backend.to_string()),
            reason: readiness.reason,
            buttons: methods(&["left", "right", "middle"]),
            scroll_units: methods(&backend.scroll_units().iter().map(|unit| scroll_unit_name(*unit)).collect::<Vec<_>>()),
            text_methods: methods(&["auto", "type", "paste"]),
        })
    }

    fn readiness_error(&self, backend: &Arc<dyn DesktopBackend>) -> Option<CallError> {
        let readiness = backend.readiness();
        if readiness.ready {
            return None;
        }
        let code = readiness.code.unwrap_or(codes::NO_INTERACTIVE_DESKTOP);
        // The first desktop use is what shows the dialog (spec 11.3), and this is that use. Reading the layout asks,
        // within the backend's cooldown after a refusal or a portal that failed; the call still reports the wait.
        let _ = backend.layout();
        Some(CallError::new(code, readiness.reason.unwrap_or_else(|| "The desktop is not available.".into())))
    }

    /// `cancel` is checked under the lock an owner is set under. Stop and Exit cancel every call's token
    /// before `end_ownership` takes that lock, so a call past the gate either stops here or leaves an
    /// owner that is then ended, and no conversation is left holding the desktop after Stop Agent.
    pub fn acquire(&self, binding: Binding<'_>, origin: Option<&Origin>, cancel: &CancelToken) -> Result<(String, i32), CallError> {
        let backend = self.backend()?;
        if let Some(error) = self.readiness_error(backend) {
            return Err(error);
        }
        let mut inner = self.inner.lock().expect("desktop lock");
        if cancel.is_cancelled() {
            return Err(CallError::new(codes::CANCELLED, "Cancelled before it started; nothing ran."));
        }
        if let Some(owner) = &inner.owner {
            if owner.session_id == binding.session_id && owner.run_id.as_deref() == binding.run_id {
                let id = owner.id.clone();
                inner.owner.as_mut().expect("owner present").lease_until = lease_deadline();
                return Ok((id, DESKTOP_LEASE_SECONDS as i32));
            }
            let holder = owner.conversation.clone().unwrap_or_else(|| "another conversation".into());
            return Err(CallError::temporary(codes::DESKTOP_BUSY, format!("The desktop is held by {holder}.")));
        }
        if inner.concluding.iter().any(|recording| recording.stopping) {
            return Err(CallError::temporary(codes::DESKTOP_BUSY, "The previous owner's recording is still stopping."));
        }
        let input = backend.input()?;
        let id = uuid::Uuid::new_v4().to_string();
        inner.owner = Some(Owner {
            id: id.clone(),
            run_id: binding.run_id.map(str::to_string),
            session_id: binding.session_id.to_string(),
            agent: origin.and_then(|o| o.agent.clone()),
            conversation: origin.and_then(|o| o.conversation.clone()),
            acquired_at: now_rfc3339(),
            lease_until: lease_deadline(),
            frames: VecDeque::new(),
            input: Arc::new(Mutex::new(input)),
            held: HashMap::new(),
            notes: Vec::new(),
            cancel: CancelToken::default(),
        });
        Ok((id, DESKTOP_LEASE_SECONDS as i32))
    }

    fn check_owner<'a>(inner: &'a mut Inner, desktop_session_id: &str, binding: Binding<'_>) -> Result<&'a mut Owner, CallError> {
        match inner.owner.as_mut() {
            Some(owner) if owner.id == desktop_session_id && owner.session_id == binding.session_id && owner.run_id.as_deref() == binding.run_id => Ok(owner),
            _ => Err(CallError::new(codes::DESKTOP_SESSION_INVALID, "This desktop ownership is not current. Acquire the desktop and take a new screenshot.")),
        }
    }

    pub fn keepalive(&self, desktop_session_id: &str, binding: Binding<'_>) -> Result<(), CallError> {
        let mut inner = self.inner.lock().expect("desktop lock");
        Self::check_owner(&mut inner, desktop_session_id, binding)?.lease_until = lease_deadline();
        Ok(())
    }

    pub fn release(&self, desktop_session_id: &str, binding: Binding<'_>) -> Result<(), CallError> {
        {
            let mut inner = self.inner.lock().expect("desktop lock");
            // What it asks for is already so: Stop Agent, a lost connection or the lease got there first. Another's
            // ownership still refuses below.
            if inner.owner.is_none() {
                return Ok(());
            }
            Self::check_owner(&mut inner, desktop_session_id, binding)?;
        }
        self.end_ownership_if("Released.", false, |owner| owner.id == desktop_session_id);
        Ok(())
    }

    /// Captures, fits to the requested bounds, encodes, stores and records the frame mapping.
    pub fn capture(&self, params: &CaptureParams, binding: Binding<'_>) -> Result<CaptureResult, CallError> {
        let backend = self.backend()?;
        let _work = self.work.lock().expect("desktop work lock");
        {
            let mut inner = self.inner.lock().expect("desktop lock");
            Self::check_owner(&mut inner, &params.desktop_session_id, binding)?;
        }
        if let Some(error) = self.readiness_error(backend) {
            return Err(error);
        }
        let crop = crop_of(params.crop_x, params.crop_y, params.crop_width, params.crop_height)?;
        for limit in [params.max_width, params.max_height].into_iter().flatten() {
            if limit < 1 {
                return Err(invalid("Image bounds must be positive."));
            }
        }
        let raw = backend.capture(&CaptureRegion { display_id: params.display_id.clone(), crop })?;
        if raw.width == 0 || raw.height == 0 || raw.rgba.len() as u64 != u64::from(raw.width) * u64::from(raw.height) * 4 {
            return Err(CallError::new(codes::NO_INTERACTIVE_DESKTOP, "The desktop returned an empty or inconsistent frame."));
        }
        let (mut width, mut height) = fit_within(raw.width, raw.height, params.max_width, params.max_height);
        let mut png = encode_png(&downscale_rgba(&raw.rgba, raw.width, raw.height, width, height), width, height)?;
        if let Some(limit) = params.max_bytes {
            if limit < 1 {
                return Err(invalid("max_bytes must be positive."));
            }
            // Downscaling is the capture's only size control; a floor keeps text legible enough to use.
            while png.len() as i64 > limit {
                let longest = width.max(height);
                if longest <= CAPTURE_MIN_SIDE {
                    return Err(CallError::new(codes::REQUEST_TOO_LARGE, format!("A usable screenshot does not fit in {limit} bytes.")));
                }
                let ratio = ((limit as f64 / png.len() as f64).sqrt()).clamp(0.5, 0.9);
                width = ((f64::from(width) * ratio).floor() as u32).max(1);
                height = ((f64::from(height) * ratio).floor() as u32).max(1);
                png = encode_png(&downscale_rgba(&raw.rgba, raw.width, raw.height, width, height), width, height)?;
            }
        }
        let now = harness_companion_trust::now_unix();
        let meta = self.artifacts.store_bytes(&png, "image/png", ArtifactKind::Capture, now)?;
        let map = FrameMap {
            frame_id: uuid::Uuid::new_v4().to_string(),
            display_id: raw.display_id.clone(),
            generation: raw.generation,
            origin_x: raw.origin_x,
            origin_y: raw.origin_y,
            source_width: raw.width,
            source_height: raw.height,
            width,
            height,
        };
        let result = CaptureResult {
            frame_id: map.frame_id.clone(),
            display_id: raw.display_id,
            display_generation: raw.generation as i64,
            captured_at: format_time(now),
            width: width as i32,
            height: height as i32,
            mime_type: "image/png".into(),
            artifact_id: meta.id,
            size: meta.size as i64,
            sha256: meta.sha256,
        };
        let mut inner = self.inner.lock().expect("desktop lock");
        let owner = Self::check_owner(&mut inner, &params.desktop_session_id, binding)?;
        owner.frames.push_back(map);
        if owner.frames.len() > MAX_FRAMES {
            owner.frames.pop_front();
        }
        inner.glow.keep(&result.display_id, Instant::now() + GLOW_HOLD);
        inner.glow.show(backend, true);
        Ok(result)
    }

    /// Lights up the display an agent acts on. Ends with its ownership, so what finishes late lights nothing.
    fn light_up(&self, backend: &Arc<dyn DesktopBackend>, desktop_session_id: &str, display: Option<&str>, until: Instant) {
        let mut inner = self.inner.lock().expect("desktop lock");
        if let (Some(display), true) = (display, inner.owner.as_ref().is_some_and(|owner| owner.id == desktop_session_id)) {
            inner.glow.keep(display, until);
            inner.glow.show(backend, true);
        }
    }

    /// The person's switch for the glow. Takes effect at once.
    pub fn set_glow(&self, on: bool) {
        let mut inner = self.inner.lock().expect("desktop lock");
        inner.glow.off = !on;
        if let Some(backend) = &self.backend {
            inner.glow.show(backend, false);
        }
    }

    pub fn glow_off(&self) -> bool {
        self.inner.lock().expect("desktop lock").glow.off
    }

    /// Lets a glow that is going fade out before the program ends.
    pub fn wait_for_glow_to_go(&self) {
        if let Some(backend) = &self.backend {
            backend.wait_for_glow_to_go(Duration::from_millis(500));
        }
    }

    /// Why the glow did not show when it should have.
    pub fn glow_problem(&self) -> Option<String> {
        self.backend.as_ref()?.glow_problem()
    }

    /// Runs a validated batch in order, stopping at the first failure with progress (spec 14.3).
    pub fn perform(&self, params: &PerformParams, binding: Binding<'_>, available: Duration, call_cancel: &CancelToken) -> Result<PerformResult, CallError> {
        let backend = self.backend()?;
        let _work = self.work.lock().expect("desktop work lock");
        let (frame, last_display, input, owner_cancel) = {
            let mut inner = self.inner.lock().expect("desktop lock");
            let owner = Self::check_owner(&mut inner, &params.desktop_session_id, binding)?;
            let frame = match params.frame_id.as_deref() {
                Some(id) => Some(owner.frames.iter().find(|f| f.frame_id == id).cloned().ok_or_else(|| CallError::new(codes::FRAME_UNKNOWN, "This frame is unknown or no longer retained."))?),
                None => None,
            };
            // Keys go to the window in front, most likely where the agent looked last.
            let display = frame.as_ref().or(owner.frames.back()).map(|frame| frame.display_id.clone());
            (frame, display, owner.input.clone(), owner.cancel.clone())
        };
        if let Some(error) = self.readiness_error(backend) {
            return Err(error);
        }
        let caps = BatchCaps { key_names: backend.key_names(), scroll_units: backend.scroll_units(), typing_rate_per_second: backend.typing_rate_per_second(), paste_allowance_ms: backend.paste_allowance_ms() };
        let steps = validate_batch(&params.actions, frame.as_ref(), &caps, available)?;
        if let Some(frame) = &frame {
            check_generation(backend, frame, 0)?;
        }
        let display = last_display.or_else(|| primary_display(backend));
        self.light_up(backend, &params.desktop_session_id, display.as_deref(), Instant::now() + available + GLOW_HOLD);
        let outcome = self.run_batch(backend, params, &steps, frame.as_ref(), &input, call_cancel, &owner_cancel);
        self.light_up(backend, &params.desktop_session_id, display.as_deref(), Instant::now() + GLOW_HOLD);
        outcome
    }

    #[allow(clippy::too_many_arguments)]
    fn run_batch(&self, backend: &Arc<dyn DesktopBackend>, params: &PerformParams, steps: &[Step], frame: Option<&FrameMap>, input: &Mutex<Box<dyn Input>>, call_cancel: &CancelToken, owner_cancel: &CancelToken) -> Result<PerformResult, CallError> {
        let mut notes = Vec::new();
        let mut completed = 0usize;
        for (index, step) in steps.iter().enumerate() {
            if call_cancel.is_cancelled() || owner_cancel.is_cancelled() {
                let cancelled = !self.is_current(&params.desktop_session_id);
                let code = if cancelled { codes::DESKTOP_SESSION_INVALID } else { codes::CANCELLED };
                return Err(partial_failure(CallError::new(code, "The batch stopped before this action.").executed_if(completed > 0), completed, index, &mut notes, self.take_notes(&params.desktop_session_id)));
            }
            let outcome = (|| {
                if step.uses_coordinates() {
                    let current = frame.ok_or_else(|| CallError::new(codes::FRAME_UNKNOWN, "Coordinates require a frame."))?;
                    check_generation(backend, current, completed)?;
                }
                self.run_step(step, frame, input, &params.desktop_session_id, call_cancel, owner_cancel, &mut notes)
            })();
            if let Err(error) = outcome {
                let error = if completed > 0 { error.executed() } else { error };
                return Err(partial_failure(error, completed, index, &mut notes, self.take_notes(&params.desktop_session_id)));
            }
            completed += 1;
        }
        notes.extend(self.take_notes(&params.desktop_session_id));
        Ok(PerformResult { completed: completed as i32, failed_index: None, error: None, notes, capture: None })
    }

    fn is_current(&self, desktop_session_id: &str) -> bool {
        self.inner.lock().expect("desktop lock").owner.as_ref().is_some_and(|o| o.id == desktop_session_id)
    }

    fn take_notes(&self, desktop_session_id: &str) -> Vec<String> {
        let mut inner = self.inner.lock().expect("desktop lock");
        match inner.owner.as_mut() {
            Some(owner) if owner.id == desktop_session_id => std::mem::take(&mut owner.notes),
            _ => Vec::new(),
        }
    }

    fn mark_held(&self, desktop_session_id: &str, held: HeldInput, down: bool) {
        let mut inner = self.inner.lock().expect("desktop lock");
        if let Some(owner) = inner.owner.as_mut().filter(|o| o.id == desktop_session_id) {
            if down {
                owner.held.entry(held).or_insert_with(Instant::now);
            } else {
                owner.held.remove(&held);
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn run_step(&self, step: &Step, frame: Option<&FrameMap>, input: &Mutex<Box<dyn Input>>, session: &str, call: &CancelToken, owner: &CancelToken, notes: &mut Vec<String>) -> Result<(), CallError> {
        let map = |x: i32, y: i32| -> Result<(i32, i32), CallError> { frame.ok_or_else(|| CallError::new(codes::FRAME_UNKNOWN, "No frame."))?.to_os(x, y) };
        let lock = || input.lock().expect("input lock");
        let sleep = |duration: Duration| -> bool { wait_either(call, owner, duration) };
        // Whether anything of this step has reached the desktop, for the error of one that then fails.
        let sent = std::cell::Cell::new(false);
        let done = |result: Result<(), DesktopError>| -> Result<(), CallError> {
            sent.set(sent.get() || result.is_ok());
            result.map_err(input_failed)
        };
        // Several events in one operation, which can fail after some of them. One the backend cannot do sends none.
        let partly = |error: DesktopError| -> CallError {
            let error = input_failed(error);
            if error.code == codes::CAPABILITY_MISSING { error } else { error.executed() }
        };
        let key = |name: &str, down: bool| -> Result<(), CallError> {
            done(lock().key(name, down))?;
            self.mark_held(session, HeldInput::Key(name.to_string()), down);
            Ok(())
        };
        let button_held = |button: Button| HeldInput::Button(ButtonName(match button {
            Button::Left => "left",
            Button::Right => "right",
            Button::Middle => "middle",
        }));
        let press = |button: Button, down: bool| -> Result<(), CallError> {
            done(lock().button(button, down))?;
            self.mark_held(session, button_held(button), down);
            Ok(())
        };
        let with_modifiers = |modifiers: &[String], body: &mut dyn FnMut() -> Result<(), CallError>| -> Result<(), CallError> {
            let mut pressed = Vec::new();
            let mut result = Ok(());
            for modifier in modifiers {
                match key(modifier, true) {
                    Ok(()) => pressed.push(modifier),
                    Err(error) => {
                        result = Err(error);
                        break;
                    }
                }
            }
            if result.is_ok() {
                result = body();
            }
            // Release in reverse order, always, whatever happened inside.
            for modifier in pressed.iter().rev() {
                let released = key(modifier, false);
                if result.is_ok() {
                    result = released;
                }
            }
            result
        };
        let result = match step {
            Step::Move { x, y } => {
                let (x, y) = map(*x, *y)?;
                done(lock().move_pointer(x, y))
            }
            Step::Click { x, y, button, count, modifiers } => {
                let (x, y) = map(*x, *y)?;
                with_modifiers(modifiers, &mut || {
                    done(lock().move_pointer(x, y))?;
                    for _ in 0..*count {
                        press(*button, true)?;
                        press(*button, false)?;
                    }
                    Ok(())
                })
            }
            Step::PointerDown { at, button } => {
                if let Some((x, y)) = at {
                    let (x, y) = map(*x, *y)?;
                    done(lock().move_pointer(x, y))?;
                }
                press(*button, true)
            }
            Step::PointerUp { at, button } => {
                if let Some((x, y)) = at {
                    let (x, y) = map(*x, *y)?;
                    done(lock().move_pointer(x, y))?;
                }
                press(*button, false)
            }
            Step::Drag { path, button, duration, modifiers } => with_modifiers(modifiers, &mut || {
                let (x, y) = map(path[0].0, path[0].1)?;
                done(lock().move_pointer(x, y))?;
                press(*button, true)?;
                let pause = *duration / (path.len() as u32 - 1).max(1);
                let mut result = Ok(());
                for point in &path[1..] {
                    if sleep(pause) {
                        result = Err(CallError::new(codes::CANCELLED, "The drag was cancelled.").executed());
                        break;
                    }
                    let moved = map(point.0, point.1).and_then(|(x, y)| done(lock().move_pointer(x, y)));
                    if let Err(error) = moved {
                        result = Err(error);
                        break;
                    }
                }
                let released = press(*button, false);
                result.and(released)
            }),
            Step::Scroll { at, dx, dy, unit } => {
                if let Some((x, y)) = at {
                    let (x, y) = map(*x, *y)?;
                    done(lock().move_pointer(x, y))?;
                }
                lock().scroll(*dx, *dy, *unit).map_err(partly)
            }
            Step::TypeText(text) => {
                // Small pieces, so cancellation and ownership loss take effect between them.
                let chars: Vec<char> = text.chars().collect();
                for piece in chars.chunks(TEXT_CHUNK_CHARS) {
                    if call.is_cancelled() || owner.is_cancelled() {
                        return Err(CallError::new(codes::CANCELLED, "Typing was cancelled."));
                    }
                    let piece: String = piece.iter().collect();
                    lock().type_text(&piece).map_err(partly)?;
                    sent.set(true);
                }
                Ok(())
            }
            Step::PasteText(text) => {
                if let Some(note) = lock().paste_text(text).map_err(partly)? {
                    notes.push(note);
                }
                Ok(())
            }
            Step::KeyChord(keys) => with_modifiers(&keys[..keys.len() - 1], &mut || {
                let last = &keys[keys.len() - 1];
                key(last, true)?;
                key(last, false)
            }),
            Step::KeyDown(keys) => {
                for name in keys {
                    key(name, true)?;
                }
                Ok(())
            }
            Step::KeyUp(keys) => {
                for name in keys.iter().rev() {
                    key(name, false)?;
                }
                Ok(())
            }
            Step::Hold { keys, duration } => with_modifiers(keys, &mut || {
                if sleep(*duration) {
                    return Err(CallError::new(codes::CANCELLED, "The hold was cancelled.").executed());
                }
                Ok(())
            }),
            Step::Wait(duration) => {
                if sleep(*duration) {
                    return Err(CallError::new(codes::CANCELLED, "The wait was cancelled."));
                }
                Ok(())
            }
        };
        result.map_err(|error| if sent.get() { error.executed() } else { error })
    }

    /// Ends the current ownership: cancels its input, releases what it holds, invalidates its frames
    /// and stops frame acquisition before anyone else can own the desktop (spec 14.1).
    pub fn end_ownership(&self, reason: &str, notify: bool) {
        self.end_ownership_if(reason, notify, |_| true);
    }

    /// Asked under the lock the owner is taken under: since the caller looked, it may have renewed its lease or
    /// given way to another conversation.
    fn end_ownership_if(&self, reason: &str, notify: bool, ends: impl Fn(&Owner) -> bool) {
        let (owner, recording) = {
            let mut inner = self.inner.lock().expect("desktop lock");
            let owner = inner.owner.take_if(|owner| ends(owner));
            let recording = match (&owner, inner.recording.as_ref()) {
                (Some(o), Some(r)) if r.owner_id == o.id => inner.recording.take(),
                _ => None,
            };
            if let Some(recording) = &recording {
                inner.concluding.push(Concluding { id: recording.id.clone(), stopping: true });
            }
            if owner.is_some() {
                inner.glow.uses.clear();
            }
            (owner, recording)
        };
        let Some(owner) = owner else { return };
        owner.cancel.cancel();
        release_held(&owner.input, owner.held.keys());
        // After the release, which must wait for nothing. Another owner can have lit a display again by now.
        if let Some(backend) = &self.backend {
            self.inner.lock().expect("desktop lock").glow.show(backend, false);
        }
        if let Some(recording) = recording {
            self.finish_recording(recording, Duration::from_secs(CANCEL_GRACE_SECONDS as u64));
        }
        if notify {
            (self.lost)(DesktopLostFrame { desktop_session_id: owner.id, reason: reason.to_string() });
        }
    }

    /// Who holds the desktop and whether it is being recorded, for the Activity window. Both outlast the
    /// calls that began them, so they would otherwise show nowhere while they matter most.
    pub fn activity_events(&self) -> Vec<ActivityEvent> {
        let inner = self.inner.lock().expect("desktop lock");
        let Some(owner) = &inner.owner else { return Vec::new() };
        let event = |at: &str, summary: &str| ActivityEvent { at: at.to_string(), agent: owner.agent.clone(), conversation: owner.conversation.clone(), summary: summary.to_string(), status: "running".into() };
        let mut events = vec![event(&owner.acquired_at, "Controlling the desktop")];
        if let Some(recording) = inner.recording.as_ref().filter(|r| r.owner_id == owner.id) {
            events.push(event(&recording.started_at, "Recording the screen"));
        }
        events
    }

    /// (an owner exists, a recording runs), for the tray state.
    pub fn owner_summary(&self) -> (bool, bool) {
        let inner = self.inner.lock().expect("desktop lock");
        (inner.owner.is_some(), inner.recording.is_some())
    }

    /// Lease, readiness, geometry, hold limit and recording completion. Runs off the network loop.
    /// Readiness is polled only when asked, since a backend's check may not be free.
    pub fn tick(&self, check_readiness: bool) -> Option<DesktopReadiness> {
        let now = Instant::now();
        let mut expired_hold = Vec::new();
        let (lease_expired, input) = {
            let mut inner = self.inner.lock().expect("desktop lock");
            match inner.owner.as_mut() {
                Some(owner) => {
                    let limit = Duration::from_millis(HOLD_MS_MAX as u64);
                    expired_hold.extend(owner.held.iter().filter(|(_, since)| now.duration_since(**since) >= limit).map(|(k, _)| k.clone()));
                    for held in &expired_hold {
                        owner.held.remove(held);
                        owner.notes.push(format!("{} was released automatically at the {HOLD_MS_MAX} ms hold limit.", held_name(held)));
                    }
                    (now >= owner.lease_until, Some(owner.input.clone()))
                }
                None => (false, None),
            }
        };
        if let Some(input) = input.as_ref().filter(|_| !expired_hold.is_empty()) {
            release_held(input, expired_hold.iter());
        }
        if lease_expired {
            self.end_ownership_if("The desktop lease expired.", true, |owner| Instant::now() >= owner.lease_until);
        }
        self.poll_recording();
        let backend = self.backend.as_ref()?;
        self.keep_glow(backend);
        if !check_readiness {
            return None;
        }
        let readiness = backend.readiness();
        *self.known.lock().expect("readiness lock") = Some(readiness.clone());
        let mut inner = self.inner.lock().expect("desktop lock");
        // A desktop that stays ready can still change what it takes, such as input.
        let report = (readiness.ready, readiness.reason.clone().filter(|_| readiness.ready));
        let changed = inner.last_reported.as_ref() != Some(&report);
        inner.last_reported = Some(report);
        drop(inner);
        if !readiness.ready {
            self.end_ownership(readiness.reason.as_deref().unwrap_or("The desktop became unavailable."), true);
        }
        changed.then(|| DesktopReadiness { ready: readiness.ready, backend: Some(readiness.backend.to_string()), reason: readiness.reason })
    }

    /// Ends the glow where nothing was done for a while. A recording looks all the time.
    fn keep_glow(&self, backend: &Arc<dyn DesktopBackend>) {
        let mut inner = self.inner.lock().expect("desktop lock");
        if let Some(display) = inner.recording.as_ref().and_then(|recording| recording.display.clone()) {
            inner.glow.keep(&display, Instant::now() + GLOW_HOLD);
        }
        inner.glow.show(backend, false);
    }

    pub fn start_recording(&self, params: &RecordingStartParams, binding: Binding<'_>) -> Result<String, CallError> {
        let backend = self.backend()?;
        if params.seconds < 1 || i64::from(params.seconds) > RECORDING_SECONDS_MAX {
            return Err(invalid(format!("seconds must be 1 to {RECORDING_SECONDS_MAX}.")));
        }
        if params.fps < 1 || i64::from(params.fps) > RECORDING_FPS_MAX {
            return Err(invalid(format!("fps must be 1 to {RECORDING_FPS_MAX}.")));
        }
        if params.byte_cap < 1 || params.byte_cap > RECORDING_BYTES_MAX {
            return Err(invalid(format!("byte_cap must be 1 to {RECORDING_BYTES_MAX}.")));
        }
        let max_width = params.max_width.unwrap_or(RECORDING_WIDTH_MAX as i32);
        let max_height = params.max_height.unwrap_or(RECORDING_HEIGHT_MAX as i32);
        if max_width < 1 || i64::from(max_width) > RECORDING_WIDTH_MAX || max_height < 1 || i64::from(max_height) > RECORDING_HEIGHT_MAX {
            return Err(invalid(format!("Recording bounds are at most {RECORDING_WIDTH_MAX}x{RECORDING_HEIGHT_MAX}.")));
        }
        let crop = crop_of(params.crop_x, params.crop_y, params.crop_width, params.crop_height)?;
        let mut inner = self.inner.lock().expect("desktop lock");
        let owner_id = Self::check_owner(&mut inner, &params.desktop_session_id, binding)?.id.clone();
        if inner.recording.is_some() {
            return Err(CallError::temporary(codes::RECORDING_BUSY, "A recording is already running."));
        }
        let reservation = self.artifacts.reserve(params.byte_cap as u64)?;
        let output = self.artifacts.temp_path("mp4");
        let session = backend
            .start_recording(RecordingRequest {
                region: CaptureRegion { display_id: params.display_id.clone(), crop },
                max_duration: Duration::from_secs(params.seconds as u64),
                fps: params.fps as u32,
                max_width: max_width as u32,
                max_height: max_height as u32,
                byte_cap: params.byte_cap as u64,
                output: output.clone(),
            })
            .map_err(|e| {
                let error = CallError::from(e);
                CallError { code: if error.code == codes::CAPABILITY_MISSING || error.code == codes::PERMISSION_REQUIRED { error.code } else { codes::RECORDING_FAILED }, ..error }
            })?;
        let id = uuid::Uuid::new_v4().to_string();
        let display = params.display_id.clone().or_else(|| primary_display(backend));
        inner.recording = Some(ActiveRecording { id: id.clone(), owner_id, display, started_at: now_rfc3339(), session: Some(session), output, reservation: Some(reservation) });
        Ok(id)
    }

    fn poll_recording(&self) {
        let finished = {
            let mut inner = self.inner.lock().expect("desktop lock");
            let outcome = inner.recording.as_mut().and_then(|r| r.session.as_mut().and_then(|s| s.poll()));
            outcome.and_then(|outcome| {
                let recording = inner.recording.take()?;
                inner.concluding.push(Concluding { id: recording.id.clone(), stopping: false });
                Some((recording, outcome))
            })
        };
        if let Some((recording, outcome)) = finished {
            self.conclude_recording(recording, outcome);
        }
    }

    fn finish_recording(&self, mut recording: ActiveRecording, deadline: Duration) {
        let outcome = match recording.session.as_mut() {
            Some(session) => session.stop(deadline),
            None => RecordingOutcome { state: "failed", bytes: 0, seconds: 0.0, width: 0, height: 0, mime_type: "", reason: Some("The recording ended unexpectedly.".into()) },
        };
        self.conclude_recording(recording, outcome);
    }

    fn conclude_recording(&self, mut recording: ActiveRecording, outcome: RecordingOutcome) {
        let reservation = recording.reservation.take();
        let mut artifact = None;
        let mut reason = outcome.reason.clone();
        let usable = outcome.state != "failed" && recording.output.is_file();
        match (usable, reservation) {
            (true, Some(reservation)) => {
                let complete = outcome.state == "complete" || outcome.state == "capped";
                match self.artifacts.adopt_file(&recording.output, outcome.mime_type, ArtifactKind::Recording, complete, harness_companion_trust::now_unix(), reservation) {
                    Ok(meta) => artifact = Some(meta),
                    Err(error) => reason = Some(error.message),
                }
            }
            _ => {
                let _ = std::fs::remove_file(&recording.output);
            }
        }
        let state = if artifact.is_some() || outcome.state == "failed" { outcome.state } else { "failed" };
        let result = RecordingResult {
            recording_id: recording.id,
            state: state.to_string(),
            artifact_id: artifact.as_ref().map(|m| m.id.clone()),
            size: artifact.as_ref().map(|m| m.size as i64).unwrap_or(outcome.bytes as i64),
            seconds: outcome.seconds,
            width: outcome.width as i32,
            height: outcome.height as i32,
            mime_type: artifact.as_ref().map(|m| m.mime_type.clone()),
            sha256: artifact.as_ref().map(|m| m.sha256.clone()),
            reason,
        };
        let mut inner = self.inner.lock().expect("desktop lock");
        inner.concluding.retain(|recording| recording.id != result.recording_id);
        inner.finished.push_back(result);
        if inner.finished.len() > MAX_RECORDINGS {
            inner.finished.pop_front();
        }
        self.concluded.notify_all();
    }

    pub fn inspect_recording(&self, recording_id: &str) -> Result<RecordingResult, CallError> {
        let inner = self.inner.lock().expect("desktop lock");
        if inner.recording.as_ref().is_some_and(|r| r.id == recording_id) || inner.concluding.iter().any(|r| r.id == recording_id) {
            return Ok(RecordingResult { recording_id: recording_id.to_string(), state: "recording".into(), artifact_id: None, size: 0, seconds: 0.0, width: 0, height: 0, mime_type: None, sha256: None, reason: None });
        }
        inner.finished.iter().find(|r| r.recording_id == recording_id).cloned().ok_or_else(|| CallError::new(codes::ARTIFACT_UNKNOWN, "No such recording."))
    }

    /// Stops and finalizes, or waits for the end already under way: a recording often reaches its own end just as it
    /// is stopped. Blocks up to the graceful deadline and the file's storing; callers are off the network loop.
    pub fn stop_recording(&self, recording_id: &str) -> Result<RecordingResult, CallError> {
        let recording = {
            let mut inner = self.inner.lock().expect("desktop lock");
            if inner.recording.as_ref().is_some_and(|r| r.id == recording_id) {
                inner.concluding.push(Concluding { id: recording_id.to_string(), stopping: true });
                inner.recording.take()
            } else {
                None
            }
        };
        match recording {
            Some(recording) => self.finish_recording(recording, Duration::from_secs(CANCEL_GRACE_SECONDS as u64)),
            None => {
                let inner = self.inner.lock().expect("desktop lock");
                let _ = self.concluded.wait_timeout_while(inner, CONCLUDE_WAIT, |inner| inner.concluding.iter().any(|r| r.id == recording_id)).expect("desktop lock");
            }
        }
        self.inspect_recording(recording_id)
    }
}

/// The display that is used when a call names none.
fn primary_display(backend: &Arc<dyn DesktopBackend>) -> Option<String> {
    let displays = backend.layout().ok()?.displays;
    displays.iter().find(|display| display.primary).or(displays.first()).map(|display| display.id.clone())
}

fn lease_deadline() -> Instant {
    Instant::now() + Duration::from_secs(DESKTOP_LEASE_SECONDS as u64)
}

fn check_generation(backend: &Arc<dyn DesktopBackend>, frame: &FrameMap, completed: usize) -> Result<(), CallError> {
    let layout = backend.layout()?;
    if layout.generation != frame.generation {
        let error = CallError::new(codes::DISPLAY_CHANGED, "The display layout changed after the referenced capture. Take a new screenshot.");
        return Err(if completed > 0 { error.executed() } else { error });
    }
    Ok(())
}

fn input_failed(error: DesktopError) -> CallError {
    let DesktopError::Failed { code, message } = error;
    CallError::new(if code == codes::PERMISSION_REQUIRED || code == codes::NO_INTERACTIVE_DESKTOP || code == codes::CAPABILITY_MISSING { code } else { codes::INPUT_FAILED }, message)
}

fn held_name(held: &HeldInput) -> String {
    match held {
        HeldInput::Key(name) => format!("Key {name}"),
        HeldInput::Button(ButtonName(name)) => format!("The {name} button"),
    }
}

fn release_held<'a>(input: &Mutex<Box<dyn Input>>, held: impl Iterator<Item = &'a HeldInput>) {
    let mut input = input.lock().expect("input lock");
    for item in held {
        // Keep going: one failed release must not strand the others.
        let _ = match item {
            HeldInput::Key(name) => input.key(name, false),
            HeldInput::Button(ButtonName("right")) => input.button(Button::Right, false),
            HeldInput::Button(ButtonName("middle")) => input.button(Button::Middle, false),
            HeldInput::Button(_) => input.button(Button::Left, false),
        };
    }
}

/// True if either token fired during the sleep.
fn wait_either(call: &CancelToken, owner: &CancelToken, duration: Duration) -> bool {
    const SLICE: Duration = Duration::from_millis(50);
    let deadline = Instant::now() + duration;
    loop {
        if call.is_cancelled() || owner.is_cancelled() {
            return true;
        }
        let Some(remaining) = deadline.checked_duration_since(Instant::now()).filter(|d| !d.is_zero()) else { return false };
        if call.wait(remaining.min(SLICE)) {
            return true;
        }
    }
}

impl CallError {
    fn executed_if(self, condition: bool) -> Self {
        if condition { self.executed() } else { self }
    }
}

fn partial_failure(mut error: CallError, completed: usize, index: usize, notes: &mut Vec<String>, more: Vec<String>) -> CallError {
    notes.extend(more);
    let body: ErrorBody = error.body();
    let result = PerformResult { completed: completed as i32, failed_index: Some(index as i32), error: Some(body), notes: std::mem::take(notes), capture: None };
    error.partial = serde_json::to_value(result).ok();
    error
}

#[cfg(test)]
mod tests {
    use super::*;

    fn frame(width: u32, height: u32, source_width: u32, source_height: u32, origin: (i32, i32)) -> FrameMap {
        FrameMap { frame_id: "f".into(), display_id: "d".into(), generation: 1, origin_x: origin.0, origin_y: origin.1, source_width, source_height, width, height }
    }

    /// A backend waiting for a person's permission, as Wayland is before its first grant, or for its portal to work.
    struct AwaitingPermission(std::sync::atomic::AtomicUsize, &'static str, Mutex<Vec<Vec<String>>>);

    impl AwaitingPermission {
        fn new(code: &'static str) -> Self {
            Self(std::sync::atomic::AtomicUsize::new(0), code, Mutex::default())
        }
    }

    impl DesktopBackend for AwaitingPermission {
        fn readiness(&self) -> harness_companion_desktop::Readiness {
            harness_companion_desktop::Readiness { ready: false, backend: "test", reason: Some("waiting".into()), code: Some(self.1) }
        }
        fn layout(&self) -> Result<harness_companion_desktop::Layout, harness_companion_desktop::DesktopError> {
            self.0.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
            Err(harness_companion_desktop::DesktopError::Failed { code: self.1, message: "waiting".into() })
        }
        fn capture(&self, _region: &harness_companion_desktop::CaptureRegion) -> Result<harness_companion_desktop::RawFrame, harness_companion_desktop::DesktopError> {
            unreachable!("nothing is captured before permission")
        }
        fn input_at_rate(&self, _rate: u32) -> Result<Box<dyn harness_companion_desktop::Input>, harness_companion_desktop::DesktopError> {
            unreachable!("no input before permission")
        }
        fn key_names(&self) -> &'static [&'static str] {
            &[]
        }
        fn scroll_units(&self) -> &'static [harness_companion_desktop::ScrollUnit] {
            &[]
        }
        fn typing_rate_per_second(&self) -> u32 {
            100
        }
        fn start_recording(&self, _request: harness_companion_desktop::RecordingRequest) -> Result<Box<dyn harness_companion_desktop::RecordingSession>, harness_companion_desktop::DesktopError> {
            unreachable!("no recording before permission")
        }
        fn show_glow(&self, displays: &[String]) {
            self.2.lock().unwrap().push(displays.to_vec());
        }
    }

    #[test]
    fn a79_the_first_desktop_use_asks_for_permission() {
        // Also after the portal itself failed, or one failure would last until the next sign-in.
        for code in [codes::PERMISSION_REQUIRED, codes::NO_INTERACTIVE_DESKTOP] {
            let dir = std::env::temp_dir().join(format!("harness-desktop-{}", uuid::Uuid::new_v4()));
            let backend = Arc::new(AwaitingPermission::new(code));
            let manager = DesktopManager::new(Ok(backend.clone()), ArtifactStore::open(&dir).unwrap(), Arc::new(|_| {}));
            let refused = manager.acquire(Binding { session_id: "s", run_id: Some("r") }, None, &CancelToken::default()).expect_err("no desktop until permission");
            assert_eq!(refused.code, code);
            assert_eq!(backend.0.load(std::sync::atomic::Ordering::SeqCst), 1, "reading the layout is what raises the dialog");
            let _ = std::fs::remove_dir_all(&dir);
        }
    }

    #[test]
    fn each_display_glows_until_a_while_after_its_own_last_use() {
        let dir = std::env::temp_dir().join(format!("harness-desktop-{}", uuid::Uuid::new_v4()));
        let backend = Arc::new(AwaitingPermission::new(codes::PERMISSION_REQUIRED));
        let manager = DesktopManager::new(Ok(backend.clone()), ArtifactStore::open(&dir).unwrap(), Arc::new(|_| {}));
        let now = Instant::now();
        manager.inner.lock().unwrap().glow.keep("left", now + GLOW_HOLD);
        manager.inner.lock().unwrap().glow.keep("right", now + GLOW_HOLD);
        manager.tick(false);
        manager.tick(false);
        assert_eq!(*backend.2.lock().unwrap(), [["left", "right"]], "told once while nothing changes");
        manager.inner.lock().unwrap().glow.keep("left", now);
        manager.tick(false);
        assert_eq!(backend.2.lock().unwrap().last().unwrap(), &["right"]);
        manager.inner.lock().unwrap().glow.keep("right", now);
        manager.tick(false);
        manager.tick(false);
        assert_eq!(backend.2.lock().unwrap()[2..], [[""; 0]]);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_recording_stopped_as_it_ends_answers_with_how_it_ended() {
        let dir = std::env::temp_dir().join(format!("harness-desktop-{}", uuid::Uuid::new_v4()));
        let backend = Arc::new(AwaitingPermission::new(codes::PERMISSION_REQUIRED));
        let manager = DesktopManager::new(Ok(backend), ArtifactStore::open(&dir).unwrap(), Arc::new(|_| {}));
        // As `poll_recording` leaves it while the finished file is stored off the lock.
        manager.inner.lock().unwrap().concluding.push(Concluding { id: "r".into(), stopping: false });
        assert_eq!(manager.inspect_recording("r").unwrap().state, "recording");
        std::thread::scope(|scope| {
            let stopped = scope.spawn(|| manager.stop_recording("r"));
            std::thread::sleep(Duration::from_millis(100));
            assert!(!stopped.is_finished());
            let recording = ActiveRecording { id: "r".into(), owner_id: "o".into(), display: None, started_at: now_rfc3339(), session: None, output: dir.join("none"), reservation: None };
            manager.conclude_recording(recording, RecordingOutcome { state: "failed", bytes: 0, seconds: 0.0, width: 0, height: 0, mime_type: "", reason: Some("gone".into()) });
            assert_eq!(stopped.join().unwrap().unwrap().reason.as_deref(), Some("gone"));
        });
        assert_eq!(manager.stop_recording("other").unwrap_err().code, codes::ARTIFACT_UNKNOWN);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a28_mapping_handles_negative_origins_downscale_and_pixel_centers() {
        // A secondary display left of and above the primary, shown at half size.
        let map = frame(960, 540, 1920, 1080, (-1920, -1080));
        assert_eq!(map.to_os(0, 0).unwrap(), (-1920 + 1, -1080 + 1));
        assert_eq!(map.to_os(959, 539).unwrap(), (-1920 + 1919, -1080 + 1079));
        assert_eq!(map.to_os(480, 270).unwrap(), (-1920 + 961, -1080 + 541));
        // Identity at full size, with a crop origin.
        let identity = frame(100, 50, 100, 50, (300, 400));
        assert_eq!(identity.to_os(0, 0).unwrap(), (300, 400));
        assert_eq!(identity.to_os(99, 49).unwrap(), (399, 449));
        // A non-integer ratio stays inside the source region.
        let scaled = frame(1000, 777, 3840, 2160, (0, 0));
        let (x, y) = scaled.to_os(999, 776).unwrap();
        assert!(x < 3840 && y < 2160);
    }

    #[test]
    fn coordinates_are_never_clamped() {
        let map = frame(100, 50, 100, 50, (0, 0));
        for (x, y) in [(100, 0), (0, 50), (-1, 0), (0, -1)] {
            assert_eq!(map.to_os(x, y).unwrap_err().code, codes::COORDINATES_INVALID);
        }
    }

    #[test]
    fn fitting_keeps_aspect_and_never_upscales() {
        assert_eq!(fit_within(1920, 1080, Some(960), Some(960)), (960, 540));
        assert_eq!(fit_within(1920, 1080, None, Some(540)), (960, 540));
        assert_eq!(fit_within(800, 600, Some(1600), Some(1200)), (800, 600));
        assert_eq!(fit_within(800, 600, None, None), (800, 600));
    }

    #[test]
    fn downscaling_averages_area_and_png_round_trips() {
        let pixels = [10u8, 20, 30, 255, 30, 40, 50, 255, 50, 60, 70, 255, 70, 80, 90, 255];
        let out = downscale_rgba(&pixels, 2, 2, 1, 1);
        assert_eq!(out, vec![40, 50, 60, 255]);
        let png_bytes = encode_png(&pixels, 2, 2).unwrap();
        let decoder = png::Decoder::new(std::io::Cursor::new(&png_bytes));
        let mut reader = decoder.read_info().unwrap();
        let mut decoded = vec![0u8; reader.output_buffer_size().unwrap()];
        reader.next_frame(&mut decoded).unwrap();
        assert_eq!(decoded, pixels);
    }

    fn action(op: &str) -> Action {
        Action { op: op.into(), x: None, y: None, button: None, count: None, modifiers: None, path: None, duration_ms: None, dx: None, dy: None, unit: None, text: None, method: None, keys: None }
    }

    fn caps() -> BatchCaps<'static> {
        BatchCaps { key_names: &["ENTER", "CTRL", "A"], scroll_units: &[ScrollUnit::WheelTicks], typing_rate_per_second: 100, paste_allowance_ms: 1000 }
    }

    fn fifteen() -> Duration {
        Duration::from_secs(15)
    }

    #[test]
    fn batch_rejects_bad_shapes_before_anything_runs() {
        let f = frame(100, 100, 100, 100, (0, 0));
        let check = |a: Action, code: &str| {
            assert_eq!(validate_batch(std::slice::from_ref(&a), Some(&f), &caps(), fifteen()).unwrap_err().code, code, "{a:?}");
        };
        check(Action { x: Some(100), y: Some(0), ..action("click") }, codes::COORDINATES_INVALID);
        check(action("click"), codes::INVALID_PARAMS);
        // X11 sends a tick as its own events, under the input lock, with nothing to stop it part-way.
        check(Action { unit: Some("wheel_ticks".into()), dy: Some(SCROLL_TICKS_MAX as i32 + 1), ..action("scroll") }, codes::INVALID_PARAMS);
        check(Action { unit: Some("wheel_ticks".into()), dx: Some(i32::MIN), ..action("scroll") }, codes::INVALID_PARAMS);
        check(Action { x: Some(1), y: Some(1), count: Some(4), ..action("click") }, codes::INVALID_PARAMS);
        check(Action { x: Some(1), y: Some(1), button: Some("back".into()), ..action("click") }, codes::INVALID_PARAMS);
        check(Action { keys: Some(vec!["NOPE".into()]), ..action("key_chord") }, codes::INVALID_PARAMS);
        check(Action { keys: Some(vec![]), ..action("key_down") }, codes::INVALID_PARAMS);
        check(Action { duration_ms: Some(30_001), ..action("wait") }, codes::INVALID_PARAMS);
        check(Action { duration_ms: Some(10_001), keys: Some(vec!["A".into()]), ..action("hold") }, codes::INVALID_PARAMS);
        check(Action { dy: Some(1), unit: Some("pixels".into()), ..action("scroll") }, codes::INVALID_PARAMS);
        check(action("teleport"), codes::INVALID_PARAMS);
        let drag = Action { path: Some(vec![harness_companion_protocol::Point { x: 1, y: 1 }]), duration_ms: Some(1), ..action("drag") };
        check(drag, codes::INVALID_PARAMS);
        // Coordinates without a frame.
        let error = validate_batch(&[Action { x: Some(1), y: Some(1), ..action("move") }], None, &caps(), fifteen()).unwrap_err();
        assert_eq!(error.code, codes::FRAME_UNKNOWN);
        // Too many actions.
        let many = vec![action("nope"); DESKTOP_BATCH_ACTIONS as usize + 1];
        assert_eq!(validate_batch(&many, None, &caps(), fifteen()).unwrap_err().code, codes::INVALID_PARAMS);
    }

    /// A backend whose paste can wait longer must not let a batch of them outlast the call.
    #[test]
    fn a_batch_of_pastes_is_measured_by_what_a_paste_can_take_on_this_backend() {
        let paste = Action { text: Some("x".into()), method: Some("paste".into()), ..action("text") };
        let actions = vec![paste; 10];
        let slow = BatchCaps { key_names: &["ENTER"], scroll_units: &[ScrollUnit::WheelTicks], typing_rate_per_second: 100, paste_allowance_ms: 6000 };
        assert!(validate_batch(&actions, None, &slow, Duration::from_secs(120)).is_ok());
        assert!(validate_batch(&actions, None, &slow, Duration::from_secs(30)).is_err());
        assert!(validate_batch(&actions, None, &caps(), Duration::from_secs(30)).is_ok(), "ten seconds at one second each");
    }
    #[test]
    fn a70_total_duration_and_text_limits_are_prevalidated() {
        let wait = Action { duration_ms: Some(10_000), ..action("wait") };
        assert!(validate_batch(std::slice::from_ref(&wait), None, &caps(), fifteen()).is_ok());
        let error = validate_batch(&[wait.clone(), wait], None, &caps(), fifteen()).unwrap_err();
        assert!(error.message.contains("ms"), "{}", error.message);

        // Typing at 100 keys per second: 2,000 characters need 20 seconds.
        let typed = Action { text: Some("x".repeat(2000)), method: Some("type".into()), ..action("text") };
        assert!(validate_batch(std::slice::from_ref(&typed), None, &caps(), fifteen()).is_err(), "type refused if it cannot finish in time");
        assert!(validate_batch(&[typed], None, &caps(), Duration::from_secs(30)).is_ok());

        // `auto` types small text and pastes above the threshold.
        let small = Action { text: Some("hi".into()), ..action("text") };
        assert!(matches!(validate_batch(&[small], None, &caps(), fifteen()).unwrap()[0], Step::TypeText(_)));
        let large = Action { text: Some("x".repeat(TEXT_TYPE_THRESHOLD_BYTES as usize + 1)), ..action("text") };
        assert!(matches!(validate_batch(&[large], None, &caps(), fifteen()).unwrap()[0], Step::PasteText(_)));

        // Multi-byte text counts bytes; over the batch limit fails with the limit named.
        let over = Action { text: Some("é".repeat(DESKTOP_TEXT_BYTES as usize / 2 + 1)), method: Some("paste".into()), ..action("text") };
        let error = validate_batch(&[over], None, &caps(), fifteen()).unwrap_err();
        assert_eq!(error.code, codes::REQUEST_TOO_LARGE);
        assert!(error.message.contains(&DESKTOP_TEXT_BYTES.to_string()));

        // "CTRL+A" in text is literal: it stays text.
        let literal = Action { text: Some("CTRL+A".into()), ..action("text") };
        assert_eq!(validate_batch(&[literal], None, &caps(), fifteen()).unwrap()[0], Step::TypeText("CTRL+A".into()));
    }
}
