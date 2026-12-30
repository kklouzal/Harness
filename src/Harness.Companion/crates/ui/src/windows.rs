//! Activity, Settings and the no-tray window, in egui. One native window is the root of an event loop
//! that ends when it closes; any other open window is an immediate viewport of it. When the root closes
//! while another stays open, the shell starts a new loop with that one as root.
use crate::icons::render_icon;
use crate::shell::{SettingsForm, Shell, TICK, state_label, tooltip_text};
use crate::tray::{DIRECT_CONTROL_OFF, OPEN_HARNESS, TrayCommand, agent_action, agent_action_label, glow_action, glow_action_label};
use crate::{ActivityEvent, ActivitySnapshot, NotificationsOff, SettingsSnapshot, TrayDetail, TrayState, UiHost};
use eframe::egui;
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::mpsc::channel;

const ACTIVITY_TITLE: &str = "Harness Companion Activity";
const SETTINGS_TITLE: &str = "Harness Companion Settings";
const FALLBACK_TITLE: &str = "Harness Companion";
/// Beside the switch, because no dialog of the desktop's says any of it.
const DIRECT_CONTROL_TEXT: &str = "This desktop never asks before a program uses the mouse and keyboard, so this switch is the only question you get. While it is on and you share your screen with Harness, agents can move the mouse, click, type and use the clipboard in every program on that screen. Turn it off here or beside Stop Agent whenever you like; that takes effect at once.";
/// Bytes of a job's output drawn, matching what Activity promises to keep.
const OUTPUT_LIMIT: usize = 64 * 1024;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Kind {
    Activity,
    Settings,
    Fallback,
}

impl Kind {
    fn title(self) -> &'static str {
        match self {
            Self::Activity => ACTIVITY_TITLE,
            Self::Settings => SETTINGS_TITLE,
            Self::Fallback => FALLBACK_TITLE,
        }
    }

    fn size(self) -> [f32; 2] {
        match self {
            Self::Activity => [720.0, 560.0],
            Self::Settings => [620.0, 620.0],
            Self::Fallback => [420.0, 240.0],
        }
    }

    fn viewport_id(self) -> egui::ViewportId {
        egui::ViewportId::from_hash_of(self.title())
    }

    fn builder(self) -> egui::ViewportBuilder {
        egui::ViewportBuilder::default().with_title(self.title()).with_app_id("harness-companion").with_inner_size(self.size()).with_icon(window_icon())
    }
}

pub(crate) fn window_icon() -> egui::IconData {
    egui::IconData { rgba: render_icon(TrayState::Idle, 64), width: 64, height: 64 }
}

/// What a finished file dialog was for.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum Picked {
    Import,
    Export(String),
}

fn root_of(shell: &Shell) -> Option<Kind> {
    if shell.open.fallback {
        Some(Kind::Fallback)
    } else if shell.open.settings {
        Some(Kind::Settings)
    } else if shell.open.activity {
        Some(Kind::Activity)
    } else {
        None
    }
}

/// Opens the wanted windows and returns when the root closes or the UI should end.
pub(crate) fn run_windows(shell: &mut Shell) -> Result<(), String> {
    let Some(root) = root_of(shell) else { return Ok(()) };
    run_root(root.title(), root.builder(), &mut WindowApp { shell, root, reopening: false })
}

