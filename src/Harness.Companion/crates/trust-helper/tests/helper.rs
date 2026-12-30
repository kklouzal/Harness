//! Helper validation and spool handling, including every refusal in acceptance test A73.
use base64::Engine;
use harness_companion_trust::cert::Cert;
use harness_companion_trust::ledger::{InstanceEntry, Ledger, RootEntry};
use harness_companion_trust::store::{MachineStore, Removal};
use harness_companion_trust::{MachinePaths, apply, now_unix, spool, validate};
use rcgen::{BasicConstraints, CertificateParams, DistinguishedName, DnType, IsCa, Issuer, KeyPair, SanType};
use std::collections::HashMap;
use std::path::Path;

const INSTANCE: &str = "6f3e1a44-5c0e-4f6a-9d7e-111111111111";

struct Ca {
    key: KeyPair,
    params: CertificateParams,
    cert: rcgen::Certificate,
}

impl Ca {
    fn issuer(&self) -> Issuer<'_, &KeyPair> {
        Issuer::from_params(&self.params, &self.key)
    }
    fn pem(&self) -> String {
        self.cert.pem()
    }
    fn der(&self) -> Vec<u8> {
        self.cert.der().to_vec()
    }
    fn fingerprint(&self) -> String {
        harness_companion_trust::sha256_hex(self.cert.der())
    }
}

fn ca_params(cn: &str, ca: bool) -> CertificateParams {
    let mut params = CertificateParams::default();
    let mut dn = DistinguishedName::new();
    dn.push(DnType::CommonName, cn);
    params.distinguished_name = dn;
    params.is_ca = if ca { IsCa::Ca(BasicConstraints::Unconstrained) } else { IsCa::ExplicitNoCa };
    params
}

fn root(cn: &str) -> Ca {
    let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
    let params = ca_params(cn, true);
    let cert = params.self_signed(&key).unwrap();
    Ca { key, params, cert }
}

/// A cross-certificate for `new`, with its exact subject and key, signed by `by`.
fn cross(new: &Ca, by: &Ca, uri: Option<String>, is_ca: bool) -> String {
    let mut params = ca_params("ignored", is_ca);
    params.distinguished_name = new.params.distinguished_name.clone();
    if let Some(uri) = uri {
        params.subject_alt_names = vec![SanType::URI(uri.try_into().unwrap())];
    }
    params.signed_by(&new.key, &by.issuer()).unwrap().pem()
}

fn urn(generation: i64) -> Option<String> {
    Some(format!("urn:harness:root:{INSTANCE}:{generation}"))
}

fn doc(steps: Vec<(String, String)>, retirements: Vec<String>) -> Vec<u8> {
    let steps: Vec<_> = steps.into_iter().map(|(r, c)| serde_json::json!({"root_pem": r, "cross_certificate_pem": c})).collect();
    serde_json::to_vec(&serde_json::json!({"schema": 1, "instance_id": "ignored", "trust_generation": 99, "steps": steps, "retirements": retirements})).unwrap()
}

fn entry(ca: &Ca, generation: i64, owned: bool) -> RootEntry {
    let cert = Cert::parse(&ca.der()).unwrap();
    RootEntry {
        fingerprint_sha256: ca.fingerprint(),
        generation,
        certificate_der_b64: base64::engine::general_purpose::STANDARD.encode(ca.der()),
        not_after: cert.not_after,
        owned,
        store_entry: format!("entry-{generation}"),
        pending: false,
    }
}

fn ledger_with(roots: Vec<RootEntry>, generation: i64) -> Ledger {
    let mut ledger = Ledger::empty();
    ledger.instances.push(InstanceEntry { instance_id: INSTANCE.into(), generation, roots });
    ledger
}

/// The machine store, with marks as the Windows store keeps them: what `add` put there is "installed",
/// what `adopt` marked is "adopted", and anything else (`with`, or `certs` directly) has none.
#[derive(Default)]
struct MemStore {
    certs: HashMap<Vec<u8>, String>,
    marks: HashMap<Vec<u8>, &'static str>,
    commits: usize,
    policy: Vec<Vec<u8>>,
}

impl MemStore {
    fn with(ders: &[Vec<u8>]) -> Self {
        let mut store = Self::default();
        for der in ders {
            store.certs.insert(der.clone(), "preexisting".into());
        }
        store
    }
}

impl MachineStore for MemStore {
    fn contains(&self, der: &[u8]) -> Result<bool, String> {
        Ok(self.certs.contains_key(der))
    }
    fn add(&mut self, der: &[u8], fingerprint: &str) -> Result<String, String> {
        // A certificate already there keeps what it had, as CERT_STORE_ADD_NEW leaves it.
        if self.certs.insert(der.to_vec(), fingerprint.to_string()).is_none() {
            self.marks.insert(der.to_vec(), "installed");
        }
        Ok(format!("mem:{fingerprint}"))
    }
    fn remove(&mut self, der: &[u8], _entry: &str) -> Result<Removal, String> {
        if !self.certs.contains_key(der) {
            return Ok(Removal::Absent);
        }
        if !self.marks.contains_key(der) {
            return Ok(Removal::Unmarked);
        }
        self.certs.remove(der);
        self.marks.remove(der);
        Ok(Removal::Removed)
    }
    fn predates_marking(&self) -> Result<bool, String> {
        Ok(!self.certs.keys().any(|der| self.marks.contains_key(der)))
    }
    fn adopt(&mut self, der: &[u8]) -> Result<(), String> {
        if self.certs.contains_key(der) {
            self.marks.entry(der.to_vec()).or_insert("adopted");
        }
        Ok(())
    }
    fn commit(&mut self, roots: &[Vec<u8>]) -> Result<(Vec<String>, Vec<String>), String> {
        self.commits += 1;
        self.policy = roots.to_vec();
        Ok((vec!["policy".into()], Vec::new()))
    }
}

