//! `SendInput` injection. It cannot reach an elevated foreground window, and the API reports success
//! even when UIPI drops the events, so that case is detected before sending.
use super::clipboard::{self, Previous};
use super::imp::desktop_state;
use super::pixels::normalize_to_virtual_desktop;
use crate::keys;
use crate::{Button, DesktopError, Input, ScrollUnit};
use harness_companion_protocol::errors;
use std::time::{Duration, Instant};
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Security::{GetTokenInformation, TOKEN_ELEVATION, TOKEN_QUERY, TokenElevation};
use windows::Win32::System::Threading::{GetCurrentProcess, OpenProcess, OpenProcessToken, PROCESS_QUERY_LIMITED_INFORMATION};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    GetAsyncKeyState, INPUT, INPUT_0, INPUT_KEYBOARD, INPUT_MOUSE, KEYBD_EVENT_FLAGS, KEYBDINPUT, KEYEVENTF_EXTENDEDKEY, KEYEVENTF_KEYUP, KEYEVENTF_UNICODE, MAPVK_VK_TO_VSC_EX, MOUSE_EVENT_FLAGS, MOUSEEVENTF_ABSOLUTE, MOUSEEVENTF_HWHEEL,
    MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_MOVE, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_VIRTUALDESK, MOUSEEVENTF_WHEEL, MOUSEINPUT, MapVirtualKeyW, SendInput, VIRTUAL_KEY, VK_CONTROL, VK_LWIN,
    VK_MENU, VK_RETURN, VK_RWIN, VK_SHIFT, VK_TAB, VK_V,
};
use windows::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetSystemMetrics, GetWindowThreadProcessId, SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN, SM_SWAPBUTTON, SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN, WHEEL_DELTA};

pub(crate) struct WindowsInput {
    typing_interval: Duration,
    held_keys: Vec<&'static keys::KeyDef>,
    held_buttons: Vec<Button>,
}

impl WindowsInput {
    pub fn new(rate: u32) -> Self {
        Self { typing_interval: Duration::from_secs_f64(1.0 / f64::from(rate.max(1))), held_keys: Vec::new(), held_buttons: Vec::new() }
    }

    fn check(&self) -> Result<(), DesktopError> {
        desktop_state().map_err(|(code, message)| DesktopError::Failed { code, message })?;
        if foreground_is_elevated() {
            return Err(DesktopError::Failed {
                code: errors::PERMISSION_REQUIRED,
                message: "The foreground window runs elevated, and Windows blocks input to it from this unelevated process.".into(),
            });
        }
        Ok(())
    }

    fn release_tracked_modifiers(&mut self) -> Result<Vec<&'static keys::KeyDef>, DesktopError> {
        let modifiers: Vec<_> = self.held_keys.iter().copied().filter(|key| matches!(key.keysym, 0xffe1..=0xffec)).collect();
        for key in &modifiers {
            send(&[key_input(key, false)])?;
        }
        Ok(modifiers)
    }

    /// Refuses when a modifier someone else holds would change what literal text means.
    fn check_no_modifiers(&self, what: &str) -> Result<(), DesktopError> {
        for key in [VK_SHIFT, VK_CONTROL, VK_MENU, VK_LWIN, VK_RWIN] {
            // SAFETY: takes a key code by value.
            if unsafe { GetAsyncKeyState(i32::from(key.0)) } < 0 {
                return Err(DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: format!("a modifier is held, so {what} would not be literal; release it first") });
            }
        }
        Ok(())
    }

    fn with_literal_state<T>(&mut self, what: &str, work: impl FnOnce(&mut Self) -> Result<T, DesktopError>) -> Result<T, DesktopError> {
        let released = self.release_tracked_modifiers()?;
        let result = self.check_no_modifiers(what).and_then(|()| work(self));
        for key in released {
            send(&[key_input(key, true)])?;
        }
        result
    }

    fn release_everything(&mut self) {
        for key in std::mem::take(&mut self.held_keys) {
            let _ = send(&[key_input(key, false)]);
        }
        for button in std::mem::take(&mut self.held_buttons) {
            let _ = send(&[mouse_input(0, 0, 0, button_flags(button, false))]);
        }
    }
}

