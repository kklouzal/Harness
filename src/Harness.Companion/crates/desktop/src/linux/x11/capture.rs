//! Layout tracking and pixel acquisition on one connection, guarded by the backend's mutex.
use super::unavailable;
use crate::{CaptureRegion, DesktopError, DisplayInfo, Layout, RawFrame};
use harness_companion_protocol::errors;
use x11rb::connection::Connection;
use x11rb::protocol::randr::{self, ConnectionExt as _};
use x11rb::protocol::shm::ConnectionExt as _;
use x11rb::protocol::xfixes::ConnectionExt as _;
use x11rb::protocol::xproto::{AtomEnum, ConnectionExt as _, ImageFormat, ImageOrder, Window};
use x11rb::rust_connection::RustConnection;

#[derive(Clone, Copy)]
struct PixelFormat {
    bits_per_pixel: u8,
    scanline_pad: u8,
    red_mask: u32,
    green_mask: u32,
    blue_mask: u32,
    big_endian: bool,
}

struct Connected {
    conn: RustConnection,
    root: Window,
    screen_width: u16,
    screen_height: u16,
    format: PixelFormat,
    has_randr: bool,
    has_monitors: bool,
    has_cursor_image: bool,
    shm: ShmState,
}

enum ShmState {
    /// Not attached yet; the segment grows to the largest capture on demand.
    Available,
    Attached(ShmSegment),
    /// The extension is absent or attaching failed; capture uses `GetImage`.
    Unavailable,
}

/// One System V segment attached in this process and on the server. It is marked for removal as soon
/// as the server has attached it, so a crash cannot leak it.
struct ShmSegment {
    seg: u32,
    address: *mut u8,
    size: usize,
}

// SAFETY: the raw address is only dereferenced through `&mut` access to the owning state, which the
// backend's mutex serializes, and only after the server's reply to the request that filled it.
unsafe impl Send for ShmSegment {}

impl Drop for ShmSegment {
    fn drop(&mut self) {
        // SAFETY: `address` came from a successful shmat and is detached exactly once.
        unsafe {
            libc::shmdt(self.address.cast());
        }
    }
}

#[derive(Default)]
pub(crate) struct CaptureState {
    connected: Option<Connected>,
    last: Option<(Vec<DisplayInfo>, u32, u32)>,
    generation: u64,
}

impl CaptureState {
    pub fn connect(&mut self, display: &str) -> Result<(), DesktopError> {
        let (conn, screen_number) = RustConnection::connect(Some(display)).map_err(unavailable)?;
        let setup = conn.setup();
        let screen = &setup.roots[screen_number];
        let visual = screen
            .allowed_depths
            .iter()
            .flat_map(|depth| &depth.visuals)
            .find(|visual| visual.visual_id == screen.root_visual)
            .ok_or_else(|| unavailable("the root visual is not described"))?;
        let pixmap = setup
            .pixmap_formats
            .iter()
            .find(|format| format.depth == screen.root_depth)
            .ok_or_else(|| unavailable("the root depth has no pixmap format"))?;
        if !matches!(pixmap.bits_per_pixel, 16 | 24 | 32) {
            return Err(DesktopError::Failed {
                code: errors::CAPABILITY_MISSING,
                message: format!("a {}-bit display cannot be captured", pixmap.bits_per_pixel),
            });
        }
        let format = PixelFormat {
            bits_per_pixel: pixmap.bits_per_pixel,
            scanline_pad: pixmap.scanline_pad,
            red_mask: visual.red_mask,
            green_mask: visual.green_mask,
            blue_mask: visual.blue_mask,
            big_endian: setup.image_byte_order == ImageOrder::MSB_FIRST,
        };
        let (root, screen_width, screen_height) = (screen.root, screen.width_in_pixels, screen.height_in_pixels);
        // A new connection may be a new server: whatever was known about the layout is stale.
        self.last = None;
        let randr_version = conn.randr_query_version(1, 5).ok().and_then(|cookie| cookie.reply().ok());
        let has_randr = randr_version.is_some();
        let has_monitors = randr_version.as_ref().is_some_and(|version| (version.major_version, version.minor_version) >= (1, 5));
        let shm_ok = conn.shm_query_version().ok().and_then(|cookie| cookie.reply().ok()).is_some();
        let has_cursor_image = conn.xfixes_query_version(4, 0).ok().and_then(|cookie| cookie.reply().ok()).is_some();
        self.connected = Some(Connected {
            conn,
            root,
            screen_width,
            screen_height,
            format,
            has_randr,
            has_monitors,
            has_cursor_image,
            shm: if shm_ok { ShmState::Available } else { ShmState::Unavailable },
        });
        Ok(())
    }

