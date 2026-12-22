//! Durable duplicate suppression for effectful calls (spec 13.3).
//!
//! An append-only log, synced per state change, with an in-memory index. The reservation is durable
//! before execution, `started` is durable before any effect, and a failed write refuses the work.
//! The window between an external effect and recording its result stays explicit as `unknown`.
use crate::failure::{Failure, codes};
use crate::paths::{ensure_private_dir, write_private};
use harness_companion_protocol::ErrorBody;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::io::{BufRead, BufReader, Write};
use std::path::{Path, PathBuf};
use std::sync::Mutex;

/// Compact records this journal keeps at most; never exceeded by evicting one still required.
const MAX_RECORDS: usize = 8192;
const MAX_LOG_BYTES: u64 = 16 * 1024 * 1024;
/// How long a terminal record outlives its admission window, for reconciliation.
const RETAIN_AFTER_EXPIRY_SECONDS: i64 = 3600;
/// Larger results are not kept; a duplicate then gets `result_expired`, never a re-execution.
const MAX_STORED_RESULT_BYTES: usize = 32 * 1024;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CallState {
    Accepted,
    Started,
    Completed,
    Error,
    Cancelled,
    Unknown,
}

impl CallState {
    pub fn is_terminal(self) -> bool {
        !matches!(self, Self::Accepted | Self::Started)
    }
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Accepted => "accepted",
            Self::Started => "started",
            Self::Completed => "completed",
            Self::Error => "error",
            Self::Cancelled => "cancelled",
            Self::Unknown => "unknown",
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Record {
    pub call_id: String,
    pub digest: String,
    pub method: String,
    pub expires_at: i64,
    pub state: CallState,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub status: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub result: Option<serde_json::Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<ErrorBody>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub result_dropped: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub job_id: Option<String>,
    /// An active job's association outlives the admission window until the job is terminal.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub job_open: bool,
}

#[derive(Debug)]
pub enum Reservation {
    /// First sight of this call: execute it.
    New,
    /// Same call and same request: report what is known, execute nothing.
    Duplicate(Box<Record>),
    /// Same call ID, different request.
    Conflict,
}

struct Inner {
    records: HashMap<String, Record>,
    /// None after a compaction replaced the file but could not reopen it: the old handle names the replaced
    /// file, so appends through it would be lost. The next append reopens, or fails and refuses its work.
    log: Option<std::fs::File>,
    log_bytes: u64,
    // A failed append may have left an unterminated tail. Only an atomic rewrite can make appending safe again.
    log_requires_rewrite: bool,
}

pub struct Journal {
    dir: PathBuf,
    inner: Mutex<Inner>,
    #[cfg(test)]
    pub fail_writes: std::sync::atomic::AtomicBool,
    #[cfg(test)]
    fail_reopen: std::sync::atomic::AtomicBool,
}

fn log_path(dir: &Path) -> PathBuf {
    dir.join("journal.log")
}

fn open_log(dir: &Path) -> Result<std::fs::File, Failure> {
    let mut options = std::fs::OpenOptions::new();
    options.create(true).append(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    options.open(log_path(dir)).map_err(|e| Failure::io("journal", e))
}

impl Journal {
    /// Loads the journal and applies restart rules: an `accepted` call never ran and is cancelled;
    /// a `started` call without a trustworthy outcome becomes `unknown` (spec 13.3). A later line
    /// supersedes an earlier one; a torn final line from a crash is ignored.
    pub fn open(dir: &Path, now: i64) -> Result<Self, Failure> {
        ensure_private_dir(dir)?;
        let mut records: HashMap<String, Record> = HashMap::new();
        match std::fs::File::open(log_path(dir)) {
            Ok(file) => {
                let mut reader = BufReader::new(file);
                let mut frame = Vec::new();
                while reader.read_until(b'\n', &mut frame).map_err(|e| Failure::io("journal", e))? != 0 {
                    let Some(line) = frame.strip_suffix(b"\n") else { break };
                    let record = serde_json::from_slice::<Record>(line).map_err(|e| Failure::io("journal record", e))?;
                    records.insert(record.call_id.clone(), record);
                    frame.clear();
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(e) => return Err(Failure::io("journal", e)),
        }
        for record in records.values_mut() {
            match record.state {
                CallState::Accepted => {
                    record.state = CallState::Cancelled;
                    record.status = Some("cancelled".into());
                    record.error = Some(ErrorBody {
                        code: codes::CANCELLED.into(),
                        message: "The companion restarted before this call started; nothing ran.".into(),
                        may_have_executed: false,
                        retryable: false,
                        current_sha256: None,
                    });
                }
                CallState::Started if record.job_id.is_none() => {
                    record.state = CallState::Unknown;
                    record.status = Some("unknown".into());
                    record.error = Some(ErrorBody {
                        code: codes::OUTCOME_UNKNOWN.into(),
                        message: "The companion restarted during this call; its outcome is unknown.".into(),
                        may_have_executed: true,
                        retryable: false,
                        current_sha256: None,
                    });
                }
                _ => {}
            }
        }
        let journal = Self {
            dir: dir.to_path_buf(),
            inner: Mutex::new(Inner { log: Some(open_log(dir)?), records, log_bytes: 0, log_requires_rewrite: false }),
            #[cfg(test)]
            fail_writes: std::sync::atomic::AtomicBool::new(false),
            #[cfg(test)]
            fail_reopen: std::sync::atomic::AtomicBool::new(false),
        };
        {
            let mut inner = journal.inner.lock().expect("journal lock");
            journal.compact(&mut inner, now)?;
        }
        Ok(journal)
    }

    fn append(&self, inner: &mut Inner, record: &Record) -> Result<(), Failure> {
        if inner.log_requires_rewrite {
            return Err(Failure::io("journal", "a failed append must be repaired before writing another record"));
        }
        #[cfg(test)]
        if self.fail_writes.load(std::sync::atomic::Ordering::SeqCst) {
            return Err(Failure::io("journal", "injected write failure"));
        }
        let mut line = serde_json::to_vec(record).map_err(|e| Failure::io("journal", e))?;
        line.push(b'\n');
        let log = match &mut inner.log {
            Some(log) => log,
            empty => empty.insert(self.reopen()?),
        };
        if let Err(error) = log.write_all(&line).and_then(|()| log.sync_data()) {
            inner.log_requires_rewrite = true;
            return Err(Failure::io("journal", error));
        }
        inner.log_bytes += line.len() as u64;
        Ok(())
    }

    /// Rewrites the log with only records still required, then atomically replaces it.
    fn compact(&self, inner: &mut Inner, now: i64) -> Result<(), Failure> {
        inner.records.retain(|_, r| !evictable(r, now));
        let mut bytes = Vec::new();
        for record in inner.records.values() {
            bytes.extend_from_slice(&serde_json::to_vec(record).map_err(|e| Failure::io("journal", e))?);
            bytes.push(b'\n');
        }
        write_private(&log_path(&self.dir), &bytes)?;
        inner.log_bytes = bytes.len() as u64;
        inner.log_requires_rewrite = false;
        inner.log = None;
        inner.log = Some(self.reopen()?);
        Ok(())
    }

    fn reopen(&self) -> Result<std::fs::File, Failure> {
        #[cfg(test)]
        if self.fail_reopen.load(std::sync::atomic::Ordering::SeqCst) {
            return Err(Failure::io("journal", "injected reopen failure"));
        }
        open_log(&self.dir)
    }

    /// Reserves the call before any execution. `Err` means durable state could not be kept, so
    /// nothing may run. A full journal of still-required records is overload, not eviction.
    pub fn reserve(&self, call_id: &str, digest: &str, method: &str, expires_at: i64, now: i64) -> Result<Reservation, Failure> {
        let mut inner = self.inner.lock().expect("journal lock");
        if let Some(existing) = inner.records.get(call_id) {
            if existing.digest != digest || existing.method != method {
                return Ok(Reservation::Conflict);
            }
            return Ok(Reservation::Duplicate(Box::new(existing.clone())));
        }
        if inner.log_requires_rewrite || inner.records.len() >= MAX_RECORDS || inner.log_bytes >= MAX_LOG_BYTES {
            self.compact(&mut inner, now)?;
            if inner.records.len() >= MAX_RECORDS {
                return Err(Failure::retryable(codes::OVERLOAD, "The execution journal is full of records still needed for duplicate suppression."));
            }
        }
        let record = Record {
            call_id: call_id.to_string(),
            digest: digest.to_string(),
            method: method.to_string(),
            expires_at,
            state: CallState::Accepted,
            status: None,
            result: None,
            error: None,
            result_dropped: false,
            job_id: None,
            job_open: false,
        };
        self.append(&mut inner, &record)?;
        inner.records.insert(call_id.to_string(), record);
        Ok(Reservation::New)
    }

    fn change(&self, call_id: &str, change: impl FnOnce(&mut Record)) -> Result<(), Failure> {
        let mut inner = self.inner.lock().expect("journal lock");
        let Some(mut record) = inner.records.get(call_id).cloned() else {
            return Err(Failure::io("journal", "call is not in the journal"));
        };
        change(&mut record);
        self.append(&mut inner, &record)?;
        inner.records.insert(call_id.to_string(), record);
        Ok(())
    }

    /// Commits `started`. Fails closed: if this fails, no effect may be attempted.
    pub fn mark_started(&self, call_id: &str) -> Result<(), Failure> {
        self.change(call_id, |r| r.state = CallState::Started)
    }

    /// Commits the call-to-job association before the job handle is returned (spec 15.2).
    pub fn set_job(&self, call_id: &str, job_id: &str) -> Result<(), Failure> {
        self.change(call_id, |r| {
            r.job_id = Some(job_id.to_string());
            r.job_open = true;
        })
    }

    /// At startup: every job of an earlier run ended with it, or was ended by JobManager::open, so no
    /// event will ever close these. The association stays readable until the record is evicted.
    pub fn close_jobs_of_earlier_runs(&self) {
        let open: Vec<String> = self.inner.lock().expect("journal lock").records.values().filter(|r| r.job_open).filter_map(|r| r.job_id.clone()).collect();
        for job_id in open {
            self.job_finished(&job_id);
        }
    }

    pub fn job_finished(&self, job_id: &str) {
        let call_id = {
            let inner = self.inner.lock().expect("journal lock");
            inner.records.values().find(|r| r.job_id.as_deref() == Some(job_id)).map(|r| r.call_id.clone())
        };
        if let Some(call_id) = call_id {
            // A lost update only lengthens this record's retention to its next compaction window.
            let _ = self.change(&call_id, |r| r.job_open = false);
        }
    }

    pub fn finish(&self, call_id: &str, state: CallState, status: &str, result: Option<serde_json::Value>, error: Option<ErrorBody>) -> Result<(), Failure> {
        let answered = result.is_some();
        let stored = result.filter(|r| serde_json::to_vec(r).map(|b| b.len() <= MAX_STORED_RESULT_BYTES).unwrap_or(false));
        let dropped = answered && stored.is_none() && state == CallState::Completed;
        self.change(call_id, |r| {
            r.state = state;
            r.status = Some(status.to_string());
            r.result = stored;
            r.result_dropped = dropped;
            r.error = error;
        })
    }

    pub fn inspect(&self, call_id: &str) -> Option<Record> {
        self.inner.lock().expect("journal lock").records.get(call_id).cloned()
    }

    /// Bounded maintenance: drops terminal records past their retention window.
    pub fn maintain(&self, now: i64) -> Result<(), Failure> {
        let mut inner = self.inner.lock().expect("journal lock");
        if inner.log_requires_rewrite || inner.log_bytes > MAX_LOG_BYTES / 4 && inner.records.values().any(|r| evictable(r, now)) {
            self.compact(&mut inner, now)?;
        }
        Ok(())
    }
}

/// A record may go only after its request can no longer be admitted, and after its job ended.
fn evictable(record: &Record, now: i64) -> bool {
    // A call left started with its job known has no further state to reach after a restart.
    let settled = record.state.is_terminal() || (record.state == CallState::Started && record.job_id.is_some());
    settled && !record.job_open && record.expires_at + RETAIN_AFTER_EXPIRY_SECONDS < now
}

/// SHA-256 over method, normalized arguments and run association (spec 13.3). Keys are sorted here,
/// regardless of how the JSON library orders maps. Session routing, `timeout_ms` and `expires_at`
/// are excluded: a retry cannot extend the original admission expiry, which the journal retains.
pub fn request_digest(method: &str, params: &serde_json::Value, run_id: Option<&str>) -> String {
    let mut context = ring::digest::Context::new(&ring::digest::SHA256);
    context.update(b"harness-call-v1\0");
    context.update(method.as_bytes());
    context.update(b"\0");
    context.update(run_id.unwrap_or("").as_bytes());
    context.update(b"\0");
    canonical(params, &mut context);
    harness_companion_trust::hex(context.finish().as_ref())
}

fn canonical(value: &serde_json::Value, out: &mut ring::digest::Context) {
    match value {
        serde_json::Value::Object(map) => {
            let mut keys: Vec<&String> = map.keys().collect();
            keys.sort();
            out.update(b"{");
            for key in keys {
                out.update(serde_json::to_string(key).unwrap_or_default().as_bytes());
                out.update(b":");
                canonical(&map[key], out);
                out.update(b",");
            }
            out.update(b"}");
        }
        serde_json::Value::Array(items) => {
            out.update(b"[");
            for item in items {
                canonical(item, out);
                out.update(b",");
            }
            out.update(b"]");
        }
        other => out.update(other.to_string().as_bytes()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!("harness-journal-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn reservation_is_unique_and_conflicts_on_changed_requests() {
        let dir = dir();
        let journal = Journal::open(&dir, 100).unwrap();
        assert!(matches!(journal.reserve("c1", "d1", "process.start", 200, 100).unwrap(), Reservation::New));
        assert!(matches!(journal.reserve("c1", "d1", "process.start", 200, 100).unwrap(), Reservation::Duplicate(_)));
        assert!(matches!(journal.reserve("c1", "d2", "process.start", 200, 100).unwrap(), Reservation::Conflict));
        assert!(matches!(journal.reserve("c1", "d1", "file.write", 200, 100).unwrap(), Reservation::Conflict));
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// A compaction that replaced the log but could not reopen it must not leave appends going to the replaced
    /// file, where they would vanish at the next restart while reporting success.
    #[test]
    fn records_after_a_failed_reopen_reach_the_current_log_or_are_refused() {
        let dir = dir();
        let journal = Journal::open(&dir, 100).unwrap();
        assert!(matches!(journal.reserve("before", "d", "process.start", 200, 100).unwrap(), Reservation::New));
        journal.fail_reopen.store(true, std::sync::atomic::Ordering::SeqCst);
        assert!(journal.compact(&mut journal.inner.lock().unwrap(), 100).is_err());
        assert!(journal.reserve("refused", "d", "process.start", 200, 100).is_err(), "no log to make it durable in");
        journal.fail_reopen.store(false, std::sync::atomic::Ordering::SeqCst);
        assert!(matches!(journal.reserve("after", "d", "process.start", 200, 100).unwrap(), Reservation::New));
        drop(journal);
        let reopened = Journal::open(&dir, 100).unwrap();
        assert!(reopened.inspect("before").is_some());
        assert!(reopened.inspect("after").is_some(), "a record acknowledged after the compaction survives a restart");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a35_failed_persistence_refuses_before_any_effect() {
        let dir = dir();
        let journal = Journal::open(&dir, 100).unwrap();
        journal.fail_writes.store(true, std::sync::atomic::Ordering::SeqCst);
        assert!(journal.reserve("c1", "d", "process.start", 200, 100).is_err());
        assert!(journal.inspect("c1").is_none(), "a failed reservation leaves nothing behind");
        journal.fail_writes.store(false, std::sync::atomic::Ordering::SeqCst);
        assert!(matches!(journal.reserve("c1", "d", "process.start", 200, 100).unwrap(), Reservation::New));
        journal.fail_writes.store(true, std::sync::atomic::Ordering::SeqCst);
        assert!(journal.mark_started("c1").is_err());
        assert_eq!(journal.inspect("c1").unwrap().state, CallState::Accepted);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a37_restart_cancels_unstarted_and_marks_started_unknown() {
        let dir = dir();
        {
            let journal = Journal::open(&dir, 100).unwrap();
            journal.reserve("accepted", "d", "m", 200, 100).unwrap();
            journal.reserve("started", "d", "m", 200, 100).unwrap();
            journal.mark_started("started").unwrap();
            journal.reserve("done", "d", "m", 200, 100).unwrap();
            journal.mark_started("done").unwrap();
            journal.finish("done", CallState::Completed, "ok", Some(serde_json::json!({"k": 1})), None).unwrap();
            journal.reserve("job", "d", "process.start", 200, 100).unwrap();
            journal.mark_started("job").unwrap();
            journal.set_job("job", "j1").unwrap();
        }
        // A crash can leave half a line.
        let mut log = std::fs::OpenOptions::new().append(true).open(log_path(&dir)).unwrap();
        log.write_all(b"{\"call_id\":\"torn").unwrap();
        drop(log);
        let journal = Journal::open(&dir, 110).unwrap();
        assert_eq!(journal.inspect("accepted").unwrap().state, CallState::Cancelled);
        let unknown = journal.inspect("started").unwrap();
        assert_eq!(unknown.state, CallState::Unknown);
        assert!(unknown.error.unwrap().may_have_executed);
        assert_eq!(journal.inspect("done").unwrap().result, Some(serde_json::json!({"k": 1})));
        assert!(journal.inspect("job").unwrap().job_open, "the job association survives until the job is terminal");
        // The duplicate rule still holds after restart: nothing can run these again.
        assert!(matches!(journal.reserve("started", "d", "m", 200, 110).unwrap(), Reservation::Duplicate(_)));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_corrupt_complete_record_is_preserved_and_prevents_startup() {
        let dir = dir();
        let journal = Journal::open(&dir, 100).unwrap();
        journal.reserve("known", "d", "m", 200, 100).unwrap();
        journal.mark_started("known").unwrap();
        drop(journal);
        let path = log_path(&dir);
        let mut original = std::fs::read(&path).unwrap();
        original.extend_from_slice(b"{\"call_id\":\"corrupt\"\n");
        write_private(&path, &original).unwrap();

        assert!(Journal::open(&dir, 110).is_err());
        assert_eq!(std::fs::read(&path).unwrap(), original);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn records_outlive_admission_and_only_then_are_evicted() {
        let dir = dir();
        {
            let journal = Journal::open(&dir, 100).unwrap();
            journal.reserve("old", "d", "m", 110, 100).unwrap();
            journal.mark_started("old").unwrap();
            journal.finish("old", CallState::Completed, "ok", None, None).unwrap();
            journal.reserve("job", "d", "m", 110, 100).unwrap();
            journal.mark_started("job").unwrap();
            journal.set_job("job", "j1").unwrap();
            journal.finish("job", CallState::Completed, "ok", None, None).unwrap();
        }
        // Within retention: still known. Long after: gone, except the open job association.
        assert!(Journal::open(&dir, 120).unwrap().inspect("old").is_some());
        let journal = Journal::open(&dir, 110 + RETAIN_AFTER_EXPIRY_SECONDS + 1).unwrap();
        assert!(journal.inspect("old").is_none());
        assert!(journal.inspect("job").is_some());
        journal.job_finished("j1");
        drop(journal);
        assert!(Journal::open(&dir, 110 + RETAIN_AFTER_EXPIRY_SECONDS + 2).unwrap().inspect("job").is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_job_of_an_earlier_run_no_longer_holds_its_record() {
        let dir = dir();
        {
            let journal = Journal::open(&dir, 100).unwrap();
            journal.reserve("job", "d", "m", 110, 100).unwrap();
            journal.mark_started("job").unwrap();
            journal.set_job("job", "j1").unwrap();
            journal.finish("job", CallState::Completed, "ok", None, None).unwrap();
            journal.close_jobs_of_earlier_runs();
            assert!(!journal.inspect("job").unwrap().job_open);
        }
        assert!(Journal::open(&dir, 110 + RETAIN_AFTER_EXPIRY_SECONDS + 1).unwrap().inspect("job").is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn oversized_results_become_result_expired_not_reexecution() {
        let dir = dir();
        let journal = Journal::open(&dir, 100).unwrap();
        journal.reserve("c", "d", "m", 200, 100).unwrap();
        journal.mark_started("c").unwrap();
        let big = serde_json::json!({"data": "x".repeat(MAX_STORED_RESULT_BYTES + 1)});
        journal.finish("c", CallState::Completed, "ok", Some(big), None).unwrap();
        let record = journal.inspect("c").unwrap();
        assert!(record.result.is_none() && record.result_dropped);
        // Some calls answer with nothing, and nothing was dropped.
        journal.reserve("e", "d", "m", 200, 100).unwrap();
        journal.finish("e", CallState::Completed, "ok", None, None).unwrap();
        assert!(!journal.inspect("e").unwrap().result_dropped);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn digest_ignores_key_order_and_sees_every_value() {
        let a = serde_json::json!({"a": 1, "b": {"x": [1, 2], "y": "s"}});
        let b = serde_json::json!({"b": {"y": "s", "x": [1, 2]}, "a": 1});
        let c = serde_json::json!({"a": 1, "b": {"x": [2, 1], "y": "s"}});
        assert_eq!(request_digest("m", &a, Some("r")), request_digest("m", &b, Some("r")));
        assert_ne!(request_digest("m", &a, Some("r")), request_digest("m", &c, Some("r")));
        assert_ne!(request_digest("m", &a, Some("r")), request_digest("n", &a, Some("r")));
        assert_ne!(request_digest("m", &a, Some("r")), request_digest("m", &a, Some("s")));
    }
}
