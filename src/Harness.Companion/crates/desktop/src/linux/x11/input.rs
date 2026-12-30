//! XTEST injection with keysym lookup, and spare-keycode remapping for characters the keymap lacks.
//! Remapped keys stay mapped until their slot is needed again, because a client translates a key
//! press when it reads it, which can be after this process has moved on.
use super::{Shared, clipboard, unavailable};
use crate::keys::{self, keysym_of_char};
use crate::{Button, DesktopError, Input, ScrollUnit};
use harness_companion_protocol::errors;
use std::collections::HashMap;
use std::sync::Arc;
use std::time::{Duration, Instant};
use x11rb::connection::Connection;
use x11rb::protocol::xkb::{self, ConnectionExt as _};
use x11rb::protocol::xproto::{BUTTON_PRESS_EVENT, BUTTON_RELEASE_EVENT, ConnectionExt as _, KEY_PRESS_EVENT, KEY_RELEASE_EVENT, MOTION_NOTIFY_EVENT, ModMask, Window};
use x11rb::protocol::xtest::ConnectionExt as _;
use x11rb::rust_connection::RustConnection;

const SHIFT_L: u32 = 0xffe1;
const CTRL_L: u32 = 0xffe3;
/// How long after use a remapped keycode stays reserved, so a client still processing a press sees
/// the right mapping.
const REMAP_RESERVE: Duration = Duration::from_millis(200);
/// Modifiers that would turn literal text into shortcuts or other characters.
fn blocking_modifiers() -> u16 {
    u16::from(ModMask::SHIFT) | u16::from(ModMask::CONTROL) | u16::from(ModMask::M1) | u16::from(ModMask::M4) | u16::from(ModMask::M5)
}

/// Where a keysym lives in the current keymap.
#[derive(Clone, Copy, PartialEq, Debug)]
pub(super) struct KeySlot {
    keycode: u8,
    shifted: bool,
}

struct SpareKey {
    keycode: u8,
    /// `NoSymbol` while free.
    keysym: u32,
    last_used: Option<Instant>,
}

pub(crate) struct X11Input {
    shared: Arc<Shared>,
    conn: RustConnection,
    root: Window,
    min_keycode: u8,
    max_keycode: u8,
    keysyms_per_keycode: u8,
    symbols: Vec<u32>,
    group: u8,
    index: HashMap<u32, KeySlot>,
    spares: Vec<SpareKey>,
    held_keys: Vec<u8>,
    /// The named keys among them, by keysym: a keymap changed meanwhile may have the name on another keycode.
    held_names: Vec<(u32, u8)>,
    held_buttons: Vec<u8>,
    typing_interval: Duration,
}

