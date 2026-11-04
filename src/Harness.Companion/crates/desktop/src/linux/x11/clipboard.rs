//! The `CLIPBOARD` selection for paste. A dedicated thread owns the window that serves requests, so
//! pasted and restored data stay available after the `Input` that placed them is gone. Reading the
//! previous contents runs on a short-lived connection of its own.
use super::unavailable;
use crate::DesktopError;
use std::collections::{HashSet, VecDeque};
use std::sync::mpsc::{Receiver, Sender, channel};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use x11rb::connection::Connection;
use x11rb::protocol::Event;
use x11rb::protocol::xproto::{
    Atom, AtomEnum, ClientMessageEvent, ConnectionExt as _, CreateWindowAux, EventMask, PropMode, SELECTION_NOTIFY_EVENT,
    SelectionNotifyEvent, SelectionRequestEvent, Window, WindowClass,
};
use x11rb::rust_connection::RustConnection;
use x11rb::wrapper::ConnectionExt as _;

/// Longest the reader waits for the current owner of the selection.
const READ_TIMEOUT: Duration = Duration::from_secs(1);
/// Previous contents larger than this are not kept: a selection holds them in this process's memory.
const MAX_RESTORE_BYTES: usize = 4 * 1024 * 1024;
/// How long a paste may take the target application to request the data.
const REQUEST_WAIT: Duration = Duration::from_millis(1000);
/// After the last request, quiet time before the data is replaced. Some applications ask twice.
const QUIET_AFTER_REQUEST: Duration = Duration::from_millis(100);

/// Target atoms of one connection.
#[derive(Clone, Copy)]
struct Atoms {
    clipboard: Atom,
    targets: Atom,
    timestamp: Atom,
    utf8_string: Atom,
    text: Atom,
    text_plain: Atom,
    text_plain_utf8: Atom,
    incr: Atom,
    /// KDE's marker for text a clipboard manager must not keep. Offered only with pasted text, so a
    /// tool's text stays out of history, and history's newest entry stays the person's own.
    secret_hint: Atom,
    transfer: Atom,
    wake: Atom,
}

impl Atoms {
    fn intern(conn: &RustConnection) -> Result<Self, DesktopError> {
        let atom = |name: &str| -> Result<Atom, DesktopError> { Ok(conn.intern_atom(false, name.as_bytes()).map_err(unavailable)?.reply().map_err(unavailable)?.atom) };
        Ok(Self {
            clipboard: atom("CLIPBOARD")?,
            targets: atom("TARGETS")?,
            timestamp: atom("TIMESTAMP")?,
            utf8_string: atom("UTF8_STRING")?,
            text: atom("TEXT")?,
            text_plain: atom("text/plain")?,
            text_plain_utf8: atom("text/plain;charset=utf-8")?,
            incr: atom("INCR")?,
            secret_hint: atom("x-kde-passwordManagerHint")?,
            transfer: atom("HARNESS_COMPANION_CLIPBOARD")?,
            wake: atom("HARNESS_COMPANION_WAKE")?,
        })
    }
}

fn create_window(conn: &RustConnection, screen_number: usize) -> Result<Window, DesktopError> {
    let window = conn.generate_id().map_err(unavailable)?;
    let screen = &conn.setup().roots[screen_number];
    conn.create_window(
        0,
        window,
        screen.root,
        -10,
        -10,
        1,
        1,
        0,
        WindowClass::INPUT_ONLY,
        0,
        &CreateWindowAux::new().event_mask(EventMask::PROPERTY_CHANGE),
    )
    .map_err(unavailable)?
    .check()
    .map_err(unavailable)?;
    Ok(window)
}

/// What the clipboard held before a paste.
pub(super) enum Previous {
    Empty,
    /// Text that can be served again. `lost_formats` names other formats it also had.
    Text { text: Vec<u8>, lost_formats: Vec<String> },
    /// Nothing that can be restored; the string says why.
    Unrestorable(String),
}

