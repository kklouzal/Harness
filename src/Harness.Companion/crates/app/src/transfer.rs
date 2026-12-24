//! Inbound artifact writes, the reverse direction of `artifact.read` (spec 16.1, 16.2): bounded
//! transfers, contiguous offsets and a final digest before the atomic rename into place.
use crate::artifacts::{ArtifactStore, Reservation};
use crate::failure::{CallError, codes, invalid};
use harness_companion_protocol::{ArtifactChunkHeader, ArtifactWriteBeginParams, WriteResult};
use std::collections::HashMap;
use std::io::Write;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

const MAX_CONCURRENT_INBOUND: usize = 4;

struct Inbound {
    target: PathBuf,
    temp: PathBuf,
    /// Why the disk could not take it, once it has refused a chunk.
    file: Result<std::fs::File, CallError>,
    size: u64,
    next_offset: u64,
    digest: ring::digest::Context,
    sha256: String,
    expected_current: Option<String>,
    _reservation: Reservation,
}

/// One connection's inbound transfers. Dropped transfers remove their temp files.
#[derive(Default)]
pub struct InboundTransfers {
    transfers: Mutex<HashMap<[u8; 16], Inbound>>,
}

#[derive(Debug, PartialEq, Eq)]
pub enum ChunkError {
    UnknownTransfer,
    OutOfOrder,
    PastEnd,
}

pub fn parse_transfer_id(text: &str) -> Result<[u8; 16], CallError> {
    uuid::Uuid::parse_str(text).map(|u| *u.as_bytes()).map_err(|_| invalid("transfer_id is not a UUID."))
}

