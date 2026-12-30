//! The setup wizard: welcome, progress, then what to do next. The app crate does the installing on a
//! thread of its own and reports here, so this file holds no install logic.
use crate::windows::{run_root, window_icon};
use crate::{TrayState, UiError, render_icon};
use eframe::egui;
use std::sync::mpsc::{Receiver, Sender, TryRecvError, channel};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

/// How long each step stays on screen at least. The work is often faster than this, and a step that
/// cannot be read reassures no one. A step that takes longer, like a permission prompt, simply takes longer.
pub(crate) const MINIMUM_STEP: Duration = Duration::from_millis(700);
const REPAINT: Duration = Duration::from_millis(100);
const BUTTON_ROW: f32 = 28.0;
const SIZE: [f32; 2] = [600.0, 500.0];
const TITLE: &str = "Harness Companion Setup";

/// What the welcome page says about this install.
#[derive(Debug, Clone)]
pub struct SetupIntro {
    pub harness_url: String,
    pub computer_name: String,
    /// Fixing an existing install rather than adding this computer.
    pub repair: bool,
    /// This setup can only replace this computer's registration, and why: Next then waits for the person to tick the
    /// choice. None for a plain install or repair.
    pub replace: Option<String>,
    /// What the person may be asked for the one elevated step.
    pub permission_note: String,
    /// Where the running companion is reached after setup.
    pub tray_note: String,
    pub steps: Vec<String>,
}

/// What the finish page says.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct SetupSummary {
    /// Said plainly on the page, such as restarting browsers.
    pub notes: Vec<String>,
    /// Something is left to do before this computer can connect.
    pub attention: Option<String>,
}

#[derive(Debug, Clone)]
pub enum SetupEvent {
    /// This step, an index into `SetupIntro::steps`, has started.
    Step(usize),
    Finished(SetupSummary),
    Failed(String),
}

/// How the wizard ended, once its window has closed.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SetupOutcome {
    /// The person left from the welcome page. Nothing was changed.
    Cancelled,
    Finished,
    /// The window showed this failure, so the caller need not say it again.
    Failed,
    /// The window died after Next, so nobody has seen this result yet. The work did finish.
    Unseen { message: String, failed: bool },
}

type Start = Box<dyn FnOnce(Sender<SetupEvent>) + Send>;

