//! The Windows clipboard for paste. Only text is saved and put back; other formats are named in the
//! note. `restore` waits a fixed time for the target to read the text, so a target slower than that
//! would paste the restored contents, which is why `method: type` exists. Delayed rendering
//! (WM_RENDERFORMAT) does signal a read, and was evaluated and not used yet: Clipboard History and other
//! listeners render at once, so a timed wait must remain for them, and nothing Windows can be run here.
//! Reopen it with a measurement from the Windows acceptance run.
use crate::DesktopError;
use harness_companion_protocol::errors;
use std::time::Duration;
use windows::Win32::Foundation::{GlobalFree, HANDLE, HGLOBAL};
use windows::Win32::System::DataExchange::{CloseClipboard, EmptyClipboard, EnumClipboardFormats, GetClipboardData, GetClipboardFormatNameW, GetClipboardSequenceNumber, IsClipboardFormatAvailable, OpenClipboard, SetClipboardData};
use windows::Win32::System::Memory::{GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock};
use windows::Win32::System::Ole::{CF_LOCALE, CF_OEMTEXT, CF_TEXT, CF_UNICODETEXT};

const OPEN_RETRIES: u32 = 50;
const OPEN_RETRY_WAIT: Duration = Duration::from_millis(10);
/// How long the target gets to read the text after the paste chord.
pub(super) const READ_WAIT: Duration = Duration::from_millis(750);
const MAX_RESTORE_UNITS: usize = 2 * 1024 * 1024;

fn busy() -> DesktopError {
    DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "another application is holding the clipboard open".into() }
}

/// An open clipboard, closed on every path.
struct Opened;

impl Opened {
    fn new() -> Result<Self, DesktopError> {
        for _ in 0..OPEN_RETRIES {
            // SAFETY: no pointers; the clipboard is closed in `Drop`.
            if unsafe { OpenClipboard(None) }.is_ok() {
                return Ok(Self);
            }
            std::thread::sleep(OPEN_RETRY_WAIT);
        }
        Err(busy())
    }
}

impl Drop for Opened {
    fn drop(&mut self) {
        // SAFETY: this thread opened the clipboard.
        let _ = unsafe { CloseClipboard() };
    }
}

pub(super) enum Previous {
    Empty,
    Text { units: Vec<u16>, lost_formats: Vec<String> },
    Unrestorable(String),
}

pub(super) fn read() -> Result<Previous, DesktopError> {
    let _open = Opened::new()?;
    let mut lost_formats = Vec::new();
    let mut format = 0;
    let mut has_any = false;
    loop {
        // SAFETY: the clipboard is open on this thread.
        format = unsafe { EnumClipboardFormats(format) };
        if format == 0 {
            break;
        }
        has_any = true;
        if ![CF_TEXT.0, CF_OEMTEXT.0, CF_UNICODETEXT.0, CF_LOCALE.0].contains(&(format as u16)) {
            let mut name = [0u16; 128];
            // SAFETY: the buffer outlives the call.
            let length = unsafe { GetClipboardFormatNameW(format, &mut name) };
            lost_formats.push(if length > 0 { String::from_utf16_lossy(&name[..length as usize]) } else { format!("format {format}") });
        }
    }
    if !has_any {
        return Ok(Previous::Empty);
    }
    // SAFETY: a format query with the clipboard open.
    if unsafe { IsClipboardFormatAvailable(u32::from(CF_UNICODETEXT.0)) }.is_err() {
        return Ok(Previous::Unrestorable(format!("the clipboard held no text ({}), so it was not restored", lost_formats.join(", "))));
    }
    // SAFETY: the format is available and the clipboard is open.
    let handle = unsafe { GetClipboardData(u32::from(CF_UNICODETEXT.0)) }.map_err(|_| busy())?;
    let global = HGLOBAL(handle.0);
    // SAFETY: the handle stays owned by the clipboard while it is open; the lock is released below,
    // and the slice covers the size the allocation reports, up to its terminating zero.
    let units = unsafe {
        let pointer = GlobalLock(global) as *const u16;
        if pointer.is_null() {
            return Err(busy());
        }
        let capacity = GlobalSize(global) / 2;
        if capacity > MAX_RESTORE_UNITS {
            let _ = GlobalUnlock(global);
            return Ok(Previous::Unrestorable(format!("the clipboard held over {MAX_RESTORE_UNITS} characters, so it was not restored")));
        }
        let all = std::slice::from_raw_parts(pointer, capacity);
        let length = all.iter().position(|&unit| unit == 0).unwrap_or(capacity);
        let units = all[..length].to_vec();
        let _ = GlobalUnlock(global);
        units
    };
    Ok(Previous::Text { units, lost_formats })
}

/// Replaces the contents with `units`, or empties it for `None`, and returns the sequence number
/// that identifies this change.
pub(super) fn write(units: Option<&[u16]>) -> Result<u32, DesktopError> {
    let _open = Opened::new()?;
    // SAFETY: the clipboard is open on this thread.
    unsafe { EmptyClipboard() }.map_err(|_| busy())?;
    if let Some(units) = units {
        let bytes = (units.len() + 1) * 2;
        // SAFETY: a plain allocation; ownership passes to the clipboard when SetClipboardData succeeds
        // and is freed here otherwise. The copy stays within `bytes`, and the last unit is the zero.
        unsafe {
            let global = GlobalAlloc(GMEM_MOVEABLE, bytes).map_err(|_| busy())?;
            let pointer = GlobalLock(global) as *mut u16;
            if pointer.is_null() {
                let _ = GlobalFree(Some(global));
                return Err(busy());
            }
            std::ptr::copy_nonoverlapping(units.as_ptr(), pointer, units.len());
            pointer.add(units.len()).write(0);
            let _ = GlobalUnlock(global);
            if SetClipboardData(u32::from(CF_UNICODETEXT.0), Some(HANDLE(global.0))).is_err() {
                let _ = GlobalFree(Some(global));
                return Err(busy());
            }
        }
    }
    // SAFETY: takes no arguments.
    Ok(unsafe { GetClipboardSequenceNumber() })
}

/// The change counter, to detect that someone else used the clipboard during a paste.
pub(super) fn sequence() -> u32 {
    // SAFETY: takes no arguments.
    unsafe { GetClipboardSequenceNumber() }
}