/// Reads the current `CLIPBOARD` contents as text, bounded in time and size.
pub(super) fn read_clipboard(display: &str) -> Result<Previous, DesktopError> {
    let (conn, screen_number) = RustConnection::connect(Some(display)).map_err(unavailable)?;
    let atoms = Atoms::intern(&conn)?;
    let window = create_window(&conn, screen_number)?;
    let owner = conn.get_selection_owner(atoms.clipboard).map_err(unavailable)?.reply().map_err(unavailable)?.owner;
    if owner == x11rb::NONE {
        return Ok(Previous::Empty);
    }
    let deadline = Instant::now() + READ_TIMEOUT;
    let Some(targets) = convert(&conn, window, &atoms, atoms.targets, deadline)? else {
        return Ok(Previous::Unrestorable("the clipboard's owner did not answer in time, so it was not restored".into()));
    };
    let offered: Vec<Atom> = targets.chunks_exact(4).map(|bytes| u32::from_ne_bytes(bytes.try_into().unwrap())).collect();
    let text_targets = [atoms.utf8_string, atoms.text_plain_utf8];
    let Some(&target) = text_targets.iter().find(|target| offered.contains(target)) else {
        return Ok(Previous::Unrestorable("the clipboard held no UTF-8 text, so its contents were not restored".into()));
    };
    let Some(text) = convert(&conn, window, &atoms, target, deadline)? else {
        return Ok(Previous::Unrestorable("the clipboard's owner did not answer in time, so it was not restored".into()));
    };
    if text.len() > MAX_RESTORE_BYTES {
        return Ok(Previous::Unrestorable(format!("the clipboard held over {MAX_RESTORE_BYTES} bytes, so it was not restored")));
    }
    let known: HashSet<Atom> = [
        atoms.targets,
        atoms.timestamp,
        atoms.utf8_string,
        atoms.text,
        atoms.text_plain,
        atoms.text_plain_utf8,
        atoms.secret_hint,
        AtomEnum::STRING.into(),
    ]
    .into_iter()
    .collect();
    let mut lost_formats = Vec::new();
    for atom in offered.into_iter().filter(|atom| !known.contains(atom)) {
        let name = conn.get_atom_name(atom).map_err(unavailable)?.reply().map_err(unavailable)?;
        let name = String::from_utf8_lossy(&name.name).into_owned();
        // Meta targets and legacy text aliases carry nothing the text does not.
        if !matches!(name.as_str(), "MULTIPLE" | "SAVE_TARGETS" | "DELETE" | "COMPOUND_TEXT" | "SAVE_TARGETS\0") {
            lost_formats.push(name);
        }
    }
    Ok(Previous::Text { text, lost_formats })
}

/// One `ConvertSelection`, following `INCR` when the owner uses it. `None` on timeout or refusal.
fn convert(conn: &RustConnection, window: Window, atoms: &Atoms, target: Atom, deadline: Instant) -> Result<Option<Vec<u8>>, DesktopError> {
    conn.delete_property(window, atoms.transfer).map_err(unavailable)?;
    conn.convert_selection(window, atoms.clipboard, target, atoms.transfer, x11rb::CURRENT_TIME).map_err(unavailable)?;
    conn.flush().map_err(unavailable)?;
    loop {
        match next_event(conn, deadline)? {
            None => return Ok(None),
            Some(Event::SelectionNotify(notify)) if notify.selection == atoms.clipboard && notify.target == target => {
                if notify.property == x11rb::NONE {
                    return Ok(None);
                }
                break;
            }
            Some(_) => {}
        }
    }
    let reply = conn.get_property(true, window, atoms.transfer, AtomEnum::ANY, 0, u32::MAX / 4).map_err(unavailable)?.reply().map_err(unavailable)?;
    if reply.type_ != atoms.incr {
        return Ok(Some(reply.value));
    }
    // ICCCM incremental transfer: each deleted property prompts the next chunk; empty ends it.
    let mut data = Vec::new();
    loop {
        match next_event(conn, deadline)? {
            None => return Ok(None),
            Some(Event::PropertyNotify(notify)) if notify.atom == atoms.transfer && notify.state == x11rb::protocol::xproto::Property::NEW_VALUE => {
                let chunk = conn.get_property(true, window, atoms.transfer, AtomEnum::ANY, 0, u32::MAX / 4).map_err(unavailable)?.reply().map_err(unavailable)?;
                conn.flush().map_err(unavailable)?;
                if chunk.value.is_empty() {
                    return Ok(Some(data));
                }
                data.extend_from_slice(&chunk.value);
                if data.len() > MAX_RESTORE_BYTES {
                    // The owner's remaining chunks go nowhere and it gives up by itself.
                    return Ok(Some(data));
                }
            }
            Some(_) => {}
        }
    }
}

fn next_event(conn: &RustConnection, deadline: Instant) -> Result<Option<Event>, DesktopError> {
    loop {
        if let Some(event) = conn.poll_for_event().map_err(unavailable)? {
            return Ok(Some(event));
        }
        if Instant::now() >= deadline {
            return Ok(None);
        }
        std::thread::sleep(Duration::from_millis(2));
    }
}

/// Requests the thread serves, delivered with a wake-up client message.
enum Command {
    /// Own the selection with this text; reports request activity through the `Served` value.
    Offer(Vec<u8>, Arc<Served>, Sender<Result<(), String>>),
    /// Replace or release what is offered, if the selection is still ours.
    Restore(Option<Vec<u8>>, Sender<RestoreResult>),
}

