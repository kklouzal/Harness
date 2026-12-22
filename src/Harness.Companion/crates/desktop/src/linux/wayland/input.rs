//! Input through the RemoteDesktop portal. The portal takes keysyms, so characters need no local
//! keymap knowledge; the compositor decides what it can produce, see `INPUT-RATES.md`.
use super::portal::{Command, InputOp, PreviousClipboard};
use super::{PortalStream, Shared, Status};
use crate::keys::{self, keysym_of_char};
use crate::{Button, DesktopError, Input, ScrollUnit};
use harness_companion_protocol::errors;
use std::sync::Arc;
use std::sync::mpsc::channel;
use std::time::{Duration, Instant};

const REPLY_TIMEOUT: Duration = Duration::from_secs(5);
const CTRL_L: i32 = 0xffe3;
const LETTER_V: i32 = 0x76;
const REQUEST_WAIT: Duration = Duration::from_millis(1000);
/// After the portal has the data it still moves through the desktop's clipboard service to the client,
/// and replacing the selection mid-way loses the paste. Measured sufficient at the 61,440-byte limit.
const QUIET_AFTER_REQUEST: Duration = Duration::from_millis(250);
const SELECTION_SETTLE: Duration = Duration::from_millis(150);
/// Linux input event codes the portal's button call takes.
const BTN_LEFT: i32 = 0x110;
const BTN_RIGHT: i32 = 0x111;
const BTN_MIDDLE: i32 = 0x112;
/// KDE's portal (xdg-desktop-portal-kde 6.6, `waylandintegration.cpp`) passes "discrete" steps straight
/// to the compositor as axis values, where one wheel click is ten units, and negates a smooth vertical
/// value. Plasma is the only advertised Wayland desktop; another compositor gets the portal's documented
/// meaning until it has been measured.
const KDE_UNITS_PER_WHEEL_TICK: i32 = 10;

pub(crate) struct WaylandInput {
    shared: Arc<Shared>,
    typing_interval: Duration,
    held_keys: Vec<i32>,
    held_buttons: Vec<i32>,
}

fn failed(error: impl std::fmt::Display) -> DesktopError {
    DesktopError::Failed { code: errors::PERMISSION_REQUIRED, message: format!("the portal refused input: {error}") }
}

impl WaylandInput {
    pub fn new(shared: Arc<Shared>, rate: u32) -> Self {
        Self { shared, typing_interval: Duration::from_secs_f64(1.0 / f64::from(rate.max(1))), held_keys: Vec::new(), held_buttons: Vec::new() }
    }

    fn send(&self, op: InputOp) -> Result<(), DesktopError> {
        let (reply, receive) = channel();
        self.shared.commands.try_send(Command::Input(op, reply)).map_err(failed)?;
        receive.recv_timeout(REPLY_TIMEOUT).map_err(failed)?.map_err(failed)
    }

    fn key_event(&mut self, keysym: i32, down: bool) -> Result<(), DesktopError> {
        self.send(InputOp::Key { keysym, down })?;
        self.held_keys.retain(|&held| held != keysym);
        if down {
            self.held_keys.push(keysym);
        }
        Ok(())
    }

    /// Holds the modifiers this session holds back during literal text, then restores them.
    fn with_modifiers_released<T>(&self, work: impl FnOnce(&Self) -> Result<T, DesktopError>) -> Result<T, DesktopError> {
        let modifiers: Vec<i32> = self.held_keys.iter().copied().filter(|keysym| matches!(keysym, 0xffe1..=0xffec)).collect();
        for &keysym in &modifiers {
            self.send(InputOp::Key { keysym, down: false })?;
        }
        let result = work(self);
        for &keysym in &modifiers {
            self.send(InputOp::Key { keysym, down: true })?;
        }
        result
    }

    fn streams(&self) -> Result<Vec<PortalStream>, DesktopError> {
        self.shared.granted_streams()
    }
}

