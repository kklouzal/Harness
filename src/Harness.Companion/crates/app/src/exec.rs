//! Call admission, duplicate suppression and method dispatch (spec 13). All of this runs off the
//! network loop: `submit` only takes a bounded permit and spawns.
use crate::activity::Activity;
use crate::artifacts::{ArtifactKind, ArtifactStore};
use crate::cancel::CancelToken;
use crate::desktop_ops::{Binding, DesktopManager};
use crate::failure::{CallError, codes, invalid};
use crate::flow::FlowControl;
use crate::jobs::JobManager;
use crate::journal::{CallState, Journal, Record, Reservation, request_digest};
use crate::registration::{is_uuid, parse_time};
use crate::transfer::{InboundTransfers, parse_transfer_id};
use harness_companion_protocol as wire;
use harness_companion_protocol::{ARTIFACT_CHUNK_BYTES, ArtifactChunkHeader, CONTROL_MESSAGE_BYTES, CallFrame, ErrorBody, Frame, PENDING_CALLS, REVISION, RPC_TIMEOUT_MAX_MS, ResultFrame, methods};
use serde::de::DeserializeOwned;
use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tokio::sync::{Notify, Semaphore, mpsc};

/// How far the Harness and device clocks may disagree, either way, before a call is refused.
const CLOCK_TOLERANCE_SECONDS: i64 = 300;

/// What may be admitted right now, shared with the UI and the update drain.
#[derive(Default)]
pub struct WorkGate {
    pub stopped: AtomicBool,
    pub draining: AtomicBool,
    pub exiting: AtomicBool,
}

/// The live connection a call belongs to.
pub struct SessionLink {
    pub session_id: String,
    pub control: mpsc::Sender<Frame>,
    pub binary: mpsc::Sender<Vec<u8>>,
    pub flow: Arc<FlowControl>,
    pub inbound: Arc<InboundTransfers>,
    /// Asks the connection to end through ordinary loss handling.
    pub end_connection: Arc<Notify>,
}

impl SessionLink {
    /// Whether an artifact is on its way in or out, also between its calls. The connection's end would lose it.
    pub fn is_transferring(&self) -> bool {
        self.inbound.any_open() || self.flow.is_reading()
    }
}

pub struct Services {
    pub journal: Arc<Journal>,
    pub artifacts: Arc<ArtifactStore>,
    pub jobs: Arc<JobManager>,
    pub desktop: Arc<DesktopManager>,
    pub activity: Arc<Activity>,
    pub gate: Arc<WorkGate>,
}

pub struct Dispatcher {
    services: Services,
    pending: Arc<Semaphore>,
    inflight: Mutex<HashMap<String, CancelToken>>,
}

/// Reconciliation and cleanup stay available while new work is refused: none of it starts anything.
fn allowed_while_stopped(method: &str) -> bool {
    matches!(method, methods::CALL_INSPECT | methods::PROCESS_INSPECT | methods::PROCESS_CANCEL | methods::RECORDING_INSPECT | methods::RECORDING_STOP | methods::DESKTOP_RELEASE | methods::ARTIFACT_READ | methods::ARTIFACT_DELETE | methods::ARTIFACT_WRITE_ABORT)
}

fn allowed_while_draining(method: &str) -> bool {
    allowed_while_stopped(method)
        || matches!(
            method,
            methods::DESKTOP_KEEPALIVE | methods::DESKTOP_CAPTURE | methods::DESKTOP_PERFORM | methods::DESKTOP_DESCRIBE | methods::PROCESS_STDIN | methods::PROCESS_RESIZE | methods::ARTIFACT_WRITE_END
        )
}

/// How long a batch's own closing frame waits for what the input caused to reach the screen.
const CAPTURE_AFTER_SETTLE: std::time::Duration = std::time::Duration::from_millis(250);

fn known_method(method: &str) -> bool {
    matches!(
        method,
        methods::DESKTOP_DESCRIBE
            | methods::DESKTOP_ACQUIRE
            | methods::DESKTOP_KEEPALIVE
            | methods::DESKTOP_RELEASE
            | methods::DESKTOP_CAPTURE
            | methods::DESKTOP_PERFORM
            | methods::PROCESS_START
            | methods::PROCESS_INSPECT
            | methods::PROCESS_STDIN
            | methods::PROCESS_RESIZE
            | methods::PROCESS_CANCEL
            | methods::CALL_INSPECT
            | methods::FILE_STAT
            | methods::FILE_READ
            | methods::FILE_LIST
            | methods::FILE_SEARCH
            | methods::FILE_WRITE
            | methods::RECORDING_START
            | methods::RECORDING_INSPECT
            | methods::RECORDING_STOP
            | methods::ARTIFACT_READ
            | methods::ARTIFACT_FROM_PATH
            | methods::ARTIFACT_DELETE
            | methods::ARTIFACT_WRITE_BEGIN
            | methods::ARTIFACT_WRITE_END
            | methods::ARTIFACT_WRITE_ABORT
    )
}