enum RestoreResult {
    Restored,
    LostOwnership,
}

/// Progress of the offered text, read by the waiting paste.
#[derive(Default)]
pub(super) struct Served {
    last_request: Mutex<Option<Instant>>,
}

pub(crate) struct ClipboardOwner {
    conn: Arc<RustConnection>,
    window: Window,
    wake: Atom,
    commands: Sender<Command>,
    thread: std::thread::JoinHandle<()>,
    /// One paste at a time on this backend.
    paste: Mutex<()>,
}

impl ClipboardOwner {
    pub fn start(display: &str) -> Result<Self, DesktopError> {
        let (conn, screen_number) = RustConnection::connect(Some(display)).map_err(unavailable)?;
        let atoms = Atoms::intern(&conn)?;
        let window = create_window(&conn, screen_number)?;
        conn.flush().map_err(unavailable)?;
        let conn = Arc::new(conn);
        let (commands, receiver) = channel();
        let thread_conn = conn.clone();
        let thread = std::thread::Builder::new()
            .name("x11-clipboard".into())
            .spawn(move || serve(&thread_conn, window, atoms, &receiver))
            .map_err(|error| unavailable(format!("cannot start the clipboard thread: {error}")))?;
        Ok(Self { conn, window, wake: atoms.wake, commands, thread, paste: Mutex::new(()) })
    }

    pub fn is_alive(&self) -> bool {
        !self.thread.is_finished()
    }

    fn send(&self, command: Command) -> Result<(), DesktopError> {
        self.commands.send(command).map_err(|_| unavailable("the clipboard thread stopped"))?;
        let event = ClientMessageEvent::new(32, self.window, self.wake, [0u32; 5]);
        self.conn.send_event(false, self.window, EventMask::NO_EVENT, event).map_err(unavailable)?;
        self.conn.flush().map_err(unavailable)
    }

    /// Takes the selection with `text`.
    pub fn offer(&self, text: String) -> Result<Arc<Served>, DesktopError> {
        let _paste = self.paste.lock().unwrap();
        let served = Arc::new(Served::default());
        let (reply, receive) = channel();
        self.send(Command::Offer(text.into_bytes(), served.clone(), reply))?;
        receive
            .recv_timeout(Duration::from_secs(2))
            .map_err(|_| unavailable("the clipboard thread did not answer"))?
            .map_err(unavailable)?;
        Ok(served)
    }

