//! TLS 1.3 with platform trust loaded for each connection (spec 8.4, R9), the device key signing
//! through its key store, and a record of the server certificate actually presented.
use crate::failure::{Failure, codes};
use crate::keystore::{DeviceKey, raw_signature_to_der};
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::client::{Resumption, WebPkiServerVerifier};
use rustls::crypto::CryptoProvider;
use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
use rustls::sign::{CertifiedKey, Signer, SigningKey};
use rustls::{ClientConfig, DigitallySignedStruct, RootCertStore, SignatureAlgorithm, SignatureScheme};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::net::TcpStream;

/// Where server trust comes from. Production always uses the platform; tests supply their own roots.
#[derive(Clone)]
pub enum TrustSource {
    Platform,
    Fixed(Vec<CertificateDer<'static>>),
}

impl std::fmt::Debug for TrustSource {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(match self {
            Self::Platform => "Platform",
            Self::Fixed(_) => "Fixed",
        })
    }
}

impl TrustSource {
    /// Reloaded on every connection, so a root the helper just installed takes effect (spec 8.4).
    pub fn load(&self) -> Result<RootCertStore, Failure> {
        let mut roots = RootCertStore::empty();
        match self {
            Self::Platform => {
                let found = rustls_native_certs::load_native_certs();
                roots.add_parsable_certificates(found.certs);
            }
            Self::Fixed(certs) => {
                roots.add_parsable_certificates(certs.iter().cloned());
            }
        }
        if roots.is_empty() {
            return Err(Failure::new(codes::SERVER_UNTRUSTED, "No trusted root certificates could be loaded from this computer."));
        }
        Ok(roots)
    }

    /// Only the installed certificates with these fingerprints: the roots of one Harness, without the
    /// public CAs of the platform store. None if none of them is installed.
    pub fn restricted_to(&self, fingerprints: &[String]) -> Option<Self> {
        let matches = |der: &[u8]| fingerprints.iter().any(|f| *f == harness_companion_trust::sha256_hex(der));
        let certs: Vec<_> = match self {
            Self::Platform => rustls_native_certs::load_native_certs().certs,
            Self::Fixed(certs) => certs.clone(),
        };
        let kept: Vec<_> = certs.into_iter().filter(|c| matches(c.as_ref())).collect();
        (!kept.is_empty()).then_some(Self::Fixed(kept))
    }

    /// Whether a certificate with any of these SHA-256 fingerprints is trusted now (spec 12.2 step 4).
    pub fn contains_fingerprint(&self, fingerprints: &[String]) -> bool {
        let matches = |der: &[u8]| fingerprints.iter().any(|f| *f == harness_companion_trust::sha256_hex(der));
        match self {
            Self::Platform => rustls_native_certs::load_native_certs().certs.iter().any(|c| matches(c.as_ref())),
            Self::Fixed(certs) => certs.iter().any(|c| matches(c.as_ref())),
        }
    }
}

// rustls deprecates it only because *ring* has no post-quantum key exchange. The other provider, aws-lc-rs, brings a
// C library to build for both targets.
#[expect(deprecated)]
fn provider() -> Arc<CryptoProvider> {
    Arc::new(rustls::crypto::ring::default_provider())
}

/// The certificate the server presented in this session, once validated.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct PresentedCert {
    pub serial: String,
    pub not_after: i64,
    pub not_after_text: String,
}

#[derive(Debug, Default)]
pub struct SeenCert(Mutex<Option<PresentedCert>>);

impl SeenCert {
    pub fn get(&self) -> Option<PresentedCert> {
        self.0.lock().expect("seen lock").clone()
    }
}

#[derive(Debug)]
struct RecordingVerifier {
    inner: Arc<WebPkiServerVerifier>,
    seen: Arc<SeenCert>,
}

