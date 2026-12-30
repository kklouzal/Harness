//! The state changes: the scheduled run, the elevated trust step and trust removal.
use crate::cert::Cert;
use crate::ledger::{InstanceEntry, Ledger, RootEntry};
use crate::store::{MachineStore, Removal};
use crate::validate::{self, Plan};
use crate::{MachinePaths, spool};
use base64::Engine;

/// What one scheduled run did, for its log line. Never contains document contents.
#[derive(Debug, Default)]
pub struct RunReport {
    pub added: Vec<String>,
    pub removed: Vec<String>,
    /// Owned roots that left the ledger while their certificate stays: it carries no mark of this
    /// helper, so this helper did not install it (store.rs).
    pub kept: Vec<String>,
    pub refused: Vec<(String, String)>,
}

/// What `trust-remove` did.
#[derive(Debug, Default)]
pub struct RemoveReport {
    pub removed: Vec<String>,
    /// Owned entries whose certificate carries no mark of this helper: the certificate stays, and the
    /// ledger keeps the entry as one this product does not own.
    pub kept: Vec<String>,
}

/// One writer of the ledger at a time: the scheduled helper and an elevated setup both load, change
/// and save it, and a lost entry here is a root nobody owns. Released when dropped.
struct LedgerLock {
    _file: Option<std::fs::File>,
}

const LEDGER_LOCK_WAIT: std::time::Duration = std::time::Duration::from_secs(30);

fn lock_ledger(paths: &MachinePaths) -> Result<LedgerLock, String> {
    let Some(parent) = paths.ledger.parent().filter(|parent| parent.is_dir()) else { return Ok(LedgerLock { _file: None }) };
    platform::require_machine_owned(parent)?;
    let file = platform::open_lock(&parent.join("trust-ledger.lock"))?;
    let deadline = std::time::Instant::now() + LEDGER_LOCK_WAIT;
    loop {
        match file.try_lock() {
            Ok(()) => return Ok(LedgerLock { _file: Some(file) }),
            Err(std::fs::TryLockError::WouldBlock) if std::time::Instant::now() < deadline => std::thread::sleep(std::time::Duration::from_millis(100)),
            Err(std::fs::TryLockError::WouldBlock) => return Err("another trust step holds the ledger".into()),
            Err(std::fs::TryLockError::Error(e)) => return Err(format!("ledger lock: {e}")),
        }
    }
}

/// A file only machine rights write, such as the ledger, or `None` when there is none. On Windows it
/// must be the machine's own, and only the machine may change it or add to its directory: one an
/// ordinary user made, may write or could have put there decides nothing here.
pub(crate) fn read_machine_file(path: &std::path::Path, limit: u64) -> Result<Option<Vec<u8>>, String> {
    platform::read_machine_file(path, limit)
}

/// Atomic replacement of a file only machine rights write, made with the machine as its owner.
pub(crate) fn write_machine_file(path: &std::path::Path, bytes: &[u8]) -> std::io::Result<()> {
    platform::write_machine_file(path, bytes)
}

/// What a failed open (`changing` false), replacement or removal of the ledger says. Every local
/// user may read the ledger, so another program can hold it open: Windows then refuses to open it
/// with a sharing violation, and to replace or remove it with access denied, and neither names the
/// cause. Access denied on opening it is the file's own permissions, not a holder, and keeps its
/// text. The operation still fails as before; only its message changes.
pub(crate) fn ledger_file_error(path: &std::path::Path, error: &std::io::Error, changing: bool) -> String {
    held_open_message(path, error, cfg!(windows), changing).unwrap_or_else(|| error.to_string())
}

/// Windows' ERROR_ACCESS_DENIED and ERROR_SHARING_VIOLATION (pinned to windows-sys in its platform
/// module). Elsewhere these numbers are other errors.
const ACCESS_DENIED: i32 = 5;
const SHARING_VIOLATION: i32 = 32;

fn held_open_message(path: &std::path::Path, error: &std::io::Error, windows: bool, changing: bool) -> Option<String> {
    let held = windows && (error.raw_os_error() == Some(SHARING_VIOLATION) || changing && error.raw_os_error() == Some(ACCESS_DENIED));
    held.then(|| format!("another program has the trust ledger ({}) open. Close that program and run setup again.", path.display()))
}

/// The ledger's directory, which may not exist yet. One that does must already be the machine's, or
/// it may have been planted with its contents before anything here ran. A new one is created with its
/// owner and permissions in one step, so nobody can add anything to it first.
pub(crate) fn ensure_machine_directory(directory: &std::path::Path) -> Result<(), String> {
    match std::fs::symlink_metadata(directory) {
        Ok(_) => platform::require_machine_owned(directory),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => platform::create_data_directory(directory),
        Err(e) => Err(format!("{}: {e}", directory.display())),
    }
}

/// The helper's one scheduled job. With no ledger there is nothing it may authorize against.
pub fn run(paths: &MachinePaths, store: &mut dyn MachineStore, now: i64) -> Result<RunReport, String> {
    let _lock = lock_ledger(paths)?;
    let mut report = RunReport::default();
    let Some(mut ledger) = Ledger::load(&paths.ledger)? else { return Ok(report) };
    adopt_earlier_roots(&ledger, store)?;
    // A root still pending is installed only by what may install it: a document validated below, or
    // the elevated step for the roots a person approved. The ledger's word alone installs nothing.
    let mut changed = false;

    let scan = spool::read_spool(&paths.spool)?;
    report.refused = scan.refused;
    for file in scan.files {
        let plan = {
            let view = &*store;
            validate::plan_document(&file.bytes, &ledger, now, &|der| view.contains(der).unwrap_or(false))
        };
        match plan {
            Ok(plan) if plan.is_empty() => {}
            Ok(plan) => {
                apply_plan(paths, &mut ledger, store, plan, &mut report)?;
                changed = true;
            }
            Err(reason) => report.refused.push((file.name, reason)),
        }
    }
    for (instance, fingerprint) in validate::expired_roots(&ledger, now) {
        remove_root(&mut ledger, store, &instance, &fingerprint, &mut report)?;
        changed = true;
    }
    if changed {
        commit(paths, &mut ledger, store)?;
    }
    Ok(report)
}

fn apply_plan(paths: &MachinePaths, ledger: &mut Ledger, store: &mut dyn MachineStore, plan: Plan, report: &mut RunReport) -> Result<(), String> {
    // Record the intent first. After a crash the entry stays pending, and the next run finishes it when
    // the spooled document validates it again, which the companion keeps there until the ledger's
    // generation reaches it.
    for add in &plan.add {
        let predated = store.contains(&add.root.der)?;
        let instance = ledger.instance_mut(&add.instance_id).ok_or("instance vanished from the ledger")?;
        if !instance.roots.iter().any(|r| r.fingerprint_sha256 == add.root.fingerprint) {
            instance.roots.push(root_entry(&add.root, add.generation, !predated, String::new(), !predated));
        }
    }
    ledger.save(&paths.ledger)?;
    for add in &plan.add {
        let instance = ledger.instance_mut(&add.instance_id).ok_or("instance vanished from the ledger")?;
        if let Some(root) = instance.roots.iter_mut().find(|r| r.fingerprint_sha256 == add.root.fingerprint) {
            if root.pending {
                root.store_entry = store.add(&add.root.der, &add.root.fingerprint)?;
                root.pending = false;
            }
            instance.generation = instance.generation.max(add.generation);
        }
        report.added.push(add.root.fingerprint.clone());
    }
    for (instance, fingerprint) in &plan.retire {
        remove_root(ledger, store, instance, fingerprint, report)?;
    }
    Ok(())
}

fn root_entry(root: &Cert, generation: i64, owned: bool, store_entry: String, pending: bool) -> RootEntry {
    RootEntry {
        fingerprint_sha256: root.fingerprint.clone(),
        generation,
        certificate_der_b64: base64::engine::general_purpose::STANDARD.encode(&root.der),
        not_after: root.not_after,
        owned,
        store_entry,
        pending,
    }
}

/// Takes a root out of the ledger and, when this helper installed it, out of the store.
fn remove_root(ledger: &mut Ledger, store: &mut dyn MachineStore, instance: &str, fingerprint: &str, report: &mut RunReport) -> Result<(), String> {
    let entry = ledger.instance_mut(instance).ok_or("instance vanished from the ledger")?;
    if let Some(position) = entry.roots.iter().position(|r| r.fingerprint_sha256 == fingerprint) {
        let root = &entry.roots[position];
        let kept = root.owned && store.remove(&root.der()?, &root.store_entry)? == Removal::Unmarked;
        entry.roots.remove(position);
        (if kept { &mut report.kept } else { &mut report.removed }).push(fingerprint.to_string());
    }
    Ok(())
}

/// Roots an earlier release installed carry no mark, and removal needs one. While no certificate in the
/// store carries a mark, this helper has added and adopted nothing yet, so every owned root the ledger
/// lists as installed came from an earlier release: they are marked as such, before anything here adds
/// the first mark, and stay removable through the ledger as before. Without this, an upgrade would
/// strand them. Once a mark exists, an unmarked certificate the ledger lists is never removed, so a
/// ledger entry written later cannot remove a root this helper did not install. A ledger an earlier
/// release already accepted cannot be told apart, and its owned entries are adopted with the rest.
fn adopt_earlier_roots(ledger: &Ledger, store: &mut dyn MachineStore) -> Result<(), String> {
    let earlier = ledger.instances.iter().flat_map(|i| i.roots.iter()).filter(|r| r.owned && !r.pending).map(RootEntry::der).collect::<Result<Vec<_>, _>>()?;
    if earlier.is_empty() || !store.predates_marking()? {
        return Ok(());
    }
    for der in &earlier {
        store.adopt(der)?;
    }
    Ok(())
}

