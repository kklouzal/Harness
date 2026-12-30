// Generated from src/Harness.Companion/protocol/protocol.json by scripts/generate-companion-protocol.mjs; do not edit.
#nullable enable
using System.Text.Json.Serialization;

internal static class CompanionProtocol
{
    internal const int Revision = 1;
    internal const int MinimumRevision = 1;
    internal const long HeartbeatSeconds = 10;
    internal const long LivenessSeconds = 30;
    internal const long IdentityProbeSeconds = 5;
    internal const long ReconnectMinSeconds = 1;
    internal const long ReconnectMaxSeconds = 30;
    internal const long ReconnectResetSeconds = 60;
    internal const long ControlMessageBytes = 262144;
    internal const long ArtifactChunkBytes = 262144;
    internal const long ArtifactOutstandingBytes = 4194304;
    internal const long ArtifactHeaderBytes = 29;
    internal const long ArtifactStorageBytes = 1073741824;
    internal const long ArtifactRetentionSeconds = 86400;
    internal const long ManagedJobs = 4;
    internal const long JobRuntimeMaxMs = 3600000;
    internal const long OutputRetainedDefaultBytes = 8388608;
    internal const long OutputRetainedMaxBytes = 33554432;
    internal const long ProcessChunkBytes = 65536;
    internal const long ProcessSpawnArgsBytes = 65536;
    internal const long RpcTimeoutDefaultMs = 15000;
    internal const long RpcTimeoutMaxMs = 120000;
    internal const long PendingCalls = 32;
    internal const long DesktopKeepaliveSeconds = 10;
    internal const long DesktopLeaseSeconds = 120;
    internal const long DesktopBatchActions = 64;
    internal const long ClickCountMax = 3;
    internal const long DragPointsMax = 1024;
    internal const long DragDurationMsMax = 10000;
    internal const long HoldMsMax = 10000;
    internal const long WaitMsMax = 30000;
    internal const long ScrollTicksMax = 1000;
    internal const long ScrollPixelsMax = 100000;
    internal const long DesktopTextBytes = 61440;
    internal const long TextTypeThresholdBytes = 4096;
    internal const long FileReadBytesMax = 131072;
    internal const long FileWriteBytesMax = 184320;
    internal const long FileListEntriesMax = 10000;
    internal const long FileSearchMatchesMax = 2000;
    internal const long RecordingSecondsMax = 60;
    internal const long RecordingFpsMax = 15;
    internal const long RecordingWidthMax = 1920;
    internal const long RecordingHeightMax = 1080;
    internal const long RecordingBytesMax = 268435456;
    internal const long CancelGraceSeconds = 3;
    internal const long ShutdownDeadlineSeconds = 5;
    internal const string JobCancelRequestedReason = "Cancelled.";
    internal const long LeafRenewBeforeDays = 30;
    internal const long UpdateCheckSeconds = 21600;
    internal const long UpdateHealthSeconds = 120;
    internal const long UpdateIdleSeconds = 60;
    internal const long UpdateDrainAfterSeconds = 7200;
    internal const long ActivityEvents = 200;
    internal const long ActivityOutputBytes = 65536;
    internal const long ActivityTextChars = 80;
    internal const long TrustDocBytes = 65536;
    internal const long TrustSpoolFiles = 256;
    internal const long TrustHelperContract = 1;
    internal const string NotificationsCapability = "notifications";
    internal const long NotificationTextChars = 200;