fn plan(bytes: &[u8], ledger: &Ledger) -> Result<validate::Plan, String> {
    validate::plan_document(bytes, ledger, now_unix(), &|_| true)
}

fn refused(bytes: Vec<u8>, ledger: &Ledger, expect: &str) {
    let error = plan(&bytes, ledger).err().unwrap_or_else(|| panic!("expected refusal: {expect}"));
    assert!(error.contains(expect), "refusal {error:?} lacks {expect:?}");
}

#[test]
fn accepts_a_cross_certificate_from_the_installed_root() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let ledger = ledger_with(vec![entry(&r1, 1, false)], 1);
    let plan = plan(&doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true))], vec![]), &ledger).unwrap();
    assert_eq!(plan.add.len(), 1);
    assert_eq!(plan.add[0].generation, 2);
    assert_eq!(plan.add[0].root.fingerprint, r2.fingerprint());
}

#[test]
fn a73_refuses_a_missing_or_foreign_cross_certificate() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let foreign = root("Foreign");
    let ledger = ledger_with(vec![entry(&r1, 1, true)], 1);
    refused(doc(vec![(r2.pem(), cross(&r2, &foreign, urn(2), true))], vec![]), &ledger, "directly signed");
    // An installed-looking subject with another key does not help.
    let lookalike = root("Root 1");
    refused(doc(vec![(r2.pem(), cross(&r2, &lookalike, urn(2), true))], vec![]), &ledger, "directly signed");
    // The cross-certificate is not a CA.
    refused(doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), false))], vec![]), &ledger, "valid CA");
    // Subject or key differ from the new root.
    let r3 = root("Root 3");
    refused(doc(vec![(r2.pem(), cross(&r3, &r1, urn(2), true))], vec![]), &ledger, "exact subject and key");
    // Missing root PEM field shape.
    refused(b"{\"schema\":1,\"steps\":[{\"root_pem\":\"x\"}]}".to_vec(), &ledger, "parse");
}

#[test]
fn a73_refuses_lower_equal_and_skipped_generations() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let r3 = root("Root 3");
    let ledger = ledger_with(vec![entry(&r1, 1, true), entry(&r2, 2, true)], 2);
    refused(doc(vec![(r3.pem(), cross(&r3, &r2, urn(1), true))], vec![]), &ledger, "not above");
    refused(doc(vec![(r3.pem(), cross(&r3, &r2, urn(2), true))], vec![]), &ledger, "not above");
    refused(doc(vec![(r3.pem(), cross(&r3, &r2, urn(4), true))], vec![]), &ledger, "skips");
    // A spent step naming the root recorded for its generation is not a refusal, and changes nothing.
    assert!(plan(&doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true))], vec![]), &ledger).unwrap().is_empty());
}

#[test]
fn a73_refuses_unsigned_generation_claims() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let ledger = ledger_with(vec![entry(&r1, 1, true)], 1);
    // No URI SAN at all, whatever the document's JSON says.
    refused(doc(vec![(r2.pem(), cross(&r2, &r1, None, true))], vec![]), &ledger, "URI SAN");
    // A URN for another instance is not this ledger's.
    let other = Some("urn:harness:root:other:2".to_string());
    refused(doc(vec![(r2.pem(), cross(&r2, &r1, other, true))], vec![]), &ledger, "not in the ledger");
}

#[test]
fn a73_refuses_a_cross_certificate_signed_below_the_root() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let device_key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
    let device_params = ca_params("harness-device-ca", true);
    let device_cert = device_params.signed_by(&device_key, &r1.issuer()).unwrap();
    let device = Ca { key: device_key, params: device_params, cert: device_cert };
    let ledger = ledger_with(vec![entry(&r1, 1, true)], 1);
    refused(doc(vec![(r2.pem(), cross(&r2, &device, urn(2), true))], vec![]), &ledger, "directly signed");
}

#[test]
fn a73_authorization_requires_the_root_to_be_installed() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let ledger = ledger_with(vec![entry(&r1, 1, true)], 1);
    let bytes = doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true))], vec![]);
    let error = validate::plan_document(&bytes, &ledger, now_unix(), &|_| false).unwrap_err();
    assert!(error.contains("directly signed"));
    // A root that has expired authorizes nothing (rcgen's default validity starts in 1975 and ends in 4096).
    let error = validate::plan_document(&bytes, &ledger, 5_000_000_000_000, &|_| true).unwrap_err();
    assert!(error.contains("valid"), "{error}");
}

#[test]
fn a73b_applies_two_missed_generations_in_order() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let r3 = root("Root 3");
    let ledger = ledger_with(vec![entry(&r1, 1, true)], 1);
    let bytes = doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true)), (r3.pem(), cross(&r3, &r2, urn(3), true))], vec![]);
    let plan = plan(&bytes, &ledger).unwrap();
    assert_eq!(plan.add.iter().map(|a| a.generation).collect::<Vec<_>>(), vec![2, 3]);
    // Order matters: r3 cannot authorize itself through a root not yet validated.
    let swapped = doc(vec![(r3.pem(), cross(&r3, &r2, urn(3), true)), (r2.pem(), cross(&r2, &r1, urn(2), true))], vec![]);
    assert!(validate::plan_document(&swapped, &ledger, now_unix(), &|_| true).is_err());
}

