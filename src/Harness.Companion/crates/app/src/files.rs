//! Device file methods (spec 15.1, 15.4). Paths belong to this device and must be absolute; Harness
//! resolves relative ones against the conversation's working directory. A path is not a sandbox.
use crate::cancel::CancelToken;
use crate::failure::{CallError, codes, invalid};
use crate::registration::format_time;
use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use harness_companion_protocol::{FILE_LIST_ENTRIES_MAX as LIST_MAX, FILE_READ_BYTES_MAX, FILE_SEARCH_MATCHES_MAX as SEARCH_MAX, FILE_WRITE_BYTES_MAX, ListEntry, ListParams, ListResult, ReadParams, ReadResult, SearchMatch, SearchParams, SearchResult, StatParams, StatResult, WriteParams, WriteResult};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Component, Path, PathBuf};
use std::time::Instant;

/// Raw bytes in one `file.read`; base64 and JSON overhead still fit a control message.
pub const READ_MAX_BYTES: usize = FILE_READ_BYTES_MAX as usize;
/// Largest `file.write` body the control-message limit allows after base64.
pub const WRITE_MAX_BYTES: usize = FILE_WRITE_BYTES_MAX as usize;
/// `file.read` digests the whole file up to this size, above it `sha256` is empty; a create-only refusal's
/// `current_sha256` has the same bound.
pub const DIGEST_MAX_BYTES: u64 = 64 * 1024 * 1024;
const LIST_DEFAULT: i32 = 1000;
const SEARCH_DEFAULT: i32 = 200;
const SEARCH_FILE_MAX_BYTES: u64 = 8 * 1024 * 1024;
const SEARCH_LINE_CHARS: usize = 1000;
/// Encoded reply budget, keeping a list or search result inside one control message.
const REPLY_BUDGET_BYTES: usize = 200 * 1024;

fn absolute(path: &str) -> Result<PathBuf, CallError> {
    if path.is_empty() || path.contains('\0') {
        return Err(CallError::new(codes::PATH_INVALID, "The path is empty or contains NUL."));
    }
    let path = PathBuf::from(path);
    if !path.is_absolute() {
        return Err(CallError::new(codes::PATH_INVALID, format!("{} is not an absolute path.", path.display())));
    }
    Ok(path)
}

fn io_error(path: &Path, error: std::io::Error) -> CallError {
    match error.kind() {
        std::io::ErrorKind::NotFound => CallError::new(codes::PATH_NOT_FOUND, format!("{} does not exist on this device.", path.display())),
        std::io::ErrorKind::IsADirectory => CallError::new(codes::PATH_IS_DIRECTORY, format!("{} is a directory.", path.display())),
        _ => CallError::new(codes::FILE_IO_ERROR, format!("{}: {error}", path.display())),
    }
}

/// From the three answers, because `std` and `walkdir` have metadata types of their own.
fn kind_of(is_dir: bool, is_file: bool, is_symlink: bool) -> &'static str {
    if is_dir {
        "directory"
    } else if is_file {
        "file"
    } else if is_symlink {
        "symlink"
    } else {
        "other"
    }
}

fn modified(metadata: &std::fs::Metadata) -> Option<String> {
    let at = metadata.modified().ok()?.duration_since(std::time::UNIX_EPOCH).ok()?;
    Some(format_time(at.as_secs() as i64))
}

/// Only a regular file may be opened or digested: a FIFO blocks the open, and a device such as
/// /dev/zero never ends, either of which would hold one of the blocking pool's threads for good.
pub fn regular_file(path: &Path) -> Result<std::fs::Metadata, CallError> {
    let metadata = std::fs::metadata(path).map_err(|e| io_error(path, e))?;
    if metadata.is_dir() {
        return Err(CallError::new(codes::PATH_IS_DIRECTORY, format!("{} is a directory.", path.display())));
    }
    if !metadata.is_file() {
        return Err(CallError::new(codes::PATH_INVALID, format!("{} is not a regular file.", path.display())));
    }
    Ok(metadata)
}

/// Metadata only. The protocol's optional `sha256` is left empty: Harness never read it (its edits take the
/// digest of the version `file.read` or an artifact returned), and computing it read up to 64 MiB per call.
pub fn stat(params: &StatParams) -> Result<StatResult, CallError> {
    let path = absolute(&params.path)?;
    let metadata = std::fs::metadata(&path).map_err(|e| io_error(&path, e))?;
    let kind = kind_of(metadata.is_dir(), metadata.is_file(), metadata.is_symlink());
    Ok(StatResult { path: params.path.clone(), kind: kind.to_string(), size: metadata.len() as i64, modified_at: modified(&metadata), sha256: None })
}