#[derive(Debug, Clone, PartialEq, Eq)]
enum Page {
    Welcome,
    Installing,
    Finished(SetupSummary),
    Failed(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Action {
    None,
    Begin,
    Close,
}

pub(crate) struct Wizard {
    intro: SetupIntro,
    page: Page,
    events: Option<Receiver<SetupEvent>>,
    /// Events waiting for the current step's minimum time.
    waiting: std::collections::VecDeque<SetupEvent>,
    step: usize,
    step_since: Option<Instant>,
    /// The person ticked the replacement choice ([`SetupIntro::replace`]).
    replace_chosen: bool,
}

impl Wizard {
    pub(crate) fn new(intro: SetupIntro) -> Self {
        Self { intro, page: Page::Welcome, events: None, waiting: Default::default(), step: 0, step_since: None, replace_chosen: false }
    }

    /// The welcome page's main button may start: always, except a replacement nobody has chosen yet.
    fn may_begin(&self) -> bool {
        self.intro.replace.is_none() || self.replace_chosen
    }

    pub(crate) fn begin(&mut self, events: Receiver<SetupEvent>) {
        self.events = Some(events);
        self.page = Page::Installing;
    }

    /// Reads what the installer reported and moves on when the step on screen has had its time.
    pub(crate) fn poll(&mut self, now: Instant) {
        if let Some(events) = &self.events {
            loop {
                match events.try_recv() {
                    Ok(event) => self.waiting.push_back(event),
                    Err(TryRecvError::Empty) => break,
                    Err(TryRecvError::Disconnected) => {
                        // The thread could not start or ended without a result; say so rather than wait forever.
                        self.events = None;
                        if !self.waiting.iter().any(|event| matches!(event, SetupEvent::Finished(_) | SetupEvent::Failed(_))) {
                            self.waiting.push_back(SetupEvent::Failed("Setup stopped unexpectedly before it finished. Run this setup file again.".to_owned()));
                        }
                        break;
                    }
                }
            }
        }
        if self.page != Page::Installing {
            return;
        }
        while self.step_since.is_none_or(|since| now.duration_since(since) >= MINIMUM_STEP) {
            match self.waiting.pop_front() {
                None => return,
                Some(SetupEvent::Step(step)) => {
                    self.step = step;
                    self.step_since = Some(now);
                }
                Some(SetupEvent::Finished(summary)) => {
                    self.page = Page::Finished(summary);
                    return;
                }
                Some(SetupEvent::Failed(message)) => {
                    self.page = Page::Failed(message);
                    return;
                }
            }
        }
    }

    /// The window is gone and the work may not be: waits for it, and returns what nobody has seen.
    pub(crate) fn finish_unseen(&mut self) -> Option<(String, bool)> {
        if self.page != Page::Installing {
            return None;
        }
        let mut result = None;
        let pending: Vec<SetupEvent> = self.waiting.drain(..).collect();
        for event in pending.into_iter().chain(self.events.take().into_iter().flatten()) {
            if !matches!(event, SetupEvent::Step(_)) {
                result = Some(event);
            }
        }
        match result {
            Some(SetupEvent::Finished(summary)) => {
                let mut lines: Vec<String> = summary.attention.iter().cloned().collect();
                lines.extend(summary.notes.iter().cloned());
                if lines.is_empty() {
                    lines.push("Harness Companion is installed.".to_owned());
                }
                self.page = Page::Finished(summary);
                Some((lines.join(" "), false))
            }
            Some(SetupEvent::Failed(message)) => {
                self.page = Page::Failed(message.clone());
                Some((message, true))
            }
            _ => {
                let message = "Setup stopped unexpectedly before it finished. Run this setup file again.".to_owned();
                self.page = Page::Failed(message.clone());
                Some((message, true))
            }
        }
    }

    /// While files are being written the window stays, so no one closes it thinking that cancels.
    pub(crate) fn can_close(&self) -> bool {
        self.page != Page::Installing
    }

    pub(crate) fn outcome(&self) -> SetupOutcome {
        match self.page {
            Page::Welcome | Page::Installing => SetupOutcome::Cancelled,
            Page::Finished(_) => SetupOutcome::Finished,
            Page::Failed(_) => SetupOutcome::Failed,
        }
    }

    pub(crate) fn draw(&mut self, ui: &mut egui::Ui, icon: Option<&egui::TextureHandle>) -> Action {
        let mut action = Action::None;
        // The page's main button, for someone who just answered the permission prompt from the keyboard.
        if ui.input(|input| input.key_pressed(egui::Key::Enter)) {
            action = match self.page {
                Page::Welcome if self.may_begin() => Action::Begin,
                Page::Welcome => Action::None,
                Page::Installing => Action::None,
                Page::Finished(_) | Page::Failed(_) => Action::Close,
            };
        }
        egui::Panel::bottom("setup-buttons").resizable(false).show(ui, |ui| {
            ui.add_space(8.0);
            // A fixed height: a layout that takes all it is offered would grow the panel over the page.
            let row = egui::vec2(ui.available_width(), BUTTON_ROW);
            ui.allocate_ui_with_layout(row, egui::Layout::right_to_left(egui::Align::Center), |ui| match &self.page {
                Page::Welcome => {
                    let label = if self.intro.replace.is_some() { "Replace" } else if self.intro.repair { "Repair" } else { "Next" };
                    if ui.add_enabled(self.may_begin(), egui::Button::new(label)).clicked() {
                        action = Action::Begin;
                    }
                    if ui.button("Exit").clicked() {
                        action = Action::Close;
                    }
                }
                Page::Installing => {
                    ui.label(egui::RichText::new("Please wait...").weak());
                }
                Page::Finished(_) => {
                    if ui.button("Finish").clicked() {
                        action = Action::Close;
                    }
                }
                Page::Failed(_) => {
                    if ui.button("Close").clicked() {
                        action = Action::Close;
                    }
                }
            });
            ui.add_space(4.0);
        });
        egui::CentralPanel::default().show(ui, |ui| {
            egui::ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
                ui.add_space(8.0);
                header(ui, icon, self.heading());
                ui.add_space(12.0);
                match &self.page {
                    Page::Welcome => draw_welcome(ui, &self.intro, &mut self.replace_chosen),
                    Page::Installing => draw_progress(ui, &self.intro.steps, self.step),
                    Page::Finished(summary) => draw_finished(ui, &self.intro, summary),
                    Page::Failed(message) => draw_failed(ui, message),
                }
            });
        });
        action
    }

