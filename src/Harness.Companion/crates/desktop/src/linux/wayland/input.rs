//! Input through the RemoteDesktop portal. The portal takes keysyms, so characters need no local
//! keymap knowledge; the compositor decides what it can produce, see `INPUT-RATES.md`.
use super::clipboard::{self, ClipboardAccess, PreviousClipboard};
use super::gnome_keyboard::GnomeKeyboard;
use super::portal::{Command, InputOp};
use super::{PortalStream, Shared, Status};
use crate::keys::{self, KeyDef, keysym_of_char};
use crate::{Button, DesktopError, Input, ScrollUnit};
use harness_companion_protocol::errors;
use std::sync::Arc;
use std::sync::mpsc::{Receiver, channel};
use std::time::{Duration, Instant};

const REPLY_TIMEOUT: Duration = Duration::from_secs(5);
/// Linux input event codes the portal's button call takes.
const BTN_LEFT: i32 = 0x110;
const BTN_RIGHT: i32 = 0x111;
const BTN_MIDDLE: i32 = 0x112;
/// KDE's portal (xdg-desktop-portal-kde 6.6, `waylandintegration.cpp`) passes "discrete" steps straight
/// to the compositor as axis values, where one wheel click is ten units, and negates a smooth vertical
/// value. Every other portal gets the documented meaning, which GNOME's was measured to follow.
const KDE_UNITS_PER_WHEEL_TICK: i32 = 10;

/// A key as the portal is told about it, the same way down and up.
#[derive(Clone, Copy, PartialEq, Eq)]
struct PortalKey {
    keysym: i32,
    /// Its place on the keyboard, for a key the portal would not find by its keysym.
    code: Option<i32>,
}

impl PortalKey {
    fn is_modifier(self) -> bool {
        matches!(self.keysym, 0xffe1..=0xffec)
    }

    fn event(self, down: bool) -> InputOp {
        match self.code {
            Some(code) => InputOp::KeyCode { code, down },
            None => InputOp::Key { keysym: self.keysym, down },
        }
    }
}

pub(crate) struct WaylandInput {
    shared: Arc<Shared>,
    /// GNOME's portal drops what the keyboard layout lacks, so its layout is looked at first.
    gnome: Option<GnomeKeyboard>,
    typing_interval: Duration,
    held_keys: Vec<PortalKey>,
    held_buttons: Vec<i32>,
}

fn failed(error: impl std::fmt::Display) -> DesktopError {
    DesktopError::Failed { code: errors::PERMISSION_REQUIRED, message: format!("the portal refused input: {error}") }
}

impl WaylandInput {
    pub fn new(shared: Arc<Shared>, rate: u32) -> Self {
        let gnome = crate::linux::desktop_is("GNOME").then(GnomeKeyboard::default);
        Self { shared, gnome, typing_interval: Duration::from_secs_f64(1.0 / f64::from(rate.max(1))), held_keys: Vec::new(), held_buttons: Vec::new() }
    }

    /// Asks about a lock before every event, not once per text: KDE keeps the session while its screen is locked, and the
    /// rest of a text would go into the password field. Letting go is always allowed.
    fn send(&self, op: InputOp) -> Result<(), DesktopError> {
        if !matches!(op, InputOp::Key { down: false, .. } | InputOp::KeyCode { down: false, .. } | InputOp::Button { down: false, .. }) {
            self.shared.refuse_while_locked()?;
        }
        let (reply, receive) = channel();
        self.shared.commands.try_send(Command::Input(op, reply)).map_err(failed)?;
        receive.recv_timeout(REPLY_TIMEOUT).map_err(failed)?.map_err(failed)
    }

    fn portal_key(&mut self, definition: &KeyDef) -> PortalKey {
        let missing = self.gnome.as_mut().is_some_and(|keyboard| !keyboard.has_key(definition.keysym));
        PortalKey { keysym: definition.keysym as i32, code: missing.then_some(definition.evdev as i32) }
    }

    /// Holds the modifiers this session holds back during literal text, then restores them.
    fn with_modifiers_released<T>(&self, work: impl FnOnce(&Self) -> Result<T, DesktopError>) -> Result<T, DesktopError> {
        let modifiers: Vec<PortalKey> = self.held_keys.iter().copied().filter(|key| key.is_modifier()).collect();
        for key in &modifiers {
            self.send(key.event(false))?;
        }
        let result = work(self);
        for key in &modifiers {
            self.send(key.event(true))?;
        }
        result
    }

    fn streams(&self) -> Result<Vec<PortalStream>, DesktopError> {
        self.shared.granted_streams()
    }
}

