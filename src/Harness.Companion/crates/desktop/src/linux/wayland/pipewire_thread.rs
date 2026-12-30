//! One thread runs a PipeWire loop for the session's streams and keeps the newest frame of each.
//! The store holds exactly one frame per stream, so memory stays bounded by the display sizes.
use super::portal::Command;
use crate::recording::convert::downscale_rgba;
use pipewire as pw;
use pw::spa;
use pw::spa::pod::Pod;
use std::collections::HashMap;
use std::os::fd::OwnedFd;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

/// Frames per second requested from the compositor: the most a recording may use. An unchanged
/// screen delivers none.
const MAX_FPS: u32 = 15;
/// How long a stream waits for a session manager to link it before this process links it. Plasma does
/// not depend on a session manager, and Dev-01 has none installed.
const SELF_LINK_AFTER: Duration = Duration::from_secs(1);

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum PixelOrder {
    Bgrx,
    Rgbx,
    Xrgb,
    Xbgr,
}

/// One frame as delivered, in compositor pixels.
pub(crate) struct StreamFrame {
    width: u32,
    height: u32,
    stride: usize,
    order: PixelOrder,
    data: Vec<u8>,
}

impl StreamFrame {
    /// The frame as RGBA in OS units, cropped to `(x, y, width, height)` of those units. The contract
    /// of `RawFrame` is one pixel per OS unit, so a frame of another size is resampled first.
    pub fn to_rgba_in_units(&self, units: (u32, u32), crop: (i32, i32, u32, u32)) -> Vec<u8> {
        let (width, height) = (self.width as usize, self.height as usize);
        let mut rgba = vec![0u8; width * height * 4];
        for (row, out) in self.data.chunks(self.stride).zip(rgba.chunks_exact_mut(width * 4)) {
            let pixels = row.as_chunks::<4>().0.iter().zip(out.as_chunks_mut::<4>().0);
            match self.order {
                PixelOrder::Bgrx => pixels.for_each(|(from, to)| to.copy_from_slice(&[from[2], from[1], from[0], 255])),
                PixelOrder::Rgbx => pixels.for_each(|(from, to)| to.copy_from_slice(&[from[0], from[1], from[2], 255])),
                PixelOrder::Xrgb => pixels.for_each(|(from, to)| to.copy_from_slice(&[from[1], from[2], from[3], 255])),
                PixelOrder::Xbgr => pixels.for_each(|(from, to)| to.copy_from_slice(&[from[3], from[2], from[1], 255])),
            }
        }
        let scaled = if (self.width, self.height) == units { rgba } else { downscale_rgba(&rgba, (self.width, self.height), units) };
        let (x, y, crop_width, crop_height) = crop;
        if (x, y, crop_width, crop_height) == (0, 0, units.0, units.1) {
            return scaled;
        }
        let mut cropped = Vec::with_capacity(crop_width as usize * crop_height as usize * 4);
        for row in 0..crop_height as usize {
            let start = (y as usize + row) * units.0 as usize * 4 + x as usize * 4;
            cropped.extend_from_slice(&scaled[start..start + crop_width as usize * 4]);
        }
        cropped
    }
}

#[derive(Default)]
struct StreamSlot {
    negotiated: Option<(u32, u32)>,
    order: Option<PixelOrder>,
    frame: Option<Arc<StreamFrame>>,
}

#[derive(Default)]
pub(crate) struct FrameStore {
    slots: Mutex<HashMap<u32, StreamSlot>>,
    arrived: Condvar,
    size_changes: AtomicU64,
}

impl FrameStore {
    pub fn new() -> Arc<Self> {
        Arc::default()
    }

    pub fn negotiated_size(&self, node_id: u32) -> Option<(u32, u32)> {
        self.slots.lock().unwrap().get(&node_id).and_then(|slot| slot.negotiated)
    }

    /// How many times a stream changed size after its first negotiation; part of the generation.
    pub fn size_changes(&self) -> u64 {
        self.size_changes.load(Ordering::SeqCst)
    }

    /// The newest frame; a just-started stream gets `wait` to deliver its first one.
    pub fn latest(&self, node_id: u32, wait: Duration) -> Option<Arc<StreamFrame>> {
        let deadline = Instant::now() + wait;
        let mut slots = self.slots.lock().unwrap();
        loop {
            if let Some(frame) = slots.get(&node_id).and_then(|slot| slot.frame.clone()) {
                return Some(frame);
            }
            let remaining = deadline.saturating_duration_since(Instant::now());
            if remaining.is_zero() {
                return None;
            }
            slots = self.arrived.wait_timeout(slots, remaining).unwrap().0;
        }
    }

