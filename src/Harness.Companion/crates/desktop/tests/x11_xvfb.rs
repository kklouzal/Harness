//! Real X server tests: each starts its own server and drives only a window created here, so no input
//! can reach anything else. Requires `Xvfb` and `ffprobe`. With `HARNESS_TEST_XSERVER=xorgxrdp` they run
//! against a private `xorgxrdp` server instead of Xvfb, with the same driver a real xrdp session uses:
//! run those with `--test-threads=1`.
#![cfg(target_os = "linux")]
use harness_companion_desktop::linux::x11::X11Backend;
use harness_companion_desktop::{Button, CaptureRegion, DesktopBackend, RecordingRequest, ScrollUnit};
use std::collections::HashSet;
use std::io::{BufRead, BufReader};
use std::process::{Child, Command, Stdio};
use std::sync::mpsc::{Receiver, Sender, channel};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use x11rb::connection::Connection;
use x11rb::protocol::Event;
use x11rb::protocol::randr::{self, ConnectionExt as _};
use x11rb::protocol::xproto::*;
use x11rb::rust_connection::RustConnection;
use x11rb::wrapper::ConnectionExt as _;

struct Xvfb {
    child: Child,
    display: String,
}

impl Xvfb {
    fn start(width: u32, height: u32, extra: &[&str]) -> Self {
        let screen = format!("{width}x{height}x24");
        let mut command = if std::env::var_os("HARNESS_TEST_XSERVER").is_some_and(|server| server == "xorgxrdp") {
            let mut command = Command::new("/usr/lib/xorg/Xorg");
            let log = std::env::temp_dir().join(format!("harness-companion-xorgxrdp-{}.log", std::process::id()));
            command.args(["-displayfd", "1", "-config", "/etc/X11/xrdp/xorg.conf", "-noreset", "-nolisten", "tcp", "-logfile"]).arg(log);
            command
        } else {
            let mut command = Command::new("Xvfb");
            command.args(["-displayfd", "1", "-nolisten", "tcp", "-screen", "0", &screen]);
            command
        };
        let mut child = command.args(extra).stdout(Stdio::piped()).stderr(Stdio::null()).spawn().expect("the X server is required for these tests");
        let mut line = String::new();
        BufReader::new(child.stdout.take().unwrap()).read_line(&mut line).unwrap();
        let display = format!(":{}", line.trim());
        assert_ne!(display, ":");
        Self { child, display }
    }
}

impl Drop for Xvfb {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

/// A client with one focused window that records what the server delivers to it, translating key
/// events the way an Xlib client does: the mapping is refetched whenever `MappingNotify` arrives.
struct TestClient {
    conn: Arc<RustConnection>,
    window: Window,
    events: Arc<Mutex<Recorded>>,
    stop: Sender<()>,
}

#[derive(Default)]
struct Recorded {
    text: String,
    keys: Vec<(u32, u16, bool)>,
    buttons: Vec<(u8, bool, i16, i16)>,
    pasted: Vec<String>,
    held_keycodes: HashSet<u8>,
}

impl TestClient {
    fn start(display: &str, x: i16, y: i16, width: u16, height: u16, color: u32) -> Self {
        let (conn, screen_number) = RustConnection::connect(Some(display)).unwrap();
        let conn = Arc::new(conn);
        let screen = conn.setup().roots[screen_number].clone();
        let window = conn.generate_id().unwrap();
        conn.create_window(
            x11rb::COPY_DEPTH_FROM_PARENT,
            window,
            screen.root,
            x,
            y,
            width,
            height,
            0,
            WindowClass::INPUT_OUTPUT,
            0,
            &CreateWindowAux::new()
                .background_pixel(color)
                .override_redirect(1)
                .event_mask(EventMask::KEY_PRESS | EventMask::KEY_RELEASE | EventMask::BUTTON_PRESS | EventMask::BUTTON_RELEASE | EventMask::EXPOSURE | EventMask::STRUCTURE_NOTIFY | EventMask::PROPERTY_CHANGE),
        )
        .unwrap()
        .check()
        .unwrap();
        conn.map_window(window).unwrap();
        conn.flush().unwrap();
        loop {
            if let Event::MapNotify(_) = conn.wait_for_event().unwrap() {
                break;
            }
        }
        conn.set_input_focus(InputFocus::PARENT, window, x11rb::CURRENT_TIME).unwrap().check().unwrap();
        conn.flush().unwrap();
        let events = Arc::new(Mutex::new(Recorded::default()));
        let (stop, stopped) = channel();
        let thread_conn = conn.clone();
        let thread_events = events.clone();
        std::thread::spawn(move || Self::run(&thread_conn, window, &thread_events, &stopped));
        Self { conn, window, events, stop }
    }

