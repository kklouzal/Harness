//! Real frames through a real PipeWire daemon, with this process as both ends: a private daemon, a
//! test producer offering a padded BGRx stream, and the capture code under test. There is no session
//! manager, so this also proves the stream links itself. Requires the `pipewire` binary.
use super::*;
use std::os::unix::net::UnixStream;
use std::process::{Child, Command, Stdio};
use std::sync::atomic::AtomicBool;

const WIDTH: u32 = 64;
const HEIGHT: u32 = 48;
const STRIDE: u32 = WIDTH * 4 + 8; // Eight bytes of padding per row.

struct Daemon {
    child: Child,
    socket: std::path::PathBuf,
    runtime: std::path::PathBuf,
}

impl Daemon {
    fn start() -> Self {
        let runtime = std::env::temp_dir().join(format!("hcpw-{}-{:?}", std::process::id(), std::thread::current().id()).replace(['(', ')'], ""));
        std::fs::create_dir_all(&runtime).unwrap();
        let child = Command::new("pipewire")
            .env("XDG_RUNTIME_DIR", &runtime)
            .env_remove("PIPEWIRE_REMOTE")
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn()
            .expect("the pipewire binary is required for this test");
        let socket = runtime.join("pipewire-0");
        let started = Instant::now();
        while UnixStream::connect(&socket).is_err() {
            assert!(started.elapsed() < Duration::from_secs(10), "the daemon did not start");
            std::thread::sleep(Duration::from_millis(10));
        }
        Self { child, socket, runtime }
    }

    fn fd(&self) -> OwnedFd {
        UnixStream::connect(&self.socket).unwrap().into()
    }

