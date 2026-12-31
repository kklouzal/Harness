//! Self-update (spec 18.1): staged resumable download, digest check, two slots, idle and drain
//! planning, and the launcher's health check with rollback. Never elevates; never touches the root
//! store or the trust helper. That is a hard invariant of this module's whole design.
use crate::failure::{Failure, codes};
use crate::http::{HttpClient, error_from};
use crate::paths::{EXE_NAME, Paths, ensure_private_dir};
use crate::state::{read_json_or_default, write_json};
use crate::tls::ClientIdentity;
use harness_companion_protocol::{UPDATE_DRAIN_AFTER_SECONDS, UPDATE_HEALTH_SECONDS, UPDATE_IDLE_SECONDS};
use http::StatusCode;
use http_body_util::BodyExt;
use serde::{Deserialize, Serialize};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::time::{Duration, Instant};

/// A staged payload larger than this is not an update Harness could carry.
const MAX_PAYLOAD_BYTES: u64 = 1024 * 1024 * 1024;
const RUNNABLE_CHECK: Duration = Duration::from_secs(30);
/// Longest a program is tried again while its file is still open for writing.
const BUSY_WAIT: Duration = Duration::from_secs(5);
#[cfg(windows)]
const CANNOT_RUN_HINT: &str = "Antivirus or Smart App Control may have blocked it.";
#[cfg(not(windows))]
const CANNOT_RUN_HINT: &str = "This computer's system libraries may be too old for it: update the system, then run a new setup file.";
/// 2: the launcher takes `--open` and passes it on.
pub const LAUNCHER_CONTRACT: i64 = 2;

/// Frozen permanently with its routes (spec 18.1).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Manifest {
    pub version: String,
    pub sha256: String,
    pub size: i64,
    pub format: String,
    #[serde(default)]
    pub launcher_contract: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct BadVersion {
    pub version: String,
    pub reason: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct ReadyVersion {
    pub version: String,
    pub ready_at: i64,
    pub replace_launcher: bool,
}

/// Local version state (spec 4.2).
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
pub struct UpdateRecord {
    pub current: Option<String>,
    pub previous: Option<String>,
    pub pending: Option<String>,
    pub ready: Option<ReadyVersion>,
    #[serde(default)]
    pub replace_launcher: bool,
    #[serde(default)]
    pub bad: Vec<BadVersion>,
    /// `update_failed` or `update_blocked`, reported to Harness until superseded.
    pub failure: Option<UpdateFailure>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct UpdateFailure {
    pub code: String,
    pub version: String,
    pub reason: String,
}

impl UpdateRecord {
    pub fn load(paths: &Paths) -> Result<Self, Failure> {
        read_json_or_default(&paths.update_state())
    }
    pub fn save(&self, paths: &Paths) -> Result<(), Failure> {
        write_json(&paths.update_state(), self)
    }
    pub fn is_bad(&self, version: &str) -> bool {
        self.bad.iter().any(|b| b.version == version)
    }
}

/// A server-named version is used in a path, so it is validated first.
pub fn valid_version(version: &str) -> bool {
    !version.is_empty()
        && version.len() <= 64
        && !version.starts_with('.')
        && version.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'+' | b'-' | b'_'))
        && !version.contains("..")
}

pub fn valid_digest(text: &str) -> bool {
    text.len() == 64 && text.bytes().all(|b| b.is_ascii_hexdigit())
}

