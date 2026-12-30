//! Wayland through `xdg-desktop-portal`: one combined RemoteDesktop and ScreenCast session with the
//! Clipboard portal attached, PipeWire for frames. A person must approve the first use; the restore
//! token then avoids the dialog until the desktop revokes it. A token is only ever a request: the
//! portal may still ask again, and the state stays `permission_required` until a session actually starts.
//!
//! Where the portal has no RemoteDesktop, as on Hyprland and Sway, the session is ScreenCast alone. Input then goes
//! through the compositor (`direct`), for which nothing asks a person, so it stays off until somebody at the device
//! switches it on, and works only while the screen is shared.
mod clipboard;
mod direct;
mod direct_input;
mod gnome_keyboard;
mod input;
mod keymap;
pub(crate) mod pipewire_thread;
mod portal;

use super::lock::LockWatch;
use crate::glow::{self, Glow, Place};
use crate::recording::{self, FrameSource};
use crate::{CaptureRegion, DesktopBackend, DesktopError, DisplayInfo, Input, InputAccess, Layout, RawFrame, Readiness, RecordingRequest, RecordingSession, ScrollUnit};
use harness_companion_protocol::errors;
use direct::DirectControl;
use pipewire_thread::FrameStore;
use portal::Command;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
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
const DIRECT_CONTROL_OFF: &str = "This desktop shares its screen but has no permission for mouse and keyboard, so agents cannot use them. A person at this device can allow it with Direct control in the Harness companion's Settings. Harness cannot turn it on.";
const NO_INPUT: &str = "This desktop shares its screen but takes no mouse or keyboard input from other programs, so only screenshots and recording work.";

/// One monitor of the granted session.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct PortalStream {
    pub node_id: u32,
    pub id: String,
    pub x: i32,
    pub y: i32,
    /// Size in the input coordinates the portal uses; `None` when the portal does not say.
    pub logical: Option<(u32, u32)>,
    /// The compositor's name for the screen, when the portal passes it on.
    pub output: Option<String>,
}

/// How this desktop takes input.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum InputPath {
    /// With the portal's session. Also assumed until the portal has answered.
    Portal,
    /// The portal has no session for it, and the compositor takes it from any program.
    Compositor,
    None,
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
    pub input: InputPath,
    /// When the last session ended without this program closing it.
    pub ended_at: Option<Instant>,
    /// It ended because the screen was locked, as GNOME does, so it is taken up again afterwards.
    pub ended_by_lock: bool,
    /// The lock came before the person answered, and took the question back.
    pub ask_after_lock: bool,
}

/// How long before the lock is known the desktop can have ended the session for it.
const LOCK_NOTICE: Duration = Duration::from_secs(5);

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
    /// Where the token of a session with input is kept.
    pub token_path: PathBuf,
    pub kind: SessionKind,
    direct_control_on: AtomicBool,
    /// Locked before `state`, never while holding it.
    direct_control: Mutex<Option<DirectControl>>,
}

pub struct WaylandBackend {
    shared: Arc<Shared>,
    glow: Glow,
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
        let shared = Arc::new(Shared::new(commands, token_path.to_owned(), kind, LockWatch::start()));
        let actor = shared.clone();
        std::thread::Builder::new()
            .name("wayland-portal".into())
            .spawn(move || portal::run(&actor, &receiver))
            .map_err(|error| DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: format!("cannot start the portal thread: {error}") })?;
        if !portal::always_takes_input(kind) {
            // Which kind of session this desktop has, and so which token, is the portal's to say.
            let _ = shared.commands.try_send(Command::Prepare);
        } else if token_path.exists() {
            shared.request_session();
        }
        Ok(Self { shared, glow: Glow::default() })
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

/// The folder of the desktop permissions this program remembers. It holds nothing else, and uninstalling removes it.
pub fn permissions_dir() -> Option<PathBuf> {
    let absolute = |name| std::env::var_os(name).map(PathBuf::from).filter(|path| path.is_absolute());
    let state = absolute("XDG_STATE_HOME").or_else(|| Some(absolute("HOME")?.join(".local/state")))?;
    Some(state.join("harness-companion"))
}

