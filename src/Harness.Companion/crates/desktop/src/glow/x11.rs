//! The glow on X11, and on a Wayland desktop without layer surfaces (GNOME), where XWayland shows it. Its windows are
//! override-redirect, so no window manager focuses, lists or places them, and their input shape is empty, so every click
//! goes to what is under them. Without a compositing manager nothing is translucent, and a thin line stands in.
use super::{COLOR, Canvas, EDGES, Edge, LEVELS, Place, REACH, Screen, levels_of, light, screens_of};
use crate::linux::wake::Wake;
use crate::linux::x11::capture::CaptureState;
use std::os::fd::AsRawFd;
use std::time::Duration;
use x11rb::connection::Connection;
use x11rb::protocol::Event;
use x11rb::protocol::randr::{ConnectionExt as _, NotifyMask};
use x11rb::protocol::shape::SK;
use x11rb::protocol::xfixes::{ConnectionExt as _, SelectionEventMask};
use x11rb::protocol::xproto::{Atom, AtomEnum, ColormapAlloc, ConfigureWindowAux, ConnectionExt as _, CreateGCAux, CreateWindowAux, ImageFormat, ImageOrder, PropMode, StackMode, VisualClass, Window, WindowClass};
use x11rb::rust_connection::RustConnection;
use x11rb::wrapper::ConnectionExt as _;

/// Bits of a pixel that is blue, green, red and alpha.
const DEPTH: u8 = 32;
/// Where nothing can be translucent, a thin plain line stands in for the light, this many pixels wide at 100% scale.
const LINE: f64 = 3.0;

pub(crate) struct X11Canvas {
    display: String,
    conn: RustConnection,
    root: Window,
    default_depth: u8,
    default_visual: u32,
    default_colormap: u32,
    /// Whoever owns this selection composites the windows of this screen.
    compositor: Atom,
    /// A visual whose pixels have alpha, with a color map for it.
    translucent: Option<(u32, u32)>,
    layout: CaptureState,
    screens: Vec<Shown>,
    /// The screens or the compositing manager changed since `screens` was read.
    stale: bool,
    composited: bool,
}

struct Shown {
    screen: Screen,
    scale: f64,
    level: u8,
    strips: Vec<(Edge, Window)>,
}

fn failed(reason: impl std::fmt::Display) -> String {
    format!("X11: {reason}")
}

pub(crate) fn open(display: &str) -> Result<Box<dyn Canvas>, String> {
    Ok(Box::new(X11Canvas::open(display)?))
}

impl X11Canvas {
    fn open(display: &str) -> Result<Self, String> {
        let (conn, number) = RustConnection::connect(Some(display)).map_err(failed)?;
        let screen = &conn.setup().roots[number];
        let (root, default_depth, default_visual, default_colormap) = (screen.root, screen.root_depth, screen.root_visual, screen.default_colormap);
        let visual = screen.allowed_depths.iter().filter(|depth| depth.depth == DEPTH).flat_map(|depth| &depth.visuals).find(|visual| {
            visual.class == VisualClass::TRUE_COLOR && (visual.red_mask, visual.green_mask, visual.blue_mask) == (0xff_0000, 0xff00, 0xff)
        });
        let translucent = match visual.map(|visual| visual.visual_id) {
            Some(visual) => {
                let colormap = conn.generate_id().map_err(failed)?;
                conn.create_colormap(ColormapAlloc::NONE, colormap, root, visual).map_err(failed)?;
                Some((visual, colormap))
            }
            None => None,
        };
        // Without it a window could not be kept from taking clicks, and then there must be none.
        let fixes = conn.xfixes_query_version(5, 0).map_err(failed)?.reply().map_err(failed)?;
        if fixes.major_version < 2 {
            return Err(failed("the server is too old for windows that take no input"));
        }
        let compositor = conn.intern_atom(false, format!("_NET_WM_CM_S{number}").as_bytes()).map_err(failed)?.reply().map_err(failed)?.atom;
        conn.xfixes_select_selection_input(root, compositor, SelectionEventMask::SET_SELECTION_OWNER | SelectionEventMask::SELECTION_WINDOW_DESTROY | SelectionEventMask::SELECTION_CLIENT_CLOSE)
            .map_err(failed)?;
        if conn.randr_query_version(1, 5).map_err(failed)?.reply().is_ok() {
            conn.randr_select_input(root, NotifyMask::SCREEN_CHANGE | NotifyMask::CRTC_CHANGE | NotifyMask::OUTPUT_CHANGE).map_err(failed)?;
        }
        Ok(Self {
            display: display.to_owned(),
            conn,
            root,
            default_depth,
            default_visual,
            default_colormap,
            compositor,
            translucent,
            layout: CaptureState::default(),
            screens: Vec::new(),
            stale: true,
            composited: false,
        })
    }

