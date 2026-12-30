//! Enrollment and renewal as persisted transactions (spec 7.2, 7.3, 9.2, 9.3).
//!
//! Everything a retry needs is durable before the network is touched, a response is validated in
//! full before anything is replaced, and failures are classified for the supervisor.
use crate::failure::{Failure, codes};
use crate::http::HttpClient;
use crate::jws::{self, Challenge};
use crate::keystore::{DeviceKey, KeyStore, key_id, spki_der};
use crate::machine_trust;
use crate::registration::{Registration, check_origin};
use crate::state::{Config, ConfigStore, Credential, PendingEnrollment, PendingRenewal, RegistrationState};
use crate::tls::{ClientIdentity, LeafFacts, TrustSource};
use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use harness_companion_protocol::LEAF_RENEW_BEFORE_DAYS;
use harness_companion_trust::MachinePaths;
use harness_companion_trust::cert::{Cert, pem_to_der};
use serde::{Deserialize, Serialize};
use std::sync::Arc;

const CLOCK_SKEW_SECONDS: i64 = 300;

/// What Harness returns from enrollment and renewal alike.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CertificateResponse {
    pub instance_id: String,
    pub device_id: String,
    pub certificate_chain_pem: Vec<String>,
    pub serial: String,
    pub not_before: String,
    pub not_after: String,
    pub trust_generation: i64,
    pub device_ca_generation: i64,
    pub harness_url: String,
    pub companion_url: String,
    pub control_url: String,
}

#[derive(Debug, Serialize)]
pub struct DeviceFacts {
    pub hostname: String,
    pub platform: String,
    pub arch: String,
    pub os_version: String,
    pub version: String,
}

#[derive(Serialize)]
struct EnrollRequest<'a> {
    instance_id: &'a str,
    device_id: &'a str,
    enrollment_id: &'a str,
    operation_id: &'a str,
    enrollment_secret: &'a str,
    csr_der: &'a str,
    #[serde(flatten)]
    device: &'a DeviceFacts,
}

/// What the validation of a returned certificate found.
#[derive(Debug, PartialEq, Eq)]
pub enum ChainCheck {
    Good,
    /// An immutable cached result that has since expired: reconcile, then start a new operation.
    Expired,
}

/// Validates everything before install: identity, public key, chain, usages and validity (spec 7.3).
pub fn validate_response(response: &CertificateResponse, instance_id: &str, device_id: &str, key: &dyn DeviceKey, now: i64) -> Result<ChainCheck, Failure> {
    let bad = |m: String| Failure::new(codes::CERTIFICATE_INVALID, m);
    if response.instance_id != instance_id {
        return Err(Failure::new(codes::WRONG_INSTANCE, "Harness returned a certificate for another instance."));
    }
    if response.device_id != device_id {
        return Err(bad("Harness returned a certificate for another device.".into()));
    }
    if response.certificate_chain_pem.len() < 2 || response.certificate_chain_pem.len() > 4 {
        return Err(bad("Harness returned a chain of unexpected length.".into()));
    }
    let leaf_der = pem_to_der(&response.certificate_chain_pem[0]).map_err(bad)?;
    let facts = LeafFacts::parse(&leaf_der).map_err(bad)?;
    if facts.is_ca || !facts.client_auth {
        return Err(bad("The returned leaf is not a client-authentication leaf.".into()));
    }
    if facts.spki != spki_der(&key.public_point()) {
        return Err(bad("The returned certificate is for a different key.".into()));
    }
    if facts.san_count != 1 || facts.uris.first().map(String::as_str) != Some(format!("urn:uuid:{device_id}").as_str()) {
        return Err(bad("The returned certificate does not name exactly this device.".into()));
    }
    // The credential always uses the certificate's own serial; this only catches a mismatched reply.
    let normalized = |serial: &str| serial.trim_start_matches('0').to_ascii_lowercase();
    if normalized(&facts.serial) != normalized(&response.serial) {
        return Err(bad("The returned serial does not match its certificate.".into()));
    }
    let leaf = Cert::parse(&leaf_der).map_err(bad)?;
    let issuer = Cert::from_pem(&response.certificate_chain_pem[1]).map_err(bad)?;
    if !issuer.is_ca || !leaf.signed_directly_by(&issuer) {
        return Err(bad("The returned certificate is not signed by the returned device CA.".into()));
    }
    if facts.not_before > now + CLOCK_SKEW_SECONDS {
        return Err(Failure::new(codes::CLOCK_ERROR, "A certificate from Harness starts in the future. Check this computer's clock."));
    }
    if facts.not_after <= now {
        return Ok(ChainCheck::Expired);
    }
    Ok(ChainCheck::Good)
}