impl InboundTransfers {
    pub fn begin(&self, params: &ArtifactWriteBeginParams, artifacts: &Arc<ArtifactStore>) -> Result<(), CallError> {
        let id = parse_transfer_id(&params.transfer_id)?;
        if params.size < 0 {
            return Err(invalid("size is negative."));
        }
        if params.sha256.len() != 64 || !params.sha256.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err(invalid("sha256 is not a SHA-256 digest."));
        }
        let target = PathBuf::from(&params.path);
        if !target.is_absolute() {
            return Err(CallError::new(codes::PATH_INVALID, format!("{} is not an absolute path.", target.display())));
        }
        let target = crate::files::write_target(&target)?;
        // With no expected digest this creates: an existing file is replaced only against its digest.
        crate::files::check_preconditions(&target, params.expected_sha256.as_deref(), params.expected_sha256.is_none())?;
        let mut transfers = self.transfers.lock().expect("transfers lock");
        if transfers.contains_key(&id) {
            return Err(invalid("This transfer is already open."));
        }
        if transfers.len() >= MAX_CONCURRENT_INBOUND {
            return Err(CallError::temporary(codes::OVERLOAD, format!("At most {MAX_CONCURRENT_INBOUND} inbound transfers run at once.")));
        }
        let reservation = artifacts.reserve(params.size as u64)?;
        let temp = crate::files::temp_beside(&target, params.create_under.as_deref())?;
        let file = crate::files::create_temp(&temp, &target).map_err(|e| CallError::new(codes::FILE_IO_ERROR, format!("{}: {e}", temp.display())))?;
        transfers.insert(id, Inbound {
            target,
            temp,
            file: Ok(file),
            size: params.size as u64,
            next_offset: 0,
            digest: ring::digest::Context::new(&ring::digest::SHA256),
            sha256: params.sha256.to_ascii_lowercase(),
            expected_current: params.expected_sha256.clone(),
            _reservation: reservation,
        });
        Ok(())
    }

    /// Whether any transfer is open. None of its calls is in flight while its chunks arrive.
    pub fn any_open(&self) -> bool {
        !self.transfers.lock().expect("transfers lock").is_empty()
    }

    /// Validates a framed chunk against its transfer, writes it and returns the new contiguous end. A chunk the disk
    /// refuses has still arrived: its transfer fails when it ends, and the connection, with every job on it, carries on.
    pub fn accept_chunk(&self, header: &ArtifactChunkHeader, payload: &[u8]) -> Result<u64, ChunkError> {
        let mut transfers = self.transfers.lock().expect("transfers lock");
        let inbound = transfers.get_mut(&header.transfer_id).ok_or(ChunkError::UnknownTransfer)?;
        if header.offset != inbound.next_offset {
            return Err(ChunkError::OutOfOrder);
        }
        if header.offset + u64::from(header.length) > inbound.size {
            return Err(ChunkError::PastEnd);
        }
        if let Ok(file) = &mut inbound.file {
            if let Err(e) = file.write_all(payload) {
                // Closed before it is removed, which Windows requires, and at once: a full disk needs the room.
                inbound.file = Err(CallError::new(codes::FILE_IO_ERROR, format!("{}: {e}", inbound.target.display())));
                let _ = std::fs::remove_file(&inbound.temp);
            }
            inbound.digest.update(payload);
        }
        inbound.next_offset += u64::from(header.length);
        Ok(inbound.next_offset)
    }

    /// Verifies size and digest, then replaces the target atomically (spec 16.2).
    pub fn end(&self, transfer_id: &str) -> Result<WriteResult, CallError> {
        let id = parse_transfer_id(transfer_id)?;
        let inbound = self.transfers.lock().expect("transfers lock").remove(&id).ok_or_else(|| CallError::new(codes::ARTIFACT_UNKNOWN, "No such open transfer."))?;
        let Inbound { target, temp, file, size, next_offset, digest, sha256, expected_current, .. } = inbound;
        let finish = (|| {
            let file = file?;
            if next_offset != size {
                return Err(CallError::new(codes::MEDIA_INCOMPLETE, format!("{next_offset} of {size} bytes arrived.")));
            }
            let actual = harness_companion_trust::hex(digest.finish().as_ref());
            if actual != sha256 {
                return Err(CallError::new(codes::DIGEST_MISMATCH, format!("The transfer's SHA-256 is {actual}, not {sha256}.")));
            }
            file.sync_all().map_err(|e| CallError::new(codes::FILE_IO_ERROR, e.to_string()))?;
            drop(file);
            // The file may have changed while the transfer ran.
            crate::files::check_preconditions(&target, expected_current.as_deref(), expected_current.is_none())?;
            crate::files::publish(&temp, &target, expected_current.is_none())?;
            Ok(WriteResult { path: target.display().to_string(), size: size as i64, sha256: actual })
        })();
        if finish.is_err() {
            let _ = std::fs::remove_file(&temp);
        }
        finish
    }

    /// Abandons one transfer Harness gave up on, so it does not hold a slot and quota until the
    /// connection ends. Idempotent, because Harness cannot know how far begin got.
    pub fn abort(&self, transfer_id: &str) -> Result<(), CallError> {
        let id = parse_transfer_id(transfer_id)?;
        if let Some(inbound) = self.transfers.lock().expect("transfers lock").remove(&id) {
            let _ = std::fs::remove_file(&inbound.temp);
        }
        Ok(())
    }

    /// Abandons everything on disconnect (spec 16.2).
    pub fn abort_all(&self) {
        let drained: Vec<Inbound> = self.transfers.lock().expect("transfers lock").drain().map(|(_, v)| v).collect();
        for inbound in drained {
            let _ = std::fs::remove_file(&inbound.temp);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::artifacts::ArtifactStore;
    use harness_companion_protocol::ArtifactFrameError;

    fn setup() -> (PathBuf, Arc<ArtifactStore>, InboundTransfers) {
        let dir = std::env::temp_dir().join(format!("harness-transfer-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        let artifacts = ArtifactStore::open_with_quota(&dir.join("store"), 4096).unwrap();
        (dir, artifacts, InboundTransfers::default())
    }

    fn begin_params(path: &std::path::Path, data: &[u8]) -> ArtifactWriteBeginParams {
        ArtifactWriteBeginParams {
            transfer_id: "00000000-0000-4000-8000-000000000001".into(),
            path: path.display().to_string(),
            size: data.len() as i64,
            sha256: harness_companion_trust::sha256_hex(data),
            expected_sha256: None,
            create_under: None,
        }
    }

    #[test]
    fn an_existing_file_is_replaced_only_against_its_digest() {
        let dir = std::env::temp_dir().join(format!("harness-transfer-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        let target = dir.join("file.txt");
        std::fs::write(&target, b"old").unwrap();
        let artifacts = ArtifactStore::open(&dir.join("artifacts")).unwrap();
        let transfers = InboundTransfers::default();
        let refused = transfers.begin(&begin_params(&target, b"new"), &artifacts).unwrap_err();
        assert_eq!(refused.code, codes::FILE_CHANGED);
        assert_eq!(std::fs::read(&target).unwrap(), b"old");

        let mut replacing = begin_params(&target, b"new");
        replacing.expected_sha256 = Some(harness_companion_trust::sha256_hex(b"old"));
        transfers.begin(&replacing, &artifacts).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
    }

    fn frame(offset: u64, payload: &[u8]) -> Vec<u8> {
        let id = parse_transfer_id("00000000-0000-4000-8000-000000000001").unwrap();
        let header = ArtifactChunkHeader { version: harness_companion_protocol::REVISION as u8, transfer_id: id, offset, length: payload.len() as u32 };
        let mut out = header.encode().to_vec();
        out.extend_from_slice(payload);
        out
    }

    fn feed(inbound: &InboundTransfers, message: &[u8]) -> Result<u64, ChunkError> {
        let (header, payload) = ArtifactChunkHeader::parse(message).unwrap();
        inbound.accept_chunk(&header, payload)
    }

    #[test]
    fn contiguous_chunks_publish_atomically_after_the_digest_checks() {
        let (dir, artifacts, inbound) = setup();
        let target = dir.join("out.bin");
        inbound.begin(&begin_params(&target, b"hello world"), &artifacts).unwrap();
        assert_eq!(feed(&inbound, &frame(0, b"hello ")).unwrap(), 6);
        assert!(!target.exists(), "nothing is visible until the end");
        assert_eq!(feed(&inbound, &frame(0, b"x")).unwrap_err(), ChunkError::OutOfOrder);
        assert_eq!(feed(&inbound, &frame(6, b"world and more")).unwrap_err(), ChunkError::PastEnd);
        assert_eq!(feed(&inbound, &frame(6, b"world")).unwrap(), 11);
        let result = inbound.end("00000000-0000-4000-8000-000000000001").unwrap();
        assert_eq!(result.size, 11);
        assert_eq!(std::fs::read(&target).unwrap(), b"hello world");
        assert_eq!(artifacts.used_bytes(), 0, "the reservation ended with the transfer");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn wrong_digest_or_short_transfer_publishes_nothing() {
        let (dir, artifacts, inbound) = setup();
        let target = dir.join("out.bin");
        let mut params = begin_params(&target, b"hello");
        params.sha256 = harness_companion_trust::sha256_hex(b"other");
        inbound.begin(&params, &artifacts).unwrap();
        feed(&inbound, &frame(0, b"hello")).unwrap();
        assert_eq!(inbound.end(&params.transfer_id).unwrap_err().code, codes::DIGEST_MISMATCH);
        assert!(!target.exists());

        let params = begin_params(&target, b"hello");
        inbound.begin(&params, &artifacts).unwrap();
        feed(&inbound, &frame(0, b"he")).unwrap();
        assert_eq!(inbound.end(&params.transfer_id).unwrap_err().code, codes::MEDIA_INCOMPLETE);
        assert!(!target.exists());
        assert_eq!(std::fs::read_dir(&dir).unwrap().filter(|e| e.as_ref().unwrap().file_name().to_string_lossy().ends_with(".tmp")).count(), 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_chunk_the_disk_refuses_fails_its_transfer_at_the_end_and_nothing_else() {
        let (dir, artifacts, inbound) = setup();
        let target = dir.join("out.bin");
        let params = begin_params(&target, b"hello world");
        inbound.begin(&params, &artifacts).unwrap();
        // A handle that cannot be written, as a full disk cannot.
        for transfer in inbound.transfers.lock().unwrap().values_mut() {
            transfer.file = Ok(std::fs::File::open(&transfer.temp).unwrap());
        }
        assert_eq!(feed(&inbound, &frame(0, b"hello ")).unwrap(), 6);
        assert_eq!(std::fs::read_dir(&dir).unwrap().filter(|e| e.as_ref().unwrap().path().is_file()).count(), 0, "its space is free at once");
        assert_eq!(feed(&inbound, &frame(6, b"world")).unwrap(), 11);
        let error = inbound.end(&params.transfer_id).unwrap_err();
        assert_eq!(error.code, codes::FILE_IO_ERROR);
        assert!(error.message.contains("out.bin"), "{}", error.message);
        assert!(!target.exists() && !inbound.any_open());
        assert_eq!(artifacts.used_bytes(), 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn disconnect_abandons_transfers_and_quota_is_enforced() {
        let (dir, artifacts, inbound) = setup();
        let target = dir.join("out.bin");
        let params = begin_params(&target, b"hello");
        inbound.begin(&params, &artifacts).unwrap();
        inbound.abort_all();
        assert_eq!(artifacts.used_bytes(), 0);
        assert!(inbound.end(&params.transfer_id).is_err());
        let mut large = begin_params(&target, b"hello");
        large.size = 8192;
        assert_eq!(inbound.begin(&large, &artifacts).unwrap_err().code, codes::STORAGE_LIMIT);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a47_malformed_frames_are_rejected_before_any_use() {
        assert_eq!(ArtifactChunkHeader::parse(&[1u8; 10]).unwrap_err(), ArtifactFrameError::Truncated);
        let mut bad_version = frame(0, b"x");
        bad_version[0] = 9;
        assert_eq!(ArtifactChunkHeader::parse(&bad_version).unwrap_err(), ArtifactFrameError::Version(9));
        let mut lying = frame(0, b"abc");
        lying[28] = 2;
        assert!(matches!(ArtifactChunkHeader::parse(&lying).unwrap_err(), ArtifactFrameError::LengthMismatch { .. }));
        let mut huge = frame(0, b"");
        huge[25..29].copy_from_slice(&u32::MAX.to_be_bytes());
        assert!(matches!(ArtifactChunkHeader::parse(&huge).unwrap_err(), ArtifactFrameError::TooLarge(_)));
    }
}
