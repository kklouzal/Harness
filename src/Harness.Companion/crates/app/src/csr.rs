//! The certificate request Harness requires exactly (spec 5.2): subject CN=harness-device-<uuid>,
//! one URI SAN urn:uuid:<uuid>, no other extension, a P-256 key.
use crate::failure::{Failure, codes};
use crate::keystore::{DeviceKey, raw_signature_to_der};
use rcgen::{CertificateParams, DistinguishedName, DnType, SanType, SignatureAlgorithm};

struct Signer<'a> {
    key: &'a dyn DeviceKey,
    point: Vec<u8>,
}

impl rcgen::PublicKeyData for Signer<'_> {
    fn der_bytes(&self) -> &[u8] {
        &self.point
    }
    fn algorithm(&self) -> &'static SignatureAlgorithm {
        &rcgen::PKCS_ECDSA_P256_SHA256
    }
}

impl rcgen::SigningKey for Signer<'_> {
    fn sign(&self, message: &[u8]) -> Result<Vec<u8>, rcgen::Error> {
        let raw = self.key.sign_raw(message).map_err(|_| rcgen::Error::RemoteKeyError)?;
        Ok(raw_signature_to_der(&raw))
    }
}

/// Builds and signs the exact CSR for a device. The bytes are persisted and reused, never rebuilt.
pub fn build_csr(device_id: &str, key: &dyn DeviceKey) -> Result<Vec<u8>, Failure> {
    let fail = |e: rcgen::Error| Failure::new(codes::KEY_UNAVAILABLE, format!("The certificate request could not be built: {e}"));
    let mut params = CertificateParams::default();
    let mut name = DistinguishedName::new();
    name.push(DnType::CommonName, format!("harness-device-{device_id}"));
    params.distinguished_name = name;
    let uri = format!("urn:uuid:{device_id}").try_into().map_err(fail)?;
    params.subject_alt_names = vec![SanType::URI(uri)];
    let signer = Signer { key, point: key.public_point() };
    let request = params.serialize_request(&signer).map_err(fail)?;
    Ok(request.der().to_vec())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::keystore::{FileKeyStore, KeyStore};
    use x509_parser::certification_request::X509CertificationRequest;
    use x509_parser::extensions::{GeneralName, ParsedExtension};
    use x509_parser::prelude::FromDer;

    #[test]
    fn csr_has_exactly_the_required_profile_and_a_valid_signature() {
        let dir = std::env::temp_dir().join(format!("harness-csr-{}", uuid::Uuid::new_v4()));
        let store = FileKeyStore { path: dir.join("key") };
        let key = store.create().unwrap();
        let id = "6f3e1a44-5c0e-4f6a-9d7e-111111111111";
        let der = build_csr(id, key.as_ref()).unwrap();
        let (rest, csr) = X509CertificationRequest::from_der(&der).unwrap();
        assert!(rest.is_empty());

        let info = &csr.certification_request_info;
        assert_eq!(info.subject.iter_rdn().count(), 1);
        let cn: Vec<_> = info.subject.iter_common_name().map(|c| c.as_str().unwrap().to_string()).collect();
        assert_eq!(cn, vec![format!("harness-device-{id}")]);
        assert_eq!(info.subject_pki.subject_public_key.data.as_ref(), key.public_point().as_slice());

        let extensions: Vec<_> = csr.requested_extensions().expect("an extension request").collect();
        assert_eq!(extensions.len(), 1, "exactly one requested extension");
        let ParsedExtension::SubjectAlternativeName(san) = extensions[0] else { panic!("not a SAN: {:?}", extensions[0]) };
        assert_eq!(san.general_names.len(), 1);
        let GeneralName::URI(uri) = &san.general_names[0] else { panic!("not a URI") };
        assert_eq!(*uri, format!("urn:uuid:{id}"));

        let public = ring::signature::UnparsedPublicKey::new(&ring::signature::ECDSA_P256_SHA256_ASN1, key.public_point());
        public.verify(info.raw, csr.signature_value.data.as_ref()).expect("the CSR's own signature verifies");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
