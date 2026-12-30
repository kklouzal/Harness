//! Manual self-test of whichever backend `open_backend` selects: `cargo run --release --example
//! desktop_selftest -- help`. Read-only commands touch nothing. Commands marked as input act on
//! whatever has focus, so run them only with a throwaway window in front; `windows-input` makes its
//! own window and checks the result. See `crates/desktop/SELFTEST.md`.
use harness_companion_desktop::{Button, CaptureRegion, DesktopBackend, RecordingRequest, ScrollUnit, open_backend};
use std::time::{Duration, Instant};

const HELP: &str = "desktop_selftest COMMAND
read-only:
  describe                     readiness, displays and capabilities
  wait-ready SECONDS           ask for permission if needed, wait for readiness
  capture FILE.ppm [DISPLAY]   one frame of a display
  bench-capture COUNT          capture timing of the primary display
  record FILE.mp4 SECONDS FPS  bounded recording; stops at 256 MiB
  glow SECONDS                 the glow on each display in turn, and what a capture shows of it
input (acts on the focused window):
  move X Y | click X Y | right-click X Y | scroll DX DY [pixels]
  key NAME | chord NAME...     named keys
  type TEXT | type-file FILE [RATE]   RATE overrides characters per second, for measuring
  paste TEXT | paste-file FILE
windows only:
  windows-input                full round trip against a window it creates
  pointer-sweep                moves to every pixel of each axis and reads the pointer back
  capture-compare COUNT DIR    fresh duplications against GDI; a frame that differs is saved in DIR
  capture-watch SECONDS        captures in a loop and prints when the path or result changes, for a UAC prompt or a lock";

fn main() {
    let arguments: Vec<String> = std::env::args().skip(1).collect();
    let command = arguments.first().map_or("help", String::as_str);
    if matches!(command, "help" | "--help" | "-h") {
        println!("{HELP}");
        return;
    }
    if let Err(message) = run(command, &arguments[1..]) {
        eprintln!("FAILED: {message}");
        std::process::exit(1);
    }
}

fn wait_ready(backend: &dyn DesktopBackend, longest: Duration) -> Result<(), String> {
    backend.request_permission();
    let deadline = Instant::now() + longest;
    loop {
        let readiness = backend.readiness();
        if readiness.ready {
            return Ok(());
        }
        if Instant::now() >= deadline {
            return Err(format!("not ready: {:?}: {:?}", readiness.code, readiness.reason));
        }
        std::thread::sleep(Duration::from_millis(100));
    }
}

