// Generated from src/Harness.Companion/protocol/protocol.json by scripts/generate-companion-protocol.mjs; do not edit.
use serde::{Deserialize, Serialize};

pub const REVISION: i32 = 1;
pub const MINIMUM_REVISION: i32 = 1;
pub const HEARTBEAT_SECONDS: i64 = 10;
pub const LIVENESS_SECONDS: i64 = 30;
pub const IDENTITY_PROBE_SECONDS: i64 = 5;
pub const RECONNECT_MIN_SECONDS: i64 = 1;
pub const RECONNECT_MAX_SECONDS: i64 = 30;
pub const RECONNECT_RESET_SECONDS: i64 = 60;
pub const CONTROL_MESSAGE_BYTES: i64 = 262144;
pub const ARTIFACT_CHUNK_BYTES: i64 = 262144;
pub const ARTIFACT_OUTSTANDING_BYTES: i64 = 4194304;
pub const ARTIFACT_HEADER_BYTES: i64 = 29;
pub const ARTIFACT_STORAGE_BYTES: i64 = 1073741824;
pub const ARTIFACT_RETENTION_SECONDS: i64 = 86400;
pub const MANAGED_JOBS: i64 = 4;
pub const JOB_RUNTIME_MAX_MS: i64 = 3600000;
pub const OUTPUT_RETAINED_DEFAULT_BYTES: i64 = 8388608;
pub const OUTPUT_RETAINED_MAX_BYTES: i64 = 33554432;
pub const PROCESS_CHUNK_BYTES: i64 = 65536;
pub const PROCESS_SPAWN_ARGS_BYTES: i64 = 65536;
pub const RPC_TIMEOUT_DEFAULT_MS: i64 = 15000;
pub const RPC_TIMEOUT_MAX_MS: i64 = 120000;
pub const PENDING_CALLS: i64 = 32;
pub const DESKTOP_KEEPALIVE_SECONDS: i64 = 10;
pub const DESKTOP_LEASE_SECONDS: i64 = 120;
pub const DESKTOP_BATCH_ACTIONS: i64 = 64;
pub const CLICK_COUNT_MAX: i64 = 3;
pub const DRAG_POINTS_MAX: i64 = 1024;
pub const DRAG_DURATION_MS_MAX: i64 = 10000;
pub const HOLD_MS_MAX: i64 = 10000;
pub const WAIT_MS_MAX: i64 = 30000;
pub const SCROLL_TICKS_MAX: i64 = 1000;
pub const SCROLL_PIXELS_MAX: i64 = 100000;
pub const DESKTOP_TEXT_BYTES: i64 = 61440;
pub const TEXT_TYPE_THRESHOLD_BYTES: i64 = 4096;
pub const FILE_READ_BYTES_MAX: i64 = 131072;
pub const FILE_WRITE_BYTES_MAX: i64 = 184320;
pub const FILE_LIST_ENTRIES_MAX: i64 = 10000;
pub const FILE_SEARCH_MATCHES_MAX: i64 = 2000;
pub const RECORDING_SECONDS_MAX: i64 = 60;
pub const RECORDING_FPS_MAX: i64 = 15;
pub const RECORDING_WIDTH_MAX: i64 = 1920;
pub const RECORDING_HEIGHT_MAX: i64 = 1080;
pub const RECORDING_BYTES_MAX: i64 = 268435456;
pub const CANCEL_GRACE_SECONDS: i64 = 3;
pub const SHUTDOWN_DEADLINE_SECONDS: i64 = 5;
pub const JOB_CANCEL_REQUESTED_REASON: &str = "Cancelled.";
pub const LEAF_RENEW_BEFORE_DAYS: i64 = 30;
pub const UPDATE_CHECK_SECONDS: i64 = 21600;
pub const UPDATE_HEALTH_SECONDS: i64 = 120;
pub const UPDATE_IDLE_SECONDS: i64 = 60;
pub const UPDATE_DRAIN_AFTER_SECONDS: i64 = 7200;
pub const ACTIVITY_EVENTS: i64 = 200;
pub const ACTIVITY_OUTPUT_BYTES: i64 = 65536;
pub const ACTIVITY_TEXT_CHARS: i64 = 80;
pub const TRUST_DOC_BYTES: i64 = 65536;
pub const TRUST_SPOOL_FILES: i64 = 256;
pub const TRUST_HELPER_CONTRACT: i64 = 1;
pub const NOTIFICATIONS_CAPABILITY: &str = "notifications";
pub const NOTIFICATION_TEXT_CHARS: i64 = 200;

