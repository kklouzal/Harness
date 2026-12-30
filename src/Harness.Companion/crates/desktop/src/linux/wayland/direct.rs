//! Direct control: keyboard, pointer and clipboard through the compositor's own protocols, for a desktop whose portal
//! shares the screen but takes no input, such as Hyprland and Sway. Nothing on the desktop asks a person first, so one
//! exists only while `Shared` allows it: switched on at this device, and with the screen shared. Dropping it lets go of
//! everything it holds and takes its keyboard, pointer and clipboard contents off the desktop.
use super::PortalStream;
use super::clipboard::{self, PreviousClipboard};
use super::keymap::{self, Keymap, Placed, Stroke};
use crate::{Button, DesktopError};
use harness_companion_protocol::errors;
use std::collections::HashMap;
use std::io::Write;
use std::os::fd::{AsFd, AsRawFd, FromRawFd, OwnedFd};
use std::os::unix::net::UnixStream;
use std::sync::mpsc::Sender;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use wayland_client::backend::{ObjectId, WaylandError};
use wayland_client::globals::{GlobalList, GlobalListContents, registry_queue_init};
use wayland_client::protocol::wl_output::{self, WlOutput};
use wayland_client::protocol::wl_pointer::{Axis, AxisSource, ButtonState};
use wayland_client::protocol::wl_registry::{self, WlRegistry};
use wayland_client::protocol::wl_seat::{self, WlSeat};
use wayland_client::{Connection, Dispatch, EventQueue, Proxy, QueueHandle, event_created_child};
use wayland_protocols::ext::data_control::v1::client::ext_data_control_device_v1::{self, ExtDataControlDeviceV1};
use wayland_protocols::ext::data_control::v1::client::ext_data_control_manager_v1::{self, ExtDataControlManagerV1};
use wayland_protocols::ext::data_control::v1::client::ext_data_control_offer_v1::{self, ExtDataControlOfferV1};
use wayland_protocols::ext::data_control::v1::client::ext_data_control_source_v1::{self, ExtDataControlSourceV1};
use wayland_protocols::xdg::xdg_output::zv1::client::zxdg_output_manager_v1::{self, ZxdgOutputManagerV1};
use wayland_protocols::xdg::xdg_output::zv1::client::zxdg_output_v1::{self, ZxdgOutputV1};
use wayland_protocols_misc::zwp_virtual_keyboard_v1::client::zwp_virtual_keyboard_manager_v1::{self, ZwpVirtualKeyboardManagerV1};
use wayland_protocols_misc::zwp_virtual_keyboard_v1::client::zwp_virtual_keyboard_v1::{self, ZwpVirtualKeyboardV1};
use wayland_protocols_wlr::virtual_pointer::v1::client::zwlr_virtual_pointer_manager_v1::{self, ZwlrVirtualPointerManagerV1};
use wayland_protocols_wlr::virtual_pointer::v1::client::zwlr_virtual_pointer_v1::{self, ZwlrVirtualPointerV1};

/// Which screen a pointer belongs to came with version 2, and without it no position can be right on every layout.
const POINTER_VERSION: u32 = 2;
/// Kernel codes of the pointer buttons.
const BTN_LEFT: u32 = 0x110;
const BTN_RIGHT: u32 = 0x111;
const BTN_MIDDLE: u32 = 0x112;
/// How far one wheel click scrolls, as libinput reports it to compositors.
const WHEEL_CLICK: f64 = 15.0;
/// `XKB_V1` in `wl_keyboard`.
const KEYMAP_FORMAT: u32 = 1;
/// Longest the compositor may take to answer a new connection.
const START_WAIT: Duration = Duration::from_secs(5);
const PRESSED: u32 = 1;
const RELEASED: u32 = 0;

fn failed(reason: impl std::fmt::Display) -> DesktopError {
    DesktopError::Failed { code: errors::INPUT_FAILED, message: format!("direct control of the desktop failed: {reason}") }
}