fn params<T: DeserializeOwned>(value: serde_json::Value) -> Result<T, CallError> {
    serde_json::from_value(value).map_err(|e| invalid(format!("Invalid parameters: {e}")))
}

fn json<T: serde::Serialize>(value: T) -> Result<Option<serde_json::Value>, CallError> {
    serde_json::to_value(value).map(Some).map_err(|e| CallError::new(codes::FILE_IO_ERROR, e.to_string()))
}

/// Runs blocking method code on the bounded pool, away from the network and timer tasks.
async fn blocking<T: Send + 'static>(work: impl FnOnce() -> Result<T, CallError> + Send + 'static) -> Result<T, CallError> {
    tokio::task::spawn_blocking(work).await.map_err(|e| CallError::new(codes::FILE_IO_ERROR, format!("The operation failed unexpectedly: {e}")))?
}

pub struct Admitted {
    pub deadline: Instant,
}

/// Validates session, identifiers, method and time (spec 13.2). Wall clock admits; the monotonic
/// deadline bounds everything after, and queueing has already consumed part of it.
///
/// The server sets `expires_at` to its send time plus `timeout_ms`, so on a live session the two
/// clocks differ by `now - (expires_at - timeout_ms)` less a moment of transit. Either clock may be
/// up to `CLOCK_TOLERANCE_SECONDS` off (the bound credentials use too): a call is refused as expired
/// or inconsistent only past that, and an admitted call gets its full `timeout_ms` from receipt, so a
/// fast device clock neither refuses calls nor silently shortens their budget.
pub fn admit(call: &CallFrame, session_id: &str, now_unix: i64, received: Instant) -> Result<Admitted, CallError> {
    if call.protocol < wire::MINIMUM_REVISION || call.protocol > REVISION {
        return Err(CallError::new(codes::PROTOCOL_UNSUPPORTED, format!("Protocol revision {} is not supported.", call.protocol)));
    }
    if call.session_id != session_id {
        return Err(invalid("This call belongs to another session."));
    }
    if !is_uuid(&call.call_id) {
        return Err(invalid("call_id is not a UUID."));
    }
    if !known_method(&call.method) {
        return Err(CallError::new(codes::UNKNOWN_METHOD, format!("Unknown method {}.", call.method.chars().take(64).collect::<String>())));
    }
    if call.timeout_ms < 1 || call.timeout_ms > RPC_TIMEOUT_MAX_MS {
        return Err(invalid(format!("timeout_ms must be 1 to {RPC_TIMEOUT_MAX_MS}.")));
    }
    let expires = parse_time(&call.expires_at).map_err(|_| invalid("expires_at is not an RFC 3339 time."))?;
    if expires + CLOCK_TOLERANCE_SECONDS <= now_unix {
        return Err(CallError::new(codes::REQUEST_EXPIRED, format!(
            "This call's admission deadline passed {} seconds ago by this computer's clock. If this computer's clock is wrong, correct it.",
            now_unix - expires)));
    }
    if expires - now_unix > call.timeout_ms / 1000 + 1 + CLOCK_TOLERANCE_SECONDS {
        return Err(CallError::new(codes::REQUEST_EXPIRED, "This call's deadline is inconsistent with its timeout. The Harness and device clocks disagree; check this computer's clock."));
    }
    Ok(Admitted { deadline: received + Duration::from_millis(call.timeout_ms as u64) })
}

/// What a duplicate of an earlier call gets: its record, never a re-execution (spec 13.3).
pub fn duplicate_outcome(record: &Record) -> Outcome {
    match record.state {
        CallState::Completed if record.result_dropped => Outcome::failed(CallError::new(codes::RESULT_EXPIRED, "This call completed, but its result is no longer retained.").executed(), "error"),
        CallState::Completed => Outcome { status: "ok", result: record.result.clone(), error: None },
        CallState::Error | CallState::Cancelled | CallState::Unknown => Outcome {
            status: match record.state {
                CallState::Error => "error",
                CallState::Cancelled => "cancelled",
                _ => "unknown",
            },
            result: record.result.clone(),
            error: record.error.clone(),
        },
        CallState::Accepted | CallState::Started => Outcome {
            status: "unknown",
            result: None,
            error: Some(ErrorBody { code: codes::OUTCOME_UNKNOWN.into(), message: "This call is still in progress or its outcome is unknown; inspect it rather than repeating it.".into(), may_have_executed: true, retryable: false, current_sha256: None }),
        },
    }
}