/// A range of a file, with the whole file's size and digest (empty above DIGEST_MAX_BYTES).
pub fn read(params: &ReadParams) -> Result<ReadResult, CallError> {
    let path = absolute(&params.path)?;
    let offset = params.offset.unwrap_or(0);
    if offset < 0 {
        return Err(invalid("The offset is negative."));
    }
    let max = params.max_bytes.unwrap_or(READ_MAX_BYTES as i32);
    if max < 0 || max as usize > READ_MAX_BYTES {
        return Err(invalid(format!("max_bytes must be 0 to {READ_MAX_BYTES}.")));
    }
    regular_file(&path)?;
    let mut file = std::fs::File::open(&path).map_err(|e| io_error(&path, e))?;
    let size = file.metadata().map_err(|e| io_error(&path, e))?.len();
    file.seek(SeekFrom::Start(offset as u64)).map_err(|e| io_error(&path, e))?;
    let mut data = Vec::new();
    (&mut file).take(max as u64).read_to_end(&mut data).map_err(|e| io_error(&path, e))?;
    // The digest must describe the version these bytes came from: it is the compare-and-swap token of a
    // later edit. A second open by path could digest a file renamed into place in between.
    let sha256 = if offset == 0 && data.len() as u64 == size {
        harness_companion_trust::hex(ring::digest::digest(&ring::digest::SHA256, &data).as_ref())
    } else if size <= DIGEST_MAX_BYTES {
        file.seek(SeekFrom::Start(0)).map_err(|e| io_error(&path, e))?;
        crate::artifacts::digest_reader(&mut file).map_err(|e| io_error(&path, e))?.1
    } else {
        String::new()
    };
    Ok(ReadResult { path: params.path.clone(), data_b64: STANDARD.encode(&data), offset, size: size as i64, sha256 })
}

/// The SHA-256 of a regular file of at most `max` bytes, read through one handle, otherwise None.
fn digest_within(path: &Path, max: u64) -> std::io::Result<Option<String>> {
    let file = std::fs::File::open(path)?;
    let metadata = file.metadata()?;
    if !metadata.is_file() || metadata.len() > max {
        return Ok(None);
    }
    let (size, digest) = crate::artifacts::digest_reader(&mut file.take(max + 1))?;
    Ok((size <= max).then_some(digest))
}

/// The whole file when it holds at most `max` bytes, otherwise None. The bound applies to what is read
/// through the open handle, not only to the size it reported: a file that grows after the check (a live
/// log), or one whose size is not its content length (procfs), is never read past `max + 1` bytes.
fn read_within(path: &Path, max: u64) -> std::io::Result<Option<Vec<u8>>> {
    let file = std::fs::File::open(path)?;
    if file.metadata()?.len() > max {
        return Ok(None);
    }
    let mut data = Vec::new();
    file.take(max + 1).read_to_end(&mut data)?;
    Ok((data.len() as u64 <= max).then_some(data))
}

pub fn list(params: &ListParams, deadline: Instant, cancel: &CancelToken) -> Result<ListResult, CallError> {
    let path = absolute(&params.path)?;
    let max = params.max_entries.unwrap_or(LIST_DEFAULT);
    if !(1..=LIST_MAX as i32).contains(&max) {
        return Err(invalid(format!("max_entries must be 1 to {LIST_MAX}.")));
    }
    let metadata = std::fs::metadata(&path).map_err(|e| io_error(&path, e))?;
    if !metadata.is_dir() {
        return Err(CallError::new(codes::PATH_INVALID, format!("{} is not a directory.", path.display())));
    }
    let mut walker = walk(&path).min_depth(1);
    if params.recursive != Some(true) {
        walker = walker.max_depth(1);
    }
    let mut entries = Vec::new();
    let mut budget = REPLY_BUDGET_BYTES;
    let mut truncated = false;
    let mut walker = walker.into_iter();
    while let Some(entry) = walker.next() {
        if cancel.is_cancelled() {
            return Err(CallError::new(codes::CANCELLED, "Listing cancelled."));
        }
        if Instant::now() >= deadline {
            truncated = true;
            break;
        }
        let entry = match entry {
            Ok(entry) => entry,
            // The directory asked about cannot be read, which is not an empty directory.
            Err(error) if error.depth() == 0 => return Err(walk_error(&path, error)),
            Err(_) => {
                truncated = true;
                continue;
            }
        };
        // Git's own files come first by name and would fill the answer before the project's. They are listed when `path` is
        // that directory or one in it.
        if params.recursive == Some(true) && entry.file_type().is_dir() && entry.file_name() == ".git" {
            walker.skip_current_dir();
        }
        let text = entry.path().display().to_string();
        let cost = text.len() + 48;
        if entries.len() >= max as usize || cost > budget {
            truncated = true;
            break;
        }
        budget -= cost;
        let metadata = entry.metadata().ok();
        entries.push(ListEntry {
            path: text,
            kind: metadata.as_ref().map(|m| kind_of(m.is_dir(), m.is_file(), m.is_symlink())).unwrap_or("other").to_string(),
            size: metadata.as_ref().map(|m| m.len() as i64).unwrap_or(0),
        });
    }
    Ok(ListResult { entries, truncated })
}

