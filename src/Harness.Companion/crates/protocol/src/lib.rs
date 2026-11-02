//! Wire definitions shared with Harness. `generated.rs` comes from `protocol/protocol.json`
//! through `scripts/generate-companion-protocol.mjs`; do not edit it by hand.
mod generated;
pub use generated::*;

/// Fixed header of a binary artifact message (spec section 16.2):
/// version (1), transfer UUID (16), big-endian offset (8), big-endian length (4), then payload.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ArtifactChunkHeader {
    pub version: u8,
    pub transfer_id: [u8; 16],
    pub offset: u64,
    pub length: u32,
}

#[derive(Debug, thiserror::Error, PartialEq, Eq)]
pub enum ArtifactFrameError {
    #[error("binary message shorter than the artifact header")]
    Truncated,
    #[error("unsupported artifact frame version {0}")]
    Version(u8),
    #[error("artifact payload of {0} bytes exceeds the chunk limit")]
    TooLarge(u32),
    #[error("declared length {declared} does not match payload length {actual}")]
    LengthMismatch { declared: u32, actual: usize },
}

impl ArtifactChunkHeader {
    pub const LEN: usize = ARTIFACT_HEADER_BYTES as usize;

    pub fn encode(&self) -> [u8; Self::LEN] {
        let mut out = [0u8; Self::LEN];
        out[0] = self.version;
        out[1..17].copy_from_slice(&self.transfer_id);
        out[17..25].copy_from_slice(&self.offset.to_be_bytes());
        out[25..29].copy_from_slice(&self.length.to_be_bytes());
        out
    }

    /// Validates the whole message before any payload is used.
    pub fn parse(message: &[u8]) -> Result<(Self, &[u8]), ArtifactFrameError> {
        if message.len() < Self::LEN {
            return Err(ArtifactFrameError::Truncated);
        }
        if message[0] != REVISION as u8 {
            return Err(ArtifactFrameError::Version(message[0]));
        }
        let mut transfer_id = [0u8; 16];
        transfer_id.copy_from_slice(&message[1..17]);
        let offset = u64::from_be_bytes(message[17..25].try_into().expect("slice is 8 bytes"));
        let length = u32::from_be_bytes(message[25..29].try_into().expect("slice is 4 bytes"));
        if i64::from(length) > ARTIFACT_CHUNK_BYTES {
            return Err(ArtifactFrameError::TooLarge(length));
        }
        let payload = &message[Self::LEN..];
        if payload.len() != length as usize {
            return Err(ArtifactFrameError::LengthMismatch { declared: length, actual: payload.len() });
        }
        Ok((Self { version: message[0], transfer_id, offset, length }, payload))
    }
}