    fn stop(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

impl Drop for Daemon {
    fn drop(&mut self) {
        self.stop();
        let _ = std::fs::remove_dir_all(&self.runtime);
    }
}

fn producer_format() -> Vec<u8> {
    use spa::param::format::{FormatProperties, MediaSubtype, MediaType};
    use spa::param::video::VideoFormat;
    let object = pw::spa::pod::object!(
        pw::spa::utils::SpaTypes::ObjectParamFormat,
        pw::spa::param::ParamType::EnumFormat,
        pw::spa::pod::property!(FormatProperties::MediaType, Id, MediaType::Video),
        pw::spa::pod::property!(FormatProperties::MediaSubtype, Id, MediaSubtype::Raw),
        pw::spa::pod::property!(FormatProperties::VideoFormat, Id, VideoFormat::BGRx),
        pw::spa::pod::property!(FormatProperties::VideoSize, Rectangle, pw::spa::utils::Rectangle { width: WIDTH, height: HEIGHT }),
        pw::spa::pod::property!(FormatProperties::VideoFramerate, Fraction, pw::spa::utils::Fraction { num: 30, denom: 1 }),
    );
    serialize_pod(pw::spa::pod::Value::Object(object))
}

fn producer_buffers() -> Vec<u8> {
    let int = |key, value| pw::spa::pod::Property { key, flags: pw::spa::pod::PropertyFlags::empty(), value: pw::spa::pod::Value::Int(value) };
    let object = pw::spa::pod::Object {
        type_: pw::spa::utils::SpaTypes::ObjectParamBuffers.as_raw(),
        id: pw::spa::param::ParamType::Buffers.as_raw(),
        properties: vec![
            int(spa::sys::SPA_PARAM_BUFFERS_buffers, 4),
            int(spa::sys::SPA_PARAM_BUFFERS_blocks, 1),
            int(spa::sys::SPA_PARAM_BUFFERS_size, (STRIDE * HEIGHT) as i32),
            int(spa::sys::SPA_PARAM_BUFFERS_stride, STRIDE as i32),
        ],
    };
    serialize_pod(pw::spa::pod::Value::Object(object))
}

/// Runs a producer until `stop`; sends its node id once it has one.
fn run_producer(fd: OwnedFd, node: std::sync::mpsc::Sender<u32>, stop: Arc<AtomicBool>) {
    pw::init();
    let main_loop = pw::main_loop::MainLoopRc::new(None).unwrap();
    let context = pw::context::ContextRc::new(&main_loop, None).unwrap();
    let core = context.connect_fd_rc(fd, None).unwrap();
    let properties = pw::properties::properties! {
        *pw::keys::MEDIA_CLASS => "Video/Source",
        *pw::keys::MEDIA_TYPE => "Video",
        *pw::keys::MEDIA_CATEGORY => "Source",
        *pw::keys::NODE_NAME => "harness-test-source",
    };
    let stream = pw::stream::StreamRc::new(core.clone(), "harness-test-source", properties).unwrap();
    let node_sender = node.clone();
    let _listener = stream
        .add_local_listener_with_user_data(())
        .state_changed(move |stream, (), _, _| {
            let id = stream.node_id();
            if id != u32::MAX {
                let _ = node_sender.send(id);
            }
        })
        .param_changed(|stream, (), id, param| {
            if param.is_some() && id == pw::spa::param::ParamType::Format.as_raw() {
                let buffers = producer_buffers();
                let _ = stream.update_params(&mut [Pod::from_bytes(&buffers).unwrap()]);
            }
        })
        .process(|stream, ()| {
            let Some(mut buffer) = stream.dequeue_buffer() else { return };
            let datas = buffer.datas_mut();
            let Some(data) = datas.first_mut() else { return };
            let Some(bytes) = data.data() else { return };
            if bytes.len() < (STRIDE * HEIGHT) as usize {
                return;
            }
            // Blue, green, red, unused; the padding is a value that must never appear in a frame.
            for row in bytes.chunks_mut(STRIDE as usize).take(HEIGHT as usize) {
                row.fill(0xee);
                for pixel in row[..WIDTH as usize * 4].as_chunks_mut::<4>().0 {
                    pixel.copy_from_slice(&[10, 20, 30, 0]);
                }
            }
            let chunk = data.chunk_mut();
            *chunk.offset_mut() = 0;
            *chunk.stride_mut() = STRIDE as i32;
            *chunk.size_mut() = STRIDE * HEIGHT;
        })
        .register()
        .unwrap();
    let format = producer_format();
    stream
        .connect(
            spa::utils::Direction::Output,
            None,
            pw::stream::StreamFlags::MAP_BUFFERS,
            &mut [Pod::from_bytes(&format).unwrap()],
        )
        .unwrap();
    let timer_loop = main_loop.clone();
    let timer = main_loop.loop_().add_timer(move |_| {
        if stop.load(Ordering::SeqCst) {
            timer_loop.quit();
        }
    });
    let _ = timer.update_timer(Some(Duration::from_millis(20)), Some(Duration::from_millis(20))).into_result();
    main_loop.run();
}

#[test]
fn frames_arrive_through_a_real_daemon_without_a_session_manager() {
    let mut daemon = Daemon::start();
    let stop = Arc::new(AtomicBool::new(false));
    let (node_sender, node_receiver) = std::sync::mpsc::channel();
    let producer_fd = daemon.fd();
    let producer_stop = stop.clone();
    let producer = std::thread::spawn(move || run_producer(producer_fd, node_sender, producer_stop));
    let node = node_receiver.recv_timeout(Duration::from_secs(10)).expect("the producer has a node");

    let frames = FrameStore::new();
    let (commands, events) = async_channel::unbounded();
    let handle = PipewireHandle::start(daemon.fd(), Some(daemon.fd()), vec![node], frames.clone(), commands).unwrap();
    let frame = frames.latest(node, Duration::from_secs(10)).expect("a frame arrives after the stream links itself");
    assert_eq!(frames.negotiated_size(node), Some((WIDTH, HEIGHT)));
    let rgba = frame.to_rgba_in_units((WIDTH, HEIGHT), (0, 0, WIDTH, HEIGHT));
    assert_eq!(rgba.len(), (WIDTH * HEIGHT * 4) as usize);
    assert!(rgba.as_chunks::<4>().0.iter().all(|pixel| *pixel == [30, 20, 10, 255]), "padding or channel order leaked into the frame");
    // Half size in OS units, as on a scaled output.
    let scaled = frame.to_rgba_in_units((WIDTH / 2, HEIGHT / 2), (0, 0, WIDTH / 2, HEIGHT / 2));
    assert_eq!(&scaled[..4], [30, 20, 10, 255]);

    // A fresh frame keeps arriving while the producer runs, and the store never grows past one.
    drop(frame);
    let first = frames.latest(node, Duration::ZERO).unwrap();
    let different = {
        let started = Instant::now();
        loop {
            let current = frames.latest(node, Duration::ZERO).unwrap();
            if !Arc::ptr_eq(&current, &first) {
                break true;
            }
            if started.elapsed() > Duration::from_secs(5) {
                break false;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
    };
    assert!(different, "frames stopped arriving");
    drop(first);

    stop.store(true, Ordering::SeqCst);
    producer.join().unwrap();
    let stopped = Instant::now();
    while !matches!(events.try_recv(), Ok(super::Command::SharingEnded)) {
        assert!(stopped.elapsed() < Duration::from_secs(10), "no report that the source went away");
        std::thread::sleep(Duration::from_millis(10));
    }
    drop(handle);
    assert!(frames.latest(node, Duration::ZERO).is_none(), "ending the session forgets its frames");
    daemon.stop();
}

#[test]
fn losing_the_daemon_reports_the_stream_lost() {
    let mut daemon = Daemon::start();
    let stop = Arc::new(AtomicBool::new(false));
    let (node_sender, node_receiver) = std::sync::mpsc::channel();
    let producer_fd = daemon.fd();
    let producer_stop = stop.clone();
    let producer = std::thread::spawn(move || run_producer(producer_fd, node_sender, producer_stop));
    let node = node_receiver.recv_timeout(Duration::from_secs(10)).unwrap();
    let frames = FrameStore::new();
    let (commands, events) = async_channel::unbounded();
    let handle = PipewireHandle::start(daemon.fd(), Some(daemon.fd()), vec![node], frames.clone(), commands).unwrap();
    frames.latest(node, Duration::from_secs(10)).expect("a frame");
    daemon.stop();
    let started = Instant::now();
    let lost = loop {
        if let Ok(super::Command::StreamLost(reason)) = events.try_recv() {
            break reason;
        }
        assert!(started.elapsed() < Duration::from_secs(10), "no report that the stream was lost");
        std::thread::sleep(Duration::from_millis(10));
    };
    assert!(lost.contains("stream"), "{lost}");
    stop.store(true, Ordering::SeqCst);
    let _ = producer.join();
    drop(handle);
}