impl Input for WaylandInput {
    fn move_pointer(&mut self, x: i32, y: i32) -> Result<(), DesktopError> {
        // The portal takes coordinates relative to a stream, so layout positions never enter the
        // event and a stream that moved keeps receiving correct input.
        let (stream, display) = self.shared.stream_at(x, y)?;
        self.send(InputOp::Motion { node_id: stream.node_id, x: f64::from(x - display.x), y: f64::from(y - display.y) })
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
        let kde = crate::linux::desktop_is("KDE");
        match unit {
            ScrollUnit::WheelTicks => {
                let units = if kde { KDE_UNITS_PER_WHEEL_TICK } else { 1 };
                self.send(InputOp::Wheel { dx: dx.saturating_mul(units), dy: dy.saturating_mul(units) })
            }
            ScrollUnit::Pixels if kde => self.send(InputOp::Smooth { dx: f64::from(dx), dy: -f64::from(dy), finish: true }),
            ScrollUnit::Pixels => {
                // Apart, because Mutter would put both in one event, of which GTK 3 programs see only the end.
                self.send(InputOp::Smooth { dx: f64::from(dx), dy: f64::from(dy), finish: false })?;
                self.send(InputOp::Smooth { dx: 0.0, dy: 0.0, finish: true })
            }
        }
    }

    fn key(&mut self, key: &str, down: bool) -> Result<(), DesktopError> {
        let definition = keys::lookup(key)?;
        self.streams()?;
        // Released as it was pressed, though the person may have switched layouts meanwhile.
        let held = self.held_keys.iter().copied().find(|held| held.keysym == definition.keysym as i32);
        let key = held.unwrap_or_else(|| self.portal_key(definition));
        self.send(key.event(down))?;
        self.held_keys.retain(|&held| held != key);
        if down {
            self.held_keys.push(key);
        }
        Ok(())
    }

    fn type_text(&mut self, text: &str) -> Result<(), DesktopError> {
        self.streams()?;
        let keysyms = match &mut self.gnome {
            Some(keyboard) => keyboard.keysyms_for(text)?,
            None => text.chars().map(|character| keysym_of_char(character).ok_or_else(|| keys::untypable(character))).collect::<Result<Vec<_>, _>>()?,
        };
        self.with_modifiers_released(|input| {
            let mut next = Instant::now();
            for keysym in keysyms {
                let keysym = keysym as i32;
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
        let (ctrl, v) = (self.portal_key(keys::lookup("CTRL")?), self.portal_key(keys::lookup("V")?));
        clipboard::paste(&PortalClipboard(&self.shared), text, || {
            self.with_modifiers_released(|input| {
                input.send(ctrl.event(true))?;
                input.send(v.event(true))?;
                input.send(v.event(false))?;
                input.send(ctrl.event(false))
            })
        })
    }
}

struct PortalClipboard<'a>(&'a Shared);

impl PortalClipboard<'_> {
    /// Sends a command and waits for its answer.
    fn ask<T>(&self, command: impl FnOnce(std::sync::mpsc::Sender<T>) -> Command) -> Result<T, DesktopError> {
        let (reply, receive) = channel();
        self.0.commands.try_send(command(reply)).map_err(failed)?;
        receive.recv_timeout(REPLY_TIMEOUT).map_err(failed)
    }
}

impl ClipboardAccess for PortalClipboard<'_> {
    fn read(&self) -> Result<PreviousClipboard, DesktopError> {
        self.ask(Command::ReadClipboard)
    }

    fn offer(&self, text: &str) -> Result<Receiver<()>, DesktopError> {
        let (transfer_done, transfers) = channel();
        self.ask(|reply| Command::Offer(text.as_bytes().to_vec(), reply, transfer_done))?.map_err(failed)?;
        Ok(transfers)
    }

    fn restore(&self, text: Option<Vec<u8>>) -> Result<Result<(), String>, DesktopError> {
        self.ask(|reply| Command::RestoreClipboard(text, reply))
    }
}

