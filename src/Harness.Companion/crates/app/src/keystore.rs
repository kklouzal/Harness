//! Device key storage behind one interface (spec 2.3, 11.1). A key signs; it is never transmitted.
//!
//! Windows uses a CNG persisted per-user key. Linux has no usable secret store on the advertised
//! Plasma sessions (org.freedesktop.secrets is neither owned nor activatable on Dev-01, evidence in
//! review/companion-20261102/core-notes.md), so it uses the documented lesser fallback, an owner-only
//! file, and reports that through `backend()`. Neither protects against code running as this user.
use crate::failure::{Failure, codes};
use crate::paths::Paths;
use std::sync::Arc;

pub trait DeviceKey: Send + Sync {
    /// Uncompressed SEC1 P-256 public point (65 bytes).
    fn public_point(&self) -> Vec<u8>;
    /// ES256 over `message`, as raw R‖S.
    fn sign_raw(&self, message: &[u8]) -> Result<[u8; 64], Failure>;
    fn backend(&self) -> &'static str;
}

pub trait KeyStore: Send + Sync {
    fn open(&self) -> Result<Option<Arc<dyn DeviceKey>>, Failure>;
    fn create(&self) -> Result<Arc<dyn DeviceKey>, Failure>;
    fn delete(&self) -> Result<(), Failure>;
    fn backend(&self) -> &'static str;

    fn open_or_create(&self) -> Result<Arc<dyn DeviceKey>, Failure> {
        match self.open()? {
            Some(key) => Ok(key),
            None => self.create(),
        }
    }
}

/// DER SubjectPublicKeyInfo of a P-256 public point: the fixed AlgorithmIdentifier prefix plus the point.
pub fn spki_der(point: &[u8]) -> Vec<u8> {
    const PREFIX: [u8; 26] = [
        0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01, 0x06, 0x08, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x03, 0x01, 0x07,
        0x03, 0x42, 0x00,
    ];
    let mut out = Vec::with_capacity(PREFIX.len() + point.len());
    out.extend_from_slice(&PREFIX);
    out.extend_from_slice(point);
    out
}

/// The registered key identifier: lowercase hex SHA-256 of the SPKI DER.
pub fn key_id(key: &dyn DeviceKey) -> String {
    harness_companion_trust::sha256_hex(&spki_der(&key.public_point()))
}

/// ASN.1 form of a raw P-256 signature, for TLS and CSRs. Encoding only; the signature is unchanged.
pub fn raw_signature_to_der(raw: &[u8; 64]) -> Vec<u8> {
    fn integer(value: &[u8], out: &mut Vec<u8>) {
        let first = value.iter().position(|b| *b != 0).unwrap_or(value.len() - 1);
        let trimmed = &value[first..];
        let pad = trimmed[0] & 0x80 != 0;
        out.push(0x02);
        out.push((trimmed.len() + usize::from(pad)) as u8);
        if pad {
            out.push(0);
        }
        out.extend_from_slice(trimmed);
    }
    let mut body = Vec::with_capacity(72);
    integer(&raw[..32], &mut body);
    integer(&raw[32..], &mut body);
    let mut out = Vec::with_capacity(body.len() + 2);
    out.push(0x30);
    out.push(body.len() as u8);
    out.extend_from_slice(&body);
    out
}

#[cfg(unix)]
pub fn platform_store(paths: &Paths) -> Box<dyn KeyStore> {
    Box::new(FileKeyStore { path: paths.key_file() })
}

#[cfg(windows)]
pub fn platform_store(_paths: &Paths) -> Box<dyn KeyStore> {
    Box::new(cng::CngKeyStore)
}

/// PKCS#8 in a 0600 file. On Windows only tests use it.
pub struct FileKeyStore {
    pub path: std::path::PathBuf,
}

struct FileKey {
    pair: ring::signature::EcdsaKeyPair,
    rng: ring::rand::SystemRandom,
}

impl DeviceKey for FileKey {
    fn public_point(&self) -> Vec<u8> {
        use ring::signature::KeyPair;
        self.pair.public_key().as_ref().to_vec()
    }
    fn sign_raw(&self, message: &[u8]) -> Result<[u8; 64], Failure> {
        let signature = self.pair.sign(&self.rng, message).map_err(|_| Failure::new(codes::KEY_UNAVAILABLE, "The device key failed to sign."))?;
        signature.as_ref().try_into().map_err(|_| Failure::new(codes::KEY_UNAVAILABLE, "The device key returned a malformed signature."))
    }
    fn backend(&self) -> &'static str {
        "owner-only file"
    }
}

