//! The glow as layer surfaces (Plasma, Hyprland, Sway): in front of everything, with no keyboard and an empty input
//! region. Each strip is one small picture that the compositor stretches along the edge, so a screen's size, scale and
//! rotation are the compositor's business. All pictures of a fade are made once and never change.
use super::{Canvas, EDGES, Edge, LEVELS, Place, REACH, Screen, levels_of, light};
use crate::linux::wake::Wake;
use crate::linux::{GLOW_WAIT, desktop_is};
use std::io::Write;
use std::os::fd::{AsFd, AsRawFd, FromRawFd, OwnedFd};
use std::time::Duration;
use wayland_client::backend::WaylandError;
use wayland_client::globals::{GlobalListContents, registry_queue_init};
use wayland_client::protocol::wl_buffer::{self, WlBuffer};
use wayland_client::protocol::wl_compositor::{self, WlCompositor};
use wayland_client::protocol::wl_output::{self, WlOutput};
use wayland_client::protocol::wl_region::{self, WlRegion};
use wayland_client::protocol::wl_registry::{self, WlRegistry};
use wayland_client::protocol::wl_shm::{self, WlShm};
use wayland_client::protocol::wl_shm_pool::{self, WlShmPool};
use wayland_client::protocol::wl_surface::{self, WlSurface};
use wayland_client::{Connection, Dispatch, EventQueue, Proxy, QueueHandle};
use wayland_protocols::wp::viewporter::client::wp_viewport::{self, WpViewport};
use wayland_protocols::wp::viewporter::client::wp_viewporter::{self, WpViewporter};
use wayland_protocols::xdg::xdg_output::zv1::client::zxdg_output_manager_v1::{self, ZxdgOutputManagerV1};
use wayland_protocols::xdg::xdg_output::zv1::client::zxdg_output_v1::{self, ZxdgOutputV1};
use wayland_protocols_wlr::layer_shell::v1::client::zwlr_layer_shell_v1::{self, Layer, ZwlrLayerShellV1};
use wayland_protocols_wlr::layer_shell::v1::client::zwlr_layer_surface_v1::{self, Anchor, KeyboardInteractivity, ZwlrLayerSurfaceV1};

/// What compositors call these surfaces, for a person's own rules.
const NAMESPACE: &str = "harness-companion-glow";
const DEPTH: u32 = REACH as u32;
/// A picture is one line of the light, with a neighbor on every side for renderers that blend across the border.
const BORDER: u32 = 1;
const LONG: u32 = DEPTH + 2 * BORDER;
const SHORT: u32 = 1 + 2 * BORDER;
const PICTURE_BYTES: u32 = LONG * SHORT * 4;

pub(crate) struct WaylandCanvas {
    connection: Connection,
    queue: EventQueue<Seen>,
    seen: Seen,
    compositor: WlCompositor,
    viewporter: WpViewporter,
    shell: ZwlrLayerShellV1,
    /// One for each level above nothing and each edge.
    pictures: Vec<WlBuffer>,
    /// There are strips that Plasma has not been told to leave out of captures.
    captured: bool,
}

/// What the compositor has said.
struct Seen {
    layout: Option<ZxdgOutputManagerV1>,
    outputs: Vec<Output>,
}

struct Output {
    /// The registry's number for it, which is never used again after it goes.
    id: u32,
    output: WlOutput,
    logical: Option<ZxdgOutputV1>,
    name: Option<String>,
    position: (i32, i32),
    size: (i32, i32),
    strips: Vec<Strip>,
    /// The compositor took a strip away, so the light stays off here until the next time it comes.
    closed: bool,
}

struct Strip {
    edge: Edge,
    surface: WlSurface,
    layer: ZwlrLayerSurfaceV1,
    viewport: WpViewport,
    /// As the compositor decided it. Nothing may be shown before.
    size: Option<(u32, u32)>,
    /// What is on the screen: its level and size.
    drawn: Option<(u8, (u32, u32))>,
}

impl Drop for Strip {
    fn drop(&mut self) {
        self.viewport.destroy();
        self.layer.destroy();
        self.surface.destroy();
    }
}

impl Drop for Output {
    fn drop(&mut self) {
        self.strips.clear();
        if let Some(logical) = &self.logical {
            logical.destroy();
        }
        if self.output.version() >= 3 {
            self.output.release();
        }
    }
}

fn failed(reason: impl std::fmt::Display) -> String {
    format!("Wayland: {reason}")
}