    fn run(conn: &RustConnection, window: Window, events: &Mutex<Recorded>, stopped: &Receiver<()>) {
        let setup = conn.setup();
        let (min, max) = (setup.min_keycode, setup.max_keycode);
        let read_map = || conn.get_keyboard_mapping(min, max - min + 1).unwrap().reply().unwrap();
        let mut map = read_map();
        let clipboard = conn.intern_atom(false, b"CLIPBOARD").unwrap().reply().unwrap().atom;
        let utf8 = conn.intern_atom(false, b"UTF8_STRING").unwrap().reply().unwrap().atom;
        let property = conn.intern_atom(false, b"TEST_PASTE").unwrap().reply().unwrap().atom;
        loop {
            if stopped.try_recv().is_ok() {
                return;
            }
            let Ok(event) = conn.poll_for_event() else { return };
            let Some(event) = event else {
                std::thread::sleep(Duration::from_millis(1));
                continue;
            };
            match event {
                Event::MappingNotify(_) => map = read_map(),
                Event::KeyPress(key) | Event::KeyRelease(key) => {
                    let pressed = key.response_type & 0x7f == KEY_PRESS_EVENT;
                    let per = usize::from(map.keysyms_per_keycode);
                    let start = usize::from(key.detail - min) * per;
                    let shift = key.state.contains(KeyButMask::SHIFT);
                    let keysym = {
                        let slice = &map.keysyms[start..start + per];
                        let shifted = slice.get(1).copied().filter(|&keysym| keysym != 0);
                        if shift { shifted.unwrap_or(slice[0]) } else { slice[0] }
                    };
                    let mut recorded = events.lock().unwrap();
                    if pressed {
                        recorded.held_keycodes.insert(key.detail);
                    } else {
                        recorded.held_keycodes.remove(&key.detail);
                    }
                    recorded.keys.push((keysym, u16::from(key.state), pressed));
                    let ctrl = key.state.contains(KeyButMask::CONTROL);
                    if pressed && ctrl && keysym == 0x76 {
                        conn.convert_selection(window, clipboard, utf8, property, key.time).unwrap();
                        conn.flush().unwrap();
                    } else if pressed && !ctrl
                        && let Some(character) = keysym_to_char(keysym)
                    {
                        recorded.text.push(character);
                    }
                }
                Event::ButtonPress(button) | Event::ButtonRelease(button) => {
                    let pressed = button.response_type & 0x7f == BUTTON_PRESS_EVENT;
                    events.lock().unwrap().buttons.push((button.detail, pressed, button.event_x, button.event_y));
                }
                Event::SelectionNotify(notify) if notify.property != x11rb::NONE => {
                    let reply = conn.get_property(true, window, property, AtomEnum::ANY, 0, u32::MAX / 4).unwrap().reply().unwrap();
                    events.lock().unwrap().pasted.push(String::from_utf8(reply.value).unwrap());
                }
                _ => {}
            }
        }
    }

    fn wait_for(&self, what: &str, done: impl Fn(&Recorded) -> bool) {
        let started = Instant::now();
        while !done(&self.events.lock().unwrap()) {
            let recorded = self.events.lock().unwrap();
            assert!(started.elapsed() < Duration::from_secs(10), "timed out waiting for {what}; text={:?} buttons={:?} pasted={:?}", recorded.text, recorded.buttons, recorded.pasted);
            drop(recorded);
            std::thread::sleep(Duration::from_millis(2));
        }
    }