    fn heading(&self) -> &'static str {
        match (&self.page, self.intro.repair) {
            (Page::Welcome, _) if self.intro.replace.is_some() => "Replace this computer's registration?",
            (Page::Welcome, false) => "Welcome to Harness Companion",
            (Page::Welcome, true) => "Repair Harness Companion",
            (Page::Installing, _) => "Setting things up",
            (Page::Finished(summary), _) if summary.attention.is_some() => "Almost there",
            (Page::Finished(_), false) => "Congratulations!",
            (Page::Finished(_), true) => "All repaired",
            (Page::Failed(_), _) => "Setup could not finish",
        }
    }
}

fn header(ui: &mut egui::Ui, icon: Option<&egui::TextureHandle>, title: &str) {
    ui.horizontal(|ui| {
        if let Some(icon) = icon {
            ui.add(egui::Image::new(icon).fit_to_exact_size(egui::vec2(40.0, 40.0)));
            ui.add_space(6.0);
        }
        ui.heading(title);
    });
}

fn fact(ui: &mut egui::Ui, name: &str, value: &str) {
    ui.horizontal_wrapped(|ui| {
        ui.label(egui::RichText::new(name).strong());
        ui.label(value);
    });
}

fn draw_welcome(ui: &mut egui::Ui, intro: &SetupIntro, replace_chosen: &mut bool) {
    if let Some(offer) = &intro.replace {
        ui.colored_label(ui.visuals().warn_fg_color, offer);
        ui.add_space(8.0);
        // Nothing preselected: a setup file someone else sent, or an old one opened again, changes nothing by itself.
        ui.checkbox(replace_chosen, "Replace this computer's registration with the Harness below");
        ui.add_space(4.0);
        ui.label("Only do this with a setup file you just downloaded yourself from the Add device page.");
    } else if intro.repair {
        ui.label("This puts Harness Companion back in working order on this computer. Your registration with Harness stays as it is.");
    } else {
        ui.label("Harness Companion connects this computer to your Harness server, so your agents can work here as well as on the server.");
    }
    ui.add_space(10.0);
    fact(ui, "Harness:", &intro.harness_url);
    fact(ui, "This computer:", &intro.computer_name);
    ui.add_space(10.0);
    ui.label(egui::RichText::new("What it can do").strong());
    ui.label("Anyone signed in to your Harness account can have an agent run commands, change files, and see and control the desktop here, as your user account. You can stop the agent or exit at any time from its tray icon.");
    ui.add_space(10.0);
    ui.label(egui::RichText::new("What setup will do").strong());
    ui.label(format!("It installs the program for your user account and adds the Harness root certificate for everyone on this computer, so it and your browsers trust your server. A root certificate can vouch for any website, so only do this for a Harness you trust. {}", intro.permission_note));
}

fn draw_progress(ui: &mut egui::Ui, steps: &[String], current: usize) {
    let fraction = if steps.is_empty() { 0.0 } else { (current + 1) as f32 / (steps.len() + 1) as f32 };
    ui.add(egui::ProgressBar::new(fraction).animate(true));
    ui.add_space(12.0);
    for (index, step) in steps.iter().enumerate() {
        let (state, text) = if index < current {
            (StepState::Done, egui::RichText::new(step))
        } else if index == current {
            (StepState::Current, egui::RichText::new(step).strong())
        } else {
            (StepState::Waiting, egui::RichText::new(step).weak())
        };
        ui.horizontal_top(|ui| {
            step_mark(ui, state);
            ui.add(egui::Label::new(text).wrap());
        });
    }
}

#[derive(Clone, Copy)]
enum StepState {
    Done,
    Current,
    Waiting,
}

/// Drawn rather than typed, because the bundled fonts have no check mark.
fn step_mark(ui: &mut egui::Ui, state: StepState) {
    const MARK: f32 = 16.0;
    if matches!(state, StepState::Current) {
        ui.add(egui::Spinner::new().size(MARK));
        return;
    }
    let (rect, _) = ui.allocate_exact_size(egui::vec2(MARK, MARK), egui::Sense::hover());
    let painter = ui.painter();
    let center = rect.center();
    if matches!(state, StepState::Done) {
        let green = egui::Color32::from_rgb(46, 160, 67);
        painter.circle_filled(center, MARK / 2.0, green);
        let stroke = egui::Stroke::new(2.0, egui::Color32::WHITE);
        painter.line_segment([center + egui::vec2(-3.5, 0.0), center + egui::vec2(-1.0, 3.0)], stroke);
        painter.line_segment([center + egui::vec2(-1.0, 3.0), center + egui::vec2(4.0, -3.0)], stroke);
    } else {
        painter.circle_stroke(center, MARK / 2.0 - 1.0, ui.visuals().widgets.noninteractive.bg_stroke);
    }
}

