//! Layout from the monitor APIs, pixels from Desktop Duplication with a per-output GDI fallback.
//! Duplication is refused on some sessions and adapters, such as Remote Desktop, and is the only part
//! that can deliver "nothing changed", so the last frame stays in a staging texture.
use super::pixels::{bgra_rows_to_rgba, crop_rgba, rotate_to_display};
use crate::{CaptureRegion, DesktopError, DisplayInfo, Layout, RawFrame, crop_rect, select_display};
use harness_companion_protocol::errors;
use std::collections::HashMap;
use std::time::{Duration, Instant};
use windows::Win32::Foundation::{E_ACCESSDENIED, HMODULE, LPARAM, RECT, TRUE};
use windows::Win32::Graphics::Direct3D::{D3D_DRIVER_TYPE_UNKNOWN, D3D_FEATURE_LEVEL};
use windows::Win32::Graphics::Direct3D11::{
    D3D11_CPU_ACCESS_READ, D3D11_CREATE_DEVICE_FLAG, D3D11_MAP_READ, D3D11_MAPPED_SUBRESOURCE, D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC, D3D11_USAGE_STAGING, D3D11CreateDevice, ID3D11Device, ID3D11DeviceContext, ID3D11Texture2D,
};
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_MODE_ROTATION, DXGI_MODE_ROTATION_ROTATE90, DXGI_MODE_ROTATION_ROTATE180, DXGI_MODE_ROTATION_ROTATE270, DXGI_SAMPLE_DESC};
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory1, DXGI_ERROR_ACCESS_DENIED, DXGI_ERROR_ACCESS_LOST, DXGI_ERROR_NOT_FOUND, DXGI_ERROR_WAIT_TIMEOUT, DXGI_OUTDUPL_FRAME_INFO, IDXGIAdapter1, IDXGIFactory1, IDXGIOutput1, IDXGIOutputDuplication, IDXGIResource,
};
use windows::Win32::Graphics::Gdi::{
    BI_RGB, BITMAPINFO, BITMAPINFOHEADER, BitBlt, CAPTUREBLT, CreateCompatibleDC, CreateDIBSection, DEVMODEW, DIB_RGB_COLORS, DeleteDC, DeleteObject, ENUM_CURRENT_SETTINGS, EnumDisplayMonitors, EnumDisplaySettingsExW, GdiFlush, GetDC, GetMonitorInfoW, HBITMAP, HDC,
    HMONITOR, MONITORINFOEXW, ReleaseDC, SRCCOPY, SelectObject,
};
use windows::Win32::UI::HiDpi::{GetDpiForMonitor, MDT_EFFECTIVE_DPI};
use windows::Win32::UI::WindowsAndMessaging::{CURSOR_SHOWING, CURSORINFO, DI_NORMAL, DrawIconEx, GetCursorInfo, GetIconInfo, HICON, ICONINFO, MONITORINFOF_PRIMARY};
use windows::core::{Interface, PCWSTR};

/// Longest one new duplication waits for a first image. An idle desktop presents nothing, however long
/// this is, and GDI serves those calls just as correctly, so it stays short.
const FIRST_FRAME_WAIT_MS: u32 = 50;
/// Pointer images are at most this large in practice; a larger one is left out of the frame.
const CURSOR_AREA: i32 = 128;
/// How long GDI serves an output after duplication was refused for a reason other than the secure
/// desktop, before trying again. Microsoft's reference says `DXGI_ERROR_UNSUPPORTED` may clear after a
/// desktop switch or mode change, so a refusal is not for the rest of the run.
const DUPLICATION_RETRY: Duration = Duration::from_secs(5);

fn unavailable(reason: impl std::fmt::Display) -> DesktopError {
    DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: format!("capture failed: {reason}") }
}

struct Duplication {
    device: ID3D11Device,
    context: ID3D11DeviceContext,
    duplication: IDXGIOutputDuplication,
    staging: Option<ID3D11Texture2D>,
    rotation: u32,
    /// The staging copy holds a presented image.
    has_image: bool,
    /// The one wait for a first image is spent.
    waited: bool,
}