    internal static class Errors
    {
        internal const string ProtocolUnsupported = "protocol_unsupported";
        internal const string IdentityConflict = "identity_conflict";
        internal const string RegistrationRemoved = "registration_removed";
        internal const string RegistrationRequired = "registration_required";
        internal const string RequestExpired = "request_expired";
        internal const string RequestTooLarge = "request_too_large";
        internal const string DuplicateIdConflict = "duplicate_id_conflict";
        internal const string Cancelled = "cancelled";
        internal const string OutcomeUnknown = "outcome_unknown";
        internal const string ResultExpired = "result_expired";
        internal const string Overload = "overload";
        internal const string UnknownMethod = "unknown_method";
        internal const string InvalidParams = "invalid_params";
        internal const string DeviceStoppedByUser = "device_stopped_by_user";
        internal const string DeviceUpdating = "device_updating";
        internal const string CapabilityMissing = "capability_missing";
        internal const string PermissionRequired = "permission_required";
        internal const string NoInteractiveDesktop = "no_interactive_desktop";
        internal const string DesktopBusy = "desktop_busy";
        internal const string DesktopSessionInvalid = "desktop_session_invalid";
        internal const string DisplayChanged = "display_changed";
        internal const string CoordinatesInvalid = "coordinates_invalid";
        internal const string FrameUnknown = "frame_unknown";
        internal const string InputFailed = "input_failed";
        internal const string ExecutableMissing = "executable_missing";
        internal const string CwdInvalid = "cwd_invalid";
        internal const string JobLimit = "job_limit";
        internal const string JobUnknown = "job_unknown";
        internal const string OutputTruncated = "output_truncated";
        internal const string TerminationFailed = "termination_failed";
        internal const string PathNotFound = "path_not_found";
        internal const string PathInvalid = "path_invalid";
        internal const string PathIsDirectory = "path_is_directory";
        internal const string FileTooLarge = "file_too_large";
        internal const string FileChanged = "file_changed";
        internal const string FileIoError = "file_io_error";
        internal const string ArtifactUnknown = "artifact_unknown";
        internal const string ArtifactExpired = "artifact_expired";
        internal const string StorageLimit = "storage_limit";
        internal const string RecordingFailed = "recording_failed";
        internal const string RecordingBusy = "recording_busy";
        internal const string MediaIncomplete = "media_incomplete";
        internal const string DigestMismatch = "digest_mismatch";
        internal const string SetupExpired = "setup_expired";
        internal const string SetupInvalid = "setup_invalid";
        internal const string WrongInstance = "wrong_instance";
        internal const string EnrollmentConflict = "enrollment_conflict";
        internal const string EnrollmentRevoked = "enrollment_revoked";
        internal const string IssuancePending = "issuance_pending";
        internal const string KeyUnavailable = "key_unavailable";
        internal const string CertificateInvalid = "certificate_invalid";
        internal const string CertificateExpired = "certificate_expired";
        internal const string ClockError = "clock_error";
        internal const string ProofInvalid = "proof_invalid";
        internal const string ChallengeExpired = "challenge_expired";
        internal const string RenewalConflict = "renewal_conflict";
        internal const string ServerUntrusted = "server_untrusted";
        internal const string HostnameMismatch = "hostname_mismatch";
        internal const string ServerUnreachable = "server_unreachable";
        internal const string TrustApprovalRequired = "trust_approval_required";
        internal const string TrustRepairRequired = "trust_repair_required";
        internal const string TrustHelperOutdated = "trust_helper_outdated";
        internal const string RootTransitionBlocked = "root_transition_blocked";
        internal const string UpdateFailed = "update_failed";
        internal const string UpdateBlocked = "update_blocked";
        internal const string UpdateUnavailable = "update_unavailable";
    }

    internal static class Methods
    {
        internal const string DesktopDescribe = "desktop.describe";
        internal const string DesktopAcquire = "desktop.acquire";
        internal const string DesktopKeepalive = "desktop.keepalive";
        internal const string DesktopRelease = "desktop.release";
        internal const string DesktopCapture = "desktop.capture";
        internal const string DesktopPerform = "desktop.perform";
        internal const string ProcessStart = "process.start";
        internal const string ProcessInspect = "process.inspect";
        internal const string ProcessStdin = "process.stdin";
        internal const string ProcessResize = "process.resize";
        internal const string ProcessCancel = "process.cancel";
        internal const string CallInspect = "call.inspect";
        internal const string FileStat = "file.stat";
        internal const string FileRead = "file.read";
        internal const string FileList = "file.list";
        internal const string FileSearch = "file.search";
        internal const string FileWrite = "file.write";
        internal const string RecordingStart = "recording.start";
        internal const string RecordingInspect = "recording.inspect";
        internal const string RecordingStop = "recording.stop";
        internal const string ArtifactRead = "artifact.read";
        internal const string ArtifactFromPath = "artifact.from_path";
        internal const string ArtifactDelete = "artifact.delete";
        internal const string ArtifactWriteBegin = "artifact.write_begin";
        internal const string ArtifactWriteEnd = "artifact.write_end";
        internal const string ArtifactWriteAbort = "artifact.write_abort";
    }

    internal static readonly IReadOnlySet<string> EffectfulMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "desktop.acquire",
        "desktop.release",
        "desktop.perform",
        "process.start",
        "process.stdin",
        "process.resize",
        "process.cancel",
        "file.write",
        "recording.start",
        "recording.stop",
        "artifact.delete",
        "artifact.write_begin",
        "artifact.write_end",
    };
}

