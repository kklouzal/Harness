//! Native screen capture, input and recording behind one interface (spec sections 14 and 16.1).
//! Ownership, frame bookkeeping, batch validation and journaling live in the app crate; this crate
//! performs the operations and reports what actually happened.
use std::time::Duration;

mod keys;
#[cfg(target_os = "linux")]
pub mod linux;
mod recording;

#[derive(Debug, thiserror::Error)]
pub enum DesktopError {
    /// `code` is a value of `harness_companion_protocol::errors`.
    #[error("{code}: {message}")]
    Failed { code: &'static str, message: String },
}

/// One display, in OS units, plus the geometry generation that changes on any layout change.
#[derive(Debug, Clone, PartialEq)]
pub struct DisplayInfo {
    pub id: String,
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub scale: f64,
    pub rotation: u32,
    pub primary: bool,
}

#[derive(Debug, Clone)]
pub struct Layout {
    pub displays: Vec<DisplayInfo>,
    pub generation: u64,
}

#[derive(Debug, Clone)]
pub struct Readiness {
    pub ready: bool,
    pub backend: &'static str,
    /// Why not ready, phrased for a person, for example a missing portal grant or a locked session.
    pub reason: Option<String>,
    /// `permission_required` or `no_interactive_desktop` when not ready.
    pub code: Option<&'static str>,
}

/// Top-left-origin RGBA8 pixels, in OS units of the captured region.
#[derive(Debug, Clone)]
pub struct RawFrame {
    pub width: u32,
    pub height: u32,
    pub rgba: Vec<u8>,
    pub display_id: String,
    /// Virtual-desktop position of the frame's top-left pixel, in OS input units.
    pub origin_x: i32,
    pub origin_y: i32,
    pub generation: u64,
}

/// What to capture. `display_id` of `None` means the primary display. `crop` is `(x, y, width,
/// height)` in OS units relative to that display's top-left; a crop outside it is
/// `coordinates_invalid`, never clamped.
#[derive(Debug, Clone, Default)]
pub struct CaptureRegion {
    pub display_id: Option<String>,
    pub crop: Option<(i32, i32, u32, u32)>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Button {
    Left,
    Right,
    Middle,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ScrollUnit {
    Pixels,
    WheelTicks,
}

/// Low-level input. Coordinates are absolute, in OS input units of the virtual desktop; mapping from
/// screenshot pixels has already happened. Implementations do not sleep beyond what injection needs.
pub trait Input: Send {
    fn move_pointer(&mut self, x: i32, y: i32) -> Result<(), DesktopError>;
    fn button(&mut self, button: Button, down: bool) -> Result<(), DesktopError>;
    fn scroll(&mut self, dx: i32, dy: i32, unit: ScrollUnit) -> Result<(), DesktopError>;
    /// `key` is a normalized name from `key_names()`.
    fn key(&mut self, key: &str, down: bool) -> Result<(), DesktopError>;
    /// Types literal text at the backend's reliable rate. Returns an error naming any character it
    /// cannot produce rather than substituting.
    fn type_text(&mut self, text: &str) -> Result<(), DesktopError>;
    /// Places text on the clipboard, sends the paste chord and restores the previous clipboard when
    /// safe. The returned string is a note for the caller if restoration did not happen.
    fn paste_text(&mut self, text: &str) -> Result<Option<String>, DesktopError>;
}

pub trait DesktopBackend: Send + Sync {
    fn readiness(&self) -> Readiness;
    fn layout(&self) -> Result<Layout, DesktopError>;
    fn capture(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError>;
    fn input(&self) -> Result<Box<dyn Input>, DesktopError>;
    fn key_names(&self) -> &'static [&'static str];
    fn scroll_units(&self) -> &'static [ScrollUnit];
    /// Keystrokes per second to assume when prevalidating a typed-text duration.
    fn typing_rate_per_second(&self) -> u32;
    /// Starts a bounded recording. Frames are acquired and encoded off the caller's thread.
    fn start_recording(&self, request: RecordingRequest) -> Result<Box<dyn RecordingSession>, DesktopError>;
}

#[derive(Debug, Clone)]
pub struct RecordingRequest {
    pub region: CaptureRegion,
    pub max_duration: Duration,
    pub fps: u32,
    pub max_width: u32,
    pub max_height: u32,
    pub byte_cap: u64,
    /// Destination for the finished MP4/Matroska/WebM file with one video stream.
    pub output: std::path::PathBuf,
}

#[derive(Debug, Clone)]
pub struct RecordingOutcome {
    /// `complete`, `capped` (stopped at the byte cap, file valid to that point), `partial` or `failed`.
    pub state: &'static str,
    pub bytes: u64,
    pub seconds: f64,
    pub width: u32,
    pub height: u32,
    pub mime_type: &'static str,
    pub reason: Option<String>,
}

pub trait RecordingSession: Send {
    /// Non-blocking: `None` while still recording.
    fn poll(&mut self) -> Option<RecordingOutcome>;
    /// Stops frame acquisition immediately, finalizes within `deadline`, then force-stops.
    fn stop(&mut self, deadline: Duration) -> RecordingOutcome;
}

/// Selects the backend from the running session: Win32 on Windows; Wayland portal or X11 on Linux.
pub fn open_backend() -> Result<Box<dyn DesktopBackend>, DesktopError> {
    #[cfg(target_os = "linux")]
    return linux::open_backend();
    #[cfg(windows)]
    return windows_backend::open_backend();
    #[allow(unreachable_code)]
    Err(DesktopError::Failed {
        code: harness_companion_protocol::errors::CAPABILITY_MISSING,
        message: "this platform has no desktop backend".into(),
    })
}