    fn text(&self) -> String {
        self.events.lock().unwrap().text.clone()
    }
}

impl Drop for TestClient {
    fn drop(&mut self) {
        let _ = self.stop.send(());
    }
}

fn keysym_to_char(keysym: u32) -> Option<char> {
    match keysym {
        0xff0d => Some('\n'),
        0xff09 => Some('\t'),
        0x20..=0x7e | 0xa0..=0xff => char::from_u32(keysym),
        0x0100_0000..=0x0110_ffff => char::from_u32(keysym - 0x0100_0000),
        _ => None,
    }
}

fn pixel(frame: &harness_companion_desktop::RawFrame, x: u32, y: u32) -> [u8; 4] {
    let at = ((y * frame.width + x) * 4) as usize;
    frame.rgba[at..at + 4].try_into().unwrap()
}

#[test]
fn capture_reads_a_known_window_through_shm_and_through_getimage() {
    for extra in [&[][..], &["-extension", "MIT-SHM"][..]] {
        let xvfb = Xvfb::start(640, 480, extra);
        let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
        let _client = TestClient::start(&xvfb.display, 100, 50, 200, 100, 0x00ff_3010);
        std::thread::sleep(Duration::from_millis(50));
        let readiness = backend.readiness();
        assert!(readiness.ready, "{:?}", readiness.reason);
        assert_eq!(readiness.backend, "x11");
        let frame = backend.capture(&CaptureRegion::default()).unwrap();
        assert_eq!(backend.uses_shared_memory(), extra.is_empty(), "transport for {extra:?}");
        let primary = backend.layout().unwrap().displays.into_iter().find(|display| display.primary).unwrap();
        assert_eq!((frame.width, frame.height), (primary.width, primary.height));
        assert_eq!(frame.rgba.len() as u32, primary.width * primary.height * 4);
        assert_eq!(pixel(&frame, 150, 80), [0xff, 0x30, 0x10, 255]);
        assert_ne!(pixel(&frame, 50, 40), [0xff, 0x30, 0x10, 255]);
        // A crop is relative to the display, and carries its origin.
        let crop = backend.capture(&CaptureRegion { display_id: None, crop: Some((110, 60, 20, 10)) }).unwrap();
        assert_eq!((crop.width, crop.height, crop.origin_x, crop.origin_y), (20, 10, 110, 60));
        assert_eq!(pixel(&crop, 5, 5), [0xff, 0x30, 0x10, 255]);
        // Never clamped.
        let error = backend.capture(&CaptureRegion { display_id: None, crop: Some((primary.width as i32 - 10, 0, 20, 10)) }).unwrap_err();
        assert!(error.to_string().starts_with("coordinates_invalid"), "{error}");
        let error = backend.capture(&CaptureRegion { display_id: Some("no-such".into()), crop: None }).unwrap_err();
        assert!(error.to_string().starts_with("display_changed"), "{error}");
    }
}

/// The path `xorgxrdp` needs: it reports RandR 1.3, so a layout comes from CRTCs, and a changed mode
/// must change the generation and the frame size.
#[test]
fn changing_a_crtc_mode_changes_the_layout_and_generation() {
    let xvfb = Xvfb::start(1280, 720, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let before = backend.layout().unwrap();
    let (conn, screen_number) = RustConnection::connect(Some(&xvfb.display)).unwrap();
    let root = conn.setup().roots[screen_number].root;
    let resources = conn.randr_get_screen_resources_current(root).unwrap().reply().unwrap();
    let crtc = resources.crtcs.iter().copied().find(|&crtc| conn.randr_get_crtc_info(crtc, resources.config_timestamp).unwrap().reply().unwrap().mode != 0).expect("an active CRTC");
    let info = conn.randr_get_crtc_info(crtc, resources.config_timestamp).unwrap().reply().unwrap();
    let output = info.outputs[0];
    let output_info = conn.randr_get_output_info(output, resources.config_timestamp).unwrap().reply().unwrap();
    assert!(before.displays.iter().any(|display| display.id == String::from_utf8_lossy(&output_info.name)), "{:?}", before.displays);
    let (width, height) = (info.width / 2, info.height / 2);
    let name = format!("{width}x{height}");
    let mode_info = randr::ModeInfo {
        id: 0,
        width,
        height,
        dot_clock: 25_000_000,
        hsync_start: width + 8,
        hsync_end: width + 16,
        htotal: width + 24,
        hskew: 0,
        vsync_start: height + 1,
        vsync_end: height + 2,
        vtotal: height + 3,
        name_len: name.len() as u16,
        mode_flags: 0u32.into(),
    };
    let mode = conn.randr_create_mode(root, mode_info, name.as_bytes()).unwrap().reply().unwrap().mode;
    conn.randr_add_output_mode(output, mode).unwrap().check().unwrap();
    let reply = conn.randr_set_crtc_config(crtc, resources.timestamp, resources.config_timestamp, info.x, info.y, mode, info.rotation, &info.outputs).unwrap().reply().unwrap();
    assert_eq!(reply.status, randr::SetConfig::SUCCESS);
    let after = backend.layout().unwrap();
    assert!(after.generation > before.generation);
    let frame = backend.capture(&CaptureRegion::default()).unwrap();
    let primary = after.displays.iter().find(|display| display.primary).unwrap();
    assert_eq!((frame.width, frame.height), (primary.width, primary.height), "a frame always matches the reported layout");
    // `xorgxrdp` accepts the request but its size follows the RDP client, so only Xvfb changes size.
    if std::env::var_os("HARNESS_TEST_XSERVER").is_none() {
        assert_eq!((frame.width, frame.height), (u32::from(width), u32::from(height)));
    }
}

#[test]
fn the_generation_follows_randr_layout_changes() {
    let xvfb = Xvfb::start(1000, 600, &["+extension", "RANDR"]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let layout = backend.layout().unwrap();
    assert_eq!(layout.displays.len(), 1, "{:?}", layout.displays);
    assert!(layout.displays[0].primary);
    // Unchanged reads keep the generation.
    assert_eq!(backend.layout().unwrap().generation, layout.generation);

    let (conn, screen_number) = RustConnection::connect(Some(&xvfb.display)).unwrap();
    let root = conn.setup().roots[screen_number].root;
    let name = conn.intern_atom(false, b"TEST-1").unwrap().reply().unwrap().atom;
    let monitor = randr::MonitorInfo {
        name,
        primary: false,
        automatic: false,
        x: 200,
        y: 100,
        width: 300,
        height: 200,
        width_in_millimeters: 80,
        height_in_millimeters: 50,
        outputs: vec![],
    };
    conn.randr_set_monitor(root, monitor).unwrap().check().unwrap();
    let added = backend.layout().unwrap();
    assert!(added.generation > layout.generation, "adding a monitor must change the generation");
    let display = added.displays.iter().find(|display| display.id == "TEST-1").expect("the new monitor is listed");
    assert_eq!((display.x, display.y, display.width, display.height), (200, 100, 300, 200));
    let _client = TestClient::start(&xvfb.display, 210, 110, 50, 50, 0x0000_ff00);
    std::thread::sleep(Duration::from_millis(50));
    let frame = backend.capture(&CaptureRegion { display_id: Some("TEST-1".into()), crop: None }).unwrap();
    assert_eq!((frame.origin_x, frame.origin_y, frame.width, frame.height, frame.generation), (200, 100, 300, 200, added.generation));
    assert_eq!(pixel(&frame, 20, 20), [0, 255, 0, 255]);

    conn.randr_delete_monitor(root, name).unwrap().check().unwrap();
    let removed = backend.layout().unwrap();
    assert!(removed.generation > added.generation);
    assert!(removed.displays.iter().all(|display| display.id != "TEST-1"));

    // A capture sees the new generation at once, so a stale frame can be told apart.
    conn.randr_set_monitor(
        root,
        randr::MonitorInfo { name, primary: false, automatic: false, x: 0, y: 0, width: 10, height: 10, width_in_millimeters: 1, height_in_millimeters: 1, outputs: vec![] },
    )
    .unwrap()
    .check()
    .unwrap();
    assert!(backend.capture(&CaptureRegion::default()).unwrap().generation > removed.generation);
}

#[test]
fn the_pointer_and_buttons_reach_the_test_window() {
    let xvfb = Xvfb::start(800, 600, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 800, 600, 0);
    let mut input = backend.input().unwrap();
    input.move_pointer(123, 234).unwrap();
    let pointer = client.conn.query_pointer(client.window).unwrap().reply().unwrap();
    assert_eq!((pointer.win_x, pointer.win_y), (123, 234));
    input.button(Button::Left, true).unwrap();
    input.button(Button::Left, false).unwrap();
    input.button(Button::Right, true).unwrap();
    input.button(Button::Right, false).unwrap();
    input.button(Button::Middle, true).unwrap();
    input.button(Button::Middle, false).unwrap();
    client.wait_for("six button events", |recorded| recorded.buttons.len() == 6);
    let buttons = client.events.lock().unwrap().buttons.clone();
    assert_eq!(buttons[0], (1, true, 123, 234));
    assert_eq!(buttons[1], (1, false, 123, 234));
    assert_eq!((buttons[2].0, buttons[4].0), (3, 2));
    client.events.lock().unwrap().buttons.clear();

    // Positive means right and down, and each tick is one press and release.
    input.scroll(2, 3, ScrollUnit::WheelTicks).unwrap();
    client.wait_for("five wheel ticks", |recorded| recorded.buttons.len() == 10);
    let codes: Vec<u8> = client.events.lock().unwrap().buttons.iter().filter(|button| button.1).map(|button| button.0).collect();
    assert_eq!(codes, [5, 5, 5, 7, 7]);
    client.events.lock().unwrap().buttons.clear();
    input.scroll(-1, -1, ScrollUnit::WheelTicks).unwrap();
    client.wait_for("two wheel ticks", |recorded| recorded.buttons.len() == 4);
    let codes: Vec<u8> = client.events.lock().unwrap().buttons.iter().filter(|button| button.1).map(|button| button.0).collect();
    assert_eq!(codes, [4, 6]);
    assert!(input.scroll(0, 10, ScrollUnit::Pixels).unwrap_err().to_string().starts_with("capability_missing"));
    assert_eq!(backend.scroll_units(), [ScrollUnit::WheelTicks]);
}

const GLOW: [u8; 4] = [0x5d, 0xd7, 0xc1, 255];
const GONE: Duration = Duration::from_secs(10);

fn wait_until(what: &str, mut holds: impl FnMut() -> bool) {
    let until = Instant::now() + GONE;
    while !holds() {
        assert!(Instant::now() < until, "timed out waiting for {what}");
        std::thread::sleep(Duration::from_millis(10));
    }
}

/// Nothing composites this screen, so the glow is a plain line and its pixels can be read exactly.
#[test]
fn the_glow_lies_on_the_edges_takes_no_input_and_goes_away() {
    let xvfb = Xvfb::start(1280, 1024, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 1280, 1024, 0x0010_2030);
    let display = backend.layout().unwrap().displays[0].id.clone();
    let shot = || backend.capture(&CaptureRegion::default()).unwrap();
    let mut input = backend.input().unwrap();
    // A capture has the pointer in it.
    input.move_pointer(640, 512).unwrap();
    let before = shot();
    let (right, bottom) = (before.width - 1, before.height - 1);
    let edges = [(0, bottom / 2), (right, bottom / 2), (right / 2, 0), (right / 2, bottom)];
    let focus = || client.conn.get_input_focus().unwrap().reply().unwrap().focus;

    backend.show_glow(std::slice::from_ref(&display));
    wait_until("a glow on every edge", || edges.iter().all(|&(x, y)| pixel(&shot(), x, y) == GLOW));
    assert_eq!(pixel(&shot(), 20, 20), pixel(&before, 20, 20));
    assert_eq!(focus(), client.window);
    for (count, &(x, y)) in edges.iter().enumerate() {
        input.move_pointer(x as i32, y as i32).unwrap();
        input.button(Button::Left, true).unwrap();
        input.button(Button::Left, false).unwrap();
        client.wait_for("the click under the glow", |recorded| recorded.buttons.len() == 2 * (count + 1));
        assert_eq!(client.events.lock().unwrap().buttons[2 * count], (1, true, x as i16, y as i16));
    }

    input.move_pointer(640, 512).unwrap();

    // A window that came in front of it is behind it again after the next use.
    let covering = TestClient::start(&xvfb.display, 0, 100, 50, 800, 0x0040_4040);
    wait_until("the window in front", || pixel(&shot(), 0, bottom / 2) != GLOW);
    backend.show_glow(std::slice::from_ref(&display));
    wait_until("the glow in front", || pixel(&shot(), 0, bottom / 2) == GLOW);
    drop(covering);

    backend.show_glow(&[]);
    backend.wait_for_glow_to_go(GONE);
    client.conn.sync().unwrap();
    wait_until("the screen as it was", || edges.iter().all(|&(x, y)| pixel(&shot(), x, y) == pixel(&before, x, y)));
    assert_eq!(backend.glow_problem(), None);
}

#[test]
fn the_glow_is_on_the_screen_in_use_and_follows_a_compositing_manager_that_starts() {
    let xvfb = Xvfb::start(1280, 1024, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 1280, 1024, 0x0010_2030);
    let root = client.conn.setup().roots[0].root;
    let screen = backend.layout().unwrap().displays[0].id.clone();
    let name = client.conn.intern_atom(false, b"TEST-1").unwrap().reply().unwrap().atom;
    let monitor = randr::MonitorInfo { name, primary: false, automatic: false, x: 200, y: 100, width: 300, height: 200, width_in_millimeters: 80, height_in_millimeters: 50, outputs: vec![] };
    client.conn.randr_set_monitor(root, monitor).unwrap().check().unwrap();
    let shot = || backend.capture(&CaptureRegion { display_id: Some(screen.clone()), crop: None }).unwrap();
    let whole = shot();
    assert_eq!((whole.origin_x, whole.origin_y), (0, 0));
    backend.show_glow(&["TEST-1".into()]);
    wait_until("the glow on the small screen", || [(200, 200), (499, 200), (300, 100), (300, 299)].iter().all(|&(x, y)| pixel(&shot(), x, y) == GLOW));
    assert_ne!(pixel(&shot(), 0, 300), GLOW, "the other screen is not in use");

    // Whoever owns this selection composites. This server does not, so the light's own pixels show, on black.
    let selection = client.conn.intern_atom(false, b"_NET_WM_CM_S0").unwrap().reply().unwrap().atom;
    client.conn.set_selection_owner(client.window, selection, x11rb::CURRENT_TIME).unwrap().check().unwrap();
    wait_until("the soft light", || {
        let shot = shot();
        let [red, green, blue, _] = pixel(&shot, 200, 200);
        (90..130).contains(&green) && red < blue && blue < green && pixel(&shot, 210, 200)[1] < green / 2 && pixel(&shot, 230, 200) == pixel(&whole, 230, 200)
    });
    client.conn.randr_delete_monitor(root, name).unwrap().check().unwrap();
    backend.show_glow(&[]);
    backend.wait_for_glow_to_go(GONE);
    assert_eq!(backend.glow_problem(), None);
}

#[test]
fn named_keys_are_chords_not_text() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();
    input.key("CTRL", true).unwrap();
    input.key("A", true).unwrap();
    input.key("A", false).unwrap();
    input.key("CTRL", false).unwrap();
    input.key("ENTER", true).unwrap();
    input.key("ENTER", false).unwrap();
    client.wait_for("the chord and Enter", |recorded| recorded.keys.len() == 6);
    let keys = client.events.lock().unwrap().keys.clone();
    assert_eq!(keys[1].0, 0x61);
    assert!(keys[1].1 & u16::from(ModMask::CONTROL) != 0, "the letter arrives with Control held");
    assert_eq!(keys[1].1 & u16::from(ModMask::SHIFT), 0, "a named letter never adds Shift");
    assert_eq!(keys[4].0, 0xff0d);
    let error = input.key("NOT_A_KEY", true).unwrap_err();
    assert!(error.to_string().starts_with("capability_missing"));
    assert!(backend.key_names().contains(&"ENTER"));
}

#[test]
fn literal_text_round_trips_including_characters_outside_the_keymap() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();
    // Literal: a string that looks like a shortcut is just characters.
    let text = "Hello, World! CTRL+A ~`!@#$%^&*()_+-={}[]|\\:;\"'<>?,./ 0123456789\nsecond\tline";
    input.type_text(text).unwrap();
    client.wait_for("ASCII text", |recorded| recorded.text.chars().count() == text.chars().count());
    assert_eq!(client.text(), text);
    client.events.lock().unwrap().text.clear();

    let text = "é€ñÅßÆ✓日本語😀🚀ЖΩ";
    input.type_text(text).unwrap();
    client.wait_for("remapped text", |recorded| recorded.text.chars().count() == text.chars().count());
    assert_eq!(client.text(), text);
    client.events.lock().unwrap().text.clear();

    // More distinct characters than a small pool would hold, in a run: the reuse stays correct.
    let text: String = (0x4e00u32..0x4e00 + 300).filter_map(char::from_u32).collect();
    input.type_text(&text).unwrap();
    client.wait_for("many remapped characters", |recorded| recorded.text.chars().count() == text.chars().count());
    assert_eq!(client.text(), text);
}

/// As a layout change or another keyboard does: what the spare keys held is gone with the old keymap, or stays beside it.
#[test]
fn remapped_characters_stay_right_when_the_keymap_changes() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let (min, max) = (client.conn.setup().min_keycode, client.conn.setup().max_keycode);
    let original = client.conn.get_keyboard_mapping(min, max - min + 1).unwrap().reply().unwrap();
    let per = original.keysyms_per_keycode;
    let mut input = backend.input().unwrap();
    let mut types = |text: &str| {
        input.type_text(text).unwrap();
        client.wait_for("remapped text", |recorded| recorded.text.chars().count() >= text.chars().count());
        assert_eq!(client.text(), text);
        *client.events.lock().unwrap() = Recorded::default();
    };
    types("日");

