//! The renewal proof: a compact ES256 JWS over server-issued claims (spec 9.2).
//!
//! Only the device signs here, and it signs through the key store, which holds the key the JOSE
//! libraries could not reach on CNG. Verification belongs to Harness and its JOSE library.
use crate::failure::{Failure, codes};
use crate::keystore::DeviceKey;
use crate::registration::{check_origin, parse_time};
use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use serde::{Deserialize, Serialize};

pub const RENEWAL_TYPE: &str = "harness-device-renewal+jwt";
pub const RENEWAL_PURPOSE: &str = "renew-device-certificate";
pub const RENEWAL_PATH: &str = "/api/companion/certificate-renewals";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Challenge {
    pub challenge_id: String,
    pub nonce: String,
    pub audience: String,
    pub purpose: String,
    pub instance_id: String,
    pub device_id: String,
    pub operation_id: String,
    pub csr_sha256: String,
    pub key_id: String,
    pub expires_at: String,
}

#[derive(Debug, Clone)]
pub struct Expected<'a> {
    pub instance_id: &'a str,
    pub device_id: &'a str,
    pub operation_id: &'a str,
    pub csr_sha256: &'a str,
    pub key_id: &'a str,
    pub companion_url: &'a str,
}

#[derive(Serialize)]
struct Claims<'a> {
    challenge_id: &'a str,
    nonce: &'a str,
    instance_id: &'a str,
    device_id: &'a str,
    operation_id: &'a str,
    aud: &'a str,
    purpose: &'a str,
    csr_sha256: &'a str,
    exp: i64,
}

/// Refuses to sign anything other than what this device asked for (spec 9.2).
pub fn validate_challenge(challenge: &Challenge, expected: &Expected<'_>) -> Result<i64, Failure> {
    let bad = |what: &str| Failure::new(codes::PROOF_INVALID, format!("Harness's challenge has an unexpected {what}."));
    if challenge.instance_id != expected.instance_id {
        return Err(bad("instance"));
    }
    if challenge.device_id != expected.device_id {
        return Err(bad("device"));
    }
    if challenge.operation_id != expected.operation_id {
        return Err(bad("operation"));
    }
    if challenge.csr_sha256 != expected.csr_sha256 {
        return Err(bad("request digest"));
    }
    if challenge.key_id != expected.key_id {
        return Err(bad("key"));
    }
    if challenge.purpose != RENEWAL_PURPOSE {
        return Err(bad("purpose"));
    }
    let wanted = format!("{}{RENEWAL_PATH}", expected.companion_url.trim_end_matches('/'));
    if challenge.audience != wanted {
        return Err(bad("audience"));
    }
    check_origin(expected.companion_url, "https").map_err(|e| Failure::new(codes::PROOF_INVALID, e))?;
    if challenge.nonce.is_empty() || challenge.nonce.len() > 256 || challenge.challenge_id.len() > 64 {
        return Err(bad("nonce"));
    }
    parse_time(&challenge.expires_at).map_err(|_| bad("expiry"))
}