/// A folder in name order. It holds a bounded number of directories open, however deep the tree is.
fn walk(path: &Path) -> walkdir::WalkDir {
    walkdir::WalkDir::new(path).max_open(64).sort_by_file_name()
}

fn walk_error(path: &Path, error: walkdir::Error) -> CallError {
    match error.into_io_error() {
        Some(error) => io_error(path, error),
        None => CallError::new(codes::FILE_IO_ERROR, format!("{} could not be read.", path.display())),
    }
}

/// The file tools' `*` and `?`, for a whole path under the searched folder: `*` also spans its separators.
fn wildcard(glob: &str) -> Result<regex::Regex, regex::Error> {
    let mut source = String::from("(?s)^");
    let mut characters = glob.chars();
    while let Some(character) = characters.next() {
        match character {
            '*' => source.push_str(".*"),
            '?' => source.push('.'),
            '\\' => source.push_str(&regex::escape(&characters.next().unwrap_or('\\').to_string())),
            literal => source.push_str(&regex::escape(&literal.to_string())),
        }
    }
    source.push('$');
    regex::Regex::new(&source)
}

pub fn search(params: &SearchParams, deadline: Instant, cancel: &CancelToken) -> Result<SearchResult, CallError> {
    let path = absolute(&params.path)?;
    let max = params.max_matches.unwrap_or(SEARCH_DEFAULT);
    if !(1..=SEARCH_MAX as i32).contains(&max) {
        return Err(invalid(format!("max_matches must be 1 to {SEARCH_MAX}.")));
    }
    if params.pattern.is_empty() || params.pattern.len() > 4096 {
        return Err(invalid("The pattern must be 1 to 4096 bytes."));
    }
    let source = if params.regex == Some(true) { params.pattern.clone() } else { regex::escape(&params.pattern) };
    let pattern = regex::RegexBuilder::new(&source).size_limit(4 * 1024 * 1024).build().map_err(|e| invalid(format!("Invalid pattern: {e}")))?;
    let filter = match params.glob.as_deref() {
        Some(glob) => Some(wildcard(glob).map_err(|e| invalid(format!("Invalid glob: {e}")))?),
        None => None,
    };
    std::fs::metadata(&path).map_err(|e| io_error(&path, e))?;
    let mut matches = Vec::new();
    let mut budget = REPLY_BUDGET_BYTES;
    let mut truncated = false;
    'files: for entry in walk(&path) {
        if cancel.is_cancelled() {
            return Err(CallError::new(codes::CANCELLED, "Search cancelled."));
        }
        if Instant::now() >= deadline {
            truncated = true;
            break;
        }
        let entry = match entry {
            Ok(entry) => entry,
            Err(error) if error.depth() == 0 => return Err(walk_error(&path, error)),
            Err(_) => {
                truncated = true;
                continue;
            }
        };
        if !entry.file_type().is_file() {
            continue;
        }
        if let Some(filter) = &filter {
            // A file searched on its own is matched by its name.
            let inside = entry.path().strip_prefix(&path).ok().filter(|inside| !inside.as_os_str().is_empty());
            let name = inside.unwrap_or(Path::new(entry.file_name())).to_string_lossy();
            let name = if cfg!(windows) { name.replace('\\', "/") } else { name.into_owned() };
            if !filter.is_match(&name) {
                continue;
            }
        }
        // An unreadable or oversized file means not everything was searched, so "no match" could mislead.
        let Ok(Some(bytes)) = read_within(entry.path(), SEARCH_FILE_MAX_BYTES) else {
            truncated = true;
            continue;
        };
        // Binary files have no lines worth reporting.
        if bytes.iter().take(8192).any(|b| *b == 0) {
            continue;
        }
        let text = String::from_utf8_lossy(&bytes);
        for (index, line) in text.lines().enumerate() {
            if pattern.is_match(line) {
                let shown: String = line.chars().take(SEARCH_LINE_CHARS).collect();
                let file = entry.path().display().to_string();
                let cost = file.len() + shown.len() * 2 + 48;
                if matches.len() >= max as usize || cost > budget {
                    truncated = true;
                    break 'files;
                }
                budget -= cost;
                matches.push(SearchMatch { path: file, line: index as i64 + 1, text: shown });
            }
        }
    }
    Ok(SearchResult { matches, truncated })
}