#[derive(Debug)]
pub struct Outcome {
    pub status: &'static str,
    pub result: Option<serde_json::Value>,
    pub error: Option<ErrorBody>,
}

impl Outcome {
    fn failed(error: CallError, status: &'static str) -> Self {
        Self { status, result: error.partial.clone(), error: Some(error.body()) }
    }

    fn from_error(error: CallError) -> Self {
        let status = if error.code == codes::CANCELLED { "cancelled" } else if error.code == codes::OUTCOME_UNKNOWN { "unknown" } else { "error" };
        Self::failed(error, status)
    }
}

impl Dispatcher {
    pub fn new(services: Services) -> Self {
        Self { services, pending: Arc::new(Semaphore::new(PENDING_CALLS as usize)), inflight: Mutex::new(HashMap::new()) }
    }

    /// From the network loop. Never blocks; rejects with `overload` beyond the pending bound.
    pub fn submit(self: &Arc<Self>, call: CallFrame, link: Arc<SessionLink>) {
        let received = Instant::now();
        let Ok(permit) = self.pending.clone().try_acquire_owned() else {
            let error = CallError::temporary(codes::OVERLOAD, format!("This device already has {PENDING_CALLS} pending calls."));
            let _ = link.control.try_send(Frame::Result(ResultFrame { call_id: call.call_id, status: "error".into(), result: None, error: Some(error.body()) }));
            return;
        };
        let token = CancelToken::default();
        {
            let mut inflight = self.inflight.lock().expect("inflight lock");
            // A concurrent duplicate on this connection: the first's result answers both.
            if inflight.contains_key(&call.call_id) {
                return;
            }
            inflight.insert(call.call_id.clone(), token.clone());
        }
        let this = self.clone();
        tokio::spawn(async move {
            let call_id = call.call_id.clone();
            let outcome = this.run_call(call, &link, token, received).await;
            // Queued first: a call counts as work until its result is on the way, or an idle reconnect could end the
            // session between the two and lose it.
            this.send_result(call_id.clone(), outcome, &link).await;
            this.inflight.lock().expect("inflight lock").remove(&call_id);
            drop(permit);
        });
    }

    async fn send_result(&self, call_id: String, outcome: Outcome, link: &SessionLink) {
        let mut frame = ResultFrame { call_id, status: outcome.status.to_string(), result: outcome.result, error: outcome.error };
        let encoded = serde_json::to_vec(&Frame::Result(frame.clone())).map(|b| b.len() as i64).unwrap_or(i64::MAX);
        if encoded > CONTROL_MESSAGE_BYTES {
            let error = CallError::new(codes::REQUEST_TOO_LARGE, "The result does not fit in one control message.").executed();
            frame = ResultFrame { call_id: frame.call_id, status: "error".into(), result: None, error: Some(error.body()) };
        }
        let _ = link.control.send(Frame::Result(frame)).await;
    }

    pub fn cancel(&self, call_id: &str) {
        if let Some(token) = self.inflight.lock().expect("inflight lock").get(call_id) {
            token.cancel();
        }
    }

    pub fn cancel_all(&self) {
        for token in self.inflight.lock().expect("inflight lock").values() {
            token.cancel();
        }
    }

    pub fn inflight_count(&self) -> usize {
        self.inflight.lock().expect("inflight lock").len()
    }

