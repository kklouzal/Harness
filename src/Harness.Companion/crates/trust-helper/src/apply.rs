//! The state changes: the scheduled run, the elevated trust step and trust removal.
use crate::cert::Cert;
use crate::ledger::{InstanceEntry, Ledger, RootEntry};
use crate::store::MachineStore;
use crate::validate::{self, Plan};
use crate::{MachinePaths, spool};
use base64::Engine;

/// What one scheduled run did, for its log line. Never contains document contents.
#[derive(Debug, Default)]
pub struct RunReport {
    pub added: Vec<String>,
    pub removed: Vec<String>,
    pub refused: Vec<(String, String)>,
}

/// The helper's one scheduled job. With no ledger there is nothing it may authorize against.
pub fn run(paths: &MachinePaths, store: &mut dyn MachineStore, now: i64) -> Result<RunReport, String> {
    let mut report = RunReport::default();
    let Some(mut ledger) = Ledger::load(&paths.ledger)? else { return Ok(report) };
    let mut changed = finish_pending(&mut ledger, store)?;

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
        remove_root(&mut ledger, store, &instance, &fingerprint)?;
        report.removed.push(fingerprint);
        changed = true;
    }
    if changed {
        commit(paths, &mut ledger, store)?;
    }
    Ok(report)
}

/// A crash can leave store changes unapplied behind a `pending` entry; finish them idempotently.
fn finish_pending(ledger: &mut Ledger, store: &mut dyn MachineStore) -> Result<bool, String> {
    let mut changed = false;
    for instance in &mut ledger.instances {
        for root in instance.roots.iter_mut().filter(|r| r.pending) {
            root.store_entry = store.add(&root.der()?, &root.fingerprint_sha256)?;
            root.pending = false;
            changed = true;
        }
    }
    Ok(changed)
}

