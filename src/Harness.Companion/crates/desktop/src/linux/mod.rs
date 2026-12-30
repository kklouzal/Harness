//! Linux backends, selected from the running session at startup.
mod hyprland_lock;
pub(crate) mod lock;
pub mod wayland;
pub mod x11;

use crate::{DesktopBackend, DesktopError};
use harness_companion_protocol::errors;

/// Whether this session's desktop is `name`, one of the words a desktop puts in `XDG_CURRENT_DESKTOP`.
pub(crate) fn desktop_is(name: &str) -> bool {
    std::env::var("XDG_CURRENT_DESKTOP").is_ok_and(|desktops| desktops.split(':').any(|desktop| desktop.eq_ignore_ascii_case(name)))
}

pub(crate) fn open_backend() -> Result<Box<dyn DesktopBackend>, DesktopError> {
    let session = std::env::var("XDG_SESSION_TYPE").unwrap_or_default();
    let wayland_display = std::env::var_os("WAYLAND_DISPLAY").is_some();
    let x_display = std::env::var("DISPLAY").ok().filter(|value| !value.is_empty());
    // An X11 session can leave WAYLAND_DISPLAY unset only; a Wayland session often also has DISPLAY
    // for XWayland, which cannot see or drive native windows, so Wayland comes first.
    if session != "x11" && (session == "wayland" || wayland_display) {
        return Ok(Box::new(wayland::WaylandBackend::open()?));
    }
    if let Some(display) = x_display {
        return Ok(Box::new(x11::X11Backend::open(&display)?));
    }
    Err(DesktopError::Failed {
        code: errors::NO_INTERACTIVE_DESKTOP,
        message: "this process is not in a graphical session (neither WAYLAND_DISPLAY nor DISPLAY is set)".into(),
    })
}