impl ServerCertVerifier for RecordingVerifier {
    fn verify_server_cert(
        &self,
        end_entity: &CertificateDer<'_>,
        intermediates: &[CertificateDer<'_>],
        server_name: &ServerName<'_>,
        ocsp_response: &[u8],
        now: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        let verified = self.inner.verify_server_cert(end_entity, intermediates, server_name, ocsp_response, now)?;
        if let Ok(facts) = LeafFacts::parse(end_entity.as_ref()) {
            *self.seen.0.lock().expect("seen lock") = Some(PresentedCert {
                serial: facts.serial,
                not_after: facts.not_after,
                not_after_text: crate::registration::format_time(facts.not_after),
            });
        }
        Ok(verified)
    }
    fn verify_tls12_signature(&self, m: &[u8], c: &CertificateDer<'_>, d: &DigitallySignedStruct) -> Result<HandshakeSignatureValid, rustls::Error> {
        self.inner.verify_tls12_signature(m, c, d)
    }
    fn verify_tls13_signature(&self, m: &[u8], c: &CertificateDer<'_>, d: &DigitallySignedStruct) -> Result<HandshakeSignatureValid, rustls::Error> {
        self.inner.verify_tls13_signature(m, c, d)
    }
    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.inner.supported_verify_schemes()
    }
}

/// A device key behind rustls's signing interface. The key stays in its store.
#[derive(Clone)]
struct DeviceSigningKey(Arc<dyn DeviceKey>);

impl std::fmt::Debug for DeviceSigningKey {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "DeviceSigningKey({})", self.0.backend())
    }
}

impl SigningKey for DeviceSigningKey {
    fn choose_scheme(&self, offered: &[SignatureScheme]) -> Option<Box<dyn Signer>> {
        offered.contains(&SignatureScheme::ECDSA_NISTP256_SHA256).then(|| Box::new(self.clone()) as Box<dyn Signer>)
    }
    fn algorithm(&self) -> SignatureAlgorithm {
        SignatureAlgorithm::ECDSA
    }
}

impl Signer for DeviceSigningKey {
    fn sign(&self, message: &[u8]) -> Result<Vec<u8>, rustls::Error> {
        let raw = self.0.sign_raw(message).map_err(|e| rustls::Error::General(e.to_string()))?;
        Ok(raw_signature_to_der(&raw))
    }
    fn scheme(&self) -> SignatureScheme {
        SignatureScheme::ECDSA_NISTP256_SHA256
    }
}

#[derive(Clone)]
pub struct ClientIdentity {
    /// Leaf, then the device CA (spec 8.2).
    pub chain: Vec<CertificateDer<'static>>,
    pub key: Arc<dyn DeviceKey>,
}

#[derive(Debug)]
struct AlwaysPresent(Arc<CertifiedKey>);

impl rustls::client::ResolvesClientCert for AlwaysPresent {
    fn resolve(&self, _hints: &[&[u8]], schemes: &[SignatureScheme]) -> Option<Arc<CertifiedKey>> {
        schemes.contains(&SignatureScheme::ECDSA_NISTP256_SHA256).then(|| self.0.clone())
    }
    fn has_certs(&self) -> bool {
        true
    }
}

/// One connection's configuration: TLS 1.3 only, no early data, no resumption (spec 5.3, 8.2).
pub fn client_config(trust: &TrustSource, identity: Option<&ClientIdentity>) -> Result<(Arc<ClientConfig>, Arc<SeenCert>), Failure> {
    let provider = provider();
    let inner = WebPkiServerVerifier::builder_with_provider(Arc::new(trust.load()?), provider.clone())
        .build()
        .map_err(|e| Failure::new(codes::SERVER_UNTRUSTED, format!("The server verifier could not be built: {e}")))?;
    let seen = Arc::new(SeenCert::default());
    let builder = ClientConfig::builder_with_provider(provider)
        .with_protocol_versions(&[&rustls::version::TLS13])
        .map_err(|e| Failure::new(codes::SERVER_UNTRUSTED, e.to_string()))?
        .dangerous()
        .with_custom_certificate_verifier(Arc::new(RecordingVerifier { inner, seen: seen.clone() }));
    let mut config = match identity {
        Some(identity) => {
            let signing: Arc<dyn SigningKey> = Arc::new(DeviceSigningKey(identity.key.clone()));
            let certified = Arc::new(CertifiedKey::new(identity.chain.clone(), signing));
            builder.with_client_cert_resolver(Arc::new(AlwaysPresent(certified)))
        }
        None => builder.with_no_client_auth(),
    };
    config.resumption = Resumption::disabled();
    config.enable_early_data = false;
    Ok((Arc::new(config), seen))
}