fn apply_plan(paths: &MachinePaths, ledger: &mut Ledger, store: &mut dyn MachineStore, plan: Plan, report: &mut RunReport) -> Result<(), String> {
    // Record the intent first: a crash after this finishes the same exact change on the next run.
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
        remove_root(ledger, store, instance, fingerprint)?;
        report.removed.push(fingerprint.clone());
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

fn remove_root(ledger: &mut Ledger, store: &mut dyn MachineStore, instance: &str, fingerprint: &str) -> Result<(), String> {
    let entry = ledger.instance_mut(instance).ok_or("instance vanished from the ledger")?;
    if let Some(position) = entry.roots.iter().position(|r| r.fingerprint_sha256 == fingerprint) {
        let root = &entry.roots[position];
        if root.owned {
            store.remove(&root.der()?, fingerprint, &root.store_entry)?;
        }
        entry.roots.remove(position);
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
    finish_pending(&mut ledger, store)?;
    commit(paths, &mut ledger, store)
}

/// `trust-remove` (spec 11.1, 18.3): only exact owned entries; adds nothing.
pub fn trust_remove(paths: &MachinePaths, store: &mut dyn MachineStore) -> Result<Vec<String>, String> {
    let Some(mut ledger) = Ledger::load(&paths.ledger)? else { return Ok(Vec::new()) };
    let mut removed = Vec::new();
    for instance in &mut ledger.instances {
        instance.roots.retain(|root| {
            if !root.owned {
                return true;
            }
            match root.der().and_then(|der| store.remove(&der, &root.fingerprint_sha256, &root.store_entry)) {
                Ok(()) => {
                    removed.push(root.fingerprint_sha256.clone());
                    false
                }
                Err(reason) => {
                    eprintln!("could not remove {}: {reason}", root.fingerprint_sha256);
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
            Err(e) => return Err(format!("ledger: {e}")),
        }
    } else {
        ledger.save(&paths.ledger)?;
    }
    Ok(removed)
}

/// Installs the helper with machine-only write access and registers its schedule (spec 10.3, 11.3).
pub fn install_helper(paths: &MachinePaths, helper: &[u8]) -> Result<(), String> {
    let parent = paths.helper.parent().ok_or("helper path has no parent")?;
    std::fs::create_dir_all(parent).map_err(|e| format!("{}: {e}", parent.display()))?;
    if let Some(dir) = paths.ledger.parent() {
        std::fs::create_dir_all(dir).map_err(|e| format!("{}: {e}", dir.display()))?;
    }
    crate::write_atomic(&paths.helper, helper, 0o755).map_err(|e| format!("{}: {e}", paths.helper.display()))?;
    platform::prepare_spool(&paths.spool)?;
    platform::register_schedule(paths)
}

/// Removes the schedule and the helper binary. The spool stays empty-or-user-owned: nothing with
/// machine rights deletes files in it.
pub fn uninstall_helper(paths: &MachinePaths) -> Result<(), String> {
    platform::unregister_schedule()?;
    platform::remove_helper_binary(&paths.helper)
}

#[cfg(unix)]
mod platform {
    use crate::MachinePaths;
    use std::os::unix::fs::PermissionsExt;
    use std::path::Path;
    use std::process::Command;

    const SERVICE: &str = "/etc/systemd/system/harness-companion-trust.service";
    const TIMER: &str = "/etc/systemd/system/harness-companion-trust.timer";
    const SYSTEMCTL: &str = "/usr/bin/systemctl";

    /// Writable paths are what update-ca-certificates needs on Ubuntu 26.04, plus the ledger and
    /// browser policy, from an strace run (review/companion-20261102/core-notes.md). /var/lib/dpkg
    /// stays read-only on purpose: the Java hook's `dpkg --triggers-only` could run any package's
    /// maintainer scripts, which do not belong in this sandbox. That hook then fails harmlessly after
    /// recording its pending list, which the next package trigger applies.
    pub fn service_unit(helper: &Path) -> String {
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
             ReadWritePaths=/var/lib/harness-companion /usr/local/share/ca-certificates /etc/ssl/certs -/etc/ca-certificates -/etc/opt/chrome/policies/managed -/var/lib/ca-certificates-java\n\
             TimeoutStartSec=120\n",
            helper.display()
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
        // Policy directory must exist for the sandbox's optional ReadWritePaths to apply.
        std::fs::create_dir_all("/etc/opt/chrome/policies/managed").map_err(|e| format!("chrome policy directory: {e}"))?;
        crate::write_atomic(Path::new(SERVICE), service_unit(&paths.helper).as_bytes(), 0o644).map_err(|e| format!("{SERVICE}: {e}"))?;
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
    use std::path::Path;
    use std::process::Command;
    use windows_sys::Win32::Security::Authorization::{ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1};
    use windows_sys::Win32::Security::{DACL_SECURITY_INFORMATION, PROTECTED_DACL_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, SetFileSecurityW};
    use windows_sys::Win32::Storage::FileSystem::{MOVEFILE_DELAY_UNTIL_REBOOT, MoveFileExW};

    const TASK: &str = r"Harness Companion\Trust Helper";
    /// SYSTEM and Administrators full control; Users may create files and traverse; CREATOR OWNER
    /// gets full control over what they created, so each user removes only their own (spec 10.3).
    const SPOOL_SDDL: &str = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1000A2;;;BU)(A;OIIO;FA;;;CO)";
    /// The ledger's directory. ProgramData lets Users create files by default, and the ledger must
    /// be written only by the trust step and helper (spec 4.2).
    const DATA_SDDL: &str = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;GR;;;BU)";

    fn wide(text: &std::ffi::OsStr) -> Vec<u16> {
        text.encode_wide().chain(Some(0)).collect()
    }

    fn system32(tool: &str) -> std::path::PathBuf {
        let root = std::env::var_os("SystemRoot").unwrap_or_else(|| r"C:\Windows".into());
        std::path::PathBuf::from(root).join("System32").join(tool)
    }

    pub fn prepare_spool(spool: &Path) -> Result<(), String> {
        std::fs::create_dir_all(spool).map_err(|e| format!("{}: {e}", spool.display()))?;
        if let Some(data) = spool.parent() {
            set_dacl(data, DATA_SDDL)?;
        }
        set_dacl(spool, SPOOL_SDDL)
    }

    fn set_dacl(target: &Path, descriptor_text: &str) -> Result<(), String> {
        let sddl = wide(std::ffi::OsStr::new(descriptor_text));
        let path = wide(target.as_os_str());
        let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
        // SAFETY: both strings are NUL-terminated; `descriptor` receives a LocalAlloc'ed block that
        // lives for the rest of this short-lived elevated process.
        let converted = unsafe { ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.as_ptr(), SDDL_REVISION_1, &mut descriptor, std::ptr::null_mut()) };
        if converted == 0 {
            return Err(format!("security descriptor: {}", std::io::Error::last_os_error()));
        }
        // SAFETY: `path` is NUL-terminated and `descriptor` is valid.
        let set = unsafe { SetFileSecurityW(path.as_ptr(), DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION, descriptor) };
        if set == 0 {
            return Err(format!("permissions of {}: {}", target.display(), std::io::Error::last_os_error()));
        }
        Ok(())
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
        let output = Command::new(system32("schtasks.exe"))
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

    pub fn unregister_schedule() -> Result<(), String> {
        let output = Command::new(system32("schtasks.exe")).args(["/Delete", "/F", "/TN", TASK]).output().map_err(|e| format!("schtasks: {e}"))?;
        let _ = output;
        Ok(())
    }

    pub fn remove_helper_binary(helper: &Path) -> Result<(), String> {
        // The running helper cannot delete its own image; remove it at the next boot.
        match std::fs::remove_file(helper) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(_) => {
                let path = wide(helper.as_os_str());
                // SAFETY: `path` is NUL-terminated; a null destination requests deletion.
                if unsafe { MoveFileExW(path.as_ptr(), std::ptr::null(), MOVEFILE_DELAY_UNTIL_REBOOT) } == 0 {
                    return Err(format!("{}: {}", helper.display(), std::io::Error::last_os_error()));
                }
                Ok(())
            }
        }
    }
}