fn commit(paths: &MachinePaths, ledger: &mut Ledger, store: &mut dyn MachineStore) -> Result<(), String> {
    let (policy, conflicts) = store.commit(&ledger.all_root_ders())?;
    ledger.policy_files = policy;
    ledger.policy_conflicts = conflicts;
    ledger.save(&paths.ledger)
}

/// One root from the setup binary's own trailer or a user-confirmed registration file.
pub struct TrustApply<'a> {
    pub instance_id: &'a str,
    /// Ascending; the last one is `generation`.
    pub roots_der: &'a [Vec<u8>],
    pub generation: i64,
}

/// The elevated trust step (spec 11.1): changes only these certificates and the owned policy.
pub fn trust_apply(paths: &MachinePaths, store: &mut dyn MachineStore, request: &TrustApply<'_>, now: i64) -> Result<(), String> {
    let _lock = lock_ledger(paths)?;
    let mut parsed = Vec::with_capacity(request.roots_der.len());
    if request.roots_der.is_empty() {
        return Err("the setup carries no root".into());
    }
    for der in request.roots_der {
        let root = Cert::parse(der)?;
        if !root.is_p256 || !root.is_ca || !root.self_signed() || !root.valid_at(now) {
            return Err("the setup's root is not a valid self-signed P-256 CA".into());
        }
        parsed.push(root);
    }
    let mut ledger = Ledger::load(&paths.ledger)?.unwrap_or_else(Ledger::empty);
    adopt_earlier_roots(&ledger, store)?;
    ledger.helper_contract = harness_companion_protocol::TRUST_HELPER_CONTRACT;
    if ledger.instance(request.instance_id).is_none() {
        ledger.instances.push(InstanceEntry { instance_id: request.instance_id.to_string(), generation: request.generation, roots: Vec::new() });
    }
    let current = ledger.instance(request.instance_id).map(|i| i.generation).unwrap_or(request.generation);
    if request.generation < current {
        return Err(format!("trust generation {} is older than the installed generation {current}", request.generation));
    }
    let count = parsed.len() as i64;
    let mut additions = Vec::new();
    for (index, root) in parsed.iter().enumerate() {
        let generation = request.generation - (count - 1 - index as i64);
        let known = ledger.instance(request.instance_id).is_some_and(|i| i.roots.iter().any(|r| r.fingerprint_sha256 == root.fingerprint));
        if known {
            // Someone removed it from the store since, and a person running setup asks for it back.
            if !store.contains(&root.der)? {
                let instance = ledger.instance_mut(request.instance_id).ok_or("instance missing")?;
                if let Some(entry) = instance.roots.iter_mut().find(|r| r.fingerprint_sha256 == root.fingerprint) {
                    entry.pending = true;
                    entry.owned = true;
                }
            }
            continue;
        }
        let predated = store.contains(&root.der)?;
        additions.push((root, generation, predated));
    }
    // Same two-phase order as the helper's own additions.
    {
        let instance = ledger.instance_mut(request.instance_id).ok_or("instance missing")?;
        for (root, generation, predated) in &additions {
            instance.roots.push(root_entry(root, *generation, !predated, String::new(), !predated));
        }
        instance.generation = request.generation;
    }
    ledger.save(&paths.ledger)?;
    // Only the roots validated above. Anything else pending in the ledger waits for what may install it.
    let instance = ledger.instance_mut(request.instance_id).ok_or("instance missing")?;
    for root in &parsed {
        if let Some(entry) = instance.roots.iter_mut().find(|r| r.pending && r.fingerprint_sha256 == root.fingerprint) {
            entry.store_entry = store.add(&root.der, &root.fingerprint)?;
            entry.pending = false;
        }
    }
    commit(paths, &mut ledger, store)
}

/// `trust-remove` (spec 11.1, 18.3): only exact owned entries that carry this helper's mark; adds nothing.
pub fn trust_remove(paths: &MachinePaths, store: &mut dyn MachineStore) -> Result<RemoveReport, String> {
    let _lock = lock_ledger(paths)?;
    let Some(mut ledger) = Ledger::load(&paths.ledger)? else { return Ok(RemoveReport::default()) };
    adopt_earlier_roots(&ledger, store)?;
    let mut report = RemoveReport::default();
    let RemoveReport { removed, kept } = &mut report;
    let mut failures = Vec::new();
    for instance in &mut ledger.instances {
        instance.roots.retain_mut(|root| {
            if !root.owned {
                return true;
            }
            match root.der().and_then(|der| store.remove(&der, &root.store_entry)) {
                Ok(Removal::Removed | Removal::Absent) => {
                    removed.push(root.fingerprint_sha256.clone());
                    false
                }
                Ok(Removal::Unmarked) => {
                    // In the store, so no longer in flight either: an entry like a predated root's.
                    kept.push(root.fingerprint_sha256.clone());
                    root.owned = false;
                    root.pending = false;
                    true
                }
                Err(reason) => {
                    failures.push(format!("{}: {reason}", root.fingerprint_sha256));
                    true
                }
            }
        });
    }
    ledger.instances.retain(|i| !i.roots.is_empty());
    let (policy, conflicts) = store.commit(&ledger.all_root_ders())?;
    ledger.policy_files = policy;
    ledger.policy_conflicts = conflicts;
    if ledger.instances.is_empty() {
        match std::fs::remove_file(&paths.ledger) {
            Ok(()) => {}
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(format!("ledger: {}", ledger_file_error(&paths.ledger, &e, true))),
        }
        // The lock goes with the ledger. A writer waiting on it finds no ledger either way.
        if let Some(parent) = paths.ledger.parent() {
            let _ = std::fs::remove_file(parent.join("trust-ledger.lock"));
        }
    } else {
        ledger.save(&paths.ledger)?;
    }
    if !failures.is_empty() {
        return Err(format!("removed {} roots, but could not remove {}", report.removed.len(), failures.join("; ")));
    }
    Ok(report)
}

/// Installs the helper with machine-only write access and registers its schedule (spec 10.3, 11.3).
pub fn install_helper(paths: &MachinePaths, helper: &[u8]) -> Result<(), String> {
    // Before anything is written: a helper that could never change this system's roots is not installed.
    #[cfg(unix)]
    crate::store::Layout::detect()?;
    let parent = paths.helper.parent().ok_or("helper path has no parent")?;
    std::fs::create_dir_all(parent).map_err(|e| format!("{}: {e}", parent.display()))?;
    // First, in its administrator-only directory: a schedule an earlier setup registered then runs this
    // helper, which refuses a ledger it cannot trust, even when the checks below refuse this install.
    crate::write_atomic(&paths.helper, helper, 0o755).map_err(|e| format!("{}: {e}", paths.helper.display()))?;
    #[cfg(windows)]
    remove_retired_images(&paths.helper);
    if let Some(dir) = paths.ledger.parent() {
        ensure_machine_directory(dir)?;
        platform::secure_data_directory(dir)?;
    }
    platform::prepare_spool(&paths.spool)?;
    platform::register_schedule(paths)
}

/// A running helper's image, which Windows cannot delete while it runs: renamed to a name of its own in the same folder
/// (renaming a running image is allowed), and that name queued for deletion at the next boot. The fixed path is free at
/// once, so a reinstall before that boot keeps its new helper; queueing the fixed path itself deleted the reinstalled
/// helper at boot, which left its schedule failing and its roots without a helper to remove them. `tag` keeps two
/// uninstalls before a boot apart. When the deletion cannot be queued, the image is put back: the step fails with the
/// helper where it was, so the removal can run again, instead of leaving a renamed image nothing deletes.
#[cfg(any(windows, test))]
fn retire_running_image(
    helper: &std::path::Path,
    tag: &str,
    rename: impl Fn(&std::path::Path, &std::path::Path) -> std::io::Result<()>,
    delete_at_boot: impl FnOnce(&std::path::Path) -> std::io::Result<()>,
) -> Result<(), String> {
    let mut name = helper.file_name().ok_or("helper path has no file name")?.to_os_string();
    name.push(format!(".retired-{tag}"));
    let retired = helper.with_file_name(name);
    rename(helper, &retired).map_err(|e| format!("{}: {e}", helper.display()))?;
    delete_at_boot(&retired).map_err(|queue| {
        let failure = format!("{}: {queue}", retired.display());
        match rename(&retired, helper) {
            Ok(()) => failure,
            Err(back) => format!("{failure}; it stays under that name ({back}) until the next install removes it"),
        }
    })
}

/// Retired images (`retire_running_image`) that no longer run: one a crash left between its rename and the queued
/// deletion, or whose queued deletion was lost, would otherwise stay for good. Best effort by design: an image that is
/// still running cannot be deleted, and its deletion at boot is still queued.
#[cfg(any(windows, test))]
fn remove_retired_images(helper: &std::path::Path) {
    let (Some(folder), Some(name)) = (helper.parent(), helper.file_name()) else { return };
    let prefix = format!("{}.retired-", name.to_string_lossy());
    let Ok(entries) = std::fs::read_dir(folder) else { return };
    for entry in entries.flatten() {
        if entry.file_name().to_string_lossy().starts_with(&prefix) && entry.file_type().is_ok_and(|kind| kind.is_file()) {
            let _ = std::fs::remove_file(entry.path());
        }
    }
}

