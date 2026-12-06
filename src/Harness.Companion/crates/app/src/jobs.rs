//! Managed process jobs (spec 15.1, 15.2): handles, offsets, retention, cancellation and limits.
//!
//! Each job has one supervising thread plus one reader per output stream. Readers never stop draining,
//! so a child cannot block on a full pipe. Everything returned over the wire is offset-based.
use crate::artifacts::{ArtifactStore, Reservation};
use crate::cancel::CancelToken;
use crate::failure::{CallError, codes, invalid};
use crate::output::{OutputLog, enforce_limit, segment_size_for};
use crate::paths::{ensure_private_dir, write_private};
use crate::process::{self, OwnedChild, SpawnRequest, Spawned};
use crate::registration::format_time;
use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use harness_companion_protocol::{
    ACTIVITY_OUTPUT_BYTES, ARTIFACT_RETENTION_SECONDS, CANCEL_GRACE_SECONDS, InspectParams, InspectResult, JOB_CANCEL_REQUESTED_REASON, JOB_RUNTIME_MAX_MS, JobStateFrame, MANAGED_JOBS, OUTPUT_RETAINED_MAX_BYTES,
    PROCESS_CHUNK_BYTES, PROCESS_SPAWN_ARGS_BYTES, ResizeParams, StartParams, StdinParams, StreamChunk,
};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashMap, VecDeque};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::mpsc::{SyncSender, TrySendError, sync_channel};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

const POLL: Duration = Duration::from_millis(20);
/// After a process ends, how long its readers may finish draining before the job is reported.
const DRAIN_GRACE: Duration = Duration::from_secs(2);
/// After a forced kill, how long before reporting that termination failed.
const KILL_GRACE: Duration = Duration::from_secs(2);
const MAX_RESTORED_JOBS: usize = 64;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum JobState {
    Running,
    Exited,
    TimedOut,
    Cancelled,
    Failed,
    Unknown,
}

impl JobState {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Running => "running",
            Self::Exited => "exited",
            Self::TimedOut => "timed_out",
            Self::Cancelled => "cancelled",
            Self::Failed => "failed",
            Self::Unknown => "unknown",
        }
    }
}

/// The persisted job record, written atomically at start and at its terminal state.
#[derive(Debug, Clone, Serialize, Deserialize)]
struct JobRecord {
    job_id: String,
    pid: Option<u32>,
    pid_start: Option<u64>,
    output_limit: u64,
    started_at: i64,
    state: JobState,
    exit_code: Option<i32>,
    signal: Option<i32>,
    reason: Option<String>,
    finished_at: Option<i64>,
}

struct Shared {
    record: JobRecord,
    stdout: OutputLog,
    stderr: OutputLog,
    tail: VecDeque<u8>,
    readers_open: usize,
    /// (kill deadline, state, reason) once ending has been requested.
    ending: Option<(Instant, JobState, String)>,
    /// True while the supervisor runs; the job counts toward the limit.
    active: bool,
}

struct Job {
    id: String,
    label: String,
    dir: PathBuf,
    shared: Mutex<Shared>,
    changed: Condvar,
    stdin: Mutex<Option<SyncSender<Vec<u8>>>>,
    pty: Mutex<Option<Box<dyn portable_pty::MasterPty + Send>>>,
    /// Quota held while the retained output exists.
    /// The job's whole output limit while it runs, and what it actually retained once it has ended,
    /// so that finished jobs waiting out their retention do not fill the quota.
    reservation: Mutex<Option<Reservation>>,
}

type EventSink = Arc<dyn Fn(JobStateFrame) + Send + Sync>;

pub struct JobManager {
    dir: PathBuf,
    artifacts: Arc<ArtifactStore>,
    jobs: Mutex<HashMap<String, Arc<Job>>>,
    events: EventSink,
}

fn job_frame(record: &JobRecord) -> JobStateFrame {
    JobStateFrame { job_id: record.job_id.clone(), state: record.state.as_str().to_string(), exit_code: record.exit_code, signal: record.signal, reason: record.reason.clone() }
}

fn write_record(dir: &Path, record: &JobRecord) -> Result<(), CallError> {
    let bytes = serde_json::to_vec(record).map_err(|e| CallError::new(codes::STORAGE_LIMIT, e.to_string()))?;
    write_private(&dir.join("job.json"), &bytes).map_err(|e| CallError::new(codes::STORAGE_LIMIT, e.message))
}