    async fn run_call(self: &Arc<Self>, call: CallFrame, link: &Arc<SessionLink>, cancel: CancelToken, received: Instant) -> Outcome {
        let now = harness_companion_trust::now_unix();
        let admitted = match admit(&call, &link.session_id, now, received) {
            Ok(admitted) => admitted,
            Err(error) => return Outcome::from_error(error),
        };
        let gate = &self.services.gate;
        if gate.exiting.load(Ordering::SeqCst) {
            return Outcome::from_error(CallError::temporary(codes::CANCELLED, "The companion is exiting."));
        }
        if gate.stopped.load(Ordering::SeqCst) && !allowed_while_stopped(&call.method) {
            // Nothing it sent is published, and its slot and temporary file do not wait for the connection's end.
            if call.method == methods::ARTIFACT_WRITE_END
                && let Ok(p) = params::<wire::ArtifactWriteEndParams>(call.params)
            {
                let inbound = link.inbound.clone();
                let _ = blocking(move || inbound.abort(&p.transfer_id)).await;
            }
            return Outcome::from_error(CallError::new(codes::DEVICE_STOPPED_BY_USER, "A person stopped the agent on this computer. Tell them; only they can resume it, on this computer."));
        }
        if gate.draining.load(Ordering::SeqCst) && !allowed_while_draining(&call.method) {
            return Outcome::from_error(CallError::temporary(codes::DEVICE_UPDATING, "This device is finishing current work before it updates or moves to a new address."));
        }
        if !wire::EFFECTFUL_METHODS.contains(&call.method.as_str()) {
            return self.observe(call, link, cancel, admitted).await;
        }

        let digest = request_digest(&call.method, &call.params, call.run_id.as_deref());
        let expires = parse_time(&call.expires_at).unwrap_or(now);
        let reservation = {
            let journal = self.services.journal.clone();
            let (id, method, digest) = (call.call_id.clone(), call.method.clone(), digest.clone());
            blocking(move || journal.reserve(&id, &digest, &method, expires, now).map_err(journal_failure)).await
        };
        match reservation {
            Err(error) => return Outcome::from_error(error),
            Ok(Reservation::Conflict) => return Outcome::from_error(CallError::new(codes::DUPLICATE_ID_CONFLICT, "This call ID was used with a different request.")),
            Ok(Reservation::Duplicate(record)) => return duplicate_outcome(&record),
            Ok(Reservation::New) => {}
        }
        // A release is what cancelling leads to. Refused here, a run's end would leave the desktop held for the rest of its lease.
        if cancel.is_cancelled() && call.method != methods::DESKTOP_RELEASE {
            let error = CallError::new(codes::CANCELLED, "Cancelled before it started; nothing ran.");
            self.record_finish(&call.call_id, CallState::Cancelled, "cancelled", None, Some(error.body())).await;
            return Outcome::from_error(error);
        }
        // `started` is durable before any effect; if it cannot be stored, nothing runs.
        {
            let journal = self.services.journal.clone();
            let id = call.call_id.clone();
            if let Err(error) = blocking(move || journal.mark_started(&id).map_err(journal_failure)).await {
                return Outcome::from_error(error);
            }
        }
        self.services.activity.begin(&call);
        let call_id = call.call_id.clone();
        let method = call.method.clone();
        let result = tokio::time::timeout_at(admitted.deadline.into(), self.execute(call, link, cancel.clone(), &admitted)).await;
        let outcome = match result {
            Ok(Ok(value)) => Outcome { status: "ok", result: value, error: None },
            Ok(Err(error)) => Outcome::from_error(self.because_of_stop(error)),
            Err(_) => {
                // The effect may continue a little longer; its token stops it.
                cancel.cancel();
                Outcome::from_error(CallError::new(codes::OUTCOME_UNKNOWN, format!("{method} did not finish within its deadline; its outcome is unknown.")).executed())
            }
        };
        let state = match outcome.status {
            "ok" => CallState::Completed,
            "cancelled" => CallState::Cancelled,
            "unknown" => CallState::Unknown,
            _ => CallState::Error,
        };
        self.record_finish(&call_id, state, outcome.status, outcome.result.clone(), outcome.error.clone()).await;
        self.services.activity.end(&call_id, outcome.status);
        outcome
    }

    /// A call Stop Agent cut short says so, so the model can tell the person (spec 3.3, 17.4).
    fn because_of_stop(&self, error: CallError) -> CallError {
        if !self.services.gate.stopped.load(Ordering::SeqCst) || (error.code != codes::CANCELLED && error.code != codes::DESKTOP_SESSION_INVALID) {
            return error;
        }
        CallError { code: codes::DEVICE_STOPPED_BY_USER, message: "A person stopped the agent on this computer. Tell them; only they can resume it, on this computer.".into(), ..error }
    }

    async fn record_finish(&self, call_id: &str, state: CallState, status: &str, result: Option<serde_json::Value>, error: Option<ErrorBody>) {
        let journal = self.services.journal.clone();
        let (id, status) = (call_id.to_string(), status.to_string());
        // A failure here leaves `started`, which a restart reports as unknown: the honest outcome.
        let _ = blocking(move || journal.finish(&id, state, &status, result, error).map_err(journal_failure)).await;
    }

    /// Non-effectful calls: no journal entry, but the same deadline and cancellation.
    async fn observe(self: &Arc<Self>, call: CallFrame, link: &Arc<SessionLink>, cancel: CancelToken, admitted: Admitted) -> Outcome {
        let quiet = matches!(call.method.as_str(), methods::DESKTOP_KEEPALIVE | methods::PROCESS_INSPECT | methods::CALL_INSPECT | methods::RECORDING_INSPECT | methods::DESKTOP_DESCRIBE | methods::ARTIFACT_READ);
        let call_id = call.call_id.clone();
        if !quiet {
            self.services.activity.begin(&call);
        }
        let result = tokio::time::timeout_at(admitted.deadline.into(), self.execute(call, link, cancel.clone(), &admitted)).await;
        let outcome = match result {
            Ok(Ok(value)) => Outcome { status: "ok", result: value, error: None },
            Ok(Err(error)) => Outcome::from_error(error),
            Err(_) => {
                cancel.cancel();
                Outcome::from_error(CallError::new(codes::REQUEST_EXPIRED, "The call did not finish within its deadline."))
            }
        };
        if !quiet {
            self.services.activity.end(&call_id, outcome.status);
        }
        outcome
    }

