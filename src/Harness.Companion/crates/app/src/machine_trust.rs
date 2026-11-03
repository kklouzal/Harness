//! The app's side of machine trust (spec 10.3, 12.2): reads the ledger, fetches the public trust
//! document, spools it for the helper as this user's own file, and works out what to acknowledge.
//! It can never install or remove anything itself.
use crate::failure::{Failure, codes};
use crate::http::HttpClient;
use harness_companion_protocol::{TRUST_DOC_BYTES, TRUST_HELPER_CONTRACT};
use harness_companion_trust::MachinePaths;
use harness_companion_trust::cert::{Cert, root_urn};
use harness_companion_trust::ledger::Ledger;
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize, Default, PartialEq, Eq)]
pub struct DeviceCaGenerations {
    pub active_generation: i64,
    #[serde(default)]
    pub staged_generation: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default, PartialEq, Eq)]
pub struct Transition {
    #[serde(default)]
    pub started_at: Option<String>,
    #[serde(default)]
    pub cutover_at: Option<String>,
    #[serde(default)]
    pub failure: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct DocumentStep {
    pub root_pem: String,
    pub cross_certificate_pem: String,
}

/// The app's reading of `GET /api/companion/trust`. It is untrusted except what signatures prove,
/// which is the helper's job.
#[derive(Debug, Clone, Serialize, Deserialize, Default, PartialEq, Eq)]
pub struct TrustDocument {
    pub schema: u32,
    pub instance_id: String,
    pub trust_generation: i64,
    pub companion_url: String,
    pub phase: String,
    #[serde(default)]
    pub steps: Vec<DocumentStep>,
    #[serde(default)]
    pub retirements: Vec<String>,
    #[serde(default)]
    pub transition: Option<Transition>,
    #[serde(default)]
    pub device_ca: DeviceCaGenerations,
}

impl TrustDocument {
    /// The highest generation a published step claims in its signed URN, if readable.
    pub fn highest_step_generation(&self) -> Option<i64> {
        self.steps.iter().filter_map(|s| Cert::from_pem(&s.cross_certificate_pem).ok()).filter_map(|c| root_urn(&c).ok()).map(|(_, g)| g).max()
    }
}

/// Fetches the exact bytes and refuses a document for another instance or a lower generation.
pub async fn fetch(http: &HttpClient, companion_url: &str, instance_id: &str, known_generation: i64) -> Result<(TrustDocument, Vec<u8>), Failure> {
    let bytes = http.get_bytes(companion_url, "/api/companion/trust", TRUST_DOC_BYTES as usize).await?;
    let document: TrustDocument = serde_json::from_slice(&bytes).map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("The trust document does not parse: {e}")))?;
    if document.schema != 1 {
        return Err(Failure::retryable(codes::SERVER_UNREACHABLE, format!("Unsupported trust document schema {}.", document.schema)));
    }
    if document.instance_id != instance_id {
        return Err(Failure::new(codes::WRONG_INSTANCE, "The trust document belongs to another Harness."));
    }
    if document.trust_generation < known_generation {
        return Err(Failure::new(codes::TRUST_REPAIR_REQUIRED, format!("Harness published trust generation {}, below this computer's {known_generation}.", document.trust_generation)));
    }
    Ok((document, bytes))
}

/// What this user's install knows of the machine's trust state.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct MachineView {
    pub helper_installed: bool,
    pub helper_outdated: bool,
    /// The instance's generation in the ledger.
    pub generation: Option<i64>,
    pub fingerprints: Vec<String>,
    pub policy_conflicts: Vec<String>,
}

pub fn read_machine_view(machine: &MachinePaths, instance_id: &str) -> MachineView {
    match Ledger::load(&machine.ledger) {
        Ok(Some(ledger)) => {
            let entry = ledger.instance(instance_id);
            MachineView {
                // The ledger can outlive the helper: trust removal keeps it for a root it does not own.
                helper_installed: machine.helper.exists(),
                helper_outdated: ledger.helper_contract != TRUST_HELPER_CONTRACT,
                generation: entry.map(|i| i.generation),
                fingerprints: entry.map(|i| i.roots.iter().filter(|r| !r.pending).map(|r| r.fingerprint_sha256.clone()).collect()).unwrap_or_default(),
                policy_conflicts: ledger.policy_conflicts,
            }
        }
        _ => MachineView::default(),
    }
}

/// Hands the document to the helper as this user's own file, or removes that file once the ledger
/// shows it applied (spec 10.3). The sticky directory means only this user can remove it.
pub fn sync_spool(machine: &MachinePaths, file_name: &str, document: &TrustDocument, bytes: &[u8], view: &MachineView) -> Result<(), Failure> {
    let path = machine.spool.join(file_name);
    let wanted = document.highest_step_generation().is_some_and(|g| view.generation.is_none_or(|have| g > have)) || !document.retirements.is_empty();
    if wanted {
        if !machine.spool.is_dir() {
            return Err(Failure::new(codes::TRUST_HELPER_OUTDATED, "The trust helper's spool is missing. Run a freshly downloaded setup file."));
        }
        if std::fs::read(&path).map(|existing| existing == bytes).unwrap_or(false) {
            return Ok(());
        }
        harness_companion_trust::write_atomic(&path, bytes, 0o644).map_err(|e| Failure::io("trust spool", e))
    } else {
        match std::fs::remove_file(&path) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(Failure::io("trust spool", e)),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn machine() -> (MachinePaths, std::path::PathBuf) {
        let dir = std::env::temp_dir().join(format!("harness-mt-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(dir.join("spool")).unwrap();
        (MachinePaths { ledger: dir.join("ledger.json"), spool: dir.join("spool"), helper: dir.join("helper") }, dir)
    }

    fn document(retirements: Vec<String>) -> TrustDocument {
        TrustDocument { schema: 1, instance_id: "i".into(), trust_generation: 1, companion_url: "https://c".into(), phase: "stable".into(), retirements, ..Default::default() }
    }

    #[test]
    fn spool_file_appears_only_while_needed_and_is_removed_after() {
        let (machine, dir) = machine();
        let view = MachineView { helper_installed: true, generation: Some(1), ..Default::default() };
        sync_spool(&machine, "d.json", &document(vec![]), b"{}", &view).unwrap();
        assert!(!machine.spool.join("d.json").exists(), "a stable document needs no spool file");
        sync_spool(&machine, "d.json", &document(vec!["pem".into()]), b"doc", &view).unwrap();
        assert_eq!(std::fs::read(machine.spool.join("d.json")).unwrap(), b"doc");
        sync_spool(&machine, "d.json", &document(vec![]), b"{}", &view).unwrap();
        assert!(!machine.spool.join("d.json").exists(), "the companion removes its own file");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_missing_spool_is_reported_as_an_outdated_helper() {
        let (mut machine, dir) = machine();
        machine.spool = dir.join("absent");
        let error = sync_spool(&machine, "d.json", &document(vec!["pem".into()]), b"doc", &MachineView::default()).unwrap_err();
        assert_eq!(error.code, codes::TRUST_HELPER_OUTDATED);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