    fn set_format(&self, node_id: u32, size: (u32, u32), order: PixelOrder) {
        let mut slots = self.slots.lock().unwrap();
        let slot = slots.entry(node_id).or_default();
        if slot.negotiated.is_some_and(|previous| previous != size) {
            self.size_changes.fetch_add(1, Ordering::SeqCst);
            slot.frame = None;
        }
        slot.negotiated = Some(size);
        slot.order = Some(order);
    }

    fn store(&self, node_id: u32, source: &[u8], stride: usize) {
        let mut slots = self.slots.lock().unwrap();
        let Some(slot) = slots.get_mut(&node_id) else { return };
        let (Some((width, height)), Some(order)) = (slot.negotiated, slot.order) else { return };
        let size = stride * height as usize;
        if source.len() < size {
            return;
        }
        // Reuses the old allocation when no capture still holds it.
        let mut retired = slot.frame.take().and_then(|old| Arc::try_unwrap(old).ok()).map(|old| old.data).unwrap_or_default();
        retired.clear();
        retired.extend_from_slice(&source[..size]);
        slot.frame = Some(Arc::new(StreamFrame { width, height, stride, order, data: retired }));
        self.arrived.notify_all();
    }

    fn forget(&self, nodes: &[u32]) {
        let mut slots = self.slots.lock().unwrap();
        for node in nodes {
            slots.remove(node);
        }
    }
}

/// Ends the thread when dropped.
pub(crate) struct PipewireHandle {
    quit: pw::channel::Sender<()>,
    thread: Option<std::thread::JoinHandle<()>>,
    nodes: Vec<u32>,
    frames: Arc<FrameStore>,
}

impl PipewireHandle {
    /// `fd` is the portal's connection, for the streams. `link_fd` is a connection for linking them
    /// when nothing else does; `None` means this user's default PipeWire socket.
    pub fn start(fd: OwnedFd, link_fd: Option<OwnedFd>, nodes: Vec<u32>, frames: Arc<FrameStore>, commands: async_channel::Sender<Command>) -> Result<Self, String> {
        let (quit, quit_receiver) = pw::channel::channel::<()>();
        let (started, started_receiver) = std::sync::mpsc::channel();
        let (thread_nodes, thread_frames) = (nodes.clone(), frames.clone());
        let thread = std::thread::Builder::new()
            .name("pipewire".into())
            .spawn(move || {
                if let Err(error) = run_loop(fd, link_fd, &thread_nodes, &thread_frames, &commands, quit_receiver, &started) {
                    let _ = started.send(Err(error));
                }
            })
            .map_err(|error| error.to_string())?;
        match started_receiver.recv_timeout(Duration::from_secs(5)) {
            Ok(Ok(())) => Ok(Self { quit, thread: Some(thread), nodes, frames }),
            Ok(Err(error)) => Err(error),
            Err(_) => Err("the PipeWire thread did not start".into()),
        }
    }
}

impl Drop for PipewireHandle {
    fn drop(&mut self) {
        let _ = self.quit.send(());
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
        self.frames.forget(&self.nodes);
    }
}