    async fn execute(self: &Arc<Self>, call: CallFrame, link: &Arc<SessionLink>, cancel: CancelToken, admitted: &Admitted) -> Result<Option<serde_json::Value>, CallError> {
        let services = &self.services;
        let CallFrame { params: raw, method, run_id, origin, call_id, .. } = call;
        let session_id = link.session_id.clone();
        let deadline = admitted.deadline;
        match method.as_str() {
            methods::DESKTOP_DESCRIBE => {
                let desktop = services.desktop.clone();
                json(blocking(move || desktop.describe()).await?)
            }
            methods::DESKTOP_ACQUIRE => {
                let desktop = services.desktop.clone();
                let token = cancel.clone();
                let (id, lease) = blocking(move || desktop.acquire(Binding { session_id: &session_id, run_id: run_id.as_deref() }, origin.as_ref(), &token)).await?;
                json(wire::AcquireResult { desktop_session_id: id, lease_seconds: lease })
            }
            methods::DESKTOP_KEEPALIVE => {
                let p: wire::SessionParams = params(raw)?;
                services.desktop.keepalive(&p.desktop_session_id, Binding { session_id: &session_id, run_id: run_id.as_deref() })?;
                Ok(None)
            }
            methods::DESKTOP_RELEASE => {
                let p: wire::SessionParams = params(raw)?;
                let desktop = services.desktop.clone();
                blocking(move || desktop.release(&p.desktop_session_id, Binding { session_id: &session_id, run_id: run_id.as_deref() })).await?;
                Ok(None)
            }
            methods::DESKTOP_CAPTURE => {
                let p: wire::CaptureParams = params(raw)?;
                let desktop = services.desktop.clone();
                json(blocking(move || desktop.capture(&p, Binding { session_id: &session_id, run_id: run_id.as_deref() })).await?)
            }
            methods::DESKTOP_PERFORM => {
                let p: wire::PerformParams = params(raw)?;
                let desktop = services.desktop.clone();
                let available = deadline.saturating_duration_since(Instant::now());
                let token = cancel.clone();
                let result = blocking(move || {
                    let binding = Binding { session_id: &session_id, run_id: run_id.as_deref() };
                    let mut result = desktop.perform(&p, binding, available, &token)?;
                    // Input already happened; a failed capture is reported beside it, not instead of it.
                    if let Some(capture) = &p.capture_after {
                        // A frame taken at once shows the screen before the application has drawn its answer,
                        // and on Wayland before the compositor has delivered it (a real virtual-KWin run).
                        std::thread::sleep(CAPTURE_AFTER_SETTLE);
                        match desktop.capture(capture, binding) {
                            Ok(frame) => result.capture = Some(frame),
                            Err(error) => result.notes.push(format!("The requested capture failed: {} ({})", error.message, error.code)),
                        }
                    }
                    Ok(result)
                })
                .await?;
                json(result)
            }
            methods::PROCESS_START => {
                let p: wire::StartParams = params(raw)?;
                let jobs = services.jobs.clone();
                let journal = services.journal.clone();
                let activity = services.activity.clone();
                let token = cancel.clone();
                let (job_id, pid) = blocking(move || {
                    jobs.start(&p, &token, |job| {
                        journal.set_job(&call_id, job).map_err(journal_failure)?;
                        activity.attach_job(&call_id, job);
                        Ok(())
                    })
                })
                .await?;
                json(wire::StartResult { job_id, pid: pid.map(i64::from) })
            }
            methods::PROCESS_INSPECT => {
                let p: wire::InspectParams = params(raw)?;
                let jobs = services.jobs.clone();
                json(blocking(move || jobs.inspect(&p)).await?)
            }
            methods::PROCESS_STDIN => {
                let p: wire::StdinParams = params(raw)?;
                let jobs = services.jobs.clone();
                blocking(move || jobs.stdin(&p, deadline)).await?;
                Ok(None)
            }
            methods::PROCESS_RESIZE => {
                let p: wire::ResizeParams = params(raw)?;
                let jobs = services.jobs.clone();
                blocking(move || jobs.resize(&p)).await?;
                Ok(None)
            }
            methods::PROCESS_CANCEL => {
                let p: wire::JobParams = params(raw)?;
                services.jobs.cancel(&p.job_id)?;
                Ok(None)
            }
            methods::CALL_INSPECT => {
                let p: wire::CallInspectParams = params(raw)?;
                json(self.inspect_call(&p.call_id))
            }
            methods::FILE_STAT => {
                let p: wire::StatParams = params(raw)?;
                json(blocking(move || crate::files::stat(&p)).await?)
            }
            methods::FILE_READ => {
                let p: wire::ReadParams = params(raw)?;
                json(blocking(move || crate::files::read(&p)).await?)
            }
            methods::FILE_LIST => {
                let p: wire::ListParams = params(raw)?;
                json(blocking(move || crate::files::list(&p, deadline, &cancel)).await?)
            }
            methods::FILE_SEARCH => {
                let p: wire::SearchParams = params(raw)?;
                json(blocking(move || crate::files::search(&p, deadline, &cancel)).await?)
            }
            methods::FILE_WRITE => {
                let p: wire::WriteParams = params(raw)?;
                json(blocking(move || crate::files::write(&p)).await?)
            }
            methods::RECORDING_START => {
                let p: wire::RecordingStartParams = params(raw)?;
                let desktop = services.desktop.clone();
                let recording_id = blocking(move || desktop.start_recording(&p, Binding { session_id: &session_id, run_id: run_id.as_deref() })).await?;
                json(wire::RecordingStartResult { recording_id })
            }
            methods::RECORDING_INSPECT => {
                let p: wire::RecordingParams = params(raw)?;
                json(services.desktop.inspect_recording(&p.recording_id)?)
            }
            methods::RECORDING_STOP => {
                let p: wire::RecordingParams = params(raw)?;
                let desktop = services.desktop.clone();
                json(blocking(move || desktop.stop_recording(&p.recording_id)).await?)
            }
            methods::ARTIFACT_READ => {
                let p: wire::ArtifactReadParams = params(raw)?;
                json(self.artifact_read(p, link, deadline, cancel).await?)
            }
            methods::ARTIFACT_FROM_PATH => {
                let p: wire::ArtifactFromPathParams = params(raw)?;
                let artifacts = services.artifacts.clone();
                json(blocking(move || artifact_from_path(&artifacts, &p.path, deadline, &cancel)).await?)
            }
            methods::ARTIFACT_DELETE => {
                let p: wire::ArtifactDeleteParams = params(raw)?;
                services.artifacts.delete(&p.artifact_id)?;
                Ok(None)
            }
            methods::ARTIFACT_WRITE_BEGIN => {
                let p: wire::ArtifactWriteBeginParams = params(raw)?;
                let (inbound, artifacts) = (link.inbound.clone(), services.artifacts.clone());
                blocking(move || inbound.begin(&p, &artifacts)).await?;
                Ok(None)
            }
            methods::ARTIFACT_WRITE_END => {
                let p: wire::ArtifactWriteEndParams = params(raw)?;
                let inbound = link.inbound.clone();
                json(blocking(move || inbound.end(&p.transfer_id)).await?)
            }
            methods::ARTIFACT_WRITE_ABORT => {
                let p: wire::ArtifactWriteEndParams = params(raw)?;
                let inbound = link.inbound.clone();
                blocking(move || inbound.abort(&p.transfer_id)).await?;
                Ok(None)
            }
            other => Err(CallError::new(codes::UNKNOWN_METHOD, format!("Unknown method {other}."))),
        }
    }

