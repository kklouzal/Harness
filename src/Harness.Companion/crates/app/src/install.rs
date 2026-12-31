//! Setup, repair, the elevated trust step and uninstall (spec 3.2, 6.3, 10.4, 11.1, 18.3).
//!
//! Which binary may elevate is the critical rule: only a setup binary the user just ran, never a
//! version slot or the launcher, which an updater or agent command could replace.
use crate::credentials;
use crate::failure::{Failure, codes};
use crate::http::HttpClient;
use crate::ipc::{self, Verb};
use crate::keystore::{self, KeyStore};
use crate::paths::{EXE_NAME, Paths, ensure_private_dir};
use crate::platform;
use crate::registration::{Registration, payload_length, read_trailer};
use crate::state::{ConfigStore, RegistrationState};
use crate::tls::TrustSource;
use crate::update::{UpdateRecord, make_runnable};
use harness_companion_protocol::TRUST_HELPER_CONTRACT;
use harness_companion_trust::ledger::Ledger;
use harness_companion_trust::store::{MachineStore, SystemStore};
use harness_companion_trust::{MachinePaths, apply};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

/// The trust helper built for this target, embedded so every first install ships it (spec 10.3).
pub static TRUST_HELPER: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/trust-helper.bin"));

#[derive(Debug, Default, Clone)]
pub struct SetupOptions {
    pub registration: Option<PathBuf>,
    /// Deliberately replace an existing identity with this file's (spec 7.3).
    pub replace: bool,
    /// Skip launching after setup, for headless verification.
    pub no_launch: bool,
    /// Skip the elevation prompt. The connection stays blocked until a run that approves it.
    pub no_trust_prompt: bool,
}

/// True for the layout of an installed launcher or version slot, wherever HOME points. Those are
/// exactly the binaries that must never take the elevated step.
pub fn is_installed_layout(executable: &Path) -> bool {
    let Some(parent) = executable.parent() else { return false };
    let in_slot = parent.parent().and_then(Path::file_name).is_some_and(|n| n == "versions");
    let is_launcher = executable.file_name().is_some_and(|n| n == EXE_NAME) && (parent.join("versions").is_dir() || parent.join("state").is_dir());
    in_slot || is_launcher
}

fn current_exe() -> Result<PathBuf, Failure> {
    std::env::current_exe().map_err(|e| Failure::io("this program's path", e))
}

/// What setup is doing, in order, for a person watching.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SetupStep {
    Prepare,
    Files,
    Trust,
    Register,
    Menu,
    Start,
}

impl SetupStep {
    pub const ALL: [Self; 6] = [Self::Prepare, Self::Files, Self::Trust, Self::Register, Self::Menu, Self::Start];

    pub fn label(self) -> &'static str {
        match self {
            Self::Prepare => "Getting ready",
            Self::Files => "Copying the program files",
            Self::Trust => platform::TRUST_STEP,
            Self::Register => "Saving this computer's connection details",
            Self::Menu => "Adding the menu entry and start at sign-in",
            Self::Start => "Starting Harness Companion",
        }
    }
}

/// How an install ended. The local install is done whichever way the trust step went.
#[derive(Debug, Clone)]
pub struct SetupReport {
    pub repair: bool,
    pub trust_note: String,
    /// The root is not installed, so the connection stays blocked until a run that approves it.
    pub trust_blocked: bool,
    pub menu_note: Option<String>,
}

impl SetupReport {
    pub fn message(&self) -> String {
        let verb = if self.repair { "repaired" } else { "installed" };
        let menu = self.menu_note.as_deref().map_or_else(String::new, |note| format!(" {note}"));
        format!("Harness Companion {verb}. {}{menu}", self.trust_note)
    }

    /// For the wizard's finish page: a blocked root is what is left to do, and anything else is a note.
    pub fn summary(self) -> harness_companion_ui::SetupSummary {
        let (attention, trust_note) = if self.trust_blocked { (Some(self.trust_note), None) } else { (None, Some(self.trust_note)) };
        harness_companion_ui::SetupSummary { notes: trust_note.into_iter().chain(self.menu_note).collect(), attention }
    }
}

