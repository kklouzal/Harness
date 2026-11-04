//! The machine trust store behind one interface (spec 2.3). Adding a platform adds an implementation.

pub trait MachineStore {
    fn contains(&self, der: &[u8]) -> Result<bool, String>;
    /// Adds one exact certificate; returns the entry name recorded for removal.
    fn add(&mut self, der: &[u8], fingerprint: &str) -> Result<String, String>;
    /// Removes the exact entry recorded earlier.
    fn remove(&mut self, der: &[u8], fingerprint: &str, entry: &str) -> Result<(), String>;
    /// Makes queued changes effective and sets machine-wide browser policy to exactly `roots`.
    /// Returns (policy files owned, foreign files that also set the policy).
    fn commit(&mut self, roots: &[Vec<u8>]) -> Result<(Vec<String>, Vec<String>), String>;
}

#[cfg(unix)]
pub use linux::SystemStore;
#[cfg(windows)]
pub use windows::SystemStore;

/// Files of a directory other than `own` that define `policy`; never edited, only reported.
#[cfg(unix)]
pub(crate) fn foreign_policy_files(dir: &std::path::Path, own: &str, policy: &str) -> Vec<String> {
    let mut found = Vec::new();
    let Ok(reader) = std::fs::read_dir(dir) else { return found };
    for entry in reader.take(256).flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        if name == own || !name.ends_with(".json") {
            continue;
        }
        if let Ok(meta) = entry.metadata()
            && meta.is_file()
            && meta.len() <= 1024 * 1024
            && let Ok(bytes) = std::fs::read(entry.path())
            && let Ok(value) = serde_json::from_slice::<serde_json::Value>(&bytes)
            && value.get(policy).is_some()
        {
            found.push(entry.path().display().to_string());
        }
    }
    found.sort();
    found
}

#[cfg(unix)]
mod linux {
    use super::*;
    use base64::Engine;
    use std::path::{Path, PathBuf};

    const CA_DIR: &str = "/usr/local/share/ca-certificates";
    const CA_BUNDLE: &str = "/etc/ssl/certs/ca-certificates.crt";
    const UPDATE_TOOL: &str = "/usr/sbin/update-ca-certificates";
    /// Selected on Dev-01 with Chrome 156 (review/companion-20261102/core-notes.md): a machine-wide
    /// `CACertificates` policy makes Chrome trust the root with no manual step.
    const CHROME_POLICY_DIR: &str = "/etc/opt/chrome/policies/managed";
    const POLICY_FILE: &str = "harness-companion.json";

    pub struct SystemStore {
        ca_dir: PathBuf,
        bundle: PathBuf,
        policy_dir: PathBuf,
        update_tool: Option<PathBuf>,
        dirty: bool,
        /// A removal needs `--fresh`; without it the tool leaves dangling links in /etc/ssl/certs.
        removed: bool,
    }

    impl SystemStore {
        pub fn new() -> Self {
            Self {
                ca_dir: CA_DIR.into(),
                bundle: CA_BUNDLE.into(),
                policy_dir: CHROME_POLICY_DIR.into(),
                update_tool: Some(UPDATE_TOOL.into()),
                dirty: false,
                removed: false,
            }
        }

        /// A store rooted in test directories, with no update tool.
        pub fn at(ca_dir: &Path, bundle: &Path, policy_dir: &Path) -> Self {
            Self { ca_dir: ca_dir.into(), bundle: bundle.into(), policy_dir: policy_dir.into(), update_tool: None, dirty: false, removed: false }
        }

        fn run_update_tool(&self) -> Result<(), String> {
            let Some(tool) = &self.update_tool else { return Ok(()) };
            // Absolute path, clean environment, no shell of our own (spec 10.3).
            let mut command = std::process::Command::new(tool);
            if self.removed {
                command.arg("--fresh");
            }
            let output = command
                .env_clear()
                .env("PATH", "/usr/sbin:/usr/bin:/sbin:/bin")
                .env("LC_ALL", "C")
                .current_dir("/")
                .stdin(std::process::Stdio::null())
                .output()
                .map_err(|e| format!("{}: {e}", tool.display()))?;
            if !output.status.success() {
                return Err(format!("{} failed: {}", tool.display(), String::from_utf8_lossy(&output.stderr).chars().take(400).collect::<String>()));
            }
            Ok(())
        }
    }