/// For a job already running, whose first record was stored: a failure here leaves the state before
/// it, and a restart reads a running job as unknown, which is honest.
fn update_record(dir: &Path, record: &JobRecord) {
    let _ = write_record(dir, record);
}

impl JobManager {
    /// Loads records of earlier runs. A job left running by a crash becomes `unknown`, its group is
    /// ended if its leader's identity still matches, and its retained output stays readable.
    pub fn open(dir: &Path, artifacts: Arc<ArtifactStore>, events: EventSink, now: i64) -> Result<Self, crate::failure::Failure> {
        ensure_private_dir(dir)?;
        let mut jobs = HashMap::new();
        let mut found = Vec::new();
        if let Ok(reader) = std::fs::read_dir(dir) {
            for entry in reader.flatten() {
                let job_dir = entry.path();
                let Some(mut record) = std::fs::read(job_dir.join("job.json")).ok().and_then(|b| serde_json::from_slice::<JobRecord>(&b).ok()) else {
                    let _ = std::fs::remove_dir_all(&job_dir);
                    continue;
                };
                // Every one of these, however many there are: a job left running must not outlive this.
                if record.state == JobState::Running {
                    if let Some(pid) = record.pid {
                        process::kill_orphan_group(pid, record.pid_start);
                    }
                    record.state = JobState::Unknown;
                    record.reason = Some("The companion restarted while this job ran.".into());
                    record.finished_at = Some(now);
                    update_record(&job_dir, &record);
                }
                found.push((job_dir, record));
            }
        }
        // The newest stay readable. An older one's retained output goes, and it reads as an unknown job.
        found.sort_by_key(|(_, record)| std::cmp::Reverse(record.started_at));
        for (job_dir, _) in found.drain(MAX_RESTORED_JOBS.min(found.len())..) {
            let _ = std::fs::remove_dir_all(&job_dir);
        }
        for (job_dir, record) in found {
            let segment = segment_size_for(record.output_limit);
            let stdout = OutputLog::reopen(&job_dir, "stdout", segment);
            let stderr = OutputLog::reopen(&job_dir, "stderr", segment);
            let reservation = artifacts.reserve(stdout.retained() + stderr.retained()).ok();
            let job = Job {
                id: record.job_id.clone(),
                label: record.job_id.clone(),
                dir: job_dir.clone(),
                shared: Mutex::new(Shared { stdout, stderr, record, tail: VecDeque::new(), readers_open: 0, ending: None, active: false }),
                changed: Condvar::new(),
                stdin: Mutex::new(None),
                pty: Mutex::new(None),
                reservation: Mutex::new(reservation),
            };
            jobs.insert(job.id.clone(), Arc::new(job));
        }
        Ok(Self { dir: dir.to_path_buf(), artifacts, jobs: Mutex::new(jobs), events })
    }

    pub fn active_count(&self) -> usize {
        self.jobs.lock().expect("jobs lock").values().filter(|j| j.shared.lock().expect("job lock").active).count()
    }