/// A setup that has passed its checks and changed nothing yet, so a person can still decline.
pub struct SetupPlan {
    options: SetupOptions,
    executable: PathBuf,
    paths: Paths,
    machine: MachinePaths,
    registration: Registration,
    registration_file: Option<PathBuf>,
    replaces_identity: bool,
    repair: bool,
    now: i64,
}

impl SetupPlan {
    pub fn harness_url(&self) -> &str {
        &self.registration.harness_url
    }

    pub fn repair(&self) -> bool {
        self.repair
    }

    /// The same setup with the registration file already chosen, so nobody is asked for it twice.
    pub fn retry_options(&self) -> SetupOptions {
        SetupOptions { registration: self.registration_file.clone().or_else(|| self.options.registration.clone()), ..self.options.clone() }
    }

    /// Decides again from what is on this computer now. A person can leave the wizard's first page open
    /// for as long as they like, and something may have been installed or enrolled meanwhile.
    pub fn refreshed(&self) -> Result<Self, Failure> {
        prepare_setup(&self.retry_options())
    }
}

/// What this setup will do to what is installed, or why it must not.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SetupDecision {
    pub repair: bool,
    pub replaces_identity: bool,
}

/// Installs or repairs from this setup binary. Everything here runs as the desktop user, except the
/// one prompted `trust-apply` of this same file.
pub fn run_setup(options: &SetupOptions) -> Result<String, Failure> {
    Ok(prepare_setup(options)?.run(&mut |_| {})?.message())
}

/// Every check that can refuse this setup, before anything on the computer changes.
pub fn prepare_setup(options: &SetupOptions) -> Result<SetupPlan, Failure> {
    LoadedSetup::load(options)?.plan(options)
}

/// This binary, where it installs, and the registration it carries or a person chose: read once, so a generic
/// installer asks for its file once however many decisions follow.
struct LoadedSetup {
    executable: PathBuf,
    paths: Paths,
    machine: MachinePaths,
    registration: Registration,
    registration_file: Option<PathBuf>,
}

impl LoadedSetup {
    fn load(options: &SetupOptions) -> Result<Self, Failure> {
        let executable = current_exe()?;
        if is_installed_layout(&executable) {
            return Err(Failure::new(codes::TRUST_APPROVAL_REQUIRED, "An installed companion cannot run setup. Download a fresh setup file from the Add device page."));
        }
        let paths = Paths::for_user()?;
        let machine = MachinePaths::system();
        let (registration, registration_file) = load_registration(&executable, options)?;
        Ok(Self { executable, paths, machine, registration, registration_file })
    }

    fn plan(&self, options: &SetupOptions) -> Result<SetupPlan, Failure> {
        let existing = crate::state::read_config(&self.paths)?;
        let now = harness_companion_trust::now_unix();
        let SetupDecision { repair, replaces_identity } = decide_setup(options, &existing, &self.registration, &self.machine, now)?;
        Ok(SetupPlan {
            options: options.clone(),
            executable: self.executable.clone(),
            paths: self.paths.clone(),
            machine: self.machine.clone(),
            registration: self.registration.clone(),
            registration_file: self.registration_file.clone(),
            replaces_identity,
            repair,
            now,
        })
    }
}

/// What the wizard says before offering to replace this computer's registration, for the two refusals a replacement
/// answers: a registration with another Harness, and one that Harness removed. Opening a setup file passes no option,
/// so the wizard's explicit choice is how a person without a command line makes the deliberate replacement spec 7.3
/// asks for. Every other refusal stands.
pub fn replacement_offer(refusal: &Failure) -> Option<&'static str> {
    match refusal.code.as_str() {
        codes::WRONG_INSTANCE => Some("This computer is registered with another Harness. Nothing changes unless you choose to replace that registration: its device identity on this computer is then deleted, and this computer is registered with the Harness below as a new device."),
        codes::REGISTRATION_REMOVED => Some("This computer's registration was removed from Harness, and a removed identity stays removed. Nothing changes unless you choose to replace it: this computer is then registered again as a new device."),
        _ => None,
    }
}

