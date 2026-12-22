//! Immutable local artifacts and the shared storage quota (spec 5.3, 16.2).
//!
//! Process output, screenshots, recordings and temporary transfers all count against one quota. The
//! oldest capture artifact may be evicted to make room, since Harness copies captures immediately;
//! recordings and explicit files are never evicted, so those requests get `storage_limit` instead.
use crate::failure::{CallError, codes};
use crate::paths::{ensure_private_dir, write_private};
use crate::registration::format_time;
use harness_companion_protocol::{ARTIFACT_CHUNK_BYTES, ARTIFACT_RETENTION_SECONDS, ARTIFACT_STORAGE_BYTES, ArtifactInfo};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

/// A tombstone reports `artifact_expired` for this long after its bytes are gone.
const TOMBSTONE_SECONDS: i64 = ARTIFACT_RETENTION_SECONDS;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ArtifactKind {
    Capture,
    Recording,
    File,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct Meta {
    pub id: String,
    pub kind: ArtifactKind,
    pub mime_type: String,
    pub size: u64,
    pub sha256: String,
    pub created_at: i64,
    pub expires_at: i64,
    pub complete: bool,
    #[serde(default)]
    pub expired: bool,
}

impl Meta {
    pub fn info(&self) -> ArtifactInfo {
        ArtifactInfo { artifact_id: self.id.clone(), size: self.size as i64, sha256: self.sha256.clone(), mime_type: self.mime_type.clone(), expires_at: format_time(self.expires_at) }
    }
}

struct Inner {
    metas: HashMap<String, Meta>,
    /// Bytes reserved by jobs, in-flight recordings and transfers.
    reserved: u64,
}

pub struct ArtifactStore {
    dir: PathBuf,
    quota: u64,
    inner: Mutex<Inner>,
}

/// Held for as long as the bytes it covers exist or may exist.
pub struct Reservation {
    store: Arc<ArtifactStore>,
    bytes: u64,
}

impl Reservation {
    /// Gives back what the reserved work turned out not to need.
    pub fn shrink_to(&mut self, bytes: u64) {
        if bytes < self.bytes {
            self.store.inner.lock().expect("artifact lock").reserved -= self.bytes - bytes;
            self.bytes = bytes;
        }
    }
}

impl Drop for Reservation {
    fn drop(&mut self) {
        self.store.inner.lock().expect("artifact lock").reserved -= self.bytes;
    }
}

impl ArtifactStore {
    pub fn open(dir: &Path) -> Result<Arc<Self>, crate::failure::Failure> {
        Self::open_with_quota(dir, ARTIFACT_STORAGE_BYTES as u64)
    }

    pub fn open_with_quota(dir: &Path, quota: u64) -> Result<Arc<Self>, crate::failure::Failure> {
        ensure_private_dir(dir)?;
        let temp = dir.join("tmp");
        let _ = std::fs::remove_dir_all(&temp);
        ensure_private_dir(&temp)?;
        let mut metas = HashMap::new();
        if let Ok(reader) = std::fs::read_dir(dir) {
            for entry in reader.flatten() {
                let path = entry.path();
                if path.extension().is_some_and(|e| e == "json")
                    && let Ok(bytes) = std::fs::read(&path)
                    && let Ok(mut meta) = serde_json::from_slice::<Meta>(&bytes)
                {
                    // The data file is the authority on whether the bytes exist: once it is gone the
                    // artifact is a tombstone, whatever its record said when it was written.
                    if !meta.expired && is_absent(&dir.join(format!("{}.data", meta.id))) {
                        meta.expired = true;
                    }
                    metas.insert(meta.id.clone(), meta);
                }
            }
        }
        Ok(Arc::new(Self { dir: dir.to_path_buf(), quota, inner: Mutex::new(Inner { metas, reserved: 0 }) }))
    }

    fn data_path(&self, id: &str) -> PathBuf {
        self.dir.join(format!("{id}.data"))
    }
    fn meta_path(&self, id: &str) -> PathBuf {
        self.dir.join(format!("{id}.json"))
    }
    pub fn temp_path(&self, extension: &str) -> PathBuf {
        self.dir.join("tmp").join(format!("{}.{extension}", uuid::Uuid::new_v4()))
    }

    fn used(inner: &Inner) -> u64 {
        inner.reserved + inner.metas.values().filter(|m| !m.expired).map(|m| m.size).sum::<u64>()
    }

    /// Removes an artifact's bytes, leaving its tombstone. A restart derives the tombstone from the missing
    /// data file, so nothing is written here. If the bytes could not be removed they still exist, so the
    /// artifact stays live and counted, and the error says why.
    fn drop_bytes(&self, meta: &mut Meta) -> std::io::Result<()> {
        match std::fs::remove_file(self.data_path(&meta.id)) {
            Err(error) if error.kind() != std::io::ErrorKind::NotFound => return Err(error),
            _ => {}
        }
        meta.expired = true;
        Ok(())
    }

    /// Makes room or refuses. Only expired data and old captures are ever removed for this.
    pub fn reserve(self: &Arc<Self>, bytes: u64) -> Result<Reservation, CallError> {
        let mut inner = self.inner.lock().expect("artifact lock");
        if Self::used(&inner) + bytes > self.quota {
            let mut captures: Vec<(i64, String)> = inner.metas.values().filter(|m| !m.expired && m.kind == ArtifactKind::Capture).map(|m| (m.created_at, m.id.clone())).collect();
            captures.sort();
            let mut failure = None;
            for (_, id) in captures {
                if Self::used(&inner) + bytes <= self.quota {
                    break;
                }
                if let Some(meta) = inner.metas.get_mut(&id)
                    && let Err(error) = self.drop_bytes(meta)
                {
                    failure.get_or_insert(error);
                }
            }
            if Self::used(&inner) + bytes > self.quota
                && let Some(error) = failure
            {
                return Err(CallError::new(codes::STORAGE_LIMIT, format!("The companion's {} byte storage quota cannot hold {bytes} more bytes: an old capture could not be removed: {error}", self.quota)));
            }
        }
        if Self::used(&inner) + bytes > self.quota {
            return Err(CallError::new(codes::STORAGE_LIMIT, format!("The companion's {} byte storage quota cannot hold {bytes} more bytes.", self.quota)));
        }
        inner.reserved += bytes;
        Ok(Reservation { store: self.clone(), bytes })
    }

    /// Stores finished bytes under a new ID and retains them for the standard retention.
    pub fn store_bytes(self: &Arc<Self>, bytes: &[u8], mime_type: &str, kind: ArtifactKind, now: i64) -> Result<Meta, CallError> {
        let reservation = self.reserve(bytes.len() as u64)?;
        let temp = self.temp_path("data");
        let write = (|| {
            let mut file = std::fs::File::create(&temp)?;
            file.write_all(bytes)?;
            file.sync_all()
        })();
        if let Err(e) = write {
            let _ = std::fs::remove_file(&temp);
            return Err(CallError::new(codes::STORAGE_LIMIT, format!("The artifact could not be written: {e}")));
        }
        self.adopt_file(&temp, mime_type, kind, true, now, reservation)
    }

    /// Takes ownership of a finished temp file, which is gone afterwards either way. The reservation ends once
    /// its bytes are counted.
    pub fn adopt_file(self: &Arc<Self>, temp: &Path, mime_type: &str, kind: ArtifactKind, complete: bool, now: i64, reservation: Reservation) -> Result<Meta, CallError> {
        let id = uuid::Uuid::new_v4().to_string();
        // The record first. A crash before the bytes move leaves a tombstone, where bytes without a record would
        // stay for good, counted nowhere.
        let stored = (|| {
            let (size, sha256) = digest_file(temp).map_err(|e| e.to_string())?;
            let meta = Meta { id: id.clone(), kind, mime_type: mime_type.to_string(), size, sha256, created_at: now, expires_at: now + ARTIFACT_RETENTION_SECONDS, complete, expired: false };
            let bytes = serde_json::to_vec(&meta).map_err(|e| e.to_string())?;
            write_private(&self.meta_path(&id), &bytes).map_err(|e| e.message)?;
            std::fs::rename(temp, self.data_path(&id)).map_err(|e| e.to_string())?;
            Ok(meta)
        })();
        let meta = stored.map_err(|error: String| {
            let _ = std::fs::remove_file(self.meta_path(&id));
            let _ = std::fs::remove_file(temp);
            CallError::new(codes::STORAGE_LIMIT, format!("The artifact could not be stored: {error}"))
        })?;
        let mut inner = self.inner.lock().expect("artifact lock");
        inner.metas.insert(id, meta.clone());
        drop(inner);
        drop(reservation);
        Ok(meta)
    }

    pub fn get(&self, id: &str, now: i64) -> Result<Meta, CallError> {
        let inner = self.inner.lock().expect("artifact lock");
        match inner.metas.get(id) {
            Some(meta) if meta.expired || meta.expires_at <= now => Err(CallError::new(codes::ARTIFACT_EXPIRED, "This artifact has expired.")),
            Some(meta) => Ok(meta.clone()),
            None => Err(CallError::new(codes::ARTIFACT_UNKNOWN, "No such artifact.")),
        }
    }

    /// A bounded range read: at most one chunk, inside the artifact.
    pub fn read_range(&self, id: &str, offset: u64, length: u64, now: i64) -> Result<(Vec<u8>, Meta), CallError> {
        let meta = self.get(id, now)?;
        if length > ARTIFACT_CHUNK_BYTES as u64 {
            return Err(crate::failure::invalid(format!("A read is at most {ARTIFACT_CHUNK_BYTES} bytes.")));
        }
        if offset > meta.size {
            return Err(crate::failure::invalid("The read starts past the end of the artifact."));
        }
        let wanted = length.min(meta.size - offset) as usize;
        let mut bytes = vec![0u8; wanted];
        let read = (|| {
            let mut file = std::fs::File::open(self.data_path(id))?;
            file.seek(SeekFrom::Start(offset))?;
            file.read_exact(&mut bytes)
        })();
        read.map_err(|e| CallError::new(codes::ARTIFACT_EXPIRED, format!("The artifact's bytes are unavailable: {e}")))?;
        Ok((bytes, meta))
    }

    /// Either step failing is an error naming what is left, and repeating the delete finishes it. Bytes that
    /// cannot be removed leave the artifact as it was; a record that cannot be removed leaves a tombstone
    /// (`artifact_expired`), which `sweep` would also remove later.
    pub fn delete(&self, id: &str) -> Result<(), CallError> {
        let mut inner = self.inner.lock().expect("artifact lock");
        let Some(meta) = inner.metas.get_mut(id) else {
            return Err(CallError::new(codes::ARTIFACT_UNKNOWN, "No such artifact."));
        };
        self.drop_bytes(meta).map_err(|e| CallError::new(codes::FILE_IO_ERROR, format!("The artifact's bytes could not be removed: {e}")))?;
        match std::fs::remove_file(self.meta_path(id)) {
            Err(error) if error.kind() != std::io::ErrorKind::NotFound => {
                Err(CallError::new(codes::FILE_IO_ERROR, format!("The artifact's bytes are gone but its record could not be removed: {error}")))
            }
            _ => {
                inner.metas.remove(id);
                Ok(())
            }
        }
    }

    /// Bounded cleanup: expires bytes at their retention and forgets tombstones after a while. What could
    /// not be removed stays as it was (live bytes counted, a tombstone kept) for the next sweep, and the
    /// first such error is returned.
    pub fn sweep(&self, now: i64) -> std::io::Result<()> {
        let mut inner = self.inner.lock().expect("artifact lock");
        let ids: Vec<String> = inner.metas.keys().cloned().collect();
        let mut failure = None;
        for id in ids {
            let Some(meta) = inner.metas.get_mut(&id) else { continue };
            if !meta.expired
                && meta.expires_at <= now
                && let Err(error) = self.drop_bytes(meta)
            {
                failure.get_or_insert(error);
            }
            if meta.expired && meta.expires_at + TOMBSTONE_SECONDS <= now {
                match std::fs::remove_file(self.meta_path(&id)) {
                    Err(error) if error.kind() != std::io::ErrorKind::NotFound => {
                        failure.get_or_insert(error);
                    }
                    _ => {
                        inner.metas.remove(&id);
                    }
                }
            }
        }
        failure.map_or(Ok(()), Err)
    }

    pub fn used_bytes(&self) -> u64 {
        Self::used(&self.inner.lock().expect("artifact lock"))
    }
}

fn is_absent(path: &Path) -> bool {
    matches!(std::fs::symlink_metadata(path), Err(error) if error.kind() == std::io::ErrorKind::NotFound)
}

/// Size and SHA-256 of a file, streaming.
pub fn digest_file(path: &Path) -> std::io::Result<(u64, String)> {
    digest_reader(&mut std::fs::File::open(path)?)
}

/// Size and SHA-256 of everything `reader` yields from where it stands.
pub fn digest_reader(file: &mut impl Read) -> std::io::Result<(u64, String)> {
    let mut context = ring::digest::Context::new(&ring::digest::SHA256);
    let mut buffer = vec![0u8; 256 * 1024];
    let mut size = 0u64;
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        context.update(&buffer[..read]);
        size += read as u64;
    }
    Ok((size, harness_companion_trust::hex(context.finish().as_ref())))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn store(quota: u64) -> (Arc<ArtifactStore>, PathBuf) {
        let dir = std::env::temp_dir().join(format!("harness-artifacts-{}", uuid::Uuid::new_v4()));
        (ArtifactStore::open_with_quota(&dir, quota).unwrap(), dir)
    }

    #[test]
    fn a_file_the_store_cannot_take_is_not_left_behind() {
        let (store, dir) = store(1024);
        let temp = dir.with_extension("finished");
        std::fs::write(&temp, b"recording").unwrap();
        std::fs::remove_dir_all(&dir).unwrap();
        let reservation = store.reserve(9).unwrap();
        let error = store.adopt_file(&temp, "video/mp4", ArtifactKind::Recording, true, 100, reservation).unwrap_err();
        assert_eq!(error.code, codes::STORAGE_LIMIT);
        assert!(!temp.exists() && !dir.exists());
        assert_eq!(store.used_bytes(), 0);
    }

    #[test]
    fn range_reads_are_bounded_and_digests_cover_the_whole_artifact() {
        let (store, dir) = store(1024);
        let meta = store.store_bytes(b"hello world", "text/plain", ArtifactKind::File, 100).unwrap();
        assert_eq!(meta.size, 11);
        assert_eq!(meta.sha256, harness_companion_trust::sha256_hex(b"hello world"));
        assert_eq!(store.read_range(&meta.id, 6, 100, 100).unwrap().0, b"world");
        assert_eq!(store.read_range(&meta.id, 11, 100, 100).unwrap().0, b"");
        assert_eq!(store.read_range(&meta.id, 12, 1, 100).unwrap_err().code, codes::INVALID_PARAMS);
        assert_eq!(store.read_range(&meta.id, 0, ARTIFACT_CHUNK_BYTES as u64 + 1, 100).unwrap_err().code, codes::INVALID_PARAMS);
        assert_eq!(store.read_range("nope", 0, 1, 100).unwrap_err().code, codes::ARTIFACT_UNKNOWN);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn quota_evicts_old_captures_only_and_refuses_otherwise() {
        let (store, dir) = store(100);
        let file = store.store_bytes(&[1u8; 40], "a/b", ArtifactKind::File, 1).unwrap();
        let capture = store.store_bytes(&[1u8; 40], "image/png", ArtifactKind::Capture, 2).unwrap();
        let fresh = store.store_bytes(&[1u8; 40], "image/png", ArtifactKind::Capture, 3).unwrap();
        assert_eq!(store.get(&capture.id, 3).unwrap_err().code, codes::ARTIFACT_EXPIRED, "the oldest capture made room");
        assert!(store.get(&fresh.id, 3).is_ok());
        assert_eq!(store.reserve(200).err().unwrap().code, codes::STORAGE_LIMIT);
        assert!(store.get(&file.id, 3).is_ok(), "an explicit file is never evicted");
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// A restart must not count bytes that are gone: the data file decides, not the record (which used to be
    /// rewritten as a tombstone, a write whose failure was ignored and left phantom quota behind).
    #[test]
    fn a_restart_treats_an_artifact_without_its_bytes_as_expired() {
        let (store, dir) = store(1024);
        let meta = store.store_bytes(&[7u8; 300], "a/b", ArtifactKind::Capture, 100).unwrap();
        std::fs::remove_file(dir.join(format!("{}.data", meta.id))).unwrap();
        let reopened = ArtifactStore::open_with_quota(&dir, 1024).unwrap();
        assert_eq!(reopened.get(&meta.id, 100).unwrap_err().code, codes::ARTIFACT_EXPIRED);
        assert_eq!(reopened.used_bytes(), 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Bytes that could not be removed still exist: they stay live and counted, and the refusal says why.
    #[cfg(unix)]
    #[test]
    fn an_eviction_that_cannot_remove_bytes_keeps_them_counted_and_says_so() {
        use std::os::unix::fs::PermissionsExt;
        let (store, dir) = store(100);
        let capture = store.store_bytes(&[1u8; 80], "image/png", ArtifactKind::Capture, 1).unwrap();
        std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o500)).unwrap();
        if std::fs::remove_file(dir.join(format!("{}.data", capture.id))).is_ok() {
            std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o700)).unwrap();
            let _ = std::fs::remove_dir_all(&dir);
            return; // root removes anything
        }
        let refused = store.reserve(50).err().unwrap();
        assert_eq!(refused.code, codes::STORAGE_LIMIT);
        assert!(refused.message.contains("could not be removed"), "{}", refused.message);
        assert!(store.get(&capture.id, 1).is_ok());
        assert_eq!(store.used_bytes(), 80);
        assert!(store.sweep(1 + ARTIFACT_RETENTION_SECONDS).is_err());
        assert!(store.get(&capture.id, 1).is_ok(), "a failed expiry keeps the bytes live for the next sweep");
        std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o700)).unwrap();
        store.sweep(1 + ARTIFACT_RETENTION_SECONDS).unwrap();
        assert_eq!(store.get(&capture.id, 1 + ARTIFACT_RETENTION_SECONDS).unwrap_err().code, codes::ARTIFACT_EXPIRED);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// A delete that cannot remove the bytes says so and leaves the artifact live and counted; once it can,
    /// repeating it finishes. (The original forgot the artifact first and ignored both removals, so the bytes
    /// stayed on disk uncounted until a restart.)
    #[cfg(unix)]
    #[test]
    fn a_delete_that_cannot_remove_the_bytes_fails_and_can_be_repeated() {
        use std::os::unix::fs::PermissionsExt;
        let (store, dir) = store(1024);
        let meta = store.store_bytes(&[3u8; 100], "a/b", ArtifactKind::File, 1).unwrap();
        std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o500)).unwrap();
        if std::fs::remove_file(dir.join(format!("{}.data", meta.id))).is_ok() {
            std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o700)).unwrap();
            let _ = std::fs::remove_dir_all(&dir);
            return; // root removes anything
        }
        let error = store.delete(&meta.id).unwrap_err();
        assert_eq!(error.code, codes::FILE_IO_ERROR);
        assert!(store.get(&meta.id, 1).is_ok(), "the bytes are still there, so the artifact is");
        assert_eq!(store.used_bytes(), 100);
        std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o700)).unwrap();
        store.delete(&meta.id).unwrap();
        assert_eq!(store.get(&meta.id, 1).unwrap_err().code, codes::ARTIFACT_UNKNOWN);
        assert_eq!(store.used_bytes(), 0);
        assert!(!dir.join(format!("{}.data", meta.id)).exists() && !dir.join(format!("{}.json", meta.id)).exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn reservations_count_and_release() {
        let (store, dir) = store(100);
        let held = store.reserve(90).unwrap();
        assert_eq!(store.reserve(20).err().unwrap().code, codes::STORAGE_LIMIT);
        drop(held);
        assert_eq!(store.used_bytes(), 0);
        assert!(store.reserve(100).is_ok());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn expiry_gives_artifact_expired_then_unknown_and_survives_restart() {
        let (store, dir) = store(1024);
        let meta = store.store_bytes(b"x", "a/b", ArtifactKind::File, 100).unwrap();
        store.sweep(100 + ARTIFACT_RETENTION_SECONDS).unwrap();
        assert_eq!(store.get(&meta.id, 100 + ARTIFACT_RETENTION_SECONDS).unwrap_err().code, codes::ARTIFACT_EXPIRED);
        assert_eq!(store.used_bytes(), 0);
        let reopened = ArtifactStore::open_with_quota(&dir, 1024).unwrap();
        assert_eq!(reopened.get(&meta.id, 100 + ARTIFACT_RETENTION_SECONDS).unwrap_err().code, codes::ARTIFACT_EXPIRED);
        reopened.sweep(100 + 2 * ARTIFACT_RETENTION_SECONDS).unwrap();
        assert_eq!(reopened.get(&meta.id, 100 + 2 * ARTIFACT_RETENTION_SECONDS).unwrap_err().code, codes::ARTIFACT_UNKNOWN);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