/// Layer surfaces where the compositor has them, and XWayland elsewhere.
pub(crate) fn open() -> Result<Box<dyn Canvas>, String> {
    match WaylandCanvas::open()? {
        Some(canvas) => Ok(Box::new(canvas)),
        None => {
            let display = std::env::var("DISPLAY").ok().filter(|value| !value.is_empty()).ok_or("this desktop has neither layer surfaces nor XWayland")?;
            super::x11::open(&display)
        }
    }
}

impl WaylandCanvas {
    /// `None` where the compositor has no layer surfaces.
    fn open() -> Result<Option<Self>, String> {
        let connection = Connection::connect_to_env().map_err(failed)?;
        let (globals, mut queue) = registry_queue_init::<Seen>(&connection).map_err(failed)?;
        let handle = queue.handle();
        let Ok(shell) = globals.bind::<ZwlrLayerShellV1, _, _>(&handle, 1..=1, ()) else { return Ok(None) };
        let compositor = globals.bind(&handle, 4..=4, ()).map_err(failed)?;
        let viewporter = globals.bind(&handle, 1..=1, ()).map_err(failed)?;
        let memory: WlShm = globals.bind(&handle, 1..=1, ()).map_err(failed)?;
        let mut seen = Seen { layout: globals.bind(&handle, 2..=3, ()).ok(), outputs: Vec::new() };
        for global in globals.contents().clone_list() {
            if global.interface == WlOutput::interface().name {
                seen.add_output(globals.registry(), global.name, global.version, &handle);
            }
        }
        // The screens' names and places.
        queue.roundtrip(&mut seen).map_err(failed)?;
        let pictures = pictures(&memory, &handle).map_err(failed)?;
        Ok(Some(Self { connection, queue, seen, compositor, viewporter, shell, pictures, captured: false }))
    }

    fn create(&self, output: &WlOutput, id: u32, edge: Edge) -> Strip {
        let handle = self.queue.handle();
        let surface = self.compositor.create_surface(&handle, ());
        let nothing = self.compositor.create_region(&handle, ());
        surface.set_input_region(Some(&nothing));
        nothing.destroy();
        let layer = self.shell.get_layer_surface(&surface, Some(output), Layer::Overlay, NAMESPACE.into(), &handle, (id, edge));
        let along = if edge.is_horizontal() { Anchor::Left | Anchor::Right } else { Anchor::Top | Anchor::Bottom };
        let (side, size) = match edge {
            Edge::Top => (Anchor::Top, (0, DEPTH)),
            Edge::Bottom => (Anchor::Bottom, (0, DEPTH)),
            Edge::Left => (Anchor::Left, (DEPTH, 0)),
            Edge::Right => (Anchor::Right, (DEPTH, 0)),
        };
        layer.set_anchor(along | side);
        layer.set_size(size.0, size.1);
        // To the edge of the screen, over panels too, and nothing makes room for it.
        layer.set_exclusive_zone(-1);
        layer.set_keyboard_interactivity(KeyboardInteractivity::None);
        let viewport = self.viewporter.get_viewport(&surface, &handle, ());
        surface.commit();
        Strip { edge, surface, layer, viewport, size: None, drawn: None }
    }

    fn picture(&self, level: u8, edge: Edge) -> &WlBuffer {
        &self.pictures[usize::from(level - 1) * EDGES.len() + edge as usize]
    }

    fn flush(&self) -> Result<(), String> {
        match self.connection.flush() {
            // The rest goes with the next one: nothing here is large.
            Err(WaylandError::Io(error)) if error.kind() == std::io::ErrorKind::WouldBlock => Ok(()),
            other => other.map_err(failed),
        }
    }
}

/// All pictures in one piece of shared memory.
fn pictures(memory: &WlShm, handle: &QueueHandle<Seen>) -> std::io::Result<Vec<WlBuffer>> {
    let mut bytes = Vec::with_capacity(PICTURE_BYTES as usize * usize::from(LEVELS) * EDGES.len());
    for level in 1..=LEVELS {
        for edge in EDGES {
            let mut line = light(DEPTH, level);
            line.insert(0, line[0]);
            line.push([0; 4]);
            if !edge.starts_outside() {
                line.reverse();
            }
            if edge.is_horizontal() {
                line.iter().for_each(|pixel| bytes.extend(std::iter::repeat_n(*pixel, SHORT as usize).flatten()));
            } else {
                (0..SHORT).for_each(|_| bytes.extend(line.iter().flatten()));
            }
        }
    }
    // SAFETY: the name is a NUL-terminated literal, and the result is checked before it is owned.
    let file = unsafe { libc::memfd_create(c"harness-glow".as_ptr(), libc::MFD_CLOEXEC) };
    if file < 0 {
        return Err(std::io::Error::last_os_error());
    }
    // SAFETY: a new descriptor that nothing else owns.
    let mut file = std::fs::File::from(unsafe { OwnedFd::from_raw_fd(file) });
    file.write_all(&bytes)?;
    let pool = memory.create_pool(file.as_fd(), bytes.len() as i32, handle, ());
    let buffers = (0..u32::from(LEVELS) * EDGES.len() as u32)
        .map(|index| {
            let (width, height) = if EDGES[index as usize % EDGES.len()].is_horizontal() { (SHORT, LONG) } else { (LONG, SHORT) };
            pool.create_buffer((index * PICTURE_BYTES) as i32, width as i32, height as i32, (width * 4) as i32, wl_shm::Format::Argb8888, handle, ())
        })
        .collect();
    pool.destroy();
    Ok(buffers)
}