/// Atomic replacement with optional compare-and-swap on the current digest (spec 15.1).
pub fn write(params: &WriteParams) -> Result<WriteResult, CallError> {
    let path = absolute(&params.path)?;
    let data = STANDARD.decode(&params.data_b64).map_err(|_| invalid("data_b64 is not base64."))?;
    if data.len() > WRITE_MAX_BYTES {
        return Err(CallError::new(codes::FILE_TOO_LARGE, format!("One write carries at most {WRITE_MAX_BYTES} bytes; use an artifact transfer for more.")));
    }
    let path = write_target(&path)?;
    check_preconditions(&path, params.expected_sha256.as_deref(), params.create_only == Some(true))?;
    let temp = temp_beside(&path, params.create_under.as_deref())?;
    let result = (|| -> std::io::Result<()> {
        let mut file = create_temp(&temp, &path)?;
        file.write_all(&data)?;
        file.sync_all()
    })();
    if let Err(error) = result {
        let _ = std::fs::remove_file(&temp);
        return Err(io_error(&path, error));
    }
    publish(&temp, &path, params.create_only == Some(true))?;
    Ok(WriteResult { path: params.path.clone(), size: data.len() as i64, sha256: harness_companion_trust::sha256_hex(&data) })
}

/// The file a write lands on. Writing through a symbolic link changes what it points at: the atomic
/// rename would otherwise replace the link and leave its target as it was.
pub fn write_target(path: &Path) -> Result<PathBuf, CallError> {
    match std::fs::symlink_metadata(path) {
        Ok(metadata) if metadata.file_type().is_symlink() => match std::fs::canonicalize(path) {
            Ok(target) => Ok(target),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                Err(CallError::new(codes::FILE_CHANGED, format!("{} is a symbolic link to something that does not exist.", path.display())))
            }
            Err(error) => Err(io_error(path, error)),
        },
        _ => Ok(path.to_path_buf()),
    }
}

