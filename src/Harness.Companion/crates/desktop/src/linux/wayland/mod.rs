//! Wayland through `xdg-desktop-portal`: one combined RemoteDesktop and ScreenCast session with the
//! Clipboard portal attached, PipeWire for frames. Nothing else can reach a Wayland desktop, so a
//! person must approve the first use; the restore token then avoids the dialog until the desktop
//! revokes it. A token is only ever a request: the portal may still ask again, and the state stays
//! `permission_required` until a session actually starts.
mod input;
pub(crate) mod pipewire_thread;
mod portal;

use super::lock::LockWatch;
use crate::recording::{self, FrameSource};
use crate::{CaptureRegion, DesktopBackend, DesktopError, DisplayInfo, Input, Layout, RawFrame, Readiness, RecordingRequest, RecordingSession, ScrollUnit};
use harness_companion_protocol::errors;
use pipewire_thread::FrameStore;
use portal::Command;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const BACKEND: &str = "wayland";
/// How long after a refusal or a failure a new use may ask again, so a looping caller cannot keep
/// putting a dialog in front of them.
const REQUEST_COOLDOWN: Duration = Duration::from_secs(60);
/// Longest a capture waits for the first frame of a just-started stream.
const FIRST_FRAME_WAIT: Duration = Duration::from_secs(2);
/// Measured against real clients; see `crates/desktop/INPUT-RATES.md`.
pub(crate) const TYPING_RATE: u32 = 200;

/// One monitor of the granted session.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct PortalStream {
    pub node_id: u32,
    pub id: String,
    pub x: i32,
    pub y: i32,
    /// Size in the input coordinates the portal uses; `None` when the portal does not say.
    pub logical: Option<(u32, u32)>,
}

pub(crate) enum Status {
    NotRequested,
    /// A session request is in flight; the person may be looking at the dialog.
    Pending,
    Granted(Vec<PortalStream>),
    Denied { at: Instant, reason: String },
    /// The portal itself is missing or broken, which no approval can fix. It may still be starting, as at sign-in.
    Unavailable { at: Instant, reason: String },
}

pub(crate) struct State {
    pub status: Status,
    pub generation: u64,
    /// Whether the granted session includes the clipboard.
    pub clipboard_enabled: bool,
}

/// Which parts of the portal a session uses.
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum SessionKind {
    /// The product: capture, input and clipboard together.
    Full,
    /// Input and clipboard only, for verifying those on a compositor that cannot stream, such as a
    /// software-rendered virtual KWin. A session like this has no display, so no pointer motion.
    InputOnly,
}

pub(crate) struct Shared {
    pub state: Mutex<State>,
    pub commands: async_channel::Sender<Command>,
    pub frames: Arc<FrameStore>,
    pub lock: LockWatch,
    pub token_path: PathBuf,
    pub kind: SessionKind,
}

pub struct WaylandBackend {
    shared: Arc<Shared>,
}

impl WaylandBackend {
    /// Starts the portal thread. With a stored token the session is restored at once, which is the
    /// one request that needs no person; otherwise nothing is asked until the first desktop use.
    pub fn open() -> Result<Self, DesktopError> {
        Self::open_with_token_file(&default_token_path()?)
    }

    pub fn open_with_token_file(token_path: &Path) -> Result<Self, DesktopError> {
        Self::open_with(token_path, SessionKind::Full)
    }

    pub fn open_with(token_path: &Path, kind: SessionKind) -> Result<Self, DesktopError> {
        let (commands, receiver) = async_channel::unbounded();
        let shared = Arc::new(Shared {
            state: Mutex::new(State { status: Status::NotRequested, generation: 1, clipboard_enabled: false }),
            commands,
            frames: FrameStore::new(),
            lock: LockWatch::start(),
            token_path: token_path.to_owned(),
            kind,
        });
        let actor = shared.clone();
        std::thread::Builder::new()
            .name("wayland-portal".into())
            .spawn(move || portal::run(&actor, &receiver))
            .map_err(|error| DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: format!("cannot start the portal thread: {error}") })?;
        if token_path.exists() {
            shared.request_session();
        }
        Ok(Self { shared })
    }

    /// Asks for the desktop now, showing the dialog if needed, regardless of the cooldown. The result
    /// arrives in `readiness`.
    pub fn request_permission_now(&self) {
        self.shared.request_session_forced();
    }
}

impl Drop for WaylandBackend {
    /// The portal thread holds the shared state, so it has to be told: without this the portal session,
    /// its streams and its clipboard would outlive the backend.
    fn drop(&mut self) {
        let _ = self.shared.commands.try_send(Command::Shutdown);
    }
}

fn default_token_path() -> Result<PathBuf, DesktopError> {
    let state = std::env::var_os("XDG_STATE_HOME")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
        .or_else(|| std::env::var_os("HOME").map(|home| PathBuf::from(home).join(".local/state")))
        .ok_or_else(|| DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "neither XDG_STATE_HOME nor HOME is set".into() })?;
    Ok(state.join("harness-companion/wayland-portal-token"))
}

impl Shared {
    fn permission_error(&self) -> DesktopError {
        let state = self.state.lock().unwrap();
        let readiness = readiness_of(&state);
        DesktopError::Failed {
            code: readiness.code.unwrap_or(errors::PERMISSION_REQUIRED),
            message: readiness.reason.unwrap_or_else(|| "the desktop session is not granted".into()),
        }
    }