impl Canvas for WaylandCanvas {
    fn draw(&mut self, places: &[(Place, u8)]) -> Result<(), String> {
        let screens: Vec<Screen> = self.seen.outputs.iter().map(|output| Screen { name: output.name.clone(), area: (output.position.0, output.position.1, output.size.0 as u32, output.size.1 as u32) }).collect();
        let levels = levels_of(places, &screens.iter().collect::<Vec<_>>());
        for (index, level) in levels.into_iter().enumerate() {
            self.seen.outputs[index].closed &= level > 0;
            let output = &self.seen.outputs[index];
            let strips = if level == 0 || output.closed {
                Vec::new()
            } else if output.strips.is_empty() {
                self.captured = desktop_is("KDE");
                EDGES.iter().map(|&edge| self.create(&output.output, output.id, edge)).collect()
            } else {
                for strip in &output.strips {
                    let Some(size) = strip.size.filter(|size| strip.drawn != Some((level, *size))) else { continue };
                    let border = f64::from(BORDER);
                    let (across, down) = if strip.edge.is_horizontal() { (1.0, f64::from(DEPTH)) } else { (f64::from(DEPTH), 1.0) };
                    strip.viewport.set_source(border, border, across, down);
                    strip.viewport.set_destination(size.0 as i32, size.1 as i32);
                    strip.surface.attach(Some(self.picture(level, strip.edge)), 0, 0);
                    // Of the whole picture. Counted on the surface it would leave out the border, and then a compositor
                    // that takes over only what changed blends the last picture's border into the ends of the strip.
                    strip.surface.damage_buffer(0, 0, i32::MAX, i32::MAX);
                    strip.surface.commit();
                }
                self.seen.outputs[index].strips.iter_mut().filter(|strip| strip.size.is_some()).for_each(|strip| strip.drawn = strip.size.map(|size| (level, size)));
                continue;
            };
            self.seen.outputs[index].strips = strips;
        }
        if self.captured && self.seen.outputs.iter().flat_map(|output| &output.strips).all(|strip| strip.drawn.is_some()) {
            self.captured = false;
            // It knows only the strips it has shown.
            self.queue.roundtrip(&mut self.seen).map_err(failed)?;
            // Where it cannot, they stay in, faint as they are, as on the other desktops.
            let _ = leave_out_of_captures();
        }
        self.flush()
    }

    fn wait(&mut self, wake: &Wake, timeout: Option<Duration>) -> Result<(), String> {
        if self.queue.dispatch_pending(&mut self.seen).map_err(failed)? > 0 {
            return Ok(());
        }
        self.flush()?;
        let Some(guard) = self.queue.prepare_read() else { return Ok(()) };
        wake.wait_with(guard.connection_fd().as_raw_fd(), timeout).map_err(failed)?;
        match guard.read() {
            // It was the other one that woke this.
            Err(WaylandError::Io(error)) if error.kind() == std::io::ErrorKind::WouldBlock => {}
            other => drop(other.map_err(failed)?),
        }
        self.queue.dispatch_pending(&mut self.seen).map_err(failed)?;
        Ok(())
    }
}