fn run(command: &str, arguments: &[String]) -> Result<(), String> {
    #[cfg(windows)]
    if command == "windows-input" {
        return windows_input::run();
    }
    #[cfg(windows)]
    if command == "pointer-sweep" {
        return windows_input::pointer_sweep();
    }
    #[cfg(windows)]
    if command == "capture-watch" {
        return windows_input::capture_watch(arguments.first().ok_or("missing seconds")?.parse().map_err(|error: std::num::ParseIntError| error.to_string())?);
    }
    #[cfg(windows)]
    if command == "capture-compare" {
        let count = arguments.first().ok_or("missing count")?.parse().map_err(|error: std::num::ParseIntError| error.to_string())?;
        return windows_input::capture_compare(count, arguments.get(1).ok_or("missing directory")?);
    }
    let backend = open_backend().map_err(|error| error.to_string())?;
    let text = |error: harness_companion_desktop::DesktopError| error.to_string();
    let number = |index: usize| -> Result<i32, String> { arguments.get(index).ok_or("missing number")?.parse().map_err(|error: std::num::ParseIntError| error.to_string()) };
    match command {
        "describe" => describe(&*backend),
        "wait-ready" => {
            wait_ready(&*backend, Duration::from_secs(number(0)? as u64))?;
            describe(&*backend)
        }
        "capture" => {
            let region = CaptureRegion { display_id: arguments.get(1).cloned(), crop: None };
            let frame = backend.capture(&region).map_err(text)?;
            let mut out = format!("P6\n{} {}\n255\n", frame.width, frame.height).into_bytes();
            out.extend(frame.rgba.as_chunks::<4>().0.iter().flat_map(|pixel| [pixel[0], pixel[1], pixel[2]]));
            std::fs::write(arguments.first().ok_or("missing file")?, out).map_err(|error| error.to_string())?;
            println!("display {} at {},{}: {}x{} generation {}", frame.display_id, frame.origin_x, frame.origin_y, frame.width, frame.height, frame.generation);
            Ok(())
        }
        "bench-capture" => {
            let count = number(0)? as usize;
            let mut times = Vec::with_capacity(count);
            let mut size = (0, 0);
            for _ in 0..count {
                let started = Instant::now();
                let frame = backend.capture(&CaptureRegion::default()).map_err(text)?;
                times.push(started.elapsed());
                size = (frame.width, frame.height);
            }
            times.sort();
            println!(
                "{}x{}: median {:?}, p90 {:?}, max {:?} over {count} captures",
                size.0,
                size.1,
                times[count / 2],
                times[count * 9 / 10],
                times[count - 1]
            );
            Ok(())
        }
        "record" => {
            let seconds = number(1)? as u64;
            let mut session = backend
                .start_recording(RecordingRequest {
                    region: CaptureRegion::default(),
                    max_duration: Duration::from_secs(seconds),
                    fps: number(2)? as u32,
                    max_width: 1920,
                    max_height: 1080,
                    byte_cap: 256 << 20,
                    output: arguments.first().ok_or("missing file")?.into(),
                })
                .map_err(text)?;
            let outcome = loop {
                if let Some(outcome) = session.poll() {
                    break outcome;
                }
                std::thread::sleep(Duration::from_millis(50));
            };
            println!("{outcome:?}");
            Ok(())
        }
        "glow" => {
            let seconds = Duration::from_secs(number(0)? as u64);
            wait_ready(&*backend, Duration::from_secs(60))?;
            let edge = |display: &str| {
                let frame = backend.capture(&CaptureRegion { display_id: Some(display.into()), crop: None }).map_err(text)?;
                Ok::<_, String>(frame.rgba.as_chunks::<4>().0[(frame.height / 2 * frame.width) as usize])
            };
            for display in backend.layout().map_err(text)?.displays {
                let without = edge(&display.id)?;
                backend.show_glow(std::slice::from_ref(&display.id));
                println!("{} at {},{}: look at its edges for {seconds:?}", display.id, display.x, display.y);
                std::thread::sleep(seconds);
                println!("  its left edge in a capture: {without:?} without the glow, {:?} with it", edge(&display.id)?);
            }
            backend.show_glow(&[]);
            backend.wait_for_glow_to_go(Duration::from_secs(5));
            backend.glow_problem().map_or(Ok(()), Err)
        }
        "move" => {
            backend.input().map_err(text)?.move_pointer(number(0)?, number(1)?).map_err(text)?;
            Ok(())
        }
        "click" => {
            let mut input = backend.input().map_err(text)?;
            input.move_pointer(number(0)?, number(1)?).map_err(text)?;
            input.button(Button::Left, true).map_err(text)?;
            input.button(Button::Left, false).map_err(text)?;
            Ok(())
        }
        "right-click" => {
            let mut input = backend.input().map_err(text)?;
            input.move_pointer(number(0)?, number(1)?).map_err(text)?;
            input.button(Button::Right, true).map_err(text)?;
            input.button(Button::Right, false).map_err(text)?;
            Ok(())
        }
        "scroll" => {
            let unit = if arguments.get(2).is_some_and(|unit| unit == "pixels") { ScrollUnit::Pixels } else { ScrollUnit::WheelTicks };
            backend.input().map_err(text)?.scroll(number(0)?, number(1)?, unit).map_err(text)
        }
        "key" | "chord" => {
            let mut input = backend.input().map_err(text)?;
            for name in arguments {
                input.key(name, true).map_err(text)?;
            }
            for name in arguments.iter().rev() {
                input.key(name, false).map_err(text)?;
            }
            Ok(())
        }
        "type" | "type-file" => {
            let content = if command == "type" {
                arguments.join(" ")
            } else {
                std::fs::read_to_string(arguments.first().ok_or("missing file")?).map_err(|error| error.to_string())?
            };
            let rate = if command == "type-file" { arguments.get(1).map(|_| number(1)) } else { None };
            let mut input = match rate {
                Some(rate) => backend.input_at_rate(rate? as u32).map_err(text)?,
                None => backend.input().map_err(text)?,
            };
            let started = Instant::now();
            input.type_text(&content).map_err(text)?;
            let elapsed = started.elapsed().as_secs_f64();
            println!("typed {} characters in {elapsed:.3} s: {:.0}/s", content.chars().count(), content.chars().count() as f64 / elapsed);
            Ok(())
        }
        "paste" | "paste-file" => {
            let content = if command == "paste" {
                arguments.join(" ")
            } else {
                std::fs::read_to_string(arguments.first().ok_or("missing file")?).map_err(|error| error.to_string())?
            };
            let started = Instant::now();
            #[cfg(windows)]
            {
                let (read, note) = harness_companion_desktop::windows_backend::WindowsBackend::open().paste_measured(&content).map_err(text)?;
                println!("pasted {} bytes in {:?}; read: {read}; note: {note:?}", content.len(), started.elapsed());
            }
            #[cfg(not(windows))]
            {
                let note = backend.input().map_err(text)?.paste_text(&content).map_err(text)?;
                println!("pasted {} bytes in {:?}; note: {note:?}", content.len(), started.elapsed());
            }
            Ok(())
        }
        other => Err(format!("unknown command {other:?}\n{HELP}")),
    }
}