/// The outcome of `schtasks /Delete`. Its exit status is 1 both for a task that does not exist and for a refusal
/// such as access denied, and its text is localized, so absence is read from the task's definition file instead:
/// a failed delete with the definition gone is a schedule already removed, anything else a failure to report.
#[cfg(any(windows, test))]
fn schedule_removal_outcome(deleted: bool, definition: std::io::Result<std::fs::Metadata>, stderr: &[u8]) -> Result<(), String> {
    match definition {
        _ if deleted => Ok(()),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(error) => Err(format!("schtasks /Delete failed and the task's state is unknown ({error}): {}", String::from_utf8_lossy(stderr).chars().take(400).collect::<String>())),
        Ok(_) => Err(format!("schtasks /Delete: {}", String::from_utf8_lossy(stderr).chars().take(400).collect::<String>())),
    }
}

/// Removes the schedule and the helper binary. The spool stays empty-or-user-owned: nothing with
/// machine rights deletes files in it.
pub fn uninstall_helper(paths: &MachinePaths) -> Result<(), String> {
    platform::unregister_schedule()?;
    platform::remove_helper_binary(&paths.helper)
}

#[cfg(unix)]
mod platform {
    /// Its parents are root's and nobody else's on the supported systems, so nothing can be planted here.
    pub fn require_machine_owned(_directory: &std::path::Path) -> Result<(), String> {
        Ok(())
    }

    pub fn create_data_directory(directory: &Path) -> Result<(), String> {
        std::fs::create_dir_all(directory).map_err(|e| format!("{}: {e}", directory.display()))
    }

    pub fn secure_data_directory(_directory: &Path) -> Result<(), String> {
        Ok(())
    }

    pub fn read_machine_file(path: &Path, limit: u64) -> Result<Option<Vec<u8>>, String> {
        let metadata = match std::fs::symlink_metadata(path) {
            Ok(m) => m,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
            Err(e) => return Err(e.to_string()),
        };
        if !metadata.is_file() || metadata.len() > limit {
            return Err("not a regular bounded file".into());
        }
        std::fs::read(path).map(Some).map_err(|e| e.to_string())
    }

    pub fn write_machine_file(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
        crate::write_atomic(path, bytes, 0o644)
    }

    pub fn open_lock(path: &Path) -> Result<std::fs::File, String> {
        use std::os::unix::fs::OpenOptionsExt;
        std::fs::OpenOptions::new().write(true).create(true).truncate(false).mode(0o600).open(path).map_err(|e| format!("ledger lock: {e}"))
    }

    use crate::MachinePaths;
    use crate::store::Layout;
    use std::os::unix::fs::PermissionsExt;
    use std::path::Path;
    use std::process::Command;

    const SERVICE: &str = "/etc/systemd/system/harness-companion-trust.service";
    const TIMER: &str = "/etc/systemd/system/harness-companion-trust.timer";
    const SYSTEMCTL: &str = "/usr/bin/systemctl";

    /// Writable paths are what the machine's CA tool needs (`Layout`), plus the ledger and browser policy.
    /// On Ubuntu /var/lib/dpkg stays read-only on purpose: the Java hook's `dpkg --triggers-only` could run any
    /// package's maintainer scripts, which do not belong in this sandbox. That hook then fails harmlessly after
    /// recording its pending list, which the next package trigger applies.
    pub fn service_unit(helper: &Path, layout: &Layout) -> String {
        format!(
            "[Unit]\n\
             Description=Harness Companion machine trust helper\n\
             \n\
             [Service]\n\
             Type=oneshot\n\
             ExecStart={} run\n\
             Environment=PATH=/usr/sbin:/usr/bin:/sbin:/bin\n\
             WorkingDirectory=/\n\
             UMask=0022\n\
             NoNewPrivileges=yes\n\
             PrivateNetwork=yes\n\
             RestrictAddressFamilies=AF_UNIX\n\
             PrivateTmp=yes\n\
             PrivateDevices=yes\n\
             ProtectSystem=strict\n\
             ProtectHome=yes\n\
             ProtectKernelTunables=yes\n\
             ProtectKernelModules=yes\n\
             ProtectKernelLogs=yes\n\
             ProtectControlGroups=yes\n\
             ProtectClock=yes\n\
             ProtectHostname=yes\n\
             ProtectProc=invisible\n\
             RestrictNamespaces=yes\n\
             RestrictRealtime=yes\n\
             RestrictSUIDSGID=yes\n\
             LockPersonality=yes\n\
             MemoryDenyWriteExecute=yes\n\
             SystemCallArchitectures=native\n\
             CapabilityBoundingSet=CAP_DAC_OVERRIDE CAP_DAC_READ_SEARCH CAP_FOWNER CAP_CHOWN\n\
             ReadOnlyPaths=/var/spool/harness-companion\n\
             ReadWritePaths=/var/lib/harness-companion {}\n\
             TimeoutStartSec=120\n",
            helper.display(),
            layout.writable
        )
    }

    pub const TIMER_UNIT: &str = "[Unit]\n\
         Description=Run the Harness Companion machine trust helper at boot and hourly\n\
         \n\
         [Timer]\n\
         OnBootSec=2min\n\
         OnUnitActiveSec=1h\n\
         Persistent=false\n\
         \n\
         [Install]\n\
         WantedBy=timers.target\n";

    pub fn prepare_spool(spool: &Path) -> Result<(), String> {
        std::fs::create_dir_all(spool).map_err(|e| format!("{}: {e}", spool.display()))?;
        // Sticky: each user creates files and removes only their own. No listing by other users.
        std::fs::set_permissions(spool, std::fs::Permissions::from_mode(0o1733)).map_err(|e| format!("{}: {e}", spool.display()))
    }

    fn systemctl(args: &[&str]) -> Result<(), String> {
        let output = Command::new(SYSTEMCTL)
            .args(args)
            .env_clear()
            .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
            .output()
            .map_err(|e| format!("{SYSTEMCTL}: {e}"))?;
        if !output.status.success() {
            return Err(format!("systemctl {}: {}", args.join(" "), String::from_utf8_lossy(&output.stderr).chars().take(400).collect::<String>()));
        }
        Ok(())
    }

    pub fn register_schedule(paths: &MachinePaths) -> Result<(), String> {
        let layout = Layout::detect()?;
        // A policy directory must exist for the sandbox's optional ReadWritePaths to apply.
        for dir in layout.policy_dirs {
            std::fs::create_dir_all(dir).map_err(|e| format!("browser policy directory {dir}: {e}"))?;
        }
        crate::write_atomic(Path::new(SERVICE), service_unit(&paths.helper, layout).as_bytes(), 0o644).map_err(|e| format!("{SERVICE}: {e}"))?;
        crate::write_atomic(Path::new(TIMER), TIMER_UNIT.as_bytes(), 0o644).map_err(|e| format!("{TIMER}: {e}"))?;
        systemctl(&["daemon-reload"])?;
        systemctl(&["enable", "--now", "harness-companion-trust.timer"])
    }

    pub fn unregister_schedule() -> Result<(), String> {
        let _ = systemctl(&["disable", "--now", "harness-companion-trust.timer"]);
        for unit in [TIMER, SERVICE] {
            match std::fs::remove_file(unit) {
                Ok(()) => {}
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(format!("{unit}: {e}")),
            }
        }
        systemctl(&["daemon-reload"])
    }

    pub fn remove_helper_binary(helper: &Path) -> Result<(), String> {
        match std::fs::remove_file(helper) {
            Ok(()) => {}
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(format!("{}: {e}", helper.display())),
        }
        if let Some(parent) = helper.parent() {
            let _ = std::fs::remove_dir(parent);
        }
        Ok(())
    }
}

