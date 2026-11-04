//! Spawning and owning a process tree behind one small interface (spec 11.2, 15.2).
//! Unix: a process group led by the child. Windows: a job object that dies with its last handle.
use crate::failure::{CallError, codes};
use std::collections::BTreeMap;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

pub struct SpawnRequest<'a> {
    pub executable: &'a Path,
    pub args: &'a [String],
    pub cwd: &'a Path,
    pub env: &'a BTreeMap<String, String>,
    /// (rows, columns) for a terminal job.
    pub pty: Option<(u16, u16)>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct ExitInfo {
    pub code: Option<i32>,
    pub signal: Option<i32>,
}

/// An owned running process tree. Terminate and kill act on the whole tree.
pub trait OwnedChild: Send {
    /// Non-blocking. `Some` once the root process has exited; the handle then forgets its PID.
    fn try_wait(&mut self) -> std::io::Result<Option<ExitInfo>>;
    /// The graceful request.
    fn terminate(&mut self);
    /// The forced end of everything still in the tree.
    fn kill(&mut self);
    fn pid(&self) -> Option<u32>;
}

pub struct Spawned {
    pub child: Box<dyn OwnedChild>,
    pub stdout: Box<dyn Read + Send>,
    pub stderr: Option<Box<dyn Read + Send>>,
    pub stdin: Option<Box<dyn Write + Send>>,
    pub pty: Option<Box<dyn portable_pty::MasterPty + Send>>,
}

/// Resolves a bare name through PATH and checks an explicit path, so a missing program gets its own
/// diagnostic and never a substitute (spec 15.2).
pub fn resolve_executable(executable: &str) -> Result<PathBuf, CallError> {
    let path = Path::new(executable);
    let missing = || CallError::new(codes::EXECUTABLE_MISSING, format!("{executable} was not found on this device."));
    if path.components().count() > 1 || path.is_absolute() {
        if !path.is_absolute() {
            return Err(crate::failure::invalid("An executable path must be absolute or a bare name."));
        }
        return path.is_file().then(|| path.to_path_buf()).ok_or_else(missing);
    }
    let search = std::env::var_os("PATH").ok_or_else(missing)?;
    for dir in std::env::split_paths(&search) {
        for name in candidates(executable) {
            let candidate = dir.join(name);
            if is_runnable(&candidate) {
                return Ok(candidate);
            }
        }
    }
    Err(missing())
}

#[cfg(unix)]
fn candidates(name: &str) -> Vec<String> {
    vec![name.to_string()]
}

#[cfg(windows)]
fn candidates(name: &str) -> Vec<String> {
    let has_extension = Path::new(name).extension().is_some();
    let mut out = if has_extension { vec![name.to_string()] } else { Vec::new() };
    if !has_extension {
        let extensions = std::env::var("PATHEXT").unwrap_or_else(|_| ".COM;.EXE;.BAT;.CMD".into());
        out.extend(extensions.split(';').filter(|e| !e.is_empty()).map(|e| format!("{name}{e}")));
    }
    out
}

#[cfg(unix)]
fn is_runnable(path: &Path) -> bool {
    use std::os::unix::fs::PermissionsExt;
    std::fs::metadata(path).is_ok_and(|m| m.is_file() && m.permissions().mode() & 0o111 != 0)
}

#[cfg(windows)]
fn is_runnable(path: &Path) -> bool {
    path.is_file()
}

fn spawn_error(executable: &Path, error: &dyn std::fmt::Display) -> CallError {
    CallError::new(codes::EXECUTABLE_MISSING, format!("{} could not be started: {error}", executable.display()))
}

pub fn spawn(request: &SpawnRequest<'_>) -> Result<Spawned, CallError> {
    match request.pty {
        Some(size) => spawn_pty(request, size),
        None => platform::spawn_pipes(request),
    }
}

