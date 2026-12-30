//! The windows' contents, drawn headless by egui itself.
use super::*;
use crate::shell::{SettingsForm, Shell, TICK};
use crate::tray::{Tray, TrayView};
use crate::ActivityEvent;
use std::sync::Mutex;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::{Duration, Instant};

#[derive(Default)]
struct FakeHost {
    calls: Mutex<Vec<String>>,
    settings_reads: AtomicUsize,
    /// When set, an import waits here, as one proving an unreachable address does.
    import_gate: Mutex<Option<std::sync::mpsc::Receiver<()>>>,
}

impl FakeHost {
    fn record(&self, call: &str) {
        self.calls.lock().unwrap().push(call.to_owned());
    }
}

impl UiHost for FakeHost {
    fn tray_state(&self) -> TrayState {
        TrayState::Idle
    }
    fn tray_detail(&self) -> TrayDetail {
        TrayDetail::default()
    }
    fn activity(&self) -> ActivitySnapshot {
        ActivitySnapshot::default()
    }
    fn settings(&self) -> SettingsSnapshot {
        self.settings_reads.fetch_add(1, Ordering::SeqCst);
        SettingsSnapshot::default()
    }
    fn stop_agent(&self) {
        self.record("stop");
    }
    fn resume_agent(&self) {
        self.record("resume");
    }
    fn exit(&self) {
        self.record("exit");
    }
    fn retry_connection(&self) {
        self.record("retry");
    }
    fn set_start_at_sign_in(&self, enabled: bool) {
        self.record(&format!("sign-in {enabled}"));
    }
    fn import_registration(&self, path: &std::path::Path) -> Result<String, String> {
        if let Some(gate) = self.import_gate.lock().unwrap().take() {
            let _ = gate.recv();
        }
        self.record(&format!("import {}", path.display()));
        Err("that file is not a registration".into())
    }
    fn diagnostics(&self) -> String {
        "secret-free".into()
    }
    fn should_exit(&self) -> bool {
        false
    }
    fn take_show_settings_request(&self) -> bool {
        false
    }
    fn request_desktop_permission(&self) {
        self.record("permission");
    }
    fn set_direct_control(&self, on: bool) {
        self.record(&format!("direct control {on}"));
    }
    fn set_glow(&self, on: bool) {
        self.record(&format!("glow {on}"));
    }
    fn open_harness(&self, token: Option<String>) {
        self.record(&format!("open {token:?}"));
    }
    fn set_notifications_off(&self, off: NotificationsOff) {
        self.record(&format!("{off:?}"));
    }
}

fn screen() -> egui::RawInput {
    egui::RawInput { screen_rect: Some(egui::Rect::from_min_size(egui::Pos2::ZERO, egui::vec2(900.0, 900.0))), max_texture_side: Some(4096), ..Default::default() }
}

/// Runs `draw` and returns every widget that reacts to a click or a drag, and all the text shown.
fn inspect(context: &egui::Context, mut draw: impl FnMut(&mut egui::Ui)) -> (Vec<egui::WidgetRect>, String) {
    // Twice: some widgets settle their layout on the second pass.
    context.run_ui(screen(), &mut draw).textures_delta.clear();
    let mut output = context.run_ui(screen(), &mut draw);
    output.textures_delta.clear();
    let mut text = String::new();
    for shape in output.shapes {
        collect_text(&shape.shape, &mut text);
    }
    let mut interactive = Vec::new();
    context.viewport(|viewport| {
        for (_, widgets) in viewport.prev_pass.widgets.layers() {
            interactive.extend(widgets.iter().filter(|widget| widget.sense.senses_click() && widget.enabled).copied());
        }
    });
    (interactive, text)
}

fn collect_text(shape: &egui::Shape, into: &mut String) {
    match shape {
        egui::Shape::Text(text) => {
            into.push_str(text.galley.text());
            into.push('\n');
        }
        egui::Shape::Vec(shapes) => shapes.iter().for_each(|shape| collect_text(shape, into)),
        _ => {}
    }
}

