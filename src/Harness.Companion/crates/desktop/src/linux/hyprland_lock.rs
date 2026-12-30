//! Hyprland's own word on whether the session is locked, whichever lock screen locks it.
use wayland_client::globals::{GlobalListContents, registry_queue_init};
use wayland_client::protocol::wl_registry::{self, WlRegistry};
use wayland_client::{Connection, Dispatch, QueueHandle};

/// Generated from Hyprland's protocol file.
mod protocol {
    use wayland_client;
    pub mod __interfaces {
        use wayland_client::backend as wayland_backend;
        wayland_scanner::generate_interfaces!("./protocols/hyprland-lock-notify-v1.xml");
    }
    use self::__interfaces::*;
    wayland_scanner::generate_client_code!("./protocols/hyprland-lock-notify-v1.xml");
}

use protocol::hyprland_lock_notification_v1::{self, HyprlandLockNotificationV1};
use protocol::hyprland_lock_notifier_v1::{self, HyprlandLockNotifierV1};

struct Follower<F> {
    locked: bool,
    report: F,
}

/// Reports the lock state now and at each change, and `None` once the compositor cannot be asked, which on every other
/// desktop is at once.
pub(super) fn follow(report: impl Fn(Option<bool>) + Clone + 'static) {
    let _ = follow_changes(report.clone());
    report(None);
}

fn follow_changes(report: impl Fn(Option<bool>) + 'static) -> Result<(), Box<dyn std::error::Error>> {
    let connection = Connection::connect_to_env()?;
    let (globals, mut queue) = registry_queue_init::<Follower<_>>(&connection)?;
    let notifier: HyprlandLockNotifierV1 = globals.bind(&queue.handle(), 1..=1, ())?;
    notifier.get_lock_notification(&queue.handle(), ());
    // A locked session says so at once, and one that is not says nothing.
    let mut follower = Follower { locked: false, report };
    queue.roundtrip(&mut follower)?;
    if !follower.locked {
        (follower.report)(Some(false));
    }
    loop {
        queue.blocking_dispatch(&mut follower)?;
    }
}

impl<F: Fn(Option<bool>) + 'static> Dispatch<HyprlandLockNotificationV1, ()> for Follower<F> {
    fn event(follower: &mut Self, _: &HyprlandLockNotificationV1, event: hyprland_lock_notification_v1::Event, (): &(), _: &Connection, _: &QueueHandle<Self>) {
        follower.locked = matches!(event, hyprland_lock_notification_v1::Event::Locked);
        (follower.report)(Some(follower.locked));
    }
}

impl<F: 'static> Dispatch<HyprlandLockNotifierV1, ()> for Follower<F> {
    fn event(_: &mut Self, _: &HyprlandLockNotifierV1, _: hyprland_lock_notifier_v1::Event, (): &(), _: &Connection, _: &QueueHandle<Self>) {}
}

impl<F: 'static> Dispatch<WlRegistry, GlobalListContents> for Follower<F> {
    fn event(_: &mut Self, _: &WlRegistry, _: wl_registry::Event, _: &GlobalListContents, _: &Connection, _: &QueueHandle<Self>) {}
}