#[cfg(windows)]
mod platform {
    use crate::MachinePaths;
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
    use std::path::Path;
    use std::process::Command;
    use windows_sys::Win32::Foundation::{ERROR_ALREADY_EXISTS, ERROR_SUCCESS, GENERIC_ALL, GENERIC_READ, GENERIC_WRITE, HANDLE, INVALID_HANDLE_VALUE, LocalFree};
    use windows_sys::Win32::Security::Authorization::{ConvertStringSecurityDescriptorToSecurityDescriptorW, GetSecurityInfo, SDDL_REVISION_1, SE_FILE_OBJECT, SetSecurityInfo};
    use windows_sys::Win32::Security::{
        ACCESS_ALLOWED_ACE, ACE_HEADER, ACL, DACL_SECURITY_INFORMATION, GetAce, GetSecurityDescriptorDacl, INHERIT_ONLY_ACE, IsWellKnownSid, OWNER_SECURITY_INFORMATION, PROTECTED_DACL_SECURITY_INFORMATION,
        GetSecurityDescriptorControl, PSECURITY_DESCRIPTOR, PSID, SE_DACL_PROTECTED, SECURITY_ATTRIBUTES, SetKernelObjectSecurity, UNPROTECTED_DACL_SECURITY_INFORMATION, WinBuiltinAdministratorsSid,
        WinLocalSystemSid,
    };
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, CREATE_NEW, CreateDirectoryW, CreateFileW, DELETE, FILE_APPEND_DATA, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT, FILE_DELETE_CHILD,
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_WRITE_ATTRIBUTES, FILE_WRITE_DATA, FILE_WRITE_EA,
        GetFileInformationByHandle, MOVEFILE_DELAY_UNTIL_REBOOT, MoveFileExW, OPEN_ALWAYS, OPEN_EXISTING, READ_CONTROL, WRITE_DAC, WRITE_OWNER,
    };
    use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;
    use windows_sys::Win32::System::SystemServices::{
        ACCESS_ALLOWED_ACE_TYPE, ACCESS_ALLOWED_CALLBACK_ACE_TYPE, ACCESS_DENIED_ACE_TYPE, ACCESS_DENIED_CALLBACK_ACE_TYPE, ACCESS_DENIED_CALLBACK_OBJECT_ACE_TYPE, ACCESS_DENIED_OBJECT_ACE_TYPE,
        MAXIMUM_ALLOWED,
    };

    const _: () = assert!(super::ACCESS_DENIED as u32 == windows_sys::Win32::Foundation::ERROR_ACCESS_DENIED);
    const _: () = assert!(super::SHARING_VIOLATION as u32 == windows_sys::Win32::Foundation::ERROR_SHARING_VIOLATION);

    const TASK: &str = r"Harness Companion\Trust Helper";
    /// SYSTEM and Administrators full control; Users may create files and traverse; CREATOR OWNER
    /// gets full control over what they created, so each user removes only their own (spec 10.3).
    const SPOOL_SDDL: &str = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1000A2;;;BU)(A;OIIO;FA;;;CO)";
    /// The ledger's directory. ProgramData lets Users create files by default, and the ledger must
    /// be written only by the trust step and helper (spec 4.2).
    const DATA_SDDL: &str = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;GR;;;BU)";
    /// What this code creates belongs to Administrators, whether an elevated person or SYSTEM runs it:
    /// otherwise a local policy decides, and it may name the person's own account.
    const MACHINE_OWNER: &str = "O:BA";
    /// The ledger lock: the machine's, with SYSTEM and Administrators only.
    const LOCK_SDDL: &str = "O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";
    /// Entries in the ledger's directory: the ledger, its lock, the spool and a crashed run's
    /// temporary files. Many more were not made here.
    const MAX_DATA_ENTRIES: usize = 64;

    fn wide(text: &std::ffi::OsStr) -> Vec<u16> {
        text.encode_wide().chain(Some(0)).collect()
    }

    /// From the API, never the environment: an elevated process inherits one the user's HKCU can set.
    fn system32(tool: &str) -> std::path::PathBuf {
        use std::os::windows::ffi::OsStringExt;
        let mut buffer = [0u16; 260];
        // SAFETY: the buffer is valid for its stated length.
        let length = unsafe { GetSystemDirectoryW(buffer.as_mut_ptr(), buffer.len() as u32) } as usize;
        let directory = if length == 0 || length >= buffer.len() { std::ffi::OsString::from(r"C:\Windows\System32") } else { std::ffi::OsString::from_wide(&buffer[..length]) };
        std::path::PathBuf::from(directory).join(tool)
    }

    /// A security descriptor from SDDL, freed when dropped.
    struct Descriptor(PSECURITY_DESCRIPTOR);

    impl Descriptor {
        fn new(text: &str) -> Result<Self, String> {
            let sddl = wide(std::ffi::OsStr::new(text));
            let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
            // SAFETY: `sddl` is NUL-terminated; `descriptor` receives a LocalAlloc'ed block owned by Self.
            if unsafe { ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.as_ptr(), SDDL_REVISION_1, &mut descriptor, std::ptr::null_mut()) } == 0 {
                return Err(format!("security descriptor: {}", std::io::Error::last_os_error()));
            }
            Ok(Self(descriptor))
        }

        /// Valid while `self` lives.
        fn attributes(&self) -> SECURITY_ATTRIBUTES {
            SECURITY_ATTRIBUTES { nLength: size_of::<SECURITY_ATTRIBUTES>() as u32, lpSecurityDescriptor: self.0, bInheritHandle: 0 }
        }

        /// Points into `self`.
        fn dacl(&self) -> Result<*mut ACL, String> {
            let (mut present, mut defaulted, mut dacl) = (0, 0, std::ptr::null_mut());
            // SAFETY: the descriptor is valid and the out pointers are valid for the call.
            if unsafe { GetSecurityDescriptorDacl(self.0, &mut present, &mut dacl, &mut defaulted) } == 0 || present == 0 {
                return Err(format!("security descriptor has no DACL: {}", std::io::Error::last_os_error()));
            }
            Ok(dacl)
        }
    }

    impl Drop for Descriptor {
        fn drop(&mut self) {
            // SAFETY: allocated by ConvertStringSecurityDescriptorToSecurityDescriptorW and freed once.
            unsafe { LocalFree(self.0 as _) };
        }
    }

    /// Opens `path` itself, never what a link or junction there points to.
    fn open_entry(path: &Path, access: u32, disposition: u32, security: Option<&Descriptor>) -> std::io::Result<OwnedHandle> {
        let name = wide(path.as_os_str());
        let attributes = security.map(Descriptor::attributes);
        let attributes_ptr = attributes.as_ref().map_or(std::ptr::null(), |a| a as *const SECURITY_ATTRIBUTES);
        // SAFETY: `name` is NUL-terminated and the attributes and their descriptor outlive the call.
        // Backup semantics is what opens a directory; it grants nothing without an enabled privilege.
        // With Back up or Restore files enabled (present but disabled for SYSTEM and a UAC-elevated
        // setup) it also skips the permission and sharing checks. Nothing here relies on either: each
        // entry is judged through its handle, and writers exclude each other with the ledger lock.
        let handle = unsafe {
            CreateFileW(
                name.as_ptr(),
                access,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                attributes_ptr,
                disposition,
                FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
                std::ptr::null_mut(),
            )
        };
        if handle == INVALID_HANDLE_VALUE {
            return Err(std::io::Error::last_os_error());
        }
        // SAFETY: a valid handle this function owns from here.
        Ok(unsafe { OwnedHandle::from_raw_handle(handle as _) })
    }

    fn planted(path: &Path) -> String {
        format!("{} was not made by Harness setup and may have been planted. An administrator must check it and this computer's trusted roots, and remove it, before Harness trust can be installed.", path.display())
    }

    /// SYSTEM or Administrators.
    ///
    /// # Safety
    /// `sid` must point to a valid SID.
    unsafe fn is_machine(sid: PSID) -> bool {
        // SAFETY: the caller's contract.
        unsafe { IsWellKnownSid(sid, WinBuiltinAdministratorsSid) != 0 || IsWellKnownSid(sid, WinLocalSystemSid) != 0 }
    }

    /// Rights that change an entry or what it holds: its data or entries, attributes, name, permissions
    /// or owner. Generic rights count too, though an ACE that applies normally holds them mapped.
    const WRITE_RIGHTS: u32 =
        FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_DELETE_CHILD | FILE_WRITE_ATTRIBUTES | DELETE | WRITE_DAC | WRITE_OWNER | GENERIC_WRITE | GENERIC_ALL | MAXIMUM_ALLOWED;
    /// Deny entries only narrow what the allow entries grant.
    const DENY_TYPES: [u32; 4] = [ACCESS_DENIED_ACE_TYPE, ACCESS_DENIED_OBJECT_ACE_TYPE, ACCESS_DENIED_CALLBACK_ACE_TYPE, ACCESS_DENIED_CALLBACK_OBJECT_ACE_TYPE];

    /// An entry's owner and permissions, read through its handle and freed when dropped.
    struct Security {
        descriptor: PSECURITY_DESCRIPTOR,
        owner: PSID,
        dacl: *mut ACL,
    }

    impl Security {
        fn of(path: &Path, handle: &OwnedHandle) -> Result<Self, String> {
            let (mut owner, mut dacl, mut descriptor) = (std::ptr::null_mut(), std::ptr::null_mut(), std::ptr::null_mut());
            // SAFETY: the handle is valid; on success `owner` and `dacl` point into `descriptor`, which Self frees.
            let status = unsafe {
                GetSecurityInfo(handle.as_raw_handle() as HANDLE, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &mut owner, std::ptr::null_mut(), &mut dacl, std::ptr::null_mut(), &mut descriptor)
            };
            if status != ERROR_SUCCESS {
                return Err(format!("permissions of {}: error {status}", path.display()));
            }
            Ok(Self { descriptor, owner, dacl })
        }

        /// Nobody else can make SYSTEM or Administrators an owner.
        fn machine_owned(&self) -> bool {
            // SAFETY: `owner` is a valid SID inside the descriptor this value holds.
            unsafe { is_machine(self.owner) }
        }

        /// Whether anyone but SYSTEM and Administrators may change the entry. An inherit-only entry
        /// applies to what a directory would contain, not to it. With no DACL, everyone may.
        fn others_may_write(&self) -> Result<bool, String> {
            if self.dacl.is_null() {
                return Ok(true);
            }
            // SAFETY: `dacl` is a valid ACL inside the descriptor this value holds.
            let count = unsafe { (*self.dacl).AceCount };
            for index in 0..u32::from(count) {
                let mut ace = std::ptr::null_mut();
                // SAFETY: the ACL is valid and `index` is below its count.
                if unsafe { GetAce(self.dacl, index, &mut ace) } == 0 {
                    return Err(format!("permissions: {}", std::io::Error::last_os_error()));
                }
                // SAFETY: every ACE starts with its header, and the system validated the ACL when it was stored.
                let header = unsafe { std::ptr::read_unaligned(ace.cast::<ACE_HEADER>()) };
                let kind = u32::from(header.AceType);
                if u32::from(header.AceFlags) & INHERIT_ONLY_ACE != 0 || DENY_TYPES.contains(&kind) {
                    continue;
                }
                if usize::from(header.AceSize) < size_of::<ACCESS_ALLOWED_ACE>() {
                    return Ok(true);
                }
                // SAFETY: every ACE type holds its mask right after the header, within the size checked above.
                let mask = unsafe { std::ptr::read_unaligned(ace.cast::<ACCESS_ALLOWED_ACE>()) }.Mask;
                if mask & WRITE_RIGHTS == 0 {
                    continue;
                }
                // Only these two kinds name their trustee right after the mask; any other that grants writing is someone else's.
                let trustee = ace.cast::<u8>().wrapping_add(std::mem::offset_of!(ACCESS_ALLOWED_ACE, SidStart)).cast();
                // SAFETY: for these kinds a valid SID starts at `SidStart`, inside the validated ACE.
                if !(matches!(kind, ACCESS_ALLOWED_ACE_TYPE | ACCESS_ALLOWED_CALLBACK_ACE_TYPE) && unsafe { is_machine(trustee) }) {
                    return Ok(true);
                }
            }
            Ok(false)
        }
    }

    impl Drop for Security {
        fn drop(&mut self) {
            // SAFETY: allocated by GetSecurityInfo and freed once.
            unsafe { LocalFree(self.descriptor as _) };
        }
    }

    /// The attributes and permissions of an entry this code made, or why it was not: not a link or
    /// junction, a file with no other name, and owned by SYSTEM or Administrators.
    fn check_machine_entry(path: &Path, handle: &OwnedHandle) -> Result<(BY_HANDLE_FILE_INFORMATION, Security), String> {
        // SAFETY: plain data, filled in by the call below.
        let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
        // SAFETY: the handle is valid and `info` a valid out pointer for the call.
        if unsafe { GetFileInformationByHandle(handle.as_raw_handle() as HANDLE, &mut info) } == 0 {
            return Err(format!("{}: {}", path.display(), std::io::Error::last_os_error()));
        }
        let directory = info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY != 0;
        if info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT != 0 || (!directory && info.nNumberOfLinks != 1) {
            return Err(planted(path));
        }
        let security = Security::of(path, handle)?;
        if !security.machine_owned() {
            return Err(planted(path));
        }
        Ok((info, security))
    }

    /// %ProgramData% lets any user create a directory. Its creator stays its owner, and an owner can
    /// always change the permissions back, so a planted one is refused rather than taken over.
    pub fn require_machine_owned(directory: &Path) -> Result<(), String> {
        let handle = open_entry(directory, READ_CONTROL | FILE_READ_ATTRIBUTES, OPEN_EXISTING, None).map_err(|e| format!("{}: {e}", directory.display()))?;
        if check_machine_entry(directory, &handle)?.0.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY == 0 {
            return Err(planted(directory));
        }
        Ok(())
    }

    /// The machine's file, read through the handle that was checked, so a swapped name cannot matter.
    /// Its owner alone does not make it the machine's: a file of the machine's that someone else may
    /// write, moved here from elsewhere on the volume, would hold what they wrote. Nor does a file in
    /// a directory others may add to, since it may have been put there with its permissions narrowed
    /// afterwards; [`secure_data_directory`] leaves such a directory so until an administrator acts.
    pub fn read_machine_file(path: &Path, limit: u64) -> Result<Option<Vec<u8>>, String> {
        use std::io::Read;
        let handle = match open_entry(path, GENERIC_READ, OPEN_EXISTING, None) {
            Ok(handle) => handle,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
            Err(e) => return Err(super::ledger_file_error(path, &e, false)),
        };
        let (info, security) = check_machine_entry(path, &handle)?;
        if security.others_may_write()? {
            return Err(planted(path));
        }
        drop(security);
        let directory = path.parent().ok_or_else(|| planted(path))?;
        let parent = open_entry(directory, READ_CONTROL | FILE_READ_ATTRIBUTES, OPEN_EXISTING, None).map_err(|e| format!("{}: {e}", directory.display()))?;
        let (parent_info, parent_security) = check_machine_entry(directory, &parent)?;
        if parent_info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY == 0 || parent_security.others_may_write()? {
            return Err(planted(path));
        }
        let size = (u64::from(info.nFileSizeHigh) << 32) | u64::from(info.nFileSizeLow);
        if info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY != 0 || size > limit {
            return Err("not a regular bounded file".into());
        }
        let mut bytes = Vec::with_capacity(size as usize);
        std::fs::File::from(handle).take(limit + 1).read_to_end(&mut bytes).map_err(|e| e.to_string())?;
        if bytes.len() as u64 > limit {
            return Err("not a regular bounded file".into());
        }
        Ok(Some(bytes))
    }

    /// The temporary file is made new, with the machine as its owner; a crashed run's goes first.
    pub fn write_machine_file(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
        crate::write_atomic_with(path, bytes, |temp| {
            match std::fs::remove_file(temp) {
                Ok(()) => {}
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(e),
            }
            let descriptor = Descriptor::new(MACHINE_OWNER).map_err(std::io::Error::other)?;
            Ok(std::fs::File::from(open_entry(temp, GENERIC_WRITE, CREATE_NEW, Some(&descriptor))?))
        })
    }

    /// The lock is made with the machine as its owner. One that someone else made could be held open
    /// by them for good, so it is refused. A read handle is enough to take a file lock, and the folder
    /// gives Users read, so the lock grants nobody else anything: set when it is made, and again on one
    /// an earlier build made with the folder's permissions.
    pub fn open_lock(path: &Path) -> Result<std::fs::File, String> {
        let descriptor = Descriptor::new(LOCK_SDDL)?;
        let handle = open_entry(path, GENERIC_READ | GENERIC_WRITE | WRITE_DAC, OPEN_ALWAYS, Some(&descriptor)).map_err(|e| format!("ledger lock: {e}"))?;
        check_machine_entry(path, &handle)?;
        set_dacl(path, &handle, &descriptor)?;
        Ok(std::fs::File::from(handle))
    }

    /// Sets protected permissions through a checked handle; a directory's inheritable entries also
    /// pass to what it contains.
    fn set_dacl(path: &Path, handle: &OwnedHandle, descriptor: &Descriptor) -> Result<(), String> {
        // SAFETY: the handle is valid and the DACL points into `descriptor`, alive for the call.
        let status = unsafe {
            SetSecurityInfo(handle.as_raw_handle() as HANDLE, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION, std::ptr::null_mut(), std::ptr::null_mut(), descriptor.dacl()?, std::ptr::null())
        };
        if status != ERROR_SUCCESS {
            return Err(format!("permissions of {}: error {status}", path.display()));
        }
        Ok(())
    }

    /// Creates `directory` with the machine's owner and `dacl` in one step. False when it already exists.
    fn create_directory(directory: &Path, dacl: &str) -> Result<bool, String> {
        if let Some(parent) = directory.parent() {
            std::fs::create_dir_all(parent).map_err(|e| format!("{}: {e}", parent.display()))?;
        }
        let descriptor = Descriptor::new(&format!("{MACHINE_OWNER}{dacl}"))?;
        let attributes = descriptor.attributes();
        let name = wide(directory.as_os_str());
        // SAFETY: `name` is NUL-terminated and the attributes' descriptor outlives the call.
        if unsafe { CreateDirectoryW(name.as_ptr(), &attributes) } == 0 {
            let error = std::io::Error::last_os_error();
            if error.raw_os_error() == Some(ERROR_ALREADY_EXISTS as i32) {
                return Ok(false);
            }
            return Err(format!("{}: {error}", directory.display()));
        }
        Ok(true)
    }

    /// Someone may create it between the check and here; then it is checked like any existing one.
    pub fn create_data_directory(directory: &Path) -> Result<(), String> {
        if create_directory(directory, DATA_SDDL)? { Ok(()) } else { require_machine_owned(directory) }
    }

    /// A machine-owned directory, opened to change its permissions.
    fn open_machine_directory(directory: &Path) -> Result<(OwnedHandle, Security), String> {
        let handle = open_entry(directory, READ_CONTROL | WRITE_DAC | FILE_READ_ATTRIBUTES, OPEN_EXISTING, None).map_err(|e| format!("{}: {e}", directory.display()))?;
        let (info, security) = check_machine_entry(directory, &handle)?;
        if info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY == 0 {
            return Err(planted(directory));
        }
        Ok((handle, security))
    }

    /// Sets a directory's own permissions through its handle. Unlike [`set_dacl`], this passes nothing
    /// to its entries.
    fn set_own_dacl(directory: &Path, handle: &OwnedHandle, descriptor: PSECURITY_DESCRIPTOR, protected: bool) -> Result<(), String> {
        let protection = if protected { PROTECTED_DACL_SECURITY_INFORMATION } else { UNPROTECTED_DACL_SECURITY_INFORMATION };
        // SAFETY: the handle is valid and `descriptor` is a valid security descriptor for the call.
        if unsafe { SetKernelObjectSecurity(handle.as_raw_handle() as HANDLE, DACL_SECURITY_INFORMATION | protection, descriptor) } == 0 {
            return Err(format!("permissions of {}: {}", directory.display(), std::io::Error::last_os_error()));
        }
        Ok(())
    }

    /// Every entry must be the machine's, and every file one only the machine may change; with
    /// `no_files`, any file is refused.
    fn check_data_entries(directory: &Path, no_files: bool) -> Result<(), String> {
        let reader = std::fs::read_dir(directory).map_err(|e| format!("{}: {e}", directory.display()))?;
        for (index, entry) in reader.enumerate() {
            let path = entry.map_err(|e| format!("{}: {e}", directory.display()))?.path();
            if index >= MAX_DATA_ENTRIES {
                return Err(planted(&path));
            }
            let entry = open_entry(&path, READ_CONTROL | FILE_READ_ATTRIBUTES, OPEN_EXISTING, None).map_err(|e| format!("{}: {e}", path.display()))?;
            let (info, security) = check_machine_entry(&path, &entry)?;
            if info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY == 0 && (no_files || security.others_may_write()?) {
                return Err(planted(&path));
            }
        }
        Ok(())
    }

    /// An earlier release created this directory with ProgramData's permissions, which let any user
    /// add files, and set its own only later, so a user may have added something in between: their
    /// own file, or a file of the machine's from elsewhere on the volume that they may write.
    ///
    /// The directory is closed first, by itself, so nothing is added while its entries are judged
    /// with the permissions they came with; setting them with inheritance would replace those. Where
    /// anyone could add files, any file may have been put there and its permissions narrowed after
    /// it was written, so none is accepted, and a refused directory is left as it was found: the
    /// ledger in it stays refused (see [`read_machine_file`]) until an administrator removes what was
    /// named. Only once everything passes do the entries inherit the directory's permissions.
    pub fn secure_data_directory(directory: &Path) -> Result<(), String> {
        let (handle, found) = open_machine_directory(directory)?;
        let others_could_add = found.others_may_write()?;
        let descriptor = Descriptor::new(DATA_SDDL)?;
        set_own_dacl(directory, &handle, descriptor.0, true)?;
        if let Err(refusal) = check_data_entries(directory, others_could_add) {
            if others_could_add {
                let (mut control, mut revision) = (0u16, 0u32);
                // SAFETY: `found` holds a valid descriptor and the out pointers are valid for the call.
                if unsafe { GetSecurityDescriptorControl(found.descriptor, &mut control, &mut revision) } == 0 {
                    return Err(format!("{refusal} Its permissions could not be read back: {}", std::io::Error::last_os_error()));
                }
                set_own_dacl(directory, &handle, found.descriptor, control & SE_DACL_PROTECTED != 0).map_err(|e| format!("{refusal} Its permissions could not be put back: {e}"))?;
            }
            return Err(refusal);
        }
        set_dacl(directory, &handle, &descriptor)
    }

    pub fn prepare_spool(spool: &Path) -> Result<(), String> {
        if create_directory(spool, SPOOL_SDDL)? {
            return Ok(());
        }
        let (handle, _) = open_machine_directory(spool)?;
        set_dacl(spool, &handle, &Descriptor::new(SPOOL_SDDL)?)
    }

    fn task_xml(helper: &Path) -> String {
        format!(
            r#"<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Harness Companion machine trust helper</Description></RegistrationInfo>
  <Triggers>
    <BootTrigger><Enabled>true</Enabled></BootTrigger>
    <TimeTrigger>
      <Repetition><Interval>PT1H</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
      <StartBoundary>2026-01-01T00:00:00</StartBoundary><Enabled>true</Enabled>
    </TimeTrigger>
  </Triggers>
  <Principals><Principal id="System"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>
    <Hidden>true</Hidden>
  </Settings>
  <Actions Context="System"><Exec><Command>{}</Command><Arguments>run</Arguments></Exec></Actions>
</Task>
"#,
            xml_escape(&helper.display().to_string())
        )
    }

    fn xml_escape(text: &str) -> String {
        text.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;")
    }

    pub fn register_schedule(paths: &MachinePaths) -> Result<(), String> {
        let definition = paths.helper.with_extension("task.xml");
        // UTF-16 with a BOM, as the declaration says; schtasks reads it from the admin-only directory.
        let mut bytes = vec![0xFF, 0xFE];
        for unit in task_xml(&paths.helper).encode_utf16() {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        crate::write_atomic(&definition, &bytes, 0o644).map_err(|e| format!("{}: {e}", definition.display()))?;
        let output = schtasks()
            .args(["/Create", "/F", "/TN", TASK, "/XML"])
            .arg(&definition)
            .output()
            .map_err(|e| format!("schtasks: {e}"))?;
        let _ = std::fs::remove_file(&definition);
        if !output.status.success() {
            return Err(format!("schtasks /Create: {}", String::from_utf8_lossy(&output.stderr).chars().take(400).collect::<String>()));
        }
        Ok(())
    }

    /// With no console of its own: this program has none to share, so Windows would flash one on screen.
    fn schtasks() -> Command {
        use std::os::windows::process::CommandExt;
        let mut command = Command::new(system32("schtasks.exe"));
        command.creation_flags(windows_sys::Win32::System::Threading::CREATE_NO_WINDOW);
        command
    }

    pub fn unregister_schedule() -> Result<(), String> {
        let output = schtasks().args(["/Delete", "/F", "/TN", TASK]).output().map_err(|e| format!("schtasks: {e}"))?;
        // Task Scheduler keeps each task's definition at System32\Tasks\<folder>\<name>.
        super::schedule_removal_outcome(output.status.success(), std::fs::symlink_metadata(system32("Tasks").join(TASK)), &output.stderr)
    }

    pub fn remove_helper_binary(helper: &Path) -> Result<(), String> {
        super::remove_retired_images(helper);
        // The running helper cannot delete its own image; remove it at the next boot.
        match std::fs::remove_file(helper) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(_) => {
                let tag = format!("{}-{}", std::process::id(), std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default().as_nanos());
                super::retire_running_image(helper, &tag, |from, to| std::fs::rename(from, to), |retired| {
                    let path = wide(retired.as_os_str());
                    // SAFETY: `path` is NUL-terminated; a null destination requests deletion.
                    if unsafe { MoveFileExW(path.as_ptr(), std::ptr::null(), MOVEFILE_DELAY_UNTIL_REBOOT) } == 0 {
                        return Err(std::io::Error::last_os_error());
                    }
                    Ok(())
                })
            }
        }
    }
}