/// Has Plasma leave the strips out of screenshots and recordings, the agent's own among them. Only a script of its own can
/// say so, and only since KWin 6.6. The strips are this program's only windows that never take keys.
fn leave_out_of_captures() -> zbus::Result<()> {
    let program = std::process::id();
    let name = format!("{NAMESPACE}-{program}");
    let Some(folder) = std::env::var_os("XDG_RUNTIME_DIR") else { return Ok(()) };
    let file = std::path::Path::new(&folder).join(format!("{name}.js"));
    std::fs::write(&file, format!("for (const window of workspace.windowList()) if (window.pid == {program} && !window.wantsInput) window.excludeFromCapture = true;"))?;
    let outcome = zbus::block_on(async {
        let bus = zbus::connection::Builder::session().method_timeout(GLOW_WAIT).build().await?;
        let scripting = zbus::Proxy::new(&bus, "org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting").await?;
        let number: i32 = scripting.call("loadScript", &(file.to_string_lossy(), &name)).await?;
        let script = zbus::Proxy::new(&bus, "org.kde.KWin", format!("/Scripting/Script{number}"), "org.kde.kwin.Script").await?;
        // Answers when it has run.
        let ran = script.call("run", &()).await;
        scripting.call::<_, _, bool>("unloadScript", &(&name,)).await?;
        ran
    });
    let _ = std::fs::remove_file(&file);
    outcome
}

impl Drop for WaylandCanvas {
    fn drop(&mut self) {
        self.seen.outputs.clear();
        let _ = self.connection.flush();
    }
}

// ---- Events -------------------------------------------------------------------------------------

impl Seen {
    fn add_output(&mut self, registry: &WlRegistry, id: u32, version: u32, queue: &QueueHandle<Self>) {
        let output: WlOutput = registry.bind(id, version.min(4), queue, id);
        let logical = self.layout.as_ref().map(|layout| layout.get_xdg_output(&output, queue, id));
        self.outputs.push(Output { id, output, logical, name: None, position: (0, 0), size: (0, 0), strips: Vec::new(), closed: false });
    }

    fn output(&mut self, id: u32) -> Option<&mut Output> {
        self.outputs.iter_mut().find(|output| output.id == id)
    }
}

impl Dispatch<WlRegistry, GlobalListContents> for Seen {
    fn event(state: &mut Self, registry: &WlRegistry, event: wl_registry::Event, _: &GlobalListContents, _: &Connection, queue: &QueueHandle<Self>) {
        match event {
            wl_registry::Event::Global { name, interface, version } if interface == WlOutput::interface().name => state.add_output(registry, name, version, queue),
            wl_registry::Event::GlobalRemove { name } => state.outputs.retain(|output| output.id != name),
            _ => {}
        }
    }
}

impl Dispatch<WlOutput, u32> for Seen {
    fn event(state: &mut Self, _: &WlOutput, event: wl_output::Event, id: &u32, _: &Connection, _: &QueueHandle<Self>) {
        if let (wl_output::Event::Name { name }, Some(output)) = (event, state.output(*id)) {
            output.name = Some(name);
        }
    }
}

impl Dispatch<ZxdgOutputV1, u32> for Seen {
    fn event(state: &mut Self, _: &ZxdgOutputV1, event: zxdg_output_v1::Event, id: &u32, _: &Connection, _: &QueueHandle<Self>) {
        let Some(output) = state.output(*id) else { return };
        match event {
            zxdg_output_v1::Event::LogicalPosition { x, y } => output.position = (x, y),
            zxdg_output_v1::Event::LogicalSize { width, height } => output.size = (width, height),
            _ => {}
        }
    }
}

impl Dispatch<ZwlrLayerSurfaceV1, (u32, Edge)> for Seen {
    fn event(state: &mut Self, layer: &ZwlrLayerSurfaceV1, event: zwlr_layer_surface_v1::Event, (id, edge): &(u32, Edge), _: &Connection, _: &QueueHandle<Self>) {
        let Some(output) = state.output(*id) else { return };
        match event {
            zwlr_layer_surface_v1::Event::Configure { serial, width, height } => {
                layer.ack_configure(serial);
                if let Some(strip) = output.strips.iter_mut().find(|strip| strip.edge == *edge && strip.layer == *layer) {
                    strip.size = Some((width, height));
                }
            }
            zwlr_layer_surface_v1::Event::Closed => output.closed = true,
            _ => {}
        }
    }
}

macro_rules! no_events {
    ($($interface:ty => $event:ty),* $(,)?) => {
        $(impl Dispatch<$interface, ()> for Seen {
            fn event(_: &mut Self, _: &$interface, _: $event, (): &(), _: &Connection, _: &QueueHandle<Self>) {}
        })*
    };
}

no_events! {
    WlBuffer => wl_buffer::Event,
    WlCompositor => wl_compositor::Event,
    WlRegion => wl_region::Event,
    WlShm => wl_shm::Event,
    WlShmPool => wl_shm_pool::Event,
    WlSurface => wl_surface::Event,
    WpViewport => wp_viewport::Event,
    WpViewporter => wp_viewporter::Event,
    ZxdgOutputManagerV1 => zxdg_output_manager_v1::Event,
    ZwlrLayerShellV1 => zwlr_layer_shell_v1::Event,
}
