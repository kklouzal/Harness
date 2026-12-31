//! A fake Harness behind real TLS, and a fake desktop, for exercising whole flows.
#![allow(dead_code)]
use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use futures_util::{SinkExt, StreamExt};
use harness_companion::app::{App, AppOptions};
use harness_companion::credentials::CertificateResponse;
use harness_companion::keystore::FileKeyStore;
use harness_companion::paths::Paths;
use harness_companion::registration::{Registration, format_time};
use harness_companion::tls::TrustSource;
use harness_companion_desktop as desktop;
use harness_companion_protocol::{self as wire, Frame, HelloFrame, RefusedFrame, WelcomeFrame};
use harness_companion::window::WindowOptions;
use harness_companion_trust::MachinePaths;
use harness_companion_ui::{Notice, Toaster};
use http_body_util::{BodyExt, Full};
use hyper::body::{Bytes, Incoming};
use hyper::{Method, Request, Response, StatusCode};
use hyper_util::rt::TokioIo;
use rcgen::{BasicConstraints, CertificateParams, CertificateSigningRequestParams, DistinguishedName, DnType, ExtendedKeyUsagePurpose, IsCa, Issuer, KeyPair, KeyUsagePurpose, SerialNumber};
use rustls::pki_types::{PrivateKeyDer, PrivatePkcs8KeyDer};
use std::collections::HashMap;
use std::net::SocketAddr;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::net::TcpListener;
use tokio::sync::mpsc;
use tokio_tungstenite::WebSocketStream;
use tokio_tungstenite::tungstenite::handshake::derive_accept_key;
use tokio_tungstenite::tungstenite::protocol::{Message, Role};
use x509_parser::certification_request::X509CertificationRequest;
use x509_parser::prelude::FromDer;

pub const INSTANCE: &str = "6f3e1a44-5c0e-4f6a-9d7e-111111111111";
pub const DEVICE: &str = "6f3e1a44-5c0e-4f6a-9d7e-222222222222";
pub const ENROLLMENT: &str = "6f3e1a44-5c0e-4f6a-9d7e-333333333333";

pub fn secret() -> String {
    URL_SAFE_NO_PAD.encode([7u8; 32])
}

pub fn now() -> i64 {
    harness_companion_trust::now_unix()
}

pub struct Ca {
    pub key: KeyPair,
    pub params: CertificateParams,
    pub cert: rcgen::Certificate,
}

impl Ca {
    pub fn root(name: &str) -> Self {
        let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
        let mut params = CertificateParams::default();
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, name);
        params.distinguished_name = dn;
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign, KeyUsagePurpose::DigitalSignature];
        let cert = params.self_signed(&key).unwrap();
        Self { key, params, cert }
    }

    pub fn issued_by(name: &str, parent: &Ca) -> Self {
        let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
        let mut params = CertificateParams::default();
        let mut dn = DistinguishedName::new();
        dn.push(DnType::CommonName, name);
        params.distinguished_name = dn;
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::DigitalSignature];
        let cert = params.signed_by(&key, &Issuer::from_params(&parent.params, &parent.key)).unwrap();
        Self { key, params, cert }
    }

    pub fn issuer(&self) -> Issuer<'_, &KeyPair> {
        Issuer::from_params(&self.params, &self.key)
    }

    pub fn fingerprint(&self) -> String {
        harness_companion_trust::sha256_hex(self.cert.der())
    }
}

#[derive(Default)]
pub struct Script {
    /// Answer enrollment with `issuance_pending` this many times first.
    pub issuance_pending: u32,
    /// Do all the work, then drop the connection instead of answering, this many times.
    pub lose_responses: u32,
    /// Enrollment's and renewal's leaf lifetime, seconds from now. Negative makes an expired leaf.
    pub leaf_seconds: i64,
    /// Refuse the next connections with this frame after hello.
    pub refuse_hello: Vec<RefusedFrame>,
    /// Refuse the next upgrades with this HTTP error body.
    pub refuse_upgrade: Vec<(u16, serde_json::Value)>,
    /// `welcome.companion_url` override.
    pub announce_url: Option<String>,
    /// `welcome.harness_url`: the address people browse to, from a Harness that says it.
    pub browser_url: Option<String>,
    /// Hold the next connection's welcome, after its hello, until this is notified.
    pub hold_welcome: Option<Arc<tokio::sync::Notify>>,
    /// Hold the next trust document asked of this URL, as it was published then, until this is notified.
    pub hold_trust: Option<(String, Arc<tokio::sync::Notify>)>,
    /// Published update manifest and payload.
    pub manifest: Option<serde_json::Value>,
    pub payload: Vec<u8>,
    /// Serve only this many bytes of the next payload response, then close.
    pub truncate_next_payload: Option<usize>,
    /// Raw trust document override.
    pub trust_document: Option<serde_json::Value>,
    pub revoked: bool,
}

#[derive(Default)]
pub struct Observed {
    pub enroll_requests: Vec<serde_json::Value>,
    pub issuances: u32,
    pub renewals: u32,
    pub challenge_keys: Vec<String>,
    pub range_requests: Vec<Option<String>>,
    pub manifest_requests: u32,
    pub trust_held: u32,
    pub connect_client_cert: Vec<bool>,
    pub no_cert_routes_saw_cert: bool,
    pub seen_serials: Vec<String>,
}