    client.conn.change_keyboard_mapping(max - min + 1, min, per, &original.keysyms).unwrap().check().unwrap();
    types("日");

    // One key only, so the spare keys keep what they hold, until it is replaced.
    let last = original.keysyms.chunks(usize::from(per)).rposition(|keysyms| keysyms[0] != 0).unwrap();
    let key = &original.keysyms[last * usize::from(per)..][..usize::from(per)];
    client.conn.change_keyboard_mapping(1, min + last as u8, per, key).unwrap().check().unwrap();
    types("日");
    let others: String = (0x4e00u32..0x4e00 + 300).filter_map(char::from_u32).collect();
    types(&others);
    types("日");

    // Nor does the end of the session take a key that a new keymap put where a spare one was. A key held when the
    // keymap changes is released where it went down.
    let symbols = || {
        let reply = client.conn.get_keyboard_mapping(min, max - min + 1).unwrap().reply().unwrap();
        (usize::from(reply.keysyms_per_keycode), reply.keysyms)
    };
    let (width, mapped) = symbols();
    let spare = mapped.iter().position(|&keysym| keysym == 0x0100_65e5).unwrap() / width;
    let mut replaced = original.keysyms.clone();
    let of = |letter: char| replaced.iter().position(|&keysym| keysym == u32::from(letter)).unwrap();
    let (a, b) = (of('a'), of('b'));
    replaced.swap(a, b);
    replaced[spare * usize::from(per)] = u32::from('x');
    input.key("A", true).unwrap();
    client.conn.change_keyboard_mapping(max - min + 1, min, per, &replaced).unwrap().check().unwrap();
    input.key("A", false).unwrap();
    client.wait_for("the held key", |recorded| recorded.keys.len() >= 2 && recorded.held_keycodes.is_empty());
    drop(input);
    let (width, mapped) = symbols();
    assert_eq!(mapped[spare * width], u32::from('x'));
}