    pub fn inspect_call(&self, call_id: &str) -> wire::CallInspectResult {
        match self.services.journal.inspect(call_id) {
            Some(record) => {
                let outcome = duplicate_outcome(&record);
                wire::CallInspectResult { state: record.state.as_str().to_string(), status: record.status.clone(), result: outcome.result, error: outcome.error, job_id: record.job_id }
            }
            None => wire::CallInspectResult {
                state: "not_found".into(),
                status: None,
                result: None,
                error: Some(CallError::new(codes::RESULT_EXPIRED, "This device has no record of that call: it never arrived, or its record has expired.").body()),
                job_id: None,
            },
        }
    }

    /// One bounded range: credit, one frame, acknowledgment, then the RPC finishes (spec 16.2).
    async fn artifact_read(&self, p: wire::ArtifactReadParams, link: &Arc<SessionLink>, deadline: Instant, cancel: CancelToken) -> Result<wire::ArtifactReadResult, CallError> {
        if p.offset < 0 || p.length < 0 || i64::from(p.length) > ARTIFACT_CHUNK_BYTES {
            return Err(invalid(format!("A read is an offset and up to {ARTIFACT_CHUNK_BYTES} bytes.")));
        }
        let transfer = parse_transfer_id(&p.transfer_id)?;
        let artifacts = self.services.artifacts.clone();
        let (artifact_id, offset, length) = (p.artifact_id.clone(), p.offset as u64, p.length as u64);
        let now = harness_companion_trust::now_unix();
        let (bytes, meta) = blocking(move || artifacts.read_range(&artifact_id, offset, length, now)).await?;
        let sent = bytes.len() as u64;
        let result = wire::ArtifactReadResult { transfer_id: p.transfer_id, offset: p.offset, length: sent as i32, total: meta.size as i64, sha256: meta.sha256.clone(), mime_type: meta.mime_type.clone(), complete: meta.complete };
        if sent == 0 {
            return Ok(result);
        }
        let flow = &link.flow;
        flow.begin(transfer, offset);
        // Dropped by the call's outer deadline as well, which ends the range.
        let range = RangeGuard { link, transfer, armed: true };
        let header = ArtifactChunkHeader { version: REVISION as u8, transfer_id: transfer, offset, length: sent as u32 };
        let mut message = Vec::with_capacity(ArtifactChunkHeader::LEN + bytes.len());
        message.extend_from_slice(&header.encode());
        message.extend_from_slice(&bytes);
        drop(bytes);
        // Recorded before the send, or an acknowledgment that overtakes this task reads as beyond what was sent.
        if !flow.reserve_and_record(&transfer, offset, sent, deadline).await {
            return Err(CallError::temporary(codes::REQUEST_EXPIRED, "No transfer credit became available before the deadline."));
        }
        let send = tokio::time::timeout_at(deadline.into(), link.binary.send(message)).await;
        if !matches!(send, Ok(Ok(()))) {
            return Err(CallError::temporary(codes::REQUEST_EXPIRED, "The connection could not take this chunk before the deadline."));
        }
        loop {
            // Harness cancels a range it no longer wants, and will never acknowledge it. It said so
            // itself, so this is not a stalled connection: other calls on it carry on.
            if cancel.is_cancelled() {
                range.release();
                return Err(CallError::new(codes::CANCELLED, "The artifact read was cancelled."));
            }
            let step = deadline.min(Instant::now() + std::time::Duration::from_millis(100));
            if flow.wait_acked(&transfer, offset + sent, step).await {
                break;
            }
            if Instant::now() >= deadline {
                return Err(CallError::temporary(codes::REQUEST_EXPIRED, "This chunk was not acknowledged before the deadline."));
            }
        }
        range.release();
        Ok(result)
    }
}