impl X11Input {
    pub fn open(shared: Arc<Shared>, rate: u32) -> Result<Self, DesktopError> {
        let (conn, screen_number) = RustConnection::connect(Some(&shared.display)).map_err(unavailable)?;
        let setup = conn.setup();
        let root = setup.roots[screen_number].root;
        let (min_keycode, max_keycode) = (setup.min_keycode, setup.max_keycode);
        if conn.xtest_get_version(2, 2).map_err(unavailable)?.reply().is_err() {
            return Err(DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "the X server has no XTEST extension".into() });
        }
        // XKB is only used to read the active group; without it, group 0 is assumed.
        let _ = conn.xkb_use_extension(1, 0).map(|cookie| cookie.reply());
        let mut input = Self {
            shared,
            conn,
            root,
            min_keycode,
            max_keycode,
            keysyms_per_keycode: 0,
            symbols: Vec::new(),
            group: 0,
            index: HashMap::new(),
            spares: Vec::new(),
            held_keys: Vec::new(),
            held_names: Vec::new(),
            held_buttons: Vec::new(),
            typing_interval: Duration::from_secs_f64(1.0 / f64::from(rate.max(1))),
        };
        input.refresh()?;
        Ok(input)
    }

    /// A keymap someone changed (another layout or keyboard, a tool that maps keys as this does) may have forgotten
    /// what was mapped here, or use a keycode that was free.
    fn update_spares(&mut self) {
        let per = usize::from(self.keysyms_per_keycode).max(1);
        let (symbols, first) = (&self.symbols, self.min_keycode);
        self.spares.retain_mut(|spare| {
            let start = usize::from(spare.keycode - first) * per;
            match symbols[start..start + per].iter().find(|&&keysym| keysym != 0) {
                Some(&keysym) => keysym == spare.keysym,
                None => {
                    spare.keysym = 0;
                    true
                }
            }
        });
        for keycode in self.free_keycodes() {
            if !self.is_spare(keycode) {
                self.spares.push(SpareKey { keycode, keysym: 0, last_used: None });
            }
        }
    }

    fn is_spare(&self, keycode: u8) -> bool {
        self.spares.iter().any(|spare| spare.keycode == keycode)
    }

    fn free_keycodes(&self) -> Vec<u8> {
        let per = usize::from(self.keysyms_per_keycode).max(1);
        self.symbols
            .chunks(per)
            .enumerate()
            .filter(|(_, keysyms)| keysyms.iter().all(|&keysym| keysym == 0))
            .map(|(index, _)| self.min_keycode + index as u8)
            .rev()
            .collect()
    }

    fn rebuild_index(&mut self) {
        let per = usize::from(self.keysyms_per_keycode).max(1);
        let first = usize::from(self.group) * 2;
        let mut index = std::mem::take(&mut self.index);
        index.clear();
        for (key, keysyms) in self.symbols.chunks(per).enumerate() {
            let keycode = self.min_keycode + key as u8;
            // What a spare key holds changes without this index: `spare_slot` finds it.
            if self.is_spare(keycode) {
                continue;
            }
            // Only the plain and shifted levels: higher levels need modifiers this cannot assume, and
            // the spare-key path produces those characters reliably.
            let plain = keysyms.get(first).copied().unwrap_or(0);
            // A key with one symbol in its group means that symbol on both levels.
            let shifted = keysyms.get(first + 1).copied().filter(|&keysym| keysym != 0);
            if plain != 0 {
                index.entry(plain).or_insert(KeySlot { keycode, shifted: false });
            }
            if let Some(shifted) = shifted {
                index.entry(shifted).or_insert(KeySlot { keycode, shifted: true });
            }
        }
        self.index = index;
    }

    /// Takes up keymap and group changes made by anyone since the last call. Both are read each time, in one round
    /// trip: a client that uses XKB, as this one does for the group, is sent no `MappingNotify`.
    fn refresh(&mut self) -> Result<(), DesktopError> {
        // Without XKB it is sent them, and they would pile up unread.
        while self.conn.poll_for_event().map_err(unavailable)?.is_some() {}
        let mapping = self.conn.get_keyboard_mapping(self.min_keycode, self.max_keycode - self.min_keycode + 1).map_err(unavailable)?;
        let state = self.conn.xkb_get_state(xkb::ID::USE_CORE_KBD.into()).ok();
        let mapping = mapping.reply().map_err(unavailable)?;
        let group = state.and_then(|cookie| cookie.reply().ok()).map_or(self.group, |state| u8::from(state.group));
        if (group, mapping.keysyms_per_keycode) == (self.group, self.keysyms_per_keycode) && mapping.keysyms == self.symbols {
            return Ok(());
        }
        self.group = group;
        self.keysyms_per_keycode = mapping.keysyms_per_keycode;
        self.symbols = mapping.keysyms;
        self.update_spares();
        self.rebuild_index();
        Ok(())
    }

    fn fake(&self, kind: u8, detail: u8, x: i16, y: i16) -> Result<(), DesktopError> {
        self.conn.xtest_fake_input(kind, detail, x11rb::CURRENT_TIME, self.root, x, y, 0).map_err(unavailable)?;
        Ok(())
    }

    /// Round trip: everything sent has been processed, and any error has surfaced.
    fn sync(&self) -> Result<(), DesktopError> {
        self.conn.get_input_focus().map_err(unavailable)?.reply().map_err(unavailable)?;
        Ok(())
    }

    fn press(&mut self, keycode: u8, down: bool) -> Result<(), DesktopError> {
        self.fake(if down { KEY_PRESS_EVENT } else { KEY_RELEASE_EVENT }, keycode, 0, 0)?;
        track(&mut self.held_keys, keycode, down);
        Ok(())
    }

    /// A slot on a spare keycode, mapped to `keysym` on every level and group.
    fn spare_slot(&mut self, keysym: u32) -> Result<KeySlot, DesktopError> {
        if let Some(spare) = self.spares.iter_mut().find(|spare| spare.keysym == keysym) {
            spare.last_used = Some(Instant::now());
            return Ok(KeySlot { keycode: spare.keycode, shifted: false });
        }
        let Some(position) = (0..self.spares.len()).min_by_key(|&index| self.spares[index].last_used) else {
            return Err(DesktopError::Failed {
                code: errors::CAPABILITY_MISSING,
                message: format!("the keymap has no spare keycode for keysym {keysym:#x}"),
            });
        };
        if let Some(reserved_until) = self.spares[position].last_used.map(|used| used + REMAP_RESERVE) {
            std::thread::sleep(reserved_until.saturating_duration_since(Instant::now()));
        }
        let keycode = self.spares[position].keycode;
        self.map_keycode(keycode, keysym)?;
        self.spares[position].keysym = keysym;
        self.spares[position].last_used = Some(Instant::now());
        Ok(KeySlot { keycode, shifted: false })
    }

    fn map_keycode(&mut self, keycode: u8, keysym: u32) -> Result<(), DesktopError> {
        let per = usize::from(self.keysyms_per_keycode).max(1);
        let keysyms = vec![keysym; per];
        self.conn.change_keyboard_mapping(1, keycode, per as u8, &keysyms).map_err(unavailable)?.check().map_err(unavailable)?;
        // Update the local view so symbols stay correct if the index is rebuilt.
        let start = usize::from(keycode - self.min_keycode) * per;
        self.symbols[start..start + per].copy_from_slice(&keysyms);
        Ok(())
    }

    fn slot_for(&mut self, keysym: u32, any_level: bool) -> Result<KeySlot, DesktopError> {
        match self.index.get(&keysym) {
            Some(slot) if any_level || !slot.shifted => Ok(*slot),
            _ => self.spare_slot(keysym),
        }
    }

    fn modifier_state(&self) -> Result<u16, DesktopError> {
        Ok(u16::from(self.conn.query_pointer(self.root).map_err(unavailable)?.reply().map_err(unavailable)?.mask))
    }

    /// Refuses when a modifier someone else holds would change what literal text means.
    fn check_literal_possible(&mut self, what: &str) -> Result<u16, DesktopError> {
        let state = self.modifier_state()?;
        let held = state & blocking_modifiers();
        if held != 0 {
            return Err(DesktopError::Failed {
                code: errors::CAPABILITY_MISSING,
                message: format!("a modifier is held (state {held:#x}), so {what} would not be literal; release it first"),
            });
        }
        Ok(state)
    }

    /// Holds the tracked modifiers back during literal text, then restores them.
    fn with_modifiers_released<T>(&mut self, work: impl FnOnce(&mut Self) -> Result<T, DesktopError>) -> Result<T, DesktopError> {
        let modifier_keycodes = self.tracked_modifiers();
        for &keycode in &modifier_keycodes {
            self.press(keycode, false)?;
        }
        if !modifier_keycodes.is_empty() {
            self.sync()?;
        }
        let result = work(self);
        for &keycode in &modifier_keycodes {
            self.press(keycode, true)?;
        }
        if !modifier_keycodes.is_empty() {
            self.sync()?;
        }
        result
    }

    fn tracked_modifiers(&self) -> Vec<u8> {
        self.held_names.iter().filter(|(keysym, _)| matches!(keysym, 0xffe1..=0xffec)).map(|&(_, keycode)| keycode).collect()
    }

    fn tap_character(&mut self, keysym: u32, caps_lock: bool, character: char) -> Result<(), DesktopError> {
        let mut slot = self.slot_for(keysym, true)?;
        // Caps Lock inverts letters only; only an existing key is subject to it.
        if caps_lock && character.is_alphabetic() && self.index.get(&keysym) == Some(&slot) {
            slot.shifted = !slot.shifted;
        }
        let shift_key = if slot.shifted { Some(self.slot_for(SHIFT_L, false)?.keycode) } else { None };
        if let Some(shift) = shift_key {
            self.press(shift, true)?;
        }
        self.press(slot.keycode, true)?;
        self.press(slot.keycode, false)?;
        if let Some(shift) = shift_key {
            self.press(shift, false)?;
        }
        Ok(())
    }

    fn release_everything(&mut self) {
        for keycode in std::mem::take(&mut self.held_keys) {
            let _ = self.fake(KEY_RELEASE_EVENT, keycode, 0, 0);
        }
        for button in std::mem::take(&mut self.held_buttons) {
            let _ = self.fake(BUTTON_RELEASE_EVENT, button, 0, 0);
        }
        let _ = self.sync();
    }

    fn restore_spares(&mut self) {
        // A keymap replaced since the last key may use one of these keycodes, and freeing it would take a key from it.
        let _ = self.refresh();
        let used: Vec<(u8, Option<Instant>)> = self.spares.iter().filter(|spare| spare.keysym != 0).map(|spare| (spare.keycode, spare.last_used)).collect();
        if used.is_empty() {
            return;
        }
        let latest = used.iter().filter_map(|&(_, last_used)| last_used).max();
        if let Some(latest) = latest {
            std::thread::sleep((latest + REMAP_RESERVE).saturating_duration_since(Instant::now()));
        }
        for (keycode, _) in used {
            let _ = self.map_keycode(keycode, 0);
        }
    }
}