pub mod errors {
    pub const PROTOCOL_UNSUPPORTED: &str = "protocol_unsupported";
    pub const IDENTITY_CONFLICT: &str = "identity_conflict";
    pub const REGISTRATION_REMOVED: &str = "registration_removed";
    pub const REGISTRATION_REQUIRED: &str = "registration_required";
    pub const REQUEST_EXPIRED: &str = "request_expired";
    pub const REQUEST_TOO_LARGE: &str = "request_too_large";
    pub const DUPLICATE_ID_CONFLICT: &str = "duplicate_id_conflict";
    pub const CANCELLED: &str = "cancelled";
    pub const OUTCOME_UNKNOWN: &str = "outcome_unknown";
    pub const RESULT_EXPIRED: &str = "result_expired";
    pub const OVERLOAD: &str = "overload";
    pub const UNKNOWN_METHOD: &str = "unknown_method";
    pub const INVALID_PARAMS: &str = "invalid_params";
    pub const DEVICE_STOPPED_BY_USER: &str = "device_stopped_by_user";
    pub const DEVICE_UPDATING: &str = "device_updating";
    pub const CAPABILITY_MISSING: &str = "capability_missing";
    pub const PERMISSION_REQUIRED: &str = "permission_required";
    pub const NO_INTERACTIVE_DESKTOP: &str = "no_interactive_desktop";
    pub const DESKTOP_BUSY: &str = "desktop_busy";
    pub const DESKTOP_SESSION_INVALID: &str = "desktop_session_invalid";
    pub const DISPLAY_CHANGED: &str = "display_changed";
    pub const COORDINATES_INVALID: &str = "coordinates_invalid";
    pub const FRAME_UNKNOWN: &str = "frame_unknown";
    pub const INPUT_FAILED: &str = "input_failed";
    pub const EXECUTABLE_MISSING: &str = "executable_missing";
    pub const CWD_INVALID: &str = "cwd_invalid";
    pub const JOB_LIMIT: &str = "job_limit";
    pub const JOB_UNKNOWN: &str = "job_unknown";
    pub const OUTPUT_TRUNCATED: &str = "output_truncated";
    pub const TERMINATION_FAILED: &str = "termination_failed";
    pub const PATH_NOT_FOUND: &str = "path_not_found";
    pub const PATH_INVALID: &str = "path_invalid";
    pub const PATH_IS_DIRECTORY: &str = "path_is_directory";
    pub const FILE_TOO_LARGE: &str = "file_too_large";
    pub const FILE_CHANGED: &str = "file_changed";
    pub const FILE_IO_ERROR: &str = "file_io_error";
    pub const ARTIFACT_UNKNOWN: &str = "artifact_unknown";
    pub const ARTIFACT_EXPIRED: &str = "artifact_expired";
    pub const STORAGE_LIMIT: &str = "storage_limit";
    pub const RECORDING_FAILED: &str = "recording_failed";
    pub const RECORDING_BUSY: &str = "recording_busy";
    pub const MEDIA_INCOMPLETE: &str = "media_incomplete";
    pub const DIGEST_MISMATCH: &str = "digest_mismatch";
    pub const SETUP_EXPIRED: &str = "setup_expired";
    pub const SETUP_INVALID: &str = "setup_invalid";
    pub const WRONG_INSTANCE: &str = "wrong_instance";
    pub const ENROLLMENT_CONFLICT: &str = "enrollment_conflict";
    pub const ENROLLMENT_REVOKED: &str = "enrollment_revoked";
    pub const ISSUANCE_PENDING: &str = "issuance_pending";
    pub const KEY_UNAVAILABLE: &str = "key_unavailable";
    pub const CERTIFICATE_INVALID: &str = "certificate_invalid";
    pub const CERTIFICATE_EXPIRED: &str = "certificate_expired";
    pub const CLOCK_ERROR: &str = "clock_error";
    pub const PROOF_INVALID: &str = "proof_invalid";
    pub const CHALLENGE_EXPIRED: &str = "challenge_expired";
    pub const RENEWAL_CONFLICT: &str = "renewal_conflict";
    pub const SERVER_UNTRUSTED: &str = "server_untrusted";
    pub const HOSTNAME_MISMATCH: &str = "hostname_mismatch";
    pub const SERVER_UNREACHABLE: &str = "server_unreachable";
    pub const TRUST_APPROVAL_REQUIRED: &str = "trust_approval_required";
    pub const TRUST_REPAIR_REQUIRED: &str = "trust_repair_required";
    pub const TRUST_HELPER_OUTDATED: &str = "trust_helper_outdated";
    pub const ROOT_TRANSITION_BLOCKED: &str = "root_transition_blocked";
    pub const UPDATE_FAILED: &str = "update_failed";
    pub const UPDATE_BLOCKED: &str = "update_blocked";
    pub const UPDATE_UNAVAILABLE: &str = "update_unavailable";
}