    pub fn uses_shared_memory(&self) -> bool {
        self.connected.as_ref().is_some_and(|connected| !matches!(connected.shm, ShmState::Unavailable))
    }

    /// Reconnects if needed, reads the layout and bumps the generation when it changed. A failure
    /// drops the connection, so the next call after the display returns starts clean.
    pub fn layout(&mut self, display: &str) -> Result<Layout, DesktopError> {
        if self.connected.is_none() {
            self.connect(display)?;
        }
        let connected = self.connected.as_mut().expect("just connected");
        match connected.query_displays() {
            Ok((displays, timestamp, config_timestamp)) => {
                let current = (displays, timestamp, config_timestamp);
                if self.last.as_ref() != Some(&current) {
                    self.generation += 1;
                    self.last = Some(current.clone());
                }
                Ok(Layout { displays: current.0, generation: self.generation })
            }
            Err(error) => {
                self.connected = None;
                Err(error)
            }
        }
    }

    pub fn capture(&mut self, display: &str, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        let layout = self.layout(display)?;
        let target = select_display(&layout, region.display_id.as_deref())?;
        let (x, y, width, height) = crop_rect(target, region.crop)?;
        let connected = self.connected.as_mut().expect("layout connected");
        let result = connected.read_pixels(x, y, width, height);
        match result {
            Ok(rgba) => Ok(RawFrame {
                width,
                height,
                rgba,
                display_id: target.id.clone(),
                origin_x: x,
                origin_y: y,
                generation: layout.generation,
            }),
            Err(error) => {
                self.connected = None;
                Err(error)
            }
        }
    }
}

/// The display a capture refers to: the named one, or the primary.
pub(crate) fn select_display<'a>(layout: &'a Layout, id: Option<&str>) -> Result<&'a DisplayInfo, DesktopError> {
    let found = match id {
        Some(id) => layout.displays.iter().find(|display| display.id == id),
        None => layout.displays.iter().find(|display| display.primary).or(layout.displays.first()),
    };
    found.ok_or_else(|| DesktopError::Failed {
        code: errors::DISPLAY_CHANGED,
        message: id.map_or_else(|| "no display is active".to_owned(), |id| format!("display {id:?} is not present")),
    })
}

/// Validates a display-relative crop; never clamps. Returns virtual-desktop coordinates.
pub(crate) fn crop_rect(display: &DisplayInfo, crop: Option<(i32, i32, u32, u32)>) -> Result<(i32, i32, u32, u32), DesktopError> {
    let Some((x, y, width, height)) = crop else {
        return Ok((display.x, display.y, display.width, display.height));
    };
    let fits = x >= 0
        && y >= 0
        && width > 0
        && height > 0
        && i64::from(x) + i64::from(width) <= i64::from(display.width)
        && i64::from(y) + i64::from(height) <= i64::from(display.height);
    if !fits {
        return Err(DesktopError::Failed {
            code: errors::COORDINATES_INVALID,
            message: format!("crop {width}x{height}+{x}+{y} is outside display {} ({}x{})", display.id, display.width, display.height),
        });
    }
    Ok((display.x + x, display.y + y, width, height))
}