impl KeyStore for FileKeyStore {
    fn open(&self) -> Result<Option<Arc<dyn DeviceKey>>, Failure> {
        let bytes = match std::fs::read(&self.path) {
            Ok(b) => b,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
            Err(e) => return Err(Failure::new(codes::KEY_UNAVAILABLE, format!("The device key cannot be read: {e}"))),
        };
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = std::fs::metadata(&self.path).map_err(|e| Failure::new(codes::KEY_UNAVAILABLE, e.to_string()))?.permissions().mode();
            if mode & 0o077 != 0 {
                return Err(Failure::new(codes::KEY_UNAVAILABLE, "The device key file is accessible to other users."));
            }
        }
        let rng = ring::rand::SystemRandom::new();
        let pair = ring::signature::EcdsaKeyPair::from_pkcs8(&ring::signature::ECDSA_P256_SHA256_FIXED_SIGNING, &bytes, &rng)
            .map_err(|_| Failure::new(codes::KEY_UNAVAILABLE, "The device key file is corrupt."))?;
        Ok(Some(Arc::new(FileKey { pair, rng })))
    }

    fn create(&self) -> Result<Arc<dyn DeviceKey>, Failure> {
        let rng = ring::rand::SystemRandom::new();
        let document = ring::signature::EcdsaKeyPair::generate_pkcs8(&ring::signature::ECDSA_P256_SHA256_FIXED_SIGNING, &rng)
            .map_err(|_| Failure::new(codes::KEY_UNAVAILABLE, "The device key could not be generated."))?;
        if let Some(parent) = self.path.parent() {
            crate::paths::ensure_private_dir(parent)?;
        }
        crate::paths::write_private(&self.path, document.as_ref())?;
        let pair = ring::signature::EcdsaKeyPair::from_pkcs8(&ring::signature::ECDSA_P256_SHA256_FIXED_SIGNING, document.as_ref(), &rng)
            .map_err(|_| Failure::new(codes::KEY_UNAVAILABLE, "The new device key is unusable."))?;
        Ok(Arc::new(FileKey { pair, rng }))
    }

    fn delete(&self) -> Result<(), Failure> {
        match std::fs::remove_file(&self.path) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(Failure::io("device key", e)),
        }
    }

    fn backend(&self) -> &'static str {
        "owner-only file"
    }
}

#[cfg(windows)]
mod cng {
    use super::*;
    use std::sync::Mutex;
    use windows_sys::Win32::Security::Cryptography::{
        BCRYPT_ECCKEY_BLOB, BCRYPT_ECCPUBLIC_BLOB, BCRYPT_ECDSA_P256_ALGORITHM, MS_KEY_STORAGE_PROVIDER, NCRYPT_HANDLE, NCRYPT_KEY_HANDLE, NCRYPT_PROV_HANDLE,
        NCRYPT_SILENT_FLAG, NCryptCreatePersistedKey, NCryptDeleteKey, NCryptExportKey, NCryptFinalizeKey, NCryptFreeObject, NCryptOpenKey,
        NCryptOpenStorageProvider, NCryptSignHash,
    };

    const NTE_BAD_KEYSET: i32 = 0x80090016u32 as i32;
    const KEY_NAME: &str = "HarnessCompanionDeviceKey";