/// One window until it closes, on OpenGL and then, where that is missing, on Direct3D.
pub(crate) fn run_root(title: &str, viewport: egui::ViewportBuilder, app: &mut dyn eframe::App) -> Result<(), String> {
    let mut run = |renderer: eframe::Renderer| {
        let options = eframe::NativeOptions { viewport: viewport.clone(), run_and_return: true, centered: true, renderer, ..Default::default() };
        eframe::run_native(title, options, Box::new(|_| Ok(Box::new(Borrowed(&mut *app)) as Box<dyn eframe::App + '_>))).map_err(|error| error.to_string())
    };
    let opengl = run(eframe::Renderer::Glow);
    #[cfg(windows)]
    if let Err(unavailable) = opengl {
        return run(eframe::Renderer::Wgpu).map_err(|error| format!("{unavailable}; and Direct3D: {error}"));
    }
    opengl
}

/// eframe owns the app it runs, and the caller's must outlive a failed renderer to try the next.
struct Borrowed<'a>(&'a mut dyn eframe::App);

impl eframe::App for Borrowed<'_> {
    fn logic(&mut self, ctx: &egui::Context, frame: &mut eframe::Frame) {
        self.0.logic(ctx, frame);
    }

    fn ui(&mut self, ui: &mut egui::Ui, frame: &mut eframe::Frame) {
        self.0.ui(ui, frame);
    }
}

struct WindowApp<'a> {
    shell: &'a mut Shell,
    root: Kind,
    /// The open windows are to be opened anew, by the next loop.
    reopening: bool,
}

impl eframe::App for WindowApp<'_> {
    fn logic(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        ctx.request_repaint_after(TICK);
        if self.shell.tick() {
            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
            return;
        }
        collect_picker(&mut self.shell.form);
        collect_import(&mut self.shell.form);
        // Only the root window's drawing shows the others, and it does not run while that one is minimized
        // or covered. Not every desktop lets a program bring a window back either, so a window asked for
        // then is opened anew, with the ones open beside it.
        let hidden = ctx.input(|input| input.viewport().visible()) == Some(false);
        for kind in [Kind::Settings, Kind::Activity] {
            if self.ending() || !take_focus(self.shell, kind) {
                continue;
            }
            if hidden {
                self.reopening = true;
            } else {
                let id = if kind == self.root { egui::ViewportId::ROOT } else { kind.viewport_id() };
                ctx.send_viewport_cmd_to(id, egui::ViewportCommand::Minimized(false));
                ctx.send_viewport_cmd_to(id, egui::ViewportCommand::Focus);
            }
        }
        if self.ending() {
            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
            return;
        }
        // Here rather than in `ui` for the same reason: a taskbar can close a window that is not drawn.
        if ctx.input(|input| input.viewport().close_requested()) {
            if self.root == Kind::Fallback {
                // With no tray this window is the only way to reach Stop and Exit, so it stays.
                ctx.send_viewport_cmd(egui::ViewportCommand::CancelClose);
            } else {
                self.set_open(self.root, false);
            }
        }
    }

    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        draw(ui, self.root, self.shell);
        for kind in [Kind::Settings, Kind::Activity] {
            if self.ending() || kind == self.root || !is_open(self.shell, kind) {
                continue;
            }
            let shell = &mut *self.shell;
            let closed = ctx.show_viewport_immediate(kind.viewport_id(), kind.builder(), |ui, _class| {
                draw(ui, kind, shell);
                ui.ctx().input(|input| input.viewport().close_requested())
            });
            if closed {
                self.set_open(kind, false);
            }
        }
    }
}

impl WindowApp<'_> {
    /// This loop is over, and the shell starts the next with the windows still open. The root is fixed for a
    /// loop, and a tray's return closes the window that stood in for it as its loss opens it. No person closed
    /// the root then, so it stays open.
    fn ending(&self) -> bool {
        self.reopening || root_of(self.shell) != Some(self.root)
    }

    fn set_open(&mut self, kind: Kind, open: bool) {
        match kind {
            Kind::Activity => self.shell.open.activity = open,
            Kind::Settings => self.shell.open.settings = open,
            Kind::Fallback => self.shell.open.fallback = open,
        }
    }
}

fn is_open(shell: &Shell, kind: Kind) -> bool {
    match kind {
        Kind::Activity => shell.open.activity,
        Kind::Settings => shell.open.settings,
        Kind::Fallback => shell.open.fallback,
    }
}

fn take_focus(shell: &mut Shell, kind: Kind) -> bool {
    match kind {
        Kind::Activity => std::mem::take(&mut shell.focus_activity),
        Kind::Settings => std::mem::take(&mut shell.focus_settings),
        Kind::Fallback => false,
    }
}