fn spawn_pty(request: &SpawnRequest<'_>, (rows, cols): (u16, u16)) -> Result<Spawned, CallError> {
    use portable_pty::{CommandBuilder, PtySize, native_pty_system};
    let size = PtySize { rows, cols, pixel_width: 0, pixel_height: 0 };
    let pair = native_pty_system().openpty(size).map_err(|e| CallError::new(codes::CAPABILITY_MISSING, format!("No terminal could be opened: {e}")))?;
    let mut command = CommandBuilder::new(request.executable);
    command.args(request.args);
    command.cwd(request.cwd);
    command.env("TERM", "xterm-256color");
    for (key, value) in request.env {
        command.env(key, value);
    }
    let child = pair.slave.spawn_command(command).map_err(|e| spawn_error(request.executable, &e))?;
    // The child holds the only slave handle from here on, so its exit ends the reader.
    drop(pair.slave);
    let reader = pair.master.try_clone_reader().map_err(|e| CallError::new(codes::CAPABILITY_MISSING, e.to_string()))?;
    let writer = pair.master.take_writer().map_err(|e| CallError::new(codes::CAPABILITY_MISSING, e.to_string()))?;
    // portable-pty opens the pseudo console with PSEUDOCONSOLE_INHERIT_CURSOR, so conhost asks where the cursor
    // is and sends nothing until it is told. There is no terminal here to answer, and the session starts at home.
    #[cfg(windows)]
    let writer = {
        let mut writer = writer;
        writer.write_all(b"\x1b[1;1R").map_err(|e| CallError::new(codes::CAPABILITY_MISSING, format!("The terminal could not be started: {e}")))?;
        writer
    };
    // That question is answered, so whoever reads the output must not see it and try to answer it too.
    #[cfg(windows)]
    let reader: Box<dyn Read + Send> = Box::new(WithoutCursorQuery::new(reader));
    Ok(Spawned { child: platform::adopt_pty_child(child)?, stdout: reader, stderr: None, stdin: Some(writer), pty: Some(pair.master) })
}

/// Passes a stream through without its first cursor-position query, which conhost sends before anything else
/// of its own. A later one is the program's, and stays. Bytes that may start the query wait for the next read.
#[cfg(any(windows, test))]
struct WithoutCursorQuery<R> {
    inner: R,
    /// Read but not yet handed on.
    pending: Vec<u8>,
    /// The next byte of `pending` to hand on.
    offset: usize,
    removed: bool,
}

#[cfg(any(windows, test))]
impl<R: Read> WithoutCursorQuery<R> {
    const QUERY: &'static [u8] = b"\x1b[6n";

    fn new(inner: R) -> Self {
        Self { inner, pending: Vec::new(), offset: 0, removed: false }
    }

    /// How many leading bytes of `pending` are safe to hand on while the query has not been seen.
    fn settled(&self) -> usize {
        let held = (1..Self::QUERY.len()).rev().find(|&n| self.pending.ends_with(&Self::QUERY[..n])).unwrap_or(0);
        self.pending.len() - held
    }
}

#[cfg(any(windows, test))]
impl<R: Read> Read for WithoutCursorQuery<R> {
    fn read(&mut self, out: &mut [u8]) -> std::io::Result<usize> {
        loop {
            let ready = if self.removed { self.pending.len() } else { self.settled() };
            if self.offset < ready {
                let count = out.len().min(ready - self.offset);
                out[..count].copy_from_slice(&self.pending[self.offset..self.offset + count]);
                self.offset += count;
                if self.offset == self.pending.len() {
                    self.pending.clear();
                    self.offset = 0;
                }
                return Ok(count);
            }
            let mut chunk = [0u8; 4096];
            let read = self.inner.read(&mut chunk)?;
            if read == 0 {
                // The stream ended on bytes that only looked like the start of the query.
                self.removed = true;
                if self.offset == self.pending.len() {
                    return Ok(0);
                }
                continue;
            }
            self.pending.drain(..self.offset);
            self.offset = 0;
            self.pending.extend_from_slice(&chunk[..read]);
            if !self.removed
                && let Some(at) = self.pending.windows(Self::QUERY.len()).position(|w| w == Self::QUERY)
            {
                self.pending.drain(at..at + Self::QUERY.len());
                self.removed = true;
            }
        }
    }
}

#[cfg(test)]
mod cursor_query_tests {
    use super::WithoutCursorQuery;
    use std::io::Read;

    /// Hands out exactly these chunks, as a pipe would.
    struct Chunks(std::collections::VecDeque<Vec<u8>>);