    /// Starts a job and returns once it is running. `on_spawned` commits the call-to-job association
    /// durably before the handle can reach Harness; if it fails, the job is ended and the call fails.
    ///
    /// `cancel` is checked under the jobs lock, and a job is listed before that lock is released. Stop
    /// and Exit cancel every call's token first and then take this lock in `cancel_all`, so a call
    /// already past the gate either sees its token here or leaves a job that `cancel_all` finds. Without
    /// this, a command could start after Stop Agent had finished, and nothing would end it.
    pub fn start(&self, params: &StartParams, cancel: &CancelToken, on_spawned: impl FnOnce(&str) -> Result<(), CallError>) -> Result<(String, Option<u32>), CallError> {
        if params.runtime_timeout_ms < 1 || params.runtime_timeout_ms > JOB_RUNTIME_MAX_MS {
            return Err(invalid(format!("runtime_timeout_ms must be 1 to {JOB_RUNTIME_MAX_MS}.")));
        }
        if params.output_limit_bytes < 1 || params.output_limit_bytes > OUTPUT_RETAINED_MAX_BYTES {
            return Err(invalid(format!("output_limit_bytes must be 1 to {OUTPUT_RETAINED_MAX_BYTES}.")));
        }
        check_spawn_size(params)?;
        let pty = match (params.pty_rows, params.pty_columns) {
            (None, None) => None,
            (Some(rows), Some(columns)) => Some(pty_size(rows, columns)?),
            _ => return Err(invalid("pty_rows and pty_columns come together.")),
        };
        let cwd = match params.cwd.as_deref() {
            Some(cwd) if !Path::new(cwd).is_absolute() => return Err(CallError::new(codes::CWD_INVALID, format!("{cwd} is not an absolute path."))),
            Some(cwd) => PathBuf::from(cwd),
            None => crate::paths::home_dir().ok_or_else(|| CallError::new(codes::CWD_INVALID, "This user has no home directory."))?,
        };
        if !cwd.is_dir() {
            return Err(CallError::new(codes::CWD_INVALID, format!("{} is not a directory on this device.", cwd.display())));
        }
        let executable = process::resolve_executable(&params.executable)?;
        let limit = params.output_limit_bytes as u64;

        let mut jobs = self.jobs.lock().expect("jobs lock");
        if cancel.is_cancelled() {
            return Err(CallError::new(codes::CANCELLED, "Cancelled before it started; nothing ran."));
        }
        let running = jobs.values().filter(|j| j.shared.lock().expect("job lock").active).count();
        if running >= MANAGED_JOBS as usize {
            return Err(CallError::temporary(codes::JOB_LIMIT, format!("This device already runs {MANAGED_JOBS} managed jobs.")));
        }
        let reservation = self.artifacts.reserve(limit)?;
        let job_id = uuid::Uuid::new_v4().to_string();
        let job_dir = self.dir.join(&job_id);
        ensure_private_dir(&job_dir).map_err(|e| CallError::new(codes::STORAGE_LIMIT, e.message))?;

        let env: BTreeMap<String, String> = params.env.clone().unwrap_or_default();
        let request = SpawnRequest { executable: &executable, args: &params.args, cwd: &cwd, env: &env, pty };
        let spawned = match process::spawn(&request) {
            Ok(spawned) => spawned,
            Err(error) => {
                let _ = std::fs::remove_dir_all(&job_dir);
                return Err(error);
            }
        };
        let pid = spawned.child.pid();
        let segment = segment_size_for(limit);
        let record = JobRecord {
            job_id: job_id.clone(),
            pid,
            pid_start: pid.and_then(process::process_start_time),
            output_limit: limit,
            started_at: harness_companion_trust::now_unix(),
            state: JobState::Running,
            exit_code: None,
            signal: None,
            reason: None,
            finished_at: None,
        };
        // Without this record a restart cannot find the child. A launched child may already have acted.
        let mut spawned = spawned;
        if let Err(error) = write_record(&job_dir, &record) {
            if stop_failed_start(spawned.child.as_mut()) {
                let _ = std::fs::remove_dir_all(&job_dir);
            }
            return Err(error.executed());
        }
        let label = executable.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        let Spawned { mut child, stdout, stderr, stdin, pty: master } = spawned;
        let readers_open = 1 + usize::from(stderr.is_some());
        let job = Arc::new(Job {
            id: job_id.clone(),
            label: format!("{label} ({})", &job_id[..8]),
            dir: job_dir.clone(),
            shared: Mutex::new(Shared {
                record,
                stdout: OutputLog::new(&job_dir, "stdout", segment),
                stderr: OutputLog::new(&job_dir, "stderr", segment),
                tail: VecDeque::new(),
                readers_open,
                ending: None,
                active: true,
            }),
            changed: Condvar::new(),
            stdin: Mutex::new(None),
            pty: Mutex::new(master),
            reservation: Mutex::new(Some(reservation)),
        });
        if let Err(error) = on_spawned(&job_id) {
            if stop_failed_start(child.as_mut()) {
                let _ = std::fs::remove_dir_all(&job_dir);
            }
            return Err(error.executed());
        }
        jobs.insert(job_id.clone(), job.clone());
        drop(jobs);

        spawn_reader(job.clone(), stdout, true);
        if let Some(stderr) = stderr {
            spawn_reader(job.clone(), stderr, false);
        }
        if let Some(stdin) = stdin {
            let (sender, receiver) = sync_channel::<Vec<u8>>(2);
            *job.stdin.lock().expect("stdin lock") = Some(sender);
            if let Err(error) = std::thread::Builder::new().name("job-stdin".into()).spawn(move || write_stdin(stdin, receiver)) {
                return Err(unsupervised(&job, Some(&mut child), &error));
            }
        }
        let deadline = Instant::now() + Duration::from_millis(params.runtime_timeout_ms as u64);
        let events = self.events.clone();
        let supervised = job.clone();
        if let Err(error) = std::thread::Builder::new().name("job-supervisor".into()).spawn(move || supervise(supervised, child, deadline, events)) {
            return Err(unsupervised(&job, None, &error));
        }
        Ok((job_id, pid))
    }