/// Whether the compositor takes a virtual keyboard and pointer from any program. Creates neither.
pub(super) fn offered() -> bool {
    let Ok(connection) = Connection::connect_to_env() else { return false };
    let Ok((globals, _)) = registry_queue_init::<Events>(&connection) else { return false };
    globals.contents().with_list(|list| {
        let version = |interface: &str| list.iter().find(|global| global.interface == interface).map_or(0, |global| global.version);
        version(ZwpVirtualKeyboardManagerV1::interface().name) >= 1 && version(ZwlrVirtualPointerManagerV1::interface().name) >= POINTER_VERSION
    })
}

/// One screen of the compositor.
struct Output {
    /// The registry's number for it, which is never used again after it goes.
    id: u32,
    output: WlOutput,
    logical: Option<ZxdgOutputV1>,
    name: Option<String>,
    position: Option<(i32, i32)>,
}

/// Text this connection offers as the clipboard's contents.
struct Offered {
    source: ExtDataControlSourceV1,
    text: Vec<u8>,
    /// Told when a transfer finishes. Set for a paste, whose text no clipboard manager should keep.
    transfers: Option<Sender<()>>,
}

/// What the compositor has said, shared between its thread and the calls.
#[derive(Default)]
struct Seen {
    outputs: Vec<Output>,
    /// The clipboard's contents when another program holds them, and the formats they come in.
    selection: Option<(ExtDataControlOfferV1, Vec<String>)>,
    offered: Option<Offered>,
    /// Why the connection ended.
    ended: Option<String>,
}

pub(super) struct DirectControl {
    connection: Connection,
    queue: QueueHandle<Events>,
    seen: Arc<Mutex<Seen>>,
    seat: WlSeat,
    keyboard: ZwpVirtualKeyboardV1,
    keymap: Keymap,
    pointers: ZwlrVirtualPointerManagerV1,
    /// For buttons and scrolling, which happen where the pointer is.
    pointer: ZwlrVirtualPointerV1,
    /// For motion, one for each screen it has moved on.
    screen_pointers: HashMap<u32, ZwlrVirtualPointerV1>,
    clipboard: Option<(ExtDataControlManagerV1, ExtDataControlDeviceV1)>,
    held_keys: Vec<u32>,
    held_buttons: Vec<u32>,
    /// Lock modifiers switched on with this keyboard.
    locked: u32,
    /// Ends the event thread when this side closes.
    _alive: UnixStream,
}

impl DirectControl {
    pub fn start() -> Result<Self, DesktopError> {
        Self::start_within(Connection::connect_to_env().map_err(failed)?, START_WAIT)
    }

    /// The library waits for the compositor without a limit, and the caller holds the lock that turning direct control off
    /// needs. So a thread of its own waits, and ends with the connection when the answer takes too long.
    fn start_within(connection: Connection, limit: Duration) -> Result<Self, DesktopError> {
        let socket = UnixStream::from(connection.backend().poll_fd().try_clone_to_owned().map_err(failed)?);
        let (started, wait) = std::sync::mpsc::channel();
        std::thread::Builder::new()
            .name("direct-control-start".into())
            .spawn(move || {
                let _ = started.send(Self::start_on(connection));
            })
            .map_err(failed)?;
        wait.recv_timeout(limit).unwrap_or_else(|_| {
            let _ = socket.shutdown(std::net::Shutdown::Both);
            Err(failed("the desktop's compositor does not answer"))
        })
    }

