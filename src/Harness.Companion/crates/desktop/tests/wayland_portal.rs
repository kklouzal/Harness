//! Real portal behavior in a virtual KWin session: run through `tests/wayland_session.sh`, which sets
//! `HARNESS_TEST_WAYLAND`. KDE's own `kde-authorized` permission entry, in the session's private store,
//! grants a first session without a dialog; that session's keyboard then answers the real dialog raised
//! by later ones, as a person would.
//!
//! Which full-session path runs follows from the machine, and neither can pass in place of the other:
//! with a usable render node KWin composites in OpenGL and a full session must deliver real frames and
//! real pointer motion; without one it composites in software and must refuse with a reason. Input and
//! clipboard use `SessionKind::InputOnly` in both cases. This is a headless virtual KWin, not a person's
//! Plasma session: no panel, no real outputs, and the portal's own dialog on a private store.
#![cfg(target_os = "linux")]
use harness_companion_desktop::linux::wayland::{SessionKind, WaylandBackend};
use harness_companion_desktop::{Button, CaptureRegion, DesktopBackend, Input, InputAccess, RawFrame, RecordingRequest, ScrollUnit};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

fn set_portal_answer(answer: &str) {
    let status = Command::new("gdbus")
        .args([
            "call",
            "--session",
            "-d",
            "org.freedesktop.impl.portal.PermissionStore",
            "-o",
            "/org/freedesktop/impl/portal/PermissionStore",
            "-m",
            "org.freedesktop.impl.portal.PermissionStore.SetPermission",
            "kde-authorized",
            "true",
            "remote-desktop",
            "",
            &format!("['{answer}']"),
        ])
        .stdout(Stdio::null())
        .status()
        .unwrap();
    assert!(status.success());
}

#[derive(Debug, PartialEq)]
enum CompositorCase {
    Streams,
    Software,
}

/// Decides the case from two independent facts, and refuses when they disagree, so a compositor that
/// silently fell back to software cannot skip the frame checks.
fn compositor_case() -> CompositorCase {
    let render_node = std::fs::read_dir("/dev/dri").is_ok_and(|entries| {
        entries.flatten().any(|entry| entry.file_name().to_string_lossy().starts_with("renderD") && std::fs::OpenOptions::new().read(true).write(true).open(entry.path()).is_ok())
    });
    let output = Command::new("gdbus").args(["call", "--session", "-d", "org.kde.KWin", "-o", "/KWin", "-m", "org.kde.KWin.supportInformation"]).output().unwrap();
    let information = String::from_utf8_lossy(&output.stdout).replace("\\n", "\n");
    let compositing = information.lines().find_map(|line| line.strip_prefix("Compositing Type: ")).expect("KWin names its compositing type").trim().to_owned();
    println!("compositor case: render node usable {render_node}, compositing {compositing}");
    match (render_node, compositing.as_str()) {
        (true, "OpenGL" | "OpenGL ES") => CompositorCase::Streams,
        (false, "QPainter") => CompositorCase::Software,
        other => panic!("the render node and the compositing type disagree: {other:?}"),
    }
}

/// Without a GPU a full session is refused and says so, without hanging.
fn full_session_is_refused(dir: &Path) {
    let backend = WaylandBackend::open_with(&dir.join("software-token"), SessionKind::Full).unwrap();
    backend.request_permission();
    let started = Instant::now();
    while !backend.readiness().reason.is_some_and(|reason| reason.contains("not granted")) {
        assert!(started.elapsed() < Duration::from_secs(20), "a full session neither started nor failed: {:?}", backend.readiness());
        assert!(!backend.readiness().ready, "software compositing cannot stream, yet a session started");
        std::thread::sleep(Duration::from_millis(50));
    }
}

const RED: [u8; 3] = [200, 30, 40];
const GREEN: [u8; 3] = [40, 200, 60];
const BLUE: [u8; 3] = [30, 60, 210];

fn pixel_at(frame: &RawFrame, x: u32, y: u32) -> [u8; 3] {
    let at = ((y * frame.width + x) * 4) as usize;
    [frame.rgba[at], frame.rgba[at + 1], frame.rgba[at + 2]]
}

/// Within rounding of the compositor's color handling; a wrong channel order is far outside this.
fn close_to(actual: [u8; 3], expected: [u8; 3]) -> bool {
    actual.iter().zip(expected).all(|(&a, e)| a.abs_diff(e) <= 4)
}

/// A fullscreen client painted in known colors, which logs what the pointer does to it.
struct PointerClient {
    child: Child,
    log: PathBuf,
}

impl PointerClient {
    fn start(dir: &Path) -> Self {
        let log = dir.join("pointer.log");
        let _ = std::fs::remove_file(&log);
        let child = Command::new("python3").arg(concat!(env!("CARGO_MANIFEST_DIR"), "/tests/fixtures/gtk_pointer_client.py")).arg(&log).spawn().unwrap();
        let ready = log.with_extension("log.ready");
        let started = Instant::now();
        while !ready.exists() {
            assert!(started.elapsed() < Duration::from_secs(15), "the pointer client never drew");
            std::thread::sleep(Duration::from_millis(20));
        }
        Self { child, log }
    }

    fn lines(&self) -> Vec<String> {
        std::fs::read_to_string(&self.log).unwrap_or_default().lines().map(str::to_owned).collect()
    }

