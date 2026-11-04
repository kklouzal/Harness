//! The Windows clipboard for paste. Only text is saved and put back; other formats are named in the
//! note. The text is offered by delayed rendering, because a restore needs to know the target has read
//! it: `WM_RENDERFORMAT` arrives on this thread while the reader holds the clipboard open, and
//! `GetOpenClipboardWindow` names that reader. So a read by the foreground application ends the wait,
//! and the restore waits behind its open clipboard. Each format renders once, so a read by anyone else
//! spends the signal, which is why the text carries the formats that keep it out of Clipboard History
//! and why a timed wait remains for that case. Measurements: `crates/desktop/INPUT-RATES.md`.
use crate::DesktopError;
use harness_companion_protocol::errors;
use std::time::Duration;
use std::time::Instant;
use windows::Win32::Foundation::{GlobalFree, HANDLE, HGLOBAL, HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::System::DataExchange::{CloseClipboard, EmptyClipboard, EnumClipboardFormats, GetClipboardData, GetClipboardFormatNameW, GetClipboardOwner, GetOpenClipboardWindow, IsClipboardFormatAvailable, OpenClipboard, RegisterClipboardFormatW, SetClipboardData};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Memory::{GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock};
use windows::Win32::System::Ole::{CF_LOCALE, CF_OEMTEXT, CF_TEXT, CF_UNICODETEXT};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GWLP_USERDATA, GetForegroundWindow, GetWindowLongPtrW, GetWindowThreadProcessId, HWND_MESSAGE, MSG, MsgWaitForMultipleObjects, PM_REMOVE, PeekMessageW, QS_ALLINPUT, RegisterClassW, SetWindowLongPtrW, TranslateMessage, WINDOW_EX_STYLE, WINDOW_STYLE, WM_DESTROYCLIPBOARD, WM_RENDERALLFORMATS, WM_RENDERFORMAT, WNDCLASSW,
};
use windows::core::w;

const OPEN_RETRIES: u32 = 50;
const OPEN_RETRY_WAIT: Duration = Duration::from_millis(10);
/// How long a restore waits behind a reader that still has the clipboard open. An edit control holds it
/// while it inserts what it read, measured past 500 ms for 60 KB in a .NET text box.
pub(super) const RESTORE_WAIT: Duration = Duration::from_secs(3);
/// After someone other than the foreground application rendered the text there is no signal left, so
/// the target gets this long from the chord.
pub(super) const READ_WAIT: Duration = Duration::from_millis(750);
/// How long a foreground application gets to read the text before the clipboard is left as it is. A
/// restore after this would hand a slow target the old contents, which is worse than not restoring.
pub(super) const TARGET_READ_DEADLINE: Duration = Duration::from_secs(5);
const MAX_RESTORE_UNITS: usize = 2 * 1024 * 1024;

fn busy() -> DesktopError {
    DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: "another application is holding the clipboard open".into() }
}

/// An open clipboard, closed on every path.
struct Opened;

impl Opened {
    fn new() -> Result<Self, DesktopError> {
        Self::owned_by(None)
    }

    fn owned_by(owner: Option<HWND>) -> Result<Self, DesktopError> {
        Self::within(owner, OPEN_RETRIES)
    }