    fn start_on(connection: Connection) -> Result<Self, DesktopError> {
        let (globals, mut queue) = registry_queue_init::<Events>(&connection).map_err(failed)?;
        let handle = queue.handle();
        let seat: WlSeat = globals.bind(&handle, 1..=1, ()).map_err(failed)?;
        let keyboards: ZwpVirtualKeyboardManagerV1 = globals.bind(&handle, 1..=1, ()).map_err(failed)?;
        let pointers: ZwlrVirtualPointerManagerV1 = globals.bind(&handle, POINTER_VERSION..=POINTER_VERSION, ()).map_err(failed)?;
        let clipboard = globals.bind::<ExtDataControlManagerV1, _, _>(&handle, 1..=1, ()).ok().map(|manager| {
            let device = manager.get_data_device(&seat, &handle, ());
            (manager, device)
        });

        let seen = Arc::new(Mutex::new(Seen::default()));
        let mut events = Events { seen: seen.clone(), layout: globals.bind(&handle, 2..=3, ()).ok(), offers: HashMap::new() };
        events.add_outputs(&globals, &handle);
        // The first answers bring the objects the second ones describe: screens, and the clipboard's formats.
        for _ in 0..2 {
            queue.roundtrip(&mut events).map_err(failed)?;
        }

        let keyboard = keyboards.create_virtual_keyboard(&seat, &handle, ());
        let pointer = pointers.create_virtual_pointer(Some(&seat), &handle, ());
        let (alive, ended) = UnixStream::pair().map_err(failed)?;
        std::thread::Builder::new().name("direct-control".into()).spawn(move || follow(queue, events, &ended)).map_err(failed)?;
        let control = Self {
            connection,
            queue: handle,
            seen,
            seat,
            keyboard,
            keymap: Keymap::new(),
            pointers,
            pointer,
            screen_pointers: HashMap::new(),
            clipboard,
            held_keys: Vec::new(),
            held_buttons: Vec::new(),
            locked: 0,
            _alive: alive,
        };
        control.send_keymap()?;
        Ok(control)
    }

    pub fn has_ended(&self) -> bool {
        self.seen.lock().unwrap().ended.is_some()
    }

    /// Requests are only queued until this.
    fn flush(&self) -> Result<(), DesktopError> {
        if let Some(reason) = &self.seen.lock().unwrap().ended {
            return Err(failed(reason));
        }
        loop {
            match self.connection.flush() {
                Err(WaylandError::Io(error)) if error.kind() == std::io::ErrorKind::WouldBlock => {
                    let mut poll = libc::pollfd { fd: self.connection.backend().poll_fd().as_raw_fd(), events: libc::POLLOUT, revents: 0 };
                    // SAFETY: `poll` is one valid pollfd for the duration of the call.
                    if unsafe { libc::poll(&mut poll, 1, 1000) } <= 0 {
                        return Err(failed("the compositor stopped reading"));
                    }
                }
                other => return other.map_err(failed),
            }
        }
    }

    // ---- Pointer --------------------------------------------------------------------------------

    /// Moves to a place on a shared screen, given with the size of the screen in the same units.
    pub fn move_to(&mut self, stream: &PortalStream, at: (u32, u32), size: (u32, u32)) -> Result<(), DesktopError> {
        let (id, output) = {
            let seen = self.seen.lock().unwrap();
            let known: Vec<_> = seen.outputs.iter().map(|output| (output.name.as_deref(), output.position)).collect();
            let index = output_of(stream, &known, crate::linux::desktop_is("Hyprland")).ok_or_else(|| DesktopError::Failed {
                code: errors::CAPABILITY_MISSING,
                message: "the desktop did not say which of its screens is shared, so the pointer cannot be placed; typing and the pointer where it is still work".into(),
            })?;
            self.screen_pointers.retain(|id, _| seen.outputs.iter().any(|output| output.id == *id));
            (seen.outputs[index].id, seen.outputs[index].output.clone())
        };
        let pointer = self.screen_pointers.entry(id).or_insert_with(|| self.pointers.create_virtual_pointer_with_output(Some(&self.seat), Some(&output), &self.queue, ()));
        pointer.motion_absolute(now(), at.0, at.1, size.0, size.1);
        pointer.frame();
        self.flush()
    }

