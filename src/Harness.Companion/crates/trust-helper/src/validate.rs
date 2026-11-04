//! Deciding what a trust document may change (spec 10.3). Pure: no store access beyond the
//! `installed` predicate, so every refusal in acceptance test A73 can be exercised directly.
use crate::cert::{self, Cert};
use crate::ledger::{InstanceEntry, Ledger};
use serde::Deserialize;

/// Only these fields of the document matter here. Every claim is re-derived from signed data.
#[derive(Debug, Deserialize)]
pub struct TrustDocument {
    pub schema: u32,
    #[serde(default)]
    pub steps: Vec<Step>,
    #[serde(default)]
    pub retirements: Vec<String>,
}

#[derive(Debug, Deserialize)]
pub struct Step {
    pub root_pem: String,
    pub cross_certificate_pem: String,
}

#[derive(Debug, Clone)]
pub struct ValidatedRoot {
    pub instance_id: String,
    pub generation: i64,
    pub root: Cert,
}

#[derive(Debug, Default)]
pub struct Plan {
    pub add: Vec<ValidatedRoot>,
    /// (instance, fingerprint) of owned roots a signed retirement removes.
    pub retire: Vec<(String, String)>,
    pub notes: Vec<String>,
}

impl Plan {
    pub fn is_empty(&self) -> bool {
        self.add.is_empty() && self.retire.is_empty()
    }
}

/// Validates the whole document before anything acts on it; any failure refuses all of it.
pub fn plan_document(bytes: &[u8], ledger: &Ledger, now: i64, installed: &dyn Fn(&[u8]) -> bool) -> Result<Plan, String> {
    let document: TrustDocument = serde_json::from_slice(bytes).map_err(|e| format!("document does not parse: {e}"))?;
    if document.schema != 1 {
        return Err(format!("unsupported document schema {}", document.schema));
    }
    if document.steps.len() > 64 || document.retirements.len() > 64 {
        return Err("too many steps".into());
    }
    let mut plan = Plan::default();
    // Generation progress per instance, and roots validated earlier in this document.
    let mut progress: Vec<(String, i64)> = Vec::new();
    let mut recognized = false;
    let mut unrecognized_spent: Option<String> = None;
    for step in &document.steps {
        let cross = Cert::from_pem(&step.cross_certificate_pem)?;
        let (instance, generation) = cert::root_urn(&cross)?;
        let entry = ledger.instance(&instance).ok_or_else(|| format!("instance {instance} is not in the ledger"))?;
        let current = progress.iter().find(|(i, _)| *i == instance).map(|(_, g)| *g).unwrap_or(entry.generation);
        let root = Cert::from_pem(&step.root_pem)?;
        if generation <= current {
            // Spent steps stay published until their root expires. The signed claim must still be the
            // root recorded for it. One already retired from the ledger has no record, and it changes
            // nothing here, so it must not stop the document's later steps: a document with no step
            // this ledger knows and nothing new is refused below.
            if entry.roots.iter().any(|r| r.generation == generation && r.fingerprint_sha256 == root.fingerprint) {
                recognized = true;
                plan.notes.push(format!("generation {generation} already applied"));
            } else {
                unrecognized_spent.get_or_insert(format!("generation {generation} is not above the installed generation {current}"));
            }
            continue;
        }
        if generation != current + 1 {
            return Err(format!("generation {generation} skips from {current}"));
        }
        if !root.is_p256 || !root.is_ca || !root.self_signed() || !root.valid_at(now) {
            return Err("new root is not a valid self-signed P-256 CA".into());
        }
        if !cross.is_ca || !cross.valid_at(now) {
            return Err("cross-certificate is not a currently valid CA certificate".into());
        }
        if cross.subject != root.subject || cross.spki != root.spki {
            return Err("cross-certificate does not name the new root's exact subject and key".into());
        }
        let authorized = authorizers(entry, &plan, &instance, now, installed)?.iter().any(|a| cross.signed_directly_by(a));
        if !authorized {
            return Err("cross-certificate is not directly signed by an installed root".into());
        }
        plan.add.push(ValidatedRoot { instance_id: instance.clone(), generation, root });
        match progress.iter_mut().find(|(i, _)| *i == instance) {
            Some(slot) => slot.1 = generation,
            None => progress.push((instance, generation)),
        }
    }
    if let Some(refused) = unrecognized_spent
        && !recognized
        && plan.add.is_empty()
    {
        return Err(refused);
    }
    for pem in &document.retirements {
        let leaf = Cert::from_pem(pem)?;
        let (instance, old_fingerprint) = cert::retire_urn(&leaf)?;
        let entry = ledger.instance(&instance).ok_or_else(|| format!("instance {instance} is not in the ledger"))?;
        if leaf.is_ca {
            return Err("retirement is not a leaf".into());
        }
        // Its step outlives it by years, and a later step in this document must not be held back by it.
        if !leaf.valid_at(now) {
            plan.notes.push("retirement is outside its validity and authorizes nothing".into());
            continue;
        }
        let Some(old) = entry.roots.iter().find(|r| r.fingerprint_sha256 == old_fingerprint) else {
            plan.notes.push("retired root is not in the ledger".into());
            continue;
        };
        let newer = newer_roots(entry, &plan, &instance, old.generation, now, installed)?;
        if !newer.iter().any(|r| leaf.signed_directly_by(r)) {
            return Err("retirement is not directly signed by a newer installed root".into());
        }
        if !old.owned {
            plan.notes.push("retired root predates this product and stays".into());
            continue;
        }
        let already = plan.retire.iter().filter(|(i, _)| *i == instance).count();
        let added = plan.add.iter().filter(|a| a.instance_id == instance).count();
        if entry.roots.len() + added <= already + 1 {
            return Err("a retirement cannot remove the last root".into());
        }
        plan.retire.push((instance.clone(), old_fingerprint));
    }
    Ok(plan)
}

