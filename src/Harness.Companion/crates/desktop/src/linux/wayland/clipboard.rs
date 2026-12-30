//! What a paste does with the clipboard, whichever way it is reached: keep what was there, offer the text, send the
//! paste keys, wait until the text was taken, and put the old text back.
use crate::DesktopError;
use std::io::{Read, Write};
use std::os::fd::OwnedFd;
use std::sync::mpsc::Receiver;
use std::time::{Duration, Instant};

const REQUEST_WAIT: Duration = Duration::from_millis(1000);
/// After the clipboard service has the data it still moves through the desktop to the client, and replacing the
/// selection mid-way loses the paste. Measured sufficient at the 61,440-byte limit.
const QUIET_AFTER_REQUEST: Duration = Duration::from_millis(250);
const SELECTION_SETTLE: Duration = Duration::from_millis(150);
/// Previous clipboard contents larger than this are not kept.
const MAX_RESTORE_BYTES: usize = 4 * 1024 * 1024;
const READ_TIMEOUT: Duration = Duration::from_secs(1);
const TEXT_MIME_TYPES: [&str; 3] = ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING"];
/// KDE's marker for text a clipboard manager must not keep. Offered only with pasted text, so a tool's
/// text stays out of history, and history's newest entry stays the person's own.
const SECRET_HINT_MIME_TYPE: &str = "x-kde-passwordManagerHint";
const PASTE_MIME_TYPES: [&str; 4] = ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING", SECRET_HINT_MIME_TYPE];
pub(super) const TAKEN: &str = "something else took the clipboard during the paste";

/// What the clipboard held before a paste.
pub(crate) enum PreviousClipboard {
    Empty,
    Text { text: Vec<u8>, lost_formats: Vec<String> },
    Unrestorable(String),
}

pub(super) trait ClipboardAccess {
    fn read(&self) -> Result<PreviousClipboard, DesktopError>;
    /// Offers text; each transfer that finishes is reported on the channel.
    fn offer(&self, text: &str) -> Result<Receiver<()>, DesktopError>;
    /// Puts text back, or empties the clipboard. The inner error says why it was left as it is.
    fn restore(&self, text: Option<Vec<u8>>) -> Result<Result<(), String>, DesktopError>;
}

/// Pastes with `chord` sending the keys. Returns a note if the clipboard did not get its contents back.
pub(super) fn paste(clipboard: &impl ClipboardAccess, text: &str, chord: impl FnOnce() -> Result<(), DesktopError>) -> Result<Option<String>, DesktopError> {
    let previous = clipboard.read()?;
    let transfers = clipboard.offer(text)?;
    // Focused clients learn of the new selection asynchronously, with no signal for it; a chord sent at once
    // finds the old selection, or none.
    std::thread::sleep(SELECTION_SETTLE);
    let chord = chord();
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
    let restored = clipboard.restore(data)?;
    chord?;
    match restored {
        Ok(()) => Ok(note),
        Err(reason) => Ok(Some(format!("the clipboard was not restored: {reason}"))),
    }
}

/// The formats text is offered in.
pub(super) fn formats(pasted: bool) -> &'static [&'static str] {
    if pasted { &PASTE_MIME_TYPES } else { &TEXT_MIME_TYPES }
}

/// The format to read text in, and what is lost by keeping only that.
pub(super) fn choose_format(formats: &[String]) -> Result<(&'static str, Vec<String>), PreviousClipboard> {
    if formats.is_empty() {
        return Err(PreviousClipboard::Empty);
    }
    let Some(chosen) = TEXT_MIME_TYPES.into_iter().find(|mime_type| formats.iter().any(|format| format == mime_type)) else {
        return Err(PreviousClipboard::Unrestorable("the clipboard held no text, so its contents were not restored".into()));
    };
    let lost = formats
        .iter()
        .filter(|format| !format.starts_with("text/plain") && !matches!(format.as_str(), "UTF8_STRING" | "STRING" | "TEXT" | "COMPOUND_TEXT" | "SAVE_TARGETS" | "TARGETS" | "TIMESTAMP" | "MULTIPLE"))
        .cloned()
        .collect();
    Ok((chosen, lost))
}

/// The format to try when the clipboard's formats are not known.
pub(super) const USUAL_FORMAT: &str = TEXT_MIME_TYPES[0];

pub(super) struct Contents {
    pub data: Vec<u8>,
    /// False for the hint: a clipboard manager reading that says nothing about the target having read the text.
    pub is_text: bool,
}

/// What a program asking for `mime_type` gets, or `None` for a format that is not offered.
pub(super) fn contents_for(mime_type: &str, text: &[u8], pasted: bool) -> Option<Contents> {
    match mime_type {
        SECRET_HINT_MIME_TYPE => pasted.then(|| Contents { data: b"secret".to_vec(), is_text: false }),
        _ => TEXT_MIME_TYPES.contains(&mime_type).then(|| Contents { data: text.to_vec(), is_text: true }),
    }
}

/// Hands data to the program behind `fd`. One that reads slowly stalls only this thread, and ends it by closing the pipe.
pub(super) fn write_in_background(fd: OwnedFd, data: Vec<u8>, done: impl FnOnce(bool) + Send + 'static) {
    let spawned = std::thread::Builder::new().name("clipboard-write".into()).spawn(move || {
        let mut file = std::fs::File::from(fd);
        let success = file.write_all(&data).and_then(|()| file.flush()).is_ok();
        drop(file);
        done(success);
    });
    drop(spawned);
}

pub(super) fn read_bounded(fd: OwnedFd, lost_formats: Vec<String>) -> PreviousClipboard {
    use std::os::fd::AsRawFd;
    let mut file = std::fs::File::from(fd);
    let raw = file.as_raw_fd();
    let deadline = Instant::now() + READ_TIMEOUT;
    let mut data = Vec::new();
    let mut chunk = [0u8; 16 * 1024];
    loop {
        let remaining = deadline.saturating_duration_since(Instant::now());
        let mut poll = libc::pollfd { fd: raw, events: libc::POLLIN, revents: 0 };
        // SAFETY: `poll` is one valid pollfd for the duration of the call.
        let ready = unsafe { libc::poll(&mut poll, 1, remaining.as_millis() as libc::c_int) };
        if ready <= 0 {
            return PreviousClipboard::Unrestorable("the clipboard's owner did not answer in time, so it was not restored".into());
        }
        match file.read(&mut chunk) {
            Ok(0) => break,
            Ok(count) => {
                data.extend_from_slice(&chunk[..count]);
                if data.len() > MAX_RESTORE_BYTES {
                    return PreviousClipboard::Unrestorable(format!("the clipboard held over {MAX_RESTORE_BYTES} bytes, so it was not restored"));
                }
            }
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => {}
            Err(error) => return PreviousClipboard::Unrestorable(format!("reading the clipboard failed: {error}")),
        }
    }
    if data.is_empty() { PreviousClipboard::Empty } else { PreviousClipboard::Text { text: data, lost_formats } }
}