// SAFETY: D3D11 devices are free-threaded, and the immediate context and duplication are only used by
// whoever holds the backend's capture mutex, one thread at a time.
unsafe impl Send for Duplication {}

enum OutputState {
    Duplicating(Box<Duplication>),
    /// Duplication was refused; GDI serves this output until it is worth asking again.
    Gdi { since: Instant },
}

#[derive(Default)]
pub(crate) struct CaptureState {
    outputs: HashMap<String, OutputState>,
    last: Option<Vec<DisplayInfo>>,
    generation: u64,
    used_duplication: bool,
}

impl CaptureState {
    pub fn last_used_duplication(&self) -> bool {
        self.used_duplication
    }

    pub fn layout(&mut self) -> Result<Layout, DesktopError> {
        let displays = enumerate_displays()?;
        if self.last.as_ref() != Some(&displays) {
            self.generation += 1;
            self.last = Some(displays.clone());
            // Any layout change invalidates duplications; each is created again on its next capture.
            self.outputs.clear();
        }
        Ok(Layout { displays, generation: self.generation })
    }

    pub fn capture(&mut self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        let layout = self.layout()?;
        let display = select_display(&layout, region.display_id.as_deref())?;
        let (x, y, width, height) = crop_rect(display, region.crop)?;
        let frame = match self.duplicate_display(display)? {
            Some((rgba, image_width, image_height)) if (image_width as u32, image_height as u32) == (display.width, display.height) => {
                self.used_duplication = true;
                let mut rgba = if (width, height) == (display.width, display.height) {
                    rgba
                } else {
                    crop_rgba(&rgba, image_width, (x - display.x) as usize, (y - display.y) as usize, width as usize, height as usize)
                };
                overlay_cursor(&mut rgba, x, y, width as i32, height as i32);
                rgba
            }
            _ => {
                self.used_duplication = false;
                gdi_capture(x, y, width as i32, height as i32)?
            }
        };
        Ok(RawFrame { width, height, rgba: frame, display_id: display.id.clone(), origin_x: x, origin_y: y, generation: layout.generation })
    }

    pub fn capture_gdi(&mut self, region: &CaptureRegion) -> Result<RawFrame, DesktopError> {
        let layout = self.layout()?;
        let display = select_display(&layout, region.display_id.as_deref())?;
        let (x, y, width, height) = crop_rect(display, region.crop)?;
        let rgba = gdi_capture(x, y, width as i32, height as i32)?;
        Ok(RawFrame { width, height, rgba, display_id: display.id.clone(), origin_x: x, origin_y: y, generation: layout.generation })
    }

    /// The whole display upright, or `None` when GDI must serve this call.
    fn duplicate_display(&mut self, display: &DisplayInfo) -> Result<Option<(Vec<u8>, usize, usize)>, DesktopError> {
        if matches!(self.outputs.get(&display.id), Some(OutputState::Gdi { since }) if since.elapsed() >= DUPLICATION_RETRY) {
            self.outputs.remove(&display.id);
        }
        if !self.outputs.contains_key(&display.id) {
            let state = match create_duplication(&display.id) {
                Ok(Some(duplication)) => OutputState::Duplicating(Box::new(duplication)),
                Ok(None) => OutputState::Gdi { since: Instant::now() },
                Err(error) if secure_desktop(&error) => return Err(secure_desktop_failure()),
                Err(_) => OutputState::Gdi { since: Instant::now() },
            };
            self.outputs.insert(display.id.clone(), state);
        }
        let Some(OutputState::Duplicating(output)) = self.outputs.get_mut(&display.id) else { return Ok(None) };
        match output.read_image() {
            Ok(image) => Ok(image),
            Err(error) if error.code() == DXGI_ERROR_ACCESS_LOST => {
                // A mode change or a desktop switch; the next capture creates it again.
                self.outputs.remove(&display.id);
                Ok(None)
            }
            Err(error) if secure_desktop(&error) => {
                self.outputs.remove(&display.id);
                Err(secure_desktop_failure())
            }
            Err(error) => {
                // After a driver reset or update this duplication never works again; the next capture creates another.
                self.outputs.remove(&display.id);
                Err(unavailable(error))
            }
        }
    }
}