fn to_credential(response: &CertificateResponse) -> Result<Credential, Failure> {
    let bad = |m: String| Failure::new(codes::CERTIFICATE_INVALID, m);
    let leaf = pem_to_der(&response.certificate_chain_pem[0]).map_err(bad)?;
    let facts = LeafFacts::parse(&leaf).map_err(bad)?;
    Ok(Credential { chain_pem: response.certificate_chain_pem.clone(), serial: facts.serial, not_before: facts.not_before, not_after: facts.not_after, device_ca_generation: response.device_ca_generation })
}

pub fn identity_of(credential: &Credential, key: Arc<dyn DeviceKey>) -> Result<ClientIdentity, Failure> {
    let mut chain = Vec::with_capacity(credential.chain_pem.len());
    for pem in &credential.chain_pem {
        chain.push(pem_to_der(pem).map_err(|e| Failure::new(codes::CERTIFICATE_INVALID, e))?.into());
    }
    Ok(ClientIdentity { chain, key })
}

/// Installs the first enrollment material on a fresh or replaced installation. A file that is
/// expired is rejected here, and only here (spec 6.1).
pub fn begin_enrollment(store: &ConfigStore, registration: &Registration, key_backend: &str, now: i64) -> Result<(), Failure> {
    if registration.expired(now) {
        return Err(Failure::new(codes::SETUP_EXPIRED, "This registration file has expired. Download a new one from the Add device page."));
    }
    let fingerprints = registration.roots()?.into_iter().map(|r| r.fingerprint).collect();
    store.update(|config| {
        // What the person allowed one registration, the next one has to be allowed anew: it can be another Harness's, or
        // another account's. Harness gives every registration its own device ID.
        if config.state != RegistrationState::Unconfigured && (&config.instance_id, &config.device_id) != (&registration.instance_id, &registration.device_id) {
            config.direct_control = false;
        }
        config.state = RegistrationState::EnrollmentPending;
        config.instance_id = registration.instance_id.clone();
        config.device_id = registration.device_id.clone();
        config.enrollment_id = registration.enrollment_id.clone();
        config.harness_url = registration.harness_url.clone();
        config.companion_url = registration.companion_url.clone();
        config.control_url = registration.control_url.clone();
        config.trust_generation = registration.trust_generation;
        config.root_fingerprints = fingerprints;
        config.key_backend = Some(key_backend.to_string());
        config.enrollment = Some(PendingEnrollment { secret: registration.enrollment_secret.clone(), expires_at: registration.expires_at.clone(), operation_id: None, csr_der_b64: None });
        config.renewal = None;
        config.credential = None;
    })
}

/// Applies a same-instance registration without redeeming it (spec 3.2): current origins only, the
/// UUID, key and credential stay, and the unused secret is discarded. Trust checks are the caller's: its roots
/// and trust generation are taken as they are, so only for a setup file's own trailer, or for a file whose
/// origin [`prove_repair_origin`] proved and whose roots a confirmed elevated trust step just installed.
pub fn apply_repair(store: &ConfigStore, registration: &Registration) -> Result<(), Failure> {
    let config = store.get();
    if config.instance_id != registration.instance_id {
        return Err(Failure::new(codes::WRONG_INSTANCE, "This registration file belongs to another Harness."));
    }
    if registration.trust_generation < config.trust_generation {
        return Err(Failure::new(codes::SETUP_INVALID, "This registration file is older than this computer's trust generation."));
    }
    let fingerprints: Vec<String> = registration.roots()?.into_iter().map(|r| r.fingerprint).collect();
    store.update(|config| {
        config.harness_url = registration.harness_url.clone();
        config.companion_url = registration.companion_url.clone();
        config.control_url = registration.control_url.clone();
        config.companion_url_ack_pending = None;
        config.trust_generation = registration.trust_generation;
        config.root_fingerprints = fingerprints;
    })
}

