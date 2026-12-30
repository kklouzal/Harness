//! Windows: DXGI Desktop Duplication with GDI where duplication is refused, `SendInput` and the
//! clipboard, all in the interactive session. The process is per-monitor DPI aware, so OS units are
//! physical pixels on every monitor and mixed-DPI layouts need no scaling here.
//!
//! Built for `x86_64-pc-windows-gnu`, and run in a Windows 11 VM and on the owner's workstation. See
//! `crates/desktop/SELFTEST.md`.
#[cfg(windows)]
pub(crate) mod capture;
#[cfg(windows)]
mod clipboard;
#[cfg(windows)]
mod input;
pub(crate) mod pixels;

#[cfg(windows)]
pub use imp::WindowsBackend;
#[cfg(windows)]
pub(crate) use imp::open_backend;

#[cfg(windows)]
mod imp {
    use super::{capture, clipboard, input};
    use crate::glow::{self, Glow, Place};
    use crate::recording::{self, FrameSource};
    use crate::{CaptureRegion, DesktopBackend, DesktopError, Input, Layout, RawFrame, Readiness, RecordingRequest, RecordingSession, ScrollUnit};
    use harness_companion_protocol::errors;
    use std::sync::{Arc, Mutex};
    use std::time::Duration;
    use windows::Win32::Foundation::{ERROR_ACCESS_DENIED, GetLastError, HANDLE};
    use windows::Win32::System::RemoteDesktop::{WTS_CURRENT_SERVER_HANDLE, WTS_CURRENT_SESSION, WTSActive, WTSFreeMemory, WTSINFOEXW, WTSQuerySessionInformationW, WTSSessionInfoEx};
    use windows::Win32::System::StationsAndDesktops::{CloseDesktop, DESKTOP_ACCESS_FLAGS, DESKTOP_CONTROL_FLAGS, DESKTOP_READOBJECTS, GetUserObjectInformationW, OpenInputDesktop, UOI_NAME};
    use windows::Win32::UI::HiDpi::{DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, SetProcessDpiAwarenessContext};
    use windows::core::PWSTR;

    const BACKEND: &str = "windows";
    /// The highest rate real Notepad keeps up with, so the tool returns when the text has appeared and a
    /// following screenshot shows it. Nothing was lost at any rate tried. See `crates/desktop/INPUT-RATES.md`.
    pub(crate) const TYPING_RATE: u32 = 200;
    const WTS_SESSIONSTATE_LOCK: i32 = 0;

    pub struct WindowsBackend {
        shared: Arc<Shared>,
        glow: Glow,
    }

    pub(crate) struct Shared {
        capture: Mutex<capture::CaptureState>,
    }

    pub(crate) fn open_backend() -> Result<Box<dyn DesktopBackend>, DesktopError> {
        Ok(Box::new(WindowsBackend::open()))
    }

    impl WindowsBackend {
        pub fn open() -> Self {
            // Fails harmlessly if a manifest or an earlier call already set the same awareness. It must
            // happen before the first window, which is why the app opens this backend before the UI.
            // SAFETY: takes no pointers.
            let _ = unsafe { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2) };
            Self { shared: Arc::new(Shared { capture: Mutex::new(capture::CaptureState::default()) }), glow: Glow::default() }
        }

        /// A capture through GDI, for comparing with Desktop Duplication in the self-test.
        pub fn capture_gdi(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
            self.shared.capture.lock().unwrap().capture_gdi(region)
        }

        /// A paste, and a description of how its wait for the target ended, for the self-test.
        pub fn paste_measured(&self, text: &str) -> Result<(String, Option<String>), DesktopError> {
            check()?;
            let (read, note) = input::WindowsInput::new(TYPING_RATE).paste_measured(text)?;
            Ok((format!("{read:?}"), note))
        }

