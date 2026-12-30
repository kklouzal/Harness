//! The machine trust store behind one interface (spec 2.3). Adding a platform adds an implementation.
//!
//! **Marks.** Every root this helper adds carries a mark that only machine rights can set, and removal
//! takes a root out of the store only when it carries one: a ledger entry alone can never remove a
//! certificate this helper did not install. On Windows the mark is a private property of the
//! certificate in LocalMachine ROOT; on Linux it is the file name, `harness-companion-<sha256>.crt` in
//! root's CA directory, which every release wrote. Windows roots an earlier release installed carry no
//! mark: [`MachineStore::predates_marking`] and [`MachineStore::adopt`] let the first marking helper
//! give them one (`apply::adopt_earlier_roots`), so they stay removable through the ledger as before.

/// What removing one ledger entry did to the store.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Removal {
    Removed,
    /// Not in the store: someone else removed it already.
    Absent,
    /// In the store without this helper's mark, so this helper did not install it, and it stays.
    Unmarked,
}

pub trait MachineStore {
    fn contains(&self, der: &[u8]) -> Result<bool, String>;
    /// Adds one exact certificate with this helper's mark; returns the entry name recorded for removal.
    fn add(&mut self, der: &[u8], fingerprint: &str) -> Result<String, String>;
    /// Removes the exact entry recorded earlier, only when it carries this helper's mark.
    fn remove(&mut self, der: &[u8], entry: &str) -> Result<Removal, String>;
    /// Whether roots an earlier release installed may still lack the mark: on Windows, while no
    /// certificate in the store carries one; never on Linux.
    fn predates_marking(&self) -> Result<bool, String>;
    /// Marks `der`, when it is in the store with no mark, as a root an earlier release installed.
    fn adopt(&mut self, der: &[u8]) -> Result<(), String>;
    /// Makes queued changes effective and sets machine-wide browser policy to exactly `roots`.
    /// Returns (policy files owned, foreign files that also set the policy).
    fn commit(&mut self, roots: &[Vec<u8>]) -> Result<(Vec<String>, Vec<String>), String>;
}