pub mod methods {
    pub const DESKTOP_DESCRIBE: &str = "desktop.describe";
    pub const DESKTOP_ACQUIRE: &str = "desktop.acquire";
    pub const DESKTOP_KEEPALIVE: &str = "desktop.keepalive";
    pub const DESKTOP_RELEASE: &str = "desktop.release";
    pub const DESKTOP_CAPTURE: &str = "desktop.capture";
    pub const DESKTOP_PERFORM: &str = "desktop.perform";
    pub const PROCESS_START: &str = "process.start";
    pub const PROCESS_INSPECT: &str = "process.inspect";
    pub const PROCESS_STDIN: &str = "process.stdin";
    pub const PROCESS_RESIZE: &str = "process.resize";
    pub const PROCESS_CANCEL: &str = "process.cancel";
    pub const CALL_INSPECT: &str = "call.inspect";
    pub const FILE_STAT: &str = "file.stat";
    pub const FILE_READ: &str = "file.read";
    pub const FILE_LIST: &str = "file.list";
    pub const FILE_SEARCH: &str = "file.search";
    pub const FILE_WRITE: &str = "file.write";
    pub const RECORDING_START: &str = "recording.start";
    pub const RECORDING_INSPECT: &str = "recording.inspect";
    pub const RECORDING_STOP: &str = "recording.stop";
    pub const ARTIFACT_READ: &str = "artifact.read";
    pub const ARTIFACT_FROM_PATH: &str = "artifact.from_path";
    pub const ARTIFACT_DELETE: &str = "artifact.delete";
    pub const ARTIFACT_WRITE_BEGIN: &str = "artifact.write_begin";
    pub const ARTIFACT_WRITE_END: &str = "artifact.write_end";
    pub const ARTIFACT_WRITE_ABORT: &str = "artifact.write_abort";
}

