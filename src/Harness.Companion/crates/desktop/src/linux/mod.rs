//! Linux backends, selected from the running session at startup.
mod hyprland_lock;
pub(crate) mod lock;
pub(crate) mod wake;
pub mod wayland;
pub mod x11;

use crate::{DesktopBackend, DesktopError};
use harness_companion_protocol::errors;
use std::time::Duration;
use zbus::OwnedVariant;

/// Whether this session's desktop is `name`, one of the words a desktop puts in `XDG_CURRENT_DESKTOP`.
pub(crate) fn desktop_is(name: &str) -> bool {
    std::env::var("XDG_CURRENT_DESKTOP").is_ok_and(|desktops| desktops.split(':').any(|desktop| desktop.eq_ignore_ascii_case(name)))
}

/// Whether the person switched animations off. The settings portal says it for every desktop, under its own name for it,
/// GNOME's or Plasma's.
pub(crate) fn animations_are_off() -> bool {
    let answers = zbus::block_on(async {
        let bus = zbus::connection::Builder::session().method_timeout(GLOW_WAIT).build().await?;
        let settings = zbus::Proxy::new(&bus, "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop", "org.freedesktop.portal.Settings").await?;
        let read = async |namespace: &str, key: &str| settings.call::<_, _, OwnedVariant>("ReadOne", &(namespace, key)).await.ok();
        zbus::Result::Ok(futures_util::join!(
            read("org.freedesktop.appearance", "reduced-motion"),
            read("org.gnome.desktop.interface", "enable-animations"),
            read("org.kde.kdeglobals.KDE", "AnimationDurationFactor"),
        ))
    });
    let Ok((reduced, gnome, plasma)) = answers else { return false };
    reduced.is_some_and(|value| u32::try_from(value) == Ok(1))
        || gnome.is_some_and(|value| bool::try_from(value) == Ok(false))
        || plasma.is_some_and(|value| String::try_from(value).is_ok_and(|factor| factor.trim().parse() == Ok(0.0)))
}

/// How long the glow may wait for one answer of the desktop.
pub(crate) const GLOW_WAIT: Duration = Duration::from_millis(300);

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