pub struct Session {
    pub hello: HelloFrame,
    pub session_id: String,
    pub to_device: mpsc::UnboundedSender<Message>,
    pub from_device: mpsc::UnboundedReceiver<Message>,
}

struct Shared {
    root: Ca,
    device_ca: Ca,
    device_ca_generation: i64,
    script: Mutex<Script>,
    observed: Mutex<Observed>,
    /// operation → (CSR digest, response)
    results: Mutex<HashMap<String, (String, CertificateResponse)>>,
    challenges: Mutex<HashMap<String, serde_json::Value>>,
    bound: Mutex<Option<(String, String)>>,
    registered_spki: Mutex<Option<Vec<u8>>>,
    serial: AtomicU64,
    sessions: mpsc::UnboundedSender<Session>,
    self_url: Mutex<String>,
}

pub struct FakeHarness {
    shared: Arc<Shared>,
    pub addr: SocketAddr,
    pub url: String,
    pub sessions: tokio::sync::Mutex<mpsc::UnboundedReceiver<Session>>,
    pub tls: Arc<rustls::ServerConfig>,
}

#[expect(deprecated)] // As in the companion's own tls.rs.
fn pki_provider() -> Arc<rustls::crypto::CryptoProvider> {
    Arc::new(rustls::crypto::ring::default_provider())
}

fn server_tls(root: &Ca, names: Vec<String>) -> Arc<rustls::ServerConfig> {
    let key = KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
    let mut params = CertificateParams::new(names).unwrap();
    params.is_ca = IsCa::ExplicitNoCa;
    params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ServerAuth];
    params.serial_number = Some(SerialNumber::from(0x5e_u64));
    let leaf = params.signed_by(&key, &root.issuer()).unwrap();
    let mut roots = rustls::RootCertStore::empty();
    roots.add(root.cert.der().clone()).unwrap();
    let verifier = rustls::server::WebPkiClientVerifier::builder_with_provider(Arc::new(roots), pki_provider()).allow_unauthenticated().build().unwrap();
    let private = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(key.serialize_der()));
    let config = rustls::ServerConfig::builder_with_provider(pki_provider())
        .with_protocol_versions(&[&rustls::version::TLS13])
        .unwrap()
        .with_client_cert_verifier(verifier)
        .with_single_cert(vec![leaf.der().clone()], private)
        .unwrap();
    Arc::new(config)
}

impl FakeHarness {
    pub async fn start() -> Self {
        Self::start_with_names(vec!["localhost".to_string()]).await
    }

    pub async fn start_with_names(names: Vec<String>) -> Self {
        let root = Ca::root("Harness Test Root");
        let device_ca = Ca::issued_by("harness-device-ca", &root);
        let tls = server_tls(&root, names);
        let (sessions_tx, sessions_rx) = mpsc::unbounded_channel();
        let shared = Arc::new(Shared {
            root,
            device_ca,
            device_ca_generation: 1,
            script: Mutex::new(Script { leaf_seconds: 90 * 86_400, ..Default::default() }),
            observed: Mutex::new(Observed::default()),
            results: Mutex::new(HashMap::new()),
            challenges: Mutex::new(HashMap::new()),
            bound: Mutex::new(None),
            registered_spki: Mutex::new(None),
            serial: AtomicU64::new(1000),
            sessions: sessions_tx,
            self_url: Mutex::new(String::new()),
        });
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let url = format!("https://localhost:{}", addr.port());
        *shared.self_url.lock().unwrap() = url.clone();
        let harness = Self { shared: shared.clone(), addr, url, sessions: tokio::sync::Mutex::new(sessions_rx), tls: tls.clone() };
        tokio::spawn(accept_loop(listener, tls, shared));
        harness
    }

    /// A second address for the same Harness, for the hostname move.
    pub async fn second_listener(&self) -> String {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        tokio::spawn(accept_loop(listener, self.tls.clone(), self.shared.clone()));
        format!("https://localhost:{port}")
    }

    pub fn root_ca(&self) -> &Ca {
        &self.shared.root
    }

    pub fn trust(&self) -> TrustSource {
        TrustSource::Fixed(vec![self.shared.root.cert.der().clone()])
    }

    pub fn script<R>(&self, change: impl FnOnce(&mut Script) -> R) -> R {
        change(&mut self.shared.script.lock().unwrap())
    }

    pub fn observed<R>(&self, read: impl FnOnce(&Observed) -> R) -> R {
        read(&self.shared.observed.lock().unwrap())
    }

    pub fn registration(&self, expires_at: i64) -> Registration {
        Registration {
            schema: 1,
            instance_id: INSTANCE.into(),
            device_id: DEVICE.into(),
            enrollment_id: ENROLLMENT.into(),
            harness_url: self.url.clone(),
            companion_url: self.url.clone(),
            control_url: format!("wss://localhost:{}/api/companion/connect", self.addr.port()),
            trust_generation: 1,
            root_certificates_pem: vec![self.shared.root.cert.pem()],
            enrollment_secret: secret(),
            expires_at: format_time(expires_at),
        }
    }