fn describe(backend: &dyn DesktopBackend) -> Result<(), String> {
    let readiness = backend.readiness();
    println!("backend {}: ready={} code={:?} reason={:?}", readiness.backend, readiness.ready, readiness.code, readiness.reason);
    println!("typing rate {}/s, scroll units {:?}, {} key names", backend.typing_rate_per_second(), backend.scroll_units(), backend.key_names().len());
    match backend.layout() {
        Ok(layout) => {
            println!("generation {}", layout.generation);
            for display in layout.displays {
                println!("  {display:?}");
            }
        }
        Err(error) => println!("layout: {error}"),
    }
    Ok(())
}

/// The full round trip on Windows: a window of this program, with an edit control and a pointer log,
/// on every display in turn. Nothing outside it is touched, unless something steals the focus; it
/// then reports the difference rather than typing on.
#[cfg(windows)]
mod windows_input {
    use harness_companion_desktop::windows_backend::WindowsBackend;
    use harness_companion_desktop::{Button, CaptureRegion, DesktopBackend, ScrollUnit};
    use std::sync::atomic::{AtomicI32, AtomicU32, Ordering};
    use std::time::{Duration, Instant};
    use windows::Win32::Foundation::{HINSTANCE, HWND, LPARAM, LRESULT, WPARAM};
    use windows::Win32::Graphics::Gdi::{COLOR_WINDOW, HBRUSH};
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::UI::Input::KeyboardAndMouse::SetFocus;
    use windows::Win32::UI::WindowsAndMessaging::*;
    use windows::core::{PCWSTR, w};

    /// `EM_SETLIMITTEXT`, from a Win32 header the crate's enabled features do not include.
    const EM_SETLIMITTEXT: u32 = 0x00c5;

    static LAST_X: AtomicI32 = AtomicI32::new(i32::MIN);
    static LAST_Y: AtomicI32 = AtomicI32::new(i32::MIN);
    static LEFT_CLICKS: AtomicU32 = AtomicU32::new(0);
    static RIGHT_CLICKS: AtomicU32 = AtomicU32::new(0);
    static WHEEL: AtomicI32 = AtomicI32::new(0);