        /// Whether the last capture of any display used Desktop Duplication.
        pub fn last_capture_used_duplication(&self) -> bool {
            self.shared.capture.lock().unwrap().last_used_duplication()
        }

    }

    /// `Ok` when this session's interactive desktop can be captured and driven. The UAC secure desktop
    /// and the lock screen run on a desktop this process cannot open.
    pub(crate) fn desktop_state() -> Result<(), (&'static str, String)> {
        if let Some(reason) = session_problem() {
            return Err((errors::NO_INTERACTIVE_DESKTOP, reason));
        }
        // SAFETY: flags only; the handle is closed below.
        let desktop = unsafe { OpenInputDesktop(DESKTOP_CONTROL_FLAGS(0), false, DESKTOP_ACCESS_FLAGS(DESKTOP_READOBJECTS.0)) };
        let desktop = match desktop {
            Ok(desktop) => desktop,
            Err(_) => {
                // SAFETY: reads this thread's last error.
                let denied = unsafe { GetLastError() } == ERROR_ACCESS_DENIED;
                let reason = if denied {
                    "A UAC prompt or the sign-in screen is on the secure desktop, which this unelevated process cannot see or drive."
                } else {
                    "The interactive desktop cannot be opened."
                };
                return Err((errors::NO_INTERACTIVE_DESKTOP, reason.into()));
            }
        };
        let mut name = [0u16; 64];
        let mut needed = 0u32;
        // SAFETY: the buffer and its byte length describe `name`; `needed` is a valid out pointer.
        let named = unsafe { GetUserObjectInformationW(HANDLE(desktop.0), UOI_NAME, Some(name.as_mut_ptr().cast()), size_of_val(&name) as u32, Some(&raw mut needed)) };
        // SAFETY: the handle came from OpenInputDesktop and is not used afterwards.
        let _ = unsafe { CloseDesktop(desktop) };
        if named.is_ok() {
            let length = name.iter().position(|&unit| unit == 0).unwrap_or(name.len());
            let name = String::from_utf16_lossy(&name[..length]);
            if !name.eq_ignore_ascii_case("Default") {
                return Err((errors::NO_INTERACTIVE_DESKTOP, format!("The interactive desktop is {name:?}, which this process cannot drive.")));
            }
        }
        Ok(())
    }

    fn session_problem() -> Option<String> {
        let mut buffer = PWSTR::null();
        let mut bytes = 0u32;
        // SAFETY: both out pointers are valid; the buffer is freed with WTSFreeMemory below.
        let queried = unsafe { WTSQuerySessionInformationW(Some(WTS_CURRENT_SERVER_HANDLE), WTS_CURRENT_SESSION, WTSSessionInfoEx, &raw mut buffer, &raw mut bytes) };
        if queried.is_err() || buffer.is_null() || (bytes as usize) < size_of::<WTSINFOEXW>() {
            return None;
        }
        // SAFETY: the call succeeded and returned at least one WTSINFOEXW.
        let info = unsafe { &*(buffer.0 as *const WTSINFOEXW) };
        // SAFETY: Level is the union member documented for level 1, the only level defined.
        let level1 = unsafe { info.Data.WTSInfoExLevel1 };
        let problem = if level1.SessionState != WTSActive {
            Some("This Windows session is disconnected or not the active session.".to_owned())
        } else if level1.SessionFlags == WTS_SESSIONSTATE_LOCK {
            Some("The session is locked.".to_owned())
        } else {
            None
        };
        // SAFETY: frees the buffer WTSQuerySessionInformationW allocated.
        unsafe { WTSFreeMemory(buffer.0.cast()) };
        problem
    }

    fn check() -> Result<(), DesktopError> {
        desktop_state().map_err(|(code, message)| DesktopError::Failed { code, message })
    }

    impl FrameSource for Shared {
        fn grab(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
            check()?;
            self.capture.lock().unwrap().capture(region)
        }
    }

    impl DesktopBackend for WindowsBackend {
        fn readiness(&self) -> Readiness {
            match desktop_state() {
                Ok(()) => Readiness { ready: true, backend: BACKEND, reason: None, code: None },
                Err((code, reason)) => Readiness { ready: false, backend: BACKEND, reason: Some(reason), code: Some(code) },
            }
        }

        fn layout(&self) -> Result<Layout, DesktopError> {
            self.shared.capture.lock().unwrap().layout()
        }

        fn capture(&self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
            self.shared.grab(region)
        }

        fn input_at_rate(&self, rate: u32) -> Result<Box<dyn Input>, DesktopError> {
            check()?;
            Ok(Box::new(input::WindowsInput::new(rate)))
        }

        fn key_names(&self) -> &'static [&'static str] {
            crate::keys::NAMES
        }

        fn scroll_units(&self) -> &'static [ScrollUnit] {
            &[ScrollUnit::WheelTicks]
        }

        fn typing_rate_per_second(&self) -> u32 {
            TYPING_RATE
        }

        fn paste_allowance_ms(&self) -> u64 {
            // A read at the deadline, then a reader that keeps the clipboard through all of the restore's wait.
            (clipboard::TARGET_READ_DEADLINE + clipboard::RESTORE_WAIT).as_millis() as u64 + 1000
        }

        fn start_recording(&self, request: RecordingRequest) -> Result<Box<dyn RecordingSession>, DesktopError> {
            recording::start(self.shared.clone(), request)
        }

        fn show_glow(&self, displays: &[String]) {
            self.glow.show(displays.iter().map(|id| Place { name: Some(id.clone()), area: None }).collect(), glow::windows::open);
        }

        fn wait_for_glow_to_go(&self, longest: Duration) {
            self.glow.wait_gone(longest);
        }

        fn glow_problem(&self) -> Option<String> {
            self.glow.problem()
        }
    }
}