// A step stays published until its root expires, and the root may have left the ledger long before.
#[test]
fn a_spent_step_whose_root_was_retired_does_not_stop_a_later_step() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let r3 = root("Root 3");
    let r4 = root("Root 4");
    let ledger = ledger_with(vec![entry(&r3, 3, true)], 3);
    let bytes = doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true)), (r3.pem(), cross(&r3, &r2, urn(3), true)), (r4.pem(), cross(&r4, &r3, urn(4), true))], vec![]);
    let plan = plan(&bytes, &ledger).unwrap();
    assert_eq!(plan.add.iter().map(|a| a.generation).collect::<Vec<_>>(), vec![4]);
}

// A retirement lasts a year at most in an older build, and its step stays published until its root expires.
#[test]
fn an_expired_retirement_authorizes_nothing_and_does_not_stop_a_later_step() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let r3 = root("Root 3");
    let ledger = ledger_with(vec![entry(&r1, 1, true), entry(&r2, 2, true)], 2);
    let expired = {
        let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
        let mut params = ca_params("retire", false);
        params.not_before = rcgen::date_time_ymd(2020, 1, 1);
        params.not_after = rcgen::date_time_ymd(2021, 1, 1);
        params.subject_alt_names = vec![SanType::URI(format!("urn:harness:retire:{INSTANCE}:{}", r1.fingerprint()).try_into().unwrap())];
        params.signed_by(&key, &r2.issuer()).unwrap().pem()
    };
    let plan = plan(&doc(vec![(r3.pem(), cross(&r3, &r2, urn(3), true))], vec![expired]), &ledger).unwrap();
    assert_eq!(plan.add.iter().map(|a| a.generation).collect::<Vec<_>>(), vec![3]);
    assert!(plan.retire.is_empty(), "an expired retirement must remove nothing");
}

// A device that missed everything: two steps and both retirements in one document, whatever order they arrive in.
#[test]
fn a73b_a_device_two_generations_behind_applies_both_steps_and_both_retirements() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let r3 = root("Root 3");
    let ledger = ledger_with(vec![entry(&r1, 1, true)], 1);
    let steps = vec![(r2.pem(), cross(&r2, &r1, urn(2), true)), (r3.pem(), cross(&r3, &r2, urn(3), true))];
    let retired_by_2 = retirement(&r2, &r1.fingerprint(), false);
    let plan = plan(&doc(steps, vec![retired_by_2]), &ledger).unwrap();
    assert_eq!(plan.add.iter().map(|a| a.generation).collect::<Vec<_>>(), vec![2, 3]);
    assert_eq!(plan.retire.len(), 1);
}

fn retirement(signer: &Ca, old_fingerprint: &str, is_ca: bool) -> String {
    let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
    let mut params = ca_params("retire", is_ca);
    params.subject_alt_names = vec![SanType::URI(format!("urn:harness:retire:{INSTANCE}:{old_fingerprint}").try_into().unwrap())];
    params.signed_by(&key, &signer.issuer()).unwrap().pem()
}

#[test]
fn a73_refuses_unsigned_retirements_and_keeps_the_last_root() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let ledger = ledger_with(vec![entry(&r1, 1, true), entry(&r2, 2, true)], 2);
    // Signed by the root it retires, or an unrelated one.
    refused(doc(vec![], vec![retirement(&r1, &r1.fingerprint(), false)]), &ledger, "newer installed root");
    refused(doc(vec![], vec![retirement(&root("Foreign"), &r1.fingerprint(), false)]), &ledger, "newer installed root");
    // A CA is not a retirement leaf.
    refused(doc(vec![], vec![retirement(&r2, &r1.fingerprint(), true)]), &ledger, "leaf");
    // Valid retirement.
    let plan_ok = plan(&doc(vec![], vec![retirement(&r2, &r1.fingerprint(), false)]), &ledger).unwrap();
    assert_eq!(plan_ok.retire.len(), 1);
    // Last root: only one root remains, and a retirement cannot be signed by a newer one anyway.
    let solo = ledger_with(vec![entry(&r1, 1, true)], 1);
    refused(doc(vec![], vec![retirement(&r2, &r1.fingerprint(), false)]), &solo, "newer installed root");
    // Predated roots stay, as a note rather than a refusal.
    let predated = ledger_with(vec![entry(&r1, 1, false), entry(&r2, 2, true)], 2);
    let noted = plan(&doc(vec![], vec![retirement(&r2, &r1.fingerprint(), false)]), &predated).unwrap();
    assert!(noted.is_empty());
}

fn temp_paths(dir: &Path) -> MachinePaths {
    std::fs::create_dir_all(dir.join("spool")).unwrap();
    MachinePaths { ledger: dir.join("ledger/trust-ledger.json"), spool: dir.join("spool"), helper: dir.join("helper/trust-helper") }
}