/// The Settings import, after Harness at the file's address has proved itself: its addresses only.
/// The file's roots and trust generation are unsigned claims, and here nothing has approved them.
pub fn apply_verified_origin(store: &ConfigStore, registration: &Registration) -> Result<(), Failure> {
    store.update(|config| {
        config.harness_url = registration.harness_url.clone();
        config.companion_url = registration.companion_url.clone();
        config.control_url = registration.control_url.clone();
        config.companion_url_ack_pending = None;
    })
}

/// A repair from a registration file moves this device's session, which runs commands, to the file's
/// address, and nothing about a file proves who wrote it: choosing one needs no elevation, and a
/// registration's identifiers are public. So, as for a hostname change (spec 8.2), the address must first
/// answer for this instance under a root this instance already had, not merely any root in the platform
/// store, which holds every public CA. A file naming others too can still repair; they gain nothing here.
/// The Settings import and setup from a file (no trailer) both require it before changing anything.
pub async fn prove_repair_origin(trust: &TrustSource, machine: &MachinePaths, config: &Config, registration: &Registration) -> Result<(), Failure> {
    if registration.trust_generation < config.trust_generation {
        return Err(Failure::new(codes::SETUP_INVALID, "This registration file is older than this computer's trust generation."));
    }
    let mut known = config.root_fingerprints.clone();
    known.extend(machine_trust::read_machine_view(machine, &config.instance_id).fingerprints);
    let Some(trust) = trust.restricted_to(&known) else {
        return Err(Failure::new(
            codes::TRUST_REPAIR_REQUIRED,
            "None of this Harness's root certificates is installed here. Run a freshly downloaded setup file from the Add device page.",
        ));
    };
    let http = HttpClient { trust };
    machine_trust::fetch(&http, &registration.companion_url, &config.instance_id, 0).await.map(|_| ()).map_err(|failure| {
        Failure::new(&failure.code, format!("{} could not be verified as this Harness, so nothing changed: {}", registration.companion_url, failure.message))
    })
}

/// Resumes or starts the persisted enrollment. On success the credential is installed atomically
/// and the consumed secret cleared.
pub async fn run_enrollment(http: &HttpClient, store: &ConfigStore, keys: &dyn KeyStore, facts: &DeviceFacts, now: i64) -> Result<(), Failure> {
    let config = store.get();
    let Some(pending) = config.enrollment.clone() else {
        return Err(Failure::new(codes::REGISTRATION_REQUIRED, "No registration is pending."));
    };
    let key = keys.open_or_create()?;
    let (operation_id, csr_b64) = match (pending.operation_id.clone(), pending.csr_der_b64.clone()) {
        (Some(operation), Some(csr)) => (operation, csr),
        _ => {
            // An unbound credential past its deadline cannot start anything new (spec 7.3).
            if crate::registration::parse_time(&pending.expires_at).map(|t| t <= now).unwrap_or(true) {
                return Err(Failure::new(codes::SETUP_EXPIRED, "This setup expired before the computer was registered. Generate a new one from the Add device page."));
            }
            let csr = crate::csr::build_csr(&config.device_id, key.as_ref())?;
            let operation = uuid::Uuid::new_v4().to_string();
            let encoded = URL_SAFE_NO_PAD.encode(csr);
            // Durable before the request: key, UUIDs, secret, exact CSR and operation (spec 7.2).
            store.update(|c| {
                if let Some(e) = c.enrollment.as_mut() {
                    e.operation_id = Some(operation.clone());
                    e.csr_der_b64 = Some(encoded.clone());
                }
                c.key_backend = Some(keys.backend().to_string());
            })?;
            (operation, encoded)
        }
    };
    let request = EnrollRequest {
        instance_id: &config.instance_id,
        device_id: &config.device_id,
        enrollment_id: &config.enrollment_id,
        operation_id: &operation_id,
        enrollment_secret: &pending.secret,
        csr_der: &csr_b64,
        device: facts,
    };
    let response: CertificateResponse = http.post_json(&config.companion_url, "/api/companion/enroll", &request, None).await?;
    let check = validate_response(&response, &config.instance_id, &config.device_id, key.as_ref(), now)?;
    checked_endpoints(&response)?;
    let credential = to_credential(&response)?;
    store.update(|c| {
        c.enrollment = None;
        c.state = RegistrationState::Active;
        c.trust_generation = c.trust_generation.max(response.trust_generation);
        c.harness_url = response.harness_url.clone();
        c.credential = (check == ChainCheck::Good).then_some(credential);
    })
}