/// `DuplicateOutput` reports the secure desktop as `E_ACCESSDENIED`, and frame calls as `DXGI_ERROR_ACCESS_DENIED`.
fn secure_desktop(error: &windows::core::Error) -> bool {
    error.code() == E_ACCESSDENIED || error.code() == DXGI_ERROR_ACCESS_DENIED
}

fn secure_desktop_failure() -> DesktopError {
    DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: "Desktop Duplication was denied: the secure desktop is showing.".into() }
}

fn degrees_of(rotation: DXGI_MODE_ROTATION) -> u32 {
    match rotation {
        DXGI_MODE_ROTATION_ROTATE90 => 90,
        DXGI_MODE_ROTATION_ROTATE180 => 180,
        DXGI_MODE_ROTATION_ROTATE270 => 270,
        _ => 0,
    }
}

/// `Ok(None)` when no output matches; Windows reports duplication failures as errors.
fn create_duplication(device_name: &str) -> windows::core::Result<Option<Duplication>> {
    // SAFETY: COM calls with valid arguments; returned interfaces own their references.
    unsafe {
        let factory: IDXGIFactory1 = CreateDXGIFactory1()?;
        let mut adapter_index = 0;
        loop {
            let adapter: IDXGIAdapter1 = match factory.EnumAdapters1(adapter_index) {
                Ok(adapter) => adapter,
                Err(error) if error.code() == DXGI_ERROR_NOT_FOUND => return Ok(None),
                Err(error) => return Err(error),
            };
            adapter_index += 1;
            let mut output_index = 0;
            loop {
                let output = match adapter.EnumOutputs(output_index) {
                    Ok(output) => output,
                    Err(error) if error.code() == DXGI_ERROR_NOT_FOUND => break,
                    Err(error) => return Err(error),
                };
                output_index += 1;
                let description = output.GetDesc()?;
                if wide_to_string(&description.DeviceName) != device_name {
                    continue;
                }
                let mut device = None;
                let mut context = None;
                let mut level = D3D_FEATURE_LEVEL::default();
                D3D11CreateDevice(&adapter, D3D_DRIVER_TYPE_UNKNOWN, HMODULE::default(), D3D11_CREATE_DEVICE_FLAG(0), None, D3D11_SDK_VERSION, Some(&raw mut device), Some(&raw mut level), Some(&raw mut context))?;
                let (device, context) = (device.expect("created"), context.expect("created"));
                let duplication = output.cast::<IDXGIOutput1>()?.DuplicateOutput(&device)?;
                let rotation = degrees_of(duplication.GetDesc().Rotation);
                return Ok(Some(Duplication { device, context, duplication, staging: None, rotation, has_image: false, waited: false }));
            }
        }
    }
}

impl Duplication {
    /// Takes whatever frames are waiting into the staging copy. A frame with no present time is a pointer
    /// update with no image: on a new duplication its texture is black, and an idle desktop offers nothing else.
    fn drain_frames(&mut self) -> windows::core::Result<()> {
        let deadline = std::time::Instant::now() + Duration::from_millis(u64::from(FIRST_FRAME_WAIT_MS));
        loop {
            let wait = if self.has_image || self.waited { 0 } else { deadline.saturating_duration_since(std::time::Instant::now()).as_millis() as u32 };
            let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
            let mut resource: Option<IDXGIResource> = None;
            // SAFETY: valid out pointers; a successful acquire is paired with ReleaseFrame below.
            match unsafe { self.duplication.AcquireNextFrame(wait, &raw mut info, &raw mut resource) } {
                Ok(()) => {
                    let copied = if info.LastPresentTime != 0 { self.copy_to_staging(resource.as_ref().expect("acquired")) } else { Ok(()) };
                    // SAFETY: a frame is held.
                    let released = unsafe { self.duplication.ReleaseFrame() };
                    copied?;
                    released?;
                    if info.LastPresentTime != 0 {
                        self.has_image = true;
                        return Ok(());
                    }
                    if !self.has_image && std::time::Instant::now() >= deadline {
                        self.waited = true;
                        return Ok(());
                    }
                }
                Err(error) if error.code() == DXGI_ERROR_WAIT_TIMEOUT => {
                    self.waited = true;
                    return Ok(());
                }
                Err(error) => return Err(error),
            }
        }
    }