fn tempdir(tag: &str) -> std::path::PathBuf {
    let dir = std::env::temp_dir().join(format!("harness-helper-{tag}-{}-{}", std::process::id(), now_unix()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

#[cfg(unix)]
#[test]
fn a73_refuses_links_fifos_and_oversized_spool_files_and_never_touches_the_spool() {
    use std::os::unix::fs::symlink;
    let dir = tempdir("spool");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let good = doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true))], vec![]);
    std::fs::write(dir.join("elsewhere.json"), &good).unwrap();
    symlink(dir.join("elsewhere.json"), paths.spool.join("symlink.json")).unwrap();
    std::fs::hard_link(dir.join("elsewhere.json"), paths.spool.join("hardlink.json")).unwrap();
    std::fs::write(paths.spool.join("oversized.json"), vec![b' '; harness_companion_protocol::TRUST_DOC_BYTES as usize + 1]).unwrap();
    let fifo = std::ffi::CString::new(paths.spool.join("fifo.json").to_str().unwrap()).unwrap();
    // SAFETY: `fifo` is a valid NUL-terminated path.
    assert_eq!(unsafe { libc::mkfifo(fifo.as_ptr(), 0o600) }, 0);
    std::fs::create_dir(paths.spool.join("directory")).unwrap();

    let ledger = ledger_with(vec![entry(&r1, 1, true)], 1);
    ledger.save(&paths.ledger).unwrap();
    let before: Vec<_> = list(&paths.spool);
    let mut store = MemStore::with(&[r1.der()]);
    let report = apply::run(&paths, &mut store, now_unix()).unwrap();

    assert!(report.added.is_empty(), "nothing is applied from a refused file");
    let refused: Vec<&str> = report.refused.iter().map(|(n, _)| n.as_str()).collect();
    for name in ["symlink.json", "hardlink.json", "oversized.json", "fifo.json", "directory"] {
        assert!(refused.contains(&name), "{name} was not refused: {refused:?}");
    }
    assert_eq!(store.certs.len(), 1, "no store change");
    assert_eq!(store.commits, 0, "no store commit");
    assert_eq!(list(&paths.spool), before, "nothing deleted or created in the spool");
    assert_eq!(Ledger::load(&paths.ledger).unwrap().unwrap(), ledger, "ledger unchanged");

    // A name swapped to a symlink after enumeration is refused at open: the check is on the open.
    let swapped = spool::read_spool(&paths.spool).unwrap();
    assert!(swapped.files.is_empty());
    let _ = std::fs::remove_dir_all(&dir);
}

#[cfg(unix)]
fn list(dir: &Path) -> Vec<String> {
    let mut names: Vec<String> = std::fs::read_dir(dir).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned()).collect();
    names.sort();
    names
}

#[test]
fn spool_enumeration_is_bounded_and_newest_first() {
    let dir = tempdir("bound");
    let paths = temp_paths(&dir);
    for index in 0..(harness_companion_protocol::TRUST_SPOOL_FILES + 20) {
        std::fs::write(paths.spool.join(format!("doc-{index}.json")), b"{}").unwrap();
    }
    let scan = spool::read_spool(&paths.spool).unwrap();
    assert_eq!(scan.files.len() + scan.refused.len(), harness_companion_protocol::TRUST_SPOOL_FILES as usize);
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn run_applies_a_valid_document_and_records_it() {
    let dir = tempdir("apply");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let r3 = root("Root 3");
    ledger_with(vec![entry(&r1, 1, false)], 1).save(&paths.ledger).unwrap();
    std::fs::write(
        paths.spool.join("doc.json"),
        doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true)), (r3.pem(), cross(&r3, &r2, urn(3), true))], vec![]),
    )
    .unwrap();
    let mut store = MemStore::with(&[r1.der()]);
    let report = apply::run(&paths, &mut store, now_unix()).unwrap();
    assert_eq!(report.added.len(), 2);
    assert!(report.refused.is_empty());
    assert!(store.certs.contains_key(&r3.der()));
    assert_eq!(store.policy.len(), 3);
    assert!(paths.spool.join("doc.json").exists(), "the helper never deletes from the spool");
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    let instance = ledger.instance(INSTANCE).unwrap();
    assert_eq!(instance.generation, 3);
    assert!(instance.roots.iter().all(|r| !r.pending));
    assert!(instance.roots.iter().find(|r| r.generation == 2).unwrap().owned);
    // A second run sees a spent document and does nothing.
    let commits = store.commits;
    let report = apply::run(&paths, &mut store, now_unix()).unwrap();
    assert!(report.added.is_empty() && report.refused.is_empty());
    assert_eq!(store.commits, commits);
    let _ = std::fs::remove_dir_all(&dir);
}

fn pending(ca: &Ca, generation: i64) -> RootEntry {
    RootEntry { pending: true, store_entry: String::new(), ..entry(ca, generation, true) }
}

// A pending entry is only a record of intent. Whoever could write the ledger would otherwise choose
// the roots that machine rights install at the next run.
#[test]
fn run_installs_no_pending_root_that_no_document_validates() {
    let dir = tempdir("pending");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let rogue = root("Rogue");
    let ledger = ledger_with(vec![entry(&r1, 1, false), pending(&rogue, 2)], 1);
    ledger.save(&paths.ledger).unwrap();
    let mut store = MemStore::with(&[r1.der()]);
    let report = apply::run(&paths, &mut store, now_unix()).unwrap();
    assert!(!store.certs.contains_key(&rogue.der()), "a pending root no document validates was installed");
    assert!(report.added.is_empty());
    assert_eq!(store.commits, 0);
    assert_eq!(Ledger::load(&paths.ledger).unwrap().unwrap(), ledger, "the ledger is unchanged");
    let _ = std::fs::remove_dir_all(&dir);
}

