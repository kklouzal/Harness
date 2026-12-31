//! StatusNotifierItem through `ksni`, on X11 and Wayland alike. A missing or vanished watcher is
//! reported, so the always-visible window can take over; the icon comes back with the watcher.
use super::{DIRECT_CONTROL_OFF, OPEN_HARNESS, Tray, TrayCommand, TrayView, agent_action, agent_action_label, glow_action, glow_action_label};
use crate::{TrayState, render_icon};
use ksni::blocking::{Handle, TrayMethods};
use ksni::menu::StandardItem;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::time::Duration;

const ICON_SIZES: [u32; 3] = [22, 32, 64];

pub(crate) struct SniItem {
    view: TrayView,
    commands: Sender<TrayCommand>,
    hosted: Arc<AtomicBool>,
}

impl SniItem {
    fn send(&self, command: TrayCommand) {
        let _ = self.commands.send(command);
    }
}

fn menu_entry(label: String, command: TrayCommand) -> ksni::MenuItem<SniItem> {
    let activate = move |item: &mut SniItem, token| {
        item.send(match &command {
            TrayCommand::OpenHarness(_) => TrayCommand::OpenHarness(token),
            other => other.clone(),
        });
    };
    StandardItem { label, activate: Box::new(activate), ..Default::default() }.into()
}

impl ksni::Tray for SniItem {
    fn id(&self) -> String {
        "harness-companion".into()
    }

    fn title(&self) -> String {
        "Harness Companion".into()
    }

    fn category(&self) -> ksni::Category {
        ksni::Category::ApplicationStatus
    }

    fn status(&self) -> ksni::Status {
        match self.view.state {
            TrayState::Controlling | TrayState::Stopped => ksni::Status::NeedsAttention,
            _ => ksni::Status::Active,
        }
    }

    fn icon_pixmap(&self) -> Vec<ksni::Icon> {
        ICON_SIZES
            .iter()
            .map(|&size| {
                let mut data = render_icon(self.view.state, size);
                // The specification wants ARGB in network byte order.
                for pixel in data.as_chunks_mut::<4>().0 {
                    pixel.rotate_right(1);
                }
                ksni::Icon { width: size as i32, height: size as i32, data }
            })
            .collect()
    }

    /// The same picture. Sway's bar shows only this one while the status asks for attention, and without it the icon is
    /// gone just when an agent is in control.
    fn attention_icon_pixmap(&self) -> Vec<ksni::Icon> {
        self.icon_pixmap()
    }

    fn tool_tip(&self) -> ksni::ToolTip {
        ksni::ToolTip { title: "Harness Companion".into(), description: self.view.tooltip.clone(), ..Default::default() }
    }

    fn activate(&mut self, _x: i32, _y: i32, xdg_token: Option<String>) {
        self.send(TrayCommand::OpenHarness(xdg_token));
    }

    fn menu(&self) -> Vec<ksni::MenuItem<Self>> {
        let mut menu = vec![
            menu_entry(OPEN_HARNESS.into(), TrayCommand::OpenHarness(None)),
            menu_entry("Activity".into(), TrayCommand::Activity),
            menu_entry("Settings".into(), TrayCommand::Settings),
            menu_entry(agent_action_label(self.view.agent_stopped).into(), agent_action(self.view.agent_stopped)),
        ];
        if self.view.direct_control {
            menu.push(menu_entry(DIRECT_CONTROL_OFF.into(), TrayCommand::DirectControlOff));
        }
        menu.push(menu_entry(glow_action_label(self.view.glow_off).into(), glow_action(self.view.glow_off)));
        menu.push(menu_entry("Exit".into(), TrayCommand::Exit));
        menu
    }

    fn tray_available(&self) {
        self.hosted.store(host_shows_menus(), Ordering::SeqCst);
    }

    fn tray_unavailable(&self, _reason: ksni::Error) -> bool {
        self.hosted.store(false, Ordering::SeqCst);
        // Keep serving: the item registers again when a watcher returns.
        true
    }
}

/// Whether the menu can be reached there. Sway's own bar shows a tray icon without its menu, and like a desktop with
/// no tray it needs the window that offers the same actions.
fn host_shows_menus() -> bool {
    let host: zbus::Result<u32> = zbus::block_on(async {
        let bus = zbus::Connection::session().await?;
        let watcher = zbus::names::BusName::try_from("org.kde.StatusNotifierWatcher")?;
        Ok(zbus::fdo::DBusProxy::new(&bus).await?.get_connection_unix_process_id(watcher).await?)
    });
    let name = host.ok().and_then(|process| std::fs::read_to_string(format!("/proc/{process}/comm")).ok());
    name.is_none_or(|name| name.trim_end() != "swaybar")
}

pub(crate) struct SniTray {
    handle: Handle<SniItem>,
    commands: Receiver<TrayCommand>,
    hosted: Arc<AtomicBool>,
    pending: Option<TrayCommand>,
    shown: TrayView,
}

impl SniTray {
    pub fn start(view: &TrayView) -> Option<Self> {
        let (sender, commands) = channel();
        let hosted = Arc::new(AtomicBool::new(host_shows_menus()));
        let item = SniItem { view: view.clone(), commands: sender, hosted: hosted.clone() };
        // Refuses to start when no watcher is on the bus, or the session has no bus at all.
        let handle = item.assume_sni_available(false).spawn().ok()?;
        Some(Self { handle, commands, hosted, pending: None, shown: view.clone() })
    }
}

impl Tray for SniTray {
    fn update(&mut self, view: &TrayView) {
        if *view != self.shown {
            self.shown = view.clone();
            let next = view.clone();
            let _ = self.handle.update(move |item: &mut SniItem| item.view = next);
        }
    }

    fn take_commands(&mut self) -> Vec<TrayCommand> {
        let mut commands: Vec<TrayCommand> = self.pending.take().into_iter().collect();
        commands.extend(self.commands.try_iter());
        commands
    }

    fn is_hosted(&self) -> bool {
        self.hosted.load(Ordering::SeqCst) && !self.handle.is_stopped()
    }

    fn wait(&mut self, timeout: Duration) {
        match self.commands.recv_timeout(timeout) {
            Ok(command) => self.pending = Some(command),
            Err(RecvTimeoutError::Timeout | RecvTimeoutError::Disconnected) => {}
        }
    }
}

impl Drop for SniTray {
    fn drop(&mut self) {
        self.handle.shutdown().wait();
    }
}
