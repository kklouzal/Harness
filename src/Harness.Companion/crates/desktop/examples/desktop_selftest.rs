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
input (acts on the focused window):
  move X Y | click X Y | scroll DX DY [pixels]
  key NAME | chord NAME...     named keys
  type TEXT | type-file FILE [RATE_MEASURE_ONLY]
  paste TEXT | paste-file FILE
windows only:
  windows-input                full round trip against a window it creates";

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

fn run(command: &str, arguments: &[String]) -> Result<(), String> {
    #[cfg(windows)]
    if command == "windows-input" {
        return windows_input::run();
    }
    let backend = open_backend().map_err(|error| error.to_string())?;
    let text = |error: harness_companion_desktop::DesktopError| error.to_string();
    let number = |index: usize| -> Result<i32, String> { arguments.get(index).ok_or("missing number")?.parse().map_err(|error: std::num::ParseIntError| error.to_string()) };
    match command {
        "describe" => describe(&*backend),
        "wait-ready" => {
            backend.request_permission();
            let deadline = Instant::now() + Duration::from_secs(number(0)? as u64);
            loop {
                let readiness = backend.readiness();
                if readiness.ready {
                    return describe(&*backend);
                }
                if Instant::now() >= deadline {
                    return Err(format!("not ready: {:?}: {:?}", readiness.code, readiness.reason));
                }
                std::thread::sleep(Duration::from_millis(100));
            }
        }
        "capture" => {
            let region = CaptureRegion { display_id: arguments.get(1).cloned(), crop: None };
            let frame = backend.capture(&region).map_err(text)?;
            let mut out = format!("P6\n{} {}\n255\n", frame.width, frame.height).into_bytes();
            out.extend(frame.rgba.chunks_exact(4).flat_map(|pixel| [pixel[0], pixel[1], pixel[2]]));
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
            let mut input = backend.input().map_err(text)?;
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
            let note = backend.input().map_err(text)?.paste_text(&content).map_err(text)?;
            println!("pasted {} bytes in {:?}; note: {note:?}", content.len(), started.elapsed());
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