/// A setup that can only proceed as a replacement of this computer's registration.
pub struct Replacement {
    /// What the wizard says before the choice ([`replacement_offer`]).
    pub offer: &'static str,
    /// The plain setup's refusal: what anything other than the wizard's explicit choice reports.
    pub refusal: Failure,
}

/// The setup a person who opened this file can choose: the plain one, or, where only a replacement could proceed,
/// that replacement, prepared with every check `--replace` passes. A refusal of the replacement itself, such as an
/// expired file, is returned as it is.
pub fn prepare_wizard_setup() -> Result<(SetupPlan, Option<Replacement>), Failure> {
    let plain = SetupOptions::default();
    let loaded = LoadedSetup::load(&plain)?;
    match loaded.plan(&plain) {
        Ok(plan) => Ok((plan, None)),
        Err(refusal) => match replacement_offer(&refusal) {
            // The file a generic installer asked for is the one replacing (`retry_options` carries it on).
            Some(offer) => Ok((loaded.plan(&SetupOptions { replace: true, registration: loaded.registration_file.clone(), ..plain })?, Some(Replacement { offer, refusal }))),
            None => Err(refusal),
        },
    }
}

/// Every rule about the setup file against what is installed. Reads only the ledger.
pub fn decide_setup(options: &SetupOptions, existing: &crate::state::Config, registration: &Registration, machine: &MachinePaths, now: i64) -> Result<SetupDecision, Failure> {
    let replaces_pending = existing.enrollment_unbound() && existing.instance_id == registration.instance_id;
    let repair = existing.state != RegistrationState::Unconfigured && existing.instance_id == registration.instance_id && !options.replace && !replaces_pending;
    if existing.state != RegistrationState::Unconfigured && existing.instance_id != registration.instance_id && !options.replace {
        // A valid installed identity survives an installer for another instance (spec 7.3).
        return Err(Failure::new(codes::WRONG_INSTANCE, format!("This computer is registered with another Harness. Nothing was changed. To replace that registration, run this file with --replace. {}", platform::REPLACE_HOW)));
    }
    if existing.state == RegistrationState::Removed && repair {
        return Err(Failure::new(codes::REGISTRATION_REMOVED, format!("This computer's registration was removed from Harness. A removed identity stays removed: nothing was changed. To add it as a new device, run this file with --replace. {}", platform::REPLACE_HOW)));
    }
    if !repair && registration.expired(now) {
        return Err(Failure::new(codes::SETUP_EXPIRED, "This setup file has expired. Download a new one from the Add device page."));
    }
    if repair {
        check_no_rollback(machine, registration)?;
    }
    Ok(SetupDecision { repair, replaces_identity: options.replace && existing.state != RegistrationState::Unconfigured })
}