    pub async fn next_session(&self) -> Session {
        let mut sessions = self.sessions.lock().await;
        tokio::time::timeout(Duration::from_secs(30), sessions.recv()).await.expect("a session within 30 seconds").expect("sessions channel open")
    }
}

async fn accept_loop(listener: TcpListener, tls: Arc<rustls::ServerConfig>, shared: Arc<Shared>) {
    let acceptor = tokio_rustls::TlsAcceptor::from(tls);
    while let Ok((stream, _)) = listener.accept().await {
        let (acceptor, shared) = (acceptor.clone(), shared.clone());
        tokio::spawn(async move {
            let Ok(tls_stream) = acceptor.accept(stream).await else { return };
            let client_cert = tls_stream.get_ref().1.peer_certificates().is_some_and(|c| !c.is_empty());
            let io = TokioIo::new(tls_stream);
            let service = hyper::service::service_fn(move |request| {
                let shared = shared.clone();
                async move { Ok::<_, std::convert::Infallible>(route(request, shared, client_cert).await) }
            });
            let _ = hyper::server::conn::http1::Builder::new().serve_connection(io, service).with_upgrades().await;
        });
    }
}

type Reply = Response<Full<Bytes>>;

fn json_reply(status: u16, body: serde_json::Value) -> Reply {
    Response::builder().status(status).header("content-type", "application/json").body(Full::new(Bytes::from(body.to_string()))).unwrap()
}

fn error(status: u16, code: &str, retryable: bool) -> Reply {
    json_reply(status, serde_json::json!({ "code": code, "message": code, "retryable": retryable }))
}

/// Closes the connection without a response, as a lost answer looks to the client.
fn lost() -> Reply {
    Response::builder().status(StatusCode::OK).header("connection", "close").header("content-length", "999999").body(Full::new(Bytes::new())).unwrap()
}

async fn read_body(request: Request<Incoming>) -> Vec<u8> {
    request.into_body().collect().await.map(|c| c.to_bytes().to_vec()).unwrap_or_default()
}

async fn route(request: Request<Incoming>, shared: Arc<Shared>, client_cert: bool) -> Reply {
    let path = request.uri().path().to_string();
    let method = request.method().clone();
    if !path.starts_with("/api/companion/connect") && !path.starts_with("/api/companion/updates") && client_cert {
        shared.observed.lock().unwrap().no_cert_routes_saw_cert = true;
    }
    if shared.script.lock().unwrap().revoked && path != "/api/companion/trust" {
        return error(403, "registration_removed", false);
    }
    match (method, path.as_str()) {
        (Method::POST, "/api/companion/enroll") => enroll(request, &shared).await,
        (Method::POST, "/api/companion/certificate-challenges") => challenge(request, &shared).await,
        (Method::POST, "/api/companion/certificate-renewals") => renew(request, &shared).await,
        (Method::GET, "/api/companion/trust") => {
            let document = trust_document(&shared);
            let asked = format!("https://{}", request.headers()["host"].to_str().unwrap());
            let held = shared.script.lock().unwrap().hold_trust.take_if(|(url, _)| *url == asked);
            if let Some((_, gate)) = held {
                shared.observed.lock().unwrap().trust_held += 1;
                gate.notified().await;
            }
            document
        }
        (Method::GET, "/api/companion/connect") => connect(request, shared, client_cert).await,
        (Method::GET, "/api/companion/updates/manifest") => {
            if !client_cert {
                return error(401, "certificate_invalid", false);
            }
            shared.observed.lock().unwrap().manifest_requests += 1;
            match shared.script.lock().unwrap().manifest.clone() {
                Some(manifest) => json_reply(200, manifest),
                None => error(404, "update_unavailable", false),
            }
        }
        (Method::GET, other) if other.starts_with("/api/companion/updates/") => payload(request, &shared, client_cert),
        (Method::POST, "/api/companion/unregister") => {
            shared.script.lock().unwrap().revoked = true;
            Response::builder().status(204).body(Full::new(Bytes::new())).unwrap()
        }
        _ => error(404, "not_found", false),
    }
}

fn issue(shared: &Shared, csr_der: &[u8], lifetime_seconds: i64) -> CertificateResponse {
    let mut csr = CertificateSigningRequestParams::from_der(&csr_der.to_vec().into()).expect("a parseable CSR");
    let now_time = time::OffsetDateTime::now_utc();
    csr.params.not_before = now_time - time::Duration::days(1) - time::Duration::seconds(lifetime_seconds.min(0).abs());
    csr.params.not_after = now_time + time::Duration::seconds(lifetime_seconds);
    csr.params.is_ca = IsCa::ExplicitNoCa;
    csr.params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ClientAuth];
    csr.params.key_usages = vec![KeyUsagePurpose::DigitalSignature];
    let serial = shared.serial.fetch_add(1, Ordering::SeqCst);
    csr.params.serial_number = Some(SerialNumber::from(serial));
    let leaf = csr.signed_by(&shared.device_ca.issuer()).expect("signing");
    let url = shared.self_url.lock().unwrap().clone();
    let port = url.rsplit(':').next().unwrap().to_string();
    CertificateResponse {
        instance_id: INSTANCE.into(),
        device_id: DEVICE.into(),
        certificate_chain_pem: vec![leaf.pem(), shared.device_ca.cert.pem()],
        serial: format!("{serial:x}"),
        not_before: format_time(csr.params.not_before.unix_timestamp()),
        not_after: format_time(csr.params.not_after.unix_timestamp()),
        trust_generation: 1,
        device_ca_generation: shared.device_ca_generation,
        harness_url: url.clone(),
        companion_url: url,
        control_url: format!("wss://localhost:{port}/api/companion/connect"),
    }
}