impl Drop for WaylandInput {
    fn drop(&mut self) {
        if !matches!(self.shared.state.lock().unwrap().status, Status::Granted(_)) {
            return;
        }
        for key in std::mem::take(&mut self.held_keys) {
            let _ = self.send(key.event(false));
        }
        for code in std::mem::take(&mut self.held_buttons) {
            let _ = self.send(InputOp::Button { code, down: false });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::super::SessionKind;
    use super::*;
    use crate::linux::lock::LockWatch;

    const CTRL_L: i32 = 0xffe3;

    #[test]
    fn typed_text_is_literal_while_a_modifier_is_held() {
        let (commands, receiver) = async_channel::unbounded();
        let shared = Arc::new(Shared::new(commands, Default::default(), SessionKind::InputOnly, LockWatch::default()));
        shared.state.lock().unwrap().status = Status::Granted(Vec::new());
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

    /// KDE keeps the session behind its lock screen.
    #[test]
    fn a_lock_in_the_middle_of_a_text_stops_the_rest_and_lets_go_of_what_is_held() {
        let (commands, receiver) = async_channel::unbounded();
        let lock = LockWatch::told(false);
        let shared = Arc::new(Shared::new(commands, Default::default(), SessionKind::InputOnly, lock.clone()));
        shared.state.lock().unwrap().status = Status::Granted(Vec::new());
        let portal = std::thread::spawn(move || {
            let mut sent = Vec::new();
            while let Ok(Command::Input(op, reply)) = receiver.recv_blocking() {
                sent.push(match op {
                    InputOp::Key { keysym, down } => (keysym, down),
                    InputOp::Button { code, down } => (code, down),
                    _ => panic!("neither a key nor a button"),
                });
                // The person locks the screen while "b" is down.
                if sent.last() == Some(&(0x62, true)) {
                    lock.tell(true);
                }
                let _ = reply.send(Ok(()));
            }
            sent
        });
        let mut input = WaylandInput::new(shared.clone(), 10_000);
        input.key("SHIFT", true).unwrap();
        input.button(Button::Left, true).unwrap();
        let error = input.type_text("abc").unwrap_err().to_string();
        assert!(error.starts_with(errors::NO_INTERACTIVE_DESKTOP), "{error}");
        drop(input);
        drop(shared);
        const SHIFT_L: i32 = 0xffe1;
        assert_eq!(
            portal.join().unwrap(),
            [(SHIFT_L, true), (BTN_LEFT, true), (SHIFT_L, false), (0x61, true), (0x61, false), (0x62, true), (0x62, false), (SHIFT_L, false), (BTN_LEFT, false)]
        );
    }

    /// GNOME ends the session when the screen is locked. Only that is taken up again, and only with a remembered grant.
    #[test]
    fn a_session_the_lock_ended_is_taken_up_again_after_it() {
        let token = std::env::temp_dir().join(format!("harness-token-{}", std::process::id()));
        std::fs::write(&token, "x").unwrap();
        for (remembered, before_lock, taken_up) in [(true, Duration::ZERO, true), (true, Duration::from_secs(60), false), (false, Duration::ZERO, false)] {
            let Some(ended_at) = Instant::now().checked_sub(before_lock) else { continue };
            let (commands, receiver) = async_channel::unbounded();
            let path = if remembered { token.clone() } else { token.with_extension("none") };
            let shared = Shared::new(commands, path, SessionKind::Full, LockWatch::default());
            shared.state.lock().unwrap().ended_at = Some(ended_at);
            shared.resume_after_lock(false);
            assert!(receiver.try_recv().is_err(), "not without a lock");
            shared.resume_after_lock(true);
            shared.resume_after_lock(true);
            assert!(receiver.try_recv().is_err(), "not while it lasts");
            shared.resume_after_lock(false);
            assert_eq!(matches!(receiver.try_recv(), Ok(Command::StartSession)), taken_up, "{remembered} {before_lock:?}");
            shared.resume_after_lock(false);
            assert!(receiver.try_recv().is_err(), "once");
        }
        std::fs::remove_file(token).unwrap();
        // A question the lock took back is asked again, whatever is remembered.
        let (commands, receiver) = async_channel::unbounded();
        let shared = Shared::new(commands, Default::default(), SessionKind::Full, LockWatch::default());
        shared.state.lock().unwrap().ask_after_lock = true;
        shared.resume_after_lock(true);
        assert!(receiver.try_recv().is_err(), "not while it lasts");
        shared.resume_after_lock(false);
        assert!(matches!(receiver.try_recv(), Ok(Command::StartSession)));
    }

    /// The portal may still be starting when the companion does, at sign-in.
    #[test]
    fn a_portal_that_could_not_be_used_is_asked_again_later() {
        let (commands, receiver) = async_channel::unbounded();
        let failed = |at| Status::Unavailable { at, reason: "gone".into() };
        let shared = Shared::new(commands, Default::default(), SessionKind::Full, LockWatch::default());
        shared.state.lock().unwrap().status = failed(Instant::now());
        assert!(shared.granted_streams().is_err());
        assert!(receiver.try_recv().is_err(), "not at every use");
        let Some(earlier) = Instant::now().checked_sub(super::super::REQUEST_COOLDOWN) else { return };
        shared.state.lock().unwrap().status = failed(earlier);
        assert!(shared.granted_streams().is_err());
        assert!(matches!(receiver.try_recv(), Ok(Command::StartSession)));
    }
}