    impl Read for Chunks {
        fn read(&mut self, out: &mut [u8]) -> std::io::Result<usize> {
            let Some(mut chunk) = self.0.pop_front() else { return Ok(0) };
            let count = out.len().min(chunk.len());
            out[..count].copy_from_slice(&chunk[..count]);
            let rest = chunk.split_off(count);
            if !rest.is_empty() {
                self.0.push_front(rest);
            }
            Ok(count)
        }
    }

    fn filtered(chunks: &[&[u8]]) -> Vec<u8> {
        let mut output = Vec::new();
        WithoutCursorQuery::new(Chunks(chunks.iter().map(|c| c.to_vec()).collect())).read_to_end(&mut output).unwrap();
        output
    }

    #[test]
    fn only_the_first_query_goes_wherever_the_reads_split_it() {
        assert_eq!(filtered(&[b"\x1b[6n\x1b[?9001hhello"]), b"\x1b[?9001hhello");
        assert_eq!(filtered(&[b"\x1b", b"[", b"6", b"n", b"hello"]), b"hello");
        assert_eq!(filtered(&[b"ab\x1b[", b"6nhello"]), b"abhello");
        assert_eq!(filtered(&[b"\x1b[6n", b"a", b"\x1b[6n"]), b"a\x1b[6n", "a later one is the program's");
    }

    #[test]
    fn what_only_looks_like_the_query_is_kept() {
        assert_eq!(filtered(&[b"a\x1b[", b"7mb"]), b"a\x1b[7mb");
        assert_eq!(filtered(&[b"end\x1b["]), b"end\x1b[", "a stream ending on a partial match keeps it");
        assert_eq!(filtered(&[b""]), b"");
    }
}

/// Identity of a process that survives PID reuse, for reconciling after a restart.
#[cfg(target_os = "linux")]
pub fn process_start_time(pid: u32) -> Option<u64> {
    let text = std::fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
    // The command field can contain spaces and parentheses; fields resume after the last ')'.
    let after = &text[text.rfind(')')? + 2..];
    after.split_whitespace().nth(19)?.parse().ok()
}

#[cfg(not(target_os = "linux"))]
pub fn process_start_time(_pid: u32) -> Option<u64> {
    None
}

/// Ends the group of a job that survived a companion crash, only if the leader's identity still
/// matches what was recorded. A recycled PID has a different start time.
#[cfg(unix)]
pub fn kill_orphan_group(pid: u32, recorded_start: Option<u64>) {
    if recorded_start.is_some() && process_start_time(pid) == recorded_start {
        // SAFETY: killpg has no memory preconditions; identity was checked just above.
        unsafe { libc::killpg(pid as i32, libc::SIGKILL) };
    }
}

#[cfg(windows)]
pub fn kill_orphan_group(_pid: u32, _recorded_start: Option<u64>) {
    // A job object with KILL_ON_JOB_CLOSE ended with the crashed companion's handle.
}

#[cfg(unix)]
mod platform {
    use super::*;
    use std::os::unix::process::{CommandExt, ExitStatusExt};
    use std::process::{Child, Command, Stdio};

    pub fn spawn_pipes(request: &SpawnRequest<'_>) -> Result<Spawned, CallError> {
        let mut command = Command::new(request.executable);
        command
            .args(request.args)
            .current_dir(request.cwd)
            .envs(request.env)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .process_group(0);
        let mut child = command.spawn().map_err(|e| spawn_error(request.executable, &e))?;
        let stdout = child.stdout.take().ok_or_else(|| spawn_error(request.executable, &"no stdout pipe"))?;
        let stderr = child.stderr.take().ok_or_else(|| spawn_error(request.executable, &"no stderr pipe"))?;
        let stdin = child.stdin.take().ok_or_else(|| spawn_error(request.executable, &"no stdin pipe"))?;
        let pid = child.id();
        Ok(Spawned {
            child: Box::new(PipeChild { child, group: Some(pid), ending: false }),
            stdout: Box::new(stdout),
            stderr: Some(Box::new(stderr)),
            stdin: Some(Box::new(stdin)),
            pty: None,
        })
    }

    pub fn adopt_pty_child(child: Box<dyn portable_pty::Child + Send + Sync>) -> Result<Box<dyn OwnedChild>, CallError> {
        // portable-pty starts the child in its own session, so its PID names the group.
        let group = child.process_id();
        Ok(Box::new(PtyChild { child, group, ending: false }))
    }