    /// Starts over with the screens and the compositing manager there are now.
    fn look_again(&mut self) -> Result<(), String> {
        for shown in std::mem::take(&mut self.screens) {
            self.remove(&shown)?;
        }
        let owner = self.conn.get_selection_owner(self.compositor).map_err(failed)?.reply().map_err(failed)?.owner;
        self.composited = owner != x11rb::NONE && self.translucent.is_some();
        let layout = self.layout.layout(&self.display).map_err(|error| error.to_string())?;
        self.screens = layout
            .displays
            .into_iter()
            .map(|display| Shown { screen: Screen { name: Some(display.id), area: (display.x, display.y, display.width, display.height) }, scale: display.scale.max(1.0), level: 0, strips: Vec::new() })
            .collect();
        self.stale = false;
        Ok(())
    }

    fn remove(&self, shown: &Shown) -> Result<(), String> {
        for (_, window) in &shown.strips {
            self.conn.destroy_window(*window).map_err(failed)?;
        }
        Ok(())
    }

    fn create(&self, area: (i32, i32, u32, u32)) -> Result<Window, String> {
        let window = self.conn.generate_id().map_err(failed)?;
        let look = CreateWindowAux::new().override_redirect(1).border_pixel(0);
        let (depth, visual, look) = match self.translucent.filter(|_| self.composited) {
            Some((visual, colormap)) => (DEPTH, visual, look.colormap(colormap).background_pixel(0)),
            None => {
                let [red, green, blue] = COLOR.map(|part| u16::from(part) * 257);
                let color = self.conn.alloc_color(self.default_colormap, red, green, blue).map_err(failed)?.reply().map_err(failed)?.pixel;
                (self.default_depth, self.default_visual, look.background_pixel(color))
            }
        };
        let (x, y, width, height) = area;
        self.conn.create_window(depth, window, self.root, x as i16, y as i16, width as u16, height as u16, 0, WindowClass::INPUT_OUTPUT, visual, &look).map_err(failed)?;
        self.conn.change_property8(PropMode::REPLACE, window, AtomEnum::WM_NAME, AtomEnum::STRING, b"Harness Companion glow").map_err(failed)?;
        let nothing = self.conn.generate_id().map_err(failed)?;
        self.conn.xfixes_create_region(nothing, &[]).map_err(failed)?;
        self.conn.xfixes_set_window_shape_region(window, SK::INPUT, 0, 0, nothing).map_err(failed)?;
        self.conn.xfixes_destroy_region(nothing).map_err(failed)?;
        Ok(window)
    }

    /// Paints a strip with a background one pixel long, which the server repeats along it and keeps there by itself.
    fn paint(&self, window: Window, edge: Edge, depth: u32, level: u8) -> Result<(), String> {
        let mut pixels = light(depth, level);
        if !edge.starts_outside() {
            pixels.reverse();
        }
        if self.conn.setup().image_byte_order == ImageOrder::MSB_FIRST {
            pixels.iter_mut().for_each(|pixel| pixel.reverse());
        }
        let (width, height) = if edge.is_horizontal() { (1, depth as u16) } else { (depth as u16, 1) };
        let (tile, context) = (self.conn.generate_id().map_err(failed)?, self.conn.generate_id().map_err(failed)?);
        self.conn.create_pixmap(DEPTH, tile, window, width, height).map_err(failed)?;
        self.conn.create_gc(context, tile, &CreateGCAux::new()).map_err(failed)?;
        self.conn.put_image(ImageFormat::Z_PIXMAP, tile, context, width, height, 0, 0, 0, DEPTH, pixels.as_flattened()).map_err(failed)?;
        self.conn.change_window_attributes(window, &x11rb::protocol::xproto::ChangeWindowAttributesAux::new().background_pixmap(tile)).map_err(failed)?;
        self.conn.clear_area(false, window, 0, 0, 0, 0).map_err(failed)?;
        self.conn.free_gc(context).map_err(failed)?;
        self.conn.free_pixmap(tile).map_err(failed)?;
        Ok(())
    }