#[test]
fn an_unsupported_character_types_nothing_and_names_itself() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();
    let error = input.type_text("abc\u{7}def").unwrap_err().to_string();
    assert!(error.starts_with("capability_missing") && error.contains("U+0007"), "{error}");
    std::thread::sleep(Duration::from_millis(50));
    assert_eq!(client.text(), "");
}

#[test]
fn a_held_tracked_modifier_does_not_change_literal_text_and_is_kept() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();
    input.key("SHIFT", true).unwrap();
    input.type_text("ab").unwrap();
    input.key("SHIFT", false).unwrap();
    client.wait_for("two letters", |recorded| recorded.text.chars().count() == 2);
    assert_eq!(client.text(), "ab");
    client.wait_for("Shift pressed again after the text", |recorded| recorded.keys.iter().filter(|key| key.0 == 0xffe1 && key.2).count() == 2);
}

#[test]
fn caps_lock_does_not_change_the_case_of_literal_text() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();
    input.key("CAPS_LOCK", true).unwrap();
    input.key("CAPS_LOCK", false).unwrap();
    input.type_text("aB").unwrap();
    client.wait_for("two letters", |recorded| recorded.text.chars().count() >= 2);
    let keys = client.events.lock().unwrap().keys.clone();
    let letters: Vec<_> = keys.iter().filter(|key| key.2 && matches!(key.0, 0x41 | 0x42 | 0x61 | 0x62)).collect();
    // With Lock on: 'a' is Shift+a, which the Lock state turns into lower case, and 'B' is plain b.
    assert_eq!(letters[0].1 & u16::from(ModMask::SHIFT), u16::from(ModMask::SHIFT), "{letters:?}");
    assert_eq!(letters[1].1 & u16::from(ModMask::SHIFT), 0, "{letters:?}");
    input.key("CAPS_LOCK", true).unwrap();
    input.key("CAPS_LOCK", false).unwrap();
}