internal sealed record CompanionOrigin(
    [property: JsonPropertyName("agent")] string? Agent = null,
    [property: JsonPropertyName("conversation")] string? Conversation = null);

internal sealed record CompanionShell(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("path")] string Path);

internal sealed record CompanionDesktopReadiness(
    [property: JsonPropertyName("ready")] bool Ready,
    [property: JsonPropertyName("backend")] string? Backend = null,
    [property: JsonPropertyName("reason")] string? Reason = null);

internal sealed record CompanionServerCertSeen(
    [property: JsonPropertyName("serial")] string Serial,
    [property: JsonPropertyName("not_after")] string NotAfter);

internal sealed record CompanionUpdateState(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("error")] string? Error = null);

internal sealed record CompanionTrustState(
    [property: JsonPropertyName("generation")] long Generation,
    [property: JsonPropertyName("successor_root_installed")] long? SuccessorRootInstalled = null,
    [property: JsonPropertyName("successor_credential_in_use")] long? SuccessorCredentialInUse = null,
    [property: JsonPropertyName("error")] string? Error = null);

internal sealed record CompanionUpdateOffer(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("format")] string Format);

internal sealed record CompanionErrorBody(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("may_have_executed")] bool MayHaveExecuted,
    [property: JsonPropertyName("retryable")] bool Retryable,
    [property: JsonPropertyName("current_sha256")] string? CurrentSha256 = null);

internal sealed record CompanionDisplay(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("scale")] double Scale,
    [property: JsonPropertyName("rotation")] int Rotation,
    [property: JsonPropertyName("primary")] bool Primary);

internal sealed record CompanionDescribeResult(
    [property: JsonPropertyName("displays")] IReadOnlyList<CompanionDisplay> Displays,
    [property: JsonPropertyName("generation")] long Generation,
    [property: JsonPropertyName("ready")] bool Ready,
    [property: JsonPropertyName("backend")] string? Backend,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("buttons")] IReadOnlyList<string> Buttons,
    [property: JsonPropertyName("scroll_units")] IReadOnlyList<string> ScrollUnits,
    [property: JsonPropertyName("text_methods")] IReadOnlyList<string> TextMethods);

internal sealed record CompanionAcquireResult(
    [property: JsonPropertyName("desktop_session_id")] string DesktopSessionId,
    [property: JsonPropertyName("lease_seconds")] int LeaseSeconds);

internal sealed record CompanionSessionParams(
    [property: JsonPropertyName("desktop_session_id")] string DesktopSessionId);

internal sealed record CompanionCaptureParams(
    [property: JsonPropertyName("desktop_session_id")] string DesktopSessionId,
    [property: JsonPropertyName("display_id")] string? DisplayId = null,
    [property: JsonPropertyName("crop_x")] int? CropX = null,
    [property: JsonPropertyName("crop_y")] int? CropY = null,
    [property: JsonPropertyName("crop_width")] int? CropWidth = null,
    [property: JsonPropertyName("crop_height")] int? CropHeight = null,
    [property: JsonPropertyName("max_width")] int? MaxWidth = null,
    [property: JsonPropertyName("max_height")] int? MaxHeight = null,
    [property: JsonPropertyName("max_bytes")] long? MaxBytes = null);

internal sealed record CompanionCaptureResult(
    [property: JsonPropertyName("frame_id")] string FrameId,
    [property: JsonPropertyName("display_id")] string DisplayId,
    [property: JsonPropertyName("display_generation")] long DisplayGeneration,
    [property: JsonPropertyName("captured_at")] string CapturedAt,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("mime_type")] string MimeType,
    [property: JsonPropertyName("artifact_id")] string ArtifactId,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

internal sealed record CompanionPoint(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y);

internal sealed record CompanionAction(
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("x")] int? X = null,
    [property: JsonPropertyName("y")] int? Y = null,
    [property: JsonPropertyName("button")] string? Button = null,
    [property: JsonPropertyName("count")] int? Count = null,
    [property: JsonPropertyName("modifiers")] IReadOnlyList<string>? Modifiers = null,
    [property: JsonPropertyName("path")] IReadOnlyList<CompanionPoint>? Path = null,
    [property: JsonPropertyName("duration_ms")] int? DurationMs = null,
    [property: JsonPropertyName("dx")] int? Dx = null,
    [property: JsonPropertyName("dy")] int? Dy = null,
    [property: JsonPropertyName("unit")] string? Unit = null,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("method")] string? Method = null,
    [property: JsonPropertyName("keys")] IReadOnlyList<string>? Keys = null);