impl SetupPlan {
    /// `progress` hears each step as it starts.
    pub fn run(self, progress: &mut dyn FnMut(SetupStep)) -> Result<SetupReport, Failure> {
        let Self { options, executable, paths, machine, registration, registration_file, replaces_identity, repair, now } = self;
        progress(SetupStep::Prepare);
        // Before anything here changes, the running companion included.
        if repair && registration_file.is_some() {
            prove_file_origin(&paths, &machine, &registration)?;
        }
        let keys = keystore::platform_store(&paths);
        ensure_private_dir(&paths.install_root)?;
        if !platform::executable_filesystem(&paths.install_root)? {
            return Err(Failure::new(codes::SETUP_INVALID, format!("{} is on a filesystem that cannot run programs (noexec).", paths.install_root.display())));
        }

        // Local files first: if installation is offline, enrollment resumes later (spec 3.2).
        stop_running_instance(&paths);
        // The instance may have written its state on the way out; decisions already made do not depend on that.
        let store = ConfigStore::load(&paths)?;
        progress(SetupStep::Files);
        install_files(&paths, &executable)?;

        progress(SetupStep::Trust);
        let (trust_note, trust) = ensure_trust(&executable, &options, &registration, registration_file.as_deref(), repair, &machine)?;

        progress(SetupStep::Register);
        if repair {
            // A setup file's own trailer is what Harness served it with. A chosen file's roots and trust
            // generation are unsigned claims, taken only once a person confirmed them in the elevated step
            // just now; otherwise only its proved addresses are (I15).
            if registration_file.is_none() || trust == TrustStep::Installed {
                credentials::apply_repair(&store, &registration)?;
            } else {
                credentials::apply_verified_origin(&store, &registration)?;
            }
        } else {
            if replaces_identity {
                keys.delete()?;
            }
            credentials::begin_enrollment(&store, &registration, keys.backend(), now)?;
        }
        progress(SetupStep::Menu);
        if store.get().start_at_sign_in {
            platform::startup_for(&paths).enable(&paths.launcher())?;
        }
        platform::register(&paths, crate::VERSION)?;
        // The companion works without it, so a failure is said rather than stopping an install that is done.
        let menu_note = platform::add_menu_entry(&paths).err().map(|failure| format!("The menu entry could not be added, so after Exit start it by running {}: {}.", paths.launcher().display(), failure.message));
        progress(SetupStep::Start);
        if !options.no_launch {
            spawn_launcher(&paths)?;
        }
        Ok(SetupReport { repair, trust_note, trust_blocked: trust == TrustStep::Blocked, menu_note })
    }
}

/// A repair from a registration file rather than this binary's own trailer: nothing proves who wrote the
/// file, so its address must answer for this instance first ([`credentials::prove_repair_origin`]).
fn prove_file_origin(paths: &Paths, machine: &MachinePaths, registration: &Registration) -> Result<(), Failure> {
    let config = crate::state::read_config(paths)?;
    // Setup runs on the main thread or the wizard's worker, neither of which is on a runtime.
    let runtime = tokio::runtime::Builder::new_current_thread().enable_all().build().map_err(|e| Failure::io("runtime", e))?;
    runtime.block_on(credentials::prove_repair_origin(&TrustSource::Platform, machine, &config, registration))
}

/// The registration, and the file it came from when this binary has no trailer.
fn load_registration(executable: &Path, options: &SetupOptions) -> Result<(Registration, Option<PathBuf>), Failure> {
    if let Some(registration) = read_trailer(executable)? {
        return Ok((registration, None));
    }
    let path = match &options.registration {
        Some(path) => path.clone(),
        None => platform::pick_registration_file().ok_or_else(|| Failure::new(codes::SETUP_INVALID, "This is the generic installer: choose a registration file, or pass --registration <file>."))?,
    };
    let registration = read_registration_file(&path)?;
    Ok((registration, Some(path)))
}

pub fn read_registration_file(path: &Path) -> Result<Registration, Failure> {
    use std::io::Read;
    let unreadable = |e: std::io::Error| Failure::new(codes::SETUP_INVALID, format!("{} cannot be read: {e}", path.display()));
    // This runs elevated too, so the file's own claim about its size is not what bounds the read.
    let metadata = std::fs::metadata(path).map_err(unreadable)?;
    if !metadata.is_file() || metadata.len() > crate::registration::MAX_REGISTRATION_BYTES {
        return Err(Failure::new(codes::SETUP_INVALID, format!("{} is not a registration file.", path.display())));
    }
    let mut bytes = Vec::new();
    std::fs::File::open(path).map_err(unreadable)?.take(crate::registration::MAX_REGISTRATION_BYTES + 1).read_to_end(&mut bytes).map_err(unreadable)?;
    Registration::parse(&bytes)
}