pub fn check_preconditions(path: &Path, expected: Option<&str>, create_only: bool) -> Result<(), CallError> {
    if create_only && std::fs::symlink_metadata(path).is_ok() {
        // A regular file's digest lets the caller replace it in one retry (expected_sha256), as Harness's own refusal
        // does. Hashing is unrequested work on a refusal, so it stops at DIGEST_MAX_BYTES, as file.read's digest does:
        // the bound holds through the open handle, so a file that grows or is swapped after the size check is not read
        // past it (checking the path first keeps a FIFO from being opened). A file changed after this is still protected:
        // the retry's expected_sha256 is compared with the file then.
        let current = std::fs::metadata(path)
            .ok()
            .filter(|metadata| metadata.is_file() && metadata.len() <= DIGEST_MAX_BYTES)
            .and_then(|_| digest_within(path, DIGEST_MAX_BYTES).ok().flatten());
        return Err(CallError {
            current_sha256: current,
            ..CallError::new(codes::FILE_CHANGED, format!("{} already exists.", path.display()))
        });
    }
    match std::fs::metadata(path) {
        Ok(_) => {
            regular_file(path)?;
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        Err(error) => return Err(io_error(path, error)),
    }
    if let Some(expected) = expected {
        let (_, current) = crate::artifacts::digest_file(path).map_err(|e| io_error(path, e))?;
        if !current.eq_ignore_ascii_case(expected) {
            return Err(CallError::new(codes::FILE_CHANGED, format!("{} changed: its SHA-256 is {current}.", path.display())));
        }
    }
    Ok(())
}

/// The temp file a write to `path` is prepared in, beside it. A missing parent directory is created only inside
/// `create_under`, the approved folder Harness names for this write.
pub fn temp_beside(path: &Path, create_under: Option<&str>) -> Result<PathBuf, CallError> {
    let parent = path.parent().ok_or_else(|| CallError::new(codes::PATH_INVALID, "The path has no parent."))?;
    if !parent.is_dir() {
        let created = match create_under {
            Some(root) => create_within(parent, Path::new(root)).map_err(|e| io_error(parent, e))?,
            None => false,
        };
        if !created {
            return Err(CallError::new(codes::PATH_NOT_FOUND, format!("{} does not exist on this device.", parent.display())));
        }
    }
    Ok(parent.join(format!(".harness-{}.tmp", uuid::Uuid::new_v4())))
}

/// Creates `directory`, with what is missing between it and `root`. `root` itself is created when only it is missing, so
/// nothing above it ever is. False when `directory` is not inside `root`, by its name or because a link leads out of it.
fn create_within(directory: &Path, root: &Path) -> std::io::Result<bool> {
    let same = |a: Component, b: Component| a == b || cfg!(windows) && a.as_os_str().eq_ignore_ascii_case(b.as_os_str());
    let mut inside = directory.components();
    if !root.is_absolute()
        || !root.components().all(|part| inside.next().is_some_and(|component| same(component, part)))
        || directory.components().any(|component| component == Component::ParentDir)
    {
        return Ok(false);
    }
    if !root.is_dir() {
        std::fs::create_dir(root)?;
    }
    let existing = directory.ancestors().find(|ancestor| ancestor.exists()).unwrap_or(root);
    if !std::fs::canonicalize(existing)?.starts_with(std::fs::canonicalize(root)?) {
        return Ok(false);
    }
    std::fs::create_dir_all(directory)?;
    Ok(true)
}

/// A new temp file carrying the permissions of the file it will replace, if any.
pub fn create_temp(temp: &Path, target: &Path) -> std::io::Result<std::fs::File> {
    let file = std::fs::OpenOptions::new().write(true).create_new(true).open(temp)?;
    if let Ok(existing) = std::fs::metadata(target) {
        let _ = file.set_permissions(existing.permissions());
    }
    Ok(file)
}

/// Renames `temp` unless something is at `target`.
#[cfg(unix)]
fn rename_new(temp: &Path, target: &Path) -> std::io::Result<()> {
    use std::os::unix::ffi::OsStrExt;
    let path = |path: &Path| std::ffi::CString::new(path.as_os_str().as_bytes()).map_err(std::io::Error::from);
    let (temp, target) = (path(temp)?, path(target)?);
    // SAFETY: both paths are NUL-terminated and live through the call.
    let renamed = unsafe { libc::syscall(libc::SYS_renameat2, libc::AT_FDCWD, temp.as_ptr(), libc::AT_FDCWD, target.as_ptr(), libc::RENAME_NOREPLACE) };
    if renamed == 0 { Ok(()) } else { Err(std::io::Error::last_os_error()) }
}

#[cfg(windows)]
fn rename_new(temp: &Path, target: &Path) -> std::io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    let path = |path: &Path| path.as_os_str().encode_wide().chain(Some(0)).collect::<Vec<u16>>();
    let (temp, target) = (path(temp), path(target));
    // SAFETY: both paths are NUL-terminated and live through the call.
    let renamed = unsafe { windows_sys::Win32::Storage::FileSystem::MoveFileExW(temp.as_ptr(), target.as_ptr(), 0) };
    if renamed == 0 { Err(std::io::Error::last_os_error()) } else { Ok(()) }
}

