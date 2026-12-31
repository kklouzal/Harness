//! Runs the real UI against a fake host, for looking at it: `ui_preview SECONDS [settings]`.
//! Touches nothing else, and exits after SECONDS. The tray state cycles through all five.
use harness_companion_ui::{ActivityEvent, ActivitySnapshot, NotificationsOff, SettingsSnapshot, TrayDetail, TrayState, UiHost, run};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Instant;

struct Preview {
    started: Instant,
    seconds: u64,
    settings_requested: AtomicBool,
    stopped: AtomicBool,
    exit: AtomicBool,
}

impl UiHost for Preview {
    fn tray_state(&self) -> TrayState {
        if self.stopped.load(Ordering::SeqCst) {
            return TrayState::Stopped;
        }
        match self.started.elapsed().as_secs() / 3 % 4 {
            0 => TrayState::Idle,
            1 => TrayState::Working,
            2 => TrayState::Controlling,
            _ => TrayState::Disconnected,
        }
    }
    fn tray_detail(&self) -> TrayDetail {
        TrayDetail { agent_stopped: self.stopped.load(Ordering::SeqCst), reason: "server_unreachable".into(), ..Default::default() }
    }
    fn activity(&self) -> ActivitySnapshot {
        let event = |at: &str, summary: &str, status: &str| ActivityEvent { at: at.into(), agent: Some("Claudia".into()), conversation: Some("Refactor the parser".into()), summary: summary.into(), status: status.into() };
        ActivitySnapshot {
            current: vec![event("2026-11-02T18:00:04Z", "cargo test in /srv/project", "running")],
            recent: vec![event("2026-11-02T17:59:50Z", "typed: fn main() {", "ok"), event("2026-11-02T17:59:41Z", "capture of rdp0", "ok"), event("2026-11-02T17:58:02Z", "file_create /srv/project/a.rs", "error")],
            outputs: vec![("cargo test".into(), "running 14 tests\ntest parses_input ... ok\ntest rejects_bad_input ... ok\n".into())],
        }
    }
    fn settings(&self) -> SettingsSnapshot {
        SettingsSnapshot {
            computer_name: "dev-01".into(),
            harness_url: "https://harness.example.org".into(),
            instance_id: "4f6c1d4e-7a55-4a4e-9a51-0d7a3a4b2c11".into(),
            registration: "Registered; device key in the system keystore".into(),
            connection: "Connected".into(),
            last_error: None,
            certificate_expiry: Some("2027-11-02T00:00:00Z".into()),
            trust: "Trust generation 3".into(),
            start_at_sign_in: true,
            desktop_readiness: "Desktop access needs approval: the first desktop use shows the system's permission dialog.".into(),
            version: "0.1.0".into(),
            update_state: "up to date".into(),
            desktop_permission_required: true,
            direct_control: Some(false),
            glow_off: false,
            notifications_off: NotificationsOff::default(),
            window_problem: None,
        }
    }
    fn stop_agent(&self) {
        self.stopped.store(true, Ordering::SeqCst);
    }
    fn resume_agent(&self) {
        self.stopped.store(false, Ordering::SeqCst);
    }
    fn exit(&self) {
        self.exit.store(true, Ordering::SeqCst);
    }
    fn retry_connection(&self) {}
    fn set_start_at_sign_in(&self, _: bool) {}
    fn import_registration(&self, path: &std::path::Path) -> Result<String, String> {
        Err(format!("{} is a preview, nothing is imported", path.display()))
    }
    fn diagnostics(&self) -> String {
        "preview diagnostics".into()
    }
    fn should_exit(&self) -> bool {
        self.exit.load(Ordering::SeqCst) || self.started.elapsed().as_secs() >= self.seconds
    }
    fn take_show_settings_request(&self) -> bool {
        self.settings_requested.swap(false, Ordering::SeqCst)
    }
    fn request_desktop_permission(&self) {}
    fn set_direct_control(&self, _: bool) {}
    fn set_glow(&self, _: bool) {}
    fn open_harness(&self, _: Option<String>) {}
    fn set_notifications_off(&self, _: NotificationsOff) {}
}

fn main() {
    let arguments: Vec<String> = std::env::args().skip(1).collect();
    let seconds = arguments.first().and_then(|value| value.parse().ok()).unwrap_or(30);
    let host = Preview {
        started: Instant::now(),
        seconds,
        settings_requested: AtomicBool::new(arguments.iter().any(|argument| argument == "settings")),
        stopped: AtomicBool::new(false),
        exit: AtomicBool::new(false),
    };
    if let Err(error) = run(Arc::new(host)) {
        eprintln!("{error}");
        std::process::exit(1);
    }
}