/// Whether an offer is one to act on. The parent's version is authoritative in both directions.
pub fn wants_offer(record: &UpdateRecord, installed: &str, offer: &str) -> bool {
    offer != installed && !record.is_bad(offer) && record.ready.as_ref().is_none_or(|r| r.version != offer) && valid_version(offer)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ApplyAction {
    Wait,
    BeginDraining,
    Apply,
}

/// How long an open Harness window holds an update. It closes with the update and opens again after it, but an unsent message in it
/// would be lost, so a person gets the day to close it first.
pub const WINDOW_HOLD: Duration = Duration::from_secs(24 * 3600);

/// Step 4 of the update sequence: idle for a minute, or draining two hours after download.
pub fn plan_apply(busy: bool, window_open: bool, idle_for: Duration, since_ready: Duration) -> ApplyAction {
    if window_open && since_ready < WINDOW_HOLD {
        return ApplyAction::Wait;
    }
    let drain_after = Duration::from_secs(UPDATE_DRAIN_AFTER_SECONDS as u64);
    if !busy && (idle_for >= Duration::from_secs(UPDATE_IDLE_SECONDS as u64) || since_ready >= drain_after) {
        return ApplyAction::Apply;
    }
    if busy && since_ready >= drain_after {
        return ApplyAction::BeginDraining;
    }
    ApplyAction::Wait
}

pub fn percent_encode_version(version: &str) -> String {
    version.replace('+', "%2B")
}

/// Downloads to staging, resuming by range, then verifies the whole file. A mismatch deletes it.
pub async fn download(http: &HttpClient, base: &str, identity: &ClientIdentity, manifest: &Manifest, paths: &Paths, progress: impl Fn(u64)) -> Result<PathBuf, Failure> {
    if !valid_version(&manifest.version) || !valid_digest(&manifest.sha256) || manifest.size <= 0 || manifest.size as u64 > MAX_PAYLOAD_BYTES {
        return Err(Failure::new(codes::UPDATE_FAILED, "The update offer is malformed."));
    }
    if manifest.format != "executable" {
        return Err(Failure::new(codes::UPDATE_BLOCKED, format!("Update format {:?} is not supported by this version.", manifest.format)));
    }
    let expected = manifest.size as u64;
    ensure_private_dir(&paths.staging())?;
    remove_other_staged(paths, &manifest.version);
    let partial = paths.staging().join(format!("{}.part", manifest.version));
    let existing = std::fs::metadata(&partial).map(|m| m.len()).unwrap_or(0);
    let mut from = if existing > expected { 0 } else { existing };
    if from < expected {
        let path = format!("/api/companion/updates/{}/{}/{}", percent_encode_version(&manifest.version), crate::platform::OS_NAME, crate::platform::ARCH);
        let response = http.get_range(base, &path, Some(identity), (from > 0).then_some(from)).await?;
        let status = response.status;
        if status == StatusCode::OK {
            from = 0;
        } else if status != StatusCode::PARTIAL_CONTENT {
            return Err(error_from(response).await);
        }
        let mut file = std::fs::OpenOptions::new().create(true).write(true).truncate(from == 0).append(from > 0).open(&partial).map_err(|e| Failure::io("update staging", e))?;
        let mut body = response.body;
        let mut written = from;
        loop {
            let frame = tokio::time::timeout(crate::http::REQUEST_TIMEOUT, body.frame()).await.map_err(|_| Failure::retryable(codes::SERVER_UNREACHABLE, "The update download stalled."))?;
            let Some(frame) = frame else { break };
            let frame = frame.map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("The update download failed: {e}")))?;
            if let Ok(data) = frame.into_data() {
                written += data.len() as u64;
                if written > expected {
                    drop(file);
                    let _ = std::fs::remove_file(&partial);
                    return Err(Failure::new(codes::UPDATE_FAILED, "The update is larger than its manifest says."));
                }
                file.write_all(&data).map_err(|e| Failure::io("update staging", e))?;
                progress(written);
            }
        }
        file.sync_all().map_err(|e| Failure::io("update staging", e))?;
        if written < expected {
            return Err(Failure::retryable(codes::SERVER_UNREACHABLE, format!("The update download stopped at {written} of {expected} bytes.")));
        }
    }
    let staged = partial.clone();
    let digest = tokio::task::spawn_blocking(move || crate::artifacts::digest_file(&staged)).await.map_err(|e| Failure::io("update digest", e))?.map_err(|e| Failure::io("update digest", e))?;
    if digest.0 != expected || !digest.1.eq_ignore_ascii_case(&manifest.sha256) {
        let _ = std::fs::remove_file(&partial);
        return Err(Failure::new(codes::UPDATE_FAILED, "The downloaded update does not match its digest or size."));
    }
    Ok(partial)
}

/// Counted separately from the artifact quota, and bounded to one version at a time.
fn remove_other_staged(paths: &Paths, keep: &str) {
    let keep = format!("{keep}.part");
    if let Ok(reader) = std::fs::read_dir(paths.staging()) {
        for entry in reader.flatten() {
            if entry.file_name().to_string_lossy() != keep {
                let _ = std::fs::remove_file(entry.path());
            }
        }
    }
}