fn event(summary: &str, status: &str) -> ActivityEvent {
    ActivityEvent { at: "2026-11-02T18:00:00Z".into(), agent: Some("Claudia".into()), conversation: Some("Build".into()), summary: summary.into(), status: status.into() }
}

#[test]
fn activity_shows_the_work_and_has_no_controls() {
    let snapshot = ActivitySnapshot {
        current: vec![event("cargo build in /srv/project", "running")],
        recent: vec![event("typed 12 characters", "ok"), event("capture", "error")],
        outputs: vec![("cargo build".into(), "Compiling harness\n".into())],
    };
    let context = egui::Context::default();
    let (interactive, text) = inspect(&context, |ui| draw_activity(ui, TrayState::Working, &snapshot));
    assert!(interactive.is_empty(), "Activity must have no controls: {interactive:?}");
    for expected in ["Working", "Claudia in Build", "cargo build in /srv/project", "Output of cargo build", "Compiling harness", "typed 12 characters", "capture"] {
        assert!(text.contains(expected), "{expected:?} is missing from: {text}");
    }
}

#[test]
fn activity_bounds_output_on_a_character_boundary() {
    let output = "é".repeat(OUTPUT_LIMIT);
    let snapshot = ActivitySnapshot { outputs: vec![("job".into(), output)], ..Default::default() };
    let context = egui::Context::default();
    let (_, text) = inspect(&context, |ui| draw_activity(ui, TrayState::Working, &snapshot));
    assert!(text.contains("Output of job"));
    let shown = text.chars().filter(|&character| character == 'é').count();
    assert!(shown * 2 <= OUTPUT_LIMIT, "{shown}");
}

#[test]
fn settings_shows_every_field_the_specification_lists() {
    let settings = SettingsSnapshot {
        computer_name: "dev-01".into(),
        harness_url: "https://harness.example".into(),
        instance_id: "instance-uuid".into(),
        registration: "Registered".into(),
        connection: "Connected".into(),
        last_error: Some("server_untrusted".into()),
        certificate_expiry: Some("2027-01-01".into()),
        trust: "Trust generation 3".into(),
        start_at_sign_in: true,
        desktop_readiness: "permission needed".into(),
        version: "1.2.3".into(),
        update_state: "idle".into(),
        desktop_permission_required: true,
        direct_control: Some(false),
        glow_off: false,
        notifications_off: NotificationsOff::default(),
        window_problem: Some("Harness opens in your browser instead.".into()),
    };
    let host: Arc<dyn UiHost> = Arc::new(FakeHost::default());
    let mut form = SettingsForm::default();
    let context = egui::Context::default();
    let (interactive, text) = inspect(&context, |ui| draw_settings(ui, &settings, &host, &mut form));
    for expected in ["dev-01", "https://harness.example", "instance-uuid", "Registered", "Connected", "server_untrusted", "2027-01-01", "Trust generation 3", "permission needed", "1.2.3", "idle", "Retry connection", "Grant desktop access", "Start at sign-in", "Show a glow at the edge of the screen while an agent uses it", "Harness window", "Harness opens in your browser instead.", "Show notifications from Harness on this computer", "An agent needs your input or approval", "A turn is complete", "A turn failed or was cancelled", "Direct control", "Let agents use the mouse and keyboard", "Browse", "Import", "Copy", "Export"] {
        assert!(text.contains(expected), "{expected:?} is missing from: {text}");
    }
    assert!(!interactive.is_empty());

    let ready = SettingsSnapshot { desktop_permission_required: false, direct_control: None, window_problem: None, ..settings };
    let context = egui::Context::default();
    let (_, text) = inspect(&context, |ui| draw_settings(ui, &ready, &host, &mut form));
    assert!(!text.contains("Grant desktop access"), "only offered while a permission is needed");
    assert!(!text.contains("Direct control"), "only on a desktop that needs it");
    assert!(!text.contains("Harness window"), "only when it has something to say");
}