fn csr_spki(csr_der: &[u8]) -> Vec<u8> {
    let (_, csr) = X509CertificationRequest::from_der(csr_der).expect("a parseable CSR");
    csr.certification_request_info.subject_pki.raw.to_vec()
}

async fn enroll(request: Request<Incoming>, shared: &Shared) -> Reply {
    let body: serde_json::Value = serde_json::from_slice(&read_body(request).await).unwrap_or_default();
    shared.observed.lock().unwrap().enroll_requests.push(body.clone());
    if body["enrollment_secret"] != secret() || body["enrollment_id"] != ENROLLMENT || body["instance_id"] != INSTANCE || body["device_id"] != DEVICE {
        return error(409, "enrollment_conflict", false);
    }
    let operation = body["operation_id"].as_str().unwrap_or_default().to_string();
    let csr_b64 = body["csr_der"].as_str().unwrap_or_default().to_string();
    let Ok(csr) = URL_SAFE_NO_PAD.decode(&csr_b64) else { return error(400, "setup_invalid", false) };
    let digest = harness_companion_trust::sha256_hex(&csr);
    {
        let mut bound = shared.bound.lock().unwrap();
        match &*bound {
            Some((op, d)) if *op != operation || *d != digest => return error(409, "enrollment_conflict", false),
            Some(_) => {}
            None => *bound = Some((operation.clone(), digest.clone())),
        }
    }
    {
        let mut script = shared.script.lock().unwrap();
        if script.issuance_pending > 0 {
            script.issuance_pending -= 1;
            return error(503, "issuance_pending", true);
        }
    }
    *shared.registered_spki.lock().unwrap() = Some(csr_spki(&csr));
    let result = {
        let mut results = shared.results.lock().unwrap();
        results
            .entry(operation)
            .or_insert_with(|| {
                shared.observed.lock().unwrap().issuances += 1;
                let lifetime = shared.script.lock().unwrap().leaf_seconds;
                (digest, issue(shared, &csr, lifetime))
            })
            .1
            .clone()
    };
    let mut script = shared.script.lock().unwrap();
    if script.lose_responses > 0 {
        script.lose_responses -= 1;
        return lost();
    }
    json_reply(200, serde_json::to_value(result).unwrap())
}

async fn challenge(request: Request<Incoming>, shared: &Shared) -> Reply {
    let body: serde_json::Value = serde_json::from_slice(&read_body(request).await).unwrap_or_default();
    if body["device_id"] != DEVICE || body["instance_id"] != INSTANCE {
        return error(404, "registration_required", false);
    }
    let spki = shared.registered_spki.lock().unwrap().clone();
    let Some(spki) = spki else { return error(404, "registration_required", false) };
    let id = uuid::Uuid::new_v4().to_string();
    let key_id = harness_companion_trust::sha256_hex(&spki);
    let url = shared.self_url.lock().unwrap().clone();
    let challenge = serde_json::json!({
        "challenge_id": id,
        "nonce": URL_SAFE_NO_PAD.encode(uuid::Uuid::new_v4().as_bytes()),
        "audience": format!("{url}/api/companion/certificate-renewals"),
        "purpose": "renew-device-certificate",
        "instance_id": INSTANCE,
        "device_id": DEVICE,
        "operation_id": body["operation_id"],
        "csr_sha256": body["csr_sha256"],
        "key_id": key_id,
        "expires_at": format_time(now() + 120),
    });
    shared.challenges.lock().unwrap().insert(id, challenge.clone());
    let mut observed = shared.observed.lock().unwrap();
    observed.challenge_keys.push(key_id);
    json_reply(200, challenge)
}