/// Writes the payload into its versioned slot, makes it runnable and proves that it runs. A slot
/// that cannot run is `update_blocked`: never bypass the protection that stopped it (spec 18.1).
pub fn install_slot(paths: &Paths, version: &str, staged: &Path) -> Result<(), Failure> {
    let slot = paths.slot(version);
    let parent = slot.parent().ok_or_else(|| Failure::io("update slot", "no parent"))?;
    ensure_private_dir(parent)?;
    let temp = parent.join(format!("{EXE_NAME}.tmp"));
    std::fs::copy(staged, &temp).map_err(|e| Failure::io("update slot", e))?;
    make_runnable(&temp)?;
    std::fs::rename(&temp, &slot).map_err(|e| Failure::io("update slot", e))?;
    if !proves_version(&slot, version) {
        let _ = std::fs::remove_dir_all(parent);
        return Err(Failure::new(codes::UPDATE_BLOCKED, format!("Version {version} cannot run on this computer. The current version stays. {CANNOT_RUN_HINT}")));
    }
    let _ = std::fs::remove_file(staged);
    Ok(())
}

pub fn make_runnable(path: &Path) -> Result<(), Failure> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o755)).map_err(|e| Failure::io("update slot", e))?;
    }
    #[cfg(not(unix))]
    let _ = path;
    Ok(())
}

/// A file that is not a program makes Windows raise a modal dialog, "Unsupported 16-Bit Application", from
/// inside CreateProcess, which then waits for a person: a device left offline by a bad update, until someone
/// clicks OK. For this thread only, so that what an agent starts later does not inherit it.
#[cfg(windows)]
struct NoSystemDialogs(u32);

#[cfg(windows)]
impl NoSystemDialogs {
    fn new() -> Self {
        use windows_sys::Win32::System::Diagnostics::Debug::{SEM_FAILCRITICALERRORS, SEM_NOOPENFILEERRORBOX, SetThreadErrorMode};
        let mut previous = 0u32;
        // SAFETY: `previous` is a valid out pointer. A failure leaves the mode as it was, and only the dialog returns.
        unsafe { SetThreadErrorMode(SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX, &mut previous) };
        Self(previous)
    }
}

#[cfg(windows)]
impl Drop for NoSystemDialogs {
    fn drop(&mut self) {
        // SAFETY: a null old mode is permitted.
        unsafe { windows_sys::Win32::System::Diagnostics::Debug::SetThreadErrorMode(self.0, std::ptr::null_mut()) };
    }
}

/// Starts a version. Linux runs no file that is open for writing, and a program being started elsewhere in this process,
/// such as an agent's command, holds every file this one had open until it runs. That is over in moments, and a version
/// must not be marked bad for it.
fn start(command: &mut std::process::Command) -> std::io::Result<std::process::Child> {
    let until = Instant::now() + BUSY_WAIT;
    loop {
        match command.spawn() {
            Err(error) if error.kind() == std::io::ErrorKind::ExecutableFileBusy && Instant::now() < until => std::thread::sleep(Duration::from_millis(20)),
            started => return started,
        }
    }
}

fn proves_version(slot: &Path, version: &str) -> bool {
    #[cfg(windows)]
    let _no_dialogs = NoSystemDialogs::new();
    let Ok(mut child) = start(std::process::Command::new(slot).arg("print-version").stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::null())) else { return false };
    let deadline = Instant::now() + RUNNABLE_CHECK;
    loop {
        match child.try_wait() {
            Ok(Some(status)) => {
                if !status.success() {
                    return false;
                }
                let mut text = String::new();
                if let Some(mut out) = child.stdout.take() {
                    use std::io::Read;
                    let _ = out.read_to_string(&mut text);
                }
                return text.trim() == version;
            }
            Ok(None) if Instant::now() >= deadline => {
                let _ = child.kill();
                let _ = child.wait();
                return false;
            }
            Ok(None) => std::thread::sleep(Duration::from_millis(50)),
            Err(_) => return false,
        }
    }
}

// ---- Launcher ------------------------------------------------------------------------------

/// What a version under test reports (spec 18.1). A clean "server unreachable" counts as healthy, so
/// a Harness outage cannot cause a false rollback.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct HealthReport {
    pub version: String,
    pub pid: u32,
    /// `connected`, `server_unreachable` or `rejected`.
    pub state: String,
    #[serde(default)]
    pub reason: Option<String>,
}