/// Builds `header.claims.signature`. The signature is raw R‖S, as RFC 7518 requires.
pub fn sign_proof(challenge: &Challenge, expires_unix: i64, key: &dyn DeviceKey) -> Result<String, Failure> {
    let header = serde_json::json!({ "alg": "ES256", "typ": RENEWAL_TYPE, "kid": challenge.key_id });
    let claims = Claims {
        challenge_id: &challenge.challenge_id,
        nonce: &challenge.nonce,
        instance_id: &challenge.instance_id,
        device_id: &challenge.device_id,
        operation_id: &challenge.operation_id,
        aud: &challenge.audience,
        purpose: &challenge.purpose,
        csr_sha256: &challenge.csr_sha256,
        exp: expires_unix,
    };
    let claims = serde_json::to_vec(&claims).map_err(|e| Failure::new(codes::PROOF_INVALID, e.to_string()))?;
    let mut signing_input = URL_SAFE_NO_PAD.encode(header.to_string());
    signing_input.push('.');
    signing_input.push_str(&URL_SAFE_NO_PAD.encode(claims));
    let signature = key.sign_raw(signing_input.as_bytes())?;
    signing_input.push('.');
    signing_input.push_str(&URL_SAFE_NO_PAD.encode(signature));
    Ok(signing_input)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::keystore::{FileKeyStore, KeyStore, key_id};

    fn sample(key: &dyn DeviceKey) -> Challenge {
        Challenge {
            challenge_id: "c1".into(),
            nonce: "bm9uY2U".into(),
            audience: "https://c.example.com/api/companion/certificate-renewals".into(),
            purpose: RENEWAL_PURPOSE.into(),
            instance_id: "i".into(),
            device_id: "d".into(),
            operation_id: "o".into(),
            csr_sha256: "ab".into(),
            key_id: key_id(key),
            expires_at: "2026-11-02T18:02:00Z".into(),
        }
    }

    fn expected<'a>(c: &'a Challenge) -> Expected<'a> {
        Expected { instance_id: "i", device_id: "d", operation_id: "o", csr_sha256: "ab", key_id: &c.key_id, companion_url: "https://c.example.com" }
    }

    fn key() -> (std::sync::Arc<dyn DeviceKey>, std::path::PathBuf) {
        let dir = std::env::temp_dir().join(format!("harness-jws-{}", uuid::Uuid::new_v4()));
        (FileKeyStore { path: dir.join("key") }.create().unwrap(), dir)
    }

    #[test]
    fn proof_is_compact_es256_with_the_exact_header_and_claims() {
        let (key, dir) = key();
        let challenge = sample(key.as_ref());
        let exp = validate_challenge(&challenge, &expected(&challenge)).unwrap();
        let proof = sign_proof(&challenge, exp, key.as_ref()).unwrap();
        let parts: Vec<&str> = proof.split('.').collect();
        assert_eq!(parts.len(), 3);
        let header: serde_json::Value = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(parts[0]).unwrap()).unwrap();
        assert_eq!(header, serde_json::json!({"alg":"ES256","typ":RENEWAL_TYPE,"kid":challenge.key_id}));
        let claims: serde_json::Value = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(parts[1]).unwrap()).unwrap();
        for field in ["challenge_id", "nonce", "instance_id", "device_id", "operation_id", "purpose", "csr_sha256"] {
            assert_eq!(claims[field], serde_json::to_value(&challenge).unwrap()[field], "{field}");
        }
        assert_eq!(claims["aud"], challenge.audience);
        assert_eq!(claims["exp"], exp);
        let signature = URL_SAFE_NO_PAD.decode(parts[2]).unwrap();
        assert_eq!(signature.len(), 64, "raw R||S, not DER");
        let public = ring::signature::UnparsedPublicKey::new(&ring::signature::ECDSA_P256_SHA256_FIXED, key.public_point());
        public.verify(format!("{}.{}", parts[0], parts[1]).as_bytes(), &signature).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn challenge_for_anything_else_is_refused_before_signing() {
        let (key, dir) = key();
        let good = sample(key.as_ref());
        type Mutation = (&'static str, fn(&mut Challenge));
        let mutations: [Mutation; 7] = [
            ("instance", |c| c.instance_id = "x".into()),
            ("device", |c| c.device_id = "x".into()),
            ("operation", |c| c.operation_id = "x".into()),
            ("digest", |c| c.csr_sha256 = "x".into()),
            ("key", |c| c.key_id = "x".into()),
            ("purpose", |c| c.purpose = "x".into()),
            ("audience", |c| c.audience = "https://evil.example.com/api/companion/certificate-renewals".into()),
        ];
        for (name, mutate) in mutations {
            let mut changed = good.clone();
            mutate(&mut changed);
            let key_id = good.key_id.clone();
            let expected = Expected { key_id: &key_id, ..expected(&good) };
            assert_eq!(validate_challenge(&changed, &expected).unwrap_err().code, codes::PROOF_INVALID, "{name}");
        }
        let _ = std::fs::remove_dir_all(&dir);
    }
}