/// The server's checks of spec 9.2, in order, verified with a real signature check.
async fn renew(request: Request<Incoming>, shared: &Shared) -> Reply {
    let body: serde_json::Value = serde_json::from_slice(&read_body(request).await).unwrap_or_default();
    let proof = body["proof"].as_str().unwrap_or_default();
    let parts: Vec<&str> = proof.split('.').collect();
    if parts.len() != 3 {
        return error(400, "proof_invalid", false);
    }
    let header: serde_json::Value = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(parts[0]).unwrap_or_default()).unwrap_or_default();
    let claims: serde_json::Value = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(parts[1]).unwrap_or_default()).unwrap_or_default();
    let signature = URL_SAFE_NO_PAD.decode(parts[2]).unwrap_or_default();
    let spki = shared.registered_spki.lock().unwrap().clone().unwrap_or_default();
    if header["alg"] != "ES256" || header["typ"] != "harness-device-renewal+jwt" || header["kid"] != harness_companion_trust::sha256_hex(&spki) || header.get("jwk").is_some() || header.get("x5c").is_some() {
        return error(400, "proof_invalid", false);
    }
    let point = &spki[spki.len() - 65..];
    let verifier = ring::signature::UnparsedPublicKey::new(&ring::signature::ECDSA_P256_SHA256_FIXED, point);
    if verifier.verify(format!("{}.{}", parts[0], parts[1]).as_bytes(), &signature).is_err() {
        return error(400, "proof_invalid", false);
    }
    let challenge_id = claims["challenge_id"].as_str().unwrap_or_default().to_string();
    let Some(challenge) = shared.challenges.lock().unwrap().remove(&challenge_id) else { return error(400, "proof_invalid", false) };
    for (claim, field) in [("nonce", "nonce"), ("operation_id", "operation_id"), ("aud", "audience"), ("purpose", "purpose"), ("csr_sha256", "csr_sha256"), ("device_id", "device_id"), ("instance_id", "instance_id")] {
        if claims[claim] != challenge[field] {
            return error(400, "proof_invalid", false);
        }
    }
    let csr = URL_SAFE_NO_PAD.decode(body["csr_der"].as_str().unwrap_or_default()).unwrap_or_default();
    let digest = harness_companion_trust::sha256_hex(&csr);
    if serde_json::Value::String(digest.clone()) != challenge["csr_sha256"] || csr_spki(&csr) != spki {
        return error(400, "certificate_invalid", false);
    }
    let operation = body["operation_id"].as_str().unwrap_or_default().to_string();
    let result = {
        let mut results = shared.results.lock().unwrap();
        if let Some((existing, _)) = results.get(&operation)
            && *existing != digest
        {
            return error(409, "renewal_conflict", false);
        }
        results
            .entry(operation)
            .or_insert_with(|| {
                shared.observed.lock().unwrap().renewals += 1;
                let lifetime = shared.script.lock().unwrap().leaf_seconds;
                (digest, issue(shared, &csr, lifetime))
            })
            .1
            .clone()
    };
    let mut script = shared.script.lock().unwrap();
    if script.lose_responses > 0 {
        script.lose_responses -= 1;
        return lost();
    }
    json_reply(200, serde_json::to_value(result).unwrap())
}

fn trust_document(shared: &Shared) -> Reply {
    if let Some(document) = shared.script.lock().unwrap().trust_document.clone() {
        return json_reply(200, document);
    }
    // The real route publishes the name `welcome` announces.
    let announced = shared.script.lock().unwrap().announce_url.clone();
    let url = announced.unwrap_or_else(|| shared.self_url.lock().unwrap().clone());
    json_reply(200, serde_json::json!({
        "schema": 1, "instance_id": INSTANCE, "trust_generation": 1, "companion_url": url, "phase": "stable",
        "roots": [{ "certificate_pem": shared.root.cert.pem(), "fingerprint_sha256": shared.root.fingerprint() }],
        "steps": [], "retirements": [], "transition": null,
        "device_ca": { "active_generation": 1, "staged_generation": null }, "roots_to_retire": []
    }))
}

fn payload(request: Request<Incoming>, shared: &Shared, client_cert: bool) -> Reply {
    if !client_cert {
        return error(401, "certificate_invalid", false);
    }
    let range = request.headers().get("range").and_then(|v| v.to_str().ok()).map(str::to_string);
    let mut script = shared.script.lock().unwrap();
    shared.observed.lock().unwrap().range_requests.push(range.clone());
    let total = script.payload.len();
    let from = range.as_deref().and_then(|r| r.strip_prefix("bytes=")).and_then(|r| r.strip_suffix('-')).and_then(|r| r.parse::<usize>().ok()).unwrap_or(0);
    let mut end = total;
    if let Some(limit) = script.truncate_next_payload.take() {
        end = limit.min(total);
    }
    let body = Bytes::from(script.payload[from.min(end)..end].to_vec());
    let builder = Response::builder().header("content-type", "application/octet-stream");
    let builder = if range.is_some() { builder.status(206).header("content-range", format!("bytes {from}-{}/{total}", total.saturating_sub(1))) } else { builder.status(200) };
    builder.body(Full::new(body)).unwrap()
}

async fn connect(request: Request<Incoming>, shared: Arc<Shared>, client_cert: bool) -> Reply {
    shared.observed.lock().unwrap().connect_client_cert.push(client_cert);
    if !client_cert {
        return error(401, "certificate_invalid", false);
    }
    if let Some((status, body)) = {
        let mut script = shared.script.lock().unwrap();
        (!script.refuse_upgrade.is_empty()).then(|| script.refuse_upgrade.remove(0))
    } {
        return json_reply(status, body);
    }
    let Some(key) = request.headers().get("sec-websocket-key").cloned() else { return error(400, "setup_invalid", false) };
    let accept = derive_accept_key(key.as_bytes());
    let shared_task = shared.clone();
    tokio::spawn(async move {
        let Ok(upgraded) = hyper::upgrade::on(request).await else { return };
        let socket = WebSocketStream::from_raw_socket(TokioIo::new(upgraded), Role::Server, None).await;
        run_session(socket, shared_task).await;
    });
    Response::builder().status(101).header("upgrade", "websocket").header("connection", "Upgrade").header("sec-websocket-accept", accept).body(Full::new(Bytes::new())).unwrap()
}