pub fn write_health(paths: &Paths, version: &str, state: &str, reason: Option<&str>) -> Result<(), Failure> {
    write_json(&paths.health_report(), &HealthReport { version: version.to_string(), pid: std::process::id(), state: state.to_string(), reason: reason.map(str::to_string) })
}

#[derive(Debug, PartialEq, Eq)]
pub enum LauncherOutcome {
    /// Started the current version; there was no update to check.
    Started(String),
    /// The pending version reported healthy and is now current.
    Promoted(String),
    /// The pending version failed; the previous one was restored and started.
    RolledBack { version: String, reason: String, restored: Option<String> },
    /// Nothing runnable is installed.
    NothingInstalled,
}

/// What a launch is to show: nothing beside the tray, or Harness, at a conversation if one is named.
pub type Opening = Option<Option<String>>;

/// The arguments that carry it from the launcher to the app, and from one version to the next.
pub fn opening_arguments(opening: &Opening) -> Vec<&str> {
    opening.iter().flat_map(|conversation| std::iter::once("--open").chain(conversation.as_deref())).collect()
}

/// Reads `--open [conversation]`. On Windows a clicked notification passes the whole link (`OPEN_SCHEME`). Any other word is no
/// conversation: a page can open such a link too, and then Harness opens and nothing else happens.
pub fn read_opening(arguments: &[String]) -> Opening {
    let at = arguments.iter().position(|argument| argument == "--open")?;
    let word = arguments.get(at + 1).map(|word| word.strip_prefix(harness_companion_ui::OPEN_SCHEME).unwrap_or(word));
    Some(word.filter(|word| harness_companion_chat::is_conversation(word)).map(str::to_owned))
}

fn spawn_detached(slot: &Path, opening: &Opening) -> std::io::Result<std::process::Child> {
    #[cfg(windows)]
    let _no_dialogs = NoSystemDialogs::new();
    let mut command = std::process::Command::new(slot);
    command.arg("app").args(opening_arguments(opening)).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        command.process_group(0);
    }
    start(&mut command)
}

/// Held for as long as one launcher works; the next one waits here.
pub fn launcher_turn(paths: &Paths) -> Result<std::fs::File, Failure> {
    let open = || {
        let file = std::fs::OpenOptions::new().create(true).truncate(false).write(true).open(paths.data.join("launcher.lock"))?;
        file.lock().map(|()| file)
    };
    ensure_private_dir(&paths.data)?;
    open().map_err(|e| Failure::io("launcher lock", e))
}

/// The launcher's whole job (spec 18.1): start the current version, check a pending one, then exit.
/// It never monitors the running app and never restarts it, so an intentional Exit stays stopped.
pub fn run_launcher(paths: &Paths, health_deadline: Duration, opening: &Opening) -> Result<LauncherOutcome, Failure> {
    let mut record = UpdateRecord::load(paths)?;
    remove_aside(paths);
    if let Some(version) = record.pending.clone() {
        return check_pending(paths, &mut record, &version, health_deadline, opening);
    }
    let Some(current) = record.current.clone() else { return Ok(LauncherOutcome::NothingInstalled) };
    spawn_detached(&paths.slot(&current), opening).map_err(|e| Failure::new(codes::UPDATE_BLOCKED, format!("Version {current} could not start: {e}")))?;
    Ok(LauncherOutcome::Started(current))
}

pub fn default_health_deadline() -> Duration {
    Duration::from_secs(UPDATE_HEALTH_SECONDS as u64)
}

fn check_pending(paths: &Paths, record: &mut UpdateRecord, version: &str, deadline: Duration, opening: &Opening) -> Result<LauncherOutcome, Failure> {
    let _ = std::fs::remove_file(paths.health_report());
    let outcome = watch_candidate(paths, version, deadline, opening);
    match outcome {
        Ok(()) => {
            let old = record.current.take();
            record.current = Some(version.to_string());
            record.previous = old;
            record.pending = None;
            record.ready = None;
            record.failure = None;
            if record.replace_launcher {
                replace_launcher(paths, version)?;
                record.replace_launcher = false;
            }
            record.save(paths)?;
            prune_slots(paths, record);
            let _ = std::fs::remove_file(paths.health_report());
            Ok(LauncherOutcome::Promoted(version.to_string()))
        }
        Err(reason) => {
            record.pending = None;
            record.ready = None;
            record.replace_launcher = false;
            record.bad.retain(|b| b.version != version);
            record.bad.push(BadVersion { version: version.to_string(), reason: reason.clone() });
            // Enough history to prevent a retry loop; the parent offers one version at a time.
            let excess = record.bad.len().saturating_sub(8);
            record.bad.drain(..excess);
            record.failure = Some(UpdateFailure { code: codes::UPDATE_FAILED.to_string(), version: version.to_string(), reason: reason.clone() });
            record.save(paths)?;
            let _ = std::fs::remove_dir_all(paths.slot(version).parent().unwrap_or(Path::new("")));
            let _ = std::fs::remove_file(paths.health_report());
            let restored = record.current.clone();
            if let Some(current) = &restored {
                spawn_detached(&paths.slot(current), opening).map_err(|e| Failure::new(codes::UPDATE_BLOCKED, format!("Version {current} could not start: {e}")))?;
            }
            Ok(LauncherOutcome::RolledBack { version: version.to_string(), reason, restored })
        }
    }
}