    impl Default for SystemStore {
        fn default() -> Self {
            Self::new()
        }
    }

    impl MachineStore for SystemStore {
        fn contains(&self, der: &[u8]) -> Result<bool, String> {
            let text = match std::fs::read(&self.bundle) {
                Ok(t) => t,
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(false),
                Err(e) => return Err(format!("{}: {e}", self.bundle.display())),
            };
            let mut rest: &[u8] = &text;
            while let Ok((after, block)) = x509_parser::pem::parse_x509_pem(rest) {
                if block.contents == der {
                    return Ok(true);
                }
                rest = after;
            }
            Ok(false)
        }

        fn add(&mut self, der: &[u8], fingerprint: &str) -> Result<String, String> {
            std::fs::create_dir_all(&self.ca_dir).map_err(|e| format!("{}: {e}", self.ca_dir.display()))?;
            let path = self.ca_dir.join(format!("harness-companion-{}.crt", &fingerprint[..32.min(fingerprint.len())]));
            let b64 = base64::engine::general_purpose::STANDARD.encode(der);
            let mut pem = String::from("-----BEGIN CERTIFICATE-----\n");
            for line in b64.as_bytes().chunks(64) {
                pem.push_str(std::str::from_utf8(line).map_err(|e| e.to_string())?);
                pem.push('\n');
            }
            pem.push_str("-----END CERTIFICATE-----\n");
            crate::write_atomic(&path, pem.as_bytes(), 0o644).map_err(|e| format!("{}: {e}", path.display()))?;
            self.dirty = true;
            Ok(path.display().to_string())
        }

        fn remove(&mut self, _der: &[u8], _fingerprint: &str, entry: &str) -> Result<(), String> {
            let path = Path::new(entry);
            // Only an exact file of ours under the CA directory; a ledger value cannot point elsewhere.
            let name = path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
            if path.parent() != Some(self.ca_dir.as_path()) || !name.starts_with("harness-companion-") {
                return Err(format!("refusing to remove unowned entry {entry}"));
            }
            match std::fs::remove_file(path) {
                Ok(()) => {}
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(e) => return Err(format!("{entry}: {e}")),
            }
            self.dirty = true;
            self.removed = true;
            Ok(())
        }

        fn commit(&mut self, roots: &[Vec<u8>]) -> Result<(Vec<String>, Vec<String>), String> {
            if self.dirty {
                self.run_update_tool()?;
                self.dirty = false;
                self.removed = false;
            }
            let path = self.policy_dir.join(POLICY_FILE);
            let conflicts = foreign_policy_files(&self.policy_dir, POLICY_FILE, "CACertificates");
            if roots.is_empty() {
                match std::fs::remove_file(&path) {
                    Ok(()) => {}
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                    Err(e) => return Err(format!("{}: {e}", path.display())),
                }
                return Ok((Vec::new(), conflicts));
            }
            std::fs::create_dir_all(&self.policy_dir).map_err(|e| format!("{}: {e}", self.policy_dir.display()))?;
            let encoded: Vec<String> = roots.iter().map(|d| base64::engine::general_purpose::STANDARD.encode(d)).collect();
            let body = serde_json::json!({ "CACertificates": encoded });
            crate::write_atomic(&path, body.to_string().as_bytes(), 0o644).map_err(|e| format!("{}: {e}", path.display()))?;
            Ok((vec![path.display().to_string()], conflicts))
        }
    }
}

#[cfg(windows)]
mod windows {
    use super::*;
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Security::Cryptography::{
        CERT_FIND_EXISTING, CERT_STORE_ADD_NEW, CERT_STORE_PROV_SYSTEM_W, CERT_STORE_READONLY_FLAG, CERT_SYSTEM_STORE_LOCAL_MACHINE, CertAddEncodedCertificateToStore,
        CertCloseStore, CertCreateCertificateContext, CertDeleteCertificateFromStore, CertFindCertificateInStore, CertFreeCertificateContext,
        CertOpenStore, HCERTSTORE, PKCS_7_ASN_ENCODING, X509_ASN_ENCODING,
    };

    const ENCODING: u32 = X509_ASN_ENCODING | PKCS_7_ASN_ENCODING;