    fn job(&self, id: &str) -> Result<Arc<Job>, CallError> {
        self.jobs.lock().expect("jobs lock").get(id).cloned().ok_or_else(|| CallError::new(codes::JOB_UNKNOWN, format!("No job {id} on this device.")))
    }

    pub fn inspect(&self, params: &InspectParams) -> Result<InspectResult, CallError> {
        let max = params.max_bytes.unwrap_or(PROCESS_CHUNK_BYTES as i32);
        if max < 0 || i64::from(max) > PROCESS_CHUNK_BYTES {
            return Err(invalid(format!("max_bytes must be 0 to {PROCESS_CHUNK_BYTES}.")));
        }
        for offset in [params.stdout_offset, params.stderr_offset].into_iter().flatten() {
            if offset < 0 {
                return Err(invalid("Offsets are not negative."));
            }
        }
        let job = self.job(&params.job_id)?;
        let shared = job.shared.lock().expect("job lock");
        let stdout = chunk(&shared.stdout, params.stdout_offset.unwrap_or(0) as u64, max as usize)?;
        let stderr = chunk(&shared.stderr, params.stderr_offset.unwrap_or(0) as u64, max as usize)?;
        let record = &shared.record;
        Ok(InspectResult {
            state: record.state.as_str().to_string(),
            exit_code: record.exit_code,
            signal: record.signal,
            reason: record.reason.clone(),
            stdout,
            stderr,
            started_at: format_time(record.started_at),
            finished_at: record.finished_at.map(format_time),
        })
    }

    pub fn stdin(&self, params: &StdinParams, deadline: Instant) -> Result<(), CallError> {
        let job = self.job(&params.job_id)?;
        let data = match params.data_b64.as_deref() {
            Some(text) => STANDARD.decode(text).map_err(|_| invalid("data_b64 is not base64."))?,
            None => Vec::new(),
        };
        if data.len() as i64 > PROCESS_CHUNK_BYTES {
            return Err(invalid(format!("One call carries at most {PROCESS_CHUNK_BYTES} bytes of input.")));
        }
        // A clone, so a child that is not reading cannot hold up the job's own end of life.
        let sender = job.stdin.lock().expect("stdin lock").clone().ok_or_else(|| CallError::new(codes::INPUT_FAILED, "This job's input is closed."))?;
        let send = |mut pending: Vec<u8>| -> Result<(), CallError> {
            loop {
                match sender.try_send(pending) {
                    Ok(()) => return Ok(()),
                    Err(TrySendError::Disconnected(_)) => return Err(CallError::new(codes::INPUT_FAILED, "This job's input is closed.")),
                    Err(TrySendError::Full(back)) => {
                        if Instant::now() >= deadline {
                            return Err(CallError::new(codes::INPUT_FAILED, "The job is not reading its input.").executed());
                        }
                        pending = back;
                        std::thread::sleep(POLL);
                    }
                }
            }
        };
        if !data.is_empty() {
            send(data)?;
        }
        if params.eof == Some(true) {
            if job.pty.lock().expect("pty lock").is_some() {
                // On a terminal, EOF is the line discipline's end-of-file character, queued like any input.
                send(vec![0x04])?;
            } else {
                // Closing the pipe is EOF. The writer ends when the last sender drops.
                drop(sender);
            }
            job.stdin.lock().expect("stdin lock").take();
        }
        Ok(())
    }

    pub fn resize(&self, params: &ResizeParams) -> Result<(), CallError> {
        let (rows, cols) = pty_size(params.rows, params.columns)?;
        let job = self.job(&params.job_id)?;
        let guard = job.pty.lock().expect("pty lock");
        let master = guard.as_ref().ok_or_else(|| invalid("This job has no terminal."))?;
        master.resize(portable_pty::PtySize { rows, cols, pixel_width: 0, pixel_height: 0 }).map_err(|e| CallError::new(codes::INPUT_FAILED, format!("Resize failed: {e}")))
    }