/// Healthy, or the reason it is bad: a crash, a failure to start, no report in time, or a rejection.
fn watch_candidate(paths: &Paths, version: &str, deadline: Duration, opening: &Opening) -> Result<(), String> {
    let mut child = spawn_detached(&paths.slot(version), opening).map_err(|e| format!("It could not start: {e}"))?;
    let until = Instant::now() + deadline;
    loop {
        if let Ok(bytes) = std::fs::read(paths.health_report())
            && let Ok(report) = serde_json::from_slice::<HealthReport>(&bytes)
            && report.version == version
            && report.pid == child.id()
        {
            return match report.state.as_str() {
                "connected" | "server_unreachable" => Ok(()),
                other => {
                    let _ = child.kill();
                    let _ = child.wait();
                    Err(format!("It reported {other}: {}", report.reason.unwrap_or_default()))
                }
            };
        }
        match child.try_wait() {
            Ok(Some(status)) => return Err(format!("It exited before reporting health: {status}.")),
            Ok(None) => {}
            Err(e) => return Err(format!("It could not be observed: {e}")),
        }
        if Instant::now() >= until {
            let _ = child.kill();
            let _ = child.wait();
            return Err(format!("It did not report health within {} seconds.", deadline.as_secs()));
        }
        std::thread::sleep(Duration::from_millis(100));
    }
}

/// Keeps exactly two slots: current and previous.
pub fn prune_slots(paths: &Paths, record: &UpdateRecord) {
    let Ok(reader) = std::fs::read_dir(paths.versions()) else { return };
    for entry in reader.flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        let keep = record.current.as_deref() == Some(&name) || record.previous.as_deref() == Some(&name) || record.pending.as_deref() == Some(&name) || record.ready.as_ref().is_some_and(|r| r.version == name);
        if !keep {
            let _ = std::fs::remove_dir_all(entry.path());
        }
    }
}

/// Only when the manifest says the launcher contract changed; by rename-aside, because Windows
/// cannot overwrite a running executable.
fn replace_launcher(paths: &Paths, version: &str) -> Result<(), Failure> {
    let launcher = paths.launcher();
    #[cfg(windows)]
    let aside = launcher.with_extension("old");
    let temp = launcher.with_extension("new");
    std::fs::copy(paths.slot(version), &temp).map_err(|e| Failure::io("launcher", e))?;
    make_runnable(&temp)?;
    // A rename over it is atomic where the system allows that, so no moment has no launcher.
    #[cfg(unix)]
    return std::fs::rename(&temp, &launcher).map_err(|e| Failure::io("launcher", e));
    #[cfg(windows)]
    {
        let _ = std::fs::remove_file(&aside);
        if launcher.exists() {
            std::fs::rename(&launcher, &aside).map_err(|e| Failure::io("launcher", e))?;
        }
        if let Err(error) = std::fs::rename(&temp, &launcher) {
            let _ = std::fs::rename(&aside, &launcher);
            return Err(Failure::io("launcher", error));
        }
        Ok(())
    }
}

fn remove_aside(paths: &Paths) {
    let _ = std::fs::remove_file(paths.launcher().with_extension("old"));
}

#[cfg(all(test, windows))]
mod windows_tests {
    use super::*;

