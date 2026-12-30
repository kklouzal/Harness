//! The glow on Windows: layered windows that let every click through, never become active and are in no window list.
//! Windows leaves them out of screenshots and recordings, the agent's own among them.
use super::{Canvas, EDGES, Edge, Place, REACH, Screen, levels_of, light};
use crate::windows_backend::capture::{DibCanvas, enumerate_displays};
use std::cell::Cell;
use std::time::Duration;
use windows::Win32::Foundation::{CloseHandle, COLORREF, HANDLE, HWND, LPARAM, LRESULT, POINT, SIZE, WPARAM};
use windows::Win32::Graphics::Gdi::{AC_SRC_ALPHA, AC_SRC_OVER, BLENDFUNCTION, GdiFlush};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Threading::{CreateEventW, INFINITE, ResetEvent, SetEvent};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetWindowDisplayAffinity, HWND_TOPMOST, MSG, MWMO_INPUTAVAILABLE, MsgWaitForMultipleObjectsEx, PM_REMOVE, PeekMessageW, QS_ALLINPUT, RegisterClassExW, SPI_GETCLIENTAREAANIMATION, SW_SHOWNOACTIVATE,
    SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOOWNERZORDER, SWP_NOSIZE, SetWindowDisplayAffinity, SetWindowPos, ShowWindow, SystemParametersInfoW, ULW_ALPHA, UpdateLayeredWindow, WDA_EXCLUDEFROMCAPTURE, WDA_NONE, WM_DISPLAYCHANGE, WM_DPICHANGED, WNDCLASSEXW, WS_EX_LAYERED,
    WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT, WS_POPUP,
};
use windows::core::{PCWSTR, w};

const CLASS: PCWSTR = w!("HarnessCompanionGlow");

/// Wakes the glow's thread, which sleeps for window messages too.
pub(crate) struct Wake(HANDLE);

// SAFETY: an event handle may be used from any thread.
unsafe impl Send for Wake {}
// SAFETY: as above, also at the same time.
unsafe impl Sync for Wake {}

impl Wake {
    pub fn new() -> std::io::Result<Self> {
        // SAFETY: no pointers; the handle is closed in `Drop`.
        Ok(Self(unsafe { CreateEventW(None, false, false, None) }.map_err(std::io::Error::other)?))
    }

    pub fn signal(&self) {
        // SAFETY: the handle lives as long as this.
        let _ = unsafe { SetEvent(self.0) };
    }

    pub fn clear(&self) {
        // SAFETY: as above.
        let _ = unsafe { ResetEvent(self.0) };
    }
}

impl Drop for Wake {
    fn drop(&mut self) {
        // SAFETY: closed once, and nothing waits on it any more: the thread shares the ownership.
        let _ = unsafe { CloseHandle(self.0) };
    }
}

thread_local! {
    /// The screens changed since the glow's thread last read them. Set by the windows of that thread.
    static SCREENS_CHANGED: Cell<bool> = const { Cell::new(true) };
}

unsafe extern "system" fn window_message(window: HWND, message: u32, wide: WPARAM, long: LPARAM) -> LRESULT {
    if matches!(message, WM_DISPLAYCHANGE | WM_DPICHANGED) {
        SCREENS_CHANGED.set(true);
    }
    // SAFETY: passes on what Windows gave.
    unsafe { DefWindowProcW(window, message, wide, long) }
}

/// A strip's window, gone with this.
struct Strip {
    edge: Edge,
    window: HWND,
}

impl Drop for Strip {
    fn drop(&mut self) {
        // SAFETY: made by this thread, and destroyed once.
        let _ = unsafe { DestroyWindow(self.window) };
    }
}

struct Shown {
    screen: Screen,
    scale: f64,
    level: u8,
    strips: Vec<Strip>,
}

#[derive(Default)]
pub(crate) struct WindowsCanvas(Vec<Shown>);

fn failed(reason: impl std::fmt::Display) -> String {
    format!("Windows: {reason}")
}

pub(crate) fn open() -> Result<Box<dyn Canvas>, String> {
    // SAFETY: the class lives as long as the program, and its procedure is a function of it.
    unsafe {
        let class = WNDCLASSEXW { cbSize: size_of::<WNDCLASSEXW>() as u32, lpfnWndProc: Some(window_message), hInstance: GetModuleHandleW(None).map_err(failed)?.into(), lpszClassName: CLASS, ..Default::default() };
        // Fails for every glow but the first, whose class stays.
        RegisterClassExW(&raw const class);
    }
    SCREENS_CHANGED.set(true);
    Ok(Box::<WindowsCanvas>::default())
}