    /// Requests the job's end. Its state is reported through inspection and `job_state`.
    pub fn cancel(&self, job_id: &str) -> Result<(), CallError> {
        let job = self.job(job_id)?;
        request_end(&job, Instant::now() + Duration::from_secs(CANCEL_GRACE_SECONDS as u64), JobState::Cancelled, JOB_CANCEL_REQUESTED_REASON);
        Ok(())
    }

    /// Ends every owned job under one shared deadline, concurrently (spec 12.4). Graceful request
    /// now, forced at `kill_at`. Returns the jobs that have still not ended at `give_up`.
    pub fn cancel_all(&self, kill_at: Instant, give_up: Instant, reason: &str) -> Vec<String> {
        let jobs: Vec<Arc<Job>> = self.jobs.lock().expect("jobs lock").values().cloned().collect();
        for job in &jobs {
            request_end(job, kill_at, JobState::Cancelled, reason);
        }
        let mut still = Vec::new();
        for job in &jobs {
            let mut shared = job.shared.lock().expect("job lock");
            while shared.active {
                let now = Instant::now();
                if now >= give_up {
                    still.push(job.id.clone());
                    break;
                }
                shared = job.changed.wait_timeout(shared, give_up - now).expect("job lock").0;
            }
        }
        still
    }

    /// Bounded cleanup: forgets finished jobs past the retention window and frees their quota.
    pub fn sweep(&self, now: i64) {
        let mut jobs = self.jobs.lock().expect("jobs lock");
        let expired: Vec<String> = jobs
            .values()
            .filter(|j| {
                let shared = j.shared.lock().expect("job lock");
                !shared.active && shared.record.finished_at.is_some_and(|t| t + ARTIFACT_RETENTION_SECONDS <= now)
            })
            .map(|j| j.id.clone())
            .collect();
        for id in expired {
            if let Some(job) = jobs.remove(&id) {
                let _ = std::fs::remove_dir_all(&job.dir);
            }
        }
    }

    /// Live output for the Activity window: running jobs' last bytes.
    pub fn activity_outputs(&self) -> Vec<(String, String)> {
        let jobs = self.jobs.lock().expect("jobs lock");
        let mut out: Vec<(String, String)> = jobs
            .values()
            .filter_map(|job| {
                let shared = job.shared.lock().expect("job lock");
                shared.active.then(|| {
                    let bytes: Vec<u8> = shared.tail.iter().copied().collect();
                    (job.label.clone(), String::from_utf8_lossy(&bytes).into_owned())
                })
            })
            .collect();
        out.sort();
        out
    }
}

fn pty_size(rows: i32, columns: i32) -> Result<(u16, u16), CallError> {
    if !(1..=1000).contains(&rows) || !(1..=1000).contains(&columns) {
        return Err(invalid("A terminal is 1 to 1000 rows and columns."));
    }
    Ok((rows as u16, columns as u16))
}

/// The bound on what a spawn carries (spec 5.3), measured as encoded for the wire.
fn check_spawn_size(params: &StartParams) -> Result<(), CallError> {
    let encoded = serde_json::to_vec(&(&params.executable, &params.args, &params.env)).map_err(|e| invalid(e.to_string()))?;
    if encoded.len() as i64 > PROCESS_SPAWN_ARGS_BYTES {
        return Err(CallError::new(codes::REQUEST_TOO_LARGE, format!("argv and environment additions exceed {PROCESS_SPAWN_ARGS_BYTES} encoded bytes.")));
    }
    let has_nul = |text: &str| text.contains('\0');
    if has_nul(&params.executable) || params.args.iter().any(|a| has_nul(a)) {
        return Err(invalid("Arguments cannot contain NUL."));
    }
    if let Some(env) = &params.env {
        for (key, value) in env {
            if key.is_empty() || key.contains('=') || has_nul(key) || has_nul(value) {
                return Err(invalid(format!("Invalid environment variable {key:?}.")));
            }
        }
    }
    Ok(())
}

