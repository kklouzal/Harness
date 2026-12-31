//! The main-thread loop: follows the host, keeps the tray current and opens windows on demand. With no
//! window open nothing is rendered and no GPU context exists, so an idle companion costs almost nothing.
use crate::tray::{self, Tray, TrayCommand, TrayView};
use crate::windows::{self, Picked};
use crate::{TrayDetail, TrayState, UiError, UiHost};
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::Receiver;
use std::time::Duration;

/// How often the host is read while a person may be looking.
pub(crate) const TICK: Duration = Duration::from_millis(250);
/// After the host finishes exiting, how long a stalled window may keep the process alive. A compositor
/// can stop redrawing a minimized window, and then nothing in the window's own loop runs.
const EXIT_GRACE: Duration = Duration::from_secs(3);

pub(crate) fn state_label(state: TrayState) -> &'static str {
    match state {
        TrayState::Idle => "Idle: connected, no agent work",
        TrayState::Working => "Working: running a command or file operation",
        TrayState::Controlling => "Controlling: an agent is using the desktop",
        TrayState::Stopped => "Stopped: you stopped the agent",
        TrayState::Disconnected => "Disconnected",
    }
}

/// The tooltip: the state's meaning, and for a disconnected companion the host's reason.
pub(crate) fn tooltip_text(state: TrayState, detail: &TrayDetail) -> String {
    match state {
        TrayState::Disconnected if !detail.reason.is_empty() => format!("Disconnected: {}", detail.reason),
        state => state_label(state).to_owned(),
    }
}

/// Reads only what the tray needs. This runs four times a second for as long as the companion does, so
/// it must not reach what `UiHost::settings` reads: files, the registry and the desktop's own checks.
fn tray_view(host: &dyn UiHost) -> TrayView {
    let detail = host.tray_detail();
    let state = host.tray_state();
    TrayView { state, tooltip: tooltip_text(state, &detail), agent_stopped: detail.agent_stopped, direct_control: detail.direct_control, glow_off: detail.glow_off }
}

/// Which windows a person has open. `fallback` is the always-visible one for a desktop with no tray.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub(crate) struct OpenWindows {
    pub activity: bool,
    pub settings: bool,
    pub fallback: bool,
}

/// State the windows edit; lives in the shell so it survives a window closing.
#[derive(Default)]
pub(crate) struct SettingsForm {
    pub import_path: String,
    pub import_result: Option<Result<String, String>>,
    /// An import in progress. It can wait on the network, and Stop Agent must not wait with it.
    pub import_pending: Option<Receiver<Result<String, String>>>,
    pub notice: Option<String>,
    pub picker: Option<(Picked, Receiver<Option<PathBuf>>)>,
}

pub(crate) struct Shell {
    pub host: Arc<dyn UiHost>,
    pub tray: Option<Box<dyn Tray>>,
    pub open: OpenWindows,
    pub form: SettingsForm,
    /// Set by a command that should bring an open window forward.
    pub focus_activity: bool,
    pub focus_settings: bool,
}

impl Shell {
    pub fn new(host: Arc<dyn UiHost>, tray: Option<Box<dyn Tray>>) -> Self {
        let open = OpenWindows { fallback: tray.is_none(), ..OpenWindows::default() };
        Self { host, tray, open, form: SettingsForm::default(), focus_activity: false, focus_settings: false }
    }

    /// One pass over everything that can change. Returns true once the UI should end.
    pub fn tick(&mut self) -> bool {
        if self.host.should_exit() {
            return true;
        }
        if self.host.take_show_settings_request() {
            self.open.settings = true;
            self.focus_settings = true;
        }
        // Commands first: reading the state can wait on a lock a desktop call holds, and Stop must not.
        let commands = self.tray.as_mut().map(|tray| tray.take_commands()).unwrap_or_default();
        for command in commands {
            self.apply(command);
        }
        let view = tray_view(&*self.host);
        if let Some(tray) = &mut self.tray {
            tray.update(&view);
            // Without a host the icon reaches no one, so the window takes over until one returns.
            self.open.fallback = !tray.is_hosted();
        }
        false
    }

    pub fn apply(&mut self, command: TrayCommand) {
        match command {
            TrayCommand::OpenHarness(token) => self.host.open_harness(token),
            TrayCommand::Activity => {
                self.open.activity = true;
                self.focus_activity = true;
            }
            TrayCommand::Settings => {
                self.open.settings = true;
                self.focus_settings = true;
            }
            TrayCommand::StopAgent => self.host.stop_agent(),
            TrayCommand::ResumeAgent => self.host.resume_agent(),
            TrayCommand::DirectControlOff => self.host.set_direct_control(false),
            TrayCommand::GlowOff => self.host.set_glow(false),
            TrayCommand::GlowOn => self.host.set_glow(true),
            TrayCommand::Exit => self.host.exit(),
        }
    }

    fn any_window(&self) -> bool {
        self.open.activity || self.open.settings || self.open.fallback
    }

    fn wait(&mut self) {
        match &mut self.tray {
            Some(tray) => tray.wait(TICK),
            None => std::thread::sleep(TICK),
        }
    }
}

pub(crate) fn run(host: Arc<dyn UiHost>) -> Result<(), UiError> {
    let mut shell = Shell::new(host.clone(), tray::start(&tray_view(&*host)));
    let _watchdog = ExitWatchdog::start(host);
    loop {
        if shell.tick() {
            return Ok(());
        }
        if !shell.any_window() {
            shell.wait();
            continue;
        }
        match windows::run_windows(&mut shell) {
            Ok(()) => {}
            // A tray can still reach Stop and Exit, so a window that cannot open is not fatal with
            // one; without one the process would be uncontrollable, and the host must hear that.
            Err(error) if shell.tray.as_ref().is_some_and(|tray| tray.is_hosted()) => {
                eprintln!("harness-companion: a window could not open: {error}");
                #[cfg(windows)]
                tray::notice(&format!("A Harness Companion window could not open: {error}"));
                shell.open = OpenWindows::default();
            }
            Err(error) => return Err(UiError::Unavailable(error)),
        }
    }
}

/// Ends the process if a stalled window keeps `run` from returning after the host has finished. A
/// normal return drops this first, and the caller keeps the rest of its shutdown and its exit status.
struct ExitWatchdog {
    returned: Arc<AtomicBool>,
}

impl ExitWatchdog {
    fn start(host: Arc<dyn UiHost>) -> Self {
        let returned = Arc::new(AtomicBool::new(false));
        let flag = returned.clone();
        let spawned = std::thread::Builder::new().name("ui-exit-watchdog".into()).spawn(move || {
            while !host.should_exit() {
                if flag.load(Ordering::SeqCst) {
                    return;
                }
                std::thread::sleep(TICK);
            }
            std::thread::sleep(EXIT_GRACE);
            // Everything the host had to do is finished, since `should_exit` said so.
            if !flag.load(Ordering::SeqCst) {
                std::process::exit(0);
            }
        });
        drop(spawned);
        Self { returned }
    }
}

impl Drop for ExitWatchdog {
    fn drop(&mut self) {
        self.returned.store(true, Ordering::SeqCst);
    }
}