/// Being installed is what authorizes; ledger membership names the candidates for this instance.
fn authorizers(entry: &InstanceEntry, plan: &Plan, instance: &str, now: i64, installed: &dyn Fn(&[u8]) -> bool) -> Result<Vec<Cert>, String> {
    let mut out = Vec::new();
    for root in entry.roots.iter().filter(|r| !r.pending) {
        let der = root.der()?;
        if installed(&der) {
            let cert = Cert::parse(&der)?;
            if cert.valid_at(now) {
                out.push(cert);
            }
        }
    }
    out.extend(plan.add.iter().filter(|a| a.instance_id == instance).map(|a| a.root.clone()));
    Ok(out)
}

fn newer_roots(entry: &InstanceEntry, plan: &Plan, instance: &str, than: i64, now: i64, installed: &dyn Fn(&[u8]) -> bool) -> Result<Vec<Cert>, String> {
    let mut out = Vec::new();
    for root in entry.roots.iter().filter(|r| !r.pending && r.generation > than) {
        let der = root.der()?;
        if installed(&der) {
            let cert = Cert::parse(&der)?;
            if cert.valid_at(now) {
                out.push(cert);
            }
        }
    }
    out.extend(plan.add.iter().filter(|a| a.instance_id == instance && a.generation > than).map(|a| a.root.clone()));
    Ok(out)
}

/// Owned roots past their expiry that are not the instance's last root.
pub fn expired_roots(ledger: &Ledger, now: i64) -> Vec<(String, String)> {
    let mut out = Vec::new();
    for instance in &ledger.instances {
        let mut remaining = instance.roots.len();
        for root in &instance.roots {
            if root.owned && root.not_after < now && remaining > 1 {
                out.push((instance.instance_id.clone(), root.fingerprint_sha256.clone()));
                remaining -= 1;
            }
        }
    }
    out
}
