//! The bootstrap manifest (spec 6.1) and the setup trailer (spec 6.3).
use crate::failure::{Failure, codes};
use harness_companion_trust::cert::{Cert, pem_to_der};
use harness_companion_trust::sha256_hex;
use serde::{Deserialize, Serialize};
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

pub const MAX_REGISTRATION_BYTES: u64 = 1024 * 1024;
const MAX_ROOTS: usize = 8;
const MAX_ROOT_PEM_BYTES: usize = 16 * 1024;
pub const TRAILER_MAGIC: &[u8; 16] = b"HARNESS-SETUP-v1";
const TRAILER_FIXED: u64 = 8 + 32 + 16;

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Registration {
    pub schema: u32,
    pub instance_id: String,
    pub device_id: String,
    pub enrollment_id: String,
    pub harness_url: String,
    pub companion_url: String,
    pub control_url: String,
    pub trust_generation: i64,
    pub root_certificates_pem: Vec<String>,
    pub enrollment_secret: String,
    pub expires_at: String,
}

impl std::fmt::Debug for Registration {
    /// The enrollment secret never reaches a log or panic message.
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Registration").field("instance_id", &self.instance_id).field("device_id", &self.device_id).field("companion_url", &self.companion_url).finish_non_exhaustive()
    }
}

/// A public view of what a registration's roots are, for display and the trust step.
#[derive(Debug, Clone)]
pub struct RootInfo {
    pub der: Vec<u8>,
    pub fingerprint: String,
}

impl Registration {
    pub fn parse(bytes: &[u8]) -> Result<Self, Failure> {
        if bytes.len() as u64 > MAX_REGISTRATION_BYTES {
            return Err(Failure::new(codes::SETUP_INVALID, "The registration file is too large."));
        }
        let registration: Registration = serde_json::from_slice(bytes).map_err(|e| Failure::new(codes::SETUP_INVALID, format!("The registration file does not parse: {}", e.classify_text())))?;
        registration.validate()?;
        Ok(registration)
    }

    pub fn validate(&self) -> Result<(), Failure> {
        let bad = |message: String| Failure::new(codes::SETUP_INVALID, message);
        if self.schema != 1 {
            return Err(bad(format!("Unsupported registration schema {}.", self.schema)));
        }
        for (name, value) in [("instance_id", &self.instance_id), ("device_id", &self.device_id), ("enrollment_id", &self.enrollment_id)] {
            if !is_uuid(value) {
                return Err(bad(format!("{name} is not a UUID.")));
            }
        }
        check_origin(&self.harness_url, "https").map_err(bad)?;
        let companion = check_origin(&self.companion_url, "https").map_err(bad)?;
        if control_url_for(&companion) != self.control_url {
            return Err(bad("control_url must be wss on companion_url's host at /api/companion/connect.".into()));
        }
        if self.trust_generation < 1 {
            return Err(bad("trust_generation must be at least 1.".into()));
        }
        if self.root_certificates_pem.is_empty() || self.root_certificates_pem.len() > MAX_ROOTS {
            return Err(bad(format!("A registration carries 1 to {MAX_ROOTS} root certificates.")));
        }
        for pem in &self.root_certificates_pem {
            if pem.len() > MAX_ROOT_PEM_BYTES {
                return Err(bad("A root certificate is too large.".into()));
            }
            let root = Cert::from_pem(pem).map_err(|e| bad(format!("A root certificate is invalid: {e}")))?;
            if !root.is_ca || !root.is_p256 || !root.self_signed() {
                return Err(bad("A root certificate is not a self-signed P-256 CA.".into()));
            }
        }
        use base64::Engine;
        let secret = base64::engine::general_purpose::URL_SAFE_NO_PAD.decode(&self.enrollment_secret).map_err(|_| bad("The enrollment secret is not base64url.".into()))?;
        if secret.len() != 32 {
            return Err(bad("The enrollment secret is not 32 bytes.".into()));
        }
        parse_time(&self.expires_at).map_err(|_| bad("expires_at is not an RFC 3339 time.".into()))?;
        Ok(())
    }

    pub fn expired(&self, now_unix: i64) -> bool {
        parse_time(&self.expires_at).map(|t| t <= now_unix).unwrap_or(true)
    }