    /// Local Machine → Trusted Root Certification Authorities (spec 11.2). Edge and Chrome read it,
    /// so no per-browser policy exists on Windows.
    pub struct SystemStore;

    impl SystemStore {
        pub fn new() -> Self {
            Self
        }

        /// `read_only` is what an unelevated process may open; a read needs nothing more.
        fn open(&self, read_only: bool) -> Result<StoreHandle, String> {
            let name: Vec<u16> = std::ffi::OsStr::new("ROOT").encode_wide().chain(Some(0)).collect();
            let flags = CERT_SYSTEM_STORE_LOCAL_MACHINE | if read_only { CERT_STORE_READONLY_FLAG } else { 0 };
            // SAFETY: `name` is NUL-terminated and outlives the call; CERT_STORE_PROV_SYSTEM_W takes a wide name.
            let handle = unsafe { CertOpenStore(CERT_STORE_PROV_SYSTEM_W, 0, 0, flags, name.as_ptr().cast()) };
            if handle.is_null() {
                return Err(format!("open machine root store: {}", std::io::Error::last_os_error()));
            }
            Ok(StoreHandle(handle))
        }

        fn find(&self, store: &StoreHandle, der: &[u8]) -> Result<Option<*const windows_sys::Win32::Security::Cryptography::CERT_CONTEXT>, String> {
            // SAFETY: `der` is valid for the call; the created context is freed before returning.
            let wanted = unsafe { CertCreateCertificateContext(ENCODING, der.as_ptr(), der.len() as u32) };
            if wanted.is_null() {
                return Err(format!("certificate: {}", std::io::Error::last_os_error()));
            }
            // SAFETY: the store and the context are valid; CERT_FIND_EXISTING compares exact certificates.
            let found = unsafe { CertFindCertificateInStore(store.0, ENCODING, 0, CERT_FIND_EXISTING, wanted.cast(), std::ptr::null()) };
            // SAFETY: `wanted` came from CertCreateCertificateContext and is not used afterwards.
            unsafe { CertFreeCertificateContext(wanted) };
            Ok(if found.is_null() { None } else { Some(found) })
        }
    }

    impl Default for SystemStore {
        fn default() -> Self {
            Self::new()
        }
    }

    struct StoreHandle(HCERTSTORE);
    impl Drop for StoreHandle {
        fn drop(&mut self) {
            // SAFETY: the handle came from CertOpenStore and is closed once.
            unsafe { CertCloseStore(self.0, 0) };
        }
    }

    impl MachineStore for SystemStore {
        fn contains(&self, der: &[u8]) -> Result<bool, String> {
            let store = self.open(true)?;
            Ok(match self.find(&store, der)? {
                Some(context) => {
                    // SAFETY: the context came from CertFindCertificateInStore.
                    unsafe { CertFreeCertificateContext(context) };
                    true
                }
                None => false,
            })
        }

        fn add(&mut self, der: &[u8], fingerprint: &str) -> Result<String, String> {
            let store = self.open(false)?;
            // SAFETY: the store is open and `der` is valid for the call.
            let ok = unsafe { CertAddEncodedCertificateToStore(store.0, ENCODING, der.as_ptr(), der.len() as u32, CERT_STORE_ADD_NEW, std::ptr::null_mut()) };
            if ok == 0 {
                let error = std::io::Error::last_os_error();
                // CRYPT_E_EXISTS: already present, which is the wanted state.
                if error.raw_os_error() != Some(0x80092005u32 as i32) {
                    return Err(format!("add to machine root store: {error}"));
                }
            }
            Ok(format!("LocalMachine\\ROOT\\{fingerprint}"))
        }

        fn remove(&mut self, der: &[u8], _fingerprint: &str, _entry: &str) -> Result<(), String> {
            let store = self.open(false)?;
            if let Some(context) = self.find(&store, der)? {
                // SAFETY: CertDeleteCertificateFromStore consumes the context, even on failure.
                if unsafe { CertDeleteCertificateFromStore(context) } == 0 {
                    return Err(format!("remove from machine root store: {}", std::io::Error::last_os_error()));
                }
            }
            Ok(())
        }

        fn commit(&mut self, _roots: &[Vec<u8>]) -> Result<(Vec<String>, Vec<String>), String> {
            Ok((Vec::new(), Vec::new()))
        }
    }
}