fn draw_finished(ui: &mut egui::Ui, intro: &SetupIntro, summary: &SetupSummary) {
    if let Some(attention) = &summary.attention {
        ui.label("Harness Companion is installed, but one thing is left before this computer can connect.");
        ui.add_space(8.0);
        ui.colored_label(ui.visuals().warn_fg_color, attention);
    } else {
        ui.label("Harness Companion is installed and starting up.");
        ui.add_space(8.0);
        ui.label(format!("Open the Devices page in Harness to see this computer come online, usually within a minute: {}", intro.harness_url));
    }
    ui.add_space(8.0);
    ui.label(&intro.tray_note);
    for note in &summary.notes {
        ui.add_space(8.0);
        ui.label(note);
    }
}

fn draw_failed(ui: &mut egui::Ui, message: &str) {
    ui.label("Here is what went wrong:");
    ui.add_space(8.0);
    ui.colored_label(ui.visuals().warn_fg_color, message);
}

struct WizardApp {
    wizard: Wizard,
    /// The page last drawn was the progress page, so the next one should come to the front.
    was_installing: bool,
    start: Option<Start>,
    worker: Option<JoinHandle<()>>,
    icon: Option<egui::TextureHandle>,
}

impl WizardApp {
    fn begin(&mut self) {
        let Some(start) = self.start.take() else { return };
        let (sender, receiver) = channel();
        self.wizard.begin(receiver);
        match std::thread::Builder::new().name("setup".into()).spawn(move || start(sender)) {
            Ok(worker) => self.worker = Some(worker),
            // The closure and its sender are gone with the failed spawn, so `poll` reports this.
            Err(error) => eprintln!("harness-companion: setup could not start: {error}"),
        }
    }
}

impl eframe::App for WizardApp {
    fn logic(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        self.wizard.poll(Instant::now());
        let installing = self.wizard.page == Page::Installing;
        if installing {
            ctx.request_repaint_after(REPAINT);
        } else if self.was_installing {
            // The permission prompt took the foreground, and the result is what the person is waiting for.
            ctx.send_viewport_cmd(egui::ViewportCommand::Minimized(false));
            ctx.send_viewport_cmd(egui::ViewportCommand::Focus);
        }
        self.was_installing = installing;
        // Here rather than in `ui`, which does not run while the window is minimized or hidden, and the
        // taskbar can still close it then.
        if ctx.input(|input| input.viewport().close_requested()) && !self.wizard.can_close() {
            ctx.send_viewport_cmd(egui::ViewportCommand::CancelClose);
        }
        if self.icon.is_none() {
            const ICON: usize = 96;
            let image = egui::ColorImage::from_rgba_unmultiplied([ICON, ICON], &render_icon(TrayState::Idle, ICON as u32));
            self.icon = Some(ctx.load_texture("setup-icon", image, egui::TextureOptions::LINEAR));
        }
    }

    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        let icon = self.icon.clone();
        match self.wizard.draw(ui, icon.as_ref()) {
            Action::None => {}
            Action::Begin => self.begin(),
            Action::Close => ctx.send_viewport_cmd(egui::ViewportCommand::Close),
        }
    }
}

/// Shows the wizard until a person closes it. `start` runs on its own thread after Next. An error means
/// no window could open and `start` never ran, so the caller can still install without one.
pub fn run_setup_wizard(intro: SetupIntro, start: impl FnOnce(Sender<SetupEvent>) + Send + 'static) -> Result<SetupOutcome, UiError> {
    let mut app = WizardApp { wizard: Wizard::new(intro), was_installing: false, start: Some(Box::new(start)), worker: None, icon: None };
    let builder = egui::ViewportBuilder::default().with_title(TITLE).with_app_id("harness-companion").with_inner_size(SIZE).with_resizable(false).with_icon(window_icon());
    let shown = run_root(TITLE, builder, &mut app);
    if let Err(error) = shown {
        if app.start.is_some() {
            return Err(UiError::Unavailable(error));
        }
        eprintln!("harness-companion: the setup window closed early: {error}");
    }
    let unseen = app.wizard.finish_unseen();
    if let Some(worker) = app.worker.take() {
        let _ = worker.join();
    }
    Ok(match unseen {
        Some((message, failed)) => SetupOutcome::Unseen { message, failed },
        None => app.wizard.outcome(),
    })
}

#[cfg(test)]
#[path = "setup/tests.rs"]
mod tests;