    /// The current desktop image, or `None` while nothing has been presented to this duplication. A timeout
    /// with an image means nothing changed since the staging copy.
    fn read_image(&mut self) -> windows::core::Result<Option<(Vec<u8>, usize, usize)>> {
        self.drain_frames()?;
        if !self.has_image {
            return Ok(None);
        }
        let staging = self.staging.as_ref().expect("an image was copied");
        let mut description = D3D11_TEXTURE2D_DESC::default();
        // SAFETY: a valid out pointer for the description.
        unsafe { staging.GetDesc(&raw mut description) };
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        // SAFETY: the staging texture has CPU read access; it is unmapped below, and the slice stays
        // within RowPitch * Height of the mapped memory.
        let rgba = unsafe {
            self.context.Map(staging, 0, D3D11_MAP_READ, 0, Some(&raw mut mapped))?;
            let source = std::slice::from_raw_parts(mapped.pData as *const u8, mapped.RowPitch as usize * description.Height as usize);
            let rgba = bgra_rows_to_rgba(source, mapped.RowPitch as usize, description.Width as usize, description.Height as usize);
            self.context.Unmap(staging, 0);
            rgba
        };
        Ok(Some(rotate_to_display(rgba, description.Width as usize, description.Height as usize, self.rotation)))
    }

    fn copy_to_staging(&mut self, resource: &IDXGIResource) -> windows::core::Result<()> {
        let texture: ID3D11Texture2D = resource.cast()?;
        let mut description = D3D11_TEXTURE2D_DESC::default();
        // SAFETY: a valid out pointer for the description.
        unsafe { texture.GetDesc(&raw mut description) };
        if self.staging.is_none() {
            let staging_description = D3D11_TEXTURE2D_DESC {
                Width: description.Width,
                Height: description.Height,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
                Usage: D3D11_USAGE_STAGING,
                BindFlags: 0,
                CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
                MiscFlags: 0,
            };
            let mut staging = None;
            // SAFETY: valid description and out pointer.
            unsafe { self.device.CreateTexture2D(&raw const staging_description, None, Some(&raw mut staging))? };
            self.staging = staging;
        }
        // SAFETY: both textures have the same size and format, and the frame is held by the caller.
        unsafe { self.context.CopyResource(self.staging.as_ref().expect("created"), &texture) };
        Ok(())
    }
}

/// A 32-bit top-down DIB with a memory DC; cleans up in reverse order.
pub(crate) struct DibCanvas {
    pub dc: HDC,
    bitmap: HBITMAP,
    previous: windows::Win32::Graphics::Gdi::HGDIOBJ,
    pub bits: *mut u8,
    screen: HDC,
}

impl DibCanvas {
    pub fn new(width: i32, height: i32) -> Option<Self> {
        let info = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: width,
                biHeight: -height,
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                ..Default::default()
            },
            ..Default::default()
        };
        // SAFETY: GDI calls with valid arguments; every handle is released in `Drop`.
        unsafe {
            let screen = GetDC(None);
            let dc = CreateCompatibleDC(Some(screen));
            let mut bits = std::ptr::null_mut();
            let bitmap = match CreateDIBSection(Some(dc), &raw const info, DIB_RGB_COLORS, &raw mut bits, None, 0) {
                Ok(bitmap) if !bits.is_null() => bitmap,
                _ => {
                    let _ = DeleteDC(dc);
                    ReleaseDC(None, screen);
                    return None;
                }
            };
            let previous = SelectObject(dc, bitmap.into());
            Some(Self { dc, bitmap, previous, bits: bits.cast(), screen })
        }
    }
}