fn check_no_rollback(machine: &MachinePaths, registration: &Registration) -> Result<(), Failure> {
    if let Ok(Some(ledger)) = Ledger::load(&machine.ledger)
        && let Some(instance) = ledger.instance(&registration.instance_id)
        && registration.trust_generation < instance.generation
    {
        return Err(Failure::new(codes::SETUP_INVALID, format!("This setup file carries trust generation {}, older than this computer's {}. Nothing was changed.", registration.trust_generation, instance.generation)));
    }
    Ok(())
}

fn stop_running_instance(paths: &Paths) {
    if ipc::instance_running(paths) && ipc::send(paths, Verb::Exit).is_ok() {
        let until = Instant::now() + Duration::from_secs(harness_companion_protocol::SHUTDOWN_DEADLINE_SECONDS as u64 + 2);
        while ipc::instance_running(paths) && Instant::now() < until {
            std::thread::sleep(Duration::from_millis(100));
        }
    }
}

/// Copies this binary without its trailer, as the launcher and the current version's slot.
pub fn install_files(paths: &Paths, executable: &Path) -> Result<(), Failure> {
    let length = payload_length(executable)?;
    let slot = paths.slot(crate::VERSION);
    let parent = slot.parent().ok_or_else(|| Failure::io("slot", "no parent"))?;
    ensure_private_dir(parent)?;
    write_payload(executable, length, &slot)?;
    write_payload(executable, length, &paths.launcher())?;
    let mut record = UpdateRecord::load(paths)?;
    if record.current.as_deref() != Some(crate::VERSION) {
        if record.current.is_some() {
            record.previous = record.current.take();
        }
        record.current = Some(crate::VERSION.to_string());
    }
    record.pending = None;
    record.ready = None;
    record.save(paths)?;
    crate::update::prune_slots(paths, &record);
    Ok(())
}

fn write_payload(source: &Path, length: u64, target: &Path) -> Result<(), Failure> {
    let temp = target.with_extension("installing");
    let copy = (|| -> std::io::Result<()> {
        let mut input = std::fs::File::open(source)?.take(length);
        let mut output = std::fs::File::create(&temp)?;
        std::io::copy(&mut input, &mut output)?;
        output.sync_all()
    })();
    copy.map_err(|e| Failure::io(&target.display().to_string(), e))?;
    make_runnable(&temp)?;
    #[cfg(windows)]
    if target.exists() {
        // A running launcher cannot be overwritten, only renamed aside.
        let aside = target.with_extension("old");
        let _ = std::fs::remove_file(&aside);
        std::fs::rename(target, &aside).map_err(|e| Failure::io(&target.display().to_string(), e))?;
    }
    std::fs::rename(&temp, target).map_err(|e| Failure::io(&target.display().to_string(), e))
}

/// How the trust step ended.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum TrustStep {
    /// The ledger already showed these roots installed, so nobody was asked.
    Present,
    /// The elevated `trust-apply` of this file, which a person approved, succeeded.
    Installed,
    /// Not installed: the connection stays blocked until a run that approves it.
    Blocked,
}