    fn signal_group(group: Option<u32>, signal: i32) {
        if let Some(group) = group {
            // SAFETY: killpg has no memory preconditions. `group` is cleared before the leader is reaped,
            // so it cannot name a recycled process group while the leader's zombie still holds the PID.
            unsafe { libc::killpg(group as i32, signal) };
        }
    }

    /// True when `pid` has exited, without reaping it, so its group ID stays reserved for one last kill.
    fn exited_unreaped(pid: u32) -> bool {
        // SAFETY: `info` is a valid out pointer; WNOWAIT leaves the child waitable.
        unsafe {
            let mut info: libc::siginfo_t = std::mem::zeroed();
            let status = libc::waitid(libc::P_PID, pid, &mut info, libc::WEXITED | libc::WNOHANG | libc::WNOWAIT);
            status == 0 && info.si_pid() != 0
        }
    }

    struct PipeChild {
        child: Child,
        group: Option<u32>,
        ending: bool,
    }

    impl OwnedChild for PipeChild {
        fn try_wait(&mut self) -> std::io::Result<Option<ExitInfo>> {
            let Some(group) = self.group else { return Ok(Some(ExitInfo::default())) };
            if !exited_unreaped(group) {
                return Ok(None);
            }
            // A job asked to end takes the rest of its group with it, while the leader's unreaped
            // zombie still reserves the group ID.
            if self.ending {
                signal_group(self.group, libc::SIGKILL);
            }
            self.group = None;
            let status = self.child.wait()?;
            Ok(Some(ExitInfo { code: status.code(), signal: status.signal() }))
        }
        fn terminate(&mut self) {
            self.ending = true;
            signal_group(self.group, libc::SIGTERM);
        }
        fn kill(&mut self) {
            self.ending = true;
            signal_group(self.group, libc::SIGKILL);
        }
        fn pid(&self) -> Option<u32> {
            self.group
        }
    }

    struct PtyChild {
        child: Box<dyn portable_pty::Child + Send + Sync>,
        group: Option<u32>,
        ending: bool,
    }

    impl OwnedChild for PtyChild {
        fn try_wait(&mut self) -> std::io::Result<Option<ExitInfo>> {
            if let Some(group) = self.group {
                if !exited_unreaped(group) {
                    return Ok(None);
                }
                if self.ending {
                    signal_group(self.group, libc::SIGKILL);
                }
            }
            self.group = None;
            Ok(self.child.try_wait()?.map(|status| ExitInfo { code: Some(status.exit_code() as i32), signal: status.signal().and_then(signal_number) }))
        }
        fn terminate(&mut self) {
            self.ending = true;
            signal_group(self.group, libc::SIGTERM);
        }
        fn kill(&mut self) {
            self.ending = true;
            signal_group(self.group, libc::SIGKILL);
        }
        fn pid(&self) -> Option<u32> {
            self.group
        }
    }

    fn signal_number(name: &str) -> Option<i32> {
        match name {
            "Hangup" => Some(libc::SIGHUP),
            "Interrupt" => Some(libc::SIGINT),
            "Quit" => Some(libc::SIGQUIT),
            "Killed" => Some(libc::SIGKILL),
            "Terminated" => Some(libc::SIGTERM),
            "Segmentation fault" => Some(libc::SIGSEGV),
            "Aborted" => Some(libc::SIGABRT),
            _ => None,
        }
    }
}