pub const EFFECTFUL_METHODS: &[&str] = &["desktop.acquire", "desktop.release", "desktop.perform", "process.start", "process.stdin", "process.resize", "process.cancel", "file.write", "recording.start", "recording.stop", "artifact.delete", "artifact.write_begin", "artifact.write_end"];

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Origin {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub conversation: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Shell {
    pub name: String,
    pub path: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct DesktopReadiness {
    pub ready: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backend: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ServerCertSeen {
    pub serial: String,
    pub not_after: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct UpdateState {
    pub state: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TrustState {
    pub generation: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub successor_root_installed: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub successor_credential_in_use: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct UpdateOffer {
    pub version: String,
    pub sha256: String,
    pub size: i64,
    pub format: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ErrorBody {
    pub code: String,
    pub message: String,
    pub may_have_executed: bool,
    pub retryable: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub current_sha256: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Display {
    pub id: String,
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
    pub scale: f64,
    pub rotation: i32,
    pub primary: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct DescribeResult {
    pub displays: Vec<Display>,
    pub generation: i64,
    pub ready: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub backend: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    pub buttons: Vec<String>,
    pub scroll_units: Vec<String>,
    pub text_methods: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AcquireResult {
    pub desktop_session_id: String,
    pub lease_seconds: i32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SessionParams {
    pub desktop_session_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CaptureParams {
    pub desktop_session_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_x: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_y: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_width: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_height: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_width: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_height: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_bytes: Option<i64>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CaptureResult {
    pub frame_id: String,
    pub display_id: String,
    pub display_generation: i64,
    pub captured_at: String,
    pub width: i32,
    pub height: i32,
    pub mime_type: String,
    pub artifact_id: String,
    pub size: i64,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Point {
    pub x: i32,
    pub y: i32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Action {
    pub op: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub x: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub y: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub button: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub count: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub modifiers: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub path: Option<Vec<Point>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub duration_ms: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dx: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub dy: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub unit: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub text: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub method: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub keys: Option<Vec<String>>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PerformParams {
    pub desktop_session_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub frame_id: Option<String>,
    pub actions: Vec<Action>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub capture_after: Option<CaptureParams>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PerformResult {
    pub completed: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub failed_index: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<ErrorBody>,
    pub notes: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub capture: Option<CaptureResult>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct StartParams {
    pub executable: String,
    pub args: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cwd: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub env: Option<std::collections::BTreeMap<String, String>>,
    pub runtime_timeout_ms: i64,
    pub output_limit_bytes: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pty_rows: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pty_columns: Option<i32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct StartResult {
    pub job_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pid: Option<i64>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct InspectParams {
    pub job_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub stdout_offset: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub stderr_offset: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_bytes: Option<i32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct StreamChunk {
    pub data_b64: String,
    pub offset: i64,
    pub next_offset: i64,
    pub earliest_offset: i64,
    pub truncated: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct InspectResult {
    pub state: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exit_code: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub signal: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    pub stdout: StreamChunk,
    pub stderr: StreamChunk,
    pub started_at: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub finished_at: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct StdinParams {
    pub job_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub data_b64: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub eof: Option<bool>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ResizeParams {
    pub job_id: String,
    pub rows: i32,
    pub columns: i32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct JobParams {
    pub job_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CallInspectParams {
    pub call_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CallInspectResult {
    pub state: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub status: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub result: Option<serde_json::Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<ErrorBody>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub job_id: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct StatParams {
    pub path: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct StatResult {
    pub path: String,
    pub kind: String,
    pub size: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub modified_at: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ReadParams {
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub offset: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_bytes: Option<i32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ReadResult {
    pub path: String,
    pub data_b64: String,
    pub offset: i64,
    pub size: i64,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ListParams {
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_entries: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub recursive: Option<bool>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ListEntry {
    pub path: String,
    pub kind: String,
    pub size: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ListResult {
    pub entries: Vec<ListEntry>,
    pub truncated: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SearchParams {
    pub path: String,
    pub pattern: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub regex: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub glob: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_matches: Option<i32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SearchMatch {
    pub path: String,
    pub line: i64,
    pub text: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SearchResult {
    pub matches: Vec<SearchMatch>,
    pub truncated: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WriteParams {
    pub path: String,
    pub data_b64: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub create_only: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub create_under: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WriteResult {
    pub path: String,
    pub size: i64,
    pub sha256: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RecordingStartParams {
    pub desktop_session_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_x: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_y: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_width: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub crop_height: Option<i32>,
    pub seconds: i32,
    pub fps: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_width: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub max_height: Option<i32>,
    pub byte_cap: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RecordingStartResult {
    pub recording_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RecordingParams {
    pub recording_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RecordingResult {
    pub recording_id: String,
    pub state: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub artifact_id: Option<String>,
    pub size: i64,
    pub seconds: f64,
    pub width: i32,
    pub height: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mime_type: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactReadParams {
    pub artifact_id: String,
    pub offset: i64,
    pub length: i32,
    pub transfer_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactReadResult {
    pub transfer_id: String,
    pub offset: i64,
    pub length: i32,
    pub total: i64,
    pub sha256: String,
    pub mime_type: String,
    pub complete: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactFromPathParams {
    pub path: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactInfo {
    pub artifact_id: String,
    pub size: i64,
    pub sha256: String,
    pub mime_type: String,
    pub expires_at: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactDeleteParams {
    pub artifact_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactWriteBeginParams {
    pub transfer_id: String,
    pub path: String,
    pub size: i64,
    pub sha256: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub create_under: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactWriteEndParams {
    pub transfer_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HelloFrame {
    pub protocol_min: i32,
    pub protocol_max: i32,
    pub hostname: String,
    pub os: String,
    pub os_version: String,
    pub arch: String,
    pub version: String,
    pub capabilities: Vec<String>,
    pub desktop: DesktopReadiness,
    pub shells: Vec<Shell>,
    pub credential_serial: String,
    pub trust: TrustState,
    pub server_cert: ServerCertSeen,
    pub agent_stopped: bool,
    pub update: UpdateState,
    pub home: String,
    pub companion_url: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_notification_id: Option<i64>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WelcomeFrame {
    pub session_id: String,
    pub protocol: i32,
    pub heartbeat_seconds: i32,
    pub liveness_seconds: i32,
    pub companion_url: String,
    pub trust_generation: i64,
    pub trust_phase: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub update: Option<UpdateOffer>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub harness_url: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct RefusedFrame {
    pub code: String,
    pub message: String,
    pub retryable: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HeartbeatFrame {
    pub seq: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct HeartbeatAckFrame {
    pub seq: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CallFrame {
    pub protocol: i32,
    pub session_id: String,
    pub call_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub run_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub origin: Option<Origin>,
    pub method: String,
    pub expires_at: String,
    pub timeout_ms: i64,
    pub params: serde_json::Value,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ResultFrame {
    pub call_id: String,
    pub status: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub result: Option<serde_json::Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<ErrorBody>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CancelFrame {
    pub call_id: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct JobStateFrame {
    pub job_id: String,
    pub state: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exit_code: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub signal: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct DeviceStateFrame {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hostname: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub desktop: Option<DesktopReadiness>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_stopped: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub update: Option<UpdateState>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub trust: Option<TrustState>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub companion_url_ack: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub companion_url_error: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub server_cert: Option<ServerCertSeen>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct DesktopLostFrame {
    pub desktop_session_id: String,
    pub reason: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ArtifactAckFrame {
    pub transfer_id: String,
    pub next_offset: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NotificationFrame {
    pub event_id: i64,
    pub kind: String,
    pub conversation_id: String,
    pub conversation_title: String,
    pub agent_name: String,
    pub created_at: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub heartbeat: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub approval: Option<bool>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct MissedNotificationsFrame {
    pub last_event_id: i64,
    pub needs_input: i32,
    pub turn_completed: i32,
    pub turn_failed: i32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum Frame {
    Hello(HelloFrame),
    Welcome(WelcomeFrame),
    Refused(RefusedFrame),
    Heartbeat(HeartbeatFrame),
    HeartbeatAck(HeartbeatAckFrame),
    Call(CallFrame),
    Result(ResultFrame),
    Cancel(CancelFrame),
    JobState(JobStateFrame),
    DeviceState(DeviceStateFrame),
    DesktopLost(DesktopLostFrame),
    ArtifactAck(ArtifactAckFrame),
    Notification(NotificationFrame),
    MissedNotifications(MissedNotificationsFrame),
}