fn run_loop(
    fd: OwnedFd,
    link_fd: Option<OwnedFd>,
    nodes: &[u32],
    frames: &Arc<FrameStore>,
    commands: &async_channel::Sender<Command>,
    quit: pw::channel::Receiver<()>,
    started: &std::sync::mpsc::Sender<Result<(), String>>,
) -> Result<(), String> {
    pw::init();
    let main_loop = pw::main_loop::MainLoopRc::new(None).map_err(|error| error.to_string())?;
    let context = pw::context::ContextRc::new(&main_loop, None).map_err(|error| error.to_string())?;
    let core = context.connect_fd_rc(fd, None).map_err(|error| error.to_string())?;
    // Set once this side is ending, after which a stream going away is expected.
    let exiting = std::rc::Rc::new(std::cell::Cell::new(false));
    let exit_loop = main_loop.clone();
    let exit_flag = exiting.clone();
    let _quit = quit.attach(main_loop.loop_(), move |()| {
        exit_flag.set(true);
        exit_loop.quit();
    });
    // The daemon going away surfaces here, as an error on the core object itself.
    let core_lost = commands.clone();
    let core_exit_flag = exiting.clone();
    let _core_listener = core
        .add_listener_local()
        .error(move |id, _, _, message| {
            if id == pw::core::PW_ID_CORE && !core_exit_flag.get() {
                let _ = core_lost.try_send(Command::StreamLost(format!("the screen stream failed: {message}")));
            }
        })
        .register();

    // A desktop can stop sharing without closing the session: when Sway's portal goes, nothing else says so and the
    // stream only pauses. What it shared is gone then.
    let registry = core.get_registry_rc().map_err(|error| error.to_string())?;
    let (ended, ended_exit_flag, shared_nodes) = (commands.clone(), exiting.clone(), nodes.to_vec());
    let _registry_listener = registry
        .add_listener_local()
        .global_remove(move |id| {
            if shared_nodes.contains(&id) && !ended_exit_flag.get() {
                let _ = ended.try_send(Command::SharingEnded);
            }
        })
        .register();

    let mut streams = Vec::new();
    for &node_id in nodes {
        let properties = pw::properties::properties! {
            *pw::keys::MEDIA_TYPE => "Video",
            *pw::keys::MEDIA_CATEGORY => "Capture",
            *pw::keys::MEDIA_ROLE => "Screen",
        };
        let stream = pw::stream::StreamRc::new(core.clone(), "harness-companion-capture", properties).map_err(|error| error.to_string())?;
        let (param_frames, process_frames) = (frames.clone(), frames.clone());
        let lost = commands.clone();
        let stream_exit_flag = exiting.clone();
        let listener = stream
            .add_local_listener_with_user_data(())
            .state_changed(move |_, (), _, new| {
                let reason = match new {
                    pw::stream::StreamState::Error(reason) => reason,
                    pw::stream::StreamState::Unconnected => "it disconnected".to_owned(),
                    _ => return,
                };
                if !stream_exit_flag.get() {
                    let _ = lost.try_send(Command::StreamLost(format!("the screen stream failed: {reason}")));
                }
            })
            .param_changed(move |stream, (), id, param| on_param_changed(stream, id, param, node_id, &param_frames))
            .process(move |stream, ()| on_process(stream, node_id, &process_frames))
            .register()
            .map_err(|error| error.to_string())?;
        let format = serialize_format();
        let mut params = [Pod::from_bytes(&format).ok_or("the format pod is invalid")?];
        stream
            .connect(spa::utils::Direction::Input, Some(node_id), pw::stream::StreamFlags::AUTOCONNECT | pw::stream::StreamFlags::MAP_BUFFERS, &mut params)
            .map_err(|error| error.to_string())?;
        streams.push((stream, node_id, listener));
    }
    // The portal's connection hides everything but its own nodes, the link factory included, so a link
    // has to come from a connection of its own. Any process of this user can open that one; the portal's
    // grant is still what gave this process the stream. The timer owns the streams and any links it
    // makes, so all of them live until the loop ends, and the daemon removes the links with the connection.
    let timer_context = context.clone();
    let timer_frames = frames.clone();
    let link_core = std::cell::RefCell::new(None);
    let links = std::cell::RefCell::new(Vec::<pw::link::Link>::new());
    let link_fd = std::cell::RefCell::new(link_fd);
    let self_link = main_loop.loop_().add_timer(move |_| {
        for (stream, target, _listener) in &streams {
            if timer_frames.negotiated_size(*target).is_some() {
                continue;
            }
            let properties = pw::properties::properties! {
                "link.output.node" => target.to_string(),
                "link.input.node" => stream.node_id().to_string(),
                "object.linger" => "false",
            };
            let mut core_slot = link_core.borrow_mut();
            if core_slot.is_none() {
                *core_slot = match link_fd.borrow_mut().take() {
                    Some(fd) => timer_context.connect_fd_rc(fd, None).ok(),
                    None => timer_context.connect_rc(None).ok(),
                };
            }
            if let Some(core) = core_slot.as_ref()
                && let Ok(link) = core.create_object::<pw::link::Link>("link-factory", &properties)
            {
                links.borrow_mut().push(link);
            }
        }
    });
    let _ = self_link.update_timer(Some(SELF_LINK_AFTER), None).into_result();
    let _ = started.send(Ok(()));
    main_loop.run();
    Ok(())
}

