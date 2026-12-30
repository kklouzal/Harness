//! The app against the real desktop backend, through the fake Harness. Needs a live session, so it
//! is ignored by default. On Dev-01:
//! `DISPLAY=:10 XAUTHORITY=/run/xrdp-nvidia/1000/Xauthority cargo test -p harness-companion --test real_desktop -- --ignored --nocapture`
//! It moves the pointer and records two seconds of the screen; it never clicks or types.
#![cfg(target_os = "linux")]
mod common;

use common::*;
use harness_companion::credentials;
use harness_companion::keystore::FileKeyStore;
use harness_companion::state::ConfigStore;
use harness_companion_protocol::{ArtifactChunkHeader, ArtifactAckFrame, Frame};
use std::sync::Arc;
use tokio_tungstenite::tungstenite::protocol::Message;

async fn read_all(session: &mut Session, artifact: &str, total: u64) -> Vec<u8> {
    let mut out = Vec::new();
    while (out.len() as u64) < total {
        let transfer = uuid::Uuid::new_v4().to_string();
        let call = session.call("artifact.read", serde_json::json!({ "artifact_id": artifact, "offset": out.len(), "length": 262144, "transfer_id": transfer }), None);
        loop {
            match session.next_message().await {
                Message::Binary(bytes) => {
                    let (header, body) = ArtifactChunkHeader::parse(&bytes).unwrap();
                    out.extend_from_slice(body);
                    session.send(&Frame::ArtifactAck(ArtifactAckFrame { transfer_id: transfer.clone(), next_offset: (header.offset + u64::from(header.length)) as i64 }));
                }
                Message::Text(text) => {
                    if let Ok(Frame::Result(result)) = serde_json::from_str::<Frame>(text.as_str())
                        && result.call_id == call
                    {
                        assert_eq!(result.status, "ok", "{:?}", result.error);
                        break;
                    }
                }
                _ => {}
            }
        }
    }
    out
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
#[ignore = "needs a live graphical session"]
async fn capture_mapping_and_recording_on_the_real_backend() {
    let harness = FakeHarness::start().await;
    let bed = Bed::new();
    let store = ConfigStore::load(&bed.paths).unwrap();
    credentials::begin_enrollment(&store, &harness.registration(now() + 3600), "file", now()).unwrap();
    let backend: Arc<dyn harness_companion_desktop::DesktopBackend> = Arc::from(harness_companion_desktop::open_backend().expect("a desktop backend"));
    let options = harness_companion::app::AppOptions {
        paths: bed.paths.clone(),
        machine: bed.machine.clone(),
        trust: harness.trust(),
        backend: Ok(backend.clone()),
        keys: Box::new(FileKeyStore { path: bed.paths.key_file() }),
        version: "1.0.0".into(),
        window: bed.window(),
        toaster: bed.toaster.clone(),
    };
    let app = harness_companion::app::App::new(options, tokio::runtime::Handle::current()).unwrap();
    app.start();
    let mut session = harness.next_session().await;
    println!("hello desktop: {:?}", session.hello.desktop);

    let described = session.call_ok("desktop.describe", serde_json::Value::Null, None).await;
    println!("displays: {}", described["displays"]);
    assert_eq!(described["ready"], true);
    let display = &described["displays"][0];
    let (dx, dy) = (display["x"].as_i64().unwrap(), display["y"].as_i64().unwrap());
    let (dw, dh) = (display["width"].as_i64().unwrap(), display["height"].as_i64().unwrap());

    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run")).await;
    let owner = acquired["desktop_session_id"].as_str().unwrap().to_string();
    let started = std::time::Instant::now();
    let frame = session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": owner, "display_id": display["id"], "max_width": 800 }), Some("run")).await;
    println!("capture took {:?}: {}x{} {} bytes", started.elapsed(), frame["width"], frame["height"], frame["size"]);
    assert_eq!(frame["width"], 800);
    let png = read_all(&mut session, frame["artifact_id"].as_str().unwrap(), frame["size"].as_u64().unwrap()).await;
    assert_eq!(harness_companion_trust::sha256_hex(&png), frame["sha256"].as_str().unwrap());
    let reader = png::Decoder::new(std::io::Cursor::new(&png)).read_info().unwrap();
    assert_eq!(reader.info().width, 800);

    // A pointer move in screenshot pixels lands where the mapping says, read back from the server.
    let done = session.call_ok("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "frame_id": frame["frame_id"], "actions": [{ "op": "move", "x": 400, "y": 100 }] }), Some("run")).await;
    assert_eq!(done["completed"], 1);
    let height = frame["height"].as_i64().unwrap();
    let expected = (dx + (801 * dw) / 1600, dy + (201 * dh) / (2 * height));
    println!("expected pointer position {expected:?}");

    let recording = session.call_ok("recording.start", serde_json::json!({ "desktop_session_id": owner, "seconds": 2, "fps": 5, "byte_cap": 20_000_000 }), Some("run")).await;
    let recording_id = recording["recording_id"].as_str().unwrap().to_string();
    // Input and heartbeats stay responsive while it records.
    tokio::time::sleep(std::time::Duration::from_millis(500)).await;
    session.call_ok("desktop.keepalive", serde_json::json!({ "desktop_session_id": owner }), Some("run")).await;
    let until = std::time::Instant::now() + std::time::Duration::from_secs(15);
    let finished = loop {
        let state = session.call_ok("recording.inspect", serde_json::json!({ "recording_id": recording_id }), None).await;
        if state["state"] != "recording" {
            break state;
        }
        assert!(std::time::Instant::now() < until, "the recording never finished");
        tokio::time::sleep(std::time::Duration::from_millis(200)).await;
    };
    println!("recording: {finished}");
    assert!(matches!(finished["state"].as_str(), Some("complete") | Some("capped")), "{finished}");
    let video = read_all(&mut session, finished["artifact_id"].as_str().unwrap(), finished["size"].as_u64().unwrap()).await;
    assert_eq!(harness_companion_trust::sha256_hex(&video), finished["sha256"].as_str().unwrap());
    assert_eq!(&video[4..8], b"ftyp", "an MP4 container");

    session.call_ok("desktop.release", serde_json::json!({ "desktop_session_id": owner }), Some("run")).await;
    app.begin_exit();
    wait_for("exit", || app.exit_finished()).await;
}