fn create(edge: Edge) -> Result<Strip, String> {
    let style = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
    // SAFETY: valid strings, and no pointers besides.
    unsafe {
        let window = CreateWindowExW(style, CLASS, w!("Harness Companion glow"), WS_POPUP, 0, 0, 0, 0, None, None, Some(GetModuleHandleW(None).map_err(failed)?.into()), None).map_err(failed)?;
        let strip = Strip { edge, window };
        // Before Windows 10 2004 this would make it black in a screenshot instead. There it stays in, faint as it is.
        let mut affinity = 0;
        let _ = SetWindowDisplayAffinity(window, WDA_EXCLUDEFROMCAPTURE);
        if GetWindowDisplayAffinity(window, &raw mut affinity).is_err() || affinity != WDA_EXCLUDEFROMCAPTURE.0 {
            let _ = SetWindowDisplayAffinity(window, WDA_NONE);
        }
        Ok(strip)
    }
}

/// Gives a strip its place and its picture. Windows keeps the picture, so nothing of it stays here.
fn paint(strip: &Strip, screen: (i32, i32, u32, u32), depth: u32, level: u8) -> Result<(), String> {
    let (x, y, width, height) = strip.edge.strip(screen, depth);
    let picture = DibCanvas::new(width as i32, height as i32).ok_or_else(|| failed("cannot create a bitmap"))?;
    let mut line = light(depth, level);
    if !strip.edge.starts_outside() {
        line.reverse();
    }
    // SAFETY: the bitmap holds that many four-byte pixels, and nothing else uses it.
    let pixels = unsafe { std::slice::from_raw_parts_mut(picture.bits.cast::<[u8; 4]>(), width as usize * height as usize) };
    if strip.edge.is_horizontal() {
        pixels.chunks_exact_mut(width as usize).zip(&line).for_each(|(row, pixel)| row.fill(*pixel));
    } else {
        pixels.chunks_exact_mut(width as usize).for_each(|row| row.copy_from_slice(&line[..width as usize]));
    }
    let blend = BLENDFUNCTION { BlendOp: AC_SRC_OVER as u8, BlendFlags: 0, SourceConstantAlpha: 255, AlphaFormat: AC_SRC_ALPHA as u8 };
    let (place, size, origin) = (POINT { x, y }, SIZE { cx: width as i32, cy: height as i32 }, POINT::default());
    // SAFETY: every pointer is to a local that outlives the call, and the bitmap is selected into its context.
    unsafe {
        let _ = GdiFlush();
        UpdateLayeredWindow(strip.window, None, Some(&raw const place), Some(&raw const size), Some(picture.dc), Some(&raw const origin), COLORREF(0), Some(&raw const blend), ULW_ALPHA).map_err(failed)
    }
}

impl Canvas for WindowsCanvas {
    fn draw(&mut self, places: &[(Place, u8)]) -> Result<(), String> {
        if SCREENS_CHANGED.take() {
            let displays = enumerate_displays().map_err(|error| error.to_string())?;
            self.0 = displays.into_iter().map(|display| Shown { screen: Screen { name: Some(display.id), area: (display.x, display.y, display.width, display.height) }, scale: display.scale, level: 0, strips: Vec::new() }).collect();
        }
        let levels = levels_of(places, &self.0.iter().map(|shown| &shown.screen).collect::<Vec<_>>());
        for (shown, level) in self.0.iter_mut().zip(levels) {
            if level == shown.level {
                continue;
            }
            shown.level = level;
            if level == 0 {
                shown.strips.clear();
                continue;
            }
            let new = shown.strips.is_empty();
            if new {
                shown.strips = EDGES.iter().map(|&edge| create(edge)).collect::<Result<_, _>>()?;
            }
            for strip in &shown.strips {
                paint(strip, shown.screen.area, (REACH * shown.scale).round() as u32, level)?;
                if new {
                    // SAFETY: a window of this thread.
                    let _ = unsafe { ShowWindow(strip.window, SW_SHOWNOACTIVATE) };
                }
            }
        }
        Ok(())
    }

    fn raise(&mut self) -> Result<(), String> {
        for strip in self.0.iter().flat_map(|shown| &shown.strips) {
            // SAFETY: a window of this thread.
            let _ = unsafe { SetWindowPos(strip.window, Some(HWND_TOPMOST), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER) };
        }
        Ok(())
    }

    fn wait(&mut self, wake: &Wake, timeout: Option<Duration>) -> Result<(), String> {
        let longest = timeout.map_or(INFINITE, |timeout| timeout.as_millis() as u32);
        // SAFETY: the event outlives the call, and the message is valid storage for this thread's own queue.
        unsafe {
            MsgWaitForMultipleObjectsEx(Some(&[wake.0]), longest, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            let mut message = MSG::default();
            while PeekMessageW(&raw mut message, None, 0, 0, PM_REMOVE).as_bool() {
                DispatchMessageW(&raw const message);
            }
        }
        Ok(())
    }
}

/// The person's "Animation effects" setting.
pub(super) fn animations_are_off() -> bool {
    let mut animate = windows::core::BOOL::from(true);
    // SAFETY: a valid place for the answer, which this parameter gives as a BOOL.
    let asked = unsafe { SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, Some((&raw mut animate).cast()), Default::default()) };
    asked.is_ok() && !animate.as_bool()
}
