//! The machine trust ledger (spec 4.2): written only by the trust step and the helper.
use serde::{Deserialize, Serialize};
use std::path::Path;

pub const SCHEMA: u32 = 1;
/// A ledger larger than this was not written by this code.
const MAX_LEDGER_BYTES: u64 = 4 * 1024 * 1024;

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct Ledger {
    pub schema: u32,
    pub helper_contract: i64,
    pub instances: Vec<InstanceEntry>,
    /// Machine-wide browser policy entries this product owns.
    #[serde(default)]
    pub policy_files: Vec<String>,
    /// Foreign browser policy files that also set the same policy; shown, never edited.
    #[serde(default)]
    pub policy_conflicts: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct InstanceEntry {
    pub instance_id: String,
    pub generation: i64,
    pub roots: Vec<RootEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct RootEntry {
    pub fingerprint_sha256: String,
    pub generation: i64,
    pub certificate_der_b64: String,
    pub not_after: i64,
    /// False when the certificate was already in the store: being owned governs removal only.
    pub owned: bool,
    /// Store or file entry, for exact removal.
    pub store_entry: String,
    /// Set while the store change is in flight, so a crash does not misread it as predating.
    #[serde(default)]
    pub pending: bool,
}

impl RootEntry {
    pub fn der(&self) -> Result<Vec<u8>, String> {
        use base64::Engine;
        base64::engine::general_purpose::STANDARD.decode(&self.certificate_der_b64).map_err(|e| format!("ledger certificate: {e}"))
    }
}

impl Ledger {
    pub fn empty() -> Self {
        Self { schema: SCHEMA, helper_contract: harness_companion_protocol::TRUST_HELPER_CONTRACT, ..Default::default() }
    }

    /// `Ok(None)` when no ledger exists yet.
    pub fn load(path: &Path) -> Result<Option<Self>, String> {
        let metadata = match std::fs::symlink_metadata(path) {
            Ok(m) => m,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
            Err(e) => return Err(format!("ledger: {e}")),
        };
        if !metadata.is_file() || metadata.len() > MAX_LEDGER_BYTES {
            return Err("ledger is not a regular bounded file".into());
        }
        // A directory someone else planted, with a forged ledger in it, would decide what machine rights add.
        if let Some(parent) = path.parent() {
            crate::apply::require_machine_owned(parent)?;
        }
        let bytes = std::fs::read(path).map_err(|e| format!("ledger: {e}"))?;
        let ledger: Ledger = serde_json::from_slice(&bytes).map_err(|e| format!("ledger: {e}"))?;
        if ledger.schema != SCHEMA {
            return Err(format!("ledger schema {} is not supported", ledger.schema));
        }
        Ok(Some(ledger))
    }

    pub fn save(&self, path: &Path) -> Result<(), String> {
        if let Some(parent) = path.parent() {
            crate::apply::ensure_machine_directory(parent).map_err(|e| format!("ledger directory: {e}"))?;
        }
        let bytes = serde_json::to_vec_pretty(self).map_err(|e| format!("ledger: {e}"))?;
        crate::write_atomic(path, &bytes, 0o644).map_err(|e| format!("ledger: {e}"))
    }

    pub fn instance(&self, id: &str) -> Option<&InstanceEntry> {
        self.instances.iter().find(|i| i.instance_id == id)
    }

    pub fn instance_mut(&mut self, id: &str) -> Option<&mut InstanceEntry> {
        self.instances.iter_mut().find(|i| i.instance_id == id)
    }

    /// Every root this machine's ledger knows, for browser policy.
    pub fn all_root_ders(&self) -> Vec<Vec<u8>> {
        self.instances.iter().flat_map(|i| i.roots.iter()).filter_map(|r| r.der().ok()).collect()
    }
}
