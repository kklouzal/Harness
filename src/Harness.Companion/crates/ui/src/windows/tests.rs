//! The windows' contents, drawn headless by egui itself.
use super::*;
use crate::shell::SettingsForm;
use crate::ActivityEvent;
use std::sync::Mutex;

#[derive(Default)]
struct FakeHost {
    calls: Mutex<Vec<String>>,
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
    fn activity(&self) -> ActivitySnapshot {
        ActivitySnapshot::default()
    }
    fn settings(&self) -> SettingsSnapshot {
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
        agent_stopped: false,
        tooltip: String::new(),
        desktop_permission_required: true,
    };
    let host = FakeHost::default();
    let mut form = SettingsForm::default();
    let context = egui::Context::default();
    let (interactive, text) = inspect(&context, |ui| draw_settings(ui, &settings, &host, &mut form));
    for expected in ["dev-01", "https://harness.example", "instance-uuid", "Registered", "Connected", "server_untrusted", "2027-01-01", "Trust generation 3", "permission needed", "1.2.3", "idle", "Retry connection", "Grant desktop access", "Start at sign-in", "Browse", "Import", "Copy", "Export"] {
        assert!(text.contains(expected), "{expected:?} is missing from: {text}");
    }
    assert!(!interactive.is_empty());

    let ready = SettingsSnapshot { desktop_permission_required: false, ..settings };
    let context = egui::Context::default();
    let (_, text) = inspect(&context, |ui| draw_settings(ui, &ready, &host, &mut form));
    assert!(!text.contains("Grant desktop access"), "only offered while a permission is needed");
}

#[test]
fn the_fallback_window_offers_all_four_actions_and_the_status() {
    for (stopped, action) in [(false, "Stop Agent"), (true, "Resume Agent")] {
        let settings = SettingsSnapshot { agent_stopped: stopped, connection: "Connected".into(), computer_name: "dev-01".into(), ..Default::default() };
        let context = egui::Context::default();
        let state = if stopped { TrayState::Stopped } else { TrayState::Idle };
        let (interactive, text) = inspect(&context, |ui| {
            draw_fallback(ui, state, &settings);
        });
        assert_eq!(interactive.len(), 4, "{text}");
        for expected in ["Activity", "Settings", action, "Exit", "Connected", "dev-01", state_label(state)] {
            assert!(text.contains(expected), "{expected:?} is missing from: {text}");
        }
    }
}

#[test]
fn the_tooltip_gives_the_reason_only_when_disconnected() {
    let settings = SettingsSnapshot { tooltip: "server_unreachable".into(), ..Default::default() };
    assert_eq!(tooltip_text(TrayState::Disconnected, &settings), "Disconnected: server_unreachable");
    assert_eq!(tooltip_text(TrayState::Idle, &settings), state_label(TrayState::Idle));
}

#[test]
fn tray_commands_reach_the_host() {
    let host = std::sync::Arc::new(FakeHost::default());
    let mut shell = Shell::new(host.clone(), None);
    assert!(shell.open.fallback, "no tray means the always-visible window");
    shell.apply(TrayCommand::Activity, false);
    assert!(shell.open.activity);
    shell.apply(TrayCommand::Settings, false);
    assert!(shell.open.settings);
    shell.apply(TrayCommand::ToggleAgent, false);
    shell.apply(TrayCommand::ToggleAgent, true);
    shell.apply(TrayCommand::Exit, false);
    assert_eq!(*host.calls.lock().unwrap(), ["stop", "resume", "exit"]);
}