#[cfg(windows)]
mod platform {
    use super::*;
    use std::os::windows::io::AsRawHandle;
    use std::os::windows::process::CommandExt;
    use std::process::{Child, Command, Stdio};
    use std::sync::Mutex;
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Console::{AttachConsole, CTRL_BREAK_EVENT, FreeConsole, GenerateConsoleCtrlEvent, SetConsoleCtrlHandler};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, TH32CS_SNAPTHREAD, THREADENTRY32, Thread32First, Thread32Next};
    use windows_sys::Win32::System::JobObjects::{
        AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JobObjectExtendedLimitInformation,
        SetInformationJobObject, TerminateJobObject,
    };
    use windows_sys::Win32::System::Threading::{CREATE_NEW_PROCESS_GROUP, CREATE_NO_WINDOW, CREATE_SUSPENDED, OpenThread, ResumeThread, THREAD_SUSPEND_RESUME};

    /// One console attachment at a time: the attachment is per-process state.
    static CONSOLE: Mutex<()> = Mutex::new(());

    struct Job(HANDLE);
    // SAFETY: a job handle may be used from any thread; this type only closes and signals it.
    unsafe impl Send for Job {}
    impl Drop for Job {
        fn drop(&mut self) {
            // SAFETY: the handle came from CreateJobObjectW and is closed once.
            unsafe { CloseHandle(self.0) };
        }
    }

    fn new_job() -> Result<Job, CallError> {
        // SAFETY: null attributes and name are permitted.
        let handle = unsafe { CreateJobObjectW(std::ptr::null(), std::ptr::null()) };
        if handle.is_null() {
            return Err(CallError::new(codes::CAPABILITY_MISSING, format!("No job object could be created: {}", std::io::Error::last_os_error())));
        }
        let job = Job(handle);
        // SAFETY: the structure is plain data for which zero is valid.
        let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { std::mem::zeroed() };
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        // SAFETY: `limits` is valid for its stated size for the duration of the call.
        let set = unsafe {
            SetInformationJobObject(handle, JobObjectExtendedLimitInformation, (&raw const limits).cast(), std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32)
        };
        if set == 0 {
            return Err(CallError::new(codes::CAPABILITY_MISSING, format!("The job object could not be configured: {}", std::io::Error::last_os_error())));
        }
        Ok(job)
    }

    fn assign(job: &Job, process: HANDLE) -> Result<(), CallError> {
        // SAFETY: both handles are valid for the duration of the call.
        if unsafe { AssignProcessToJobObject(job.0, process) } == 0 {
            return Err(CallError::new(codes::CAPABILITY_MISSING, format!("The process could not join its job object: {}", std::io::Error::last_os_error())));
        }
        Ok(())
    }

    fn resume_threads(pid: u32) -> Result<(), CallError> {
        // SAFETY: the snapshot handle is checked and closed; THREADENTRY32 is plain data.
        unsafe {
            let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            if snapshot == INVALID_HANDLE_VALUE {
                return Err(CallError::new(codes::CAPABILITY_MISSING, format!("Thread snapshot failed: {}", std::io::Error::last_os_error())));
            }
            let mut entry: THREADENTRY32 = std::mem::zeroed();
            entry.dwSize = std::mem::size_of::<THREADENTRY32>() as u32;
            let mut more = Thread32First(snapshot, &mut entry) != 0;
            while more {
                if entry.th32OwnerProcessID == pid {
                    let thread = OpenThread(THREAD_SUSPEND_RESUME, 0, entry.th32ThreadID);
                    if !thread.is_null() {
                        ResumeThread(thread);
                        CloseHandle(thread);
                    }
                }
                more = Thread32Next(snapshot, &mut entry) != 0;
            }
            CloseHandle(snapshot);
        }
        Ok(())
    }

    pub fn spawn_pipes(request: &SpawnRequest<'_>) -> Result<Spawned, CallError> {
        let job = new_job()?;
        let mut command = Command::new(request.executable);
        command
            .args(request.args)
            .current_dir(request.cwd)
            .envs(request.env)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .creation_flags(CREATE_SUSPENDED | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW);
        let mut child = command.spawn().map_err(|e| spawn_error(request.executable, &e))?;
        // Suspended until it is in the job, so no grandchild can escape ownership.
        if let Err(error) = assign(&job, child.as_raw_handle() as HANDLE) {
            let _ = child.kill();
            let _ = child.wait();
            return Err(error);
        }
        resume_threads(child.id())?;
        let stdout = child.stdout.take().ok_or_else(|| spawn_error(request.executable, &"no stdout pipe"))?;
        let stderr = child.stderr.take().ok_or_else(|| spawn_error(request.executable, &"no stderr pipe"))?;
        let stdin = child.stdin.take().ok_or_else(|| spawn_error(request.executable, &"no stdin pipe"))?;
        Ok(Spawned {
            child: Box::new(PipeChild { child, job, exited: false }),
            stdout: Box::new(stdout),
            stderr: Some(Box::new(stderr)),
            stdin: Some(Box::new(stdin)),
            pty: None,
        })
    }

    pub fn adopt_pty_child(mut child: Box<dyn portable_pty::Child + Send + Sync>) -> Result<Box<dyn OwnedChild>, CallError> {
        // A child outside its job could not be ended as a tree, so it does not run at all. ConPTY spawns
        // the child directly, so a brief window exists before it joins the job.
        let joined = new_job().and_then(|job| {
            // Always present in the pinned portable-pty; a version without it must not lose ownership quietly.
            let handle = child.as_raw_handle().ok_or_else(|| CallError::new(codes::CAPABILITY_MISSING, "The terminal gave no process handle to own."))?;
            assign(&job, handle as HANDLE).map(|()| job)
        });
        match joined {
            Ok(job) => Ok(Box::new(PtyChild { child, job, exited: false })),
            Err(error) => {
                let _ = child.kill();
                Err(error)
            }
        }
    }

    /// CTRL_BREAK needs a shared console; attach to the child's for just this signal.
    fn console_break(pid: u32) {
        let _guard = CONSOLE.lock().expect("console lock");
        // SAFETY: these calls take no pointers except the null handler, which disables our own handling
        // for the attachment; the handler is restored before the console is released.
        unsafe {
            FreeConsole();
            if AttachConsole(pid) != 0 {
                SetConsoleCtrlHandler(None, 1);
                GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, pid);
                FreeConsole();
                SetConsoleCtrlHandler(None, 0);
            }
        }
    }

    struct PipeChild {
        child: Child,
        job: Job,
        exited: bool,
    }

    impl OwnedChild for PipeChild {
        fn try_wait(&mut self) -> std::io::Result<Option<ExitInfo>> {
            let status = self.child.try_wait()?;
            if status.is_some() {
                self.exited = true;
            }
            Ok(status.map(|s| ExitInfo { code: s.code(), signal: None }))
        }
        fn terminate(&mut self) {
            if !self.exited {
                console_break(self.child.id());
            }
        }
        fn kill(&mut self) {
            // SAFETY: the job handle is valid until this value drops.
            unsafe { TerminateJobObject(self.job.0, 1) };
        }
        fn pid(&self) -> Option<u32> {
            (!self.exited).then(|| self.child.id())
        }
    }

    struct PtyChild {
        child: Box<dyn portable_pty::Child + Send + Sync>,
        job: Job,
        exited: bool,
    }

    impl OwnedChild for PtyChild {
        fn try_wait(&mut self) -> std::io::Result<Option<ExitInfo>> {
            let status = self.child.try_wait()?;
            if status.is_some() {
                self.exited = true;
            }
            Ok(status.map(|s| ExitInfo { code: Some(s.exit_code() as i32), signal: None }))
        }
        fn terminate(&mut self) {
            // The manager closes the pseudo console, which sends its processes CTRL_CLOSE.
        }
        fn kill(&mut self) {
            // SAFETY: the job handle is valid until this value drops.
            unsafe { TerminateJobObject(self.job.0, 1) };
        }
        fn pid(&self) -> Option<u32> {
            if self.exited { None } else { self.child.process_id() }
        }
    }
}