    unsafe extern "system" fn window_procedure(window: HWND, message: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        let position = || ((lparam.0 & 0xffff) as i16 as i32, ((lparam.0 >> 16) & 0xffff) as i16 as i32);
        match message {
            WM_LBUTTONDOWN => {
                let (x, y) = position();
                LAST_X.store(x, Ordering::SeqCst);
                LAST_Y.store(y, Ordering::SeqCst);
                LEFT_CLICKS.fetch_add(1, Ordering::SeqCst);
                LRESULT(0)
            }
            WM_RBUTTONDOWN => {
                RIGHT_CLICKS.fetch_add(1, Ordering::SeqCst);
                LRESULT(0)
            }
            WM_MOUSEWHEEL => {
                WHEEL.fetch_add(((wparam.0 >> 16) & 0xffff) as i16 as i32, Ordering::SeqCst);
                LRESULT(0)
            }
            // SAFETY: forwards the same arguments this procedure received.
            _ => unsafe { DefWindowProcW(window, message, wparam, lparam) },
        }
    }

    struct TestWindow {
        window: HWND,
        edit: HWND,
    }

    impl TestWindow {
        fn create() -> Result<Self, String> {
            // SAFETY: Win32 calls with valid arguments; the class name and procedure live for the program.
            unsafe {
                let instance: HINSTANCE = GetModuleHandleW(None).map_err(|error| error.to_string())?.into();
                let class = WNDCLASSW {
                    lpfnWndProc: Some(window_procedure),
                    hInstance: instance,
                    lpszClassName: w!("HarnessDesktopSelfTest"),
                    hbrBackground: HBRUSH((COLOR_WINDOW.0 + 1) as isize as *mut _),
                    ..Default::default()
                };
                RegisterClassW(&raw const class);
                let window = CreateWindowExW(WS_EX_TOPMOST, class.lpszClassName, w!("Harness desktop self-test"), WS_OVERLAPPEDWINDOW | WS_VISIBLE, 100, 100, 900, 600, None, None, Some(instance), None).map_err(|error| error.to_string())?;
                let edit = CreateWindowExW(
                    WINDOW_EX_STYLE(0),
                    w!("EDIT"),
                    PCWSTR::null(),
                    WS_CHILD | WS_VISIBLE | WS_VSCROLL | WINDOW_STYLE((ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN) as u32),
                    0,
                    0,
                    880,
                    300,
                    Some(window),
                    None,
                    Some(instance),
                    None,
                )
                .map_err(|error| error.to_string())?;
                SendMessageW(edit, EM_SETLIMITTEXT, Some(WPARAM(1 << 24)), None);
                Ok(Self { window, edit })
            }
        }

        /// Handles this thread's messages for a while; typing arrives through them.
        fn pump(&self, duration: Duration) {
            let until = Instant::now() + duration;
            while Instant::now() < until {
                // SAFETY: a valid message buffer, used by this thread only.
                unsafe {
                    let mut message = MSG::default();
                    while PeekMessageW(&raw mut message, None, 0, 0, PM_REMOVE).as_bool() {
                        let _ = TranslateMessage(&raw const message);
                        DispatchMessageW(&raw const message);
                    }
                }
                std::thread::sleep(Duration::from_millis(2));
            }
        }

        fn focus_edit(&self) {
            // SAFETY: both windows belong to this thread.
            unsafe {
                let _ = SetForegroundWindow(self.window);
                let _ = SetFocus(Some(self.edit));
            }
            self.pump(Duration::from_millis(200));
        }

        fn is_foreground(&self) -> bool {
            // SAFETY: takes no pointers.
            unsafe { GetForegroundWindow() == self.window }
        }

        fn text(&self) -> String {
            // SAFETY: the buffer is as long as the length passed.
            unsafe {
                let length = GetWindowTextLengthW(self.edit) as usize;
                let mut buffer = vec![0u16; length + 1];
                let copied = GetWindowTextW(self.edit, &mut buffer) as usize;
                String::from_utf16_lossy(&buffer[..copied])
            }
        }

        fn clear(&self) {
            // SAFETY: a valid window and an empty string.
            unsafe {
                let _ = SetWindowTextW(self.edit, w!(""));
            }
            self.pump(Duration::from_millis(50));
        }

        fn move_to(&self, x: i32, y: i32) {
            // SAFETY: a valid window of this thread.
            unsafe {
                let _ = SetWindowPos(self.window, Some(HWND_TOPMOST), x, y, 900, 600, SET_WINDOW_POS_FLAGS(0));
            }
            self.pump(Duration::from_millis(300));
        }