/// Draws the notification switches and clicks the one at `index`.
fn click_notification(index: usize, off: NotificationsOff) -> Vec<String> {
    let fake = Arc::new(FakeHost::default());
    let host: Arc<dyn UiHost> = fake.clone();
    let context = egui::Context::default();
    let mut draw = |ui: &mut egui::Ui| draw_notifications(ui, off, &host);
    let (mut switches, _) = inspect(&context, &mut draw);
    // The heading can be selected with a drag; a checkbox only clicked.
    switches.retain(|widget| !widget.sense.senses_drag());
    switches.sort_by(|a, b| a.rect.top().total_cmp(&b.rect.top()));
    let Some(switch) = switches.get(index) else { return vec!["disabled".into()] };
    let pos = switch.rect.center();
    for pressed in [true, false] {
        let button = egui::Event::PointerButton { pos, button: egui::PointerButton::Primary, pressed, modifiers: egui::Modifiers::NONE };
        let input = egui::RawInput { events: vec![egui::Event::PointerMoved(pos), button], ..screen() };
        context.run_ui(input, &mut draw).textures_delta.clear();
    }
    fake.calls.lock().unwrap().clone()
}

#[test]
fn each_notification_switch_changes_only_its_own_kind() {
    let on = NotificationsOff::default();
    for (index, wanted) in [NotificationsOff { all: true, ..on }, NotificationsOff { needs_input: true, ..on }, NotificationsOff { completed: true, ..on }, NotificationsOff { failed: true, ..on }].into_iter().enumerate() {
        assert_eq!(click_notification(index, on), [format!("{wanted:?}")]);
        assert_eq!(click_notification(0, NotificationsOff { all: true, ..wanted }), [format!("{:?}", NotificationsOff { all: false, ..wanted })], "the kinds chosen before come back");
    }
    assert_eq!(click_notification(1, NotificationsOff { all: true, ..on }), ["disabled"], "with everything off there is no kind to choose");
}

#[test]
fn the_fallback_window_offers_all_six_actions_and_the_status() {
    for (stopped, action, glow) in [(false, "Stop Agent", "Turn Off Screen Glow"), (true, "Resume Agent", "Turn On Screen Glow")] {
        let settings = SettingsSnapshot { connection: "Connected".into(), computer_name: "dev-01".into(), ..Default::default() };
        let detail = TrayDetail { agent_stopped: stopped, glow_off: stopped, ..Default::default() };
        let context = egui::Context::default();
        let state = if stopped { TrayState::Stopped } else { TrayState::Idle };
        let (interactive, text) = inspect(&context, |ui| {
            draw_fallback(ui, state, &detail, &settings);
        });
        assert_eq!(interactive.len(), 6, "{text}");
        for expected in ["Open Harness", "Activity", "Settings", action, glow, "Exit", "Connected", "dev-01", state_label(state)] {
            assert!(text.contains(expected), "{expected:?} is missing from: {text}");
        }
    }
}

#[test]
fn direct_control_can_be_turned_off_wherever_it_is_on() {
    let detail = TrayDetail { direct_control: true, ..Default::default() };
    let context = egui::Context::default();
    let (interactive, text) = inspect(&context, |ui| {
        draw_fallback(ui, TrayState::Idle, &detail, &SettingsSnapshot::default());
    });
    assert_eq!(interactive.len(), 7, "{text}");
    assert!(text.contains(DIRECT_CONTROL_OFF));
    let host = Arc::new(FakeHost::default());
    Shell::new(host.clone(), None).apply(TrayCommand::DirectControlOff);
    assert_eq!(*host.calls.lock().unwrap(), ["direct control false"]);
}