fn track(held: &mut Vec<u8>, code: u8, down: bool) {
    held.retain(|&held_code| held_code != code);
    if down {
        held.push(code);
    }
}

impl Input for X11Input {
    fn move_pointer(&mut self, x: i32, y: i32) -> Result<(), DesktopError> {
        let (Ok(x), Ok(y)) = (i16::try_from(x), i16::try_from(y)) else {
            return Err(DesktopError::Failed { code: errors::COORDINATES_INVALID, message: format!("{x},{y} is outside X11 coordinates") });
        };
        self.shared.check_unlocked()?;
        self.fake(MOTION_NOTIFY_EVENT, 0, x, y)?;
        self.sync()
    }

    fn button(&mut self, button: Button, down: bool) -> Result<(), DesktopError> {
        self.shared.check_unlocked()?;
        let code = match button {
            Button::Left => 1,
            Button::Middle => 2,
            Button::Right => 3,
        };
        self.fake(if down { BUTTON_PRESS_EVENT } else { BUTTON_RELEASE_EVENT }, code, 0, 0)?;
        track(&mut self.held_buttons, code, down);
        self.sync()
    }

    fn scroll(&mut self, dx: i32, dy: i32, unit: ScrollUnit) -> Result<(), DesktopError> {
        self.shared.check_unlocked()?;
        if unit != ScrollUnit::WheelTicks {
            return Err(DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "X11 scrolls in wheel ticks only".into() });
        }
        for (ticks, negative, positive) in [(dy, 4u8, 5u8), (dx, 6, 7)] {
            let button = if ticks < 0 { negative } else { positive };
            for _ in 0..ticks.unsigned_abs() {
                self.fake(BUTTON_PRESS_EVENT, button, 0, 0)?;
                self.fake(BUTTON_RELEASE_EVENT, button, 0, 0)?;
            }
        }
        self.sync()
    }

    fn key(&mut self, key: &str, down: bool) -> Result<(), DesktopError> {
        let definition = keys::lookup(key)?;
        self.shared.check_unlocked()?;
        self.refresh()?;
        // Named keys never press Shift implicitly: "Ctrl+A" stays Ctrl+A. A layout that has the
        // keysym only on a shifted level gets a spare key, so the same name still works.
        let held = self.held_names.iter().find(|(keysym, _)| *keysym == definition.keysym).map(|&(_, keycode)| keycode);
        let keycode = match held {
            Some(keycode) => keycode,
            None => self.slot_for(definition.keysym, false)?.keycode,
        };
        self.press(keycode, down)?;
        self.held_names.retain(|(keysym, _)| *keysym != definition.keysym);
        if down {
            self.held_names.push((definition.keysym, keycode));
        }
        self.sync()
    }

    fn type_text(&mut self, text: &str) -> Result<(), DesktopError> {
        // Every character is checked before any is typed, so an unsupported one types nothing.
        let mut keysyms = Vec::with_capacity(text.len());
        for character in text.chars() {
            let Some(keysym) = keysym_of_char(character) else {
                return Err(DesktopError::Failed {
                    code: errors::CAPABILITY_MISSING,
                    message: format!("character U+{:04X} cannot be typed; it has no key", character as u32),
                });
            };
            keysyms.push((character, keysym));
        }
        self.shared.check_unlocked()?;
        self.refresh()?;
        let interval = self.typing_interval;
        self.with_modifiers_released(|input| {
            let state = input.check_literal_possible("typed text")?;
            let caps_lock = state & u16::from(ModMask::LOCK) != 0;
            let mut next = Instant::now();
            for (character, keysym) in keysyms {
                // Before each one: a lock in the middle of a text would take the rest into its password field.
                input.shared.check_unlocked()?;
                input.tap_character(keysym, caps_lock, character)?;
                input.sync()?;
                next += interval;
                std::thread::sleep(next.saturating_duration_since(Instant::now()));
            }
            Ok(())
        })
    }

    fn paste_text(&mut self, text: &str) -> Result<Option<String>, DesktopError> {
        self.shared.check_unlocked()?;
        self.refresh()?;
        let clipboard = self.shared.clipboard()?;
        let previous = clipboard::read_clipboard(&self.shared.display)?;
        let served = clipboard.offer(text.to_owned())?;
        let chord = self.with_modifiers_released(|input| {
            input.check_literal_possible("the paste chord")?;
            let ctrl = input.slot_for(CTRL_L, false)?.keycode;
            let letter = input.slot_for(0x76, false)?.keycode;
            input.press(ctrl, true)?;
            input.press(letter, true)?;
            input.press(letter, false)?;
            input.press(ctrl, false)?;
            input.sync()
        });
        if let Err(error) = chord {
            let _ = clipboard.restore(previous, served);
            return Err(error);
        }
        clipboard.restore(previous, served)
    }
}

impl Drop for X11Input {
    fn drop(&mut self) {
        self.release_everything();
        self.restore_spares();
    }
}