#[cfg(all(test, windows))]
mod windows_tests {
    use super::*;
    use std::time::{Duration, Instant};

    fn request<'a>(executable: &'a Path, args: &'a [String], env: &'a BTreeMap<String, String>, cwd: &'a Path, pty: Option<(u16, u16)>) -> SpawnRequest<'a> {
        SpawnRequest { executable, args, cwd, env, pty }
    }

    fn cmd() -> PathBuf {
        resolve_executable("cmd").unwrap()
    }

    /// Reads on a thread, because a pseudo console's reader blocks until its console closes.
    fn collect(mut reader: Box<dyn Read + Send>) -> std::sync::mpsc::Receiver<Vec<u8>> {
        let (sender, receiver) = std::sync::mpsc::channel();
        std::thread::spawn(move || {
            let mut buffer = [0u8; 4096];
            while let Ok(read) = reader.read(&mut buffer) {
                if read == 0 || sender.send(buffer[..read].to_vec()).is_err() {
                    break;
                }
            }
        });
        receiver
    }

    fn wait_for(receiver: &std::sync::mpsc::Receiver<Vec<u8>>, seen: &mut Vec<u8>, wanted: &str, limit: Duration) -> bool {
        let until = Instant::now() + limit;
        while Instant::now() < until {
            if let Ok(bytes) = receiver.recv_timeout(Duration::from_millis(100)) {
                seen.extend(bytes);
            }
            if String::from_utf8_lossy(seen).contains(wanted) {
                return true;
            }
        }
        false
    }

