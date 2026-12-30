//! Native screen capture, input and recording behind one interface (spec sections 14 and 16.1).
//! Ownership, frame bookkeeping, batch validation and journaling live in the app crate; this crate
//! performs the operations and reports what actually happened.
use std::time::Duration;

#[cfg(any(target_os = "linux", windows))]
mod glow;
mod keys;
#[cfg(target_os = "linux")]
pub mod linux;
mod recording;
#[cfg(any(windows, test))]
pub mod windows_backend;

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
    /// Why not ready, phrased for a person, for example a missing portal grant or a locked session. With a ready
    /// desktop, what it cannot do or tell.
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

/// Whether the desktop takes mouse and keyboard input from this program.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InputAccess {
    /// Wherever the desktop is ready.
    Full,
    /// The desktop has no permission for it, so a person at this device decides, with the direct control switch.
    Direct { on: bool },
    /// Not at all: only screenshots and recordings work.
    None,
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
    fn input(&self) -> Result<Box<dyn Input>, DesktopError> {
        self.input_at_rate(self.typing_rate_per_second())
    }
    /// An `Input` that types at `rate` characters per second instead of the measured rate, for
    /// measuring what real clients keep up with.
    fn input_at_rate(&self, rate: u32) -> Result<Box<dyn Input>, DesktopError>;
    fn key_names(&self) -> &'static [&'static str];
    fn scroll_units(&self) -> &'static [ScrollUnit];
    /// Keystrokes per second to assume when prevalidating a typed-text duration.
    fn typing_rate_per_second(&self) -> u32;
    /// The longest one paste can take, for prevalidating a batch (spec 14.3).
    fn paste_allowance_ms(&self) -> u64 {
        1000
    }
    /// Starts a bounded recording. Frames are acquired and encoded off the caller's thread.
    fn start_recording(&self, request: RecordingRequest) -> Result<Box<dyn RecordingSession>, DesktopError>;
    /// Asks the desktop for access now, for a person's explicit action in Settings. Only backends
    /// that have a permission dialog do anything; the answer arrives in `readiness`.
    fn request_permission(&self) {}
    fn input_access(&self) -> InputAccess {
        InputAccess::Full
    }
    /// The direct control switch (`InputAccess::Direct`). It starts off; only a person at this device may turn it on.
    /// Turning it off stops input at once and lets go of everything held.
    fn set_direct_control(&self, _on: bool) {}
    /// Puts the glow on these displays, by their ids, and takes it off all others. Returns at once. It is a courtesy to
    /// the person at the screen: no use of the desktop waits for it or fails with it.
    fn show_glow(&self, _displays: &[String]) {}
    /// Waits for a glow that is fading out, for a program about to end.
    fn wait_for_glow_to_go(&self, _longest: Duration) {}
    /// Why the last glow did not show, for a person who looks into it.
    fn glow_problem(&self) -> Option<String> {
        None
    }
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

/// The display a capture refers to: the named one, or the primary.
pub(crate) fn select_display<'a>(layout: &'a Layout, id: Option<&str>) -> Result<&'a DisplayInfo, DesktopError> {
    let found = match id {
        Some(id) => layout.displays.iter().find(|display| display.id == id),
        None => layout.displays.iter().find(|display| display.primary).or(layout.displays.first()),
    };
    found.ok_or_else(|| DesktopError::Failed {
        code: harness_companion_protocol::errors::DISPLAY_CHANGED,
        message: id.map_or_else(|| "no display is active".to_owned(), |id| format!("display {id:?} is not present")),
    })
}

/// Validates a display-relative crop; never clamps. Returns virtual-desktop coordinates.
pub(crate) fn crop_rect(display: &DisplayInfo, crop: Option<(i32, i32, u32, u32)>) -> Result<(i32, i32, u32, u32), DesktopError> {
    let Some((x, y, width, height)) = crop else {
        return Ok((display.x, display.y, display.width, display.height));
    };
    let fits = x >= 0
        && y >= 0
        && width > 0
        && height > 0
        && i64::from(x) + i64::from(width) <= i64::from(display.width)
        && i64::from(y) + i64::from(height) <= i64::from(display.height);
    if !fits {
        return Err(DesktopError::Failed {
            code: harness_companion_protocol::errors::COORDINATES_INVALID,
            message: format!("crop {width}x{height}+{x}+{y} is outside display {} ({}x{})", display.id, display.width, display.height),
        });
    }
    Ok((display.x + x, display.y + y, width, height))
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

#[cfg(test)]
mod tests {
    use super::*;
    use harness_companion_protocol::errors;

    #[test]
    fn a_crop_is_display_relative_and_never_clamped() {
        let display = DisplayInfo { id: "d".into(), x: 100, y: 50, width: 800, height: 600, scale: 1.0, rotation: 0, primary: true };
        assert_eq!(crop_rect(&display, None).unwrap(), (100, 50, 800, 600));
        assert_eq!(crop_rect(&display, Some((10, 20, 30, 40))).unwrap(), (110, 70, 30, 40));
        assert_eq!(crop_rect(&display, Some((770, 560, 30, 40))).unwrap(), (870, 610, 30, 40));
        for bad in [(-1, 0, 10, 10), (0, -1, 10, 10), (0, 0, 801, 10), (0, 0, 10, 601), (795, 0, 10, 10), (0, 0, 0, 10)] {
            let error = crop_rect(&display, Some(bad)).unwrap_err();
            assert!(error.to_string().starts_with(errors::COORDINATES_INVALID), "{bad:?}");
        }
    }
}
