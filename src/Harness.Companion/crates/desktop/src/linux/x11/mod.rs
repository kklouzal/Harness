//! X11: RandR layout, XShm capture with `GetImage` fallback, XTEST input. Verified on Xvfb and on
//! `xorgxrdp`. X11 coordinates have no negative origin, and the root window holds every monitor as
//! displayed, so rotation needs no pixel work here; it is only reported.
pub(crate) mod capture;
mod clipboard;
mod input;

use super::lock::LockWatch;
use crate::glow::{self, Glow, Place};
use crate::recording::{self, FrameSource};
use crate::{CaptureRegion, DesktopBackend, DesktopError, Input, Layout, RawFrame, Readiness, RecordingRequest, RecordingSession, ScrollUnit};
use harness_companion_protocol::errors;
use std::sync::{Arc, Mutex};
use std::time::Duration;

const BACKEND: &str = "x11";
/// Measured against real clients; see `crates/desktop/INPUT-RATES.md`.
pub(crate) const TYPING_RATE: u32 = 400;

pub(crate) fn unavailable(reason: impl std::fmt::Display) -> DesktopError {
    DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: format!("the X11 display is unavailable: {reason}") }
}

pub struct X11Backend {
    shared: Arc<Shared>,
    glow: Glow,
}

pub(crate) struct Shared {
    display: String,
    capture: Mutex<capture::CaptureState>,
    lock: LockWatch,
    clipboard: Mutex<Option<Arc<clipboard::ClipboardOwner>>>,
}

impl X11Backend {
    /// Connects to `display` now, so a backend that opens is one that worked at least once.
    pub fn open(display: &str) -> Result<Self, DesktopError> {
        Self::open_with_lock(display, LockWatch::start())
    }

    /// For a display outside this process's session, such as a test server: the session bus and its
    /// screen locker say nothing about that display, so locking is not watched.
    pub fn open_unwatched(display: &str) -> Result<Self, DesktopError> {
        Self::open_with_lock(display, LockWatch::default())
    }

    fn open_with_lock(display: &str, lock: LockWatch) -> Result<Self, DesktopError> {
        let mut state = capture::CaptureState::default();
        state.connect(display)?;
        Ok(Self {
            shared: Arc::new(Shared {
                display: display.to_owned(),
                capture: Mutex::new(state),
                lock,
                clipboard: Mutex::new(None),
            }),
            glow: Glow::default(),
        })
    }

    /// True when capture currently uses shared memory; false after falling back to `GetImage`.
    pub fn uses_shared_memory(&self) -> bool {
        self.shared.capture.lock().unwrap().uses_shared_memory()
    }
}

impl Shared {
    fn check_unlocked(&self) -> Result<(), DesktopError> {
        if self.lock.refuses_use() {
            return Err(DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: "the session is locked".into() });
        }
        Ok(())
    }

    fn clipboard(&self) -> Result<Arc<clipboard::ClipboardOwner>, DesktopError> {
        let mut guard = self.clipboard.lock().unwrap();
        if let Some(owner) = guard.as_ref()
            && owner.is_alive()
        {
            return Ok(owner.clone());
        }
        let owner = Arc::new(clipboard::ClipboardOwner::start(&self.display)?);
        *guard = Some(owner.clone());
        Ok(owner)
    }
}

impl FrameSource for Shared {
    fn grab(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        self.check_unlocked()?;
        self.capture.lock().unwrap().capture(&self.display, region)
    }
}

impl DesktopBackend for X11Backend {
    fn readiness(&self) -> Readiness {
        let not_ready = |reason: String| Readiness { ready: false, backend: BACKEND, reason: Some(reason), code: Some(errors::NO_INTERACTIVE_DESKTOP) };
        if self.shared.lock.is_locked() {
            return not_ready("the session is locked".into());
        }
        match self.shared.capture.lock().unwrap().layout(&self.shared.display) {
            Ok(_) => Readiness { ready: true, backend: BACKEND, reason: self.shared.lock.note(), code: None },
            Err(DesktopError::Failed { message, .. }) => not_ready(message),
        }
    }

    fn layout(&self) -> Result<Layout, DesktopError> {
        self.shared.capture.lock().unwrap().layout(&self.shared.display)
    }

    fn capture(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        self.shared.grab(region)
    }

    fn input_at_rate(&self, rate: u32) -> Result<Box<dyn Input>, DesktopError> {
        self.shared.check_unlocked()?;
        Ok(Box::new(input::X11Input::open(self.shared.clone(), rate)?))
    }

    fn key_names(&self) -> &'static [&'static str] {
        crate::keys::NAMES
    }

    fn scroll_units(&self) -> &'static [ScrollUnit] {
        // XTEST can only press the wheel buttons; applications choose what a tick scrolls.
        &[ScrollUnit::WheelTicks]
    }

    fn typing_rate_per_second(&self) -> u32 {
        TYPING_RATE
    }

    fn start_recording(&self, request: RecordingRequest) -> Result<Box<dyn RecordingSession>, DesktopError> {
        recording::start(self.shared.clone(), request)
    }

    fn show_glow(&self, displays: &[String]) {
        let display = self.shared.display.clone();
        self.glow.show(displays.iter().map(|id| Place { name: Some(id.clone()), area: None }).collect(), move || glow::x11::open(&display));
    }

    fn wait_for_glow_to_go(&self, longest: Duration) {
        self.glow.wait_gone(longest);
    }

    fn glow_problem(&self) -> Option<String> {
        self.glow.problem()
    }
}