fn serialize_pod(value: pw::spa::pod::Value) -> Vec<u8> {
    pw::spa::pod::serialize::PodSerializer::serialize(std::io::Cursor::new(Vec::new()), &value).expect("a fixed pod serializes").0.into_inner()
}

/// Packed 8-bit formats only: nothing here maps GPU buffers, so offering no modifiers makes the
/// compositor use shared memory.
fn serialize_format() -> Vec<u8> {
    use spa::param::format::{FormatProperties, MediaSubtype, MediaType};
    use spa::param::video::VideoFormat;
    let object = pw::spa::pod::object!(
        pw::spa::utils::SpaTypes::ObjectParamFormat,
        pw::spa::param::ParamType::EnumFormat,
        pw::spa::pod::property!(FormatProperties::MediaType, Id, MediaType::Video),
        pw::spa::pod::property!(FormatProperties::MediaSubtype, Id, MediaSubtype::Raw),
        pw::spa::pod::property!(
            FormatProperties::VideoFormat,
            Choice,
            Enum,
            Id,
            VideoFormat::BGRx,
            VideoFormat::BGRx,
            VideoFormat::BGRA,
            VideoFormat::RGBx,
            VideoFormat::RGBA,
            VideoFormat::xRGB,
            VideoFormat::ARGB,
            VideoFormat::xBGR,
            VideoFormat::ABGR
        ),
        pw::spa::pod::property!(
            FormatProperties::VideoSize,
            Choice,
            Range,
            Rectangle,
            pw::spa::utils::Rectangle { width: 1920, height: 1080 },
            pw::spa::utils::Rectangle { width: 1, height: 1 },
            pw::spa::utils::Rectangle { width: 16384, height: 16384 }
        ),
        pw::spa::pod::property!(
            FormatProperties::VideoFramerate,
            Choice,
            Range,
            Fraction,
            pw::spa::utils::Fraction { num: MAX_FPS, denom: 1 },
            pw::spa::utils::Fraction { num: 0, denom: 1 },
            pw::spa::utils::Fraction { num: 240, denom: 1 }
        ),
        pw::spa::pod::property!(
            FormatProperties::VideoMaxFramerate,
            Choice,
            Range,
            Fraction,
            pw::spa::utils::Fraction { num: MAX_FPS, denom: 1 },
            pw::spa::utils::Fraction { num: 1, denom: 1 },
            pw::spa::utils::Fraction { num: MAX_FPS, denom: 1 }
        ),
    );
    serialize_pod(pw::spa::pod::Value::Object(object))
}

/// Asks for memory that can be mapped, once the format is known.
fn serialize_buffers() -> Vec<u8> {
    let data_types = (1 << spa::buffer::DataType::MemFd.as_raw()) | (1 << spa::buffer::DataType::MemPtr.as_raw());
    let object = pw::spa::pod::Object {
        type_: pw::spa::utils::SpaTypes::ObjectParamBuffers.as_raw(),
        id: pw::spa::param::ParamType::Buffers.as_raw(),
        properties: vec![pw::spa::pod::Property {
            key: spa::sys::SPA_PARAM_BUFFERS_dataType,
            flags: pw::spa::pod::PropertyFlags::empty(),
            value: pw::spa::pod::Value::Int(data_types),
        }],
    };
    serialize_pod(pw::spa::pod::Value::Object(object))
}

fn on_param_changed(stream: &pw::stream::Stream, id: u32, param: Option<&Pod>, node_id: u32, frames: &FrameStore) {
    let Some(param) = param else { return };
    if id != pw::spa::param::ParamType::Format.as_raw() {
        return;
    }
    let mut format = spa::param::video::VideoInfoRaw::default();
    if format.parse(param).is_err() {
        return;
    }
    use spa::param::video::VideoFormat;
    let order = match format.format() {
        VideoFormat::BGRx | VideoFormat::BGRA => PixelOrder::Bgrx,
        VideoFormat::RGBx | VideoFormat::RGBA => PixelOrder::Rgbx,
        VideoFormat::xRGB | VideoFormat::ARGB => PixelOrder::Xrgb,
        VideoFormat::xBGR | VideoFormat::ABGR => PixelOrder::Xbgr,
        _ => return,
    };
    let size = format.size();
    frames.set_format(node_id, (size.width, size.height), order);
    let buffers = serialize_buffers();
    if let Some(pod) = Pod::from_bytes(&buffers) {
        let _ = stream.update_params(&mut [pod]);
    }
}