impl Connected {
    fn query_displays(&mut self) -> Result<(Vec<DisplayInfo>, u32, u32), DesktopError> {
        // The root size is in the setup block only at connect time; ask for the current one.
        let geometry = self.conn.get_geometry(self.root).map_err(unavailable)?.reply().map_err(unavailable)?;
        (self.screen_width, self.screen_height) = (geometry.width, geometry.height);
        let whole_screen = || DisplayInfo {
            id: "screen0".into(),
            x: 0,
            y: 0,
            width: u32::from(geometry.width),
            height: u32::from(geometry.height),
            scale: 1.0,
            rotation: 0,
            primary: true,
        };
        let scale = self.read_scale();
        if !self.has_randr {
            return Ok((vec![DisplayInfo { scale, ..whole_screen() }], 0, 0));
        }
        let resources = self.conn.randr_get_screen_resources_current(self.root).map_err(unavailable)?.reply().map_err(unavailable)?;
        let (timestamp, config_timestamp) = (resources.timestamp, resources.config_timestamp);
        let mut displays = Vec::new();
        if self.has_monitors {
            let monitors = self.conn.randr_get_monitors(self.root, true).map_err(unavailable)?.reply().map_err(unavailable)?;
            for monitor in monitors.monitors {
                let name = self.conn.get_atom_name(monitor.name).map_err(unavailable)?.reply().map_err(unavailable)?;
                let rotation = match monitor.outputs.first() {
                    Some(&output) => self.output_rotation(output, config_timestamp),
                    None => 0,
                };
                displays.push(DisplayInfo {
                    id: String::from_utf8_lossy(&name.name).into_owned(),
                    x: i32::from(monitor.x),
                    y: i32::from(monitor.y),
                    width: u32::from(monitor.width),
                    height: u32::from(monitor.height),
                    scale,
                    rotation,
                    primary: monitor.primary,
                });
            }
        }
        if displays.is_empty() {
            displays.push(DisplayInfo { scale, ..whole_screen() });
        }
        // A stable order, so a layout read twice compares equal.
        displays.sort_by(|a, b| a.id.cmp(&b.id));
        // A server need not name a primary; the one at the origin then takes that role.
        if !displays.iter().any(|display| display.primary) {
            let origin = displays.iter().position(|display| (display.x, display.y) == (0, 0)).unwrap_or(0);
            displays[origin].primary = true;
        }
        Ok((displays, timestamp, config_timestamp))
    }

    fn output_rotation(&self, output: randr::Output, config_timestamp: u32) -> u32 {
        let crtc = self
            .conn
            .randr_get_output_info(output, config_timestamp)
            .ok()
            .and_then(|cookie| cookie.reply().ok())
            .map(|info| info.crtc)
            .filter(|&crtc| crtc != 0);
        let Some(crtc) = crtc else { return 0 };
        let rotation = self.conn.randr_get_crtc_info(crtc, config_timestamp).ok().and_then(|cookie| cookie.reply().ok()).map(|info| info.rotation);
        match rotation.map(u16::from) {
            Some(0x2) => 90,
            Some(0x4) => 180,
            Some(0x8) => 270,
            _ => 0,
        }
    }

    /// `Xft.dpi` from the root window's resources, the single scale an X11 desktop has. Pixels stay
    /// the input unit on X11, so this is reported and never applied.
    fn read_scale(&self) -> f64 {
        let reply = self
            .conn
            .get_property(false, self.root, AtomEnum::RESOURCE_MANAGER, AtomEnum::STRING, 0, 16 * 1024)
            .ok()
            .and_then(|cookie| cookie.reply().ok());
        let Some(reply) = reply else { return 1.0 };
        let text = String::from_utf8_lossy(&reply.value);
        text.lines()
            .find_map(|line| line.strip_prefix("Xft.dpi:"))
            .and_then(|value| value.trim().parse::<f64>().ok())
            .filter(|dpi| *dpi > 0.0)
            .map_or(1.0, |dpi| dpi / 96.0)
    }

    fn read_pixels(&mut self, x: i32, y: i32, width: u32, height: u32) -> Result<Vec<u8>, DesktopError> {
        let (x16, y16, w16, h16) = match (i16::try_from(x), i16::try_from(y), u16::try_from(width), u16::try_from(height)) {
            (Ok(x), Ok(y), Ok(width), Ok(height)) => (x, y, width, height),
            _ => return Err(DesktopError::Failed { code: errors::COORDINATES_INVALID, message: "the region exceeds X11 coordinates".into() }),
        };
        let stride = self.stride(width);
        let size = stride * height as usize;
        let mut rgba = vec![0u8; width as usize * height as usize * 4];
        if self.shm_read(x16, y16, w16, h16, size, stride, &mut rgba)? {
            self.overlay_cursor(x, y, width, height, &mut rgba);
            return Ok(rgba);
        }
        let reply = self
            .conn
            .get_image(ImageFormat::Z_PIXMAP, self.root, x16, y16, w16, h16, u32::MAX)
            .map_err(unavailable)?
            .reply()
            .map_err(unavailable)?;
        if reply.data.len() < size {
            return Err(unavailable("the image reply is shorter than its dimensions"));
        }
        convert_to_rgba(&reply.data, stride, self.format, width as usize, &mut rgba);
        self.overlay_cursor(x, y, width, height, &mut rgba);
        Ok(rgba)
    }