internal sealed record CompanionPerformParams(
    [property: JsonPropertyName("desktop_session_id")] string DesktopSessionId,
    [property: JsonPropertyName("frame_id")] string? FrameId,
    [property: JsonPropertyName("actions")] IReadOnlyList<CompanionAction> Actions,
    [property: JsonPropertyName("capture_after")] CompanionCaptureParams? CaptureAfter = null);

internal sealed record CompanionPerformResult(
    [property: JsonPropertyName("completed")] int Completed,
    [property: JsonPropertyName("failed_index")] int? FailedIndex,
    [property: JsonPropertyName("error")] CompanionErrorBody? Error,
    [property: JsonPropertyName("notes")] IReadOnlyList<string> Notes,
    [property: JsonPropertyName("capture")] CompanionCaptureResult? Capture = null);

internal sealed record CompanionStartParams(
    [property: JsonPropertyName("executable")] string Executable,
    [property: JsonPropertyName("args")] IReadOnlyList<string> Args,
    [property: JsonPropertyName("cwd")] string? Cwd,
    [property: JsonPropertyName("env")] Dictionary<string, string>? Env,
    [property: JsonPropertyName("runtime_timeout_ms")] long RuntimeTimeoutMs,
    [property: JsonPropertyName("output_limit_bytes")] long OutputLimitBytes,
    [property: JsonPropertyName("pty_rows")] int? PtyRows = null,
    [property: JsonPropertyName("pty_columns")] int? PtyColumns = null);

internal sealed record CompanionStartResult(
    [property: JsonPropertyName("job_id")] string JobId,
    [property: JsonPropertyName("pid")] long? Pid = null);

internal sealed record CompanionInspectParams(
    [property: JsonPropertyName("job_id")] string JobId,
    [property: JsonPropertyName("stdout_offset")] long? StdoutOffset = null,
    [property: JsonPropertyName("stderr_offset")] long? StderrOffset = null,
    [property: JsonPropertyName("max_bytes")] int? MaxBytes = null);

internal sealed record CompanionStreamChunk(
    [property: JsonPropertyName("data_b64")] string DataB64,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("next_offset")] long NextOffset,
    [property: JsonPropertyName("earliest_offset")] long EarliestOffset,
    [property: JsonPropertyName("truncated")] bool Truncated);

internal sealed record CompanionInspectResult(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("exit_code")] int? ExitCode,
    [property: JsonPropertyName("signal")] int? Signal,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("stdout")] CompanionStreamChunk Stdout,
    [property: JsonPropertyName("stderr")] CompanionStreamChunk Stderr,
    [property: JsonPropertyName("started_at")] string StartedAt,
    [property: JsonPropertyName("finished_at")] string? FinishedAt = null);

internal sealed record CompanionStdinParams(
    [property: JsonPropertyName("job_id")] string JobId,
    [property: JsonPropertyName("data_b64")] string? DataB64 = null,
    [property: JsonPropertyName("eof")] bool? Eof = null);

internal sealed record CompanionResizeParams(
    [property: JsonPropertyName("job_id")] string JobId,
    [property: JsonPropertyName("rows")] int Rows,
    [property: JsonPropertyName("columns")] int Columns);

internal sealed record CompanionJobParams(
    [property: JsonPropertyName("job_id")] string JobId);

internal sealed record CompanionCallInspectParams(
    [property: JsonPropertyName("call_id")] string CallId);

internal sealed record CompanionCallInspectResult(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("result")] System.Text.Json.JsonElement? Result = null,
    [property: JsonPropertyName("error")] CompanionErrorBody? Error = null,
    [property: JsonPropertyName("job_id")] string? JobId = null);

internal sealed record CompanionStatParams(
    [property: JsonPropertyName("path")] string Path);

internal sealed record CompanionStatResult(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("modified_at")] string? ModifiedAt = null,
    [property: JsonPropertyName("sha256")] string? Sha256 = null);

internal sealed record CompanionReadParams(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("offset")] long? Offset = null,
    [property: JsonPropertyName("max_bytes")] int? MaxBytes = null);

internal sealed record CompanionReadResult(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("data_b64")] string DataB64,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

internal sealed record CompanionListParams(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("max_entries")] int? MaxEntries = null,
    [property: JsonPropertyName("recursive")] bool? Recursive = null);

internal sealed record CompanionListEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("size")] long Size);

internal sealed record CompanionListResult(
    [property: JsonPropertyName("entries")] IReadOnlyList<CompanionListEntry> Entries,
    [property: JsonPropertyName("truncated")] bool Truncated);