fn chunk(log: &OutputLog, offset: u64, max: usize) -> Result<StreamChunk, CallError> {
    let (start, bytes) = log.read(offset, max).map_err(|e| CallError::new(codes::RESULT_EXPIRED, format!("Retained output is unavailable: {e}")))?;
    Ok(StreamChunk {
        data_b64: STANDARD.encode(&bytes),
        offset: start as i64,
        next_offset: (start + bytes.len() as u64) as i64,
        earliest_offset: log.earliest() as i64,
        truncated: log.truncated(),
    })
}

fn spawn_reader(job: Arc<Job>, mut source: Box<dyn Read + Send>, is_stdout: bool) {
    let thread_job = job.clone();
    let body = move || {
        let job = thread_job;
        let mut buffer = vec![0u8; PROCESS_CHUNK_BYTES as usize];
        loop {
            let read = match source.read(&mut buffer) {
                Ok(0) => break,
                Ok(n) => n,
                Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
                // A terminal's master reports EIO when the child side closes.
                Err(_) => break,
            };
            let mut shared = job.shared.lock().expect("job lock");
            let shared = &mut *shared;
            if is_stdout {
                shared.stdout.append(&buffer[..read]);
            } else {
                shared.stderr.append(&buffer[..read]);
            }
            let limit = shared.record.output_limit;
            enforce_limit(&mut shared.stdout, &mut shared.stderr, limit);
            shared.tail.extend(&buffer[..read]);
            let excess = shared.tail.len().saturating_sub(ACTIVITY_OUTPUT_BYTES as usize);
            shared.tail.drain(..excess);
        }
        job.shared.lock().expect("job lock").readers_open -= 1;
        job.changed.notify_all();
    };
    if std::thread::Builder::new().name("job-output".into()).spawn(body).is_err() {
        job.shared.lock().expect("job lock").readers_open -= 1;
        job.changed.notify_all();
    }
}

fn write_stdin(mut sink: Box<dyn Write + Send>, receiver: std::sync::mpsc::Receiver<Vec<u8>>) {
    while let Ok(data) = receiver.recv() {
        if sink.write_all(&data).and_then(|()| sink.flush()).is_err() {
            return;
        }
    }
}

fn request_end(job: &Job, kill_at: Instant, state: JobState, reason: &str) {
    let mut shared = job.shared.lock().expect("job lock");
    if !shared.active {
        return;
    }
    match shared.ending.as_mut() {
        // The earliest forced time wins, so a later shared shutdown deadline still applies.
        Some(existing) => existing.0 = existing.0.min(kill_at),
        None => shared.ending = Some((kill_at, state, reason.to_string())),
    }
    job.changed.notify_all();
}

fn stop_failed_start(child: &mut dyn OwnedChild) -> bool {
    child.kill();
    let deadline = Instant::now() + KILL_GRACE;
    loop {
        match child.try_wait() {
            Ok(Some(_)) => return true,
            Ok(None) if Instant::now() < deadline => std::thread::sleep(POLL),
            _ => return false,
        }
    }
}

/// No thread could be started for a job that has spawned: it would run with no limit and hold a slot
/// for good, so it ends here. Without the child in hand its group is ended by its recorded identity.
fn unsupervised(job: &Job, child: Option<&mut Box<dyn OwnedChild>>, error: &std::io::Error) -> CallError {
    let mut shared = job.shared.lock().expect("job lock");
    match child {
        Some(child) => {
            child.kill();
            let _ = child.try_wait();
        }
        None => {
            if let Some(pid) = shared.record.pid {
                process::kill_orphan_group(pid, shared.record.pid_start);
            }
        }
    }
    shared.record.state = JobState::Failed;
    shared.record.reason = Some(format!("No thread could supervise this job: {error}"));
    shared.record.finished_at = Some(harness_companion_trust::now_unix());
    shared.active = false;
    update_record(&job.dir, &shared.record);
    CallError::new(codes::OVERLOAD, format!("No thread could supervise this job. The companion attempted to stop it: {error}")).executed()
}

