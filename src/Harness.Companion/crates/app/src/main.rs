//! One executable, several roles, by command line (spec 6.3).
#![cfg_attr(windows, windows_subsystem = "windows")]
use harness_companion::app::{self, App, AppOptions, UiBridge};
use harness_companion::failure::{Failure, codes};
use harness_companion::install::{self, SetupOptions, UninstallOptions};
use harness_companion::ipc::{self, Reply, Verb};
use harness_companion::paths::Paths;
use harness_companion::registration::read_trailer;
use harness_companion::tls::TrustSource;
use harness_companion::update::{self, LauncherOutcome, Opening};
use harness_companion::window::WindowOptions;
use harness_companion_ui::{SetupEvent, SetupIntro, SetupOutcome};
use harness_companion::{VERSION, keystore, platform};
use harness_companion_trust::MachinePaths;
use std::sync::{Arc, OnceLock};
use std::time::{Duration, Instant};

const TITLE: &str = "Harness Companion";

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let role = args.first().map(String::as_str);
    let rest = args.get(1..).unwrap_or_default();
    let result = match role {
        Some("print-version") => {
            println!("{VERSION}");
            Ok(())
        }
        Some("app") => run_app(&update::read_opening(rest)),
        Some("chat-window") => run_chat_window(),
        Some("launcher") => run_launcher(rest),
        Some("setup") | Some("repair") => run_setup(rest),
        Some("trust-apply") => install::trust_apply(rest),
        Some("uninstall") => run_uninstall(rest),
        Some("uninstall-finish") => install::uninstall_finish(),
        // The options setup itself tells people to use, such as `./setup-file --replace`.
        Some(option) if option.starts_with("--") => run_setup(&args),
        Some(other) => Err(Failure::new(codes::INVALID_PARAMS, format!("Unknown command {other}."))),
        None => run_default(),
    };
    if let Err(failure) = result {
        platform::notify_user(TITLE, &format!("{} ({})", failure.message, failure.code));
        std::process::exit(1);
    }
}

/// With no arguments: a setup file installs; the installed launcher launches; a generic copy elsewhere
/// is the generic installer and asks for a registration file.
fn run_default() -> Result<(), Failure> {
    let executable = std::env::current_exe().map_err(|e| Failure::io("this program's path", e))?;
    if install::is_installed_layout(&executable) {
        return run_launcher(&["--open".to_string()]);
    }
    read_trailer(&executable)?;
    run_setup_with_wizard()
}

/// A person opened this file, so they get the wizard when there is a screen to show it on. Anything run
/// with arguments, a terminal session with no display, or a machine whose window cannot open is the plain path.
fn run_setup_with_wizard() -> Result<(), Failure> {
    if !platform::has_display() {
        return run_setup(&[]);
    }
    let (plan, replacement) = install::prepare_wizard_setup()?;
    // Without a window nobody can make the replacement's explicit choice: the plain setup's refusal stands.
    let fallback = match replacement.as_ref() {
        Some(replacement) => Err(replacement.refusal.clone()),
        None => Ok(plan.retry_options()),
    };
    let intro = SetupIntro {
        harness_url: plan.harness_url().to_owned(),
        computer_name: platform::hostname(),
        repair: plan.repair(),
        replace: replacement.map(|replacement| replacement.offer.to_owned()),
        permission_note: platform::ELEVATION_NOTE.to_owned(),
        tray_note: platform::TRAY_NOTE.to_owned(),
        steps: install::SetupStep::ALL.iter().map(|step| step.label().to_owned()).collect(),
    };
    let outcome = harness_companion_ui::run_setup_wizard(intro, move |events| {
        let mut progress = |step: install::SetupStep| {
            if let Some(index) = install::SetupStep::ALL.iter().position(|known| *known == step) {
                let _ = events.send(SetupEvent::Step(index));
            }
        };
        let event = match plan.refreshed().and_then(|current| current.run(&mut progress)) {
            Ok(report) => SetupEvent::Finished(report.summary()),
            Err(failure) => SetupEvent::Failed(format!("{} ({})", failure.message, failure.code)),
        };
        let _ = events.send(event);
    });
    match outcome {
        Ok(SetupOutcome::Cancelled | SetupOutcome::Finished) => Ok(()),
        // The window already said why.
        Ok(SetupOutcome::Failed) => std::process::exit(1),
        Ok(SetupOutcome::Unseen { message, failed }) => {
            platform::notify_user(TITLE, &message);
            if failed {
                std::process::exit(1);
            }
            Ok(())
        }
        Err(unavailable) => {
            eprintln!("harness-companion: the setup window could not open: {unavailable}");
            install_plainly(&fallback?)
        }
    }
}