internal sealed record CompanionSearchParams(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("pattern")] string Pattern,
    [property: JsonPropertyName("regex")] bool? Regex = null,
    [property: JsonPropertyName("glob")] string? Glob = null,
    [property: JsonPropertyName("max_matches")] int? MaxMatches = null);

internal sealed record CompanionSearchMatch(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("line")] long Line,
    [property: JsonPropertyName("text")] string Text);

internal sealed record CompanionSearchResult(
    [property: JsonPropertyName("matches")] IReadOnlyList<CompanionSearchMatch> Matches,
    [property: JsonPropertyName("truncated")] bool Truncated);

internal sealed record CompanionWriteParams(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("data_b64")] string DataB64,
    [property: JsonPropertyName("expected_sha256")] string? ExpectedSha256 = null,
    [property: JsonPropertyName("create_only")] bool? CreateOnly = null,
    [property: JsonPropertyName("create_under")] string? CreateUnder = null);

internal sealed record CompanionWriteResult(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

internal sealed record CompanionRecordingStartParams(
    [property: JsonPropertyName("desktop_session_id")] string DesktopSessionId,
    [property: JsonPropertyName("display_id")] string? DisplayId,
    [property: JsonPropertyName("crop_x")] int? CropX,
    [property: JsonPropertyName("crop_y")] int? CropY,
    [property: JsonPropertyName("crop_width")] int? CropWidth,
    [property: JsonPropertyName("crop_height")] int? CropHeight,
    [property: JsonPropertyName("seconds")] int Seconds,
    [property: JsonPropertyName("fps")] int Fps,
    [property: JsonPropertyName("max_width")] int? MaxWidth,
    [property: JsonPropertyName("max_height")] int? MaxHeight,
    [property: JsonPropertyName("byte_cap")] long ByteCap);

internal sealed record CompanionRecordingStartResult(
    [property: JsonPropertyName("recording_id")] string RecordingId);

internal sealed record CompanionRecordingParams(
    [property: JsonPropertyName("recording_id")] string RecordingId);

internal sealed record CompanionRecordingResult(
    [property: JsonPropertyName("recording_id")] string RecordingId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("artifact_id")] string? ArtifactId,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("seconds")] double Seconds,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("mime_type")] string? MimeType = null,
    [property: JsonPropertyName("sha256")] string? Sha256 = null,
    [property: JsonPropertyName("reason")] string? Reason = null);

internal sealed record CompanionArtifactReadParams(
    [property: JsonPropertyName("artifact_id")] string ArtifactId,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("transfer_id")] string TransferId);

internal sealed record CompanionArtifactReadResult(
    [property: JsonPropertyName("transfer_id")] string TransferId,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("total")] long Total,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("mime_type")] string MimeType,
    [property: JsonPropertyName("complete")] bool Complete);

internal sealed record CompanionArtifactFromPathParams(
    [property: JsonPropertyName("path")] string Path);

internal sealed record CompanionArtifactInfo(
    [property: JsonPropertyName("artifact_id")] string ArtifactId,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("mime_type")] string MimeType,
    [property: JsonPropertyName("expires_at")] string ExpiresAt);

internal sealed record CompanionArtifactDeleteParams(
    [property: JsonPropertyName("artifact_id")] string ArtifactId);

internal sealed record CompanionArtifactWriteBeginParams(
    [property: JsonPropertyName("transfer_id")] string TransferId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("expected_sha256")] string? ExpectedSha256 = null,
    [property: JsonPropertyName("create_under")] string? CreateUnder = null);

internal sealed record CompanionArtifactWriteEndParams(
    [property: JsonPropertyName("transfer_id")] string TransferId);

internal sealed record CompanionHelloFrame(
    [property: JsonPropertyName("protocol_min")] int ProtocolMin,
    [property: JsonPropertyName("protocol_max")] int ProtocolMax,
    [property: JsonPropertyName("hostname")] string Hostname,
    [property: JsonPropertyName("os")] string Os,
    [property: JsonPropertyName("os_version")] string OsVersion,
    [property: JsonPropertyName("arch")] string Arch,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("capabilities")] IReadOnlyList<string> Capabilities,
    [property: JsonPropertyName("desktop")] CompanionDesktopReadiness Desktop,
    [property: JsonPropertyName("shells")] IReadOnlyList<CompanionShell> Shells,
    [property: JsonPropertyName("credential_serial")] string CredentialSerial,
    [property: JsonPropertyName("trust")] CompanionTrustState Trust,
    [property: JsonPropertyName("server_cert")] CompanionServerCertSeen ServerCert,
    [property: JsonPropertyName("agent_stopped")] bool AgentStopped,
    [property: JsonPropertyName("update")] CompanionUpdateState Update,
    [property: JsonPropertyName("home")] string Home,
    [property: JsonPropertyName("companion_url")] string CompanionUrl,
    [property: JsonPropertyName("last_notification_id")] long? LastNotificationId = null);