    fn stride(&self, width: u32) -> usize {
        let bits = width as usize * self.format.bits_per_pixel as usize;
        let pad = self.format.scanline_pad as usize;
        bits.div_ceil(pad) * pad / 8
    }

    /// Reads through shared memory. `Ok(false)` means use `GetImage` instead.
    #[allow(clippy::too_many_arguments)]
    fn shm_read(&mut self, x: i16, y: i16, width: u16, height: u16, size: usize, stride: usize, rgba: &mut [u8]) -> Result<bool, DesktopError> {
        if matches!(self.shm, ShmState::Unavailable) {
            return Ok(false);
        }
        if !matches!(&self.shm, ShmState::Attached(segment) if segment.size >= size) {
            // At least the whole screen, so a growing crop does not reallocate on every call.
            let screen = self.stride(u32::from(self.screen_width)) * usize::from(self.screen_height);
            self.shm = match attach_segment(&self.conn, size.max(screen)) {
                Some(segment) => ShmState::Attached(segment),
                None => ShmState::Unavailable,
            };
        }
        let ShmState::Attached(segment) = &self.shm else { return Ok(false) };
        let reply = self
            .conn
            .shm_get_image(self.root, x, y, width, height, u32::MAX, u8::from(ImageFormat::Z_PIXMAP), segment.seg, 0)
            .map_err(unavailable)?
            .reply();
        match reply {
            Ok(_) => {
                // SAFETY: the server finished writing before replying; the segment is at least `size`
                // bytes, attached read-write here, and no request using it is outstanding.
                let data = unsafe { std::slice::from_raw_parts(segment.address, size) };
                convert_to_rgba(data, stride, self.format, width as usize, rgba);
                Ok(true)
            }
            Err(x11rb::errors::ReplyError::X11Error(_)) => {
                self.shm = ShmState::Unavailable;
                Ok(false)
            }
            Err(error) => Err(unavailable(error)),
        }
    }

    /// Composites the pointer, which root-window reads leave out, so screenshots match the other
    /// backends. The pointer is a nicety of the image: failing to read it fails nothing.
    fn overlay_cursor(&self, x: i32, y: i32, width: u32, height: u32, rgba: &mut [u8]) {
        if !self.has_cursor_image {
            return;
        }
        let Some(cursor) = self.conn.xfixes_get_cursor_image().ok().and_then(|cookie| cookie.reply().ok()) else { return };
        let left = i32::from(cursor.x) - i32::from(cursor.xhot) - x;
        let top = i32::from(cursor.y) - i32::from(cursor.yhot) - y;
        let (cursor_width, cursor_height) = (i32::from(cursor.width), i32::from(cursor.height));
        for row in 0..cursor_height {
            let target_y = top + row;
            if target_y < 0 || target_y >= height as i32 {
                continue;
            }
            for column in 0..cursor_width {
                let target_x = left + column;
                if target_x < 0 || target_x >= width as i32 {
                    continue;
                }
                let pixel = cursor.cursor_image[(row * cursor_width + column) as usize];
                let alpha = pixel >> 24;
                if alpha == 0 {
                    continue;
                }
                let at = (target_y as usize * width as usize + target_x as usize) * 4;
                // The image is premultiplied ARGB.
                let blend = |source: u32, destination: u8| (source + (u32::from(destination) * (255 - alpha)) / 255).min(255) as u8;
                rgba[at] = blend((pixel >> 16) & 0xff, rgba[at]);
                rgba[at + 1] = blend((pixel >> 8) & 0xff, rgba[at + 1]);
                rgba[at + 2] = blend(pixel & 0xff, rgba[at + 2]);
            }
        }
    }
}

fn attach_segment(conn: &RustConnection, size: usize) -> Option<ShmSegment> {
    // SAFETY: plain System V calls; every result is checked before use.
    unsafe {
        let id = libc::shmget(libc::IPC_PRIVATE, size, libc::IPC_CREAT | 0o600);
        if id < 0 {
            return None;
        }
        let address = libc::shmat(id, std::ptr::null(), 0);
        let segment = (address as isize != -1).then(|| ShmSegment { seg: 0, address: address.cast(), size });
        let attached = segment.and_then(|mut segment| {
            segment.seg = conn.generate_id().ok()?;
            conn.shm_attach(segment.seg, id as u32, false).ok()?.check().ok()?;
            Some(segment)
        });
        // Both sides are attached or never will be: removal takes effect at the last detach.
        libc::shmctl(id, libc::IPC_RMID, std::ptr::null_mut());
        attached
    }
}