fn run_setup(args: &[String]) -> Result<(), Failure> {
    let mut options = SetupOptions::default();
    let mut iter = args.iter();
    while let Some(arg) = iter.next() {
        match arg.as_str() {
            "--registration" => options.registration = iter.next().map(Into::into),
            "--replace" => options.replace = true,
            "--no-launch" => options.no_launch = true,
            "--no-trust-prompt" => options.no_trust_prompt = true,
            other => return Err(Failure::new(codes::INVALID_PARAMS, format!("Unknown setup option {other}."))),
        }
    }
    install_plainly(&options)
}

fn install_plainly(options: &SetupOptions) -> Result<(), Failure> {
    let message = install::run_setup(options)?;
    platform::notify_user(TITLE, &message);
    Ok(())
}

fn run_uninstall(args: &[String]) -> Result<(), Failure> {
    let mut options = UninstallOptions::default();
    for arg in args {
        match arg.as_str() {
            "--remove-trust" => options.remove_trust = Some(true),
            "--keep-trust" => options.remove_trust = Some(false),
            other => return Err(Failure::new(codes::INVALID_PARAMS, format!("Unknown uninstall option {other}."))),
        }
    }
    let runtime = tokio::runtime::Builder::new_current_thread().enable_all().build().map_err(|e| Failure::io("runtime", e))?;
    let message = runtime.block_on(install::run_uninstall(&options))?;
    platform::notify_user(TITLE, &message);
    Ok(())
}

/// The Harness window. The companion that started it hears its failure and tells the person.
fn run_chat_window() -> Result<(), Failure> {
    platform::name_process();
    if let Err(reason) = harness_companion_chat::run() {
        eprintln!("harness-companion: {reason}");
        std::process::exit(1);
    }
    Ok(())
}

/// `--open [conversation]` is a person's start; without it the companion only takes its place in the tray, as at sign-in. A start
/// while it runs can only be a person's.
fn run_launcher(args: &[String]) -> Result<(), Failure> {
    let paths = Paths::for_user()?;
    let opening = update::read_opening(args);
    // First or not at all: a link another program opened is one argument further on.
    let handoff = args.first().is_some_and(|a| a == "--handoff");
    // Windows gives a started program the right to come forward, which the window needs.
    platform::let_come_forward(platform::ANY_PROCESS);
    if handoff {
        app::wait_for_handoff(&paths);
    } else if hand_over(&paths, &opening)? {
        return Ok(());
    }
    // One launcher at a time: a second one would start a version under test again, and take the end of that copy for a failure.
    let _turn = update::launcher_turn(&paths)?;
    if handoff && opening.is_none() && ipc::instance_running(&paths) || hand_over(&paths, &opening)? {
        return Ok(());
    }
    match update::run_launcher(&paths, update::default_health_deadline(), &opening)? {
        LauncherOutcome::NothingInstalled => Err(Failure::new(codes::SETUP_INVALID, "No version is installed. Run a setup file.")),
        LauncherOutcome::RolledBack { version, reason, .. } => {
            eprintln!("version {version} failed and was rolled back: {reason}");
            Ok(())
        }
        LauncherOutcome::Started(_) | LauncherOutcome::Promoted(_) => Ok(()),
    }
}

/// Leaves this start to the running instance. False when none is left: one on its way out holds the lock a moment longer and
/// takes nothing more, and then this start is the next. One on its way in does not answer yet.
fn hand_over(paths: &Paths, opening: &Opening) -> Result<bool, Failure> {
    let until = Instant::now() + app::HANDOFF_WAIT;
    while ipc::instance_running(paths) {
        match open_running(paths, opening.clone().flatten()) {
            Ok(()) => return Ok(true),
            Err(failure) if Instant::now() >= until => return Err(failure),
            Err(_) => std::thread::sleep(Duration::from_millis(100)),
        }
    }
    Ok(false)
}