    /// Starts a request if none is running and none was refused recently.
    pub fn request_session(&self) {
        let mut state = self.state.lock().unwrap();
        let start = match &state.status {
            Status::NotRequested => true,
            Status::Denied { at, .. } | Status::Unavailable { at, .. } => at.elapsed() >= REQUEST_COOLDOWN,
            Status::Pending | Status::Granted(_) => false,
        };
        if start {
            state.status = Status::Pending;
            drop(state);
            let _ = self.commands.try_send(Command::StartSession);
        }
    }

    fn request_session_forced(&self) {
        let mut state = self.state.lock().unwrap();
        if matches!(state.status, Status::Pending | Status::Granted(_)) {
            return;
        }
        state.status = Status::Pending;
        drop(state);
        let _ = self.commands.try_send(Command::StartSession);
    }

    /// The streams of the granted session. Without one, a request starts and the caller gets the
    /// `permission_required` it reports.
    pub fn granted_streams(&self) -> Result<Vec<PortalStream>, DesktopError> {
        if self.lock.is_locked() {
            return Err(DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: "the session is locked".into() });
        }
        if let Status::Granted(streams) = &self.state.lock().unwrap().status {
            return Ok(streams.clone());
        }
        self.request_session();
        Err(self.permission_error())
    }

    pub fn display_info(&self, stream: &PortalStream) -> DisplayInfo {
        let negotiated = self.frames.negotiated_size(stream.node_id);
        let (width, height) = stream.logical.or(negotiated).unwrap_or((0, 0));
        let scale = match (negotiated, width) {
            (Some((frame_width, _)), width) if width > 0 => f64::from(frame_width) / f64::from(width),
            _ => 1.0,
        };
        DisplayInfo { id: stream.id.clone(), x: stream.x, y: stream.y, width, height, scale, rotation: 0, primary: false }
    }

    fn current_layout(&self, streams: &[PortalStream]) -> Layout {
        let mut displays: Vec<DisplayInfo> = streams.iter().map(|stream| self.display_info(stream)).collect();
        let primary = displays.iter().position(|display| (display.x, display.y) == (0, 0)).unwrap_or(0);
        if let Some(display) = displays.get_mut(primary) {
            display.primary = true;
        }
        Layout { displays, generation: self.state.lock().unwrap().generation + self.frames.size_changes() }
    }
}

fn readiness_of(state: &State) -> Readiness {
    let not_ready = |code, reason: String| Readiness { ready: false, backend: BACKEND, reason: Some(reason), code: Some(code) };
    match &state.status {
        Status::Granted(_) => Readiness { ready: true, backend: BACKEND, reason: None, code: None },
        Status::NotRequested => not_ready(errors::PERMISSION_REQUIRED, "Desktop access needs approval: the first desktop use shows the system's permission dialog.".into()),
        Status::Pending => not_ready(errors::PERMISSION_REQUIRED, "Waiting for approval in the system's desktop-sharing dialog.".into()),
        Status::Denied { reason, .. } => not_ready(errors::PERMISSION_REQUIRED, format!("Desktop access was not granted: {reason}")),
        Status::Unavailable { reason, .. } => not_ready(errors::NO_INTERACTIVE_DESKTOP, reason.clone()),
    }
}

impl FrameSource for Shared {
    fn grab(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        let streams = self.granted_streams()?;
        let layout = self.current_layout(&streams);
        let display = crate::select_display(&layout, region.display_id.as_deref())?;
        let stream = streams.iter().find(|stream| stream.id == display.id).expect("the layout came from these streams");
        let (x, y, width, height) = crate::crop_rect(display, region.crop)?;
        let frame = self.frames.latest(stream.node_id, FIRST_FRAME_WAIT).ok_or_else(|| DesktopError::Failed {
            code: errors::NO_INTERACTIVE_DESKTOP,
            message: format!("the portal stream for display {} has delivered no frame; PipeWire may have nothing linking it", display.id),
        })?;
        let rgba = frame.to_rgba_in_units((display.width, display.height), (x - display.x, y - display.y, width, height));
        Ok(RawFrame { width, height, rgba, display_id: display.id.clone(), origin_x: x, origin_y: y, generation: layout.generation })
    }
}

impl DesktopBackend for WaylandBackend {
    fn readiness(&self) -> Readiness {
        if self.shared.lock.is_locked() {
            return Readiness { ready: false, backend: BACKEND, reason: Some("the session is locked".into()), code: Some(errors::NO_INTERACTIVE_DESKTOP) };
        }
        let readiness = readiness_of(&self.shared.state.lock().unwrap());
        Readiness { reason: readiness.reason.or_else(|| self.shared.lock.note()), ..readiness }
    }

    fn layout(&self) -> Result<Layout, DesktopError> {
        let streams = self.shared.granted_streams()?;
        Ok(self.shared.current_layout(&streams))
    }

    fn capture(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        self.shared.grab(region)
    }

    fn input_at_rate(&self, rate: u32) -> Result<Box<dyn Input>, DesktopError> {
        self.shared.granted_streams()?;
        Ok(Box::new(input::WaylandInput::new(self.shared.clone(), rate)))
    }

    fn key_names(&self) -> &'static [&'static str] {
        crate::keys::NAMES
    }

    fn scroll_units(&self) -> &'static [ScrollUnit] {
        &[ScrollUnit::WheelTicks, ScrollUnit::Pixels]
    }

    fn typing_rate_per_second(&self) -> u32 {
        TYPING_RATE
    }

    fn start_recording(&self, request: RecordingRequest) -> Result<Box<dyn RecordingSession>, DesktopError> {
        recording::start(self.shared.clone(), request)
    }

    fn request_permission(&self) {
        self.request_permission_now();
    }
}