fn draw(ui: &mut egui::Ui, kind: Kind, shell: &mut Shell) {
    egui::CentralPanel::default().show(ui, |ui| match kind {
        Kind::Activity => {
            let state = shell.host.tray_state();
            let snapshot = shell.host.activity();
            draw_activity(ui, state, &snapshot);
        }
        Kind::Settings => {
            let settings = shell.host.settings();
            let host = shell.host.clone();
            draw_settings(ui, &settings, &host, &mut shell.form);
        }
        Kind::Fallback => {
            let state = shell.host.tray_state();
            let detail = shell.host.tray_detail();
            let settings = shell.host.settings();
            if let Some(command) = draw_fallback(ui, state, &detail, &settings) {
                shell.apply(command);
            }
        }
    });
}

/// Read-only by contract: nothing here but text and scrolling, because Stop Agent is the only
/// intervention. Labels are not selectable, so the text cannot become a control either.
pub(crate) fn draw_activity(ui: &mut egui::Ui, state: TrayState, snapshot: &ActivitySnapshot) {
    ui.style_mut().interaction.selectable_labels = false;
    ui.heading(state_label(state));
    ui.separator();
    egui::ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
        ui.strong("In progress");
        if snapshot.current.is_empty() {
            ui.label("Nothing is running.");
        }
        for event in &snapshot.current {
            event_line(ui, event);
        }
        for (label, output) in &snapshot.outputs {
            ui.add_space(8.0);
            ui.strong(format!("Output of {label}"));
            // Host data, bounded here too: a text layout costs far more than the bytes.
            let start = output.len().saturating_sub(OUTPUT_LIMIT);
            let start = (start..output.len()).find(|&index| output.is_char_boundary(index)).unwrap_or(output.len());
            ui.add(egui::Label::new(egui::RichText::new(&output[start..]).monospace()).wrap());
        }
        ui.add_space(8.0);
        ui.separator();
        ui.strong("Recent");
        if snapshot.recent.is_empty() {
            ui.label("No activity yet.");
        }
        for event in snapshot.recent.iter().rev() {
            event_line(ui, event);
        }
    });
}

fn event_line(ui: &mut egui::Ui, event: &ActivityEvent) {
    let who = match (&event.agent, &event.conversation) {
        (Some(agent), Some(conversation)) => format!("{agent} in {conversation}"),
        (Some(agent), None) => agent.clone(),
        (None, Some(conversation)) => conversation.clone(),
        (None, None) => String::new(),
    };
    let color = match event.status.as_str() {
        "ok" => egui::Color32::from_rgb(46, 160, 67),
        "error" => egui::Color32::from_rgb(207, 34, 46),
        "running" => egui::Color32::from_rgb(31, 111, 235),
        _ => ui.visuals().weak_text_color(),
    };
    ui.horizontal_wrapped(|ui| {
        ui.weak(&event.at);
        ui.colored_label(color, &event.status);
        if !who.is_empty() {
            ui.label(who);
        }
        ui.label(&event.summary);
    });
}

fn row(ui: &mut egui::Ui, name: &str, value: &str) {
    ui.label(name);
    ui.add(egui::Label::new(value).wrap());
    ui.end_row();
}