    pub fn roots(&self) -> Result<Vec<RootInfo>, Failure> {
        self.root_certificates_pem
            .iter()
            .map(|pem| {
                let der = pem_to_der(pem).map_err(|e| Failure::new(codes::SETUP_INVALID, e))?;
                Ok(RootInfo { fingerprint: sha256_hex(&der), der })
            })
            .collect()
    }
}

/// Uppercase fingerprints are refused so a digest compares as one exact string.
pub fn is_uuid(value: &str) -> bool {
    let bytes = value.as_bytes();
    bytes.len() == 36
        && bytes.iter().enumerate().all(|(i, b)| match i {
            8 | 13 | 18 | 23 => *b == b'-',
            _ => b.is_ascii_digit() || (b'a'..=b'f').contains(b),
        })
}

/// A configured origin: scheme, DNS host and optional port only (spec 6.1).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Origin {
    pub scheme: String,
    pub host: String,
    pub port: u16,
    pub authority: String,
}

pub fn check_origin(url: &str, scheme: &str) -> Result<Origin, String> {
    let uri: http::Uri = url.parse().map_err(|_| format!("{url} is not a URL."))?;
    let (found, authority) = match (uri.scheme_str(), uri.authority()) {
        (Some(s), Some(a)) => (s, a),
        _ => return Err(format!("{url} is not an absolute URL.")),
    };
    if found != scheme {
        return Err(format!("{url} must use {scheme}."));
    }
    if authority.as_str().contains('@') {
        return Err("A URL must not embed credentials.".into());
    }
    let path_ok = matches!(uri.path(), "" | "/");
    if !path_ok || uri.query().is_some() {
        return Err(format!("{url} must be an origin with no path or query."));
    }
    let host = authority.host().to_ascii_lowercase();
    if host.is_empty() || host.starts_with('[') {
        return Err(format!("{url} must name a DNS host."));
    }
    let port = authority.port_u16().unwrap_or(443);
    Ok(Origin { scheme: found.to_string(), host, port, authority: authority.as_str().to_ascii_lowercase() })
}

pub fn control_url_for(companion: &Origin) -> String {
    format!("wss://{}/api/companion/connect", companion.authority)
}

pub fn parse_time(text: &str) -> Result<i64, time::error::Parse> {
    time::OffsetDateTime::parse(text, &time::format_description::well_known::Rfc3339).map(|t| t.unix_timestamp())
}

pub fn format_time(unix: i64) -> String {
    time::OffsetDateTime::from_unix_timestamp(unix)
        .ok()
        .and_then(|t| t.format(&time::format_description::well_known::Rfc3339).ok())
        .unwrap_or_else(|| "1970-01-01T00:00:00Z".to_string())
}

pub fn now_rfc3339() -> String {
    format_time(harness_companion_trust::now_unix())
}

/// Reads the appended registration of a setup binary.
/// `Ok(None)`: no trailer, the generic form. `Err`: a trailer that is corrupt (A45).
pub fn read_trailer(path: &Path) -> Result<Option<Registration>, Failure> {
    let mut file = std::fs::File::open(path).map_err(|e| Failure::io("setup binary", e))?;
    let size = file.metadata().map_err(|e| Failure::io("setup binary", e))?.len();
    let Some((json_start, json_len, digest)) = locate_trailer(&mut file, size)? else { return Ok(None) };
    file.seek(SeekFrom::Start(json_start)).map_err(|e| Failure::io("setup binary", e))?;
    let mut json = vec![0u8; json_len as usize];
    file.read_exact(&mut json).map_err(|e| Failure::io("setup binary", e))?;
    if ring::digest::digest(&ring::digest::SHA256, &json).as_ref() != digest {
        return Err(Failure::new(codes::SETUP_INVALID, "The setup file's registration failed its integrity check. Download it again."));
    }
    Registration::parse(&json).map(Some)
}