fn on_process(stream: &pw::stream::Stream, node_id: u32, frames: &FrameStore) {
    // Drain to the newest buffer: older ones are obsolete.
    let Some(mut buffer) = newest_buffer(stream) else { return };
    let datas = buffer.datas_mut();
    let Some(data) = datas.first_mut() else { return };
    let chunk = data.chunk();
    let (offset, size, stride) = (chunk.offset() as usize, chunk.size() as usize, chunk.stride());
    // An empty chunk carries only cursor or damage metadata.
    if size == 0 || stride <= 0 || chunk.flags().contains(spa::buffer::ChunkFlags::CORRUPTED) {
        return;
    }
    if let Some(bytes) = data.data()
        && let Some(frame) = bytes.get(offset..offset + size)
    {
        frames.store(node_id, frame, stride as usize);
    }
}

fn newest_buffer(stream: &pw::stream::Stream) -> Option<pw::buffer::Buffer<'_>> {
    let mut newest = stream.dequeue_buffer()?;
    while let Some(next) = stream.dequeue_buffer() {
        newest = next;
    }
    Some(newest)
}

#[cfg(test)]
mod pipewire_tests;

#[cfg(test)]
mod tests {
    use super::*;

    fn frame(order: PixelOrder, data: Vec<u8>, width: u32, height: u32, stride: usize) -> StreamFrame {
        StreamFrame { width, height, stride, order, data }
    }

    #[test]
    fn every_pixel_order_and_a_padded_stride_convert() {
        let pixel_of = |order, bytes: [u8; 4]| frame(order, bytes.to_vec(), 1, 1, 4).to_rgba_in_units((1, 1), (0, 0, 1, 1));
        assert_eq!(pixel_of(PixelOrder::Bgrx, [3, 2, 1, 0]), [1, 2, 3, 255]);
        assert_eq!(pixel_of(PixelOrder::Rgbx, [1, 2, 3, 0]), [1, 2, 3, 255]);
        assert_eq!(pixel_of(PixelOrder::Xrgb, [0, 1, 2, 3]), [1, 2, 3, 255]);
        assert_eq!(pixel_of(PixelOrder::Xbgr, [0, 3, 2, 1]), [1, 2, 3, 255]);
        let padded = frame(PixelOrder::Rgbx, vec![1, 1, 1, 0, 9, 9, 9, 9, 2, 2, 2, 0, 9, 9, 9, 9], 1, 2, 8);
        assert_eq!(padded.to_rgba_in_units((1, 2), (0, 1, 1, 1)), [2, 2, 2, 255]);
    }

    #[test]
    fn a_frame_larger_than_its_units_is_resampled_then_cropped() {
        // Two-times scale: each OS unit averages four identical pixels.
        let mut data = Vec::new();
        for y in 0..4u8 {
            for x in 0..4u8 {
                data.extend_from_slice(&[x / 2 * 10, y / 2 * 10, 0, 0]);
            }
        }
        let doubled = frame(PixelOrder::Rgbx, data, 4, 4, 16);
        assert_eq!(doubled.to_rgba_in_units((2, 2), (1, 0, 1, 2)), [10, 0, 0, 255, 10, 10, 0, 255]);
    }

    #[test]
    fn the_store_keeps_one_frame_and_counts_size_changes() {
        let store = FrameStore::new();
        store.set_format(7, (1, 1), PixelOrder::Rgbx);
        assert!(store.latest(7, Duration::ZERO).is_none());
        store.store(7, &[1, 2, 3, 4], 4);
        store.store(7, &[5, 6, 7, 8], 4);
        assert_eq!(store.latest(7, Duration::ZERO).unwrap().data, [5, 6, 7, 8]);
        assert_eq!(store.size_changes(), 0);
        store.set_format(7, (2, 1), PixelOrder::Rgbx);
        assert_eq!(store.size_changes(), 1);
        assert!(store.latest(7, Duration::ZERO).is_none(), "a frame of the old size is gone");
        // A short buffer is refused rather than read past.
        store.store(7, &[1, 2, 3, 4], 8);
        assert!(store.latest(7, Duration::ZERO).is_none());
    }
}