#[test]
fn the_tooltip_gives_the_reason_only_when_disconnected() {
    let detail = TrayDetail { reason: "server_unreachable".into(), ..Default::default() };
    assert_eq!(tooltip_text(TrayState::Disconnected, &detail), "Disconnected: server_unreachable");
    assert_eq!(tooltip_text(TrayState::Idle, &detail), state_label(TrayState::Idle));
}

#[test]
fn tray_commands_reach_the_host() {
    let host = std::sync::Arc::new(FakeHost::default());
    let mut shell = Shell::new(host.clone(), None);
    assert!(shell.open.fallback, "no tray means the always-visible window");
    shell.apply(TrayCommand::Activity);
    assert!(shell.open.activity);
    shell.apply(TrayCommand::Settings);
    assert!(shell.open.settings);
    shell.apply(TrayCommand::StopAgent);
    shell.apply(TrayCommand::ResumeAgent);
    shell.apply(TrayCommand::OpenHarness(Some("token".into())));
    shell.apply(TrayCommand::Exit);
    assert_eq!(*host.calls.lock().unwrap(), ["stop", "resume", "open Some(\"token\")", "exit"]);
}

/// A tray that hands over a click on Stop Agent, drawn before the state changed.
#[derive(Default)]
struct ClickedTray {
    clicks: Vec<TrayCommand>,
    shown: Option<TrayView>,
}

impl Tray for ClickedTray {
    fn update(&mut self, view: &TrayView) {
        self.shown = Some(view.clone());
    }
    fn take_commands(&mut self) -> Vec<TrayCommand> {
        std::mem::take(&mut self.clicks)
    }
    fn is_hosted(&self) -> bool {
        true
    }
    fn wait(&mut self, _: Duration) {}
}

#[test]
fn a_second_click_on_a_stale_stop_item_never_resumes() {
    let host = Arc::new(FakeHost::default());
    let tray = ClickedTray { clicks: vec![TrayCommand::StopAgent, TrayCommand::StopAgent], shown: None };
    let mut shell = Shell::new(host.clone(), Some(Box::new(tray)));
    assert!(!shell.tick());
    assert_eq!(*host.calls.lock().unwrap(), ["stop", "stop"]);
}

/// The tray runs for as long as the companion does, and Settings reads files and asks the desktop.
#[test]
fn keeping_the_tray_current_reads_no_settings() {
    let host = Arc::new(FakeHost::default());
    let mut shell = Shell::new(host.clone(), Some(Box::new(ClickedTray::default())));
    for _ in 0..8 {
        assert!(!shell.tick());
    }
    assert_eq!(host.settings_reads.load(Ordering::SeqCst), 0);
}

#[test]
fn an_import_waiting_on_the_network_leaves_the_window_running() {
    let (release, gate) = std::sync::mpsc::channel();
    let fake = Arc::new(FakeHost::default());
    *fake.import_gate.lock().unwrap() = Some(gate);
    let host: Arc<dyn UiHost> = fake.clone();
    let mut form = SettingsForm { import_path: "/tmp/registration.json".into(), ..Default::default() };

    let started = Instant::now();
    start_import(&mut form, &host);
    collect_import(&mut form);
    assert!(started.elapsed() < TICK, "the window waited for the import");
    assert!(form.import_pending.is_some());
    assert!(form.import_result.is_none());
    let context = egui::Context::default();
    let (_, text) = inspect(&context, |ui| draw_settings(ui, &SettingsSnapshot::default(), &host, &mut form));
    assert!(text.contains("Checking the file"), "{text}");

    release.send(()).unwrap();
    let deadline = Instant::now() + Duration::from_secs(10);
    while form.import_pending.is_some() {
        assert!(Instant::now() < deadline);
        collect_import(&mut form);
        std::thread::sleep(Duration::from_millis(5));
    }
    assert_eq!(form.import_result, Some(Err("that file is not a registration".to_string())));
    assert_eq!(*fake.calls.lock().unwrap(), ["import /tmp/registration.json"]);
}