/// While armed, leaving a range with sent payload still unacknowledged ends the connection through ordinary loss
/// handling (spec 16.2): Harness may still acknowledge it, or never will. A range that sent nothing, because no credit
/// came before the deadline, ends only itself.
struct RangeGuard<'a> {
    link: &'a Arc<SessionLink>,
    transfer: [u8; 16],
    armed: bool,
}

impl RangeGuard<'_> {
    fn release(mut self) {
        self.armed = false;
        self.link.flow.finish(&self.transfer);
    }
}

impl Drop for RangeGuard<'_> {
    fn drop(&mut self) {
        if self.armed && self.link.flow.finish(&self.transfer) > 0 {
            self.link.end_connection.notify_one();
        }
    }
}

fn journal_failure(failure: crate::failure::Failure) -> CallError {
    if failure.code == codes::OVERLOAD {
        CallError::temporary(codes::OVERLOAD, failure.message)
    } else {
        CallError::new(codes::STORAGE_LIMIT, format!("Durable state cannot be stored, so nothing ran: {}", failure.message))
    }
}

/// Copies a device file into an immutable artifact for `node_copy`, under the call's deadline.
fn artifact_from_path(artifacts: &Arc<ArtifactStore>, path: &str, deadline: Instant, cancel: &CancelToken) -> Result<wire::ArtifactInfo, CallError> {
    use std::io::{Read, Write};
    let source = std::path::Path::new(path);
    if !source.is_absolute() {
        return Err(CallError::new(codes::PATH_INVALID, format!("{path} is not an absolute path.")));
    }
    // A FIFO would block the open below, holding a blocking-pool thread for good.
    let metadata = crate::files::regular_file(source)?;
    let reservation = artifacts.reserve(metadata.len())?;
    let temp = artifacts.temp_path("data");
    let copy = (|| -> Result<(), CallError> {
        let io = |e: std::io::Error| CallError::new(codes::FILE_IO_ERROR, format!("{path}: {e}"));
        let mut input = std::fs::File::open(source).map_err(io)?;
        let mut output = std::fs::File::create(&temp).map_err(io)?;
        let mut buffer = vec![0u8; 256 * 1024];
        let mut copied = 0u64;
        loop {
            if cancel.is_cancelled() {
                return Err(CallError::new(codes::CANCELLED, "The copy was cancelled."));
            }
            if Instant::now() >= deadline {
                return Err(CallError::new(codes::REQUEST_EXPIRED, "The copy did not finish within its deadline."));
            }
            let read = input.read(&mut buffer).map_err(io)?;
            if read == 0 {
                break;
            }
            copied += read as u64;
            if copied > metadata.len() {
                return Err(CallError::new(codes::FILE_CHANGED, format!("{path} grew during the copy.")));
            }
            output.write_all(&buffer[..read]).map_err(io)?;
        }
        output.sync_all().map_err(io)
    })();
    if let Err(error) = copy {
        let _ = std::fs::remove_file(&temp);
        return Err(error);
    }
    let meta = artifacts.adopt_file(&temp, "application/octet-stream", ArtifactKind::File, true, harness_companion_trust::now_unix(), reservation)?;
    Ok(meta.info())
}