fn locate_trailer(file: &mut std::fs::File, size: u64) -> Result<Option<(u64, u64, [u8; 32])>, Failure> {
    if size < TRAILER_FIXED {
        return Ok(None);
    }
    file.seek(SeekFrom::Start(size - TRAILER_FIXED)).map_err(|e| Failure::io("setup binary", e))?;
    let mut tail = [0u8; TRAILER_FIXED as usize];
    file.read_exact(&mut tail).map_err(|e| Failure::io("setup binary", e))?;
    if &tail[40..56] != TRAILER_MAGIC {
        return Ok(None);
    }
    let length = u64::from_be_bytes(tail[..8].try_into().expect("slice is 8 bytes"));
    if length > MAX_REGISTRATION_BYTES || length + TRAILER_FIXED > size {
        return Err(Failure::new(codes::SETUP_INVALID, "The setup file's registration has an impossible length. Download it again."));
    }
    let mut digest = [0u8; 32];
    digest.copy_from_slice(&tail[8..40]);
    Ok(Some((size - TRAILER_FIXED - length, length, digest)))
}

/// Length of the executable without any trailer, so installed copies carry no secret.
pub fn payload_length(path: &Path) -> Result<u64, Failure> {
    let mut file = std::fs::File::open(path).map_err(|e| Failure::io("setup binary", e))?;
    let size = file.metadata().map_err(|e| Failure::io("setup binary", e))?.len();
    Ok(match locate_trailer(&mut file, size)? {
        Some((start, _, _)) => start,
        None => size,
    })
}

/// Appends a trailer, the operation Harness performs by streaming. Used by tests and tooling.
pub fn append_trailer(binary: &[u8], registration_json: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(binary.len() + registration_json.len() + TRAILER_FIXED as usize);
    out.extend_from_slice(binary);
    out.extend_from_slice(registration_json);
    out.extend_from_slice(&(registration_json.len() as u64).to_be_bytes());
    out.extend_from_slice(ring::digest::digest(&ring::digest::SHA256, registration_json).as_ref());
    out.extend_from_slice(TRAILER_MAGIC);
    out
}

trait ClassifyText {
    fn classify_text(&self) -> String;
}