/// Windows only, and elevated like the trust step itself: an ordinary process cannot name
/// Administrators as an owner.
#[cfg(all(test, windows))]
mod windows_tests {
    use super::*;
    use std::path::{Path, PathBuf};
    use std::process::Command;

    fn tempdir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("harness-acl-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// What a standard user's own file is: theirs. This process may name its own account as owner.
    fn give_to_this_user(path: &Path) {
        let user = String::from_utf8(Command::new("whoami").output().unwrap().stdout).unwrap();
        icacls(path, &["/setowner", user.trim()]);
    }

    /// Runs `f` on this thread with Back up and Restore files disabled, as SYSTEM's scheduled run and a
    /// UAC-elevated setup hold them. With either enabled, as in an elevated SSH session, an open with
    /// backup semantics skips the sharing check, so a holder could not be seen. The thread impersonates
    /// a copy of this process's token, so tests on other threads keep theirs.
    fn with_backup_and_restore_disabled(f: impl FnOnce()) {
        use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
        use windows_sys::Win32::Foundation::{ERROR_NOT_ALL_ASSIGNED, ERROR_SUCCESS, GetLastError, HANDLE, LUID};
        use windows_sys::Win32::Security::{
            AdjustTokenPrivileges, DuplicateTokenEx, LUID_AND_ATTRIBUTES, LookupPrivilegeValueW, RevertToSelf, SE_BACKUP_NAME, SE_RESTORE_NAME, SecurityImpersonation, TOKEN_ADJUST_PRIVILEGES,
            TOKEN_DUPLICATE, TOKEN_IMPERSONATE, TOKEN_PRIVILEGES, TOKEN_QUERY, TokenImpersonation,
        };
        use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken, SetThreadToken};

        struct Revert;
        impl Drop for Revert {
            fn drop(&mut self) {
                // SAFETY: ends this thread's impersonation; takes no arguments.
                if unsafe { RevertToSelf() } == 0 && !std::thread::panicking() {
                    panic!("RevertToSelf: {}", std::io::Error::last_os_error());
                }
            }
        }

        let mut process = std::ptr::null_mut();
        // SAFETY: the pseudo handle needs no closing, and `process` receives a handle owned below.
        assert!(unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE, &mut process) } != 0, "OpenProcessToken: {}", std::io::Error::last_os_error());
        // SAFETY: a valid token handle this function owns from here.
        let process = unsafe { OwnedHandle::from_raw_handle(process as _) };
        let mut copy = std::ptr::null_mut();
        // SAFETY: the source handle is valid and `copy` receives a handle owned below.
        let duplicated = unsafe {
            DuplicateTokenEx(process.as_raw_handle() as HANDLE, TOKEN_ADJUST_PRIVILEGES | TOKEN_IMPERSONATE | TOKEN_QUERY, std::ptr::null(), SecurityImpersonation, TokenImpersonation, &mut copy)
        };
        assert!(duplicated != 0, "DuplicateTokenEx: {}", std::io::Error::last_os_error());
        // SAFETY: a valid token handle this function owns from here.
        let copy = unsafe { OwnedHandle::from_raw_handle(copy as _) };
        for name in [SE_BACKUP_NAME, SE_RESTORE_NAME] {
            let mut luid = LUID { LowPart: 0, HighPart: 0 };
            // SAFETY: `name` is a NUL-terminated constant and `luid` a valid out pointer.
            assert!(unsafe { LookupPrivilegeValueW(std::ptr::null(), name, &mut luid) } != 0, "LookupPrivilegeValueW: {}", std::io::Error::last_os_error());
            let state = TOKEN_PRIVILEGES { PrivilegeCount: 1, Privileges: [LUID_AND_ATTRIBUTES { Luid: luid, Attributes: 0 }] };
            // SAFETY: the token is valid and holds TOKEN_ADJUST_PRIVILEGES; no previous state is requested.
            let adjusted = unsafe { AdjustTokenPrivileges(copy.as_raw_handle() as HANDLE, 0, &state, 0, std::ptr::null_mut(), std::ptr::null_mut()) };
            // Not all assigned: the token lacks it, so it is not enabled either.
            // SAFETY: reads this thread's last error, set by the call above.
            let status = unsafe { GetLastError() };
            assert!(adjusted != 0 && (status == ERROR_SUCCESS || status == ERROR_NOT_ALL_ASSIGNED), "AdjustTokenPrivileges: {}", std::io::Error::from_raw_os_error(status as i32));
        }
        // SAFETY: a null thread pointer means this thread; the token is a valid impersonation token.
        assert!(unsafe { SetThreadToken(std::ptr::null(), copy.as_raw_handle() as HANDLE) } != 0, "SetThreadToken: {}", std::io::Error::last_os_error());
        let _revert = Revert;
        f();
    }

    fn icacls(path: &Path, args: &[&str]) {
        let status = Command::new("icacls").arg(path).args(args).output().unwrap();
        assert!(status.status.success(), "icacls {args:?}: {}", String::from_utf8_lossy(&status.stdout));
    }

    fn sddl(path: &Path) -> String {
        let out = Command::new("powershell").args(["-NoProfile", "-NonInteractive", "-Command", &format!("(Get-Acl -LiteralPath '{}').Sddl", path.display())]).output().unwrap();
        String::from_utf8(out.stdout).unwrap().trim().to_string()
    }

    /// The DACL's entries, without its control flags: setting a directory's own permissions back keeps
    /// every entry but not the "auto-inherited" flag, which only records how they were last propagated.
    fn aces(sddl: &str) -> String {
        let dacl = &sddl[sddl.find("D:").expect("a DACL")..];
        dacl[dacl.find('(').unwrap_or(dacl.len())..].to_string()
    }

    fn assert_machine_only(path: &Path) {
        let text = sddl(path);
        assert!(text.starts_with("O:BA"), "{text}");
        assert!(text.contains("D:P"), "not protected: {text}");
        // Windows may store an inheritable ACE as two (this folder, and inherit-only), so each is judged by itself.
        let dacl = &text[text.find("D:").unwrap()..];
        let aces: Vec<Vec<&str>> = dacl.split('(').skip(1).map(|ace| ace.trim_end_matches(')').split(';').collect()).collect();
        for ace in &aces {
            let (rights, trustee) = (ace[2], ace[5]);
            let allowed = ace[0] == "A" && (["SY", "BA"].contains(&trustee) || (trustee == "BU" && ["GR", "FR", "0x1200a9", "0x120089"].contains(&rights)));
            assert!(allowed, "SYSTEM, Administrators and read for Users only: {text}");
        }
        // And the machine keeps its access to the folder itself (an ACE that is not inherit-only).
        for trustee in ["SY", "BA"] {
            assert!(aces.iter().any(|ace| ace[5] == trustee && !ace[1].contains("IO")), "{trustee} has no access to the folder: {text}");
        }
    }

    #[test]
    fn a_new_data_directory_has_its_owner_and_permissions_from_the_start() {
        let dir = tempdir("new");
        let data = dir.join("Harness Companion");
        ensure_machine_directory(&data).unwrap();
        assert_machine_only(&data);
        Ledger::empty().save(&data.join("trust-ledger.json")).unwrap();
        assert!(sddl(&data.join("trust-ledger.json")).starts_with("O:BA"));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_ledger_or_lock_an_ordinary_user_owns_is_refused() {
        let dir = tempdir("owned");
        let data = dir.join("Harness Companion");
        ensure_machine_directory(&data).unwrap();
        let ledger = data.join("trust-ledger.json");
        Ledger::empty().save(&ledger).unwrap();
        assert!(Ledger::load(&ledger).unwrap().is_some());
        give_to_this_user(&ledger);
        let error = Ledger::load(&ledger).unwrap_err();
        assert!(error.contains("planted"), "{error}");

        let lock = data.join("trust-ledger.lock");
        drop(platform::open_lock(&lock).unwrap());
        give_to_this_user(&lock);
        let error = platform::open_lock(&lock).unwrap_err();
        assert!(error.contains("planted"), "{error}");
        let _ = std::fs::remove_dir_all(&dir);
    }

    // Users may read the folder, and a read handle can take the lock, so the lock itself grants them nothing; one an
    // earlier build made with the folder's permissions is narrowed when next opened.
    #[test]
    fn the_ledger_lock_grants_users_nothing() {
        let dir = tempdir("lock");
        let data = dir.join("Harness Companion");
        ensure_machine_directory(&data).unwrap();
        let lock = data.join("trust-ledger.lock");
        drop(platform::open_lock(&lock).unwrap());
        assert!(!sddl(&lock).contains(";BU)"), "{}", sddl(&lock));
        icacls(&lock, &["/inheritance:e"]);
        assert!(sddl(&lock).contains(";BU)"), "{}", sddl(&lock));
        drop(platform::open_lock(&lock).unwrap());
        assert!(!sddl(&lock).contains(";BU)"), "{}", sddl(&lock));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_link_in_place_of_the_ledger_is_refused() {
        let dir = tempdir("link");
        let data = dir.join("Harness Companion");
        ensure_machine_directory(&data).unwrap();
        let elsewhere = dir.join("elsewhere.json");
        Ledger::empty().save(&elsewhere).unwrap();
        std::os::windows::fs::symlink_file(&elsewhere, data.join("trust-ledger.json")).unwrap();
        let error = Ledger::load(&data.join("trust-ledger.json")).unwrap_err();
        assert!(error.contains("planted"), "{error}");
        let _ = std::fs::remove_dir_all(&dir);
    }

    // As an earlier release left it when interrupted: Administrators' directory, with ProgramData's
    // permissions that let Users add files.
    #[test]
    fn an_earlier_releases_data_directory_is_repaired_or_refused() {
        let dir = tempdir("older");
        let data = dir.join("Harness Companion");
        std::fs::create_dir(&data).unwrap();
        icacls(&data, &["/grant", "*S-1-5-32-545:(CI)(AD,WD)"]);
        let planted = data.join("trust-ledger.json");
        std::fs::write(&planted, br#"{"schema":1,"helper_contract":1,"instances":[]}"#).unwrap();
        give_to_this_user(&planted);
        let found = sddl(&data);
        let error = platform::secure_data_directory(&data).unwrap_err();
        assert!(error.contains("trust-ledger.json") && error.contains("planted"), "{error}");
        assert_eq!(aces(&sddl(&data)), aces(&found), "left as it was found, so what is in it stays refused");

        std::fs::remove_file(&planted).unwrap();
        platform::secure_data_directory(&data).unwrap();
        assert_machine_only(&data);
        let _ = std::fs::remove_dir_all(&dir);
    }

    // A file of the machine's holds what anyone who may write it wrote, whoever owns it.
    #[test]
    fn a_ledger_others_may_write_is_refused() {
        let dir = tempdir("writable");
        let data = dir.join("Harness Companion");
        ensure_machine_directory(&data).unwrap();
        let ledger = data.join("trust-ledger.json");
        Ledger::empty().save(&ledger).unwrap();
        assert!(Ledger::load(&ledger).unwrap().is_some());
        icacls(&ledger, &["/grant", "*S-1-5-32-545:(W)"]);
        assert!(sddl(&ledger).starts_with("O:BA"), "{}", sddl(&ledger));
        let error = Ledger::load(&ledger).unwrap_err();
        assert!(error.contains("planted"), "{error}");
        let error = platform::secure_data_directory(&data).unwrap_err();
        assert!(error.contains("trust-ledger.json") && error.contains("planted"), "{error}");

        // No DACL at all lets everyone write.
        let null = format!("$a = Get-Acl -LiteralPath '{0}'; $a.SetSecurityDescriptorSddlForm('D:NO_ACCESS_CONTROL'); Set-Acl -LiteralPath '{0}' -AclObject $a", ledger.display());
        assert!(Command::new("powershell").args(["-NoProfile", "-NonInteractive", "-Command", &null]).status().unwrap().success());
        // Get-Acl shows no DACL part for it.
        let text = sddl(&ledger);
        assert!(text.contains("D:NO_ACCESS_CONTROL") || !text.contains("D:"), "{text}");
        let error = Ledger::load(&ledger).unwrap_err();
        assert!(error.contains("planted"), "{error}");
        let _ = std::fs::remove_dir_all(&dir);
    }

    // A completed earlier install whose folder a user raced: a file of the machine's, from a folder that lets Users change
    // what it holds, moved in. Its write access is inherited from where it was; passing the folder's own permissions on
    // before judging it would replace that, and the file would pass.
    #[test]
    fn a_moved_in_file_is_judged_by_the_permissions_it_came_with() {
        let dir = tempdir("moved");
        let data = dir.join("Harness Companion");
        ensure_machine_directory(&data).unwrap();
        let vendor = dir.join("vendor");
        std::fs::create_dir(&vendor).unwrap();
        icacls(&vendor, &["/grant", "*S-1-5-32-545:(OI)(CI)(M)"]);
        let elsewhere = vendor.join("settings.json");
        std::fs::write(&elsewhere, br#"{"schema":1,"helper_contract":1,"instances":[]}"#).unwrap();
        icacls(&elsewhere, &["/setowner", "*S-1-5-32-544"]);
        let ledger = data.join("trust-ledger.json");
        std::fs::rename(&elsewhere, &ledger).unwrap();
        let before = sddl(&ledger);
        assert!(before.starts_with("O:BA") && before.contains(";BU)"), "{before}");
        let error = platform::secure_data_directory(&data).unwrap_err();
        assert!(error.contains("trust-ledger.json") && error.contains("planted"), "{error}");
        assert_eq!(sddl(&ledger), before, "kept as it came, for an administrator to judge");
        assert_machine_only(&data);
        let error = Ledger::load(&ledger).unwrap_err();
        assert!(error.contains("planted"), "{error}");
        let _ = std::fs::remove_dir_all(&dir);
    }

    // An earlier release's folder that let Users add files: a file of the machine's, written there by someone who could
    // and narrowed to the machine afterwards, shows nothing of that, so no file there is accepted, now or later.
    #[test]
    fn no_file_is_accepted_from_a_folder_anyone_could_add_to() {
        let dir = tempdir("open");
        let data = dir.join("Harness Companion");
        std::fs::create_dir(&data).unwrap();
        icacls(&data, &["/grant", "*S-1-5-32-545:(CI)(AD,WD)"]);
        let ledger = data.join("trust-ledger.json");
        std::fs::write(&ledger, br#"{"schema":1,"helper_contract":1,"instances":[]}"#).unwrap();
        icacls(&ledger, &["/setowner", "*S-1-5-32-544"]);
        icacls(&ledger, &["/inheritance:r", "/grant:r", "*S-1-5-18:(F)", "*S-1-5-32-544:(F)"]);
        assert!(sddl(&ledger).starts_with("O:BA") && !sddl(&ledger).contains(";BU)"), "{}", sddl(&ledger));
        let error = Ledger::load(&ledger).unwrap_err();
        assert!(error.contains("planted"), "{error}");
        let found = sddl(&data);
        for _ in 0..2 {
            let error = platform::secure_data_directory(&data).unwrap_err();
            assert!(error.contains("trust-ledger.json") && error.contains("planted"), "{error}");
            assert_eq!(aces(&sddl(&data)), aces(&found), "left as it was found");
            let error = Ledger::load(&ledger).unwrap_err();
            assert!(error.contains("planted"), "{error}");
        }

        // Once an administrator has removed it, the folder is closed and a ledger written there is the machine's.
        std::fs::remove_file(&ledger).unwrap();
        platform::secure_data_directory(&data).unwrap();
        assert_machine_only(&data);
        Ledger::empty().save(&ledger).unwrap();
        assert!(Ledger::load(&ledger).unwrap().is_some());
        let _ = std::fs::remove_dir_all(&dir);
    }

    // Any user may read the ledger, so a program can hold it open: without delete sharing it cannot be replaced, and
    // without read sharing it cannot be read. Either way the step fails, and says what to do.
    #[test]
    fn a_ledger_another_program_holds_open_fails_and_says_so() {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{FILE_SHARE_READ, FILE_SHARE_WRITE};
        let dir = tempdir("held");
        let data = dir.join("Harness Companion");
        ensure_machine_directory(&data).unwrap();
        let ledger = data.join("trust-ledger.json");
        Ledger::empty().save(&ledger).unwrap();
        let held = "another program has the trust ledger (";
        with_backup_and_restore_disabled(|| {
            {
                let _reader = std::fs::OpenOptions::new().read(true).share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE).open(&ledger).unwrap();
                let error = Ledger::empty().save(&ledger).unwrap_err();
                assert!(error.contains(held) && error.contains("trust-ledger.json") && error.contains("run setup again"), "{error}");
                assert!(Ledger::load(&ledger).unwrap().is_some(), "a reader that shares reading still lets the ledger be read");
            }
            let _exclusive = std::fs::OpenOptions::new().read(true).share_mode(0).open(&ledger).unwrap();
            let error = Ledger::load(&ledger).unwrap_err();
            assert!(error.contains(held), "{error}");
        });
        Ledger::empty().save(&ledger).unwrap();
        assert!(Ledger::load(&ledger).unwrap().is_some());
        let _ = std::fs::remove_dir_all(&dir);
    }
}

#[cfg(test)]
mod retire_tests {
    use super::retire_running_image;
    use std::cell::RefCell;
    use std::path::{Path, PathBuf};

    /// Uninstall, reinstall, reboot: the queued deletion names the renamed image, never the fixed path a reinstall writes.
    #[test]
    fn a_running_helper_is_renamed_before_its_deletion_is_queued() {
        let helper = Path::new(r"C:\Program Files\Harness Companion\trust-helper.exe");
        let steps = RefCell::new(Vec::<(&str, PathBuf)>::new());
        retire_running_image(helper, "7-1", |from, to| {
            steps.borrow_mut().push(("rename", from.to_path_buf()));
            steps.borrow_mut().push(("to", to.to_path_buf()));
            Ok(())
        }, |retired| {
            steps.borrow_mut().push(("queue", retired.to_path_buf()));
            Ok(())
        })
        .unwrap();
        let retired = PathBuf::from(format!("{}.retired-7-1", helper.display()));
        assert_eq!(steps.into_inner(), [("rename", helper.to_path_buf()), ("to", retired.clone()), ("queue", retired)]);
    }

    #[test]
    fn a_failed_rename_queues_nothing() {
        let helper = Path::new("/opt/harness/trust-helper");
        let error = retire_running_image(helper, "1", |_, _| Err(std::io::Error::other("denied")), |_| panic!("queued after a failed rename"))
            .unwrap_err();
        assert!(error.contains("denied"), "{error}");
        // A deletion that cannot be queued puts the image back, so the removal can run again; before, the renamed image
        // stayed with nothing to delete it and the helper was gone from its path.
        let renames = RefCell::new(Vec::<(PathBuf, PathBuf)>::new());
        let rename = |from: &Path, to: &Path| {
            renames.borrow_mut().push((from.to_path_buf(), to.to_path_buf()));
            Ok(())
        };
        let queued = retire_running_image(helper, "2", rename, |_| Err(std::io::Error::other("no queue"))).unwrap_err();
        assert!(queued.contains("trust-helper.retired-2") && queued.contains("no queue"), "{queued}");
        let retired = PathBuf::from("/opt/harness/trust-helper.retired-2");
        assert_eq!(renames.into_inner(), [(helper.to_path_buf(), retired.clone()), (retired, helper.to_path_buf())]);
        let stuck = retire_running_image(helper, "3", |from, _| if from == helper { Ok(()) } else { Err(std::io::Error::other("held")) }, |_| {
            Err(std::io::Error::other("no queue"))
        })
        .unwrap_err();
        assert!(stuck.contains("no queue") && stuck.contains("held"), "{stuck}");
    }

    /// Retired images a crash or a lost boot deletion left are removed by the next install or removal; nothing else is.
    #[test]
    fn leftover_retired_images_are_removed() {
        let folder = std::env::temp_dir().join(format!("harness-retired-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(folder.join("trust-helper.exe.retired-folder")).unwrap();
        let helper = folder.join("trust-helper.exe");
        for name in ["trust-helper.exe", "trust-helper.exe.retired-7-1", "trust-helper.exe.retired-8-2", "trust-helper.task.xml", "other.exe.retired-1"] {
            std::fs::write(folder.join(name), b"x").unwrap();
        }
        super::remove_retired_images(&helper);
        let mut left: Vec<String> = std::fs::read_dir(&folder).unwrap().map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned()).collect();
        left.sort();
        assert_eq!(left, ["other.exe.retired-1", "trust-helper.exe", "trust-helper.exe.retired-folder", "trust-helper.task.xml"]);
        std::fs::remove_dir_all(&folder).unwrap();
    }
}

#[cfg(test)]
mod schedule_removal_tests {
    use super::schedule_removal_outcome;
    use std::io::{Error, ErrorKind};

    #[test]
    fn a_failed_schedule_removal_is_a_failure_unless_the_task_is_gone() {
        let present = || std::fs::symlink_metadata(std::env::current_exe().unwrap());
        assert_eq!(schedule_removal_outcome(true, present(), b""), Ok(()));
        assert_eq!(schedule_removal_outcome(true, Err(Error::from(ErrorKind::NotFound)), b""), Ok(()));
        // Not found: already removed, whatever the localized text says.
        assert_eq!(schedule_removal_outcome(false, Err(Error::from(ErrorKind::NotFound)), b"ERROR: ..."), Ok(()));
        // Refused with the task still defined: reported, with schtasks' own words.
        let refused = schedule_removal_outcome(false, present(), b"ERROR: Access is denied.").unwrap_err();
        assert!(refused.contains("Access is denied."), "{refused}");
        // The definition cannot be checked: unknown is not success.
        let unknown = schedule_removal_outcome(false, Err(Error::from(ErrorKind::PermissionDenied)), b"ERROR: x").unwrap_err();
        assert!(unknown.contains("unknown"), "{unknown}");
    }
}

#[cfg(test)]
mod ledger_error_tests {
    use super::*;
    use std::io::{Error, ErrorKind};
    use std::path::Path;

    #[test]
    fn a_ledger_held_open_on_windows_says_so_and_nothing_else_is_renamed() {
        let path = Path::new(r"C:\ProgramData\Harness Companion\trust-ledger.json");
        let held = r"another program has the trust ledger (C:\ProgramData\Harness Companion\trust-ledger.json) open. Close that program and run setup again.";
        // Replacing or removing it: a holder without delete sharing gives access denied, one without read sharing a sharing violation.
        for code in [ACCESS_DENIED, SHARING_VIOLATION] {
            assert_eq!(held_open_message(path, &Error::from_raw_os_error(code), true, true).as_deref(), Some(held));
        }
        // Opening it: only a sharing violation is a holder; access denied there is the file's own permissions.
        assert_eq!(held_open_message(path, &Error::from_raw_os_error(SHARING_VIOLATION), true, false).as_deref(), Some(held));
        assert_eq!(held_open_message(path, &Error::from_raw_os_error(ACCESS_DENIED), true, false), None);
        // Not found, any other code, or an error with no code keeps its own text; elsewhere 5 and 32 mean other errors.
        for error in [Error::from_raw_os_error(2), Error::from_raw_os_error(1224), Error::other("planted"), Error::from(ErrorKind::PermissionDenied)] {
            assert_eq!(held_open_message(path, &error, true, true), None, "{error}");
        }
        for code in [ACCESS_DENIED, SHARING_VIOLATION] {
            for changing in [false, true] {
                assert_eq!(held_open_message(path, &Error::from_raw_os_error(code), false, changing), None);
            }
        }
    }

    #[cfg(unix)]
    #[test]
    fn a_ledger_error_here_keeps_the_systems_text() {
        let path = Path::new("/var/lib/harness-companion/trust-ledger.json");
        for code in [libc::EACCES, libc::EIO, libc::EPIPE] {
            let error = Error::from_raw_os_error(code);
            for changing in [false, true] {
                assert_eq!(ledger_file_error(path, &error, changing), error.to_string());
            }
        }
    }
}
