//! Input through direct control. Every step asks `Shared` anew, so switching direct control off, the end of screen
//! sharing and a locked screen all stop it at once, in the middle of a text too.
use super::Shared;
use super::clipboard::{self, ClipboardAccess, PreviousClipboard};
use super::direct::DirectControl;
use crate::keys::{self, keysym_of_char};
use crate::{Button, DesktopError, Input, ScrollUnit};
use harness_companion_protocol::errors;
use std::sync::Arc;
use std::sync::mpsc::{Receiver, channel};
use std::time::{Duration, Instant};

/// Characters given a key at once: at most as many as the keymap has places.
const PIECE: usize = 64;

pub(super) struct DirectInput {
    shared: Arc<Shared>,
    typing_interval: Duration,
}

impl DirectInput {
    pub fn new(shared: Arc<Shared>, rate: u32) -> Self {
        Self { shared, typing_interval: Duration::from_secs_f64(1.0 / f64::from(rate.max(1))) }
    }

    fn with<T>(&self, work: impl FnOnce(&mut DirectControl) -> Result<T, DesktopError>) -> Result<T, DesktopError> {
        self.shared.with_direct_control(work)
    }

    /// Runs `work` with the held modifiers up, so that text and the paste keys mean what they say.
    fn with_modifiers_released(&self, work: impl FnOnce(&Self) -> Result<(), DesktopError>) -> Result<(), DesktopError> {
        let held = self.with(|control| control.release_modifiers())?;
        let result = work(self);
        let held_again = self.with(|control| control.hold_keys(&held));
        result.and(held_again)
    }

    fn type_characters(&self, text: &[char], typed: &mut bool) -> Result<(), DesktopError> {
        let mut next = Instant::now();
        for piece in text.chunks(PIECE) {
            while let Some(pause) = self.with(|control| control.prepare(piece))? {
                std::thread::sleep(pause);
            }
            for &character in piece {
                self.with(|control| control.character(character))?;
                *typed = true;
                next += self.typing_interval;
                std::thread::sleep(next.saturating_duration_since(Instant::now()));
            }
        }
        Ok(())
    }
}

impl Input for DirectInput {
    fn move_pointer(&mut self, x: i32, y: i32) -> Result<(), DesktopError> {
        let (stream, display) = self.shared.stream_at(x, y)?;
        let at = ((x - display.x) as u32, (y - display.y) as u32);
        self.with(|control| control.move_to(&stream, at, (display.width, display.height)))
    }

    fn button(&mut self, button: Button, down: bool) -> Result<(), DesktopError> {
        self.with(|control| control.button(button, down))
    }

    fn scroll(&mut self, dx: i32, dy: i32, unit: ScrollUnit) -> Result<(), DesktopError> {
        self.with(|control| match unit {
            ScrollUnit::WheelTicks => control.scroll_clicks(dx, dy),
            ScrollUnit::Pixels => control.scroll_pixels(dx, dy),
        })
    }

    fn key(&mut self, key: &str, down: bool) -> Result<(), DesktopError> {
        let code = keys::lookup(key)?.evdev;
        self.with(|control| control.key(code, down))
    }

    fn type_text(&mut self, text: &str) -> Result<(), DesktopError> {
        let text: Vec<char> = text.chars().collect();
        if let Some(character) = text.iter().find(|character| keysym_of_char(**character).is_none()) {
            return Err(keys::untypable(*character));
        }
        let mut typed = false;
        let result = self.with_modifiers_released(|input| input.type_characters(&text, &mut typed));
        result.map_err(|error| if typed { ended_halfway(error) } else { error })
    }

    fn paste_text(&mut self, text: &str) -> Result<Option<String>, DesktopError> {
        if !self.with(|control| Ok(control.has_clipboard()))? {
            return Err(DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "this desktop gives no access to its clipboard; use typed text".into() });
        }
        clipboard::paste(&DirectClipboard(&self.shared), text, || {
            let (control, v) = (keys::lookup("CTRL")?.evdev, keys::lookup("V")?.evdev);
            let mut pressed = false;
            let result = self.with_modifiers_released(|input| {
                input.with(|direct| [(control, true), (v, true), (v, false), (control, false)].into_iter().try_for_each(|(code, down)| direct.key(code, down)))?;
                pressed = true;
                Ok(())
            });
            result.map_err(|error| if pressed { ended_halfway(error) } else { error })
        })
    }
}

/// `CAPABILITY_MISSING` tells the agent that nothing was sent. When the switch goes off or the sharing ends in the
/// middle, something was, and this code says so.
fn ended_halfway(error: DesktopError) -> DesktopError {
    match error {
        DesktopError::Failed { code: errors::CAPABILITY_MISSING, message } => DesktopError::Failed { code: errors::PERMISSION_REQUIRED, message },
        other => other,
    }
}

impl Drop for DirectInput {
    /// Whatever stops new input must not keep a key down.
    fn drop(&mut self) {
        self.shared.release_direct_control();
    }
}

struct DirectClipboard<'a>(&'a Shared);

impl ClipboardAccess for DirectClipboard<'_> {
    fn read(&self) -> Result<PreviousClipboard, DesktopError> {
        Ok(match self.0.with_direct_control(|control| control.read_selection())? {
            Ok((contents, lost_formats)) => clipboard::read_bounded(contents, lost_formats),
            Err(previous) => previous,
        })
    }

    fn offer(&self, text: &str) -> Result<Receiver<()>, DesktopError> {
        let (sender, transfers) = channel();
        self.0.with_direct_control(|control| control.set_selection(Some(text.as_bytes().to_vec()), Some(sender)))?;
        Ok(transfers)
    }

    fn restore(&self, text: Option<Vec<u8>>) -> Result<Result<(), String>, DesktopError> {
        self.0.with_direct_control(|control| if control.holds_clipboard() { control.set_selection(text, None).map(Ok) } else { Ok(Err(clipboard::TAKEN.to_owned())) })
    }
}