fn checked_endpoints(response: &CertificateResponse) -> Result<(), Failure> {
    check_origin(&response.harness_url, "https").map_err(|e| Failure::new(codes::CERTIFICATE_INVALID, e))?;
    check_origin(&response.companion_url, "https").map_err(|e| Failure::new(codes::CERTIFICATE_INVALID, e))?;
    Ok(())
}

/// Whether a credential must be renewed now. A missing credential always must.
pub fn renewal_due(credential: Option<&Credential>, now: i64) -> bool {
    match credential {
        Some(c) => c.not_after - now <= LEAF_RENEW_BEFORE_DAYS * 86_400,
        None => true,
    }
}

/// One renewal protocol for routine renewal and expired-leaf recovery (spec 9.2). Omits any client
/// certificate. Retries of the same operation reuse its exact CSR.
pub async fn run_renewal(http: &HttpClient, store: &ConfigStore, key: &Arc<dyn DeviceKey>, now: i64) -> Result<(), Failure> {
    let mut attempts = 0;
    loop {
        attempts += 1;
        let config = store.get();
        let pending = match config.renewal.clone() {
            Some(pending) => pending,
            None => {
                let csr = crate::csr::build_csr(&config.device_id, key.as_ref())?;
                let pending = PendingRenewal { operation_id: uuid::Uuid::new_v4().to_string(), csr_der_b64: URL_SAFE_NO_PAD.encode(csr) };
                let saved = pending.clone();
                store.update(move |c| c.renewal = Some(saved))?;
                pending
            }
        };
        match renew_once(http, &config.instance_id, &config.device_id, &config.companion_url, &pending, key, now).await {
            Ok((response, check)) => {
                checked_endpoints(&response)?;
                if check == ChainCheck::Expired {
                    // An immutable, expired result: finish this operation and start a fresh one.
                    store.update(|c| c.renewal = None)?;
                    if attempts < 3 {
                        continue;
                    }
                    return Err(Failure::retryable(codes::CERTIFICATE_EXPIRED, "Harness keeps returning an expired certificate."));
                }
                let credential = to_credential(&response)?;
                return store.update(|c| {
                    c.renewal = None;
                    c.credential = Some(credential);
                    c.state = RegistrationState::Active;
                    c.trust_generation = c.trust_generation.max(response.trust_generation);
                    c.renew_for_device_ca = None;
                });
            }
            Err(failure) if failure.code == codes::RENEWAL_CONFLICT && attempts < 3 => {
                store.update(|c| c.renewal = None)?;
            }
            Err(failure) => return Err(failure),
        }
    }
}

async fn renew_once(
    http: &HttpClient,
    instance_id: &str,
    device_id: &str,
    companion_url: &str,
    pending: &PendingRenewal,
    key: &Arc<dyn DeviceKey>,
    now: i64,
) -> Result<(CertificateResponse, ChainCheck), Failure> {
    let csr = URL_SAFE_NO_PAD.decode(&pending.csr_der_b64).map_err(|e| Failure::new(codes::CERTIFICATE_INVALID, e.to_string()))?;
    let csr_sha256 = harness_companion_trust::sha256_hex(&csr);
    let request = serde_json::json!({ "instance_id": instance_id, "device_id": device_id, "operation_id": pending.operation_id, "csr_sha256": csr_sha256 });
    let challenge: Challenge = http.post_json(companion_url, "/api/companion/certificate-challenges", &request, None).await?;
    let id = key_id(key.as_ref());
    let expected = jws::Expected { instance_id, device_id, operation_id: &pending.operation_id, csr_sha256: &csr_sha256, key_id: &id, companion_url };
    let expires = jws::validate_challenge(&challenge, &expected)?;
    let proof = jws::sign_proof(&challenge, expires, key.as_ref())?;
    let renewal = serde_json::json!({ "device_id": device_id, "operation_id": pending.operation_id, "csr_der": pending.csr_der_b64, "proof": proof });
    let response: CertificateResponse = http.post_json(companion_url, jws::RENEWAL_PATH, &renewal, None).await?;
    let check = validate_response(&response, instance_id, device_id, key.as_ref(), now)?;
    Ok((response, check))
}