fn supervise(job: Arc<Job>, mut child: Box<dyn OwnedChild>, runtime_deadline: Instant, events: EventSink) {
    if let Ok(shared) = job.shared.lock() {
        events(job_frame(&shared.record));
    }
    let mut asked = false;
    let mut killed_at: Option<Instant> = None;
    let exit = loop {
        match child.try_wait() {
            Ok(Some(exit)) => break Some(exit),
            Ok(None) => {}
            Err(_) => break None,
        }
        let now = Instant::now();
        if now >= runtime_deadline {
            request_end(&job, now + Duration::from_secs(CANCEL_GRACE_SECONDS as u64), JobState::TimedOut, "The job reached its runtime limit.");
        }
        let ending = job.shared.lock().expect("job lock").ending.as_ref().map(|(kill_at, _, _)| *kill_at);
        if let Some(kill_at) = ending {
            if !asked {
                asked = true;
                child.terminate();
                // On Windows closing a pseudo console is the graceful signal.
                #[cfg(windows)]
                {
                    job.pty.lock().expect("pty lock").take();
                }
            }
            if killed_at.is_none() && now >= kill_at {
                child.kill();
                killed_at = Some(now);
            }
            if killed_at.is_some_and(|at| now >= at + KILL_GRACE) {
                break None;
            }
        }
        let guard = job.shared.lock().expect("job lock");
        drop(job.changed.wait_timeout(guard, POLL).expect("job lock"));
    };
    // The tree is owned: whatever remains of a job that was asked to end goes with it.
    if job.shared.lock().expect("job lock").ending.is_some() {
        child.kill();
    }
    // The root process is gone. Its input is pointless, and output has a bounded time to drain.
    job.stdin.lock().expect("stdin lock").take();
    let drain_until = Instant::now() + DRAIN_GRACE;
    {
        let mut shared = job.shared.lock().expect("job lock");
        while shared.readers_open > 0 {
            let now = Instant::now();
            if now >= drain_until {
                break;
            }
            shared = job.changed.wait_timeout(shared, drain_until - now).expect("job lock").0;
        }
    }
    let frame = {
        let mut shared = job.shared.lock().expect("job lock");
        let ending = shared.ending.take();
        let record = &mut shared.record;
        record.finished_at = Some(harness_companion_trust::now_unix());
        match exit {
            Some(exit) => {
                record.exit_code = exit.code;
                record.signal = exit.signal;
                match ending {
                    Some((_, state, reason)) => {
                        record.state = state;
                        record.reason = Some(reason);
                    }
                    None => record.state = JobState::Exited,
                }
            }
            None => {
                record.state = JobState::Failed;
                record.reason = Some(format!("{}: the process did not end after a forced kill or could not be observed.", codes::TERMINATION_FAILED));
            }
        }
        update_record(&job.dir, record);
        let frame = job_frame(record);
        shared.active = false;
        if let Some(reservation) = job.reservation.lock().expect("reservation lock").as_mut() {
            reservation.shrink_to(shared.stdout.retained() + shared.stderr.retained());
        }
        frame
    };
    job.pty.lock().expect("pty lock").take();
    job.changed.notify_all();
    events(frame);
}

/// Available interpreters on this device (spec 15.2). Nothing is assumed to exist.
pub fn discover_shells() -> Vec<harness_companion_protocol::Shell> {
    let mut found = Vec::new();
    for (name, program) in shell_candidates() {
        if let Ok(path) = process::resolve_executable(program) {
            found.push(harness_companion_protocol::Shell { name: name.to_string(), path: path.display().to_string() });
        }
    }
    found
}

#[cfg(unix)]
fn shell_candidates() -> &'static [(&'static str, &'static str)] {
    &[("bash", "bash"), ("zsh", "zsh"), ("fish", "fish"), ("sh", "sh"), ("pwsh", "pwsh")]
}

#[cfg(windows)]
fn shell_candidates() -> &'static [(&'static str, &'static str)] {
    &[("pwsh", "pwsh.exe"), ("powershell", "powershell.exe"), ("cmd", "cmd.exe"), ("bash", "bash.exe")]
}

#[cfg(test)]
mod tests {
    use super::*;