pub(crate) fn draw_settings(ui: &mut egui::Ui, settings: &SettingsSnapshot, host: &Arc<dyn UiHost>, form: &mut SettingsForm) {
    egui::ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
        egui::Grid::new("settings-values").num_columns(2).striped(true).min_col_width(150.0).show(ui, |ui| {
            row(ui, "Computer name", &settings.computer_name);
            row(ui, "Harness URL", &settings.harness_url);
            if let Some(problem) = &settings.window_problem {
                row(ui, "Harness window", problem);
            }
            row(ui, "Instance", &settings.instance_id);
            row(ui, "Registration", &settings.registration);
            row(ui, "Connection", &settings.connection);
            row(ui, "Last error", settings.last_error.as_deref().unwrap_or("None"));
            row(ui, "Certificate expires", settings.certificate_expiry.as_deref().unwrap_or("No certificate"));
            row(ui, "Trust", &settings.trust);
            row(ui, "Desktop", &settings.desktop_readiness);
            row(ui, "Version", &settings.version);
            row(ui, "Updates", &settings.update_state);
        });
        ui.add_space(8.0);
        ui.horizontal(|ui| {
            if ui.button("Retry connection").clicked() {
                host.retry_connection();
            }
            if settings.desktop_permission_required && ui.button("Grant desktop access").clicked() {
                host.request_desktop_permission();
            }
        });
        let mut start_at_sign_in = settings.start_at_sign_in;
        if ui.checkbox(&mut start_at_sign_in, "Start at sign-in").changed() {
            host.set_start_at_sign_in(start_at_sign_in);
        }
        let mut glow = !settings.glow_off;
        if ui.checkbox(&mut glow, "Show a glow at the edge of the screen while an agent uses it").changed() {
            host.set_glow(glow);
        }
        draw_notifications(ui, settings.notifications_off, host);
        if let Some(mut on) = settings.direct_control {
            ui.add_space(8.0);
            ui.separator();
            ui.strong("Direct control");
            ui.label(DIRECT_CONTROL_TEXT);
            if ui.checkbox(&mut on, "Let agents use the mouse and keyboard on this computer").changed() {
                host.set_direct_control(on);
            }
        }
        ui.add_space(8.0);
        ui.separator();
        ui.strong("Registration file");
        ui.horizontal(|ui| {
            ui.add(egui::TextEdit::singleline(&mut form.import_path).desired_width(320.0).hint_text("Path to the registration file"));
            if ui.add_enabled(form.picker.is_none(), egui::Button::new("Browse")).clicked() {
                open_file_dialog(form, Picked::Import);
            }
            if ui.add_enabled(!form.import_path.trim().is_empty() && form.import_pending.is_none(), egui::Button::new("Import")).clicked() {
                start_import(form, host);
            }
        });
        if form.import_pending.is_some() {
            ui.label("Checking the file. A new address is verified before anything changes.");
        }
        match &form.import_result {
            Some(Ok(message)) => {
                ui.colored_label(egui::Color32::from_rgb(46, 160, 67), message);
            }
            Some(Err(message)) => {
                ui.colored_label(egui::Color32::from_rgb(207, 34, 46), message);
            }
            None => {}
        }
        ui.add_space(8.0);
        ui.separator();
        ui.strong("Diagnostics");
        ui.label("These exclude keys, secrets, commands and screen content.");
        ui.horizontal(|ui| {
            if ui.button("Copy").clicked() {
                ui.ctx().copy_text(host.diagnostics());
                form.notice = Some("Diagnostics copied.".into());
            }
            if ui.add_enabled(form.picker.is_none(), egui::Button::new("Export")).clicked() {
                open_file_dialog(form, Picked::Export(host.diagnostics()));
            }
        });
        if let Some(notice) = &form.notice {
            ui.label(notice);
        }
    });
}

/// The kinds are those of Harness's own notification settings in a browser.
fn draw_notifications(ui: &mut egui::Ui, mut off: NotificationsOff, host: &Arc<dyn UiHost>) {
    ui.add_space(8.0);
    ui.separator();
    ui.strong("Notifications");
    let mut changed = false;
    let mut choice = |ui: &mut egui::Ui, off: &mut bool, label: &str| {
        let mut on = !*off;
        if ui.checkbox(&mut on, label).changed() {
            *off = !on;
            changed = true;
        }
    };
    choice(ui, &mut off.all, "Show notifications from Harness on this computer");
    if !off.all {
        ui.indent("notification-kinds", |ui| {
            choice(ui, &mut off.needs_input, "An agent needs your input or approval");
            choice(ui, &mut off.completed, "A turn is complete");
            choice(ui, &mut off.failed, "A turn failed or was cancelled");
        });
    }
    if changed {
        host.set_notifications_off(off);
    }
}