impl Input for WaylandInput {
    fn move_pointer(&mut self, x: i32, y: i32) -> Result<(), DesktopError> {
        let streams = self.streams()?;
        // The portal takes coordinates relative to a stream, so layout positions never enter the
        // event and a stream that moved keeps receiving correct input.
        for stream in &streams {
            let display = self.shared.display_info(stream);
            let inside = x >= display.x && y >= display.y && i64::from(x) < i64::from(display.x) + i64::from(display.width) && i64::from(y) < i64::from(display.y) + i64::from(display.height);
            if inside {
                return self.send(InputOp::Motion { node_id: stream.node_id, x: f64::from(x - display.x), y: f64::from(y - display.y) });
            }
        }
        Err(DesktopError::Failed { code: errors::COORDINATES_INVALID, message: format!("{x},{y} is outside every shared display") })
    }

    fn button(&mut self, button: Button, down: bool) -> Result<(), DesktopError> {
        self.streams()?;
        let code = match button {
            Button::Left => BTN_LEFT,
            Button::Right => BTN_RIGHT,
            Button::Middle => BTN_MIDDLE,
        };
        self.send(InputOp::Button { code, down })?;
        self.held_buttons.retain(|&held| held != code);
        if down {
            self.held_buttons.push(code);
        }
        Ok(())
    }

    fn scroll(&mut self, dx: i32, dy: i32, unit: ScrollUnit) -> Result<(), DesktopError> {
        self.streams()?;
        let kde = std::env::var("XDG_CURRENT_DESKTOP").is_ok_and(|desktop| desktop.split(':').any(|name| name.eq_ignore_ascii_case("KDE")));
        match unit {
            ScrollUnit::WheelTicks => {
                let units = if kde { KDE_UNITS_PER_WHEEL_TICK } else { 1 };
                self.send(InputOp::Wheel { dx: dx.saturating_mul(units), dy: dy.saturating_mul(units) })
            }
            ScrollUnit::Pixels => self.send(InputOp::Smooth { dx: f64::from(dx), dy: if kde { -f64::from(dy) } else { f64::from(dy) } }),
        }
    }

    fn key(&mut self, key: &str, down: bool) -> Result<(), DesktopError> {
        let definition = keys::lookup(key)?;
        self.streams()?;
        self.key_event(definition.keysym as i32, down)
    }

    fn type_text(&mut self, text: &str) -> Result<(), DesktopError> {
        let mut keysyms = Vec::with_capacity(text.len());
        for character in text.chars() {
            let Some(keysym) = keysym_of_char(character) else {
                return Err(DesktopError::Failed {
                    code: errors::CAPABILITY_MISSING,
                    message: format!("character U+{:04X} cannot be typed; it has no key", character as u32),
                });
            };
            keysyms.push(keysym as i32);
        }
        self.streams()?;
        self.with_modifiers_released(|input| {
            let mut next = Instant::now();
            for keysym in keysyms {
                input.send(InputOp::Key { keysym, down: true })?;
                input.send(InputOp::Key { keysym, down: false })?;
                next += input.typing_interval;
                std::thread::sleep(next.saturating_duration_since(Instant::now()));
            }
            Ok(())
        })
    }

    fn paste_text(&mut self, text: &str) -> Result<Option<String>, DesktopError> {
        self.streams()?;
        if !self.shared.state.lock().unwrap().clipboard_enabled {
            return Err(DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "the desktop portal did not grant clipboard access; use typed text".into() });
        }
        let (reply, receive) = channel();
        self.shared.commands.try_send(Command::ReadClipboard(reply)).map_err(failed)?;
        let previous = receive.recv_timeout(REPLY_TIMEOUT).map_err(failed)?;

        let (reply, receive) = channel();
        let (transfer_done, transfers) = channel();
        self.shared.commands.try_send(Command::Offer(text.as_bytes().to_vec(), reply, transfer_done)).map_err(failed)?;
        receive.recv_timeout(REPLY_TIMEOUT).map_err(failed)?.map_err(failed)?;