        /// Client (0, 0) in OS input units.
        fn client_origin(&self) -> (i32, i32) {
            let mut point = windows::Win32::Foundation::POINT::default();
            // SAFETY: a valid window and out pointer.
            unsafe {
                let _ = windows::Win32::Graphics::Gdi::ClientToScreen(self.window, &raw mut point);
            }
            (point.x, point.y)
        }
    }

    struct Report {
        failures: u32,
    }

    impl Report {
        fn check(&mut self, what: &str, ok: bool, detail: impl std::fmt::Display) {
            println!("{} {what}: {detail}", if ok { "ok  " } else { "FAIL" });
            if !ok {
                self.failures += 1;
            }
        }
    }

    fn save_ppm(path: &str, frame: &harness_companion_desktop::RawFrame) -> Result<(), String> {
        let mut out = format!("P6\n{} {}\n255\n", frame.width, frame.height).into_bytes();
        out.extend(frame.rgba.as_chunks::<4>().0.iter().flat_map(|pixel| [pixel[0], pixel[1], pixel[2]]));
        std::fs::write(path, out).map_err(|error| error.to_string())
    }

    /// Whether Desktop Duplication ever returns another picture than the screen shows: each round uses a new
    /// backend, so a first frame, and the screen is left still in between, with the pointer moving on odd rounds.
    pub fn capture_compare(count: u32, directory: &str) -> Result<(), String> {
        let mean = |frame: &harness_companion_desktop::RawFrame| frame.rgba.as_chunks::<4>().0.iter().step_by(97).map(|p| f64::from(p[0]) + f64::from(p[1]) + f64::from(p[2])).sum::<f64>() / 3.0 / (frame.rgba.len() as f64 / 4.0 / 97.0);
        let mut differing = 0;
        for round in 0..count {
            let backend = WindowsBackend::open();
            if round % 2 == 1 {
                let mut input = backend.input().map_err(|error| error.to_string())?;
                input.move_pointer(200 + round as i32, 200).map_err(|error| error.to_string())?;
            }
            let region = CaptureRegion::default();
            let started = Instant::now();
            let frame = backend.capture(&region).map_err(|error| error.to_string())?;
            let elapsed = started.elapsed();
            let duplicated = backend.last_capture_used_duplication();
            let gdi = backend.capture_gdi(&region).map_err(|error| error.to_string())?;
            let difference = frame.rgba.iter().zip(&gdi.rgba).step_by(97).map(|(a, b)| f64::from(a.abs_diff(*b))).sum::<f64>() / (frame.rgba.len() / 97) as f64;
            let flag = if difference > 16.0 { differing += 1; "DIFFERS" } else { "same" };
            println!("round {round}: {flag} difference {difference:.1}, duplication {duplicated} in {elapsed:?}, mean brightness duplicate {:.1}, gdi {:.1}", mean(&frame), mean(&gdi));
            if difference > 16.0 && differing <= 3 {
                save_ppm(&format!("{directory}\\round{round}-duplicate.ppm"), &frame)?;
                save_ppm(&format!("{directory}\\round{round}-gdi.ppm"), &gdi)?;
            }
            std::thread::sleep(Duration::from_millis(150));
        }
        println!("{differing} of {count} rounds differed");
        Ok(())
    }

    /// What a run of captures does while a prompt or a lock comes and goes. One backend throughout, as
    /// the app and a recording have.
    pub fn capture_watch(seconds: u64) -> Result<(), String> {
        let backend = WindowsBackend::open();
        let started = Instant::now();
        let mut last = String::new();
        while started.elapsed() < Duration::from_secs(seconds) {
            let state = match backend.capture(&CaptureRegion::default()) {
                Ok(frame) => {
                    let bright = frame.rgba.as_chunks::<4>().0.iter().step_by(97).map(|p| u64::from(p[0]) + u64::from(p[1]) + u64::from(p[2])).sum::<u64>() / (frame.rgba.len() as u64 / 4 / 97) / 3;
                    format!("ok duplication={} black={}", backend.last_capture_used_duplication(), bright < 3)
                }
                Err(error) => format!("refused {error}"),
            };
            if state != last {
                println!("{:7.1}s {state}", started.elapsed().as_secs_f64());
                last = state;
            }
            std::thread::sleep(Duration::from_millis(100));
        }
        println!("end: {last}");
        Ok(())
    }