    fn within(owner: Option<HWND>, retries: u32) -> Result<Self, DesktopError> {
        for _ in 0..retries {
            // SAFETY: no pointers; the clipboard is closed in `Drop`.
            if unsafe { OpenClipboard(owner) }.is_ok() {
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
    let markers = history_markers();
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
        // The history markers say nothing about the contents, and a restore puts them back anyway.
        if ![CF_TEXT.0, CF_OEMTEXT.0, CF_UNICODETEXT.0, CF_LOCALE.0].contains(&(format as u16)) && !markers.contains(&format) {
            let mut name = [0u16; 128];
            // SAFETY: the buffer outlives the call.
            let length = unsafe { GetClipboardFormatNameW(format, &mut name) };
            let name = if length > 0 { String::from_utf16_lossy(&name[..length as usize]) } else { format!("format {format}") };
            // OLE's own marshalling of whoever set the clipboard, on anything copied through it: no content is in these.
            if !matches!(name.as_str(), "DataObject" | "Ole Private Data") {
                lost_formats.push(name);
            }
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

/// A movable copy of `bytes`, for handing to the clipboard, which frees it once `SetClipboardData` succeeds.
fn global_copy(bytes: &[u8]) -> Result<HGLOBAL, DesktopError> {
    // SAFETY: a plain allocation, written within its size and unlocked before anyone else sees it.
    unsafe {
        let global = GlobalAlloc(GMEM_MOVEABLE, bytes.len()).map_err(|_| busy())?;
        let pointer = GlobalLock(global).cast::<u8>();
        if pointer.is_null() {
            let _ = GlobalFree(Some(global));
            return Err(busy());
        }
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), pointer, bytes.len());
        let _ = GlobalUnlock(global);
        Ok(global)
    }
}

/// Puts `bytes` on the clipboard, which must be open on this thread or being rendered for its reader.
fn set_format(format: u32, bytes: &[u8]) -> Result<(), DesktopError> {
    let global = global_copy(bytes)?;
    // SAFETY: the handle is a movable allocation; the clipboard owns it on success and it is freed otherwise.
    unsafe {
        if SetClipboardData(format, Some(HANDLE(global.0))).is_err() {
            let _ = GlobalFree(Some(global));
            return Err(busy());
        }
    }
    Ok(())
}

fn text_bytes(units: &[u16]) -> Vec<u8> {
    units.iter().chain(std::iter::once(&0)).flat_map(|unit| unit.to_le_bytes()).collect()
}

/// The formats, documented for this purpose, that keep this item out of Clipboard History and cloud
/// sync. The agent's text may be a secret, and restored contents are already in the history once.
fn exclude_from_history() {
    let dword_zero = 0u32.to_le_bytes();
    // Advisory: an item without these still pastes, so failing to set one fails nothing.
    for format in history_markers() {
        if format != 0 {
            let _ = set_format(format, &dword_zero);
        }
    }
}

fn history_markers() -> [u32; 3] {
    // SAFETY: the names are NUL-terminated static strings.
    unsafe { [RegisterClipboardFormatW(w!("ExcludeClipboardContentFromMonitorProcessing")), RegisterClipboardFormatW(w!("CanIncludeInClipboardHistory")), RegisterClipboardFormatW(w!("CanUploadToCloudClipboard"))] }
}

/// Puts the previous contents back: `units`, or empty for `None`. The reader may still hold the clipboard.
pub(super) fn restore(units: Option<&[u16]>) -> Result<(), DesktopError> {
    let _open = Opened::within(None, (RESTORE_WAIT.as_millis() / OPEN_RETRY_WAIT.as_millis()) as u32)?;
    // SAFETY: the clipboard is open on this thread.
    unsafe { EmptyClipboard() }.map_err(|_| busy())?;
    if let Some(units) = units {
        set_format(u32::from(CF_UNICODETEXT.0), &text_bytes(units))?;
        exclude_from_history();
    }
    Ok(())
}

/// What became of offered text.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Read {
    /// The foreground application read it, after this long from the chord.
    ByTarget(Duration),
    /// Another process, or one that opened the clipboard with no window, read it first. Its process ID, if known.
    BySomeoneElse(Duration, Option<u32>),
    /// No one read it within the deadline.
    Unread,
    /// Someone replaced the clipboard, so its contents are not ours to restore.
    Replaced,
}

#[derive(Default)]
struct OfferState {
    units: Vec<u16>,
    chord_sent: Option<Instant>,
    target: Option<u32>,
    read: Option<Read>,
    replaced: bool,
}

/// Text on the clipboard, rendered when first read. A message-only window on the calling thread owns
/// it, so everything here happens on that thread while it pumps.
pub(super) struct Offer {
    window: HWND,
    /// From `Box::into_raw`. The window procedure writes through this same pointer whenever this thread
    /// pumps, so no reference to it outlives a statement here. Freed in `Drop`, after the window.
    state: *mut OfferState,
}

fn pid_of(window: HWND) -> Option<u32> {
    let mut pid = 0u32;
    // SAFETY: a valid out pointer; an invalid window leaves the zero.
    unsafe { GetWindowThreadProcessId(window, Some(&raw mut pid)) };
    (pid != 0).then_some(pid)
}

unsafe extern "system" fn owner_procedure(window: HWND, message: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    // SAFETY: GWLP_USERDATA holds the Offer's boxed state from before ownership, and it outlives the window.
    let state = unsafe { GetWindowLongPtrW(window, GWLP_USERDATA) } as *mut OfferState;
    if !state.is_null() {
        // SAFETY: only this thread touches it, and no reference is held across a call that can reenter.
        let state = unsafe { &mut *state };
        match message {
            WM_RENDERFORMAT if wparam.0 as u32 == u32::from(CF_UNICODETEXT.0) => {
                // The reader holds the clipboard open while this runs, and SetClipboardData needs no open of its own.
                let _ = set_format(u32::from(CF_UNICODETEXT.0), &text_bytes(&state.units));
                // SAFETY: takes no arguments.
                let reader = unsafe { GetOpenClipboardWindow() }.ok().and_then(pid_of);
                if state.read.is_none() {
                    state.read = Some(match state.chord_sent {
                        Some(sent) if reader.is_some() && reader == state.target => Read::ByTarget(sent.elapsed()),
                        Some(sent) => Read::BySomeoneElse(sent.elapsed(), reader),
                        None => Read::BySomeoneElse(Duration::ZERO, reader),
                    });
                }
                return LRESULT(0);
            }
            WM_RENDERALLFORMATS => {
                // Going away while still holding unrendered text: it stays on the clipboard for whoever pastes next.
                // SAFETY: the window is valid; the clipboard is closed before returning.
                if unsafe { OpenClipboard(Some(window)) }.is_ok() {
                    // SAFETY: the clipboard is open on this thread.
                    if unsafe { GetClipboardOwner() }.is_ok_and(|owner| owner == window) {
                        let _ = set_format(u32::from(CF_UNICODETEXT.0), &text_bytes(&state.units));
                    }
                    // SAFETY: opened just above.
                    let _ = unsafe { CloseClipboard() };
                }
                return LRESULT(0);
            }
            WM_DESTROYCLIPBOARD => {
                state.replaced = true;
                return LRESULT(0);
            }
            _ => {}
        }
    }
    // SAFETY: forwards the same arguments this procedure received.
    unsafe { DefWindowProcW(window, message, wparam, lparam) }
}

impl Offer {
    /// Empties the clipboard and offers `units`.
    pub fn publish(units: Vec<u16>) -> Result<Self, DesktopError> {
        let class = w!("HarnessCompanionClipboardOwner");
        // SAFETY: the class and its procedure live for the program; registering twice just fails, harmlessly.
        let window = unsafe {
            let instance = GetModuleHandleW(None).map_err(|_| busy())?;
            let description = WNDCLASSW { lpfnWndProc: Some(owner_procedure), hInstance: instance.into(), lpszClassName: class, ..Default::default() };
            RegisterClassW(&raw const description);
            CreateWindowExW(WINDOW_EX_STYLE(0), class, None, WINDOW_STYLE(0), 0, 0, 0, 0, Some(HWND_MESSAGE), None, Some(instance.into()), None)
        }
        .map_err(|error| DesktopError::Failed { code: errors::CAPABILITY_MISSING, message: format!("the clipboard owner window cannot be created: {error}") })?;
        let offer = Self { window, state: Box::into_raw(Box::new(OfferState { units, ..Default::default() })) };
        // SAFETY: the allocation outlives the window, because `Drop` destroys the window first.
        unsafe { SetWindowLongPtrW(window, GWLP_USERDATA, offer.state as isize) };
        {
            let _open = Opened::owned_by(Some(window))?;
            // SAFETY: the clipboard is open on this thread, and this window then owns it. A null handle is how
            // delayed rendering is asked for, and the call returns null for it, so it is checked by the query below.
            unsafe {
                EmptyClipboard().map_err(|_| busy())?;
                let _ = SetClipboardData(u32::from(CF_UNICODETEXT.0), None);
                if IsClipboardFormatAvailable(u32::from(CF_UNICODETEXT.0)).is_err() {
                    return Err(busy());
                }
            }
            exclude_from_history();
        }
        Ok(offer)
    }

    /// Call as the chord goes out: this is who may end the wait early.
    pub fn chord_sent(&mut self) {
        // SAFETY: takes no arguments.
        let target = pid_of(unsafe { GetForegroundWindow() });
        // SAFETY: valid until `Drop`, and nothing is pumping during this statement.
        unsafe {
            (*self.state).target = target;
            (*self.state).chord_sent = Some(Instant::now());
        }
    }

    /// Pumps until the target reads, someone replaces the clipboard, or the deadline passes.
    pub fn wait_for_read(&mut self) -> Read {
        // SAFETY: valid until `Drop`; these reads happen between pumps, on the only thread that writes.
        let sent = unsafe { (*self.state).chord_sent }.unwrap_or_else(Instant::now);
        loop {
            Self::pump(Duration::from_millis(10));
            // SAFETY: as above.
            let (replaced, read) = unsafe { ((*self.state).replaced, (*self.state).read) };
            if replaced {
                return Read::Replaced;
            }
            match read {
                Some(Read::ByTarget(after)) => return Read::ByTarget(after),
                // No signal is left, so all that remains is the timed wait.
                Some(Read::BySomeoneElse(after, reader)) if sent.elapsed() >= READ_WAIT => return Read::BySomeoneElse(after, reader),
                _ => {}
            }
            if sent.elapsed() >= TARGET_READ_DEADLINE {
                return Read::Unread;
            }
        }
    }

    fn pump(wait: Duration) {
        // SAFETY: waits on no handles and dispatches this thread's own queue, using valid message storage.
        unsafe {
            MsgWaitForMultipleObjects(None, false, wait.as_millis() as u32, QS_ALLINPUT);
            let mut message = MSG::default();
            while PeekMessageW(&raw mut message, None, 0, 0, PM_REMOVE).as_bool() {
                let _ = TranslateMessage(&raw const message);
                DispatchMessageW(&raw const message);
            }
        }
    }
}

impl Drop for Offer {
    fn drop(&mut self) {
        // SAFETY: this thread created the window; WM_RENDERALLFORMATS runs inside this call if it still owns text.
        let _ = unsafe { DestroyWindow(self.window) };
        // SAFETY: from `Box::into_raw`, and the window that used it is gone.
        drop(unsafe { Box::from_raw(self.state) });
    }
}