/// Skips the prompt when the ledger already shows this root installed (spec 6.3). A declined prompt
/// finishes the local install; the connection stays blocked with `trust_approval_required`.
fn ensure_trust(executable: &Path, options: &SetupOptions, registration: &Registration, registration_file: Option<&Path>, repair: bool, machine: &MachinePaths) -> Result<(String, TrustStep), Failure> {
    let roots = registration.roots()?;
    let ledger = Ledger::load(&machine.ledger).ok().flatten();
    let up_to_date = ledger.as_ref().is_some_and(|l| {
        l.helper_contract == TRUST_HELPER_CONTRACT && l.instance(&registration.instance_id).is_some_and(|i| roots.iter().all(|r| i.roots.iter().any(|e| e.fingerprint_sha256 == r.fingerprint && !e.pending)))
    });
    // The ledger says what was installed, not what is there now: someone may have removed it from the store.
    let in_store = || {
        let store = SystemStore::new();
        roots.iter().all(|r| store.contains(&r.der).unwrap_or(false))
    };
    if up_to_date && machine.helper.exists() && in_store() {
        return Ok(("The Harness root is already installed.".to_string(), TrustStep::Present));
    }
    if options.no_trust_prompt {
        return Ok((format!("The root certificate was not installed, so the connection stays blocked ({}). Run this setup file again to approve it.", codes::TRUST_APPROVAL_REQUIRED), TrustStep::Blocked));
    }
    let mut args: Vec<String> = vec!["trust-apply".to_string()];
    if let Some(file) = registration_file {
        // Absolute, because the elevated process does not share this working directory.
        let absolute = std::path::absolute(file).map_err(|e| Failure::io("registration file", e))?;
        args.push("--registration".to_string());
        args.push(absolute.display().to_string());
    }
    if repair {
        args.push("--confirm".to_string());
    }
    let refs: Vec<&str> = args.iter().map(String::as_str).collect();
    match platform::run_elevated(executable, &refs) {
        Ok(true) => Ok(("The Harness root was installed. Restart your browsers so they pick it up.".to_string(), TrustStep::Installed)),
        Ok(false) => Ok((
            format!("The root certificate was not installed, so the connection stays blocked ({}). Run this setup file again to approve it.", codes::TRUST_APPROVAL_REQUIRED),
            TrustStep::Blocked,
        )),
        Err(failure) => Ok((format!("{} ({}) Run this setup file again to approve it.", failure.message, failure.code), TrustStep::Blocked)),
    }
}

/// The elevated step: this one binary, from its own trailer or a file the person confirms. It changes
/// only those certificates and owned policy, installs the helper, updates the ledger and exits.
pub fn trust_apply(args: &[String]) -> Result<(), Failure> {
    // The elevated environment's umask must not make machine files unreadable to other users.
    #[cfg(unix)]
    // SAFETY: umask has no memory preconditions and this process is single-threaded here.
    unsafe {
        libc::umask(0o022);
    }
    let executable = current_exe()?;
    if is_installed_layout(&executable) {
        return Err(Failure::new(codes::TRUST_APPROVAL_REQUIRED, "Only a setup file a person just ran may install trust."));
    }
    let mut registration_path = None;
    let mut force_confirm = false;
    let mut iter = args.iter();
    while let Some(arg) = iter.next() {
        match arg.as_str() {
            "--registration" => registration_path = iter.next().cloned(),
            "--confirm" => force_confirm = true,
            other => return Err(Failure::new(codes::SETUP_INVALID, format!("Unknown argument {other}."))),
        }
    }
    let (registration, confirm) = match read_trailer(&executable)? {
        Some(registration) => (registration, force_confirm),
        None => {
            let path = registration_path.ok_or_else(|| Failure::new(codes::SETUP_INVALID, "This setup file has no registration. Name a registration file."))?;
            (read_registration_file(Path::new(&path))?, true)
        }
    };
    let roots = registration.roots()?;
    if confirm {
        let fingerprints: Vec<String> = roots.iter().map(|r| r.fingerprint.clone()).collect();
        let question = format!(
            "Install this Harness root certificate for every user of this computer?\n\nSHA-256: {}\n\nCompare it with the Add device page, from a computer that already trusts Harness.",
            fingerprints.join("\n         ")
        );
        if !platform::confirm("Harness Companion", &question) {
            return Err(Failure::new(codes::TRUST_APPROVAL_REQUIRED, "The root certificate was not confirmed. Run this from a terminal, or approve it."));
        }
    }
    let machine = MachinePaths::system();
    let mut store = SystemStore::new();
    let ders: Vec<Vec<u8>> = roots.into_iter().map(|r| r.der).collect();
    apply::install_helper(&machine, TRUST_HELPER).map_err(|e| Failure::new(codes::TRUST_APPROVAL_REQUIRED, e))?;
    apply::trust_apply(&machine, &mut store, &apply::TrustApply { instance_id: &registration.instance_id, roots_der: &ders, generation: registration.trust_generation }, harness_companion_trust::now_unix())
        .map_err(|e| Failure::new(codes::TRUST_APPROVAL_REQUIRED, e))
}