    /// Where a move really lands, read back from the system, across the whole virtual desktop.
    pub fn pointer_sweep() -> Result<(), String> {
        let backend = WindowsBackend::open();
        let mut input = backend.input().map_err(|error| error.to_string())?;
        // SAFETY: take values only.
        let (left, top, width, height) = unsafe { (GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN), GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN)) };
        println!("virtual desktop origin {left},{top} size {width}x{height}");
        let mut read = |x: i32, y: i32| -> Result<(i32, i32), String> {
            input.move_pointer(x, y).map_err(|error| error.to_string())?;
            let mut point = windows::Win32::Foundation::POINT::default();
            // SAFETY: a valid out pointer.
            unsafe { GetCursorPos(&raw mut point) }.map_err(|error| error.to_string())?;
            Ok((point.x, point.y))
        };
        let mut misses = 0u32;
        for x in left..left + width {
            let at = read(x, top + height / 2)?;
            if at.0 != x {
                misses += 1;
                if misses <= 20 {
                    println!("x {x} landed at {}", at.0);
                }
            }
        }
        for y in top..top + height {
            let at = read(left + width / 2, y)?;
            if at.1 != y {
                misses += 1;
                if misses <= 20 {
                    println!("y {y} landed at {}", at.1);
                }
            }
        }
        println!("{misses} of {} positions landed elsewhere", width + height);
        if misses > 0 {
            return Err(format!("{misses} positions missed"));
        }
        Ok(())
    }

    pub fn run() -> Result<(), String> {
        let backend = WindowsBackend::open();
        let mut report = Report { failures: 0 };
        let readiness = backend.readiness();
        println!("readiness: {readiness:?}");
        if !readiness.ready {
            return Err("the desktop is not ready; see the reason above".into());
        }
        let layout = backend.layout().map_err(|error| error.to_string())?;
        for display in &layout.displays {
            println!("display {display:?}");
        }
        let window = TestWindow::create()?;
        window.pump(Duration::from_millis(300));

        for display in &layout.displays {
            window.move_to(display.x + 50, display.y + 50);
            window.focus_edit();
            let region = CaptureRegion { display_id: Some(display.id.clone()), crop: None };
            let started = Instant::now();
            let frame = backend.capture(&region).map_err(|error| error.to_string())?;
            let duplicated = backend.last_capture_used_duplication();
            report.check(&format!("capture {}", display.id), (frame.width, frame.height) == (display.width, display.height), format!("{}x{} in {:?}, duplication {duplicated}", frame.width, frame.height, started.elapsed()));
            // Rotation and channel order: both paths must see the same picture of the same display.
            let gdi = backend.capture_gdi(&region).map_err(|error| error.to_string())?;
            let same_size = (gdi.width, gdi.height) == (frame.width, frame.height);
            let difference = if same_size {
                frame.rgba.iter().zip(&gdi.rgba).step_by(97).map(|(a, b)| f64::from(a.abs_diff(*b))).sum::<f64>() / (frame.rgba.len() / 97) as f64
            } else {
                f64::MAX
            };
            report.check(&format!("duplication and GDI agree on {}", display.id), difference < 16.0, format!("mean difference {difference:.1}"));

            let mut input = backend.input().map_err(|error| error.to_string())?;
            let (client_x, client_y) = window.client_origin();
            let (target_x, target_y) = (client_x + 300, client_y + 450);
            input.move_pointer(target_x, target_y).map_err(|error| error.to_string())?;
            input.button(Button::Left, true).map_err(|error| error.to_string())?;
            input.button(Button::Left, false).map_err(|error| error.to_string())?;
            window.pump(Duration::from_millis(100));
            let (x, y) = (LAST_X.load(Ordering::SeqCst), LAST_Y.load(Ordering::SeqCst));
            report.check(&format!("click lands exactly on {}", display.id), (x, y) == (300, 450), format!("client {x},{y}"));
            drop(input);
        }

        // Back on the primary for the rest.
        let primary = layout.displays.iter().find(|display| display.primary).ok_or("no primary display")?;
        window.move_to(primary.x + 50, primary.y + 50);
        window.focus_edit();
        let mut input = backend.input().map_err(|error| error.to_string())?;

        let (client_x, client_y) = window.client_origin();
        input.move_pointer(client_x + 300, client_y + 450).map_err(|error| error.to_string())?;
        let before_right = RIGHT_CLICKS.load(Ordering::SeqCst);
        input.button(Button::Right, true).map_err(|error| error.to_string())?;
        input.button(Button::Right, false).map_err(|error| error.to_string())?;
        window.pump(Duration::from_millis(100));
        report.check("right button", RIGHT_CLICKS.load(Ordering::SeqCst) == before_right + 1, "");
        WHEEL.store(0, Ordering::SeqCst);
        input.scroll(0, 2, ScrollUnit::WheelTicks).map_err(|error| error.to_string())?;
        window.pump(Duration::from_millis(100));
        report.check("two ticks down is minus 240", WHEEL.load(Ordering::SeqCst) == -240, WHEEL.load(Ordering::SeqCst));

        window.focus_edit();
        for text in ["Hello, World! CTRL+A ~!@#$%^&*()", "é€ñ日本語Ω😀"] {
            window.clear();
            input.type_text(text).map_err(|error| error.to_string())?;
            window.pump(Duration::from_millis(300));
            report.check(&format!("typed {text:?}"), window.text() == text, window.text());
        }
        report.check("still in front", window.is_foreground(), "");

        // The paste threshold and rate: what the edit control keeps at each rate.
        let sample: String = "The quick brown fox, JUMPS over 13 lazy dogs! é€😀 ".chars().cycle().take(1500).collect();
        for rate in [50u32, 100, 200, 400, 800, 1600] {
            window.clear();
            let mut rated = backend.input_at_rate(rate).map_err(|error| error.to_string())?;
            let started = Instant::now();
            // Typing happens on another thread, because this one must keep pumping for the edit control.
            let text = sample.clone();
            let typing = std::thread::spawn(move || rated.type_text(&text).map_err(|error| error.to_string()));
            while !typing.is_finished() {
                window.pump(Duration::from_millis(5));
            }
            typing.join().map_err(|_| "the typing thread panicked")??;
            let achieved = sample.chars().count() as f64 / started.elapsed().as_secs_f64();
            window.pump(Duration::from_millis(500));
            let got = window.text();
            println!("rate {rate}/s achieved {achieved:.0}/s: {}", if got == sample { "exact".to_owned() } else { format!("DIFFERENT, {} of {} characters", got.chars().count(), sample.chars().count()) });
        }

        window.clear();
        let pasted: String = "pasted ünïcödé 😀 line\r\n".repeat(1900);
        let started = Instant::now();
        let note = input.paste_text(&pasted).map_err(|error| error.to_string())?;
        window.pump(Duration::from_millis(500));
        report.check(&format!("paste of {} bytes in {:?}, note {note:?}", pasted.len(), started.elapsed()), window.text() == pasted, format!("{} of {} characters", window.text().chars().count(), pasted.chars().count()));

        // Shift+Home, because a classic EDIT control has no Ctrl+A; real Notepad honors Ctrl+A from these same keys.
        window.clear();
        input.type_text("select me").map_err(|error| error.to_string())?;
        window.pump(Duration::from_millis(200));
        input.key("SHIFT", true).map_err(|error| error.to_string())?;
        input.key("HOME", true).map_err(|error| error.to_string())?;
        input.key("HOME", false).map_err(|error| error.to_string())?;
        input.key("SHIFT", false).map_err(|error| error.to_string())?;
        input.key("DELETE", true).map_err(|error| error.to_string())?;
        input.key("DELETE", false).map_err(|error| error.to_string())?;
        window.pump(Duration::from_millis(300));
        report.check("Shift+Home then Delete empties the edit control", window.text().is_empty(), window.text());

        if report.failures > 0 {
            return Err(format!("{} checks failed", report.failures));
        }
        println!("all checks passed");
        Ok(())
    }
}