    fn wait_line(&self, what: &str, matches: impl Fn(&str) -> bool) -> String {
        let started = Instant::now();
        loop {
            if let Some(line) = self.lines().iter().rev().find(|line| matches(line)) {
                return line.clone();
            }
            assert!(started.elapsed() < Duration::from_secs(5), "{what} never reached the client: {:?}", self.lines());
            std::thread::sleep(Duration::from_millis(10));
        }
    }
}

impl Drop for PointerClient {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

/// Saves the PipeWire graph beside the session's logs, to show why frames did not arrive.
fn dump_graph() {
    let Some(logs) = std::env::var_os("HARNESS_TEST_KEEP_LOGS") else { return };
    let dump = Command::new("pw-dump").output().unwrap();
    std::fs::write(Path::new(&logs).join("pw-dump.json"), dump.stdout).unwrap();
}

/// Captures until a frame satisfies `check`, returning it and how long that took.
fn capture_until(backend: &dyn DesktopBackend, region: &CaptureRegion, what: &str, check: impl Fn(&RawFrame) -> bool) -> (RawFrame, Duration) {
    let started = Instant::now();
    loop {
        let frame = backend.capture(region).unwrap_or_else(|error| {
            dump_graph();
            panic!("{what}: {error}");
        });
        if check(&frame) {
            return (frame, started.elapsed());
        }
        let (x, y) = (frame.width / 4, frame.height / 2);
        assert!(started.elapsed() < Duration::from_secs(10), "{what}: the frame never matched; at {x},{y} it is {:?}", pixel_at(&frame, x, y));
        std::thread::sleep(Duration::from_millis(10));
    }
}

/// Every frame of a recording, decoded as stored, as consecutive RGB images.
fn recording_frames(path: &Path, width: u32, height: u32) -> Vec<Vec<u8>> {
    let output = Command::new("ffmpeg").args(["-v", "error", "-i"]).arg(path).args(["-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]).output().unwrap();
    assert!(output.status.success(), "{}", String::from_utf8_lossy(&output.stderr));
    output.stdout.chunks_exact((width * height * 3) as usize).map(<[u8]>::to_vec).collect()
}

/// Real frames, pointer and recording, on a stream KWin really produces. There is no session manager
/// in this session, as on Dev-01, so frames arriving at all answers whether one is needed.
fn full_session_with_real_frames(dir: &Path, person: &WaylandBackend) {
    let managers = Command::new("pgrep").arg("-x").arg("wireplumber").output().unwrap();
    println!("session manager running: {}", !String::from_utf8_lossy(&managers.stdout).trim().is_empty());

    // The real dialog for a full session, answered by keyboard: the person's Enter accepts or not, and
    // either way the state stays honest. Its outcome is reported rather than assumed.
    set_portal_answer("ask");
    let dialog_token = dir.join("dialog-token");
    let through_dialog = WaylandBackend::open_with(&dialog_token, SessionKind::Full).unwrap();
    through_dialog.request_permission();
    std::thread::sleep(Duration::from_secs(2));
    let waiting = through_dialog.readiness();
    println!("full session with the dialog up: {waiting:?}");
    assert!(!waiting.ready);
    assert_eq!(waiting.code, Some("permission_required"));
    let mut keys = person.input().unwrap();
    keys.key("ENTER", true).unwrap();
    keys.key("ENTER", false).unwrap();
    drop(keys);
    let started = Instant::now();
    while !through_dialog.readiness().ready && started.elapsed() < Duration::from_secs(5) {
        std::thread::sleep(Duration::from_millis(50));
    }
    println!("full session after Enter in the dialog: {:?}; token stored: {}", through_dialog.readiness(), dialog_token.exists());
    drop(through_dialog);

    set_portal_answer("yes");
    let token = dir.join("full-token");
    let backend = WaylandBackend::open_with(&token, SessionKind::Full).unwrap();
    backend.request_permission();
    wait_ready(&backend, 20);
    assert!(token.exists(), "a granted full session stores its restore token");
    let first_token = std::fs::read_to_string(&token).unwrap();

    let layout = backend.layout().unwrap();
    println!("layout: {:?}", layout);
    assert!(!layout.displays.is_empty());
    assert_eq!(layout.displays.iter().filter(|display| display.primary).count(), 1);
    let display = layout.displays.iter().find(|display| display.primary).unwrap().clone();

    let client = PointerClient::start(dir);
    println!("client: {:?}", client.lines().first());
    let (width, height) = (display.width, display.height);
    let region = CaptureRegion::default();

    // Content: the client's two halves, in the right places and in the right channel order. A blank or
    // stale frame, swapped channels and a wrong scale all fail this.
    let is_painted = |frame: &RawFrame| close_to(pixel_at(frame, width / 4, height / 2), RED) && close_to(pixel_at(frame, width * 3 / 4, height / 2), BLUE);
    let started = Instant::now();
    let (frame, took) = capture_until(&backend, &region, "the client's colors", is_painted);
    println!("first frame showing the client after {took:?}, {:?} since the client drew", started.elapsed());
    assert_eq!((frame.width, frame.height), (width, height));
    assert_eq!(frame.rgba.len() as u32, width * height * 4);
    assert_eq!((frame.origin_x, frame.origin_y), (display.x, display.y));
    assert!(close_to(pixel_at(&frame, width / 2 - 4, 40), RED) && close_to(pixel_at(&frame, width / 2 + 4, 40), BLUE), "the boundary between the halves moved");
    let sample: Vec<[u8; 3]> = [(8, 8), (width / 2 - 8, height - 8), (width / 2 + 8, 8), (width - 8, height - 8)].iter().map(|&(x, y)| pixel_at(&frame, x, y)).collect();
    assert!(close_to(sample[0], RED) && close_to(sample[1], RED) && close_to(sample[2], BLUE) && close_to(sample[3], BLUE), "the frame does not match the surface: {sample:?}");

    // A crop is the same picture, from where it says.
    let crop = backend.capture(&CaptureRegion { display_id: Some(display.id.clone()), crop: Some(((width / 2 - 10) as i32, 20, 20, 10)) }).unwrap();
    assert_eq!((crop.width, crop.height, crop.origin_x, crop.origin_y), (20, 10, display.x + (width / 2 - 10) as i32, display.y + 20));
    assert!(close_to(pixel_at(&crop, 4, 4), RED) && close_to(pixel_at(&crop, 15, 4), BLUE));
    let error = backend.capture(&CaptureRegion { display_id: None, crop: Some(((width - 5) as i32, 0, 10, 10)) }).unwrap_err().to_string();
    assert!(error.starts_with("coordinates_invalid"), "{error}");

    // Timing of a capture when a frame is already held.
    let mut times = Vec::new();
    for _ in 0..40 {
        let started = Instant::now();
        backend.capture(&region).unwrap();
        times.push(started.elapsed());
    }
    times.sort();
    println!("capture of {width}x{height}: median {:?}, p90 {:?}, max {:?} over 40", times[20], times[36], times[39]);

    // Pointer: motion to an exact pixel, then a click the client reports at that pixel.
    let mut input = backend.input().unwrap();
    let (target_x, target_y) = ((width / 4 + 13) as i32, (height / 3 + 7) as i32);
    input.move_pointer(display.x + target_x, display.y + target_y).unwrap();
    let motion = format!("motion {target_x} {target_y}");
    client.wait_line("pointer motion", |line| line == motion);
    input.button(Button::Left, true).unwrap();
    input.button(Button::Left, false).unwrap();
    let press = format!("press 1 {target_x} {target_y}");
    client.wait_line("the left press", |line| line == press);
    client.wait_line("the left release", |line| line == format!("release 1 {target_x} {target_y}"));

    // A click changes the screen, so a live stream must show it: this is what a stale frame cannot pass.
    let clicked = Instant::now();
    let (_, _) = capture_until(&backend, &region, "the click's color change", |frame| close_to(pixel_at(frame, width / 4, height * 3 / 4), GREEN));
    println!("the click's color change was in a captured frame after {:?}", clicked.elapsed());

    input.button(Button::Right, true).unwrap();
    input.button(Button::Right, false).unwrap();
    client.wait_line("the right press", |line| line == format!("press 3 {target_x} {target_y}"));

    // Scrolling: positive means down, and a tick is what a wheel click is to a toolkit, one GTK unit.
    let scrolled = |client: &PointerClient, from: usize| -> (f64, f64) {
        client.lines()[from..].iter().filter_map(|line| line.strip_prefix("scroll ")).fold((0.0, 0.0), |sum, deltas| {
            let mut parts = deltas.split(' ').map(|value| value.parse::<f64>().unwrap());
            (sum.0 + parts.next().unwrap(), sum.1 + parts.next().unwrap())
        })
    };
    let from = client.lines().len();
    input.scroll(1, 2, ScrollUnit::WheelTicks).unwrap();
    std::thread::sleep(Duration::from_millis(300));
    let ticks = scrolled(&client, from);
    println!("one tick right and two down reached the client as {ticks:?}");
    assert!((ticks.0 - 1.0).abs() < 0.01 && (ticks.1 - 2.0).abs() < 0.01, "{ticks:?}");
    let from = client.lines().len();
    input.scroll(10, 30, ScrollUnit::Pixels).unwrap();
    std::thread::sleep(Duration::from_millis(300));
    let pixels = scrolled(&client, from);
    println!("10 pixels right and 30 down reached the client as {pixels:?}");
    assert!(pixels.0 > 0.0 && pixels.1 > 0.0, "{pixels:?}");

    let error = input.move_pointer(display.x + width as i32 + 5000, 0).unwrap_err().to_string();
    assert!(error.starts_with("coordinates_invalid"), "{error}");

    // Every display: its own frame, and the pointer reaching it through its own stream, which shows in
    // the frame because the stream embeds the cursor.
    for other in &layout.displays {
        let region = CaptureRegion { display_id: Some(other.id.clone()), crop: None };
        let (x, y) = (other.width as i32 / 2, other.height as i32 / 2);
        input.move_pointer(other.x + 20, other.y + 20).unwrap();
        std::thread::sleep(Duration::from_millis(200));
        let before = backend.capture(&region).unwrap();
        assert_eq!((before.width, before.height, before.origin_x, before.origin_y), (other.width, other.height, other.x, other.y));
        input.move_pointer(other.x + x, other.y + y).unwrap();
        let (_, took) = capture_until(&backend, &region, &format!("the cursor on {}", other.id), |frame| {
            (0..24).any(|offset| pixel_at(frame, x as u32 + offset, y as u32 + offset) != pixel_at(&before, x as u32 + offset, y as u32 + offset))
        });
        println!("display {}: the cursor appeared at its center after {took:?}", other.id);
    }
    input.move_pointer(display.x + target_x, display.y + target_y).unwrap();

    // Recording: valid to ffprobe, and the pictures in it are the screen's, before and after a change.
    let path = dir.join("full.mp4");
    let mut session = backend
        .start_recording(RecordingRequest { region: region.clone(), max_duration: Duration::from_secs(3), fps: 15, max_width: 1920, max_height: 1080, byte_cap: 8 << 20, output: path.clone() })
        .unwrap();
    std::thread::sleep(Duration::from_millis(1500));
    input.button(Button::Left, true).unwrap();
    input.button(Button::Left, false).unwrap();
    let started = Instant::now();
    let outcome = loop {
        if let Some(outcome) = session.poll() {
            break outcome;
        }
        assert!(started.elapsed() < Duration::from_secs(15));
        std::thread::sleep(Duration::from_millis(20));
    };
    println!("recording: {outcome:?}");
    assert_eq!(outcome.state, "complete", "{:?}", outcome.reason);
    assert_eq!(std::fs::metadata(&path).unwrap().len(), outcome.bytes);
    let probe = Command::new("ffprobe")
        .args(["-v", "error", "-count_frames", "-show_entries", "stream=codec_type,codec_name,width,height,nb_read_frames:format=duration,format_name", "-of", "default=noprint_wrappers=1"])
        .arg(&path)
        .output()
        .unwrap();
    let probe_text = String::from_utf8(probe.stdout).unwrap();
    println!("ffprobe: {}", probe_text.replace('\n', " "));
    assert!(probe.status.success() && probe.stderr.is_empty(), "{}", String::from_utf8_lossy(&probe.stderr));
    assert!(probe_text.contains("codec_name=h264") && probe_text.contains("codec_type=video") && probe_text.contains(&format!("width={}", outcome.width)), "{probe_text}");
    assert_eq!(probe_text.matches("codec_type=").count(), 1, "one stream");
    let (recorded_width, recorded_height) = (outcome.width, outcome.height);
    let rgb_at = |frame: &[u8], x: u32, y: u32| -> [u8; 3] {
        let at = ((y * recorded_width + x) * 3) as usize;
        [frame[at], frame[at + 1], frame[at + 2]]
    };
    let near = |actual: [u8; 3], expected: [u8; 3]| actual.iter().zip(expected).all(|(&a, e)| a.abs_diff(e) <= 24);
    let decoded = recording_frames(&path, recorded_width, recorded_height);
    assert!(decoded.len() >= 2, "{} frames", decoded.len());
    let (early, late) = (&decoded[0], &decoded[decoded.len() - 1]);
    let (x, y) = (recorded_width / 4, recorded_height * 3 / 4);
    println!("{} frames stored; recorded pixel at {x},{y}: early {:?}, late {:?}; right half {:?}", decoded.len(), rgb_at(early, x, y), rgb_at(late, x, y), rgb_at(late, recorded_width * 3 / 4, y));
    assert!(near(rgb_at(early, x, y), GREEN), "the recording does not show the screen before the click");
    assert!(near(rgb_at(late, x, y), RED), "the recording does not show the click");
    assert!(near(rgb_at(late, recorded_width * 3 / 4, y), BLUE));

    // The graph, for the record: who linked the stream.
    let dump = Command::new("pw-link").arg("-l").output().unwrap();
    println!("pw-link -l: {}", String::from_utf8_lossy(&dump.stdout).replace('\n', " | "));

    drop(input);
    drop(backend);

    // Restart with the store no longer answering yes and no one to answer a dialog: only the token can
    // start this session, and it must deliver frames again.
    set_portal_answer("ask");
    let restored = WaylandBackend::open_with(&token, SessionKind::Full).unwrap();
    wait_ready(&restored, 15);
    let (_, took) = capture_until(&restored, &region, "frames after restoring", |frame| close_to(pixel_at(frame, width * 3 / 4, height / 2), BLUE));
    println!("restored full session: frame after {took:?}; token changed: {}", std::fs::read_to_string(&token).unwrap() != first_token);
    assert_eq!(restored.layout().unwrap().displays.iter().find(|candidate| candidate.primary).map(|candidate| candidate.id.clone()), Some(display.id.clone()), "the same display after restoring");
    drop(restored);

    // A token is only a request. Neither a damaged one nor one the portal never issued grants anything:
    // the person is asked, the state says so, and nothing starts without an answer.
    for (kind, bad_token) in [("damaged", "not-a-real-token"), ("unknown", "00000000-0000-4000-8000-000000000000")] {
        std::fs::write(&token, bad_token).unwrap();
        let invalid = WaylandBackend::open_with(&token, SessionKind::Full).unwrap();
        std::thread::sleep(Duration::from_secs(3));
        let after_invalid = invalid.readiness();
        println!("with a {kind} token and no answer: {after_invalid:?}");
        assert!(!after_invalid.ready, "a {kind} token must not grant anything");
        assert_eq!(after_invalid.code, Some("permission_required"));
        assert!(after_invalid.reason.is_some_and(|reason| reason.contains("Waiting for approval")));
        drop(invalid);
        std::thread::sleep(Duration::from_millis(500));
    }
    drop(client);
}

struct TextClient {
    child: Child,
    path: PathBuf,
}

impl TextClient {
    fn start(dir: &Path, name: &str) -> Self {
        let path = dir.join(name);
        let child = Command::new("python3").arg(concat!(env!("CARGO_MANIFEST_DIR"), "/tests/fixtures/gtk_text_client.py")).arg(&path).spawn().unwrap();
        let ready = path.with_extension("txt.ready");
        let started = Instant::now();
        while !ready.exists() {
            assert!(started.elapsed() < Duration::from_secs(15), "the client never got focus");
            std::thread::sleep(Duration::from_millis(20));
        }
        Self { child, path }
    }

    fn contents(&self) -> String {
        std::fs::read_to_string(&self.path).unwrap_or_default()
    }

    fn wait_for(&self, expected: &str) -> Result<(), String> {
        let started = Instant::now();
        loop {
            let contents = self.contents();
            if contents == expected {
                return Ok(());
            }
            if started.elapsed() > Duration::from_secs(15) {
                return Err(format!("expected {} bytes {:?}, got {} bytes {:?}", expected.len(), &expected[..expected.floor_char_boundary(40)], contents.len(), &contents[..contents.floor_char_boundary(40)]));
            }
            std::thread::sleep(Duration::from_millis(20));
        }
    }
}

impl Drop for TextClient {
    fn drop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

fn wait_ready(backend: &dyn DesktopBackend, seconds: u64) {
    let started = Instant::now();
    loop {
        let readiness = backend.readiness();
        if readiness.ready {
            return;
        }
        assert!(started.elapsed() < Duration::from_secs(seconds), "not ready: {readiness:?}");
        std::thread::sleep(Duration::from_millis(50));
    }
}

fn wl_paste() -> Option<String> {
    let output = Command::new("wl-paste").arg("-n").output().unwrap();
    output.status.success().then(|| String::from_utf8_lossy(&output.stdout).into_owned())
}

/// One sequential scenario: permission states depend on each other and on a single session.
#[test]
fn portal_permission_input_clipboard_and_restore() {
    if std::env::var_os("HARNESS_TEST_WAYLAND").is_none() {
        return;
    }
    let dir = std::env::temp_dir().join(format!("hc-wayland-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let token = dir.join("token");

    // A session type of wayland selects this backend at runtime.
    let selected = harness_companion_desktop::open_backend().unwrap();
    assert_eq!(selected.readiness().backend, "wayland");
    drop(selected);

    // A first session, granted by the store, stands in for the person: its keyboard answers the real
    // dialog that the next sessions raise, because a new dialog takes the keyboard focus.
    set_portal_answer("yes");
    let person = WaylandBackend::open_with(&dir.join("person-token"), SessionKind::InputOnly).unwrap();
    let before = person.readiness();
    assert_eq!(before.code, Some("permission_required"), "{before:?}");
    assert!(!before.ready);
    let error = person.capture(&CaptureRegion::default()).unwrap_err().to_string();
    assert!(error.starts_with("permission_required"), "{error}");
    wait_ready(&person, 15);
    let mut person_keys = person.input().unwrap();
    set_portal_answer("ask");

    // Refusal in the dialog: permission_required, an explanation, and no token.
    let refused = WaylandBackend::open_with(&token, SessionKind::InputOnly).unwrap();
    let error = refused.capture(&CaptureRegion::default()).unwrap_err().to_string();
    assert!(error.starts_with("permission_required"), "{error}");
    std::thread::sleep(Duration::from_secs(2));
    assert!(refused.readiness().reason.is_some_and(|reason| reason.contains("Waiting for approval")), "the dialog is up");
    person_keys.key("ESCAPE", true).unwrap();
    person_keys.key("ESCAPE", false).unwrap();
    let started = Instant::now();
    while !refused.readiness().reason.is_some_and(|reason| reason.contains("not granted")) {
        assert!(started.elapsed() < Duration::from_secs(15), "the refusal never arrived: {:?}", refused.readiness());
        std::thread::sleep(Duration::from_millis(50));
    }
    println!("refused: {:?}", refused.readiness());
    assert_eq!(refused.readiness().code, Some("permission_required"));
    assert!(!token.exists());
    assert!(refused.input().err().is_some_and(|error| error.to_string().starts_with("permission_required")));
    // A refusal is not asked again at once, even if the caller keeps trying.
    assert!(refused.readiness().reason.is_some_and(|reason| reason.contains("not granted")));
    drop(refused);

    // Approval in the dialog, with Enter on its default button.
    let approved = WaylandBackend::open_with(&token, SessionKind::InputOnly).unwrap();
    approved.request_permission();
    std::thread::sleep(Duration::from_secs(2));
    person_keys.key("ENTER", true).unwrap();
    person_keys.key("ENTER", false).unwrap();
    let started = Instant::now();
    while !approved.readiness().ready && started.elapsed() < Duration::from_secs(5) {
        std::thread::sleep(Duration::from_millis(50));
    }
    println!("approval through the dialog with Enter: {:?}; token stored: {}", approved.readiness(), token.exists());
    drop(approved);
    drop(person_keys);
    set_portal_answer("yes");

    // What a full session must do depends on how this compositor renders, and the test says which.
    match compositor_case() {
        CompositorCase::Streams => full_session_with_real_frames(&dir, &person),
        CompositorCase::Software => full_session_is_refused(&dir),
    }

    // Granted.
    set_portal_answer("yes");
    let _ = std::fs::remove_file(&token);
    let backend = WaylandBackend::open_with(&token, SessionKind::InputOnly).unwrap();
    backend.request_permission();
    wait_ready(&backend, 15);
    assert!(token.exists(), "a granted session stores its restore token");
    let mode = std::fs::metadata(&token).unwrap();
    assert_eq!(std::os::unix::fs::PermissionsExt::mode(&mode.permissions()) & 0o777, 0o600);
    let first_token = std::fs::read_to_string(&token).unwrap();
    assert!(!first_token.is_empty());

    // The dialogs above are gone with their sessions, so the keyboard reaches the next client.
    let client = TextClient::start(&dir, "typed.txt");
    let mut input = backend.input().unwrap();

    // Literal text with shifted characters on the active layout.
    let ascii = "Hello, World! CTRL+A ~!@#$%^&*()_+{}|:\"<>? 0123456789\nsecond line";
    input.type_text(ascii).unwrap();
    client.wait_for(ascii).unwrap();

    // Named keys are not text: Ctrl+A then Delete empties the view.
    input.key("CTRL", true).unwrap();
    input.key("A", true).unwrap();
    input.key("A", false).unwrap();
    input.key("CTRL", false).unwrap();
    input.key("DELETE", true).unwrap();
    input.key("DELETE", false).unwrap();
    client.wait_for("").unwrap();

    report_unicode(&mut *input, &client);

    // Control characters are refused before anything is typed.
    let error = input.type_text("abc\u{7}").unwrap_err().to_string();
    assert!(error.contains("U+0007"), "{error}");
    std::thread::sleep(Duration::from_millis(100));
    assert_eq!(client.contents(), "");

    // Paste, with an empty clipboard before it.
    let pasted = "pasted ünïcödé 😀 line\n".repeat(2000); // Just under the 61,440-byte batch limit.
    assert!(pasted.len() <= 61_440, "{}", pasted.len());
    let note = input.paste_text(&pasted).unwrap();
    println!("paste note with no previous clipboard: {note:?}");
    client.wait_for(&pasted).unwrap();
    input.key("CTRL", true).unwrap();
    input.key("A", true).unwrap();
    input.key("A", false).unwrap();
    input.key("CTRL", false).unwrap();
    input.key("DELETE", true).unwrap();
    input.key("DELETE", false).unwrap();
    client.wait_for("").unwrap();

    // Paste restores what another application had put on the clipboard.
    let mut copier = Command::new("wl-copy").arg("-f").arg("what was there before").stdout(Stdio::null()).spawn().unwrap();
    std::thread::sleep(Duration::from_millis(500));
    assert_eq!(wl_paste().as_deref(), Some("what was there before"));
    let note = input.paste_text("second paste").unwrap();
    println!("paste note with previous text: {note:?}");
    client.wait_for("second paste").unwrap();
    std::thread::sleep(Duration::from_millis(300));
    assert_eq!(wl_paste().as_deref(), Some("what was there before"), "the previous text is back");
    let _ = copier.kill();
    let _ = copier.wait();

    // Dropping the input releases what it held.
    input.key("SHIFT", true).unwrap();
    drop(input);
    let mut input = backend.input().unwrap();
    input.type_text("x").unwrap();
    client.wait_for("second pastex").unwrap();
    drop(input);

    // Pointer motion needs a stream, which this session cannot have, and says so.
    let mut input = backend.input().unwrap();
    let error = input.move_pointer(10, 10).unwrap_err().to_string();
    assert!(error.starts_with("coordinates_invalid"), "{error}");
    drop(input);
    drop(client);
    drop(backend);

    // Restart: with the store no longer answering yes, only the stored token can start a session
    // without a dialog, and no one is here to answer one.
    set_portal_answer("ask");
    drop(person);
    let restored = WaylandBackend::open_with(&token, SessionKind::InputOnly).unwrap();
    wait_ready(&restored, 15);
    let next_token = std::fs::read_to_string(&token).unwrap();
    println!("restore token changed on restart: {}", next_token != first_token);
    drop(restored);
    let _ = std::fs::remove_dir_all(dir);
}

/// What this compositor does with keysyms outside the keymap; recorded, because the portal offers no
/// way to ask first. See `INPUT-RATES.md`.
fn report_unicode(input: &mut dyn Input, client: &TextClient) {
    for text in ["é", "€", "日本語", "😀", "Ω"] {
        input.type_text(text).unwrap();
        let outcome = client.wait_for(text);
        println!("unicode {text:?}: {:?}", outcome.as_ref().map(|()| "arrived").map_err(String::as_str));
        input.key("CTRL", true).unwrap();
        input.key("A", true).unwrap();
        input.key("A", false).unwrap();
        input.key("CTRL", false).unwrap();
        input.key("DELETE", true).unwrap();
        input.key("DELETE", false).unwrap();
        client.wait_for("").unwrap();
    }
}

fn chord(input: &mut dyn Input, modifier: &str, key: &str) {
    for (key, down) in [(modifier, true), (key, true), (key, false), (modifier, false)] {
        input.key(key, down).unwrap();
    }
}

fn clear(input: &mut dyn Input, client: &TextClient) {
    chord(input, "CTRL", "A");
    input.key("DELETE", true).unwrap();
    input.key("DELETE", false).unwrap();
    client.wait_for("").unwrap();
}

/// Sway, Hyprland and others whose portal shares the screen and takes no input. This one runs in a person's session, with
/// `HARNESS_TEST_DIRECT_CONTROL=1`: the desktop asks which screen to share, and somebody has to choose one within two
/// minutes. `HARNESS_TEST_LOCK` names the lock program to try, which this then ends by its unlock signal.
#[test]
fn direct_control_works_only_while_it_is_on_and_the_screen_is_shared() {
    if std::env::var_os("HARNESS_TEST_DIRECT_CONTROL").is_none() {
        return;
    }
    let dir = std::env::temp_dir().join(format!("hc-direct-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let token = dir.join("token");
    let backend = WaylandBackend::open_with(&token, SessionKind::Full).unwrap();
    assert_eq!(backend.readiness().code, Some("permission_required"));
    backend.request_permission();
    println!("choose the screen to share");
    wait_ready(&backend, 120);

    // The screen is shared, and that alone gives no input.
    assert_eq!(backend.input_access(), InputAccess::Direct { on: false });
    let ready = backend.readiness();
    println!("ready: {ready:?}");
    assert!(ready.reason.is_some_and(|reason| reason.contains("Direct control")));
    let display = backend.layout().unwrap().displays[0].clone();
    println!("shared: {display:?}");
    let refused = |result: Result<(), harness_companion_desktop::DesktopError>| {
        let error = result.unwrap_err().to_string();
        assert!(error.starts_with("capability_missing") && error.contains("Direct control"), "{error}");
    };
    let mut input = backend.input().unwrap();
    refused(input.move_pointer(display.x + 5, display.y + 5));
    refused(input.key("A", true));
    refused(input.type_text("x"));
    refused(input.paste_text("x").map(drop));

    backend.set_direct_control(true);
    let (width, height, region) = (display.width, display.height, CaptureRegion::default());
    let pointer = PointerClient::start(&dir);
    let painted = |frame: &RawFrame| close_to(pixel_at(frame, frame.width / 4, frame.height / 2), RED) && close_to(pixel_at(frame, frame.width * 3 / 4, frame.height / 2), BLUE);
    let (frame, took) = capture_until(&backend, &region, "the client's colors", painted);
    println!("frame {}x{} after {took:?}", frame.width, frame.height);

    for (x, y) in [(width / 4 + 13, height / 3 + 7), (0, 0), (width - 1, height - 1), (width / 4, height / 2)] {
        input.move_pointer(display.x + x as i32, display.y + y as i32).unwrap();
        pointer.wait_line("pointer motion", |line| line == format!("motion {x} {y}"));
    }
    for (button, number) in [(Button::Left, 1), (Button::Right, 3), (Button::Middle, 2)] {
        input.button(button, true).unwrap();
        input.button(button, false).unwrap();
        pointer.wait_line("a press", |line| line == format!("press {number} {} {}", width / 4, height / 2));
        pointer.wait_line("its release", |line| line == format!("release {number} {} {}", width / 4, height / 2));
    }
    capture_until(&backend, &region, "the click's color change", |frame| close_to(pixel_at(frame, frame.width / 4, frame.height * 3 / 4), GREEN));
    for (dx, dy, unit) in [(1, 2, ScrollUnit::WheelTicks), (10, 30, ScrollUnit::Pixels)] {
        let from = pointer.lines().len();
        input.scroll(dx, dy, unit).unwrap();
        std::thread::sleep(Duration::from_millis(400));
        println!("scroll {dx} {dy} {unit:?}: {:?}", pointer.lines()[from..].iter().filter(|line| line.starts_with("scroll")).collect::<Vec<_>>());
    }
    let error = input.move_pointer(display.x + width as i32 + 5000, 0).unwrap_err().to_string();
    assert!(error.starts_with("coordinates_invalid"), "{error}");

    let path = dir.join("direct.mp4");
    let mut recording = backend
        .start_recording(RecordingRequest { region, max_duration: Duration::from_secs(2), fps: 15, max_width: 1920, max_height: 1080, byte_cap: 8 << 20, output: path.clone() })
        .unwrap();
    let outcome = loop {
        if let Some(outcome) = recording.poll() {
            break outcome;
        }
        std::thread::sleep(Duration::from_millis(20));
    };
    println!("recording: {outcome:?}");
    assert_eq!(outcome.state, "complete", "{:?}", outcome.reason);
    drop(pointer);

    let client = TextClient::start(&dir, "direct.txt");
    let ascii = "Hello, World! CTRL+A ~!@#$%^&*()_+{}|:\"<>? 0123456789\n\tsecond line";
    input.type_text(ascii).unwrap();
    client.wait_for(ascii).unwrap();
    clear(&mut *input, &client);
    // More different characters than the keymap has places for.
    let unicode: String = "é € 日本語 😀 Ω Ж ß ".chars().chain('一'..='丿').chain('А'..='я').collect();
    input.type_text(&unicode).unwrap();
    client.wait_for(&unicode).unwrap();
    clear(&mut *input, &client);
    // Text is literal while a modifier is held.
    input.key("SHIFT", true).unwrap();
    input.type_text("lower").unwrap();
    client.wait_for("lower").unwrap();
    input.key("SHIFT", false).unwrap();
    clear(&mut *input, &client);

    // A paste gives the person's clipboard back.
    assert!(Command::new("wl-copy").arg("the person's own").status().unwrap().success());
    std::thread::sleep(Duration::from_millis(300));
    let pasted = "pasted ✓ text\n".repeat(200);
    let note = input.paste_text(&pasted).unwrap();
    client.wait_for(&pasted).unwrap();
    println!("paste note: {note:?}");
    assert_eq!(wl_paste().as_deref(), Some("the person's own"));
    clear(&mut *input, &client);

    // Switching off stops input at once and lets go of what is held.
    input.key("SHIFT", true).unwrap();
    backend.set_direct_control(false);
    refused(input.type_text("x"));
    assert!(backend.readiness().ready, "pictures still work");
    backend.set_direct_control(true);
    input.key("A", true).unwrap();
    input.key("A", false).unwrap();
    client.wait_for("a").expect("Shift was let go of");

    // Behind a lock screen there are neither pictures nor input.
    if let Ok(program) = std::env::var("HARNESS_TEST_LOCK") {
        let mut lock = Command::new(&program).spawn().unwrap();
        let started = Instant::now();
        while backend.readiness().ready {
            assert!(started.elapsed() < Duration::from_secs(10), "the lock screen was not noticed");
            std::thread::sleep(Duration::from_millis(50));
        }
        println!("locked: {:?} after {:?}", backend.readiness(), started.elapsed());
        assert!(input.type_text("x").unwrap_err().to_string().starts_with("no_interactive_desktop"));
        assert!(backend.capture(&CaptureRegion::default()).is_err());
        std::thread::sleep(Duration::from_secs(1));
        assert!(Command::new("kill").args(["-USR1", &lock.id().to_string()]).status().unwrap().success());
        assert!(lock.wait().unwrap().success());
        let started = Instant::now();
        while !backend.readiness().ready {
            assert!(started.elapsed() < Duration::from_secs(10), "the unlock was not noticed: {:?}", backend.readiness());
            std::thread::sleep(Duration::from_millis(50));
        }
        client.wait_for("a").expect("nothing was typed behind the lock screen");
    }
    drop(input);
    drop(client);
    drop(backend);

    // The switch starts off each time, and a grant is asked for again only where the desktop keeps none.
    let again = WaylandBackend::open_with(&token, SessionKind::Full).unwrap();
    std::thread::sleep(Duration::from_secs(3));
    let kept = std::fs::read_dir(&dir).unwrap().any(|file| file.unwrap().file_name().to_string_lossy().starts_with("wayland-screencast-token"));
    println!("after a restart: {:?}, token kept: {kept}", again.readiness());
    assert_eq!(again.readiness().ready, kept);
    assert_eq!(again.input_access(), InputAccess::Direct { on: false });
    drop(again);
    let _ = std::fs::remove_dir_all(dir);
}

/// Measures what a real client keeps up with; `HARNESS_TEST_WAYLAND_RATES` lists characters per second.
#[test]
fn typing_rate_sweep() {
    let Ok(rates) = std::env::var("HARNESS_TEST_WAYLAND_RATES") else { return };
    let dir = std::env::temp_dir().join(format!("hc-wayland-rate-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    set_portal_answer("yes");
    let backend = WaylandBackend::open_with(&dir.join("token"), SessionKind::InputOnly).unwrap();
    backend.request_permission();
    wait_ready(&backend, 15);
    let ascii: String = "The quick brown fox, JUMPS over 13 lazy dogs! ".repeat(30);
    let mixed: String = "abc XYZ éñß Ω Ж € 日本語 ✓ 😀 ".repeat(20);
    for (kind, text) in [("ascii", &ascii), ("mixed", &mixed)] {
        for rate in rates.split(',') {
            let rate: u32 = rate.parse().unwrap();
            let client = TextClient::start(&dir, &format!("{kind}-{rate}.txt"));
            std::thread::sleep(Duration::from_millis(300));
            let mut input = backend.input_at_rate(rate).unwrap();
            let started = Instant::now();
            input.type_text(text).unwrap();
            let elapsed = started.elapsed().as_secs_f64();
            let result = client.wait_for(text);
            println!("wayland {kind} requested {rate}/s achieved {:.0}/s: {}", text.chars().count() as f64 / elapsed, result.as_ref().map_or_else(|message| message.as_str(), |()| "OK"));
        }
    }
    // The batch limit itself, which is the most a tool call can ever ask for: a contract.
    let client = TextClient::start(&dir, "at-limit.txt");
    std::thread::sleep(Duration::from_millis(300));
    let at_limit = "x".repeat(harness_companion_protocol::DESKTOP_TEXT_BYTES as usize);
    backend.input().unwrap().paste_text(&at_limit).unwrap();
    client.wait_for(&at_limit).unwrap();
    println!("wayland paste of {} bytes arrived whole", at_limit.len());
    // Over that limit, so a measurement rather than a contract. The batch check refuses it before this.
    let client = TextClient::start(&dir, "over-limit.txt");
    std::thread::sleep(Duration::from_millis(300));
    let over = "x".repeat(84_000);
    let note = backend.input().unwrap().paste_text(&over);
    println!("wayland paste of {} bytes: {:?}, {:?}", over.len(), note, client.wait_for(&over).map_err(|message| message[..message.len().min(60)].to_owned()));
    drop(client);
    let _ = std::fs::remove_dir_all(dir);
}