pub type TlsStream = tokio_rustls::client::TlsStream<TcpStream>;

/// TCP and TLS handshake with one overall deadline. Hostname verification is always on.
pub async fn connect(host: &str, port: u16, config: Arc<ClientConfig>, deadline: Duration) -> Result<TlsStream, Failure> {
    let name = ServerName::try_from(host.to_string()).map_err(|_| Failure::new(codes::SETUP_INVALID, format!("{host} is not a valid server name.")))?;
    let attempt = async {
        let tcp = TcpStream::connect((host, port)).await.map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("Could not reach {host}:{port}: {e}")))?;
        let _ = tcp.set_nodelay(true);
        tokio_rustls::TlsConnector::from(config).connect(name, tcp).await.map_err(|e| classify_tls_error(host, &e))
    };
    match tokio::time::timeout(deadline, attempt).await {
        Ok(result) => result,
        Err(_) => Err(Failure::retryable(codes::SERVER_UNREACHABLE, format!("Timed out connecting to {host}:{port}."))),
    }
}

/// Maps a handshake failure to what a person can act on (spec 19). Trust failures never downgrade.
pub fn classify_tls_error(host: &str, error: &std::io::Error) -> Failure {
    let inner = error.get_ref().and_then(|e| e.downcast_ref::<rustls::Error>());
    if let Some(rustls::Error::InvalidCertificate(certificate)) = inner {
        use rustls::CertificateError as C;
        return match certificate {
            C::NotValidForName | C::NotValidForNameContext { .. } => Failure::new(codes::HOSTNAME_MISMATCH, format!("The server's certificate is not valid for {host}.")),
            C::Expired | C::ExpiredContext { .. } | C::NotValidYet | C::NotValidYetContext { .. } => {
                Failure::new(codes::CLOCK_ERROR, format!("The server certificate for {host} is outside its validity period. Check this computer's clock."))
            }
            _ => Failure::new(codes::SERVER_UNTRUSTED, format!("The server's certificate for {host} is not trusted: {certificate:?}.")),
        };
    }
    Failure::retryable(codes::SERVER_UNREACHABLE, format!("TLS handshake with {host} failed: {error}"))
}

/// Facts the companion reads from an X.509 certificate it was given.
#[derive(Debug, Clone)]
pub struct LeafFacts {
    pub serial: String,
    pub not_before: i64,
    pub not_after: i64,
    pub is_ca: bool,
    pub client_auth: bool,
    pub spki: Vec<u8>,
    pub uris: Vec<String>,
    pub san_count: usize,
}

impl LeafFacts {
    pub fn parse(der: &[u8]) -> Result<Self, String> {
        use x509_parser::prelude::FromDer;
        let (_, cert) = x509_parser::certificate::X509Certificate::from_der(der).map_err(|e| e.to_string())?;
        let is_ca = cert.basic_constraints().map_err(|e| e.to_string())?.map(|b| b.value.ca).unwrap_or(false);
        let client_auth = cert.extended_key_usage().map_err(|e| e.to_string())?.map(|e| e.value.client_auth || e.value.any).unwrap_or(false);
        let mut uris = Vec::new();
        let mut san_count = 0;
        if let Some(san) = cert.subject_alternative_name().map_err(|e| e.to_string())? {
            san_count = san.value.general_names.len();
            for name in &san.value.general_names {
                if let x509_parser::extensions::GeneralName::URI(uri) = name {
                    uris.push((*uri).to_string());
                }
            }
        }
        let raw = cert.raw_serial();
        let first = raw.iter().position(|b| *b != 0).unwrap_or(raw.len().saturating_sub(1));
        Ok(Self {
            serial: harness_companion_trust::hex(&raw[first..]),
            not_before: cert.validity().not_before.timestamp(),
            not_after: cert.validity().not_after.timestamp(),
            is_ca,
            client_auth,
            spki: cert.public_key().raw.to_vec(),
            uris,
            san_count,
        })
    }
}