fn default_token_path() -> Result<PathBuf, DesktopError> {
    let dir = permissions_dir().ok_or_else(|| DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "neither XDG_STATE_HOME nor HOME is set".into() })?;
    Ok(dir.join("wayland-portal-token"))
}

impl Shared {
    fn new(commands: async_channel::Sender<Command>, token_path: PathBuf, kind: SessionKind, lock: LockWatch) -> Self {
        Self {
            state: Mutex::new(State { status: Status::NotRequested, generation: 1, clipboard_enabled: false, input: InputPath::Portal, ended_at: None, ended_by_lock: false, ask_after_lock: false }),
            commands,
            frames: FrameStore::new(),
            lock,
            token_path,
            kind,
            direct_control_on: AtomicBool::new(false),
            direct_control: Mutex::new(None),
        }
    }

    /// Where the token of a screen-only session is kept. The two kinds of token are not interchangeable, nor are those
    /// of two desktops: Sway's portal drops a request that comes with one from Hyprland's.
    pub fn screen_token_path(&self) -> PathBuf {
        let desktops = std::env::var("XDG_CURRENT_DESKTOP").unwrap_or_default().to_ascii_lowercase();
        let desktop: String = desktops.chars().take_while(char::is_ascii_alphanumeric).collect();
        self.token_path.with_file_name(format!("wayland-screencast-token-{desktop}"))
    }

    fn input_access(&self) -> InputAccess {
        match self.state.lock().unwrap().input {
            InputPath::Portal => InputAccess::Full,
            InputPath::Compositor => InputAccess::Direct { on: self.direct_control_on.load(Ordering::SeqCst) },
            InputPath::None => InputAccess::None,
        }
    }