#[test]
fn dropping_the_input_releases_what_it_held_and_clears_spare_keys() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();
    input.move_pointer(10, 10).unwrap();
    input.key("SHIFT", true).unwrap();
    input.key("Q", true).unwrap();
    input.button(Button::Left, true).unwrap();
    input.type_text("日").unwrap();
    client.wait_for("the held keys", |recorded| recorded.held_keycodes.len() == 2);
    drop(input);
    client.wait_for("every key released", |recorded| recorded.held_keycodes.is_empty());
    client.wait_for("the button released", |recorded| recorded.buttons.iter().any(|button| button.0 == 1 && !button.1));
    let setup = client.conn.setup();
    let (min, max) = (setup.min_keycode, setup.max_keycode);
    let map = client.conn.get_keyboard_mapping(min, max - min + 1).unwrap().reply().unwrap();
    assert!(!map.keysyms.contains(&(0x0100_0000 + '日' as u32)), "the spare key mapping was removed");
}

/// Owns the clipboard with fixed text or other targets, the way another application would.
struct OtherOwner {
    stop: Sender<()>,
    thread: Option<std::thread::JoinHandle<bool>>,
}

impl OtherOwner {
    /// `extra_target` is an additional non-text format. Returns from `stop` whether ownership was lost.
    fn start(display: &str, text: Option<&'static str>, extra_target: Option<&'static str>) -> Self {
        let (conn, screen_number) = RustConnection::connect(Some(display)).unwrap();
        let root = conn.setup().roots[screen_number].root;
        let window = conn.generate_id().unwrap();
        conn.create_window(0, window, root, 0, 0, 1, 1, 0, WindowClass::INPUT_ONLY, 0, &CreateWindowAux::new()).unwrap().check().unwrap();
        let clipboard = conn.intern_atom(false, b"CLIPBOARD").unwrap().reply().unwrap().atom;
        let targets = conn.intern_atom(false, b"TARGETS").unwrap().reply().unwrap().atom;
        let utf8 = conn.intern_atom(false, b"UTF8_STRING").unwrap().reply().unwrap().atom;
        let extra = extra_target.map(|name| conn.intern_atom(false, name.as_bytes()).unwrap().reply().unwrap().atom);
        conn.set_selection_owner(window, clipboard, x11rb::CURRENT_TIME).unwrap().check().unwrap();
        let (stop, stopped) = channel();
        let thread = std::thread::spawn(move || {
            let mut lost = false;
            while stopped.try_recv().is_err() {
                let Some(event) = conn.poll_for_event().unwrap() else {
                    std::thread::sleep(Duration::from_millis(1));
                    continue;
                };
                match event {
                    Event::SelectionClear(_) => lost = true,
                    Event::SelectionRequest(request) => {
                        let mut property = request.property;
                        if request.target == targets {
                            let mut offered = vec![targets];
                            if text.is_some() {
                                offered.push(utf8);
                            }
                            offered.extend(extra);
                            conn.change_property32(PropMode::REPLACE, request.requestor, request.property, AtomEnum::ATOM, &offered).unwrap();
                        } else if request.target == utf8 && text.is_some() {
                            conn.change_property8(PropMode::REPLACE, request.requestor, request.property, utf8, text.unwrap().as_bytes()).unwrap();
                        } else {
                            property = x11rb::NONE;
                        }
                        let notify = SelectionNotifyEvent {
                            response_type: SELECTION_NOTIFY_EVENT,
                            sequence: 0,
                            time: request.time,
                            requestor: request.requestor,
                            selection: request.selection,
                            target: request.target,
                            property,
                        };
                        conn.send_event(false, request.requestor, EventMask::NO_EVENT, notify).unwrap();
                        conn.flush().unwrap();
                    }
                    _ => {}
                }
            }
            lost
        });
        Self { stop, thread: Some(thread) }
    }