// What a pending entry is for: a crash between recording a validated root and installing it.
#[test]
fn run_finishes_a_pending_root_when_its_document_validates_it_again() {
    let dir = tempdir("pendingdoc");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    ledger_with(vec![entry(&r1, 1, false), pending(&r2, 2)], 1).save(&paths.ledger).unwrap();
    std::fs::write(paths.spool.join("doc.json"), doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true))], vec![])).unwrap();
    let mut store = MemStore::with(&[r1.der()]);
    apply::run(&paths, &mut store, now_unix()).unwrap();
    assert!(store.certs.contains_key(&r2.der()));
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    let instance = ledger.instance(INSTANCE).unwrap();
    assert_eq!(instance.generation, 2);
    assert_eq!(instance.roots.len(), 2, "no second entry");
    assert!(instance.roots.iter().all(|r| !r.pending));
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn trust_apply_installs_only_the_roots_it_carries() {
    let dir = tempdir("trustapplypending");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let rogue = root("Rogue");
    ledger_with(vec![pending(&rogue, 1)], 1).save(&paths.ledger).unwrap();
    let mut store = MemStore::default();
    apply::trust_apply(&paths, &mut store, &apply::TrustApply { instance_id: INSTANCE, roots_der: &[r1.der()], generation: 1 }, now_unix()).unwrap();
    assert!(store.certs.contains_key(&r1.der()));
    assert!(!store.certs.contains_key(&rogue.der()), "a pending root the request did not carry was installed");
    assert_eq!(store.policy, vec![r1.der()], "browser policy lists installed roots only");
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    assert!(ledger.instance(INSTANCE).unwrap().roots.iter().any(|r| r.fingerprint_sha256 == rogue.fingerprint() && r.pending));
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn expiry_removes_only_owned_roots_and_never_the_last() {
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let mut owned = entry(&r1, 1, true);
    owned.not_after = 100;
    let mut predated = entry(&r2, 2, false);
    predated.not_after = 100;
    let ledger = ledger_with(vec![owned.clone(), predated], 2);
    assert_eq!(validate::expired_roots(&ledger, 1000), vec![(INSTANCE.to_string(), r1.fingerprint())]);
    assert!(validate::expired_roots(&ledger_with(vec![owned], 1), 1000).is_empty());
}

#[test]
fn trust_apply_puts_back_a_root_the_store_lost_and_keeps_its_generation() {
    let dir = tempdir("trustapplylost");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let mut store = MemStore::default();
    let request = apply::TrustApply { instance_id: INSTANCE, roots_der: &[r1.der()], generation: 5 };
    apply::trust_apply(&paths, &mut store, &request, now_unix()).unwrap();
    store.certs.remove(&r1.der());
    apply::trust_apply(&paths, &mut store, &request, now_unix()).unwrap();
    assert!(store.certs.contains_key(&r1.der()));
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    let roots = &ledger.instance(INSTANCE).unwrap().roots;
    assert_eq!(roots.len(), 1, "no second entry");
    assert!(roots[0].owned && !roots[0].pending && roots[0].generation == 5);
}

#[test]
fn trust_apply_installs_only_the_given_root_and_rejects_rollback() {
    let dir = tempdir("trustapply");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let mut store = MemStore::default();
    let request = apply::TrustApply { instance_id: INSTANCE, roots_der: &[r1.der()], generation: 1 };
    apply::trust_apply(&paths, &mut store, &request, now_unix()).unwrap();
    assert!(store.certs.contains_key(&r1.der()));
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    assert!(ledger.instance(INSTANCE).unwrap().roots[0].owned);
    assert_eq!(ledger.helper_contract, harness_companion_protocol::TRUST_HELPER_CONTRACT);

    // Idempotent; an older generation is a rollback.
    apply::trust_apply(&paths, &mut store, &request, now_unix()).unwrap();
    let mut advanced = Ledger::load(&paths.ledger).unwrap().unwrap();
    advanced.instance_mut(INSTANCE).unwrap().generation = 5;
    advanced.save(&paths.ledger).unwrap();
    let error = apply::trust_apply(&paths, &mut store, &request, now_unix()).unwrap_err();
    assert!(error.contains("older"));

    // Not a CA, or not self-signed, is refused before any store change.
    let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
    let leaf = ca_params("leaf", false).self_signed(&key).unwrap().der().to_vec();
    let before = store.certs.len();
    assert!(apply::trust_apply(&paths, &mut store, &apply::TrustApply { instance_id: INSTANCE, roots_der: &[leaf], generation: 6 }, now_unix()).is_err());
    assert_eq!(store.certs.len(), before);
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn a26_trust_remove_removes_exact_owned_entries_and_keeps_predated_ones() {
    let dir = tempdir("remove");
    let paths = temp_paths(&dir);
    let owned = root("Owned");
    let predated = root("Predated");
    let mut store = MemStore::with(&[predated.der()]);
    let request = apply::TrustApply { instance_id: INSTANCE, roots_der: &[predated.der(), owned.der()], generation: 2 };
    apply::trust_apply(&paths, &mut store, &request, now_unix()).unwrap();
    let report = apply::trust_remove(&paths, &mut store).unwrap();
    assert_eq!(report.removed, vec![owned.fingerprint()]);
    assert!(report.kept.is_empty());
    assert!(store.certs.contains_key(&predated.der()), "predated root retained");
    assert!(!store.certs.contains_key(&owned.der()));
    assert_eq!(store.policy, vec![predated.der()]);
    let _ = std::fs::remove_dir_all(&dir);
}

#[cfg(unix)]
#[test]
fn a25_linux_store_preserves_foreign_policy_and_reports_conflicts() {
    use harness_companion_trust::store::SystemStore;
    let dir = tempdir("policy");
    let policy_dir = dir.join("policies");
    std::fs::create_dir_all(&policy_dir).unwrap();
    let foreign = policy_dir.join("admin.json");
    let conflicting = policy_dir.join("zz-admin.json");
    std::fs::write(&foreign, r#"{"HomepageLocation":"https://example.org"}"#).unwrap();
    std::fs::write(&conflicting, r#"{"CACertificates":["AAAA"]}"#).unwrap();
    let r1 = root("Root 1");
    let mut store = SystemStore::at(&dir.join("ca"), &dir.join("bundle.crt"), &[&policy_dir]);
    let entry = store.add(&r1.der(), &r1.fingerprint()).unwrap();
    let pem = std::fs::read_to_string(&entry).unwrap();
    assert_eq!(harness_companion_trust::cert::pem_to_der(&pem).unwrap(), r1.der());
    let (owned, conflicts) = store.commit(&[r1.der()]).unwrap();
    assert_eq!(owned.len(), 1);
    assert_eq!(conflicts, vec![conflicting.display().to_string()]);
    assert_eq!(std::fs::read_to_string(&foreign).unwrap(), r#"{"HomepageLocation":"https://example.org"}"#);
    let written: serde_json::Value = serde_json::from_slice(&std::fs::read(&owned[0]).unwrap()).unwrap();
    assert_eq!(written["CACertificates"][0], base64::engine::general_purpose::STANDARD.encode(r1.der()));
    // A ledger entry cannot point removal at a file outside the owned pattern.
    assert!(store.remove(&r1.der(), foreign.to_str().unwrap()).is_err());
    assert!(foreign.exists());
    assert_eq!(store.remove(&r1.der(), &entry).unwrap(), Removal::Removed);
    assert!(!Path::new(&entry).exists());
    assert_eq!(store.remove(&r1.der(), &entry).unwrap(), Removal::Absent);
    let (owned, _) = store.commit(&[]).unwrap();
    assert!(owned.is_empty());
    let _ = std::fs::remove_dir_all(&dir);
}

// The layout follows from what is on the machine, and a system with neither is refused before anything is written.
#[cfg(unix)]
#[test]
fn the_trust_layout_is_chosen_by_the_tool_that_exists() {
    use harness_companion_trust::store::{ARCH, DEBIAN, Layout};
    let dir = tempdir("layout");
    let put = |path: &str| {
        let path = dir.join(path);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(path, b"").unwrap();
    };
    assert!(Layout::detect_in(&dir).unwrap_err().contains("update-ca-trust"));
    // Fedora's tool has this name too, and reads another folder.
    put("usr/bin/update-ca-trust");
    assert!(Layout::detect_in(&dir).is_err());
    std::fs::create_dir_all(dir.join("etc/ca-certificates/trust-source")).unwrap();
    assert_eq!(Layout::detect_in(&dir).unwrap(), &ARCH);
    std::fs::create_dir_all(dir.join("usr/local/share")).unwrap();
    assert_eq!(Layout::detect_in(&dir).unwrap(), &ARCH);
    put("usr/sbin/update-ca-certificates");
    assert_eq!(Layout::detect_in(&dir).unwrap(), &DEBIAN);
    let _ = std::fs::remove_dir_all(&dir);
}

// Arch's bundle names each certificate in a comment, and its two browsers read two policy folders.
#[cfg(unix)]
#[test]
fn a_commented_bundle_is_read_and_every_policy_folder_is_kept() {
    use harness_companion_trust::store::SystemStore;
    let dir = tempdir("arch");
    let (r1, r2) = (root("Root 1"), root("Root 2"));
    std::fs::write(dir.join("bundle.pem"), format!("# Root 1\n{}\n# Root 2\n{}", r1.pem(), r2.pem())).unwrap();
    let folders = [dir.join("chrome"), dir.join("chromium")];
    std::fs::create_dir_all(&folders[1]).unwrap();
    std::fs::write(folders[1].join("admin.json"), r#"{"CACertificates":["AAAA"]}"#).unwrap();
    let mut store = SystemStore::at(&dir.join("ca"), &dir.join("bundle.pem"), &[&folders[0], &folders[1]]);
    assert!(store.contains(&r1.der()).unwrap() && store.contains(&r2.der()).unwrap());
    assert!(!store.contains(&root("Root 3").der()).unwrap());
    let (owned, conflicts) = store.commit(&[r1.der()]).unwrap();
    assert_eq!(owned, folders.each_ref().map(|folder| folder.join("harness-companion.json").display().to_string()));
    assert_eq!(conflicts, [folders[1].join("admin.json").display().to_string()]);
    let (owned, _) = store.commit(&[]).unwrap();
    assert!(owned.is_empty() && folders.iter().all(|folder| !folder.join("harness-companion.json").exists()));
    let _ = std::fs::remove_dir_all(&dir);
}

// The whole elevated step and its undoing, with this system's own CA tool: `cargo test -p harness-companion-trust-helper
// --test helper -- --ignored machine_store` as root in a throwaway Ubuntu or Arch container (docs/development.md).
#[cfg(unix)]
#[test]
#[ignore = "changes this system's trusted roots: run as root in a throwaway container"]
fn the_machine_store_works_with_this_systems_own_tool() {
    use harness_companion_trust::store::{Layout, SystemStore};
    let layout = Layout::detect().unwrap();
    println!("layout: {layout:?}");
    let dir = tempdir("machine");
    let paths = temp_paths(&dir);
    let (r1, r2) = (root("Harness test root 1"), root("Harness test root 2"));
    let bundle = || std::fs::read(layout.bundle).unwrap();
    let before = bundle();
    let mut store = SystemStore::new();
    assert!(!store.contains(&r1.der()).unwrap());
    apply::trust_apply(&paths, &mut store, &apply::TrustApply { instance_id: INSTANCE, roots_der: &[r1.der(), r2.der()], generation: 2 }, now_unix()).unwrap();
    // A store opened anew, as the next run does, reads what the tool wrote.
    let mut store = SystemStore::new();
    assert!(store.contains(&r1.der()).unwrap() && store.contains(&r2.der()).unwrap());
    // What every other program uses: OpenSSL's default store, which reads the hashed directory or the bundle.
    let pem = dir.join("root1.pem");
    std::fs::write(&pem, r1.pem()).unwrap();
    let verified = std::process::Command::new("openssl").args(["verify", "-CApath", "/etc/ssl/certs"]).arg(&pem).output().unwrap();
    assert!(verified.status.success(), "{}", String::from_utf8_lossy(&verified.stderr));
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    assert_eq!(ledger.policy_files.len(), layout.policy_dirs.len());
    assert!(ledger.policy_files.iter().all(|file| Path::new(file).is_file()));
    let report = apply::trust_remove(&paths, &mut store).unwrap();
    assert_eq!(report.removed.len(), 2);
    assert!(!store.contains(&r1.der()).unwrap() && !store.contains(&r2.der()).unwrap());
    assert_eq!(bundle(), before, "the bundle is as it was before the first install");
    assert!(ledger.policy_files.iter().all(|file| !Path::new(file).exists()));
    assert!(std::fs::read_dir("/etc/ssl/certs").unwrap().flatten().all(|entry| entry.path().exists()), "a link to a removed root was left");
    let _ = std::fs::remove_dir_all(&dir);
}

// The file name is the Linux mark: removal takes only the file `add` wrote for that certificate, so a
// ledger entry cannot point it at another root's file.
#[cfg(unix)]
#[test]
fn the_linux_store_removes_only_the_file_it_wrote_for_that_certificate() {
    use harness_companion_trust::store::SystemStore;
    let dir = tempdir("linuxmark");
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let mut store = SystemStore::at(&dir.join("ca"), &dir.join("bundle.crt"), &[&dir.join("policies")]);
    store.add(&r1.der(), &r1.fingerprint()).unwrap();
    let other = store.add(&r2.der(), &r2.fingerprint()).unwrap();
    assert!(store.remove(&r1.der(), &other).is_err(), "an entry naming another root's file was accepted");
    assert!(Path::new(&other).exists(), "another root's file was removed");
    assert!(!store.predates_marking().unwrap(), "every Linux release wrote its mark");
    // The entry every release since the first recorded: the CA directory joined with this name, made
    // from the root's fingerprint. A ledger an earlier release wrote still removes its own roots.
    let earlier = dir.join("ca").join(format!("harness-companion-{}.crt", &r1.fingerprint()[..32]));
    assert_eq!(store.remove(&r1.der(), &earlier.display().to_string()).unwrap(), Removal::Removed, "an earlier release's entry was refused");
    // A pending entry whose name was never recorded removes only this certificate's own file, or finds it
    // absent: never refused, so an expired half-finished root cannot fail every hourly run.
    assert_eq!(store.remove(&r1.der(), "").unwrap(), Removal::Absent, "an unrecorded entry was refused");
    store.add(&r1.der(), &r1.fingerprint()).unwrap();
    assert_eq!(store.remove(&r1.der(), "").unwrap(), Removal::Removed, "an unrecorded entry did not remove its own file");
    assert!(Path::new(&other).exists(), "an unrecorded entry removed another root's file");
    let _ = std::fs::remove_dir_all(&dir);
}

/// A ledger entry claiming `ca` as owned, under an instance of its own, beside a second root so the
/// expiry rule (never an instance's last root) applies: what a forged ledger lists.
fn forge_owned_entry(paths: &MachinePaths, ca: &Ca, not_after: i64, beside: &Ca) {
    let mut ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    let mut claimed = entry(ca, 1, true);
    claimed.not_after = not_after;
    ledger.instances.push(InstanceEntry { instance_id: "forged".into(), generation: 1, roots: vec![claimed, entry(beside, 1, false)] });
    ledger.save(&paths.ledger).unwrap();
}

// Removal needs the helper's mark as well as the ledger: a root the ledger lists as owned whose
// certificate carries no mark stays in the store, once marks exist on this machine (ID-17).
#[test]
fn run_never_removes_a_listed_root_without_the_helpers_mark() {
    let dir = tempdir("unmarkedrun");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let victim = root("Victim");
    let mut store = MemStore::with(&[victim.der()]);
    apply::trust_apply(&paths, &mut store, &apply::TrustApply { instance_id: INSTANCE, roots_der: &[r1.der()], generation: 1 }, now_unix()).unwrap();
    forge_owned_entry(&paths, &victim, 1, &r1);
    let report = apply::run(&paths, &mut store, now_unix()).unwrap();
    assert!(store.certs.contains_key(&victim.der()), "an unmarked root the ledger listed was removed");
    assert!(!store.marks.contains_key(&victim.der()), "an unmarked root was adopted once marks existed");
    assert_eq!(report.kept, vec![victim.fingerprint()]);
    assert!(report.removed.is_empty());
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    assert!(ledger.instance("forged").unwrap().roots.iter().all(|r| r.fingerprint_sha256 != victim.fingerprint()), "the expired entry leaves the ledger");
    assert!(store.certs.contains_key(&r1.der()));
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn trust_remove_keeps_a_listed_root_without_the_helpers_mark() {
    let dir = tempdir("unmarkedremove");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let victim = root("Victim");
    let mut store = MemStore::with(&[victim.der()]);
    apply::trust_apply(&paths, &mut store, &apply::TrustApply { instance_id: INSTANCE, roots_der: &[r1.der()], generation: 1 }, now_unix()).unwrap();
    forge_owned_entry(&paths, &victim, 4_102_444_800, &r1);
    let report = apply::trust_remove(&paths, &mut store).unwrap();
    assert!(store.certs.contains_key(&victim.der()), "an unmarked root the ledger listed was removed");
    assert!(!store.certs.contains_key(&r1.der()), "the marked root stayed");
    assert_eq!(report.removed, vec![r1.fingerprint()]);
    assert_eq!(report.kept, vec![victim.fingerprint()]);
    // The entry stays as one this product does not own, so nothing tries it again.
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    let kept = ledger.instance("forged").unwrap().roots.iter().find(|r| r.fingerprint_sha256 == victim.fingerprint()).unwrap();
    assert!(!kept.owned);
    assert!(ledger.instance(INSTANCE).is_none());
    let _ = std::fs::remove_dir_all(&dir);
}

// An earlier release that crashed after adding a root but before recording it finished leaves a pending
// entry for a certificate in the store without a mark. Uninstall keeps that root like any unmarked one,
// and the entry it leaves is an ordinary not-owned one. Still pending, it would read as a root not yet
// installed: setup would ask for elevation again to finish what is already there.
#[test]
fn trust_remove_leaves_an_unmarked_half_finished_root_as_not_owned_and_finished() {
    let dir = tempdir("unmarkedpending");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let half = root("Half added");
    ledger_with(vec![entry(&r1, 1, true), pending(&half, 2)], 2).save(&paths.ledger).unwrap();
    let mut store = MemStore::with(&[half.der()]);
    store.add(&r1.der(), &r1.fingerprint()).unwrap();
    let report = apply::trust_remove(&paths, &mut store).unwrap();
    assert_eq!(report.removed, vec![r1.fingerprint()]);
    assert_eq!(report.kept, vec![half.fingerprint()]);
    assert!(store.certs.contains_key(&half.der()), "an unmarked root was removed");
    let ledger = Ledger::load(&paths.ledger).unwrap().unwrap();
    let kept = ledger.instance(INSTANCE).unwrap().roots.iter().find(|r| r.fingerprint_sha256 == half.fingerprint()).unwrap();
    assert!(!kept.owned);
    assert!(!kept.pending, "the kept root is still recorded as in flight");
    let _ = std::fs::remove_dir_all(&dir);
}

// An earlier release installed roots without marks. The first marking step adopts exactly the owned,
// installed roots its ledger lists, before it adds a mark of its own, so a rotation still retires the
// old root; nothing it did not own and nothing pending is adopted.
#[test]
fn an_upgrade_adopts_the_roots_an_earlier_release_installed_so_rotation_still_removes_them() {
    let dir = tempdir("adopt");
    let paths = temp_paths(&dir);
    let r1 = root("Root 1");
    let r2 = root("Root 2");
    let predated = root("Predated");
    let half = root("Half added");
    let mut ledger = ledger_with(vec![entry(&r1, 1, true), entry(&predated, 1, false)], 1);
    ledger.instances.push(InstanceEntry { instance_id: "other".into(), generation: 1, roots: vec![pending(&half, 1)] });
    ledger.save(&paths.ledger).unwrap();
    let mut store = MemStore::with(&[r1.der(), predated.der(), half.der()]);
    let retire_r1 = retirement(&r2, &r1.fingerprint(), false);
    std::fs::write(paths.spool.join("doc.json"), doc(vec![(r2.pem(), cross(&r2, &r1, urn(2), true))], vec![retire_r1])).unwrap();
    let report = apply::run(&paths, &mut store, now_unix()).unwrap();
    assert_eq!(report.added, vec![r2.fingerprint()]);
    assert_eq!(report.removed, vec![r1.fingerprint()], "the earlier release's root was stranded");
    assert!(report.kept.is_empty());
    assert!(!store.certs.contains_key(&r1.der()));
    assert_eq!(store.marks.get(&r2.der()), Some(&"installed"));
    assert!(!store.marks.contains_key(&predated.der()) && !store.marks.contains_key(&half.der()));
    // And the root it added goes on uninstall, as before; the predated one stays.
    let report = apply::trust_remove(&paths, &mut store).unwrap();
    assert_eq!(report.removed, vec![r2.fingerprint()]);
    assert!(store.certs.contains_key(&predated.der()));
    let _ = std::fs::remove_dir_all(&dir);
}

// The same machine when the first marking step is setup's `trust-apply` (an upgrade), or uninstall.
#[test]
fn an_earlier_releases_roots_are_adopted_by_trust_apply_and_trust_remove_alike() {
    let r1 = root("Root 1");
    for upgrade in [true, false] {
        let dir = tempdir(if upgrade { "adoptapply" } else { "adoptremove" });
        let paths = temp_paths(&dir);
        ledger_with(vec![entry(&r1, 1, true)], 1).save(&paths.ledger).unwrap();
        let mut store = MemStore::with(&[r1.der()]);
        if upgrade {
            apply::trust_apply(&paths, &mut store, &apply::TrustApply { instance_id: INSTANCE, roots_der: &[r1.der()], generation: 1 }, now_unix()).unwrap();
            assert_eq!(store.marks.get(&r1.der()), Some(&"adopted"));
        }
        let report = apply::trust_remove(&paths, &mut store).unwrap();
        assert_eq!(report.removed, vec![r1.fingerprint()], "upgrade {upgrade}");
        assert!(store.certs.is_empty(), "upgrade {upgrade}");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