    /// Why a desktop that is ready takes no input.
    fn input_note(&self) -> Option<&'static str> {
        match self.input_access() {
            InputAccess::Full | InputAccess::Direct { on: true } => None,
            InputAccess::Direct { on: false } => Some(DIRECT_CONTROL_OFF),
            InputAccess::None => Some(NO_INPUT),
        }
    }

    /// Runs one step of direct control, if everything it depends on still holds: it is switched on, the person's
    /// screen sharing lasts and the screen is not locked. All of that is asked under the lock that ends it, so nothing
    /// follows a switch to off.
    fn with_direct_control<T>(&self, work: impl FnOnce(&mut DirectControl) -> Result<T, DesktopError>) -> Result<T, DesktopError> {
        let mut direct = self.direct_control.lock().unwrap();
        if let Some(reason) = self.input_note() {
            return Err(DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: reason.into() });
        }
        self.granted_streams()?;
        // The compositor ends the connection of a program it finds at fault; the next step starts over.
        let mut control = match direct.take().filter(|control| !control.has_ended()) {
            Some(control) => control,
            None => DirectControl::start()?,
        };
        let result = work(&mut control);
        *direct = Some(control);
        result
    }

    /// Puts back what a paste replaced, while direct control still has the clipboard. That types nothing, so a lock or the
    /// end of the sharing between the two does not stop it: the person's text would be lost and the agent's left behind.
    fn restore_direct_clipboard(&self, text: Option<Vec<u8>>) -> Result<Result<(), String>, DesktopError> {
        match self.direct_control.lock().unwrap().as_ref().filter(|control| !control.has_ended()) {
            Some(control) if control.holds_clipboard() => control.set_selection(text, None).map(Ok),
            Some(_) => Ok(Err(clipboard::TAKEN.to_owned())),
            None => Ok(Err("direct control ended during the paste, and the clipboard's contents with it".to_owned())),
        }
    }

    /// Lets go of what direct control holds down. It stays for what it put on the clipboard.
    pub fn release_direct_control(&self) {
        if let Some(control) = self.direct_control.lock().unwrap().as_mut() {
            control.release_all();
        }
    }

    /// Takes direct control off the desktop: with the switch, or with the end of screen sharing.
    pub fn end_direct_control(&self) {
        drop(self.direct_control.lock().unwrap().take());
    }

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

    /// Takes a session up again that ended because the screen was locked, if the person's grant is remembered: that asks
    /// nobody. A session the person ended stays ended until the desktop is next used. A question that the lock took back is
    /// asked again.
    fn resume_after_lock(&self, locked: bool) {
        let mut state = self.state.lock().unwrap();
        if locked {
            state.ended_by_lock |= state.ended_at.take().is_some_and(|at| at.elapsed() < LOCK_NOTICE);
            return;
        }
        let resume = std::mem::take(&mut state.ended_by_lock);
        let ask = std::mem::take(&mut state.ask_after_lock);
        let remembered = if state.input == InputPath::Portal { self.token_path.exists() } else { self.screen_token_path().exists() };
        drop(state);
        if ask || (resume && remembered) {
            self.request_session_forced();
        }
    }

    fn refuse_while_locked(&self) -> Result<(), DesktopError> {
        if self.lock.refuses_use() {
            return Err(DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: "the session is locked".into() });
        }
        Ok(())
    }

    /// The streams of the granted session. Without one, a request starts and the caller gets the
    /// `permission_required` it reports.
    pub fn granted_streams(&self) -> Result<Vec<PortalStream>, DesktopError> {
        self.refuse_while_locked()?;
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

    /// The shared screen at a place of the desktop.
    pub fn stream_at(&self, x: i32, y: i32) -> Result<(PortalStream, DisplayInfo), DesktopError> {
        self.granted_streams()?
            .into_iter()
            .map(|stream| {
                let display = self.display_info(&stream);
                (stream, display)
            })
            .find(|(_, display)| x >= display.x && y >= display.y && i64::from(x) < i64::from(display.x) + i64::from(display.width) && i64::from(y) < i64::from(display.y) + i64::from(display.height))
            .ok_or_else(|| DesktopError::Failed { code: errors::COORDINATES_INVALID, message: format!("{x},{y} is outside every shared display") })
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
        let locked = self.shared.lock.is_locked();
        self.shared.resume_after_lock(locked);
        if locked {
            return Readiness { ready: false, backend: BACKEND, reason: Some("the session is locked".into()), code: Some(errors::NO_INTERACTIVE_DESKTOP) };
        }
        let readiness = readiness_of(&self.shared.state.lock().unwrap());
        if !readiness.ready {
            return readiness;
        }
        let notes: Vec<String> = self.shared.input_note().map(str::to_owned).into_iter().chain(self.shared.lock.note()).collect();
        Readiness { reason: (!notes.is_empty()).then(|| notes.join(" ")), ..readiness }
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
        // Whoever holds the desktop for its pictures alone gets one too; each of its steps says why it cannot run.
        Ok(match self.shared.input_access() {
            InputAccess::Full => Box::new(input::WaylandInput::new(self.shared.clone(), rate)),
            InputAccess::Direct { .. } | InputAccess::None => Box::new(direct_input::DirectInput::new(self.shared.clone(), rate)),
        })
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

    fn input_access(&self) -> InputAccess {
        self.shared.input_access()
    }

    fn set_direct_control(&self, on: bool) {
        self.shared.direct_control_on.store(on, Ordering::SeqCst);
        if !on {
            self.shared.end_direct_control();
        }
    }

    fn show_glow(&self, displays: &[String]) {
        // Read without asking for a session: a sharing that ended has no screen left to light up.
        let streams = match &self.shared.state.lock().unwrap().status {
            Status::Granted(streams) => streams.clone(),
            _ => Vec::new(),
        };
        // Hyprland's portal puts every screen at 0,0, so there only the name says which one it is.
        let placed = !super::desktop_is("Hyprland");
        let places = streams.iter().filter(|stream| displays.contains(&stream.id)).map(|stream| {
            let display = self.shared.display_info(stream);
            Place { name: stream.output.clone(), area: placed.then_some((display.x, display.y, display.width, display.height)) }
        });
        self.glow.show(places.collect(), glow::wayland::open);
    }

    fn wait_for_glow_to_go(&self, longest: Duration) {
        self.glow.wait_gone(longest);
    }

    fn glow_problem(&self) -> Option<String> {
        self.glow.problem()
    }
}