    /// Waits for the target to fetch the text, then puts `previous` back. The result is a note when
    /// restoration did not fully happen.
    pub fn restore(&self, previous: Previous, served: Arc<Served>) -> Result<Option<String>, DesktopError> {
        let started = Instant::now();
        loop {
            let last = *served.last_request.lock().unwrap();
            let done = match last {
                Some(last) => last.elapsed() >= QUIET_AFTER_REQUEST,
                None => started.elapsed() >= REQUEST_WAIT,
            };
            if done || started.elapsed() >= REQUEST_WAIT * 3 {
                break;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
        let (data, note) = match previous {
            Previous::Empty => (None, None),
            Previous::Text { text, lost_formats } => {
                let note = (!lost_formats.is_empty()).then(|| format!("the clipboard was restored as text only; these formats were lost: {}", lost_formats.join(", ")));
                (Some(text), note)
            }
            Previous::Unrestorable(reason) => (None, Some(reason)),
        };
        let (reply, receive) = channel();
        self.send(Command::Restore(data, reply))?;
        match receive.recv_timeout(Duration::from_secs(2)).map_err(|_| unavailable("the clipboard thread did not answer"))? {
            RestoreResult::Restored => Ok(note),
            RestoreResult::LostOwnership => Ok(Some("something else took the clipboard during the paste, so it was not restored".into())),
        }
    }
}

fn serve(conn: &RustConnection, window: Window, atoms: Atoms, commands: &Receiver<Command>) {
    let mut offered: Option<Vec<u8>> = None;
    let mut served: Option<Arc<Served>> = None;
    // True while `offered` is pasted text and not the person's restored contents.
    let mut pasted = false;
    // Events read while waiting for the stamp below, handled in order afterwards.
    let mut queued: VecDeque<Event> = VecDeque::new();
    // The time of a property change on our window, the correct stamp for taking ownership.
    let stamp = |conn: &RustConnection, queued: &mut VecDeque<Event>| -> Result<u32, x11rb::errors::ReplyOrIdError> {
        conn.change_property8(PropMode::APPEND, window, atoms.transfer, AtomEnum::STRING, &[])?;
        conn.flush()?;
        loop {
            match conn.wait_for_event()? {
                Event::PropertyNotify(notify) => return Ok(notify.time),
                other => queued.push_back(other),
            }
        }
    };
    loop {
        let event = match queued.pop_front() {
            Some(event) => event,
            None => match conn.wait_for_event() {
                Ok(event) => event,
                Err(_) => return,
            },
        };
        match event {
            Event::ClientMessage(message) if message.type_ == atoms.wake => {
                while let Ok(command) = commands.try_recv() {
                    match command {
                        Command::Offer(text, progress, reply) => {
                            let outcome = stamp(conn, &mut queued)
                                .map_err(|error| error.to_string())
                                .and_then(|time| take_selection(conn, window, atoms.clipboard, time));
                            if outcome.is_ok() {
                                offered = Some(text);
                                served = Some(progress);
                                pasted = true;
                            }
                            let _ = reply.send(outcome);
                        }
                        Command::Restore(data, reply) => {
                            let result = if offered.is_none() {
                                RestoreResult::LostOwnership
                            } else {
                                if data.is_none() {
                                    let _ = conn.set_selection_owner(x11rb::NONE, atoms.clipboard, x11rb::CURRENT_TIME);
                                    let _ = conn.flush();
                                }
                                offered = data;
                                served = None;
                                pasted = false;
                                RestoreResult::Restored
                            };
                            let _ = reply.send(result);
                        }
                    }
                }
            }
            Event::SelectionClear(clear) if clear.selection == atoms.clipboard => {
                offered = None;
                served = None;
                pasted = false;
            }
            Event::SelectionRequest(request) if request.selection == atoms.clipboard => {
                if let Some(progress) = &served {
                    *progress.last_request.lock().unwrap() = Some(Instant::now());
                }
                if answer(conn, &atoms, &request, offered.as_deref(), pasted).is_err() {
                    return;
                }
            }
            _ => {}
        }
    }
}

fn take_selection(conn: &RustConnection, window: Window, selection: Atom, time: u32) -> Result<(), String> {
    conn.set_selection_owner(window, selection, time).map_err(|error| error.to_string())?;
    let owner = conn.get_selection_owner(selection).map_err(|error| error.to_string())?.reply().map_err(|error| error.to_string())?.owner;
    if owner == window { Ok(()) } else { Err("another client kept the clipboard".into()) }
}

fn answer(conn: &RustConnection, atoms: &Atoms, request: &SelectionRequestEvent, data: Option<&[u8]>, pasted: bool) -> Result<(), x11rb::errors::ConnectionError> {
    // ICCCM: an obsolete client passes no property and means the target.
    let property = if request.property == x11rb::NONE { request.target } else { request.property };
    let string_atom: Atom = AtomEnum::STRING.into();
    let delivered = match data {
        None => false,
        Some(_) if request.target == atoms.targets => {
            let mut targets = vec![atoms.targets, atoms.timestamp, atoms.utf8_string, atoms.text_plain_utf8, atoms.text, atoms.text_plain, string_atom];
            if pasted {
                targets.push(atoms.secret_hint);
            }
            conn.change_property32(PropMode::REPLACE, request.requestor, property, AtomEnum::ATOM, &targets)?;
            true
        }
        Some(_) if pasted && request.target == atoms.secret_hint => {
            conn.change_property8(PropMode::REPLACE, request.requestor, property, request.target, b"secret")?;
            true
        }
        Some(_) if request.target == atoms.timestamp => {
            conn.change_property32(PropMode::REPLACE, request.requestor, property, AtomEnum::INTEGER, &[request.time])?;
            true
        }
        Some(data) if [atoms.utf8_string, atoms.text_plain_utf8].contains(&request.target) => {
            conn.change_property8(PropMode::REPLACE, request.requestor, property, request.target, data)?;
            true
        }
        // The legacy targets are ASCII or Latin-1; refuse them rather than garble other text.
        Some(data) if data.is_ascii() && [atoms.text, atoms.text_plain, string_atom].contains(&request.target) => {
            conn.change_property8(PropMode::REPLACE, request.requestor, property, string_atom, data)?;
            true
        }
        Some(_) => false,
    };
    let notify = SelectionNotifyEvent {
        response_type: SELECTION_NOTIFY_EVENT,
        sequence: 0,
        time: request.time,
        requestor: request.requestor,
        selection: request.selection,
        target: request.target,
        property: if delivered { property } else { x11rb::NONE },
    };
    conn.send_event(false, request.requestor, EventMask::NO_EVENT, notify)?;
    conn.flush()
}
