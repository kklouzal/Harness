//! The certificate facts helper decisions rest on, read from signed bytes only.
use x509_parser::certificate::X509Certificate;
use x509_parser::der_parser::oid;
use x509_parser::extensions::GeneralName;
use x509_parser::prelude::FromDer;

const ID_EC_PUBLIC_KEY: x509_parser::der_parser::Oid<'static> = oid!(1.2.840.10045.2.1);
const PRIME256V1: x509_parser::der_parser::Oid<'static> = oid!(1.2.840.10045.3.1.7);
const ECDSA_SHA256: x509_parser::der_parser::Oid<'static> = oid!(1.2.840.10045.4.3.2);

#[derive(Debug, Clone)]
pub struct Cert {
    pub der: Vec<u8>,
    pub fingerprint: String,
    pub subject: Vec<u8>,
    pub issuer: Vec<u8>,
    pub spki: Vec<u8>,
    pub public_point: Vec<u8>,
    pub is_p256: bool,
    pub is_ca: bool,
    pub uris: Vec<String>,
    pub san_count: usize,
    pub not_before: i64,
    pub not_after: i64,
    tbs: Vec<u8>,
    signature: Vec<u8>,
    signature_is_es256: bool,
}

impl Cert {
    pub fn parse(der: &[u8]) -> Result<Self, String> {
        let (rest, cert) = X509Certificate::from_der(der).map_err(|e| format!("certificate does not parse: {e}"))?;
        if !rest.is_empty() {
            return Err("trailing bytes after certificate".into());
        }
        let spki = cert.public_key();
        let curve = spki.algorithm.parameters.as_ref().and_then(|p| p.as_oid().ok());
        let is_p256 = spki.algorithm.algorithm == ID_EC_PUBLIC_KEY && curve.as_ref() == Some(&PRIME256V1);
        let is_ca = cert
            .basic_constraints()
            .map_err(|e| format!("basicConstraints: {e}"))?
            .map(|b| b.value.ca)
            .unwrap_or(false);
        let mut uris = Vec::new();
        let mut san_count = 0;
        if let Some(san) = cert.subject_alternative_name().map_err(|e| format!("subjectAltName: {e}"))? {
            san_count = san.value.general_names.len();
            for name in &san.value.general_names {
                if let GeneralName::URI(uri) = name {
                    uris.push((*uri).to_string());
                }
            }
        }
        Ok(Self {
            der: der.to_vec(),
            fingerprint: crate::sha256_hex(der),
            subject: cert.subject().as_raw().to_vec(),
            issuer: cert.issuer().as_raw().to_vec(),
            spki: spki.raw.to_vec(),
            public_point: spki.subject_public_key.data.to_vec(),
            is_p256,
            is_ca,
            uris,
            san_count,
            not_before: cert.validity().not_before.timestamp(),
            not_after: cert.validity().not_after.timestamp(),
            tbs: cert.tbs_certificate.as_ref().to_vec(),
            signature: cert.signature_value.data.to_vec(),
            signature_is_es256: cert.signature_algorithm.algorithm == ECDSA_SHA256,
        })
    }

    pub fn from_pem(pem: &str) -> Result<Self, String> {
        Self::parse(&pem_to_der(pem)?)
    }

    pub fn valid_at(&self, now: i64) -> bool {
        self.not_before <= now && now <= self.not_after
    }

    /// Direct ECDSA P-256/SHA-256 signature check by `issuer`, including the issuer's exact name.
    pub fn signed_directly_by(&self, issuer: &Cert) -> bool {
        self.signature_is_es256
            && issuer.is_p256
            && self.issuer == issuer.subject
            && ring::signature::UnparsedPublicKey::new(&ring::signature::ECDSA_P256_SHA256_ASN1, &issuer.public_point)
                .verify(&self.tbs, &self.signature)
                .is_ok()
    }

    pub fn self_signed(&self) -> bool {
        self.signed_directly_by(self)
    }
}

/// Decodes exactly one CERTIFICATE block; anything else in the text is an error.
pub fn pem_to_der(pem: &str) -> Result<Vec<u8>, String> {
    let (rest, block) = x509_parser::pem::parse_x509_pem(pem.as_bytes()).map_err(|e| format!("invalid PEM: {e}"))?;
    if block.label != "CERTIFICATE" {
        return Err(format!("unexpected PEM label {}", block.label));
    }
    if !rest.iter().all(u8::is_ascii_whitespace) {
        return Err("more than one PEM block".into());
    }
    Ok(block.contents)
}

/// `urn:harness:root:<instance>:<generation>` from the single matching URI SAN.
pub fn root_urn(cert: &Cert) -> Result<(String, i64), String> {
    let uri = single_uri(cert, "urn:harness:root:")?;
    let (instance, generation) = uri.split_once(':').ok_or("root URN has no generation")?;
    let generation: i64 = generation.parse().map_err(|_| "root URN generation is not a number".to_string())?;
    if instance.is_empty() || generation < 1 {
        return Err("root URN has an invalid instance or generation".into());
    }
    Ok((instance.to_string(), generation))
}

/// `urn:harness:retire:<instance>:<sha256-of-old-root>` from the single matching URI SAN.
pub fn retire_urn(cert: &Cert) -> Result<(String, String), String> {
    let uri = single_uri(cert, "urn:harness:retire:")?;
    let (instance, digest) = uri.split_once(':').ok_or("retirement URN has no digest")?;
    if instance.is_empty() || digest.len() != 64 || !digest.bytes().all(|b| b.is_ascii_hexdigit()) {
        return Err("retirement URN is malformed".into());
    }
    Ok((instance.to_string(), digest.to_ascii_lowercase()))
}

fn single_uri<'a>(cert: &'a Cert, prefix: &str) -> Result<&'a str, String> {
    if cert.san_count != 1 || cert.uris.len() != 1 {
        return Err("certificate must carry exactly one URI SAN".into());
    }
    cert.uris[0].strip_prefix(prefix).ok_or_else(|| format!("URI SAN is not {prefix}…"))
}