/// Converts Z-format rows to tightly packed, opaque RGBA.
fn convert_to_rgba(data: &[u8], stride: usize, format: PixelFormat, width: usize, rgba: &mut [u8]) {
    let is_bgrx = format.bits_per_pixel == 32
        && !format.big_endian
        && (format.red_mask, format.green_mask, format.blue_mask) == (0xff_0000, 0xff00, 0xff);
    for (row, out) in data.chunks(stride).zip(rgba.chunks_exact_mut(width * 4)) {
        if is_bgrx {
            for (source, target) in row.chunks_exact(4).zip(out.chunks_exact_mut(4)) {
                target.copy_from_slice(&[source[2], source[1], source[0], 255]);
            }
            continue;
        }
        let bytes = format.bits_per_pixel as usize / 8;
        let channel = |value: u32, mask: u32| -> u8 {
            if mask == 0 {
                return 0;
            }
            let shifted = (value & mask) >> mask.trailing_zeros();
            let bits = mask.count_ones();
            // Expand to eight bits so a full channel reads 255.
            (if bits >= 8 { shifted >> (bits - 8) } else { (shifted * 255) / ((1 << bits) - 1) }) as u8
        };
        for (source, target) in row.chunks_exact(bytes).zip(out.chunks_exact_mut(4)) {
            let value = source.iter().enumerate().fold(0u32, |value, (index, &byte)| {
                let shift = if format.big_endian { (bytes - 1 - index) * 8 } else { index * 8 };
                value | (u32::from(byte) << shift)
            });
            target.copy_from_slice(&[channel(value, format.red_mask), channel(value, format.green_mask), channel(value, format.blue_mask), 255]);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn format(bits_per_pixel: u8, red: u32, green: u32, blue: u32, big_endian: bool) -> PixelFormat {
        PixelFormat { bits_per_pixel, scanline_pad: 32, red_mask: red, green_mask: green, blue_mask: blue, big_endian }
    }

    #[test]
    fn converts_the_common_and_the_masked_layouts() {
        let mut out = [0u8; 4];
        convert_to_rgba(&[3, 2, 1, 9], 4, format(32, 0xff0000, 0xff00, 0xff, false), 1, &mut out);
        assert_eq!(out, [1, 2, 3, 255]);
        convert_to_rgba(&[1, 2, 3, 9], 4, format(32, 0xff, 0xff00, 0xff0000, false), 1, &mut out);
        assert_eq!(out, [1, 2, 3, 255]);
        convert_to_rgba(&[9, 1, 2, 3], 4, format(32, 0xff0000, 0xff00, 0xff, true), 1, &mut out);
        assert_eq!(out, [1, 2, 3, 255]);
        // RGB565: pure red and white expand to full range.
        convert_to_rgba(&[0x00, 0xf8, 0, 0], 4, format(16, 0xf800, 0x7e0, 0x1f, false), 1, &mut out);
        assert_eq!(out, [255, 0, 0, 255]);
        convert_to_rgba(&[0xff, 0xff, 0, 0], 4, format(16, 0xf800, 0x7e0, 0x1f, false), 1, &mut out);
        assert_eq!(out, [255, 255, 255, 255]);
    }

    #[test]
    fn a_crop_is_display_relative_and_never_clamped() {
        let display = DisplayInfo { id: "d".into(), x: 100, y: 50, width: 800, height: 600, scale: 1.0, rotation: 0, primary: true };
        assert_eq!(crop_rect(&display, None).unwrap(), (100, 50, 800, 600));
        assert_eq!(crop_rect(&display, Some((10, 20, 30, 40))).unwrap(), (110, 70, 30, 40));
        assert_eq!(crop_rect(&display, Some((770, 560, 30, 40))).unwrap(), (870, 610, 30, 40));
        for bad in [(-1, 0, 10, 10), (0, -1, 10, 10), (0, 0, 801, 10), (0, 0, 10, 601), (795, 0, 10, 10), (0, 0, 0, 10)] {
            let error = crop_rect(&display, Some(bad)).unwrap_err();
            assert!(error.to_string().starts_with(errors::COORDINATES_INVALID), "{bad:?}");
        }
    }
}