fn spawn_launcher(paths: &Paths) -> Result<(), Failure> {
    let mut command = std::process::Command::new(paths.launcher());
    command.arg("launcher").stdin(std::process::Stdio::null()).stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null());
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        command.process_group(0);
    }
    command.spawn().map_err(|e| Failure::new(codes::UPDATE_BLOCKED, format!("The companion could not start: {e}")))?;
    Ok(())
}

#[derive(Debug, Default, Clone)]
pub struct UninstallOptions {
    pub remove_trust: Option<bool>,
}

/// Local uninstall (spec 18.3). Works offline; preserves user projects; removes trust only by choice.
pub async fn run_uninstall(options: &UninstallOptions) -> Result<String, Failure> {
    let paths = Paths::for_user()?;
    stop_running_instance(&paths);
    let keys = keystore::platform_store(&paths);
    let store = ConfigStore::load(&paths)?;
    attempt_remote_revocation(&store, keys.as_ref()).await;
    platform::startup_for(&paths).disable()?;
    // Said, not fatal, as in setup: the device is already revoked, and an entry must not leave the rest behind.
    let menu_failure = platform::remove_menu_entry(&paths).err();
    platform::unregister();
    keys.delete()?;

    let machine = MachinePaths::system();
    let mut report = String::from("Harness Companion was removed for this user. Your projects and files were not touched.");
    if let Some(failure) = menu_failure {
        report.push_str(&format!(" Its menu entry could not be removed, so delete it by hand: {}.", failure.message));
    }
    let remove = options.remove_trust.unwrap_or_else(|| {
        Ledger::load(&machine.ledger).ok().flatten().is_some()
            && platform::confirm(
                "Harness Companion",
                "Also remove the Harness root certificate and trust helper from this computer? Other users and their browsers may still rely on them.",
            )
    });
    if remove {
        match platform::run_elevated(&machine.helper, &["trust-remove", "--remove-helper"]) {
            Ok(true) => report.push_str(" The owned root certificates and the trust helper were removed."),
            Ok(false) => report.push_str(" Trust removal was declined or did not finish, so the root and the trust helper may remain."),
            Err(failure) => report.push_str(&format!(" Trust removal could not run: {}.", failure.message)),
        }
    }
    remove_install_tree(&paths)?;
    Ok(report)
}

/// Best effort with a short deadline: local uninstall never depends on the server.
async fn attempt_remote_revocation(store: &ConfigStore, keys: &dyn KeyStore) {
    let config = store.get();
    let (Some(credential), Ok(Some(key))) = (config.credential.clone(), keys.open()) else { return };
    let Ok(identity) = credentials::identity_of(&credential, key) else { return };
    let http = HttpClient { trust: TrustSource::Platform };
    let body = serde_json::json!({});
    let call = http.post_empty(&config.companion_url, "/api/companion/unregister", &body, Some(&identity));
    let _ = tokio::time::timeout(Duration::from_secs(5), call).await;
}

/// Everything under the install root and app data, and the desktop's remembered permission to share the screen: the next
/// companion here must ask for its own. The running launcher is the last to go.
#[cfg(unix)]
fn remove_install_tree(paths: &Paths) -> Result<(), Failure> {
    let permissions = harness_companion_desktop::linux::wayland::permissions_dir();
    for dir in permissions.iter().chain([&paths.install_root, &paths.data, &paths.runtime]) {
        match std::fs::remove_dir_all(dir) {
            Ok(()) => {}
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(Failure::io(&dir.display().to_string(), e)),
        }
    }
    Ok(())
}