async fn run_session<S>(socket: WebSocketStream<S>, shared: Arc<Shared>)
where
    S: tokio::io::AsyncRead + tokio::io::AsyncWrite + Unpin + Send + 'static,
{
    let (mut sink, mut stream) = socket.split();
    let Some(Ok(Message::Text(text))) = stream.next().await else { return };
    let Ok(Frame::Hello(hello)) = serde_json::from_str::<Frame>(text.as_str()) else { return };
    shared.observed.lock().unwrap().seen_serials.push(hello.server_cert.serial.clone());
    let refusal = {
        let mut script = shared.script.lock().unwrap();
        (!script.refuse_hello.is_empty()).then(|| script.refuse_hello.remove(0))
    };
    if let Some(refused) = refusal {
        let _ = sink.send(Message::text(serde_json::to_string(&Frame::Refused(refused)).unwrap())).await;
        return;
    }
    let held = shared.script.lock().unwrap().hold_welcome.take();
    if let Some(gate) = held {
        gate.notified().await;
    }
    let session_id = uuid::Uuid::new_v4().to_string();
    let url = shared.script.lock().unwrap().announce_url.clone().unwrap_or_else(|| hello.companion_url.clone());
    let welcome = WelcomeFrame {
        session_id: session_id.clone(),
        protocol: wire::REVISION,
        heartbeat_seconds: 1,
        liveness_seconds: 5,
        companion_url: url,
        trust_generation: 1,
        trust_phase: "stable".into(),
        update: None,
        harness_url: shared.script.lock().unwrap().browser_url.clone(),
    };
    if sink.send(Message::text(serde_json::to_string(&Frame::Welcome(welcome)).unwrap())).await.is_err() {
        return;
    }
    let (to_device, mut outgoing) = mpsc::unbounded_channel::<Message>();
    let (incoming, from_device) = mpsc::unbounded_channel::<Message>();
    let _ = shared.sessions.send(Session { hello, session_id, to_device: to_device.clone(), from_device });
    loop {
        tokio::select! {
            // A test dropping its Session ends the connection at once, not at the device's next frame.
            () = incoming.closed() => return,
            message = outgoing.recv() => {
                match message {
                    Some(message) => {
                        if sink.send(message).await.is_err() {
                            return;
                        }
                    }
                    None => return,
                }
            }
            message = stream.next() => {
                let Some(Ok(message)) = message else { return };
                // The server's half of liveness, so a session stays up without a test's help.
                if let Message::Text(text) = &message
                    && let Ok(Frame::Heartbeat(heartbeat)) = serde_json::from_str::<Frame>(text.as_str())
                {
                    let ack = Frame::HeartbeatAck(wire::HeartbeatAckFrame { seq: heartbeat.seq });
                    let _ = to_device.send(Message::text(serde_json::to_string(&ack).unwrap()));
                    continue;
                }
                if incoming.send(message).is_err() {
                    return;
                }
            }
        }
    }
}

impl Session {
    pub fn send(&self, frame: &Frame) {
        let _ = self.to_device.send(Message::text(serde_json::to_string(frame).unwrap()));
    }

    /// Sends a call and returns the frame's call ID.
    pub fn call(&self, method: &str, params: serde_json::Value, run_id: Option<&str>) -> String {
        let id = uuid::Uuid::new_v4().to_string();
        self.call_with_id(&id, method, params, run_id);
        id
    }

    pub fn call_with_id(&self, call_id: &str, method: &str, params: serde_json::Value, run_id: Option<&str>) {
        self.call_full(call_id, method, params, run_id, 30_000);
    }

    pub fn call_full(&self, call_id: &str, method: &str, params: serde_json::Value, run_id: Option<&str>, timeout_ms: i64) {
        self.send(&Frame::Call(wire::CallFrame {
            protocol: wire::REVISION,
            session_id: self.session_id.clone(),
            call_id: call_id.to_string(),
            run_id: run_id.map(str::to_string),
            origin: Some(wire::Origin { agent: Some("Claudia".into()), conversation: Some("Fix the build".into()) }),
            method: method.to_string(),
            expires_at: format_time(now() + timeout_ms / 1000 + 1),
            timeout_ms,
            params,
        }));
    }

    pub async fn next_message(&mut self) -> Message {
        tokio::time::timeout(Duration::from_secs(30), self.from_device.recv()).await.expect("a device message within 30 seconds").expect("the session is open")
    }

    /// Waits for one call's result, skipping everything else.
    pub async fn result_of(&mut self, call_id: &str) -> wire::ResultFrame {
        loop {
            if let Message::Text(text) = self.next_message().await
                && let Ok(Frame::Result(result)) = serde_json::from_str::<Frame>(text.as_str())
                && result.call_id == call_id
            {
                return result;
            }
        }
    }