    fn show(&mut self, index: usize, level: u8) -> Result<(), String> {
        let shown = &self.screens[index];
        if level == shown.level {
            return Ok(());
        }
        if level == 0 {
            self.remove(shown)?;
            self.screens[index].strips.clear();
            self.screens[index].level = 0;
            return Ok(());
        }
        let depth = if self.composited { (REACH * shown.scale).round() as u32 } else { (LINE * shown.scale * f64::from(level) / f64::from(LEVELS)).ceil() as u32 };
        let area = shown.screen.area;
        let new = shown.strips.is_empty();
        let strips = if new { EDGES.iter().map(|&edge| Ok((edge, self.create(edge.strip(area, depth))?))).collect::<Result<Vec<_>, String>>()? } else { shown.strips.clone() };
        for &(edge, window) in &strips {
            if self.composited {
                self.paint(window, edge, depth, level)?;
            } else {
                let (x, y, width, height) = edge.strip(area, depth);
                self.conn.configure_window(window, &ConfigureWindowAux::new().x(x).y(y).width(width).height(height)).map_err(failed)?;
            }
            if new {
                self.conn.map_window(window).map_err(failed)?;
            }
        }
        self.screens[index].strips = strips;
        self.screens[index].level = level;
        Ok(())
    }
}

impl Canvas for X11Canvas {
    fn draw(&mut self, places: &[(Place, u8)]) -> Result<(), String> {
        if self.stale {
            self.look_again()?;
        }
        // A Wayland desktop can show X11 programs its screens larger than they are there.
        for (place, _) in places {
            if let Some((_, _, width, _)) = place.area.filter(|area| area.2 > 0) {
                let screens: Vec<&Screen> = self.screens.iter().map(|shown| &shown.screen).collect();
                for index in screens_of(place, &screens) {
                    let shown = &mut self.screens[index];
                    shown.scale = shown.scale.max(f64::from(shown.screen.area.2) / f64::from(width));
                }
            }
        }
        let levels = levels_of(places, &self.screens.iter().map(|shown| &shown.screen).collect::<Vec<_>>());
        for (index, level) in levels.into_iter().enumerate() {
            self.show(index, level)?;
        }
        self.conn.flush().map_err(failed)
    }

    fn raise(&mut self) -> Result<(), String> {
        for (_, window) in self.screens.iter().flat_map(|shown| &shown.strips) {
            self.conn.configure_window(*window, &ConfigureWindowAux::new().stack_mode(StackMode::ABOVE)).map_err(failed)?;
        }
        self.conn.flush().map_err(failed)
    }

    fn wait(&mut self, wake: &Wake, timeout: Option<Duration>) -> Result<(), String> {
        self.conn.flush().map_err(failed)?;
        // Events the library has read already would not wake the poll.
        if !self.take_events()? {
            wake.wait_with(self.conn.stream().as_raw_fd(), timeout).map_err(failed)?;
            self.take_events()?;
        }
        Ok(())
    }
}

impl X11Canvas {
    /// Whether any changed the screens or the compositing manager.
    fn take_events(&mut self) -> Result<bool, String> {
        while let Some(event) = self.conn.poll_for_event().map_err(failed)? {
            self.stale |= matches!(event, Event::RandrScreenChangeNotify(_) | Event::RandrNotify(_) | Event::XfixesSelectionNotify(_));
        }
        Ok(self.stale)
    }
}