    fn stop(mut self) -> bool {
        self.stop.send(()).unwrap();
        self.thread.take().unwrap().join().unwrap()
    }
}

/// The target names `CLIPBOARD` offers now, read as an unrelated client would.
fn clipboard_targets_as_client(display: &str) -> Vec<String> {
    let (conn, screen) = RustConnection::connect(Some(display)).unwrap();
    let window = conn.generate_id().unwrap();
    let root = conn.setup().roots[screen].root;
    conn.create_window(0, window, root, 0, 0, 1, 1, 0, WindowClass::INPUT_ONLY, 0, &CreateWindowAux::new()).unwrap();
    let clipboard = conn.intern_atom(false, b"CLIPBOARD").unwrap().reply().unwrap().atom;
    let targets = conn.intern_atom(false, b"TARGETS").unwrap().reply().unwrap().atom;
    let property = conn.intern_atom(false, b"HARNESS_TEST_TARGETS").unwrap().reply().unwrap().atom;
    conn.convert_selection(window, clipboard, targets, property, x11rb::CURRENT_TIME).unwrap();
    conn.flush().unwrap();
    let started = Instant::now();
    loop {
        assert!(started.elapsed() < Duration::from_secs(5), "the clipboard owner did not answer");
        if let Some(Event::SelectionNotify(_)) = conn.poll_for_event().unwrap() {
            break;
        }
        std::thread::sleep(Duration::from_millis(5));
    }
    let reply = conn.get_property(false, window, property, AtomEnum::ANY, 0, 1024).unwrap().reply().unwrap();
    reply
        .value
        .as_chunks::<4>()
        .0
        .iter()
        .map(|atom| {
            let name = conn.get_atom_name(u32::from_ne_bytes(*atom)).unwrap().reply().unwrap();
            String::from_utf8_lossy(&name.name).into_owned()
        })
        .collect()
}

/// What `CLIPBOARD` holds now, read as an unrelated client would.
fn read_clipboard_as_client(display: &str) -> Option<String> {
    let (conn, screen_number) = RustConnection::connect(Some(display)).unwrap();
    let root = conn.setup().roots[screen_number].root;
    let window = conn.generate_id().unwrap();
    conn.create_window(0, window, root, 0, 0, 1, 1, 0, WindowClass::INPUT_ONLY, 0, &CreateWindowAux::new()).unwrap().check().unwrap();
    let clipboard = conn.intern_atom(false, b"CLIPBOARD").unwrap().reply().unwrap().atom;
    let utf8 = conn.intern_atom(false, b"UTF8_STRING").unwrap().reply().unwrap().atom;
    let property = conn.intern_atom(false, b"READ").unwrap().reply().unwrap().atom;
    if conn.get_selection_owner(clipboard).unwrap().reply().unwrap().owner == x11rb::NONE {
        return None;
    }
    conn.convert_selection(window, clipboard, utf8, property, x11rb::CURRENT_TIME).unwrap();
    conn.flush().unwrap();
    let started = Instant::now();
    loop {
        assert!(started.elapsed() < Duration::from_secs(5), "the clipboard owner did not answer");
        match conn.poll_for_event().unwrap() {
            Some(Event::SelectionNotify(notify)) => {
                assert_ne!(notify.property, x11rb::NONE);
                let reply = conn.get_property(true, window, property, AtomEnum::ANY, 0, u32::MAX / 4).unwrap().reply().unwrap();
                return Some(String::from_utf8(reply.value).unwrap());
            }
            Some(_) => {}
            None => std::thread::sleep(Duration::from_millis(1)),
        }
    }
}

#[test]
fn paste_delivers_the_text_and_restores_previous_text() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let other = OtherOwner::start(&xvfb.display, Some("what was there before ✓"), None);
    let mut input = backend.input().unwrap();
    let text: String = "pasted ünïcödé 😀 line\n".repeat(2800); // Near the 61,440-byte batch limit.
    let note = input.paste_text(&text).unwrap();
    assert_eq!(note, None);
    client.wait_for("the paste", |recorded| !recorded.pasted.is_empty());
    assert_eq!(client.events.lock().unwrap().pasted[0], text);
    assert!(other.stop(), "taking the clipboard takes it from the other owner");
    assert_eq!(read_clipboard_as_client(&xvfb.display).as_deref(), Some("what was there before ✓"));
    // Only the pasted text is marked: a clipboard manager should keep the person's restored text.
    assert!(!clipboard_targets_as_client(&xvfb.display).contains(&"x-kde-passwordManagerHint".to_owned()));
}