fn foreground_is_elevated() -> bool {
    // SAFETY: no pointers; a null window means there is nothing to check.
    let window = unsafe { GetForegroundWindow() };
    if window.is_invalid() {
        return false;
    }
    let mut process_id = 0u32;
    // SAFETY: a valid out pointer.
    unsafe { GetWindowThreadProcessId(window, Some(&raw mut process_id)) };
    if process_id == 0 || process_elevated(current_process()) == Some(true) {
        return false;
    }
    // SAFETY: the handle is closed below; failure to open means it is not ours to read.
    let Ok(process) = (unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, process_id) }) else { return true };
    let elevated = process_elevated(process);
    // SAFETY: opened above.
    let _ = unsafe { CloseHandle(process) };
    // Windows refuses a token read across the integrity boundary, which is the answer itself.
    elevated.unwrap_or(true)
}

fn current_process() -> HANDLE {
    // SAFETY: returns a pseudo-handle that needs no closing.
    unsafe { GetCurrentProcess() }
}

fn process_elevated(process: HANDLE) -> Option<bool> {
    let mut token = HANDLE::default();
    // SAFETY: a valid out pointer; the token is closed below.
    unsafe { OpenProcessToken(process, TOKEN_QUERY, &raw mut token) }.ok()?;
    let mut elevation = TOKEN_ELEVATION::default();
    let mut returned = 0u32;
    // SAFETY: the buffer and its size describe `elevation`.
    let read = unsafe { GetTokenInformation(token, TokenElevation, Some((&raw mut elevation).cast()), size_of::<TOKEN_ELEVATION>() as u32, &raw mut returned) };
    // SAFETY: opened above.
    let _ = unsafe { CloseHandle(token) };
    read.ok()?;
    Some(elevation.TokenIsElevated != 0)
}

fn send(inputs: &[INPUT]) -> Result<(), DesktopError> {
    // SAFETY: the slice is valid for the call, and the size is that of one INPUT.
    let sent = unsafe { SendInput(inputs, size_of::<INPUT>() as i32) };
    if sent as usize != inputs.len() {
        return Err(DesktopError::Failed {
            code: errors::PERMISSION_REQUIRED,
            message: format!("Windows accepted {sent} of {} input events: {}", inputs.len(), windows::core::Error::from_thread()),
        });
    }
    Ok(())
}