#[cfg(test)]
mod tests {
    use super::*;
    use futures_util::FutureExt;

    #[tokio::test]
    async fn a_range_ends_the_connection_only_when_it_leaves_sent_payload_unacknowledged() {
        let link = crate::session::channels("session").link;
        let transfer = [3u8; 16];
        // The credit wait ran out first: nothing was sent.
        link.flow.begin(transfer, 0);
        drop(RangeGuard { link: &link, transfer, armed: true });
        assert!(link.end_connection.notified().now_or_never().is_none(), "nothing sent, nothing to end");
        // Sent and never acknowledged.
        link.flow.begin(transfer, 0);
        assert!(link.flow.reserve_and_record(&transfer, 0, 10, Instant::now()).await);
        drop(RangeGuard { link: &link, transfer, armed: true });
        assert!(link.end_connection.notified().now_or_never().is_some(), "unacknowledged payload ends the connection");
    }

    fn timed_call(timeout_ms: i64, expires_unix: i64) -> CallFrame {
        serde_json::from_value(serde_json::json!({
            "protocol": REVISION, "session_id": "s", "call_id": "0b6a1c1e-9b1f-4c1e-8a59-1f3c7d2a4b5c", "method": methods::PROCESS_START,
            "timeout_ms": timeout_ms, "expires_at": crate::registration::format_time(expires_unix), "params": {},
        }))
        .unwrap()
    }

    // 2026-11-07: a device clock about 15 s fast refused 15 of 17 calls ("admission deadline passed"), and a clock
    // a few seconds fast silently cut each call's budget by that much.
    #[test]
    fn a_device_clock_within_tolerance_either_way_admits_with_the_full_timeout() {
        let sent = 1_800_000_000;
        let received = Instant::now();
        for skew in [-CLOCK_TOLERANCE_SECONDS + 1, -60, 0, 14, 60, CLOCK_TOLERANCE_SECONDS - 16] {
            let admitted = admit(&timed_call(15_000, sent + 15), "s", sent + skew, received)
                .unwrap_or_else(|e| panic!("skew {skew}: {}", e.message));
            assert_eq!(admitted.deadline, received + Duration::from_secs(15), "skew {skew}");
        }
    }

    #[test]
    fn a_call_past_its_deadline_by_more_than_the_tolerance_or_inconsistent_is_refused() {
        let sent = 1_800_000_000;
        let late = admit(&timed_call(15_000, sent + 15), "s", sent + 15 + CLOCK_TOLERANCE_SECONDS, Instant::now()).err().expect("expired");
        assert_eq!(late.code, codes::REQUEST_EXPIRED);
        assert!(late.message.contains(&format!("{} seconds ago", CLOCK_TOLERANCE_SECONDS)), "{}", late.message);
        let behind = admit(&timed_call(15_000, sent + 15), "s", sent - CLOCK_TOLERANCE_SECONDS - 2, Instant::now()).err().expect("inconsistent");
        assert_eq!(behind.code, codes::REQUEST_EXPIRED);
        assert!(behind.message.contains("inconsistent"), "{}", behind.message);
    }

    #[cfg(unix)]
    #[test]
    fn a_copy_from_a_fifo_is_refused_without_opening_it() {
        let dir = std::env::temp_dir().join(format!("harness-exec-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        let fifo = dir.join("pipe");
        assert!(std::process::Command::new("mkfifo").arg(&fifo).status().unwrap().success());
        let artifacts = ArtifactStore::open(&dir.join("artifacts")).unwrap();
        let (sender, receiver) = std::sync::mpsc::channel();
        let path = fifo.display().to_string();
        std::thread::spawn(move || {
            let outcome = artifact_from_path(&artifacts, &path, Instant::now() + Duration::from_secs(5), &CancelToken::default());
            let _ = sender.send(outcome.map(|_| ()).map_err(|e| e.code));
        });
        // Opening a FIFO with no writer never returns: an answer at all is the proof.
        let outcome = receiver.recv_timeout(Duration::from_secs(5));
        if outcome.is_ok() {
            std::fs::remove_dir_all(&dir).unwrap();
        }
        assert_eq!(outcome.expect("the copy returned"), Err(codes::PATH_INVALID));
    }
}
