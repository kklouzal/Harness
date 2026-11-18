//! One error shape for every local and remote failure: a stable code from the protocol, a message
//! for a person, and whether retrying can help (spec 19).
pub use harness_companion_protocol::errors as codes;
use harness_companion_protocol::ErrorBody;

#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
#[error("{code}: {message}")]
pub struct Failure {
    pub code: String,
    pub message: String,
    pub retryable: bool,
}

impl Failure {
    pub fn new(code: &str, message: impl Into<String>) -> Self {
        Self { code: code.to_string(), message: message.into(), retryable: false }
    }

    pub fn retryable(code: &str, message: impl Into<String>) -> Self {
        Self { code: code.to_string(), message: message.into(), retryable: true }
    }

    /// Persistence or filesystem trouble in the companion's own state.
    pub fn io(what: &str, error: impl std::fmt::Display) -> Self {
        Self::new(codes::FILE_IO_ERROR, format!("{what}: {error}"))
    }
}

/// A failed RPC. `partial` carries structured progress for a batch or job.
#[derive(Debug, Clone)]
pub struct CallError {
    pub code: &'static str,
    pub message: String,
    pub may_have_executed: bool,
    pub retryable: bool,
    pub partial: Option<serde_json::Value>,
    /// The SHA-256 of an existing file a write refused to replace, so the caller can retry against it.
    pub current_sha256: Option<String>,
}

impl CallError {
    pub fn new(code: &'static str, message: impl Into<String>) -> Self {
        Self { code, message: message.into(), may_have_executed: false, retryable: false, partial: None, current_sha256: None }
    }

    pub fn temporary(code: &'static str, message: impl Into<String>) -> Self {
        Self { retryable: true, ..Self::new(code, message) }
    }

    pub fn executed(mut self) -> Self {
        self.may_have_executed = true;
        self
    }

    pub fn body(&self) -> ErrorBody {
        ErrorBody {
            code: self.code.to_string(),
            message: self.message.clone(),
            may_have_executed: self.may_have_executed,
            retryable: self.retryable,
            current_sha256: self.current_sha256.clone(),
        }
    }
}

impl From<harness_companion_desktop::DesktopError> for CallError {
    fn from(error: harness_companion_desktop::DesktopError) -> Self {
        let harness_companion_desktop::DesktopError::Failed { code, message } = error;
        Self::new(code, message)
    }
}

pub fn invalid(message: impl Into<String>) -> CallError {
    CallError::new(codes::INVALID_PARAMS, message)
}