/// What the desktop gave this process to prove that a person started it, on Wayland and on X11.
fn activation_token() -> Option<String> {
    ["XDG_ACTIVATION_TOKEN", "DESKTOP_STARTUP_ID"].iter().find_map(|name| ipc::clean_token(std::env::var(name).ok()))
}

fn open_running(paths: &Paths, conversation: Option<String>) -> Result<(), Failure> {
    match ipc::send(paths, Verb::Open { conversation, token: activation_token() }) {
        Ok(Reply::Done) => Ok(()),
        Ok(Reply::OtherSession) => {
            platform::notify_user(TITLE, "Harness Companion is running in another session of this user. Use it there.");
            Ok(())
        }
        Err(e) => Err(Failure::new(codes::FILE_IO_ERROR, format!("The running companion did not answer: {e}"))),
    }
}

/// The app role: runtime on other threads, the UI on this one (spec 12.2).
fn run_app(opening: &Opening) -> Result<(), Failure> {
    platform::name_process();
    let paths = Paths::for_user()?;
    let _instance = loop {
        if let Some(instance) = ipc::try_acquire(&paths).map_err(|e| Failure::io("instance lock", e))? {
            break instance;
        }
        if hand_over(&paths, opening)? {
            return Ok(());
        }
    };
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(2)
        .max_blocking_threads(harness_companion_protocol::PENDING_CALLS as usize + 8)
        .enable_all()
        .build()
        .map_err(|e| Failure::io("runtime", e))?;
    let backend = harness_companion_desktop::open_backend().map(Arc::from).map_err(|e| e.to_string());
    // A click on a notification reaches the app, which needs the notifications first.
    let clicked: Arc<OnceLock<Arc<App>>> = Arc::default();
    let opener = clicked.clone();
    let toaster = harness_companion_ui::toaster(platform::icon_file(&paths), move |conversation, token| {
        if let Some(app) = opener.get() {
            app.open_harness(conversation, token);
        }
    });
    let options = AppOptions {
        keys: keystore::platform_store(&paths),
        paths: paths.clone(),
        machine: MachinePaths::system(),
        trust: TrustSource::Platform,
        backend,
        version: VERSION.to_string(),
        window: WindowOptions::system().map_err(|e| Failure::io("this program's path", e))?,
        toaster,
    };
    let app = App::new(options, runtime.handle().clone())?;
    let _ = clicked.set(app.clone());
    // An update does not pass through setup, and what the desktop knows of the companion should be this version's. Cosmetic: a
    // failure to write it changes nothing the app does.
    let _ = platform::register(&paths, VERSION);
    let _ = platform::refresh_menu_entry(&paths);
    let ipc_app = app.clone();
    ipc::serve(
        &paths,
        Arc::new(move |verb| match verb {
            Verb::Open { conversation, token } => ipc_app.open_harness(conversation, token),
            Verb::Exit => {
                ipc_app.begin_exit();
                true
            }
        }),
    )
    .map_err(|e| Failure::io("instance endpoint", e))?;
    app.start();
    if let Some(conversation) = opening {
        app.open_harness(conversation.clone(), activation_token());
    }
    let ui_result = harness_companion_ui::run(Arc::new(UiBridge(app.clone())));
    if let Err(error) = &ui_result {
        // A UI that cannot start must not leave an invisible, uncontrollable agent behind.
        platform::notify_user(TITLE, &format!("The window could not open: {error}. Exiting."));
    }
    app.begin_exit();
    let until = std::time::Instant::now() + std::time::Duration::from_secs(harness_companion_protocol::SHUTDOWN_DEADLINE_SECONDS as u64);
    while !app.exit_finished() && std::time::Instant::now() < until {
        std::thread::sleep(std::time::Duration::from_millis(50));
    }
    runtime.shutdown_timeout(std::time::Duration::from_secs(1));
    ui_result.map_err(|e| Failure::new(codes::NO_INTERACTIVE_DESKTOP, e.to_string()))
}