    /// Without an answer to its cursor query, conhost sent nothing at all for the session's whole life.
    #[test]
    fn a_terminal_job_shows_output_while_it_runs() {
        let env = BTreeMap::new();
        let executable = cmd();
        let args = vec!["/q".to_string()];
        let cwd = std::env::temp_dir();
        let mut spawned = spawn(&request(&executable, &args, &env, &cwd, Some((30, 100)))).unwrap();
        let receiver = collect(spawned.stdout);
        let mut stdin = spawned.stdin.take().unwrap();
        stdin.write_all(b"echo conpty-%NUMBER_OF_PROCESSORS%-alive\r").unwrap();
        stdin.flush().unwrap();
        let mut seen = Vec::new();
        let expected = format!("conpty-{}-alive", std::env::var("NUMBER_OF_PROCESSORS").unwrap());
        let arrived = wait_for(&receiver, &mut seen, &expected, Duration::from_secs(20));
        assert!(spawned.child.try_wait().unwrap().is_none(), "still running");
        spawned.child.kill();
        assert!(arrived, "no output while it ran: {:?}", String::from_utf8_lossy(&seen));
    }

    #[test]
    fn a_resize_reaches_a_child_of_the_terminal() {
        let env = BTreeMap::new();
        let executable = cmd();
        let args = vec!["/q".to_string()];
        let cwd = std::env::temp_dir();
        let mut spawned = spawn(&request(&executable, &args, &env, &cwd, Some((30, 100)))).unwrap();
        let receiver = collect(spawned.stdout);
        let mut stdin = spawned.stdin.take().unwrap();
        spawned.pty.as_ref().unwrap().resize(portable_pty::PtySize { rows: 19, cols: 77, pixel_width: 0, pixel_height: 0 }).unwrap();
        stdin.write_all(b"powershell -NoProfile -Command \"'size-' + $Host.UI.RawUI.WindowSize.Width + '-' + $Host.UI.RawUI.WindowSize.Height\"\r").unwrap();
        stdin.flush().unwrap();
        let mut seen = Vec::new();
        let arrived = wait_for(&receiver, &mut seen, "size-77-19", Duration::from_secs(40));
        spawned.child.kill();
        assert!(arrived, "{:?}", String::from_utf8_lossy(&seen));
    }

    fn process_exists(pid: u32) -> bool {
        let output = std::process::Command::new("tasklist").args(["/FI", &format!("PID eq {pid}"), "/NH"]).output().unwrap();
        String::from_utf8_lossy(&output.stdout).contains(&pid.to_string())
    }

    /// The tree goes with the job, including what a child started and left running.
    #[test]
    fn kill_ends_a_process_tree_with_its_grandchildren() {
        for pty in [None, Some((30, 100))] {
            let env = BTreeMap::new();
            let executable = cmd();
            let args = vec!["/c".to_string(), "ping -n 120 127.0.0.1 >NUL".to_string()];
            let cwd = std::env::temp_dir();
            let mut spawned = spawn(&request(&executable, &args, &env, &cwd, pty)).unwrap();
            let root = spawned.child.pid().unwrap();
            let until = Instant::now() + Duration::from_secs(20);
            let child = loop {
                let list = std::process::Command::new("powershell").args(["-NoProfile", "-Command", &format!("(Get-CimInstance Win32_Process -Filter 'ParentProcessId={root}' | Where-Object Name -eq 'PING.EXE').ProcessId")]).output().unwrap();
                if let Ok(pid) = String::from_utf8_lossy(&list.stdout).trim().parse::<u32>() {
                    break pid;
                }
                assert!(Instant::now() < until, "the grandchild never appeared (pty {pty:?})");
            };
            spawned.child.kill();
            let until = Instant::now() + Duration::from_secs(10);
            while process_exists(child) && Instant::now() < until {
                std::thread::sleep(Duration::from_millis(100));
            }
            assert!(!process_exists(child), "the grandchild outlived its job (pty {pty:?})");
        }
    }
}