    /// On a thread with a limit, because without the fix this does not return until a person clicks OK.
    fn fails_in_time(work: impl FnOnce() -> bool + Send + 'static) {
        let (sender, receiver) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let _ = sender.send(work());
        });
        assert!(receiver.recv_timeout(Duration::from_secs(15)).expect("a system dialog held this up"), "it should have refused");
    }

    #[test]
    fn a_slot_that_is_not_a_program_fails_at_once_with_no_dialog() {
        let root = std::env::temp_dir().join(format!("hc-notprogram-{}", std::process::id()));
        std::fs::create_dir_all(&root).unwrap();
        let path = root.join("harness-companion.exe");
        let bytes: Vec<u8> = (0..4096u32).map(|i| (i.wrapping_mul(2654435761) >> 24) as u8).collect();
        std::fs::write(&path, bytes).unwrap();
        let (first, second) = (path.clone(), path.clone());
        fails_in_time(move || spawn_detached(&first, &None).is_err());
        fails_in_time(move || !proves_version(&second, "1.0.0"));
        let _ = std::fs::remove_dir_all(&root);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(unix)]
    fn paths() -> (Paths, PathBuf) {
        let root = std::env::temp_dir().join(format!("harness-update-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&root).unwrap();
        let paths = Paths::under(&root);
        std::fs::create_dir_all(&paths.data).unwrap();
        (paths, root)
    }

    // No moment without a launcher: startup entries point at it.
    #[cfg(unix)]
    #[test]
    fn a_launcher_is_replaced_in_one_step_while_it_runs() {
        let (paths, root) = paths();
        std::fs::create_dir_all(paths.slot("2").parent().unwrap()).unwrap();
        std::fs::write(paths.launcher(), b"old").unwrap();
        let running = std::fs::File::open(paths.launcher()).unwrap();
        std::fs::write(paths.slot("2"), b"new").unwrap();
        replace_launcher(&paths, "2").unwrap();
        assert_eq!(std::fs::read(paths.launcher()).unwrap(), b"new");
        drop(running);
        assert!(!paths.launcher().with_extension("new").exists());
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn version_and_digest_validation_keep_server_text_out_of_paths() {
        for good in ["0.1.0", "0.1.0+abcdef012345", "1.2.3-rc.1"] {
            assert!(valid_version(good), "{good}");
        }
        for bad in ["", "..", "../x", "a/b", "a\\b", ".hidden", "a..b", &"x".repeat(65)] {
            assert!(!valid_version(bad), "{bad}");
        }
        assert!(valid_digest(&"a".repeat(64)));
        assert!(!valid_digest(&"a".repeat(63)));
        assert!(!valid_digest(&"g".repeat(64)));
    }

    #[test]
    fn offers_follow_the_parent_including_downgrades_and_skip_bad_versions() {
        let mut record = UpdateRecord::default();
        assert!(wants_offer(&record, "2.0.0", "1.0.0"), "a lower version from the parent is authoritative");
        assert!(!wants_offer(&record, "2.0.0", "2.0.0"));
        record.bad.push(BadVersion { version: "3.0.0".into(), reason: "crash".into() });
        assert!(!wants_offer(&record, "2.0.0", "3.0.0"), "no retry loop on a bad version");
        record.ready = Some(ReadyVersion { version: "4.0.0".into(), ready_at: 0, replace_launcher: false });
        assert!(!wants_offer(&record, "2.0.0", "4.0.0"));
    }

    #[test]
    fn a54_apply_waits_for_idle_then_drains() {
        let minute = Duration::from_secs(60);
        let two_hours = Duration::from_secs(7200);
        assert_eq!(plan_apply(true, false, Duration::ZERO, minute), ApplyAction::Wait, "a running job finishes first");
        assert_eq!(plan_apply(false, false, Duration::from_secs(59), minute), ApplyAction::Wait, "not idle for a minute yet");
        assert_eq!(plan_apply(false, false, minute, Duration::ZERO), ApplyAction::Apply);
        assert_eq!(plan_apply(true, false, Duration::ZERO, two_hours), ApplyAction::BeginDraining);
        assert_eq!(plan_apply(false, false, Duration::ZERO, two_hours), ApplyAction::Apply, "draining finishes as soon as work does");
        let almost = WINDOW_HOLD - minute;
        assert_eq!(plan_apply(false, true, almost, almost), ApplyAction::Wait, "an open window may hold an unsent message");
        assert_eq!(plan_apply(true, true, Duration::ZERO, almost), ApplyAction::Wait, "refusing work would not bring the update nearer");
        assert_eq!(plan_apply(false, true, minute, WINDOW_HOLD), ApplyAction::Apply, "but not for longer than a day");
    }

    #[test]
    fn a_launch_opens_harness_and_at_most_a_conversation() {
        let id = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11";
        let read = |words: &[&str]| read_opening(&words.iter().map(|word| word.to_string()).collect::<Vec<_>>());
        assert_eq!(read(&[]), None);
        assert_eq!(read(&["--handoff"]), None);
        assert_eq!(read(&["--open"]), Some(None));
        assert_eq!(read(&["--open", id]), Some(Some(id.into())));
        assert_eq!(read(&["--open", &format!("harness-companion:{id}")]), Some(Some(id.into())), "a clicked notification");
        for word in ["harness-companion:open", "harness-companion:../x", "--handoff", "file:///x"] {
            assert_eq!(read(&["--open", word]), Some(None), "{word}");
        }
        for opening in [None, Some(None), Some(Some(id.to_string()))] {
            assert_eq!(read(&opening_arguments(&opening)), opening);
        }
    }

    /// A shell-script slot standing in for a payload: it answers `print-version`, and under `app`
    /// behaves as told. The launcher only needs it to be an executable.
    #[cfg(unix)]
    fn install_script(paths: &Paths, version: &str, app_body: &str) {
        let slot = paths.slot(version);
        std::fs::create_dir_all(slot.parent().unwrap()).unwrap();
        let script = format!("#!/bin/sh\nif [ \"$1\" = print-version ]; then echo {version}; exit 0; fi\n{app_body}\n");
        std::fs::write(&slot, script).unwrap();
        make_runnable(&slot).unwrap();
    }

    #[cfg(unix)]
    fn healthy_body(paths: &Paths, version: &str, state: &str) -> String {
        format!(
            "printf '{{\"version\":\"{version}\",\"pid\":%s,\"state\":\"{state}\"}}' $$ > {report}.t && mv {report}.t {report}\nsleep 1\n",
            report = paths.health_report().display()
        )
    }

    #[cfg(unix)]
    #[test]
    fn a42_healthy_pending_version_is_promoted_and_slots_pruned_to_two() {
        let (paths, root) = paths();
        install_script(&paths, "1.0.0", "exit 0");
        install_script(&paths, "0.9.0", "exit 0");
        install_script(&paths, "2.0.0", &healthy_body(&paths, "2.0.0", "connected"));
        UpdateRecord { current: Some("1.0.0".into()), previous: Some("0.9.0".into()), pending: Some("2.0.0".into()), ..Default::default() }.save(&paths).unwrap();
        let outcome = run_launcher(&paths, Duration::from_secs(20), &None).unwrap();
        assert_eq!(outcome, LauncherOutcome::Promoted("2.0.0".into()));
        let record = UpdateRecord::load(&paths).unwrap();
        assert_eq!((record.current.as_deref(), record.previous.as_deref(), record.pending.as_deref()), (Some("2.0.0"), Some("1.0.0"), None));
        assert!(paths.slot("2.0.0").exists() && paths.slot("1.0.0").exists());
        assert!(!paths.slot("0.9.0").exists(), "exactly two slots remain");
        let _ = std::fs::remove_dir_all(&root);
    }

    #[cfg(unix)]
    #[test]
    fn a_harness_outage_is_not_a_false_rollback() {
        let (paths, root) = paths();
        install_script(&paths, "1.0.0", "exit 0");
        install_script(&paths, "2.0.0", &healthy_body(&paths, "2.0.0", "server_unreachable"));
        UpdateRecord { current: Some("1.0.0".into()), pending: Some("2.0.0".into()), ..Default::default() }.save(&paths).unwrap();
        assert_eq!(run_launcher(&paths, Duration::from_secs(20), &None).unwrap(), LauncherOutcome::Promoted("2.0.0".into()));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[cfg(unix)]
    #[test]
    fn a53_crash_timeout_and_rejection_roll_back_and_mark_bad() {
        type Case = (&'static str, Box<dyn Fn(&Paths) -> String>, Duration);
        let cases: Vec<Case> = vec![
            ("crash", Box::new(|_| "exit 3".to_string()), Duration::from_secs(20)),
            ("timeout", Box::new(|_| "sleep 30".to_string()), Duration::from_millis(400)),
            ("rejected", Box::new(|p| healthy_body(p, "2.0.0", "rejected")), Duration::from_secs(20)),
        ];
        for (name, body, deadline) in cases {
            let (paths, root) = paths();
            let marker = root.join("restored");
            install_script(&paths, "1.0.0", &format!("touch {}", marker.display()));
            install_script(&paths, "2.0.0", &body(&paths));
            UpdateRecord { current: Some("1.0.0".into()), pending: Some("2.0.0".into()), ..Default::default() }.save(&paths).unwrap();
            let outcome = run_launcher(&paths, deadline, &None).unwrap();
            let LauncherOutcome::RolledBack { version, restored, .. } = outcome else { panic!("{name}: {outcome:?}") };
            assert_eq!((version.as_str(), restored.as_deref()), ("2.0.0", Some("1.0.0")), "{name}");
            let record = UpdateRecord::load(&paths).unwrap();
            assert_eq!(record.current.as_deref(), Some("1.0.0"), "{name}");
            assert_eq!(record.pending, None, "{name}");
            assert!(record.is_bad("2.0.0"), "{name}");
            assert_eq!(record.failure.as_ref().unwrap().code, codes::UPDATE_FAILED, "{name}");
            assert!(!wants_offer(&record, "1.0.0", "2.0.0"), "{name}: no retry loop");
            // The restored version really started.
            let until = Instant::now() + Duration::from_secs(5);
            while !marker.exists() && Instant::now() < until {
                std::thread::sleep(Duration::from_millis(20));
            }
            assert!(marker.exists(), "{name}: previous version started");
            let _ = std::fs::remove_dir_all(&root);
        }
    }

    #[cfg(unix)]
    #[test]
    fn launcher_without_a_pending_version_only_starts_current_and_exits() {
        let (paths, root) = paths();
        let marker = root.join("ran");
        install_script(&paths, "1.0.0", &format!("echo \"$*\" > {marker}.t && mv {marker}.t {marker}\nsleep 5", marker = marker.display()));
        UpdateRecord { current: Some("1.0.0".into()), ..Default::default() }.save(&paths).unwrap();
        let started = Instant::now();
        assert_eq!(run_launcher(&paths, Duration::from_secs(60), &Some(None)).unwrap(), LauncherOutcome::Started("1.0.0".into()));
        assert!(started.elapsed() < Duration::from_secs(2), "the launcher does not wait on the running app");
        while !marker.exists() && started.elapsed() < Duration::from_secs(10) {
            std::thread::sleep(Duration::from_millis(20));
        }
        assert_eq!(std::fs::read_to_string(&marker).unwrap(), "app --open\n");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// What a program started at the same moment does to a slot that was just written.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_slot_still_open_for_writing_is_tried_again_not_marked_bad() {
        let (paths, root) = paths();
        install_script(&paths, "2.0.0", "exit 0");
        let writing = std::fs::OpenOptions::new().append(true).open(paths.slot("2.0.0")).unwrap();
        let busy = std::process::Command::new(paths.slot("2.0.0")).spawn().unwrap_err();
        assert_eq!(busy.kind(), std::io::ErrorKind::ExecutableFileBusy);
        let closes = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(200));
            drop(writing);
        });
        assert!(proves_version(&paths.slot("2.0.0"), "2.0.0"));
        closes.join().unwrap();
        let _ = std::fs::remove_dir_all(&root);
    }

    #[cfg(unix)]
    #[test]
    fn install_slot_blocks_a_payload_that_cannot_run_or_lies_about_its_version() {
        let (paths, root) = paths();
        let staged = root.join("staged");
        std::fs::write(&staged, "#!/bin/sh\nexit 1\n").unwrap();
        assert_eq!(install_slot(&paths, "2.0.0", &staged).unwrap_err().code, codes::UPDATE_BLOCKED);
        assert!(!paths.slot("2.0.0").exists());
        std::fs::write(&staged, "#!/bin/sh\necho 9.9.9\n").unwrap();
        assert_eq!(install_slot(&paths, "2.0.0", &staged).unwrap_err().code, codes::UPDATE_BLOCKED);
        std::fs::write(&staged, "#!/bin/sh\necho 2.0.0\n").unwrap();
        install_slot(&paths, "2.0.0", &staged).unwrap();
        assert!(paths.slot("2.0.0").exists());
        assert!(!staged.exists(), "the staged copy is gone once the slot exists");
        let _ = std::fs::remove_dir_all(&root);
    }
}
