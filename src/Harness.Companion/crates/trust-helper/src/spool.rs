//! Reading the user-writable spool with machine rights (spec 10.3): at most TRUST_SPOOL_FILES files,
//! newest first, each opened without following links, a regular file of bounded size, read into
//! memory and closed. Nothing here writes or deletes in that directory.
use harness_companion_protocol::{TRUST_DOC_BYTES, TRUST_SPOOL_FILES};
use std::path::Path;

/// Directory entries examined before picking the newest. Bounds the work a user can cause.
const MAX_SCAN: usize = 4096;

#[derive(Debug)]
pub struct SpoolFile {
    pub name: String,
    pub bytes: Vec<u8>,
}

#[derive(Debug, Default)]
pub struct SpoolScan {
    pub files: Vec<SpoolFile>,
    /// (name, reason) for files refused without being parsed.
    pub refused: Vec<(String, String)>,
}

pub fn read_spool(dir: &Path) -> Result<SpoolScan, String> {
    platform::check_directory(dir)?;
    let mut entries = Vec::new();
    let reader = match std::fs::read_dir(dir) {
        Ok(r) => r,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(SpoolScan::default()),
        Err(e) => return Err(format!("spool: {e}")),
    };
    for entry in reader.take(MAX_SCAN) {
        let entry = entry.map_err(|e| format!("spool: {e}"))?;
        // Metadata of the entry itself, not a link target. Age is only an ordering hint.
        let modified = entry.metadata().and_then(|m| m.modified()).ok();
        entries.push((modified, entry.file_name().to_string_lossy().into_owned()));
    }
    entries.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| a.1.cmp(&b.1)));
    entries.truncate(TRUST_SPOOL_FILES as usize);

    let mut scan = SpoolScan::default();
    for (_, name) in entries {
        match platform::read_no_follow(dir, &name, TRUST_DOC_BYTES as u64) {
            Ok(bytes) => scan.files.push(SpoolFile { name, bytes }),
            Err(reason) => scan.refused.push((name, reason)),
        }
    }
    Ok(scan)
}

#[cfg(unix)]
mod platform {
    use std::io::Read;
    use std::os::fd::{AsRawFd, FromRawFd, OwnedFd};
    use std::os::unix::ffi::OsStrExt;
    use std::os::unix::fs::MetadataExt;
    use std::path::Path;

    pub fn check_directory(dir: &Path) -> Result<(), String> {
        let metadata = match std::fs::symlink_metadata(dir) {
            Ok(m) => m,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(e) => return Err(format!("spool: {e}")),
        };
        if !metadata.is_dir() {
            return Err("spool is not a directory".into());
        }
        // SAFETY: geteuid has no preconditions.
        if metadata.uid() != unsafe { libc::geteuid() } {
            return Err("spool is not owned by this user".into());
        }
        Ok(())
    }

    pub fn read_no_follow(dir: &Path, name: &str, limit: u64) -> Result<Vec<u8>, String> {
        let dir_c = std::ffi::CString::new(dir.as_os_str().as_bytes()).map_err(|_| "spool path has a NUL")?;
        let name_c = std::ffi::CString::new(name.as_bytes()).map_err(|_| "file name has a NUL")?;
        if name.contains('/') {
            return Err("file name has a separator".into());
        }
        // SAFETY: both strings are NUL-terminated and outlive the calls; returned descriptors are
        // owned immediately. O_NOFOLLOW refuses a final symlink, O_NONBLOCK avoids hanging on a FIFO.
        let dir_fd = unsafe { libc::open(dir_c.as_ptr(), libc::O_RDONLY | libc::O_DIRECTORY | libc::O_NOFOLLOW | libc::O_CLOEXEC) };
        if dir_fd < 0 {
            return Err(format!("open spool: {}", std::io::Error::last_os_error()));
        }
        let dir_fd = unsafe { OwnedFd::from_raw_fd(dir_fd) };
        let fd = unsafe {
            libc::openat(dir_fd.as_raw_fd(), name_c.as_ptr(), libc::O_RDONLY | libc::O_NOFOLLOW | libc::O_NONBLOCK | libc::O_CLOEXEC | libc::O_NOCTTY)
        };
        if fd < 0 {
            return Err(format!("not opened without following links: {}", std::io::Error::last_os_error()));
        }
        let mut file = std::fs::File::from(unsafe { OwnedFd::from_raw_fd(fd) });
        // Everything below inspects the opened object, so a later swap of the name cannot matter.
        let metadata = file.metadata().map_err(|e| format!("stat: {e}"))?;
        if !metadata.is_file() {
            return Err("not a regular file".into());
        }
        if metadata.nlink() != 1 {
            return Err("file has more than one link".into());
        }
        if metadata.len() > limit {
            return Err(format!("file of {} bytes exceeds the limit", metadata.len()));
        }
        let mut bytes = Vec::with_capacity(metadata.len() as usize);
        (&mut file).take(limit + 1).read_to_end(&mut bytes).map_err(|e| format!("read: {e}"))?;
        if bytes.len() as u64 > limit {
            return Err("file grew past the limit".into());
        }
        Ok(bytes)
    }
}

#[cfg(windows)]
mod platform {
    use std::io::Read;
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::io::FromRawHandle;
    use std::path::Path;
    use windows_sys::Win32::Foundation::{GENERIC_READ, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, CreateFileW, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS,
        FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, GetFileInformationByHandle, OPEN_EXISTING,
    };

    pub fn check_directory(dir: &Path) -> Result<(), String> {
        let metadata = match std::fs::symlink_metadata(dir) {
            Ok(m) => m,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Err(e) => return Err(format!("spool: {e}")),
        };
        if !metadata.is_dir() || metadata.file_type().is_symlink() {
            return Err("spool is not a directory".into());
        }
        Ok(())
    }

    pub fn read_no_follow(dir: &Path, name: &str, limit: u64) -> Result<Vec<u8>, String> {
        if name.contains(['\\', '/', ':']) {
            return Err("file name has a separator or stream".into());
        }
        let path: Vec<u16> = dir.join(name).as_os_str().encode_wide().chain(Some(0)).collect();
        // SAFETY: `path` is NUL-terminated and outlives the call; the handle is owned just below.
        // FILE_FLAG_OPEN_REPARSE_POINT opens a link itself rather than its target.
        let handle = unsafe {
            CreateFileW(
                path.as_ptr(),
                GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                std::ptr::null(),
                OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
                std::ptr::null_mut(),
            )
        };
        if handle == INVALID_HANDLE_VALUE {
            return Err(format!("open: {}", std::io::Error::last_os_error()));
        }
        // SAFETY: `handle` is a valid owned file handle.
        let mut file = unsafe { std::fs::File::from_raw_handle(handle as _) };
        let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
        // SAFETY: `info` is a valid out pointer for the duration of the call.
        if unsafe { GetFileInformationByHandle(handle, &mut info) } == 0 {
            return Err(format!("stat: {}", std::io::Error::last_os_error()));
        }
        if info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY) != 0 {
            return Err("not a regular file".into());
        }
        if info.nNumberOfLinks != 1 {
            return Err("file has more than one link".into());
        }
        let size = (u64::from(info.nFileSizeHigh) << 32) | u64::from(info.nFileSizeLow);
        if size > limit {
            return Err(format!("file of {size} bytes exceeds the limit"));
        }
        let mut bytes = Vec::with_capacity(size as usize);
        (&mut file).take(limit + 1).read_to_end(&mut bytes).map_err(|e| format!("read: {e}"))?;
        if bytes.len() as u64 > limit {
            return Err("file grew past the limit".into());
        }
        Ok(bytes)
    }
}