impl ClassifyText for serde_json::Error {
    /// A category and position only: the error's own text can quote the secret-bearing input.
    fn classify_text(&self) -> String {
        format!("{:?} at line {} column {}", self.classify(), self.line(), self.column())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine;

    fn root_pem() -> String {
        let key = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
        let mut params = rcgen::CertificateParams::new(Vec::<String>::new()).unwrap();
        params.is_ca = rcgen::IsCa::Ca(rcgen::BasicConstraints::Unconstrained);
        params.self_signed(&key).unwrap().pem()
    }

    fn registration() -> Registration {
        Registration {
            schema: 1,
            instance_id: "6f3e1a44-5c0e-4f6a-9d7e-111111111111".into(),
            device_id: "6f3e1a44-5c0e-4f6a-9d7e-222222222222".into(),
            enrollment_id: "6f3e1a44-5c0e-4f6a-9d7e-333333333333".into(),
            harness_url: "https://harness.example.com".into(),
            companion_url: "https://companion.example.com".into(),
            control_url: "wss://companion.example.com/api/companion/connect".into(),
            trust_generation: 1,
            root_certificates_pem: vec![root_pem()],
            enrollment_secret: base64::engine::general_purpose::URL_SAFE_NO_PAD.encode([1u8; 32]),
            expires_at: "2099-01-01T00:00:00Z".into(),
        }
    }

    #[test]
    fn a_good_file_parses_and_every_field_is_validated() {
        let good = registration();
        assert_eq!(Registration::parse(&serde_json::to_vec(&good).unwrap()).unwrap(), good);
        type Mutation = (&'static str, Box<dyn Fn(&mut Registration)>);
        let mutations: Vec<Mutation> = vec![
            ("schema", Box::new(|r| r.schema = 2)),
            ("instance", Box::new(|r| r.instance_id = "not-a-uuid".into())),
            ("uppercase uuid", Box::new(|r| r.device_id = "6F3E1A44-5C0E-4F6A-9D7E-222222222222".into())),
            ("http origin", Box::new(|r| r.harness_url = "http://harness.example.com".into())),
            ("embedded credentials", Box::new(|r| r.companion_url = "https://user:pw@companion.example.com".into())),
            ("a path", Box::new(|r| r.harness_url = "https://harness.example.com/x".into())),
            ("a query", Box::new(|r| r.harness_url = "https://harness.example.com/?x=1".into())),
            ("another control host", Box::new(|r| r.control_url = "wss://evil.example.com/api/companion/connect".into())),
            ("control path", Box::new(|r| r.control_url = "wss://companion.example.com/other".into())),
            ("plain ws", Box::new(|r| r.control_url = "ws://companion.example.com/api/companion/connect".into())),
            ("generation", Box::new(|r| r.trust_generation = 0)),
            ("no roots", Box::new(|r| r.root_certificates_pem.clear())),
            ("not a certificate", Box::new(|r| r.root_certificates_pem = vec!["nope".into()])),
            ("too many roots", Box::new(|r| r.root_certificates_pem = vec![r.root_certificates_pem[0].clone(); 9])),
            ("short secret", Box::new(|r| r.enrollment_secret = "AAAA".into())),
            ("expiry", Box::new(|r| r.expires_at = "tomorrow".into())),
        ];
        for (name, mutate) in mutations {
            let mut bad = good.clone();
            mutate(&mut bad);
            let failure = Registration::parse(&serde_json::to_vec(&bad).unwrap()).expect_err(name);
            assert_eq!(failure.code, codes::SETUP_INVALID, "{name}");
        }
        // A leaf is not a root.
        let key = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
        let mut bad = good.clone();
        bad.root_certificates_pem = vec![rcgen::CertificateParams::new(vec!["x.example".to_string()]).unwrap().self_signed(&key).unwrap().pem()];
        assert_eq!(Registration::parse(&serde_json::to_vec(&bad).unwrap()).unwrap_err().code, codes::SETUP_INVALID);
    }

    #[test]
    fn errors_and_debug_output_never_carry_the_secret() {
        let good = registration();
        assert!(!format!("{good:?}").contains(&good.enrollment_secret));
        let mut text = serde_json::to_string(&good).unwrap();
        text.push('x');
        let failure = Registration::parse(text.as_bytes()).unwrap_err();
        assert!(!failure.message.contains(&good.enrollment_secret));
    }

    #[test]
    fn expiry_is_read_from_the_file() {
        let mut registration = registration();
        registration.expires_at = format_time(1000);
        assert!(registration.expired(1000));
        assert!(!registration.expired(999));
    }

    fn temp_file(bytes: &[u8]) -> std::path::PathBuf {
        let path = std::env::temp_dir().join(format!("harness-trailer-{}", uuid::Uuid::new_v4()));
        std::fs::write(&path, bytes).unwrap();
        path
    }

    #[test]
    fn a45_the_trailer_round_trips_and_detects_corruption() {
        let json = serde_json::to_vec(&registration()).unwrap();
        let binary = vec![0xABu8; 4096];
        let setup = append_trailer(&binary, &json);
        let path = temp_file(&setup);
        assert_eq!(read_trailer(&path).unwrap().unwrap(), registration_from(&json));
        assert_eq!(payload_length(&path).unwrap(), 4096, "installed copies drop the secret-bearing trailer");
        std::fs::remove_file(&path).unwrap();

        // No trailer: the generic form.
        let path = temp_file(&binary);
        assert!(read_trailer(&path).unwrap().is_none());
        assert_eq!(payload_length(&path).unwrap(), 4096);
        std::fs::remove_file(&path).unwrap();

        // One flipped byte of the JSON: detected. This is corruption detection, not authentication:
        // anyone can recompute the digest, as spec 6.2 states.
        let mut tampered = setup.clone();
        tampered[4096 + 10] ^= 1;
        let path = temp_file(&tampered);
        assert_eq!(read_trailer(&path).unwrap_err().code, codes::SETUP_INVALID);
        std::fs::remove_file(&path).unwrap();

        // An impossible declared length.
        let mut lying = setup.clone();
        let length_at = setup.len() - TRAILER_FIXED as usize;
        lying[length_at..length_at + 8].copy_from_slice(&u64::MAX.to_be_bytes());
        let path = temp_file(&lying);
        assert_eq!(read_trailer(&path).unwrap_err().code, codes::SETUP_INVALID);
        std::fs::remove_file(&path).unwrap();

        // A file too short for any trailer.
        let path = temp_file(b"tiny");
        assert!(read_trailer(&path).unwrap().is_none());
        std::fs::remove_file(&path).unwrap();
    }

    fn registration_from(json: &[u8]) -> Registration {
        serde_json::from_slice(json).unwrap()
    }
}
