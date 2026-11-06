//! Machine-trust logic shared by the scheduled helper and the elevated trust step (spec 10.3, 11.1).
//!
//! The helper has no network code, takes no paths or certificates from its command line, reads the
//! spool without following links and never writes there. A new root is accepted only with a
//! cross-certificate directly signed by a root already installed on this machine.
pub mod apply;
pub mod cert;
pub mod ledger;
pub mod spool;
pub mod store;
pub mod validate;

use std::path::PathBuf;

/// Machine-wide locations. Only tests construct anything but [`MachinePaths::system`].
#[derive(Debug, Clone)]
pub struct MachinePaths {
    pub ledger: PathBuf,
    pub spool: PathBuf,
    pub helper: PathBuf,
}

#[cfg(windows)]
fn known_folder(id: &windows_sys::core::GUID) -> Option<std::ffi::OsString> {
    use std::os::windows::ffi::OsStringExt;
    let mut found: windows_sys::core::PWSTR = std::ptr::null_mut();
    // SAFETY: `id` is a valid GUID and `found` receives a NUL-terminated string this function frees.
    unsafe {
        let status = windows_sys::Win32::UI::Shell::SHGetKnownFolderPath(id, 0, std::ptr::null_mut(), &mut found);
        let path = (status == 0 && !found.is_null()).then(|| {
            let length = (0..).take_while(|&i| *found.add(i) != 0).count();
            std::ffi::OsString::from_wide(std::slice::from_raw_parts(found, length))
        });
        windows_sys::Win32::System::Com::CoTaskMemFree(found.cast());
        path
    }
}

impl MachinePaths {
    #[cfg(unix)]
    pub fn system() -> Self {
        Self {
            ledger: "/var/lib/harness-companion/trust-ledger.json".into(),
            spool: "/var/spool/harness-companion".into(),
            helper: "/usr/local/lib/harness-companion/trust-helper".into(),
        }
    }

    #[cfg(windows)]
    pub fn system() -> Self {
        // Known folders, from the machine's registry through the API. Never the environment: an
        // elevated process inherits one that the user's own HKCU\Environment can set.
        let program_data = known_folder(&windows_sys::Win32::UI::Shell::FOLDERID_ProgramData).unwrap_or_else(|| r"C:\ProgramData".into());
        let program_files = known_folder(&windows_sys::Win32::UI::Shell::FOLDERID_ProgramFilesX64).unwrap_or_else(|| r"C:\Program Files".into());
        let data = PathBuf::from(program_data).join("Harness Companion");
        Self {
            ledger: data.join("trust-ledger.json"),
            spool: data.join("spool"),
            helper: PathBuf::from(program_files).join("Harness Companion").join("trust-helper.exe"),
        }
    }
}

pub fn now_unix() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

/// SHA-256 as lowercase hex.
pub fn sha256_hex(bytes: &[u8]) -> String {
    hex(ring::digest::digest(&ring::digest::SHA256, bytes).as_ref())
}

pub fn hex(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 2);
    for b in bytes {
        out.push_str(&format!("{b:02x}"));
    }
    out
}

/// Atomic owner-readable replacement within one directory: temp, sync, rename, sync directory.
pub fn write_atomic(path: &std::path::Path, bytes: &[u8], mode: u32) -> std::io::Result<()> {
    write_atomic_with(path, bytes, |temp| {
        let mut options = std::fs::OpenOptions::new();
        options.write(true).create(true).truncate(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(mode).custom_flags(libc::O_NOFOLLOW);
        }
        #[cfg(not(unix))]
        let _ = mode;
        let file = options.open(temp)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            file.set_permissions(std::fs::Permissions::from_mode(mode))?;
        }
        Ok(file)
    })
}

/// [`write_atomic`] with the temporary file opened by `open`.
pub(crate) fn write_atomic_with(path: &std::path::Path, bytes: &[u8], open: impl FnOnce(&std::path::Path) -> std::io::Result<std::fs::File>) -> std::io::Result<()> {
    use std::io::Write;
    let parent = path.parent().ok_or_else(|| std::io::Error::other("path has no parent"))?;
    let name = path.file_name().ok_or_else(|| std::io::Error::other("path has no file name"))?.to_string_lossy();
    let temp = parent.join(format!(".{name}.tmp{}", std::process::id()));
    let result = (|| {
        let mut file = open(&temp)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        std::fs::rename(&temp, path)?;
        #[cfg(unix)]
        std::fs::File::open(parent)?.sync_all()?;
        Ok(())
    })();
    if result.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    result
}