        // Focused clients learn of the new selection asynchronously, and the portal offers no signal
        // for that; a chord sent at once finds the old selection, or none.
        std::thread::sleep(SELECTION_SETTLE);
        let chord = self.with_modifiers_released(|input| {
            input.send(InputOp::Key { keysym: CTRL_L, down: true })?;
            input.send(InputOp::Key { keysym: LETTER_V, down: true })?;
            input.send(InputOp::Key { keysym: LETTER_V, down: false })?;
            input.send(InputOp::Key { keysym: CTRL_L, down: false })
        });
        // Wait for the target to take the text, then for it to stop asking.
        if chord.is_ok() && transfers.recv_timeout(REQUEST_WAIT).is_ok() {
            while transfers.recv_timeout(QUIET_AFTER_REQUEST).is_ok() {}
        }

        let (data, note) = match previous {
            PreviousClipboard::Empty => (None, None),
            PreviousClipboard::Text { text, lost_formats } => {
                let note = (!lost_formats.is_empty()).then(|| format!("the clipboard was restored as text only; these formats were lost: {}", lost_formats.join(", ")));
                (Some(text), note)
            }
            PreviousClipboard::Unrestorable(reason) => (None, Some(reason)),
        };
        let (reply, receive) = channel();
        self.shared.commands.try_send(Command::RestoreClipboard(data, reply)).map_err(failed)?;
        let restored = receive.recv_timeout(REPLY_TIMEOUT).map_err(failed)?;
        chord?;
        match restored {
            Ok(()) => Ok(note),
            Err(reason) => Ok(Some(format!("the clipboard was not restored: {reason}"))),
        }
    }
}

impl Drop for WaylandInput {
    fn drop(&mut self) {
        if !matches!(self.shared.state.lock().unwrap().status, Status::Granted(_)) {
            return;
        }
        for keysym in std::mem::take(&mut self.held_keys) {
            let _ = self.send(InputOp::Key { keysym, down: false });
        }
        for code in std::mem::take(&mut self.held_buttons) {
            let _ = self.send(InputOp::Button { code, down: false });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::super::{SessionKind, State, pipewire_thread::FrameStore};
    use super::*;
    use crate::linux::lock::LockWatch;
    use std::sync::Mutex;

    #[test]
    fn typed_text_is_literal_while_a_modifier_is_held() {
        let (commands, receiver) = async_channel::unbounded();
        let shared = Arc::new(Shared {
            state: Mutex::new(State { status: Status::Granted(Vec::new()), generation: 1, clipboard_enabled: false }),
            commands,
            frames: FrameStore::new(),
            lock: LockWatch::default(),
            token_path: std::path::PathBuf::new(),
            kind: SessionKind::InputOnly,
        });
        let portal = std::thread::spawn(move || {
            let mut sent = Vec::new();
            while let Ok(Command::Input(InputOp::Key { keysym, down }, reply)) = receiver.recv_blocking() {
                sent.push((keysym, down));
                let _ = reply.send(Ok(()));
            }
            sent
        });
        let mut input = WaylandInput::new(shared.clone(), 10_000);
        input.key("CTRL", true).unwrap();
        input.type_text("w").unwrap();
        drop(input);
        drop(shared);
        assert_eq!(portal.join().unwrap(), [(CTRL_L, true), (CTRL_L, false), (0x77, true), (0x77, false), (CTRL_L, true), (CTRL_L, false)]);
    }

    /// The portal may still be starting when the companion does, at sign-in.
    #[test]
    fn a_portal_that_could_not_be_used_is_asked_again_later() {
        let (commands, receiver) = async_channel::unbounded();
        let failed = |at| Status::Unavailable { at, reason: "gone".into() };
        let shared = Shared {
            state: Mutex::new(State { status: failed(Instant::now()), generation: 1, clipboard_enabled: false }),
            commands,
            frames: FrameStore::new(),
            lock: LockWatch::default(),
            token_path: std::path::PathBuf::new(),
            kind: SessionKind::Full,
        };
        assert!(shared.granted_streams().is_err());
        assert!(receiver.try_recv().is_err(), "not at every use");
        let Some(earlier) = Instant::now().checked_sub(super::super::REQUEST_COOLDOWN) else { return };
        shared.state.lock().unwrap().status = failed(earlier);
        assert!(shared.granted_streams().is_err());
        assert!(matches!(receiver.try_recv(), Ok(Command::StartSession)));
    }
}