    pub fn button(&mut self, button: Button, down: bool) -> Result<(), DesktopError> {
        let code = match button {
            Button::Left => BTN_LEFT,
            Button::Right => BTN_RIGHT,
            Button::Middle => BTN_MIDDLE,
        };
        self.button_event(code, down);
        self.flush()
    }

    fn button_event(&mut self, code: u32, down: bool) {
        self.pointer.button(now(), code, if down { ButtonState::Pressed } else { ButtonState::Released });
        self.pointer.frame();
        self.held_buttons.retain(|held| *held != code);
        if down {
            self.held_buttons.push(code);
        }
    }

    pub fn scroll_clicks(&mut self, dx: i32, dy: i32) -> Result<(), DesktopError> {
        for (axis, clicks) in [(Axis::VerticalScroll, dy), (Axis::HorizontalScroll, dx)] {
            let one = clicks.signum();
            // Each click is an event of its own, as from a real wheel: Hyprland takes several in one event for one click.
            for _ in 0..clicks.unsigned_abs() {
                self.pointer.axis_discrete(now(), axis, f64::from(one) * WHEEL_CLICK, one);
                self.pointer.axis_source(AxisSource::Wheel);
                self.pointer.frame();
            }
        }
        self.flush()
    }

    pub fn scroll_pixels(&mut self, dx: i32, dy: i32) -> Result<(), DesktopError> {
        for (axis, pixels) in [(Axis::VerticalScroll, dy), (Axis::HorizontalScroll, dx)] {
            if pixels != 0 {
                self.pointer.axis(now(), axis, f64::from(pixels));
                // Compositors keep the source with the axis named last.
                self.pointer.axis_source(AxisSource::Continuous);
            }
        }
        self.pointer.frame();
        self.flush()
    }

    // ---- Keyboard -------------------------------------------------------------------------------

    fn send_keymap(&self) -> Result<(), DesktopError> {
        let mut text = self.keymap.text().into_bytes();
        text.push(0);
        // SAFETY: the name is a NUL-terminated literal, and the result is checked before it is owned.
        let file = unsafe { libc::memfd_create(c"harness-keymap".as_ptr(), libc::MFD_CLOEXEC) };
        if file < 0 {
            return Err(failed(std::io::Error::last_os_error()));
        }
        // SAFETY: a new descriptor that nothing else owns.
        let mut file = std::fs::File::from(unsafe { OwnedFd::from_raw_fd(file) });
        file.write_all(&text).map_err(failed)?;
        self.keyboard.keymap(KEYMAP_FORMAT, file.as_fd(), text.len() as u32);
        self.send_modifiers();
        self.flush()
    }

    /// The compositor takes what these say, not what the keys that are down would mean.
    fn send_modifiers(&self) {
        let held = self.held_keys.iter().map(|code| keymap::modifier_of(*code)).fold(0, |all, one| all | one) & !(keymap::LOCK | keymap::NUM_LOCK);
        self.keyboard.modifiers(held, 0, self.locked, 0);
    }

    pub fn key(&mut self, code: u32, down: bool) -> Result<(), DesktopError> {
        self.key_event(code, down);
        self.flush()
    }

    fn key_event(&mut self, code: u32, down: bool) {
        self.keyboard.key(now(), code, if down { PRESSED } else { RELEASED });
        let again = self.held_keys.contains(&code);
        self.held_keys.retain(|held| *held != code);
        if down {
            self.held_keys.push(code);
            if !again {
                self.locked ^= keymap::modifier_of(code) & (keymap::LOCK | keymap::NUM_LOCK);
            }
        }
        if keymap::modifier_of(code) != 0 {
            self.send_modifiers();
        }
    }

    /// Lets go of the modifiers being held, for text that has to come out as it is. Returns them for `hold_keys`.
    pub fn release_modifiers(&mut self) -> Result<Vec<u32>, DesktopError> {
        let held: Vec<u32> = self.held_keys.iter().copied().filter(|code| keymap::modifier_of(*code) != 0).collect();
        for &code in &held {
            self.key_event(code, false);
        }
        self.flush()?;
        Ok(held)
    }

