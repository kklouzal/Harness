//! Real portal behavior in a virtual KWin session: run through `tests/wayland_session.sh`, which sets
//! `HARNESS_TEST_WAYLAND`. KDE's own `kde-authorized` permission entry, in the session's private store,
//! grants a first session without a dialog; that session's keyboard then answers the real dialog raised
//! by later ones, as a person would.
//!
//! A virtual KWin without GPU access composites in software and refuses to stream ("Unsupported
//! compositing type"), so capture and pointer motion cannot be exercised here. `SessionKind::InputOnly`
//! exercises everything else on the real portal, and the refusal itself is checked.
#![cfg(target_os = "linux")]
use harness_companion_desktop::linux::wayland::{SessionKind, WaylandBackend};
use harness_companion_desktop::{CaptureRegion, DesktopBackend, Input};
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

    // The compositor cannot stream here, so a full session is refused, and says so, without hanging.
    set_portal_answer("yes");
    let cannot_stream = WaylandBackend::open_with(&dir.join("unused-token"), SessionKind::Full).unwrap();
    cannot_stream.request_permission();
    let started = Instant::now();
    while !cannot_stream.readiness().reason.is_some_and(|reason| reason.contains("not granted")) {
        assert!(started.elapsed() < Duration::from_secs(20), "a full session neither started nor failed: {:?}", cannot_stream.readiness());
        std::thread::sleep(Duration::from_millis(50));
    }
    drop(cannot_stream);

    // Granted.
    let _ = std::fs::remove_file(&token);
    let backend = WaylandBackend::open_with(&token, SessionKind::InputOnly).unwrap();
    backend.request_permission();
    wait_ready(&backend, 15);
    assert!(token.exists(), "a granted session stores its restore token");
    let mode = std::fs::metadata(&token).unwrap();
    assert_eq!(std::os::unix::fs::PermissionsExt::mode(&mode.permissions()) & 0o777, 0o600);
    let first_token = std::fs::read_to_string(&token).unwrap();
    assert!(!first_token.is_empty());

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
    // Over the 61,440-byte batch limit, so a measurement rather than a contract.
    let client = TextClient::start(&dir, "over-limit.txt");
    std::thread::sleep(Duration::from_millis(300));
    let over = "x".repeat(84_000);
    let note = backend.input().unwrap().paste_text(&over);
    println!("wayland paste of {} bytes: {:?}, {:?}", over.len(), note, client.wait_for(&over).map_err(|message| message[..message.len().min(60)].to_owned()));
    drop(client);
    let _ = std::fs::remove_dir_all(dir);
}
