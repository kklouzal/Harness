//! The system tray behind one small interface; a new platform adds one implementation.
#[cfg(target_os = "linux")]
pub(crate) mod linux;
#[cfg(windows)]
mod windows;

use crate::TrayState;
use std::time::Duration;

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum TrayCommand {
    /// With the desktop's proof of the click, where it gives one.
    OpenHarness(Option<String>),
    Activity,
    Settings,
    /// A person chose the action the menu showed, so a menu still drawn from a moment ago cannot do the
    /// opposite of what it said.
    StopAgent,
    ResumeAgent,
    /// Offered while direct control is on. Turning it on takes the explanation in Settings.
    DirectControlOff,
    GlowOff,
    GlowOn,
    Exit,
}

/// What the tray shows.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct TrayView {
    pub state: TrayState,
    pub tooltip: String,
    pub agent_stopped: bool,
    /// Never on Windows, whose desktop takes input as it is.
    pub direct_control: bool,
    pub glow_off: bool,
}

pub(crate) trait Tray {
    fn update(&mut self, view: &TrayView);
    fn take_commands(&mut self) -> Vec<TrayCommand>;
    /// False once the desktop stopped hosting the icon, so the window must take over.
    fn is_hosted(&self) -> bool;
    /// Waits up to `timeout` with no window open, doing whatever the platform needs meanwhile and
    /// returning early when a command arrives.
    fn wait(&mut self, timeout: Duration);
}

/// `None` means this desktop has no tray host.
pub(crate) fn start(view: &TrayView) -> Option<Box<dyn Tray>> {
    #[cfg(target_os = "linux")]
    return linux::SniTray::start(view).map(|tray| Box::new(tray) as Box<dyn Tray>);
    #[cfg(windows)]
    return windows::Win32Tray::start(view).map(|tray| Box::new(tray) as Box<dyn Tray>);
    #[cfg(not(any(target_os = "linux", windows)))]
    {
        let _ = view;
        None
    }
}

#[cfg(windows)]
pub(crate) use windows::notice;

/// The menu text of `TrayCommand::OpenHarness`, which a click on the icon itself also is.
pub(crate) const OPEN_HARNESS: &str = "Open Harness";

/// The menu text of the agent action.
pub(crate) fn agent_action_label(agent_stopped: bool) -> &'static str {
    if agent_stopped { "Resume Agent" } else { "Stop Agent" }
}

/// The command behind that text.
pub(crate) fn agent_action(agent_stopped: bool) -> TrayCommand {
    if agent_stopped { TrayCommand::ResumeAgent } else { TrayCommand::StopAgent }
}

/// The menu text of the glow's switch.
pub(crate) fn glow_action_label(glow_off: bool) -> &'static str {
    if glow_off { "Turn On Screen Glow" } else { "Turn Off Screen Glow" }
}

/// The command behind that text.
pub(crate) fn glow_action(glow_off: bool) -> TrayCommand {
    if glow_off { TrayCommand::GlowOn } else { TrayCommand::GlowOff }
}

/// The menu text of `TrayCommand::DirectControlOff`.
pub(crate) const DIRECT_CONTROL_OFF: &str = "Turn Off Direct Control";