impl Drop for DibCanvas {
    fn drop(&mut self) {
        // SAFETY: the handles were created in `new` and are not used after this.
        unsafe {
            SelectObject(self.dc, self.previous);
            let _ = DeleteObject(self.bitmap.into());
            let _ = DeleteDC(self.dc);
            ReleaseDC(None, self.screen);
        }
    }
}

fn gdi_capture(x: i32, y: i32, width: i32, height: i32) -> Result<Vec<u8>, DesktopError> {
    let canvas = DibCanvas::new(width, height).ok_or_else(|| unavailable("cannot create a GDI bitmap"))?;
    // SAFETY: both DCs are valid, and the copy stays within the bitmap's own size.
    unsafe { BitBlt(canvas.dc, 0, 0, width, height, Some(canvas.screen), x, y, SRCCOPY | CAPTUREBLT) }
        .map_err(|error| DesktopError::Failed { code: errors::NO_INTERACTIVE_DESKTOP, message: format!("the screen cannot be read: {error}") })?;
    let stride = width as usize * 4;
    // SAFETY: the DIB holds `height` rows of `stride` bytes, and the flush has GDI finish writing.
    let source = unsafe {
        let _ = GdiFlush();
        std::slice::from_raw_parts(canvas.bits, stride * height as usize)
    };
    let mut rgba = bgra_rows_to_rgba(source, stride, width as usize, height as usize);
    overlay_cursor(&mut rgba, x, y, width, height);
    Ok(rgba)
}

/// Draws the pointer into the frame, which neither capture path includes. The pointer is a nicety of
/// the image: failing to draw it fails nothing.
fn overlay_cursor(rgba: &mut [u8], x: i32, y: i32, width: i32, height: i32) {
    let mut info = CURSORINFO { cbSize: size_of::<CURSORINFO>() as u32, ..Default::default() };
    // SAFETY: `info` has its size set and is a valid out pointer.
    if unsafe { GetCursorInfo(&raw mut info) }.is_err() || info.flags.0 & CURSOR_SHOWING.0 == 0 || info.hCursor.is_invalid() {
        return;
    }
    let mut icon = ICONINFO::default();
    // SAFETY: a valid cursor handle and out pointer; the returned bitmaps are deleted below.
    if unsafe { GetIconInfo(HICON(info.hCursor.0), &raw mut icon) }.is_err() {
        return;
    }
    // SAFETY: frees the bitmaps GetIconInfo created; null handles are not passed.
    unsafe {
        if !icon.hbmColor.is_invalid() {
            let _ = DeleteObject(icon.hbmColor.into());
        }
        if !icon.hbmMask.is_invalid() {
            let _ = DeleteObject(icon.hbmMask.into());
        }
    }
    let left = info.ptScreenPos.x - icon.xHotspot as i32 - x;
    let top = info.ptScreenPos.y - icon.yHotspot as i32 - y;
    if left >= width || top >= height || left + CURSOR_AREA <= 0 || top + CURSOR_AREA <= 0 {
        return;
    }
    let Some(canvas) = DibCanvas::new(CURSOR_AREA, CURSOR_AREA) else { return };
    let side = CURSOR_AREA as usize;
    // SAFETY: the DIB holds CURSOR_AREA rows of CURSOR_AREA 4-byte pixels.
    let bits = unsafe { std::slice::from_raw_parts_mut(canvas.bits, side * side * 4) };
    let visible = |row: i32, column: i32| -> Option<usize> {
        let (image_y, image_x) = (top + row, left + column);
        (image_y >= 0 && image_y < height && image_x >= 0 && image_x < width).then(|| (image_y as usize * width as usize + image_x as usize) * 4)
    };
    for row in 0..CURSOR_AREA {
        for column in 0..CURSOR_AREA {
            let at = (row as usize * side + column as usize) * 4;
            let pixel = visible(row, column).map_or([0, 0, 0, 255], |from| [rgba[from + 2], rgba[from + 1], rgba[from], 255]);
            bits[at..at + 4].copy_from_slice(&pixel);
        }
    }
    // SAFETY: a valid DC and cursor; zero sizes mean the cursor's own size.
    if unsafe { DrawIconEx(canvas.dc, 0, 0, HICON(info.hCursor.0), 0, 0, 0, None, DI_NORMAL) }.is_err() {
        return;
    }
    // SAFETY: as above, taken again because GDI wrote through its own pointer, and has finished after the flush.
    let bits = unsafe {
        let _ = GdiFlush();
        std::slice::from_raw_parts(canvas.bits, side * side * 4)
    };
    for row in 0..CURSOR_AREA {
        for column in 0..CURSOR_AREA {
            if let Some(to) = visible(row, column) {
                let at = (row as usize * side + column as usize) * 4;
                rgba[to] = bits[at + 2];
                rgba[to + 1] = bits[at + 1];
                rgba[to + 2] = bits[at];
            }
        }
    }
}