/// Renames into place, or for create-only links so an existing file is never replaced.
pub fn publish(temp: &Path, target: &Path, create_only: bool) -> Result<(), CallError> {
    let result = if create_only {
        match std::fs::hard_link(temp, target) {
            Ok(()) => std::fs::remove_file(temp),
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => Err(error),
            // FAT, exFAT and some network shares have no hard links.
            Err(error) => rename_new(temp, target).map_err(|other| if other.kind() == std::io::ErrorKind::AlreadyExists { other } else { error }),
        }
    } else {
        std::fs::rename(temp, target)
    };
    if let Err(error) = result {
        let _ = std::fs::remove_file(temp);
        if error.kind() == std::io::ErrorKind::AlreadyExists {
            return Err(CallError::new(codes::FILE_CHANGED, format!("{} already exists.", target.display())));
        }
        return Err(io_error(target, error));
    }
    #[cfg(unix)]
    if let Some(parent) = target.parent()
        && let Ok(dir) = std::fs::File::open(parent)
    {
        let _ = dir.sync_all();
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    /// An editor's atomic save renames a same-size version into place. Whatever version a read returns,
    /// its digest is that version's, or a later edit's compare-and-swap would accept the other one.
    /// Unix only: Windows refuses to rename over a file another handle has open.
    #[cfg(unix)]
    #[test]
    fn a_read_digest_describes_the_bytes_it_returned_while_the_file_is_replaced() {
        let dir = dir();
        let path = dir.join("file");
        std::fs::write(&path, [b'a'; 4096]).unwrap();
        let stop = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
        let replacer = {
            let (dir, path, stop) = (dir.clone(), path.clone(), stop.clone());
            std::thread::spawn(move || {
                for round in 0u64.. {
                    if stop.load(std::sync::atomic::Ordering::Relaxed) {
                        break;
                    }
                    let staged = dir.join("staged");
                    std::fs::write(&staged, [if round % 2 == 0 { b'b' } else { b'a' }; 4096]).unwrap();
                    std::fs::rename(&staged, &path).unwrap();
                }
            })
        };
        let params = ReadParams { path: path.display().to_string(), offset: None, max_bytes: None };
        let started = Instant::now();
        let mut reads = 0;
        while started.elapsed() < Duration::from_secs(2) {
            let result = read(&params).unwrap();
            let data = STANDARD.decode(&result.data_b64).unwrap();
            let expected = harness_companion_trust::hex(ring::digest::digest(&ring::digest::SHA256, &data).as_ref());
            assert_eq!(result.sha256, expected, "read {reads} returned one version and the digest of another");
            reads += 1;
        }
        stop.store(true, std::sync::atomic::Ordering::Relaxed);
        replacer.join().unwrap();
    }

    /// procfs reports a size of 0 for files with content, the stale-size case a growing file also hits.
    #[cfg(target_os = "linux")]
    #[test]
    fn a_search_read_is_bounded_by_what_it_reads_not_by_the_reported_size() {
        let path = Path::new("/proc/self/maps");
        assert_eq!(std::fs::metadata(path).unwrap().len(), 0);
        let whole = std::fs::read(path).unwrap();
        assert!(whole.len() > 64);
        assert!(read_within(path, 64).unwrap().is_none(), "content past the bound was read whole");
        let dir = dir();
        let small = dir.join("small");
        std::fs::write(&small, b"needle").unwrap();
        assert_eq!(read_within(&small, 6).unwrap().as_deref(), Some(&b"needle"[..]));
        assert!(read_within(&small, 5).unwrap().is_none());
    }

    #[cfg(unix)]
    #[test]
    fn special_files_are_refused_rather_than_blocking() {
        let dir = dir();
        let fifo = dir.join("fifo");
        let made = std::process::Command::new("mkfifo").arg(&fifo).status().unwrap();
        assert!(made.success());
        for path in [fifo.to_str().unwrap(), "/dev/zero"] {
            let error = read(&ReadParams { path: path.into(), offset: None, max_bytes: None }).unwrap_err();
            assert_eq!(error.code, codes::PATH_INVALID, "{path}");
            let error = check_preconditions(Path::new(path), Some("00"), false).unwrap_err();
            assert_eq!(error.code, codes::PATH_INVALID, "{path}");
        }
    }

    #[cfg(unix)]
    #[test]
    fn a_write_through_a_link_keeps_the_link_and_changes_its_target() {
        let dir = dir();
        let target = dir.join("target");
        let link = dir.join("link");
        std::fs::write(&target, b"old").unwrap();
        std::os::unix::fs::symlink(&target, &link).unwrap();
        write(&WriteParams { path: link.to_str().unwrap().into(), data_b64: STANDARD.encode(b"new"), expected_sha256: None, create_only: None, create_under: None }).unwrap();
        assert!(std::fs::symlink_metadata(&link).unwrap().file_type().is_symlink());
        assert_eq!(std::fs::read(&target).unwrap(), b"new");

        let dangling = dir.join("dangling");
        std::os::unix::fs::symlink(dir.join("nothing"), &dangling).unwrap();
        let error = write(&WriteParams { path: dangling.to_str().unwrap().into(), data_b64: STANDARD.encode(b"x"), expected_sha256: None, create_only: None, create_under: None }).unwrap_err();
        assert_eq!(error.code, codes::FILE_CHANGED);
        assert!(!dir.join("nothing").exists());
    }

    #[cfg(unix)]
    #[test]
    fn an_unreadable_directory_is_an_error_and_a_partly_unreadable_tree_says_so() {
        use std::os::unix::fs::PermissionsExt;
        let dir = dir();
        let root = dir.join("root");
        let hidden = root.join("hidden");
        std::fs::create_dir_all(&hidden).unwrap();
        std::fs::write(root.join("seen.txt"), "needle").unwrap();
        std::fs::set_permissions(&hidden, std::fs::Permissions::from_mode(0o000)).unwrap();
        if std::fs::read_dir(&hidden).is_ok() {
            std::fs::set_permissions(&hidden, std::fs::Permissions::from_mode(0o700)).unwrap();
            return; // root reads everything
        }
        let listed = list(&ListParams { path: hidden.to_str().unwrap().into(), recursive: None, max_entries: None }, deadline(), &CancelToken::default());
        assert_eq!(listed.unwrap_err().code, codes::FILE_IO_ERROR);
        let searched = search(&SearchParams { path: root.to_str().unwrap().into(), pattern: "needle".into(), regex: None, glob: None, max_matches: None }, deadline(), &CancelToken::default()).unwrap();
        assert_eq!(searched.matches.len(), 1);
        assert!(searched.truncated, "a directory could not be searched");
        std::fs::set_permissions(&hidden, std::fs::Permissions::from_mode(0o700)).unwrap();
    }

    fn dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!("harness-files-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn deadline() -> Instant {
        Instant::now() + Duration::from_secs(10)
    }

    fn write_params(path: &Path, data: &[u8]) -> WriteParams {
        WriteParams { path: path.display().to_string(), data_b64: STANDARD.encode(data), expected_sha256: None, create_only: None, create_under: None }
    }

    #[test]
    fn write_read_and_stat_round_trip_with_digests() {
        let dir = dir();
        let path = dir.join("a.txt");
        let written = write(&write_params(&path, b"hello world")).unwrap();
        assert_eq!(written.sha256, harness_companion_trust::sha256_hex(b"hello world"));
        let read_back = read(&ReadParams { path: path.display().to_string(), offset: Some(6), max_bytes: Some(3) }).unwrap();
        assert_eq!(STANDARD.decode(read_back.data_b64).unwrap(), b"wor");
        assert_eq!(read_back.size, 11);
        assert_eq!(read_back.sha256, written.sha256, "the digest covers the whole file");
        let info = stat(&StatParams { path: path.display().to_string() }).unwrap();
        assert_eq!((info.kind.as_str(), info.size), ("file", 11));
        assert_eq!(info.sha256, None, "stat reads no file content");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn write_preconditions_are_explicit() {
        let dir = dir();
        let path = dir.join("a.txt");
        write(&write_params(&path, b"one")).unwrap();
        let mut only = write_params(&path, b"two");
        only.create_only = Some(true);
        let refused = write(&only).unwrap_err();
        assert_eq!(refused.code, codes::FILE_CHANGED);
        assert_eq!(refused.current_sha256.as_deref(), Some(harness_companion_trust::sha256_hex(b"one").as_str()), "the refusal names the digest to replace");
        assert_eq!(refused.body().current_sha256, refused.current_sha256);
        let mut stale = write_params(&path, b"two");
        stale.expected_sha256 = Some(harness_companion_trust::sha256_hex(b"other"));
        assert_eq!(write(&stale).unwrap_err().code, codes::FILE_CHANGED);
        let mut fresh = write_params(&path, b"two");
        fresh.expected_sha256 = Some(harness_companion_trust::sha256_hex(b"one"));
        write(&fresh).unwrap();
        assert_eq!(std::fs::read(&path).unwrap(), b"two");
        let leftovers: Vec<_> = std::fs::read_dir(&dir).unwrap().map(|e| e.unwrap().file_name()).collect();
        assert_eq!(leftovers.len(), 1, "no temp file remains");
        assert_eq!(write(&write_params(Path::new("relative.txt"), b"x")).unwrap_err().code, codes::PATH_INVALID);
        assert_eq!(write(&write_params(&dir, b"x")).unwrap_err().code, codes::PATH_IS_DIRECTORY);
        assert_eq!(write(&write_params(&dir.join("missing/x"), b"x")).unwrap_err().code, codes::PATH_NOT_FOUND);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn missing_folders_are_created_only_inside_the_folder_named_for_the_write() {
        let dir = dir();
        let approved = dir.join("Harness");
        let attempt = |path: PathBuf, under: &Path| {
            let mut params = write_params(&path, b"x");
            params.create_under = Some(under.display().to_string());
            write(&params)
        };
        let refused = |path: PathBuf, under: &Path| assert_eq!(attempt(path, under).unwrap_err().code, codes::PATH_NOT_FOUND);

        // Outside it, by name, by `..` or as a sibling with the same beginning: nothing is created, not even the folder.
        refused(dir.join("other/x.txt"), &approved);
        refused(dir.join("Harness-2/x.txt"), &approved);
        refused(approved.join("../other/x.txt"), &approved);
        assert!(std::fs::read_dir(&dir).unwrap().next().is_none(), "nothing was created");
        // A folder whose own parent is missing would need directories above it.
        refused(dir.join("gone/Harness/x.txt"), &dir.join("gone/Harness"));
        assert!(!dir.join("gone").exists());

        attempt(approved.join("a/b/x.txt"), &approved).unwrap();
        assert_eq!(std::fs::read(approved.join("a/b/x.txt")).unwrap(), b"x");

        #[cfg(unix)]
        {
            // A link inside the folder that leads out of it.
            std::fs::create_dir(dir.join("outside")).unwrap();
            std::os::unix::fs::symlink(dir.join("outside"), approved.join("link")).unwrap();
            refused(approved.join("link/new/x.txt"), &approved);
            assert!(std::fs::read_dir(dir.join("outside")).unwrap().next().is_none());
        }
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_rename_for_a_new_file_replaces_nothing() {
        let dir = dir();
        let (temp, target) = (dir.join("temp"), dir.join("target"));
        std::fs::write(&temp, b"new").unwrap();
        rename_new(&temp, &target).unwrap();
        assert_eq!(std::fs::read(&target).unwrap(), b"new");
        std::fs::write(&temp, b"other").unwrap();
        assert_eq!(rename_new(&temp, &target).unwrap_err().kind(), std::io::ErrorKind::AlreadyExists);
        assert_eq!(std::fs::read(&target).unwrap(), b"new");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_recursive_list_names_a_git_directory_without_entering_it() {
        let dir = dir();
        std::fs::create_dir_all(dir.join("project/.git/objects")).unwrap();
        for name in 0..3000 {
            std::fs::write(dir.join(format!("project/.git/objects/{name}")), "x").unwrap();
        }
        std::fs::write(dir.join("project/main.rs"), "x").unwrap();
        let listed = |path: PathBuf| list(&ListParams { path: path.display().to_string(), max_entries: None, recursive: Some(true) }, deadline(), &CancelToken::default()).unwrap();
        let project = listed(dir.clone());
        assert_eq!(
            project.entries.iter().map(|entry| Path::new(&entry.path).strip_prefix(&dir).unwrap().to_str().unwrap()).collect::<Vec<_>>(),
            ["project", "project/.git", "project/main.rs"]
        );
        assert!(!project.truncated);
        assert!(listed(dir.join("project/.git")).entries.len() > 100, "asked for by its own path");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn list_and_search_are_bounded() {
        let dir = dir();
        std::fs::create_dir(dir.join("sub")).unwrap();
        std::fs::write(dir.join("a.rs"), "needle one\nother\n").unwrap();
        std::fs::write(dir.join("sub/b.txt"), "a needle two\n").unwrap();
        std::fs::write(dir.join("c.bin"), b"needle\0binary").unwrap();
        let token = CancelToken::default();
        let shallow = list(&ListParams { path: dir.display().to_string(), max_entries: None, recursive: None }, deadline(), &token).unwrap();
        assert_eq!(shallow.entries.len(), 3);
        let limited = list(&ListParams { path: dir.display().to_string(), max_entries: Some(2), recursive: Some(true) }, deadline(), &token).unwrap();
        assert_eq!(limited.entries.len(), 2);
        assert!(limited.truncated);

        let base = SearchParams { path: dir.display().to_string(), pattern: "needle".into(), regex: None, glob: None, max_matches: None };
        let all = search(&base, deadline(), &token).unwrap();
        assert_eq!(all.matches.len(), 2, "binary files are skipped");
        assert_eq!(all.matches[0].line, 1);
        let filtered = search(&SearchParams { glob: Some("*.rs".into()), ..base.clone() }, deadline(), &token).unwrap();
        assert_eq!(filtered.matches.len(), 1);
        for (glob, found) in [("sub/*.txt", 1), ("s?b*", 1), ("*needle*", 0), ("b.txt", 0), ("*.t[x]t", 0)] {
            assert_eq!(search(&SearchParams { glob: Some(glob.into()), ..base.clone() }, deadline(), &token).unwrap().matches.len(), found, "{glob}");
        }
        let alone = SearchParams { path: dir.join("sub/b.txt").display().to_string(), glob: Some("b.*".into()), ..base.clone() };
        assert_eq!(search(&alone, deadline(), &token).unwrap().matches.len(), 1, "a file searched on its own is matched by its name");
        let regex = search(&SearchParams { pattern: "needle (one|two)$".into(), regex: Some(true), ..base.clone() }, deadline(), &token).unwrap();
        assert_eq!(regex.matches.len(), 2);
        let literal = search(&SearchParams { pattern: "needle (one|two)$".into(), ..base.clone() }, deadline(), &token).unwrap();
        assert!(literal.matches.is_empty(), "a literal pattern is literal");
        let one = search(&SearchParams { max_matches: Some(1), ..base.clone() }, deadline(), &token).unwrap();
        assert!(one.truncated && one.matches.len() == 1);
        token.cancel();
        assert_eq!(search(&base, deadline(), &token).unwrap_err().code, codes::CANCELLED);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