internal sealed record CompanionWelcomeFrame(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("protocol")] int Protocol,
    [property: JsonPropertyName("heartbeat_seconds")] int HeartbeatSeconds,
    [property: JsonPropertyName("liveness_seconds")] int LivenessSeconds,
    [property: JsonPropertyName("companion_url")] string CompanionUrl,
    [property: JsonPropertyName("trust_generation")] long TrustGeneration,
    [property: JsonPropertyName("trust_phase")] string TrustPhase,
    [property: JsonPropertyName("update")] CompanionUpdateOffer? Update = null,
    [property: JsonPropertyName("harness_url")] string? HarnessUrl = null);

internal sealed record CompanionRefusedFrame(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("retryable")] bool Retryable);

internal sealed record CompanionHeartbeatFrame(
    [property: JsonPropertyName("seq")] long Seq);

internal sealed record CompanionHeartbeatAckFrame(
    [property: JsonPropertyName("seq")] long Seq);

internal sealed record CompanionCallFrame(
    [property: JsonPropertyName("protocol")] int Protocol,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("call_id")] string CallId,
    [property: JsonPropertyName("run_id")] string? RunId,
    [property: JsonPropertyName("origin")] CompanionOrigin? Origin,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("expires_at")] string ExpiresAt,
    [property: JsonPropertyName("timeout_ms")] long TimeoutMs,
    [property: JsonPropertyName("params")] System.Text.Json.JsonElement Params);

internal sealed record CompanionResultFrame(
    [property: JsonPropertyName("call_id")] string CallId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("result")] System.Text.Json.JsonElement? Result = null,
    [property: JsonPropertyName("error")] CompanionErrorBody? Error = null);

internal sealed record CompanionCancelFrame(
    [property: JsonPropertyName("call_id")] string CallId);

internal sealed record CompanionJobStateFrame(
    [property: JsonPropertyName("job_id")] string JobId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("exit_code")] int? ExitCode = null,
    [property: JsonPropertyName("signal")] int? Signal = null,
    [property: JsonPropertyName("reason")] string? Reason = null);

internal sealed record CompanionDeviceStateFrame(
    [property: JsonPropertyName("hostname")] string? Hostname = null,
    [property: JsonPropertyName("desktop")] CompanionDesktopReadiness? Desktop = null,
    [property: JsonPropertyName("agent_stopped")] bool? AgentStopped = null,
    [property: JsonPropertyName("update")] CompanionUpdateState? Update = null,
    [property: JsonPropertyName("trust")] CompanionTrustState? Trust = null,
    [property: JsonPropertyName("companion_url_ack")] string? CompanionUrlAck = null,
    [property: JsonPropertyName("companion_url_error")] string? CompanionUrlError = null,
    [property: JsonPropertyName("server_cert")] CompanionServerCertSeen? ServerCert = null);

internal sealed record CompanionDesktopLostFrame(
    [property: JsonPropertyName("desktop_session_id")] string DesktopSessionId,
    [property: JsonPropertyName("reason")] string Reason);

internal sealed record CompanionArtifactAckFrame(
    [property: JsonPropertyName("transfer_id")] string TransferId,
    [property: JsonPropertyName("next_offset")] long NextOffset);

internal sealed record CompanionNotificationFrame(
    [property: JsonPropertyName("event_id")] long EventId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("conversation_id")] string ConversationId,
    [property: JsonPropertyName("conversation_title")] string ConversationTitle,
    [property: JsonPropertyName("agent_name")] string AgentName,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("heartbeat")] bool? Heartbeat = null,
    [property: JsonPropertyName("approval")] bool? Approval = null);

internal sealed record CompanionMissedNotificationsFrame(
    [property: JsonPropertyName("last_event_id")] long LastEventId,
    [property: JsonPropertyName("needs_input")] int NeedsInput,
    [property: JsonPropertyName("turn_completed")] int TurnCompleted,
    [property: JsonPropertyName("turn_failed")] int TurnFailed);