    pub async fn call_ok(&mut self, method: &str, params: serde_json::Value, run_id: Option<&str>) -> serde_json::Value {
        let id = self.call(method, params, run_id);
        let result = self.result_of(&id).await;
        assert_eq!(result.status, "ok", "{method}: {:?}", result.error);
        result.result.unwrap_or(serde_json::Value::Null)
    }

    pub async fn call_err(&mut self, method: &str, params: serde_json::Value, run_id: Option<&str>) -> wire::ResultFrame {
        let id = self.call(method, params, run_id);
        let result = self.result_of(&id).await;
        assert_ne!(result.status, "ok", "{method} unexpectedly succeeded");
        result
    }

    /// Waits for a device_state frame matching a predicate.
    pub async fn device_state(&mut self, wanted: impl Fn(&wire::DeviceStateFrame) -> bool) -> wire::DeviceStateFrame {
        loop {
            if let Message::Text(text) = self.next_message().await
                && let Ok(Frame::DeviceState(state)) = serde_json::from_str::<Frame>(text.as_str())
                && wanted(&state)
            {
                return state;
            }
        }
    }
}

// ---- A recording fake desktop --------------------------------------------------------------

#[derive(Debug, Clone, PartialEq)]
pub enum InputEvent {
    Move(i32, i32),
    Button(desktop::Button, bool),
    Scroll(i32, i32),
    Key(String, bool),
    Type(String),
    Paste(String),
}

#[derive(Default)]
pub struct FakeDesktopState {
    pub events: Vec<InputEvent>,
    pub generation: u64,
    pub unready: Option<(&'static str, String)>,
    pub origin: (i32, i32),
    pub fail_input_after: Option<usize>,
    pub recordings: usize,
    pub recording_stopped: bool,
    /// The direct control switch of a desktop that needs one.
    pub direct_control: Option<bool>,
    /// Every set of displays the glow was put on, newest last.
    pub glow: Vec<Vec<String>>,
}

#[derive(Clone, Default)]
pub struct FakeDesktop(pub Arc<Mutex<FakeDesktopState>>);

struct FakeInput(Arc<Mutex<FakeDesktopState>>);

impl FakeInput {
    fn push(&self, event: InputEvent) -> Result<(), desktop::DesktopError> {
        let mut state = self.0.lock().unwrap();
        if let Some(limit) = state.fail_input_after
            && state.events.len() >= limit
        {
            return Err(desktop::DesktopError::Failed { code: "input_failed", message: "injected failure".into() });
        }
        state.events.push(event);
        Ok(())
    }
}

impl desktop::Input for FakeInput {
    fn move_pointer(&mut self, x: i32, y: i32) -> Result<(), desktop::DesktopError> {
        self.push(InputEvent::Move(x, y))
    }
    fn button(&mut self, button: desktop::Button, down: bool) -> Result<(), desktop::DesktopError> {
        self.push(InputEvent::Button(button, down))
    }
    fn scroll(&mut self, dx: i32, dy: i32, _unit: desktop::ScrollUnit) -> Result<(), desktop::DesktopError> {
        self.push(InputEvent::Scroll(dx, dy))
    }
    fn key(&mut self, key: &str, down: bool) -> Result<(), desktop::DesktopError> {
        self.push(InputEvent::Key(key.to_string(), down))
    }
    fn type_text(&mut self, text: &str) -> Result<(), desktop::DesktopError> {
        self.push(InputEvent::Type(text.to_string()))
    }
    fn paste_text(&mut self, text: &str) -> Result<Option<String>, desktop::DesktopError> {
        self.push(InputEvent::Paste(text.to_string()))?;
        Ok(Some("The clipboard could not be restored.".to_string()))
    }
}

struct FakeRecording {
    state: Arc<Mutex<FakeDesktopState>>,
    output: PathBuf,
}

impl desktop::RecordingSession for FakeRecording {
    fn poll(&mut self) -> Option<desktop::RecordingOutcome> {
        None
    }
    fn stop(&mut self, _deadline: Duration) -> desktop::RecordingOutcome {
        self.state.lock().unwrap().recording_stopped = true;
        std::fs::write(&self.output, b"matroska-bytes").unwrap();
        desktop::RecordingOutcome { state: "complete", bytes: 14, seconds: 1.0, width: 64, height: 32, mime_type: "video/x-matroska", reason: None }
    }
}

const KEYS: &[&str] = &["CTRL", "SHIFT", "A", "ENTER"];
const SCROLL: &[desktop::ScrollUnit] = &[desktop::ScrollUnit::Pixels, desktop::ScrollUnit::WheelTicks];

impl desktop::DesktopBackend for FakeDesktop {
    fn readiness(&self) -> desktop::Readiness {
        match &self.0.lock().unwrap().unready {
            Some((code, reason)) => desktop::Readiness { ready: false, backend: "fake", reason: Some(reason.clone()), code: Some(code) },
            None => desktop::Readiness { ready: true, backend: "fake", reason: None, code: None },
        }
    }
    fn layout(&self) -> Result<desktop::Layout, desktop::DesktopError> {
        let state = self.0.lock().unwrap();
        Ok(desktop::Layout {
            displays: vec![desktop::DisplayInfo { id: "0".into(), x: state.origin.0, y: state.origin.1, width: 64, height: 32, scale: 1.0, rotation: 0, primary: true }],
            generation: state.generation,
        })
    }
    fn capture(&self, _region: &desktop::CaptureRegion) -> Result<desktop::RawFrame, desktop::DesktopError> {
        let state = self.0.lock().unwrap();
        let mut rgba = Vec::with_capacity(64 * 32 * 4);
        for y in 0..32u32 {
            for x in 0..64u32 {
                rgba.extend_from_slice(&[x as u8, y as u8, 0, 255]);
            }
        }
        Ok(desktop::RawFrame { width: 64, height: 32, rgba, display_id: "0".into(), origin_x: state.origin.0, origin_y: state.origin.1, generation: state.generation })
    }
    fn input_at_rate(&self, _rate: u32) -> Result<Box<dyn desktop::Input>, desktop::DesktopError> {
        Ok(Box::new(FakeInput(self.0.clone())))
    }
    fn input_access(&self) -> desktop::InputAccess {
        self.0.lock().unwrap().direct_control.map_or(desktop::InputAccess::Full, |on| desktop::InputAccess::Direct { on })
    }
    fn set_direct_control(&self, on: bool) {
        let mut state = self.0.lock().unwrap();
        state.direct_control = state.direct_control.map(|_| on);
    }
    fn show_glow(&self, displays: &[String]) {
        self.0.lock().unwrap().glow.push(displays.to_vec());
    }
    fn key_names(&self) -> &'static [&'static str] {
        KEYS
    }
    fn scroll_units(&self) -> &'static [desktop::ScrollUnit] {
        SCROLL
    }
    fn typing_rate_per_second(&self) -> u32 {
        1000
    }
    fn start_recording(&self, request: desktop::RecordingRequest) -> Result<Box<dyn desktop::RecordingSession>, desktop::DesktopError> {
        self.0.lock().unwrap().recordings += 1;
        Ok(Box::new(FakeRecording { state: self.0.clone(), output: request.output }))
    }
}