/// Windows cannot delete a running image, so a temporary copy finishes after this process exits.
#[cfg(windows)]
fn remove_install_tree(_paths: &Paths) -> Result<(), Failure> {
    let copy = std::env::temp_dir().join(format!("harness-companion-uninstall-{}.exe", std::process::id()));
    std::fs::copy(current_exe()?, &copy).map_err(|e| Failure::io("uninstall helper copy", e))?;
    platform::delete_at_next_signin(&copy);
    let mut finisher = std::process::Command::new(&copy).arg("uninstall-finish").stdin(std::process::Stdio::piped()).spawn().map_err(|e| Failure::io("uninstall helper", e))?;
    // Closed by this process's end, from which the copy counts its time: the last message stays until the person has read it.
    std::mem::forget(finisher.stdin.take());
    Ok(())
}

/// The temporary copy's job: remove the tree. The uninstaller's own file goes only after its exit, which closes the standard input.
pub fn uninstall_finish() -> Result<(), Failure> {
    let paths = Paths::for_user()?;
    let uninstaller = std::thread::spawn(|| std::io::copy(&mut std::io::stdin().lock(), &mut std::io::sink()));
    let mut until = None;
    loop {
        let mut clean = true;
        for dir in [&paths.install_root, &paths.data] {
            match std::fs::remove_dir_all(dir) {
                Ok(()) => {}
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(_) => clean = false,
            }
        }
        if clean {
            return Ok(());
        }
        if uninstaller.is_finished() && Instant::now() >= *until.get_or_insert_with(|| Instant::now() + Duration::from_secs(30)) {
            return Err(Failure::new(codes::FILE_IO_ERROR, "Some companion files could not be removed."));
        }
        std::thread::sleep(Duration::from_millis(500));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a73a_no_elevation_path_exists_from_an_installed_layout() {
        let root = std::env::temp_dir().join(format!("harness-install-{}", uuid::Uuid::new_v4()));
        let paths = Paths::under(&root);
        std::fs::create_dir_all(paths.slot("1.0.0").parent().unwrap()).unwrap();
        std::fs::create_dir_all(&paths.data).unwrap();
        std::fs::write(paths.slot("1.0.0"), b"x").unwrap();
        std::fs::write(paths.launcher(), b"x").unwrap();
        assert!(is_installed_layout(&paths.slot("1.0.0")), "a version slot");
        assert!(is_installed_layout(&paths.launcher()), "the launcher");
        let downloaded = root.join("Downloads").join("harness-companion-setup-1.0.0-x86_64");
        assert!(!is_installed_layout(&downloaded), "a downloaded setup file");
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn a_blocked_root_is_what_is_left_to_do_and_anything_else_is_a_note() {
        let blocked = SetupReport { repair: false, trust_note: "Not installed.".into(), trust_blocked: true, menu_note: Some("No menu.".into()) }.summary();
        assert_eq!(blocked.attention.as_deref(), Some("Not installed."));
        assert_eq!(blocked.notes, ["No menu."]);
        let fine = SetupReport { repair: false, trust_note: "Installed.".into(), trust_blocked: false, menu_note: None }.summary();
        assert_eq!(fine.attention, None);
        assert_eq!(fine.notes, ["Installed."]);
    }

    #[test]
    fn the_setup_report_reads_as_it_did_before_the_wizard() {
        let report = SetupReport { repair: false, trust_note: "The Harness root is already installed.".into(), trust_blocked: false, menu_note: None };
        assert_eq!(report.message(), "Harness Companion installed. The Harness root is already installed.");
        let repaired = SetupReport { repair: true, trust_note: "Root.".into(), trust_blocked: false, menu_note: Some("No menu.".into()) };
        assert_eq!(repaired.message(), "Harness Companion repaired. Root. No menu.");
    }

    #[test]
    fn the_embedded_helper_is_a_real_executable_for_this_target() {
        assert!(TRUST_HELPER.len() > 100_000);
        #[cfg(unix)]
        assert_eq!(&TRUST_HELPER[..4], b"\x7fELF");
        #[cfg(windows)]
        assert_eq!(&TRUST_HELPER[..2], b"MZ");
    }
}
