//! The Win32 notification area through `tray-icon`. Its hidden window needs this thread's messages
//! pumped: `wait` does that with no window open, and `winit` does it otherwise.
use super::{OPEN_HARNESS, Tray, TrayCommand, TrayView, agent_action, agent_action_label, glow_action, glow_action_label};
use crate::render_icon;
use std::time::Duration;
use tray_icon::menu::{Menu, MenuEvent, MenuItem};
use tray_icon::{Icon, MouseButton, MouseButtonState, TrayIcon, TrayIconBuilder, TrayIconEvent};
use windows_sys::Win32::UI::WindowsAndMessaging::{DispatchMessageW, FindWindowW, MB_ICONINFORMATION, MB_OK, MessageBoxW, MsgWaitForMultipleObjects, PM_REMOVE, PeekMessageW, QS_ALLINPUT, TranslateMessage};

const ICON_SIZE: u32 = 32;

/// A message for the person, on its own thread: a program with no console has no other way to say that
/// a window it was asked for did not open, and the tray must keep answering meanwhile.
pub(crate) fn notice(text: &str) {
    let wide: Vec<u16> = text.encode_utf16().chain(Some(0)).collect();
    let _ = std::thread::Builder::new().name("ui-notice".into()).spawn(move || {
        // SAFETY: the text is NUL-terminated and lives for the call; null owner and caption are permitted.
        unsafe { MessageBoxW(std::ptr::null_mut(), wide.as_ptr(), windows_sys::w!("Harness Companion"), MB_OK | MB_ICONINFORMATION) };
    });
}

pub(crate) struct Win32Tray {
    icon: TrayIcon,
    agent_item: MenuItem,
    glow_item: MenuItem,
    open_id: tray_icon::menu::MenuId,
    activity_id: tray_icon::menu::MenuId,
    settings_id: tray_icon::menu::MenuId,
    agent_id: tray_icon::menu::MenuId,
    glow_id: tray_icon::menu::MenuId,
    exit_id: tray_icon::menu::MenuId,
    shown: TrayView,
}

fn icon_for(view: &TrayView) -> Option<Icon> {
    Icon::from_rgba(render_icon(view.state, ICON_SIZE), ICON_SIZE, ICON_SIZE).ok()
}

/// Windows limits a notification tip to 127 characters.
fn tip(text: &str) -> String {
    text.chars().take(127).collect()
}

impl Win32Tray {
    pub fn start(view: &TrayView) -> Option<Self> {
        let open = MenuItem::new(OPEN_HARNESS, true, None);
        let activity = MenuItem::new("Activity", true, None);
        let settings = MenuItem::new("Settings", true, None);
        let agent_item = MenuItem::new(agent_action_label(view.agent_stopped), true, None);
        let glow_item = MenuItem::new(glow_action_label(view.glow_off), true, None);
        let exit = MenuItem::new("Exit", true, None);
        let menu = Menu::new();
        menu.append_items(&[&open, &activity, &settings, &agent_item, &glow_item, &exit]).ok()?;
        // A left click opens Harness; without this it would show the menu as well, and Harness only after that closes.
        let icon = TrayIconBuilder::new().with_menu(Box::new(menu)).with_menu_on_left_click(false).with_tooltip(tip(&view.tooltip)).with_icon(icon_for(view)?).build().ok()?;
        Some(Self {
            icon,
            open_id: open.id().clone(),
            activity_id: activity.id().clone(),
            settings_id: settings.id().clone(),
            agent_id: agent_item.id().clone(),
            glow_id: glow_item.id().clone(),
            exit_id: exit.id().clone(),
            agent_item,
            glow_item,
            shown: view.clone(),
        })
    }
}

impl Tray for Win32Tray {
    fn update(&mut self, view: &TrayView) {
        if view.state != self.shown.state {
            let _ = self.icon.set_icon(icon_for(view));
        }
        if view.tooltip != self.shown.tooltip {
            let _ = self.icon.set_tooltip(Some(tip(&view.tooltip)));
        }
        if view.agent_stopped != self.shown.agent_stopped {
            self.agent_item.set_text(agent_action_label(view.agent_stopped));
        }
        if view.glow_off != self.shown.glow_off {
            self.glow_item.set_text(glow_action_label(view.glow_off));
        }
        self.shown = view.clone();
    }

    fn take_commands(&mut self) -> Vec<TrayCommand> {
        let mut commands = Vec::new();
        while let Ok(event) = MenuEvent::receiver().try_recv() {
            if event.id == self.open_id {
                commands.push(TrayCommand::OpenHarness(None));
            } else if event.id == self.activity_id {
                commands.push(TrayCommand::Activity);
            } else if event.id == self.settings_id {
                commands.push(TrayCommand::Settings);
            } else if event.id == self.agent_id {
                commands.push(agent_action(self.shown.agent_stopped));
            } else if event.id == self.glow_id {
                commands.push(glow_action(self.shown.glow_off));
            } else if event.id == self.exit_id {
                commands.push(TrayCommand::Exit);
            }
        }
        while let Ok(event) = TrayIconEvent::receiver().try_recv() {
            if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event {
                commands.push(TrayCommand::OpenHarness(None));
            }
        }
        commands
    }

    fn is_hosted(&self) -> bool {
        // The notification area is Explorer's. With no shell running there is nowhere to click, so the
        // window takes over (spec 3.3), and it gives way again when a restarted Explorer asks for icons.
        // SAFETY: the class name is a NUL-terminated static string; a null title matches any.
        !unsafe { FindWindowW(windows_sys::w!("Shell_TrayWnd"), std::ptr::null()) }.is_null()
    }

    fn wait(&mut self, timeout: Duration) {
        // SAFETY: waits on no handles and pumps this thread's own queue with valid message storage.
        unsafe {
            MsgWaitForMultipleObjects(0, std::ptr::null(), 0, timeout.as_millis() as u32, QS_ALLINPUT);
            let mut message = std::mem::zeroed();
            while PeekMessageW(&raw mut message, std::ptr::null_mut(), 0, 0, PM_REMOVE) != 0 {
                TranslateMessage(&raw const message);
                DispatchMessageW(&raw const message);
            }
        }
    }
}
