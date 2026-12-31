//! Tray, Activity and Settings (spec section 3.3). The app crate owns all state and passes snapshots;
//! the UI owns no protocol, key or job logic and takes the main thread.
use std::sync::Arc;

mod icons;
mod setup;
mod shell;
mod toast;
mod tray;
mod windows;

pub use icons::{render_icon, render_logo};
pub use setup::{SetupEvent, SetupIntro, SetupOutcome, SetupSummary, run_setup_wizard};
#[cfg(windows)]
pub use toast::clear_notices;
pub use toast::{APP_ID, Notice, OPEN_SCHEME, Toaster, toaster};

/// Which notifications a person at this computer switched off. Without any choice all are shown.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(default)]
pub struct NotificationsOff {
    pub all: bool,
    pub needs_input: bool,
    pub completed: bool,
    pub failed: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TrayState {
    Idle,
    Working,
    Controlling,
    Stopped,
    Disconnected,
}

#[derive(Debug, Clone)]
pub struct ActivityEvent {
    pub at: String,
    pub agent: Option<String>,
    pub conversation: Option<String>,
    pub summary: String,
    /// `running`, `ok`, `error`, `cancelled` or `unknown`.
    pub status: String,
}

#[derive(Debug, Clone, Default)]
pub struct ActivitySnapshot {
    pub current: Vec<ActivityEvent>,
    pub recent: Vec<ActivityEvent>,
    /// Live output of running jobs: (label, last bytes as lossy text).
    pub outputs: Vec<(String, String)>,
}

#[derive(Debug, Clone, Default)]
pub struct SettingsSnapshot {
    pub computer_name: String,
    pub harness_url: String,
    pub instance_id: String,
    pub registration: String,
    pub connection: String,
    pub last_error: Option<String>,
    pub certificate_expiry: Option<String>,
    pub trust: String,
    pub start_at_sign_in: bool,
    pub desktop_readiness: String,
    pub version: String,
    pub update_state: String,
    /// The desktop waits for a permission a person can give, so Settings offers to ask for it.
    pub desktop_permission_required: bool,
    /// Whether direct control is on, or `None` on a desktop that does not need it.
    pub direct_control: Option<bool>,
    /// A person switched off the glow at the edges of a screen an agent uses.
    pub glow_off: bool,
    pub notifications_off: NotificationsOff,
    /// Why Harness opens in the browser and not in its own window, once that happened.
    pub window_problem: Option<String>,
}

/// What the tray shows beside its state. Read on every tick, with or without a window, so it is cheap.
#[derive(Debug, Clone, Default)]
pub struct TrayDetail {
    pub agent_stopped: bool,
    /// Agents can use the mouse and keyboard because a person switched direct control on.
    pub direct_control: bool,
    /// As in `SettingsSnapshot`.
    pub glow_off: bool,
    /// Why a disconnected companion is disconnected.
    pub reason: String,
}

/// What the UI asks of the app. All calls return quickly and the app does the work elsewhere, except
/// `import_registration`, which the UI runs on its own thread.
pub trait UiHost: Send + Sync {
    fn tray_state(&self) -> TrayState;
    fn tray_detail(&self) -> TrayDetail;
    fn activity(&self) -> ActivitySnapshot;
    fn settings(&self) -> SettingsSnapshot;
    fn stop_agent(&self);
    fn resume_agent(&self);
    fn exit(&self);
    fn retry_connection(&self);
    fn set_start_at_sign_in(&self, enabled: bool);
    /// Validates and applies a registration file; the result text is shown to the user. May wait on
    /// the network, to prove a new address before moving to it.
    fn import_registration(&self, path: &std::path::Path) -> Result<String, String>;
    /// Secret-free diagnostics text.
    fn diagnostics(&self) -> String;
    /// Shows Harness, in its own window or else the browser. `token` is the desktop's proof that a person asked.
    fn open_harness(&self, token: Option<String>);
    fn set_notifications_off(&self, off: NotificationsOff);
    /// True once the UI should close because the app is exiting.
    fn should_exit(&self) -> bool;
    /// True when something other than the tray asked to show Settings; clears the request.
    fn take_show_settings_request(&self) -> bool;
    /// A person asked in Settings for the desktop's permission dialog.
    fn request_desktop_permission(&self);
    /// A person switched direct control. Nothing else may turn it on.
    fn set_direct_control(&self, on: bool);
    /// A person switched the glow at the edges of a screen an agent uses.
    fn set_glow(&self, on: bool);
}

#[derive(Debug, thiserror::Error)]
pub enum UiError {
    #[error("{0}")]
    Unavailable(String),
}

/// Runs until `host.should_exit()`. Falls back to an always-visible window when no tray host exists.
pub fn run(host: Arc<dyn UiHost>) -> Result<(), UiError> {
    shell::run(host)
}