    pub fn hold_keys(&mut self, codes: &[u32]) -> Result<(), DesktopError> {
        for &code in codes {
            self.key_event(code, true);
        }
        self.flush()
    }

    /// Gives every character of a piece of text a key. `Some` asks for a pause first, and then to be asked again.
    pub fn prepare(&mut self, text: &[char]) -> Result<Option<Duration>, DesktopError> {
        match self.keymap.place(text, Instant::now()) {
            Placed::Ready => Ok(None),
            Placed::Changed => self.send_keymap().map(|()| None),
            Placed::Wait(pause) => Ok(Some(pause)),
        }
    }

    /// Types one character of the text prepared last, whatever is held or locked.
    pub fn character(&mut self, character: char) -> Result<(), DesktopError> {
        let Some(Stroke { code, modifiers }) = self.keymap.stroke(character, Instant::now()) else {
            return Err(crate::keys::untypable(character));
        };
        // As a person would: some programs, such as a remote desktop's viewer, look at the keys alone.
        let shift = crate::keys::lookup("SHIFT")?.evdev;
        if modifiers & keymap::SHIFT != 0 {
            self.keyboard.key(now(), shift, PRESSED);
        }
        self.keyboard.modifiers(modifiers, 0, 0, 0);
        self.keyboard.key(now(), code, PRESSED);
        self.keyboard.key(now(), code, RELEASED);
        if modifiers & keymap::SHIFT != 0 {
            self.keyboard.key(now(), shift, RELEASED);
        }
        self.send_modifiers();
        self.flush()
    }

    // ---- Clipboard ------------------------------------------------------------------------------

    pub fn has_clipboard(&self) -> bool {
        self.clipboard.is_some()
    }

    /// Where the clipboard's contents can be read, unless they are known already. Reading takes as long as the program
    /// that holds them does, so the caller does it.
    pub fn read_selection(&self) -> Result<Result<(OwnedFd, Vec<String>), PreviousClipboard>, DesktopError> {
        let source = {
            let seen = self.seen.lock().unwrap();
            if let Some(offered) = &seen.offered {
                return Ok(Err(PreviousClipboard::Text { text: offered.text.clone(), lost_formats: Vec::new() }));
            }
            let Some((offer, formats)) = &seen.selection else { return Ok(Err(PreviousClipboard::Empty)) };
            let (format, lost) = match clipboard::choose_format(formats) {
                Ok(chosen) => chosen,
                Err(previous) => return Ok(Err(previous)),
            };
            let (read, write) = std::io::pipe().map_err(failed)?;
            offer.receive(format.to_owned(), write.as_fd());
            (OwnedFd::from(read), lost)
        };
        self.flush()?;
        Ok(Ok(source))
    }

    /// Whether the clipboard still has the contents this connection gave it.
    pub fn holds_clipboard(&self) -> bool {
        self.seen.lock().unwrap().offered.is_some()
    }

    /// Makes `text` the clipboard's contents, or empties it.
    pub fn set_selection(&self, text: Option<Vec<u8>>, transfers: Option<Sender<()>>) -> Result<(), DesktopError> {
        let Some((manager, device)) = &self.clipboard else { return Err(failed("the compositor gives no access to the clipboard")) };
        let offered = text.map(|text| {
            let source = manager.create_data_source(&self.queue, ());
            for format in clipboard::formats(transfers.is_some()) {
                source.offer((*format).to_owned());
            }
            Offered { source, text, transfers }
        });
        {
            let mut seen = self.seen.lock().unwrap();
            device.set_selection(offered.as_ref().map(|offered| &offered.source));
            // Its `cancelled` event still destroys the one this replaces.
            seen.offered = offered;
        }
        self.flush()
    }