    fn store(quota: u64) -> (PathBuf, Arc<ArtifactStore>) {
        let root = std::env::temp_dir().join(format!("harness-jobs-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&root).unwrap();
        let artifacts = ArtifactStore::open_with_quota(&root.join("artifacts"), quota).unwrap();
        (root, artifacts)
    }

    fn params(limit: i64) -> StartParams {
        let (executable, args) = if cfg!(windows) {
            ("cmd.exe", vec!["/D".into(), "/C".into(), "echo done".into()])
        } else {
            ("/bin/sh", vec!["-c".into(), "printf done".into()])
        };
        StartParams {
            executable: executable.into(),
            args,
            cwd: None,
            env: None,
            runtime_timeout_ms: 10_000,
            output_limit_bytes: limit,
            pty_rows: None,
            pty_columns: None,
        }
    }

    // A busy agent runs far more than quota / limit commands inside the 24-hour retention.
    #[test]
    fn finished_jobs_hold_only_what_they_retained_of_the_quota() {
        let limit = 1024 * 1024;
        let (root, artifacts) = store(2 * limit as u64);
        let manager = JobManager::open(&root.join("jobs"), artifacts.clone(), Arc::new(|_| {}), 0).unwrap();
        for _ in 0..8 {
            let (id, _) = manager.start(&params(limit), &CancelToken::default(), |_| Ok(())).unwrap();
            let job = manager.job(&id).unwrap();
            let deadline = Instant::now() + Duration::from_secs(10);
            while job.shared.lock().unwrap().active {
                assert!(Instant::now() < deadline, "the job did not finish");
                std::thread::sleep(Duration::from_millis(5));
            }
        }
        assert!(artifacts.used_bytes() < 1024, "eight finished jobs still hold {} bytes", artifacts.used_bytes());
        std::fs::remove_dir_all(&root).unwrap();
    }

    /// Stop Agent ran between a call's gate and its spawn: nothing starts, and nothing is left to end.
    #[cfg(unix)]
    #[test]
    fn a_cancelled_call_starts_no_job() {
        let (root, artifacts) = store(1 << 30);
        let manager = JobManager::open(&root.join("jobs"), artifacts, Arc::new(|_| {}), 0).unwrap();
        let marker = root.join("ran");
        let mut request = params(1024);
        request.args = vec!["-c".into(), format!("touch {}", marker.display())];
        let cancelled = CancelToken::default();
        cancelled.cancel();
        let error = manager.start(&request, &cancelled, |_| panic!("nothing spawned")).unwrap_err();
        assert_eq!(error.code, codes::CANCELLED);
        assert!(!error.body().may_have_executed);
        assert_eq!(manager.active_count(), 0);
        assert!(manager.cancel_all(Instant::now(), Instant::now(), "stop").is_empty());
        std::thread::sleep(Duration::from_millis(100));
        assert!(!marker.exists());
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn a_failed_job_receipt_after_spawn_reports_possible_execution() {
        let (root, artifacts) = store(1 << 30);
        let manager = JobManager::open(&root.join("jobs"), artifacts, Arc::new(|_| {}), 0).unwrap();
        let mut request = params(1024);
        request.cwd = Some(root.to_string_lossy().into_owned());
        let error = manager.start(&request, &CancelToken::default(), |_job| {
            Err(CallError::new(codes::STORAGE_LIMIT, "The receipt could not be written."))
        }).unwrap_err();
        assert_eq!(error.code, codes::STORAGE_LIMIT);
        assert!(error.body().may_have_executed);
        assert_eq!(manager.active_count(), 0);
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn a_restart_keeps_the_newest_jobs_and_removes_the_directories_of_the_rest() {
        let (root, artifacts) = store(1 << 30);
        let jobs = root.join("jobs");
        for index in 0..(MAX_RESTORED_JOBS as i64 + 5) {
            let id = uuid::Uuid::new_v4().to_string();
            let dir = jobs.join(&id);
            std::fs::create_dir_all(&dir).unwrap();
            let record = JobRecord {
                job_id: id, pid: None, pid_start: None, output_limit: 1024, started_at: index, state: JobState::Running,
                exit_code: None, signal: None, reason: None, finished_at: None,
            };
            write_record(&dir, &record).unwrap();
        }
        let manager = JobManager::open(&jobs, artifacts, Arc::new(|_| {}), 100).unwrap();
        let held = manager.jobs.lock().unwrap();
        assert_eq!(held.len(), MAX_RESTORED_JOBS);
        assert!(held.values().all(|job| {
            let shared = job.shared.lock().unwrap();
            shared.record.state == JobState::Unknown && shared.record.started_at >= 5
        }));
        assert_eq!(std::fs::read_dir(&jobs).unwrap().count(), MAX_RESTORED_JOBS);
        drop(held);
        std::fs::remove_dir_all(&root).unwrap();
    }
}