/// The tray's actions and the status, for a desktop with no tray, or none that shows its menu. Returns the action
/// chosen.
pub(crate) fn draw_fallback(ui: &mut egui::Ui, state: TrayState, detail: &TrayDetail, settings: &SettingsSnapshot) -> Option<TrayCommand> {
    ui.style_mut().interaction.selectable_labels = false;
    ui.heading(tooltip_text(state, detail));
    ui.label(format!("{} ({})", settings.connection, settings.computer_name));
    ui.weak("This desktop has no tray menu, so this window stays open. Use Exit to quit.");
    ui.add_space(8.0);
    let mut chosen = None;
    ui.horizontal_wrapped(|ui| {
        for (label, command, offered) in [
            (OPEN_HARNESS, TrayCommand::OpenHarness(None), true),
            ("Activity", TrayCommand::Activity, true),
            ("Settings", TrayCommand::Settings, true),
            (agent_action_label(detail.agent_stopped), agent_action(detail.agent_stopped), true),
            (DIRECT_CONTROL_OFF, TrayCommand::DirectControlOff, detail.direct_control),
            (glow_action_label(detail.glow_off), glow_action(detail.glow_off), true),
            ("Exit", TrayCommand::Exit, true),
        ] {
            if offered && ui.button(label).clicked() {
                chosen = Some(command);
            }
        }
    });
    chosen
}

/// Starts the import on its own thread: proving a new address can take as long as a connection attempt,
/// and the window and tray, with Stop Agent, keep running meanwhile.
pub(crate) fn start_import(form: &mut SettingsForm, host: &Arc<dyn UiHost>) {
    let path = PathBuf::from(form.import_path.trim());
    let host = host.clone();
    let (sender, receiver) = channel();
    form.import_result = None;
    let spawned = std::thread::Builder::new().name("import-registration".into()).spawn(move || {
        let _ = sender.send(host.import_registration(&path));
    });
    match spawned {
        Ok(_) => form.import_pending = Some(receiver),
        Err(error) => form.import_result = Some(Err(format!("The import could not start: {error}"))),
    }
}

pub(crate) fn collect_import(form: &mut SettingsForm) {
    let Some(receiver) = &form.import_pending else { return };
    match receiver.try_recv() {
        Ok(result) => {
            form.import_result = Some(result);
            form.import_pending = None;
        }
        Err(std::sync::mpsc::TryRecvError::Empty) => {}
        Err(std::sync::mpsc::TryRecvError::Disconnected) => {
            form.import_result = Some(Err("The import ended without an answer.".into()));
            form.import_pending = None;
        }
    }
}

/// Runs the native dialog on its own thread: it blocks, and the window and tray must keep running.
fn open_file_dialog(form: &mut SettingsForm, purpose: Picked) {
    let (sender, receiver) = channel::<Option<PathBuf>>();
    let is_import = purpose == Picked::Import;
    let spawned = std::thread::Builder::new().name("file-dialog".into()).spawn(move || {
        let dialog = rfd::FileDialog::new();
        let path = if is_import { dialog.set_title("Registration file").pick_file() } else { dialog.set_title("Export diagnostics").set_file_name("harness-companion-diagnostics.txt").save_file() };
        let _ = sender.send(path);
    });
    if spawned.is_ok() {
        form.picker = Some((purpose, receiver));
    } else {
        form.notice = Some("The file dialog could not open.".into());
    }
}

fn collect_picker(form: &mut SettingsForm) {
    let Some((purpose, receiver)) = &form.picker else { return };
    let Ok(path) = receiver.try_recv() else { return };
    let purpose = purpose.clone();
    form.picker = None;
    let Some(path) = path else { return };
    match purpose {
        Picked::Import => form.import_path = path.display().to_string(),
        Picked::Export(text) => {
            form.notice = Some(match std::fs::write(&path, text) {
                Ok(()) => format!("Diagnostics saved to {}.", path.display()),
                Err(error) => format!("Diagnostics could not be saved: {error}"),
            });
        }
    }
}

#[cfg(test)]
mod tests;