#[test]
fn paste_with_an_empty_clipboard_leaves_it_empty_again() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();
    assert_eq!(input.paste_text("short").unwrap(), None);
    client.wait_for("the paste", |recorded| !recorded.pasted.is_empty());
    assert_eq!(read_clipboard_as_client(&xvfb.display), None);
}

#[test]
fn paste_reports_what_it_could_not_restore() {
    let xvfb = Xvfb::start(320, 240, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let client = TestClient::start(&xvfb.display, 0, 0, 320, 240, 0);
    let mut input = backend.input().unwrap();

    let image_only = OtherOwner::start(&xvfb.display, None, Some("image/png"));
    let note = input.paste_text("one").unwrap().expect("a note");
    assert!(note.contains("no UTF-8 text"), "{note}");
    assert!(image_only.stop());

    let with_html = OtherOwner::start(&xvfb.display, Some("plain"), Some("text/html"));
    let note = input.paste_text("two").unwrap().expect("a note");
    assert!(note.contains("text/html"), "{note}");
    assert!(with_html.stop());
    assert_eq!(read_clipboard_as_client(&xvfb.display).as_deref(), Some("plain"));
    client.wait_for("both pastes", |recorded| recorded.pasted.len() == 2);
}

#[test]
fn losing_the_display_is_reported_and_recovers_with_a_new_generation() {
    // A number of its own: with `-displayfd` another test could reuse the one just freed.
    let number = 4000 + std::process::id() % 1000;
    let display = format!(":{number}");
    let start = || {
        let mut child = Command::new("Xvfb").args([display.as_str(), "-nolisten", "tcp", "-screen", "0", "320x240x24"]).stderr(Stdio::null()).spawn().unwrap();
        let socket = format!("/tmp/.X11-unix/X{number}");
        let started = Instant::now();
        while !std::path::Path::new(&socket).exists() {
            assert!(started.elapsed() < Duration::from_secs(5), "Xvfb did not start");
            std::thread::sleep(Duration::from_millis(5));
        }
        std::thread::sleep(Duration::from_millis(50));
        assert!(child.try_wait().unwrap().is_none());
        child
    };
    let mut server = start();
    let backend = X11Backend::open_unwatched(&display).unwrap();
    let generation = backend.layout().unwrap().generation;
    server.kill().unwrap();
    server.wait().unwrap();
    std::thread::sleep(Duration::from_millis(50));
    let readiness = backend.readiness();
    assert!(!readiness.ready);
    assert_eq!(readiness.code, Some("no_interactive_desktop"));
    assert!(backend.capture(&CaptureRegion::default()).unwrap_err().to_string().starts_with("no_interactive_desktop"));
    let mut server = start();
    assert!(backend.readiness().ready);
    assert!(backend.layout().unwrap().generation > generation, "a new server starts a new generation");
    server.kill().unwrap();
    server.wait().unwrap();
}

#[test]
fn a_recording_of_the_display_passes_ffprobe() {
    let xvfb = Xvfb::start(640, 360, &[]);
    let backend = X11Backend::open_unwatched(&xvfb.display).unwrap();
    let _client = TestClient::start(&xvfb.display, 50, 50, 200, 100, 0x00ff_8000);
    let dir = std::env::temp_dir().join(format!("harness-companion-x11-rec-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let path = dir.join("display.mp4");
    let mut session = backend
        .start_recording(RecordingRequest {
            region: CaptureRegion::default(),
            max_duration: Duration::from_secs(1),
            fps: 15,
            max_width: 320,
            max_height: 180,
            byte_cap: 1 << 20,
            output: path.clone(),
        })
        .unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(10));
        std::thread::sleep(Duration::from_millis(10));
    };
    assert_eq!(outcome.state, "complete", "{:?}", outcome.reason);
    assert!(outcome.width <= 320 && outcome.height <= 180 && outcome.width > 0, "{outcome:?}");
    let probe = Command::new("ffprobe")
        .args(["-v", "error", "-show_entries", "stream=codec_type,codec_name,width,height:format=duration", "-of", "default=noprint_wrappers=1"])
        .arg(&path)
        .output()
        .unwrap();
    let text = String::from_utf8(probe.stdout).unwrap();
    assert!(probe.status.success() && probe.stderr.is_empty(), "{}", String::from_utf8_lossy(&probe.stderr));
    assert!(text.contains("codec_type=video") && text.contains("codec_name=h264") && text.contains(&format!("width={}", outcome.width)), "{text}");
    let _ = std::fs::remove_dir_all(dir);
}

/// Read-only evidence on a live session named by `HARNESS_TEST_LIVE_DISPLAY`, with its `XAUTHORITY`:
/// capture and layout only, no input and no windows.
#[test]
fn live_display_capture_is_read_only_evidence() {
    let Some(display) = std::env::var_os("HARNESS_TEST_LIVE_DISPLAY") else { return };
    let backend = X11Backend::open_unwatched(display.to_str().unwrap()).unwrap();
    let layout = backend.layout().unwrap();
    assert!(!layout.displays.is_empty());
    let mut times = Vec::new();
    for _ in 0..40 {
        let started = Instant::now();
        let frame = backend.capture(&CaptureRegion::default()).unwrap();
        times.push(started.elapsed());
        assert!(frame.rgba.as_chunks::<4>().0.iter().any(|pixel| pixel[..3] != [0, 0, 0]), "the frame is not blank");
    }
    times.sort();
    println!("{:?}; shared memory {}; median {:?} max {:?}", layout.displays, backend.uses_shared_memory(), times[20], times[39]);
    assert!(backend.uses_shared_memory());
}