// ---- Arranging an app ----------------------------------------------------------------------

/// Keeps the notices instead of showing them.
#[derive(Default)]
pub struct FakeToaster(pub Mutex<Vec<Notice>>);

impl Toaster for FakeToaster {
    fn show(&self, notice: Notice) {
        self.0.lock().unwrap().push(notice);
    }
}

impl FakeToaster {
    pub fn titles(&self) -> Vec<String> {
        self.0.lock().unwrap().iter().map(|notice| notice.title.clone()).collect()
    }
}

pub struct Bed {
    pub root: PathBuf,
    pub paths: Paths,
    pub machine: MachinePaths,
    pub toaster: Arc<FakeToaster>,
}

impl Bed {
    pub fn new() -> Self {
        let root = std::env::temp_dir().join(format!("hc-{}", &uuid::Uuid::new_v4().to_string()[..12]));
        std::fs::create_dir_all(root.join("spool")).unwrap();
        let paths = Paths::under(&root);
        let machine = MachinePaths { ledger: root.join("ledger/trust-ledger.json"), spool: root.join("spool"), helper: root.join("helper/trust-helper") };
        Self { root, paths, machine, toaster: Arc::default() }
    }

    /// What the window was told, line by line.
    pub fn window_lines(&self) -> Vec<String> {
        std::fs::read_to_string(self.root.join("window.log")).unwrap_or_default().lines().map(str::to_string).collect()
    }

    /// A stand-in for the window: it keeps what it is told, says that a person looks at Harness, and closes when told to.
    pub fn window(&self) -> WindowOptions {
        let script = r#"while read -r line; do
  printf '%s\n' "$line" >> "$0"
  case $line in
    *'"origin":'*) origin=${line#*'"origin":"'}; printf '{"report":"state","address":"%s/#/chat","focused":true}\n' "${origin%%'"'*}" ;;
    *'"close"'*) printf '{"report":"closing"}\n'; exit 0 ;;
  esac
done"#;
        WindowOptions { command: ["/bin/sh".into(), "-c".into(), script.into(), self.root.join("window.log").into()].into(), browser: Arc::new(|_| false) }
    }

    pub fn options(&self, trust: TrustSource, fake: &FakeDesktop) -> AppOptions {
        let backend: Arc<dyn desktop::DesktopBackend> = Arc::new(fake.clone());
        AppOptions { paths: self.paths.clone(), machine: self.machine.clone(), trust, backend: Ok(backend), keys: Box::new(FileKeyStore { path: self.paths.key_file() }), version: "1.0.0".to_string(), window: self.window(), toaster: self.toaster.clone() }
    }

    pub fn app(&self, trust: TrustSource, fake: &FakeDesktop) -> Arc<App> {
        App::new(self.options(trust, fake), tokio::runtime::Handle::current()).unwrap()
    }
}

impl Drop for Bed {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

pub async fn wait_for(what: &str, mut condition: impl FnMut() -> bool) {
    let until = std::time::Instant::now() + Duration::from_secs(30);
    while !condition() {
        assert!(std::time::Instant::now() < until, "timed out waiting for {what}");
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
}