fn mouse_input(dx: i32, dy: i32, data: u32, flags: MOUSE_EVENT_FLAGS) -> INPUT {
    INPUT { r#type: INPUT_MOUSE, Anonymous: INPUT_0 { mi: MOUSEINPUT { dx, dy, mouseData: data, dwFlags: flags, time: 0, dwExtraInfo: 0 } } }
}

fn keyboard_input(vk: VIRTUAL_KEY, scan: u16, flags: KEYBD_EVENT_FLAGS) -> INPUT {
    INPUT { r#type: INPUT_KEYBOARD, Anonymous: INPUT_0 { ki: KEYBDINPUT { wVk: vk, wScan: scan, dwFlags: flags, time: 0, dwExtraInfo: 0 } } }
}

/// A named key, sent with its scan code as well, because some programs read only that. Not by scan code
/// (`KEYEVENTF_SCANCODE`): the foreground window's layout would decide which key that is, so Ctrl+A could
/// arrive as Ctrl+Q, and Pause's code (0xe11d) without its prefix is Ctrl's.
fn key_input(key: &keys::KeyDef, down: bool) -> INPUT {
    // SAFETY: takes values only.
    let scan = unsafe { MapVirtualKeyW(u32::from(key.vk), MAPVK_VK_TO_VSC_EX) } as u16;
    let mut flags = KEYBD_EVENT_FLAGS(0);
    if key.extended || scan >> 8 == 0xe0 {
        flags |= KEYEVENTF_EXTENDEDKEY;
    }
    if !down {
        flags |= KEYEVENTF_KEYUP;
    }
    keyboard_input(VIRTUAL_KEY(key.vk), if scan >> 8 == 0xe1 { 0 } else { scan & 0xff }, flags)
}

fn button_flags(button: Button, down: bool) -> MOUSE_EVENT_FLAGS {
    // Input is the logical button on the screen, which `SwapMouseButton` swaps for injected events too.
    // SAFETY: takes a value only.
    let swapped = unsafe { GetSystemMetrics(SM_SWAPBUTTON) } != 0;
    let button = match (button, swapped) {
        (Button::Left, true) => Button::Right,
        (Button::Right, true) => Button::Left,
        (other, _) => other,
    };
    match (button, down) {
        (Button::Left, true) => MOUSEEVENTF_LEFTDOWN,
        (Button::Left, false) => MOUSEEVENTF_LEFTUP,
        (Button::Right, true) => MOUSEEVENTF_RIGHTDOWN,
        (Button::Right, false) => MOUSEEVENTF_RIGHTUP,
        (Button::Middle, true) => MOUSEEVENTF_MIDDLEDOWN,
        (Button::Middle, false) => MOUSEEVENTF_MIDDLEUP,
    }
}

impl Input for WindowsInput {
    fn move_pointer(&mut self, x: i32, y: i32) -> Result<(), DesktopError> {
        self.check()?;
        // SAFETY: take values only.
        let (origin_x, origin_y, width, height) = unsafe { (GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN), GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN)) };
        let inside = x >= origin_x && y >= origin_y && i64::from(x) < i64::from(origin_x) + i64::from(width) && i64::from(y) < i64::from(origin_y) + i64::from(height);
        if !inside {
            return Err(DesktopError::Failed { code: errors::COORDINATES_INVALID, message: format!("{x},{y} is outside the virtual desktop") });
        }
        send(&[mouse_input(
            normalize_to_virtual_desktop(x, origin_x, width),
            normalize_to_virtual_desktop(y, origin_y, height),
            0,
            MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
        )])
    }

    fn button(&mut self, button: Button, down: bool) -> Result<(), DesktopError> {
        self.check()?;
        send(&[mouse_input(0, 0, 0, button_flags(button, down))])?;
        self.held_buttons.retain(|held| *held != button);
        if down {
            self.held_buttons.push(button);
        }
        Ok(())
    }

    fn scroll(&mut self, dx: i32, dy: i32, unit: ScrollUnit) -> Result<(), DesktopError> {
        self.check()?;
        if unit != ScrollUnit::WheelTicks {
            return Err(DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "Windows scrolls in wheel ticks only".into() });
        }
        let notch = WHEEL_DELTA as i32;
        let mut events = Vec::new();
        if dy != 0 {
            // Windows counts a positive wheel value as away from the user, which scrolls up.
            events.push(mouse_input(0, 0, dy.saturating_mul(-notch) as u32, MOUSEEVENTF_WHEEL));
        }
        if dx != 0 {
            events.push(mouse_input(0, 0, dx.saturating_mul(notch) as u32, MOUSEEVENTF_HWHEEL));
        }
        if events.is_empty() { Ok(()) } else { send(&events) }
    }

    fn key(&mut self, key: &str, down: bool) -> Result<(), DesktopError> {
        let definition = keys::lookup(key)?;
        self.check()?;
        send(&[key_input(definition, down)])?;
        self.held_keys.retain(|held| held.name != definition.name);
        if down {
            self.held_keys.push(definition);
        }
        Ok(())
    }

    fn type_text(&mut self, text: &str) -> Result<(), DesktopError> {
        if let Some(character) = text.chars().find(|character| character.is_control() && !matches!(character, '\n' | '\r' | '\t')) {
            return Err(DesktopError::Failed {
                code: errors::CAPABILITY_MISSING,
                message: format!("character U+{:04X} cannot be typed; it has no key", character as u32),
            });
        }
        self.check()?;
        let interval = self.typing_interval;
        self.with_literal_state("typed text", |_| {
            let mut next = Instant::now();
            let mut buffer = [0u16; 2];
            let mut previous_was_return = false;
            for character in text.chars() {
                let is_lf_after_cr = character == '\n' && previous_was_return;
                previous_was_return = character == '\r';
                if is_lf_after_cr {
                    continue;
                }
                let mut events = Vec::with_capacity(4);
                match character {
                    '\n' | '\r' => {
                        events.push(keyboard_input(VK_RETURN, 0, KEYBD_EVENT_FLAGS(0)));
                        events.push(keyboard_input(VK_RETURN, 0, KEYEVENTF_KEYUP));
                    }
                    '\t' => {
                        events.push(keyboard_input(VK_TAB, 0, KEYBD_EVENT_FLAGS(0)));
                        events.push(keyboard_input(VK_TAB, 0, KEYEVENTF_KEYUP));
                    }
                    character => {
                        // Both halves of a surrogate pair go in one call, so nothing lands between them.
                        for &unit in character.encode_utf16(&mut buffer).iter() {
                            events.push(keyboard_input(VIRTUAL_KEY(0), unit, KEYEVENTF_UNICODE));
                        }
                        for &unit in character.encode_utf16(&mut buffer).iter() {
                            events.push(keyboard_input(VIRTUAL_KEY(0), unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
                        }
                    }
                }
                send(&events)?;
                next += interval;
                std::thread::sleep(next.saturating_duration_since(Instant::now()));
            }
            Ok(())
        })
    }

    fn paste_text(&mut self, text: &str) -> Result<Option<String>, DesktopError> {
        self.paste_measured(text).map(|(_, note)| note)
    }
}

impl WindowsInput {
    /// The paste, and how its wait ended, which the self-test needs for its measurements.
    pub(super) fn paste_measured(&mut self, text: &str) -> Result<(clipboard::Read, Option<String>), DesktopError> {
        self.check()?;
        let previous = clipboard::read()?;
        let mut offer = clipboard::Offer::publish(text.encode_utf16().collect())?;
        offer.chord_sent();
        let chord = self.with_literal_state("the paste chord", |_| {
            send(&[keyboard_input(VK_CONTROL, 0, KEYBD_EVENT_FLAGS(0)), keyboard_input(VK_V, 0, KEYBD_EVENT_FLAGS(0)), keyboard_input(VK_V, 0, KEYEVENTF_KEYUP), keyboard_input(VK_CONTROL, 0, KEYEVENTF_KEYUP)])
        });
        // Input that never went out is the failure to report, and the clipboard is put back all the same.
        // Everything after a sent chord is a note: the paste may have happened, so failing here would
        // tell the model nothing ran, and it would repeat the text (spec 15.3, "reporting if it could not").
        let read = if chord.is_ok() { offer.wait_for_read() } else { clipboard::Read::BySomeoneElse(std::time::Duration::ZERO, None) };
        let note = match read {
            clipboard::Read::Replaced => Some("something else used the clipboard during the paste, so it was not restored".to_owned()),
            clipboard::Read::Unread => Some(format!("the foreground window did not read the clipboard within {} s, so the text may not have been pasted; the clipboard still holds it and was not restored", clipboard::TARGET_READ_DEADLINE.as_secs())),
            clipboard::Read::ByTarget(_) | clipboard::Read::BySomeoneElse(..) => {
                let restored = match previous {
                    Previous::Empty => clipboard::restore(None).map(|()| None),
                    Previous::Text { units, lost_formats } => clipboard::restore(Some(&units)).map(|()| (!lost_formats.is_empty()).then(|| format!("the clipboard was restored as text only; these formats were lost: {}", lost_formats.join(", ")))),
                    Previous::Unrestorable(reason) => Ok(Some(reason)),
                };
                restored.unwrap_or_else(|error| Some(format!("the clipboard was not restored: {error}")))
            }
        };
        drop(offer);
        chord?;
        Ok((read, note))
    }
}

impl Drop for WindowsInput {
    fn drop(&mut self) {
        self.release_everything();
    }
}