#[cfg(unix)]
pub use linux::{ARCH, DEBIAN, Layout, SystemStore};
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

    /// Where a family of systems keeps root's own CA files, and what applies them.
    #[derive(Debug, PartialEq, Eq)]
    pub struct Layout {
        pub ca_dir: &'static str,
        /// Every trusted server root as PEM, written by the tool.
        pub bundle: &'static str,
        pub update_tool: &'static str,
        /// What the tool needs after a removal.
        removal_argument: Option<&'static str>,
        /// Machine-wide browser policy. Selected on Dev-01 with Chrome 156: a `CACertificates` policy
        /// makes Chrome trust the root with no manual step. Arch's own `chromium` reads its own folder.
        pub policy_dirs: &'static [&'static str],
        /// What the scheduled helper may write besides its own data (`apply::service_unit`).
        pub writable: &'static str,
    }

    /// Debian and Ubuntu. Without `--fresh` their tool leaves dangling links in /etc/ssl/certs. The writable paths are
    /// what it needs on Ubuntu 26.04, from an strace run.
    pub const DEBIAN: Layout = Layout {
        ca_dir: "/usr/local/share/ca-certificates",
        bundle: "/etc/ssl/certs/ca-certificates.crt",
        update_tool: "/usr/sbin/update-ca-certificates",
        removal_argument: Some("--fresh"),
        policy_dirs: &["/etc/opt/chrome/policies/managed"],
        writable: "/usr/local/share/ca-certificates /etc/ssl/certs -/etc/ca-certificates -/etc/opt/chrome/policies/managed -/var/lib/ca-certificates-java",
    };

    /// Arch Linux and what derives from it: p11-kit's `trust` behind `update-ca-trust`, which rewrites everything each time.
    pub const ARCH: Layout = Layout {
        ca_dir: "/etc/ca-certificates/trust-source/anchors",
        bundle: "/etc/ca-certificates/extracted/tls-ca-bundle.pem",
        update_tool: "/usr/bin/update-ca-trust",
        removal_argument: None,
        policy_dirs: &["/etc/opt/chrome/policies/managed", "/etc/chromium/policies/managed"],
        writable: "/etc/ca-certificates /etc/ssl/certs -/etc/opt/chrome/policies/managed -/etc/chromium/policies/managed",
    };

    impl Layout {
        /// This machine's layout: the one whose tool and CA folder's parent exist, never the distribution's name. Other
        /// systems have an `update-ca-trust` that reads another folder, so the tool alone does not decide.
        pub fn detect() -> Result<&'static Self, String> {
            Self::detect_in(Path::new("/"))
        }

        /// The same below another root directory, for tests.
        pub fn detect_in(root: &Path) -> Result<&'static Self, String> {
            let below = |path: &str| root.join(path.trim_start_matches('/'));
            [&DEBIAN, &ARCH]
                .into_iter()
                .find(|layout| below(layout.update_tool).is_file() && below(layout.ca_dir).parent().is_some_and(Path::is_dir))
                .ok_or_else(|| format!("This system has neither {} (Ubuntu, Debian) nor {} (Arch Linux), so its trusted roots cannot be changed.", DEBIAN.update_tool, ARCH.update_tool))
        }
    }

    const POLICY_FILE: &str = "harness-companion.json";

    pub struct SystemStore {
        ca_dir: PathBuf,
        bundle: PathBuf,
        policy_dirs: Vec<PathBuf>,
        /// The tool and its argument after a removal.
        update_tool: Option<(PathBuf, Option<&'static str>)>,
        /// Why nothing can be added: this system has no layout known here.
        unsupported: Option<String>,
        dirty: bool,
        removed: bool,
    }

    impl SystemStore {
        pub fn new() -> Self {
            let (layout, unsupported) = match Layout::detect() {
                Ok(layout) => (layout, None),
                Err(reason) => (&DEBIAN, Some(reason)),
            };
            Self {
                ca_dir: layout.ca_dir.into(),
                bundle: layout.bundle.into(),
                policy_dirs: layout.policy_dirs.iter().map(PathBuf::from).collect(),
                update_tool: Some((layout.update_tool.into(), layout.removal_argument)),
                unsupported,
                dirty: false,
                removed: false,
            }
        }

        /// A store rooted in test directories, with no update tool.
        pub fn at(ca_dir: &Path, bundle: &Path, policy_dirs: &[&Path]) -> Self {
            Self {
                ca_dir: ca_dir.into(),
                bundle: bundle.into(),
                policy_dirs: policy_dirs.iter().map(PathBuf::from).collect(),
                update_tool: None,
                unsupported: None,
                dirty: false,
                removed: false,
            }
        }

        /// The file name is the mark: only machine rights write in this directory, and only this helper
        /// writes these names.
        fn entry_path(&self, der: &[u8]) -> PathBuf {
            self.ca_dir.join(format!("harness-companion-{}.crt", &crate::sha256_hex(der)[..32]))
        }

        fn run_update_tool(&self) -> Result<(), String> {
            let Some((tool, removal_argument)) = &self.update_tool else { return Ok(()) };
            // Absolute path, clean environment, no shell of our own (spec 10.3).
            let mut command = std::process::Command::new(tool);
            if self.removed {
                command.args(removal_argument);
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

        fn add(&mut self, der: &[u8], _fingerprint: &str) -> Result<String, String> {
            if let Some(reason) = &self.unsupported {
                return Err(reason.clone());
            }
            std::fs::create_dir_all(&self.ca_dir).map_err(|e| format!("{}: {e}", self.ca_dir.display()))?;
            let path = self.entry_path(der);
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

        fn remove(&mut self, der: &[u8], entry: &str) -> Result<Removal, String> {
            // Only the exact file `add` writes for this certificate: a ledger value cannot point elsewhere,
            // nor at another root's file.
            // An entry with no recorded name (a pending add that crashed before recording it) is that
            // same exact file: nothing else can be named, so it is not refused.
            let path = self.entry_path(der);
            if !entry.is_empty() && Path::new(entry) != path {
                return Err(format!("refusing to remove unowned entry {entry}"));
            }
            let removal = match std::fs::remove_file(&path) {
                Ok(()) => Removal::Removed,
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => Removal::Absent,
                Err(e) => return Err(format!("{}: {e}", path.display())),
            };
            self.dirty = true;
            self.removed = true;
            Ok(removal)
        }

        /// Every release named its files so, in root's own directory: no root here predates the mark.
        fn predates_marking(&self) -> Result<bool, String> {
            Ok(false)
        }

        fn adopt(&mut self, _der: &[u8]) -> Result<(), String> {
            Ok(())
        }

        fn commit(&mut self, roots: &[Vec<u8>]) -> Result<(Vec<String>, Vec<String>), String> {
            if self.dirty {
                self.run_update_tool()?;
                self.dirty = false;
                self.removed = false;
            }
            let encoded: Vec<String> = roots.iter().map(|d| base64::engine::general_purpose::STANDARD.encode(d)).collect();
            let body = serde_json::json!({ "CACertificates": encoded }).to_string();
            let (mut owned, mut conflicts) = (Vec::new(), Vec::new());
            for dir in &self.policy_dirs {
                let path = dir.join(POLICY_FILE);
                conflicts.extend(foreign_policy_files(dir, POLICY_FILE, "CACertificates"));
                if roots.is_empty() {
                    match std::fs::remove_file(&path) {
                        Ok(()) => {}
                        Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                        Err(e) => return Err(format!("{}: {e}", path.display())),
                    }
                    continue;
                }
                std::fs::create_dir_all(dir).map_err(|e| format!("{}: {e}", dir.display()))?;
                crate::write_atomic(&path, body.as_bytes(), 0o644).map_err(|e| format!("{}: {e}", path.display()))?;
                owned.push(path.display().to_string());
            }
            Ok((owned, conflicts))
        }
    }
}

#[cfg(windows)]
mod windows {
    use super::*;
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{CRYPT_E_EXISTS, CRYPT_E_NOT_FOUND, ERROR_MORE_DATA, ERROR_NO_MORE_FILES};
    use windows_sys::Win32::Security::Cryptography::{
        CERT_CONTEXT, CERT_FIND_EXISTING, CERT_FIRST_USER_PROP_ID, CERT_STORE_ADD_NEW, CERT_STORE_PROV_SYSTEM_W, CERT_STORE_READONLY_FLAG, CERT_SYSTEM_STORE_LOCAL_MACHINE,
        CRYPT_INTEGER_BLOB, CertAddCertificateContextToStore, CertCloseStore, CertCreateCertificateContext, CertDeleteCertificateFromStore, CertEnumCertificatesInStore,
        CertFindCertificateInStore, CertFreeCertificateContext, CertGetCertificateContextProperty, CertOpenStore, CertSetCertificateContextProperty, HCERTSTORE,
        PKCS_7_ASN_ENCODING, X509_ASN_ENCODING,
    };

    const ENCODING: u32 = X509_ASN_ENCODING | PKCS_7_ASN_ENCODING;

    /// This helper's mark: a private extended property (the user-defined range) that only this helper
    /// sets. Properties of a LocalMachine ROOT certificate are stored with it, under the machine's
    /// registry, which only SYSTEM and Administrators may change.
    const MARK_PROPERTY: u32 = CERT_FIRST_USER_PROP_ID + 0x4843;
    /// The certificate was added by this helper.
    const MARK_INSTALLED: &[u8] = b"Harness Companion trust helper: installed";
    /// An earlier release's helper added it, before marks existed (`apply::adopt_earlier_roots`).
    const MARK_ADOPTED: &[u8] = b"Harness Companion trust helper: installed by an earlier release";

    /// What a certificate holds under the mark property.
    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    enum Mark {
        /// No value: nothing has set the property.
        None,
        Installed,
        Adopted,
        /// Another program's value under the same property ID: never ours, never overwritten.
        Other,
    }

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

        /// The store's copy of exactly this certificate. Only `CRYPT_E_NOT_FOUND` means absent: any other
        /// failure is an error, so a failed lookup never lets `remove` drop a ledger entry whose root is
        /// still installed, `adopt` skip a root, or `contains` report one missing.
        fn find(&self, store: &StoreHandle, der: &[u8]) -> Result<Option<Context>, String> {
            let wanted = Context::create(der)?;
            // SAFETY: the store and the context are valid; CERT_FIND_EXISTING compares exact certificates.
            let found = unsafe { CertFindCertificateInStore(store.0, ENCODING, 0, CERT_FIND_EXISTING, wanted.0.cast(), std::ptr::null()) };
            if !found.is_null() {
                return Ok(Some(Context(found)));
            }
            let error = std::io::Error::last_os_error();
            match error.raw_os_error() {
                Some(code) if code == CRYPT_E_NOT_FOUND => Ok(None),
                _ => Err(format!("find in machine root store: {error}")),
            }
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

    /// One certificate context, freed once.
    struct Context(*const CERT_CONTEXT);

    impl Context {
        /// A context of `der` in memory, in no store.
        fn create(der: &[u8]) -> Result<Self, String> {
            // SAFETY: `der` is valid for the call; the context is freed on drop.
            let context = unsafe { CertCreateCertificateContext(ENCODING, der.as_ptr(), der.len() as u32) };
            if context.is_null() {
                return Err(format!("certificate: {}", std::io::Error::last_os_error()));
            }
            Ok(Self(context))
        }

        fn set_mark(&self, value: &[u8]) -> Result<(), String> {
            let blob = CRYPT_INTEGER_BLOB { cbData: value.len() as u32, pbData: value.as_ptr().cast_mut() };
            // SAFETY: the context is valid and the blob points at `value` for the call, which copies it.
            // The property persists with a store's certificate.
            if unsafe { CertSetCertificateContextProperty(self.0, MARK_PROPERTY, 0, (&raw const blob).cast()) } == 0 {
                return Err(format!("mark the certificate: {}", std::io::Error::last_os_error()));
            }
            Ok(())
        }

        /// What the certificate holds under the mark property. Only an absent property reads as
        /// `Mark::None`: a value too long to be ours is another program's, and any other failure is an
        /// error, so neither lets adoption write over a value or read a marked store as unmarked.
        fn mark(&self) -> Result<Mark, String> {
            // Room for either value of this helper's.
            let mut value = [0u8; 128];
            let mut length = value.len() as u32;
            // SAFETY: the context is valid, and `length` tells the call how much of `value` it may write.
            if unsafe { CertGetCertificateContextProperty(self.0, MARK_PROPERTY, value.as_mut_ptr().cast(), &mut length) } != 0 {
                return Ok(match &value[..length as usize] {
                    MARK_INSTALLED => Mark::Installed,
                    MARK_ADOPTED => Mark::Adopted,
                    _ => Mark::Other,
                });
            }
            let error = std::io::Error::last_os_error();
            match error.raw_os_error() {
                Some(code) if code == CRYPT_E_NOT_FOUND => Ok(Mark::None),
                // Longer than the buffer, so longer than any value this helper writes.
                Some(code) if code == ERROR_MORE_DATA as i32 => Ok(Mark::Other),
                _ => Err(format!("read the certificate's mark: {error}")),
            }
        }

        /// Whether this helper, or an earlier release's (adopted), installed the certificate.
        fn is_marked(&self) -> Result<bool, String> {
            Ok(matches!(self.mark()?, Mark::Installed | Mark::Adopted))
        }
    }

    impl Drop for Context {
        fn drop(&mut self) {
            // SAFETY: the context came from a Cert* call that returns an owned context, and is freed once.
            unsafe { CertFreeCertificateContext(self.0) };
        }
    }

    impl MachineStore for SystemStore {
        fn contains(&self, der: &[u8]) -> Result<bool, String> {
            let store = self.open(true)?;
            Ok(self.find(&store, der)?.is_some())
        }

        fn add(&mut self, der: &[u8], fingerprint: &str) -> Result<String, String> {
            let store = self.open(false)?;
            // Marked before it is added: the store copies the context with its properties, so the
            // certificate is never there unmarked, even after a crash.
            let context = Context::create(der)?;
            context.set_mark(MARK_INSTALLED)?;
            // SAFETY: the store and the context are valid; no store context is returned.
            if unsafe { CertAddCertificateContextToStore(store.0, context.0, CERT_STORE_ADD_NEW, std::ptr::null_mut()) } == 0 {
                let error = std::io::Error::last_os_error();
                // Already present, which is the wanted state. Something else added it since this helper
                // looked, so it keeps no mark of this helper's.
                if error.raw_os_error() != Some(CRYPT_E_EXISTS) {
                    return Err(format!("add to machine root store: {error}"));
                }
            }
            Ok(format!("LocalMachine\\ROOT\\{fingerprint}"))
        }

        fn remove(&mut self, der: &[u8], _entry: &str) -> Result<Removal, String> {
            let store = self.open(false)?;
            let Some(context) = self.find(&store, der)? else { return Ok(Removal::Absent) };
            if !context.is_marked()? {
                return Ok(Removal::Unmarked);
            }
            let raw = context.0;
            std::mem::forget(context);
            // SAFETY: CertDeleteCertificateFromStore consumes the context, even on failure.
            if unsafe { CertDeleteCertificateFromStore(raw) } == 0 {
                return Err(format!("remove from machine root store: {}", std::io::Error::last_os_error()));
            }
            Ok(Removal::Removed)
        }

        fn predates_marking(&self) -> Result<bool, String> {
            let store = self.open(true)?;
            let mut previous: *const CERT_CONTEXT = std::ptr::null();
            loop {
                // SAFETY: the store is open; the call frees `previous`, which is not used again.
                let next = unsafe { CertEnumCertificatesInStore(store.0, previous) };
                if next.is_null() {
                    let error = std::io::Error::last_os_error();
                    // The end of the store. Any other failure must not read as "no mark here", which
                    // would let the next step adopt what the ledger lists.
                    return match error.raw_os_error() {
                        Some(code) if code == CRYPT_E_NOT_FOUND || code == ERROR_NO_MORE_FILES as i32 => Ok(true),
                        _ => Err(format!("read machine root store: {error}")),
                    };
                }
                let context = Context(next);
                // An error ends the enumeration and frees `next` with the context.
                if context.is_marked()? {
                    return Ok(false);
                }
                previous = context.0;
                std::mem::forget(context);
            }
        }

        fn adopt(&mut self, der: &[u8]) -> Result<(), String> {
            let store = self.open(false)?;
            let Some(context) = self.find(&store, der)? else { return Ok(()) };
            // Never over another program's value under the same property.
            if context.mark()? == Mark::None {
                context.set_mark(MARK_ADOPTED)?;
            }
            Ok(())
        }

        fn commit(&mut self, _roots: &[Vec<u8>]) -> Result<(Vec<String>, Vec<String>), String> {
            Ok((Vec::new(), Vec::new()))
        }
    }

    /// These change LocalMachine ROOT, so they run only when asked for, elevated, on a test machine:
    /// `--ignored --test-threads=1`. Each removes its certificates again, whatever the outcome.
    #[cfg(test)]
    mod tests {
        use super::*;
        use windows_sys::Win32::Security::Cryptography::CertAddEncodedCertificateToStore;

        fn throwaway(name: &str) -> Vec<u8> {
            let key = rcgen::KeyPair::generate_for(&rcgen::PKCS_ECDSA_P256_SHA256).unwrap();
            let mut params = rcgen::CertificateParams::default();
            let mut dn = rcgen::DistinguishedName::new();
            dn.push(rcgen::DnType::CommonName, format!("Harness trust helper test: {name} {}", crate::now_unix()));
            params.distinguished_name = dn;
            params.is_ca = rcgen::IsCa::Ca(rcgen::BasicConstraints::Unconstrained);
            params.self_signed(&key).unwrap().der().to_vec()
        }

        /// Removes the certificates from the store when dropped, marked or not.
        struct Cleanup(Vec<Vec<u8>>);
        impl Drop for Cleanup {
            fn drop(&mut self) {
                let store = SystemStore::new();
                let handle = store.open(false).unwrap();
                for der in &self.0 {
                    if let Ok(Some(context)) = store.find(&handle, der) {
                        let raw = context.0;
                        std::mem::forget(context);
                        // SAFETY: the call consumes the context.
                        unsafe { CertDeleteCertificateFromStore(raw) };
                    }
                }
            }
        }

        /// What another program does: adds the certificate with no properties.
        fn add_unmarked(der: &[u8]) {
            let store = SystemStore::new().open(false).unwrap();
            // SAFETY: the store is open and `der` is valid for the call.
            assert_ne!(unsafe { CertAddEncodedCertificateToStore(store.0, ENCODING, der.as_ptr(), der.len() as u32, CERT_STORE_ADD_NEW, std::ptr::null_mut()) }, 0);
        }

        /// The mark as a separate open of the store reads it back.
        fn mark_in_store(der: &[u8]) -> Mark {
            let store = SystemStore::new();
            let handle = store.open(true).unwrap();
            store.find(&handle, der).unwrap().expect("not in the store").mark().unwrap()
        }

        /// The exact value under the mark property, of any length, as a separate open of the store reads it.
        fn value_in_store(der: &[u8]) -> Vec<u8> {
            let store = SystemStore::new();
            let handle = store.open(true).unwrap();
            let context = store.find(&handle, der).unwrap().expect("not in the store");
            let mut value = vec![0u8; 4096];
            let mut length = value.len() as u32;
            // SAFETY: the context is valid, and `length` tells the call how much of `value` it may write.
            assert_ne!(unsafe { CertGetCertificateContextProperty(context.0, MARK_PROPERTY, value.as_mut_ptr().cast(), &mut length) }, 0, "no value");
            value.truncate(length as usize);
            value
        }

        #[test]
        #[ignore = "changes LocalMachine ROOT: run elevated on a test machine"]
        fn the_machine_store_marks_what_it_adds_and_removes_only_marked_roots() {
            let mine = throwaway("mine");
            let foreign = throwaway("foreign");
            let other_mark = throwaway("other mark");
            let long_mark = throwaway("long other mark");
            let _cleanup = Cleanup(vec![mine.clone(), foreign.clone(), other_mark.clone(), long_mark.clone()]);
            let mut store = SystemStore::new();

            store.add(&mine, &crate::sha256_hex(&mine)).unwrap();
            assert_eq!(mark_in_store(&mine), Mark::Installed, "added without the mark");
            assert!(!store.predates_marking().unwrap());

            // Another program's root, and two carrying another value under the same property: a short
            // one, and one longer than any value of this helper's.
            let long_value = [b'x'; 200];
            add_unmarked(&foreign);
            add_unmarked(&other_mark);
            add_unmarked(&long_mark);
            {
                let handle = store.open(false).unwrap();
                store.find(&handle, &other_mark).unwrap().unwrap().set_mark(b"another program").unwrap();
                store.find(&handle, &long_mark).unwrap().unwrap().set_mark(&long_value).unwrap();
            }
            assert_eq!(mark_in_store(&long_mark), Mark::Other);
            for root in [&foreign, &other_mark, &long_mark] {
                assert_eq!(store.remove(root, "").unwrap(), Removal::Unmarked);
                assert!(store.contains(root).unwrap(), "an unmarked root was removed");
            }
            // Adding what is already there leaves it as it was.
            store.add(&foreign, &crate::sha256_hex(&foreign)).unwrap();
            assert_eq!(mark_in_store(&foreign), Mark::None);

            assert_eq!(store.remove(&mine, "").unwrap(), Removal::Removed);
            assert!(!store.contains(&mine).unwrap());
            assert_eq!(store.remove(&mine, "").unwrap(), Removal::Absent);

            // An earlier release's root, adopted: removable through the ledger again; another mark is kept.
            for root in [&foreign, &other_mark, &long_mark] {
                store.adopt(root).unwrap();
            }
            assert_eq!(mark_in_store(&foreign), Mark::Adopted);
            assert_eq!(value_in_store(&other_mark), b"another program");
            assert_eq!(value_in_store(&long_mark), long_value, "adoption wrote over another program's long value");
            assert_eq!(store.remove(&foreign, "").unwrap(), Removal::Removed);
            assert!(!store.contains(&foreign).unwrap());
        }

        // Run alone on a machine where this helper has marked nothing yet.
        #[test]
        #[ignore = "changes LocalMachine ROOT: run elevated on a test machine"]
        fn a_store_without_marks_predates_marking_until_one_is_set() {
            let earlier = throwaway("earlier release");
            let _cleanup = Cleanup(vec![earlier.clone()]);
            let mut store = SystemStore::new();
            assert!(store.predates_marking().unwrap(), "this machine already holds a mark");
            add_unmarked(&earlier);
            assert!(store.predates_marking().unwrap());
            store.adopt(&earlier).unwrap();
            assert!(!store.predates_marking().unwrap());
        }
    }
}