    /// Lets go of everything still held.
    pub fn release_all(&mut self) {
        for code in std::mem::take(&mut self.held_buttons) {
            self.button_event(code, false);
        }
        for code in self.held_keys.clone() {
            self.key_event(code, false);
        }
        self.locked = 0;
        self.send_modifiers();
        let _ = self.flush();
    }
}

impl Drop for DirectControl {
    fn drop(&mut self) {
        self.release_all();
        self.keyboard.destroy();
        self.pointer.destroy();
        for pointer in self.screen_pointers.values() {
            pointer.destroy();
        }
        // The connection itself ends with the event thread, a moment later.
        let _ = self.connection.flush();
    }
}

type NameAndPosition<'a> = (Option<&'a str>, Option<(i32, i32)>);

/// Which of the compositor's screens a shared one is: by the name the portal passes on,
/// by its position, or because there is only one. `names_only` is for Hyprland, whose portal puts every screen at 0,0.
fn output_of(stream: &PortalStream, outputs: &[NameAndPosition<'_>], names_only: bool) -> Option<usize> {
    if let Some(name) = &stream.output {
        return outputs.iter().position(|(known, _)| *known == Some(name));
    }
    if outputs.len() == 1 {
        return Some(0);
    }
    let mut here = outputs.iter().enumerate().filter(|(_, (_, position))| !names_only && *position == Some((stream.x, stream.y)));
    here.next().map(|(index, _)| index).filter(|_| here.next().is_none())
}

/// Milliseconds of the clock compositors stamp real input with.
fn now() -> u32 {
    let mut time = libc::timespec { tv_sec: 0, tv_nsec: 0 };
    // SAFETY: `time` is valid for the call, which cannot fail for this clock.
    unsafe { libc::clock_gettime(libc::CLOCK_MONOTONIC, &mut time) };
    (time.tv_sec * 1000 + time.tv_nsec / 1_000_000) as u32
}

// ---- Events -------------------------------------------------------------------------------------

struct Events {
    seen: Arc<Mutex<Seen>>,
    layout: Option<ZxdgOutputManagerV1>,
    /// Formats of offers the compositor has not made the selection yet.
    offers: HashMap<ObjectId, Vec<String>>,
}

/// Handles events until the connection ends or the other end of `ended` closes.
fn follow(mut queue: EventQueue<Events>, mut events: Events, ended: &UnixStream) {
    let seen = events.seen.clone();
    let mut step = || -> Result<bool, String> {
        queue.dispatch_pending(&mut events).map_err(|error| error.to_string())?;
        // Answers sent while handling events. A full socket is tried again with the next event.
        match queue.flush() {
            Err(WaylandError::Io(error)) if error.kind() == std::io::ErrorKind::WouldBlock => {}
            other => other.map_err(|error| error.to_string())?,
        }
        let Some(guard) = queue.prepare_read() else { return Ok(true) };
        let readable = |fd| libc::pollfd { fd, events: libc::POLLIN, revents: 0 };
        let mut polls = [readable(guard.connection_fd().as_raw_fd()), readable(ended.as_raw_fd())];
        // SAFETY: `polls` is a valid array of that length for the duration of the call.
        if unsafe { libc::poll(polls.as_mut_ptr(), polls.len() as libc::nfds_t, -1) } < 0 {
            let error = std::io::Error::last_os_error();
            return if error.kind() == std::io::ErrorKind::Interrupted { Ok(true) } else { Err(error.to_string()) };
        }
        if polls[1].revents != 0 {
            return Ok(false);
        }
        match guard.read() {
            Err(WaylandError::Io(error)) if error.kind() == std::io::ErrorKind::WouldBlock => {}
            other => {
                other.map_err(|error| error.to_string())?;
            }
        }
        Ok(true)
    };
    loop {
        match step() {
            Ok(true) => {}
            Ok(false) => return,
            Err(reason) => {
                seen.lock().unwrap().ended = Some(reason);
                return;
            }
        }
    }
}

impl Events {
    fn add_outputs(&self, globals: &GlobalList, queue: &QueueHandle<Self>) {
        for global in globals.contents().clone_list() {
            if global.interface == WlOutput::interface().name {
                self.add_output(globals.registry(), global.name, global.version, queue);
            }
        }
    }

    fn add_output(&self, registry: &WlRegistry, id: u32, version: u32, queue: &QueueHandle<Self>) {
        let output: WlOutput = registry.bind(id, version.min(4), queue, id);
        let logical = self.layout.as_ref().map(|layout| layout.get_xdg_output(&output, queue, id));
        self.seen.lock().unwrap().outputs.push(Output { id, output, logical, name: None, position: None });
    }

    fn change_output(&self, id: u32, change: impl FnOnce(&mut Output)) {
        if let Some(output) = self.seen.lock().unwrap().outputs.iter_mut().find(|output| output.id == id) {
            change(output);
        }
    }
}

impl Dispatch<WlRegistry, GlobalListContents> for Events {
    fn event(state: &mut Self, registry: &WlRegistry, event: wl_registry::Event, _: &GlobalListContents, _: &Connection, queue: &QueueHandle<Self>) {
        match event {
            wl_registry::Event::Global { name, interface, version } if interface == WlOutput::interface().name => state.add_output(registry, name, version, queue),
            wl_registry::Event::GlobalRemove { name } => {
                let mut seen = state.seen.lock().unwrap();
                if let Some(index) = seen.outputs.iter().position(|output| output.id == name) {
                    let gone = seen.outputs.remove(index);
                    if let Some(logical) = gone.logical {
                        logical.destroy();
                    }
                    if gone.output.version() >= 3 {
                        gone.output.release();
                    }
                }
            }
            _ => {}
        }
    }
}

impl Dispatch<WlOutput, u32> for Events {
    fn event(state: &mut Self, _: &WlOutput, event: wl_output::Event, id: &u32, _: &Connection, _: &QueueHandle<Self>) {
        if let wl_output::Event::Name { name } = event {
            state.change_output(*id, |output| output.name = Some(name));
        }
    }
}

impl Dispatch<ZxdgOutputV1, u32> for Events {
    fn event(state: &mut Self, _: &ZxdgOutputV1, event: zxdg_output_v1::Event, id: &u32, _: &Connection, _: &QueueHandle<Self>) {
        if let zxdg_output_v1::Event::LogicalPosition { x, y } = event {
            state.change_output(*id, |output| output.position = Some((x, y)));
        }
    }
}

impl Dispatch<ExtDataControlDeviceV1, ()> for Events {
    fn event(state: &mut Self, _: &ExtDataControlDeviceV1, event: ext_data_control_device_v1::Event, (): &(), _: &Connection, _: &QueueHandle<Self>) {
        match event {
            ext_data_control_device_v1::Event::DataOffer { id } => {
                state.offers.insert(id.id(), Vec::new());
            }
            ext_data_control_device_v1::Event::Selection { id } => {
                let next = id.map(|offer| {
                    let formats = state.offers.remove(&offer.id()).unwrap_or_default();
                    (offer, formats)
                });
                let previous = std::mem::replace(&mut state.seen.lock().unwrap().selection, next);
                if let Some((offer, _)) = previous {
                    offer.destroy();
                }
            }
            // What is selected with the mouse is nothing to this program.
            ext_data_control_device_v1::Event::PrimarySelection { id: Some(offer) } => {
                state.offers.remove(&offer.id());
                offer.destroy();
            }
            _ => {}
        }
    }

    event_created_child!(Events, ExtDataControlDeviceV1, [
        ext_data_control_device_v1::EVT_DATA_OFFER_OPCODE => (ExtDataControlOfferV1, ()),
    ]);
}

impl Dispatch<ExtDataControlOfferV1, ()> for Events {
    fn event(state: &mut Self, offer: &ExtDataControlOfferV1, event: ext_data_control_offer_v1::Event, (): &(), _: &Connection, _: &QueueHandle<Self>) {
        if let ext_data_control_offer_v1::Event::Offer { mime_type } = event
            && let Some(formats) = state.offers.get_mut(&offer.id())
        {
            formats.push(mime_type);
        }
    }
}

impl Dispatch<ExtDataControlSourceV1, ()> for Events {
    fn event(state: &mut Self, source: &ExtDataControlSourceV1, event: ext_data_control_source_v1::Event, (): &(), _: &Connection, _: &QueueHandle<Self>) {
        let mut seen = state.seen.lock().unwrap();
        let current = seen.offered.as_ref().filter(|offered| offered.source == *source);
        match event {
            ext_data_control_source_v1::Event::Send { mime_type, fd } => {
                // Closing the pipe without a word is how a format that is not there is answered.
                let Some(offered) = current else { return };
                let Some(contents) = clipboard::contents_for(&mime_type, &offered.text, offered.transfers.is_some()) else { return };
                let done = offered.transfers.clone().filter(|_| contents.is_text);
                clipboard::write_in_background(fd, contents.data, move |_| {
                    if let Some(done) = done {
                        let _ = done.send(());
                    }
                });
            }
            ext_data_control_source_v1::Event::Cancelled => {
                if current.is_some() {
                    seen.offered = None;
                }
                source.destroy();
            }
            _ => {}
        }
    }
}

macro_rules! no_events {
    ($($interface:ty => $event:ty),* $(,)?) => {
        $(impl Dispatch<$interface, ()> for Events {
            fn event(_: &mut Self, _: &$interface, _: $event, (): &(), _: &Connection, _: &QueueHandle<Self>) {}
        })*
    };
}

no_events! {
    WlSeat => wl_seat::Event,
    ZxdgOutputManagerV1 => zxdg_output_manager_v1::Event,
    ExtDataControlManagerV1 => ext_data_control_manager_v1::Event,
    ZwpVirtualKeyboardManagerV1 => zwp_virtual_keyboard_manager_v1::Event,
    ZwpVirtualKeyboardV1 => zwp_virtual_keyboard_v1::Event,
    ZwlrVirtualPointerManagerV1 => zwlr_virtual_pointer_manager_v1::Event,
    ZwlrVirtualPointerV1 => zwlr_virtual_pointer_v1::Event,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_compositor_that_does_not_answer_is_given_up() {
        let (ours, mut silent) = UnixStream::pair().unwrap();
        assert!(DirectControl::start_within(Connection::from_socket(ours).unwrap(), Duration::from_millis(200)).is_err());
        // The end of the connection is what lets the waiting thread go.
        silent.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        std::io::Read::read_to_end(&mut silent, &mut Vec::new()).unwrap();
    }

    #[test]
    fn a_shared_screen_is_matched_by_name_then_position_and_never_guessed() {
        let stream = |output: Option<&str>, x| PortalStream { node_id: 1, id: "d".into(), x, y: 0, logical: Some((1920, 1080)), output: output.map(str::to_owned) };
        let two = [(Some("DP-1"), Some((0, 0))), (Some("DP-2"), Some((1920, 0)))];
        assert_eq!(output_of(&stream(Some("DP-2"), 0), &two, true), Some(1), "Hyprland names the screen and puts it at 0,0");
        assert_eq!(output_of(&stream(Some("DP-3"), 0), &two, true), None, "a screen that has gone");
        assert_eq!(output_of(&stream(None, 0), &two, true), None, "0,0 says nothing on Hyprland");
        assert_eq!(output_of(&stream(None, 1920), &two, false), Some(1));
        assert_eq!(output_of(&stream(None, 5), &two, false), None);
        assert_eq!(output_of(&stream(None, 5), &two[..1], false), Some(0), "there is only one");
        assert_eq!(output_of(&stream(None, 0), &[(None, Some((0, 0))), (None, Some((0, 0)))], false), None, "two screens showing the same");
    }
}