fn wide_to_string(wide: &[u16]) -> String {
    let length = wide.iter().position(|&unit| unit == 0).unwrap_or(wide.len());
    String::from_utf16_lossy(&wide[..length])
}

pub(crate) fn enumerate_displays() -> Result<Vec<DisplayInfo>, DesktopError> {
    unsafe extern "system" fn collect(monitor: HMONITOR, _: HDC, _: *mut RECT, list: LPARAM) -> windows::core::BOOL {
        // SAFETY: `list` is the vector passed to EnumDisplayMonitors below, alive during the call.
        unsafe { (*(list.0 as *mut Vec<HMONITOR>)).push(monitor) };
        TRUE
    }
    let mut monitors: Vec<HMONITOR> = Vec::new();
    // SAFETY: the callback only runs during this call, while `monitors` is alive.
    let enumerated = unsafe { EnumDisplayMonitors(None, None, Some(collect), LPARAM(&raw mut monitors as isize)) };
    if !enumerated.as_bool() {
        return Err(unavailable("the displays cannot be enumerated"));
    }
    let mut displays = Vec::with_capacity(monitors.len());
    for monitor in monitors {
        let mut info = MONITORINFOEXW::default();
        info.monitorInfo.cbSize = size_of::<MONITORINFOEXW>() as u32;
        // SAFETY: the size field selects the extended structure, which `info` is.
        if !unsafe { GetMonitorInfoW(monitor, &raw mut info.monitorInfo) }.as_bool() {
            continue;
        }
        let bounds = info.monitorInfo.rcMonitor;
        let (mut dpi_x, mut dpi_y) = (96u32, 96u32);
        // SAFETY: valid out pointers; on failure the defaults stay.
        let _ = unsafe { GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &raw mut dpi_x, &raw mut dpi_y) };
        let mut mode = DEVMODEW { dmSize: size_of::<DEVMODEW>() as u16, ..Default::default() };
        let name = PCWSTR(info.szDevice.as_ptr());
        // SAFETY: `name` points into `info`, and `mode` has its size set.
        let rotation = if unsafe { EnumDisplaySettingsExW(name, ENUM_CURRENT_SETTINGS, &raw mut mode, Default::default()) }.as_bool() {
            // SAFETY: the display arm of the union is what this call fills.
            (unsafe { mode.Anonymous1.Anonymous2.dmDisplayOrientation.0 }) * 90
        } else {
            0
        };
        displays.push(DisplayInfo {
            id: wide_to_string(&info.szDevice),
            x: bounds.left,
            y: bounds.top,
            width: (bounds.right - bounds.left) as u32,
            height: (bounds.bottom - bounds.top) as u32,
            scale: f64::from(dpi_x) / 96.0,
            rotation,
            primary: info.monitorInfo.dwFlags & MONITORINFOF_PRIMARY != 0,
        });
    }
    displays.sort_by(|a, b| a.id.cmp(&b.id));
    Ok(displays)
}