    fn wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(Some(0)).collect()
    }

    fn check(status: i32, what: &str) -> Result<(), Failure> {
        if status == 0 {
            Ok(())
        } else {
            Err(Failure::new(codes::KEY_UNAVAILABLE, format!("{what}: 0x{:08x}", status as u32)))
        }
    }

    struct Provider(NCRYPT_PROV_HANDLE);
    impl Provider {
        fn open() -> Result<Self, Failure> {
            let mut handle: NCRYPT_PROV_HANDLE = 0;
            // SAFETY: `handle` is a valid out pointer; the provider name is a static wide string.
            check(unsafe { NCryptOpenStorageProvider(&mut handle, MS_KEY_STORAGE_PROVIDER, 0) }, "open CNG provider")?;
            Ok(Self(handle))
        }
    }
    impl Drop for Provider {
        fn drop(&mut self) {
            // SAFETY: the handle came from NCryptOpenStorageProvider and is freed once.
            unsafe { NCryptFreeObject(self.0 as NCRYPT_HANDLE) };
        }
    }

    struct CngKey {
        handle: Mutex<NCRYPT_KEY_HANDLE>,
        point: Vec<u8>,
    }

    impl Drop for CngKey {
        fn drop(&mut self) {
            // SAFETY: the handle came from CNG, is owned here and freed once.
            unsafe { NCryptFreeObject(*self.handle.lock().expect("key lock") as NCRYPT_HANDLE) };
        }
    }

    fn export_point(handle: NCRYPT_KEY_HANDLE) -> Result<Vec<u8>, Failure> {
        let mut blob = [0u8; 128];
        let mut written = 0u32;
        // SAFETY: `blob` is writable for its stated length; `written` is a valid out pointer.
        check(
            unsafe { NCryptExportKey(handle, 0, BCRYPT_ECCPUBLIC_BLOB, std::ptr::null(), blob.as_mut_ptr(), blob.len() as u32, &mut written, 0) },
            "export public key",
        )?;
        let header = std::mem::size_of::<BCRYPT_ECCKEY_BLOB>();
        if (written as usize) != header + 64 {
            return Err(Failure::new(codes::KEY_UNAVAILABLE, "The CNG key is not P-256."));
        }
        let mut point = Vec::with_capacity(65);
        point.push(0x04);
        point.extend_from_slice(&blob[header..header + 64]);
        Ok(point)
    }

    impl DeviceKey for CngKey {
        fn public_point(&self) -> Vec<u8> {
            self.point.clone()
        }
        fn sign_raw(&self, message: &[u8]) -> Result<[u8; 64], Failure> {
            let digest = ring::digest::digest(&ring::digest::SHA256, message);
            let mut signature = [0u8; 64];
            let mut written = 0u32;
            let handle = self.handle.lock().expect("key lock");
            // SAFETY: the digest and signature buffers are valid for their stated lengths; CNG returns raw R‖S for ECDSA.
            check(
                unsafe {
                    NCryptSignHash(*handle, std::ptr::null(), digest.as_ref().as_ptr(), 32, signature.as_mut_ptr(), 64, &mut written, NCRYPT_SILENT_FLAG)
                },
                "sign",
            )?;
            if written != 64 {
                return Err(Failure::new(codes::KEY_UNAVAILABLE, "CNG returned a malformed signature."));
            }
            Ok(signature)
        }
        fn backend(&self) -> &'static str {
            "Windows CNG"
        }
    }

    pub struct CngKeyStore;

    impl KeyStore for CngKeyStore {
        fn open(&self) -> Result<Option<Arc<dyn DeviceKey>>, Failure> {
            let provider = Provider::open()?;
            let name = wide(KEY_NAME);
            let mut handle: NCRYPT_KEY_HANDLE = 0;
            // SAFETY: `name` is NUL-terminated and outlives the call; `handle` is a valid out pointer.
            let status = unsafe { NCryptOpenKey(provider.0, &mut handle, name.as_ptr(), 0, NCRYPT_SILENT_FLAG) };
            if status == NTE_BAD_KEYSET {
                return Ok(None);
            }
            check(status, "open device key")?;
            let point = export_point(handle)?;
            Ok(Some(Arc::new(CngKey { handle: Mutex::new(handle), point })))
        }

        fn create(&self) -> Result<Arc<dyn DeviceKey>, Failure> {
            let provider = Provider::open()?;
            let name = wide(KEY_NAME);
            let mut handle: NCRYPT_KEY_HANDLE = 0;
            // SAFETY: strings are NUL-terminated or static; `handle` is a valid out pointer.
            check(unsafe { NCryptCreatePersistedKey(provider.0, &mut handle, BCRYPT_ECDSA_P256_ALGORITHM, name.as_ptr(), 0, 0) }, "create device key")?;
            // SAFETY: `handle` is a new unfinalized key.
            check(unsafe { NCryptFinalizeKey(handle, NCRYPT_SILENT_FLAG) }, "finalize device key")?;
            let point = export_point(handle)?;
            Ok(Arc::new(CngKey { handle: Mutex::new(handle), point }))
        }

        fn delete(&self) -> Result<(), Failure> {
            let provider = Provider::open()?;
            let name = wide(KEY_NAME);
            let mut handle: NCRYPT_KEY_HANDLE = 0;
            // SAFETY: as in `open`.
            let status = unsafe { NCryptOpenKey(provider.0, &mut handle, name.as_ptr(), 0, NCRYPT_SILENT_FLAG) };
            if status == NTE_BAD_KEYSET {
                return Ok(());
            }
            check(status, "open device key")?;
            // SAFETY: `handle` is valid; NCryptDeleteKey also frees it.
            check(unsafe { NCryptDeleteKey(handle, 0) }, "delete device key")
        }

        fn backend(&self) -> &'static str {
            "Windows CNG"
        }
    }
}
