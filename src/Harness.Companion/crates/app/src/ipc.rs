//! One instance per user across graphical sessions, and "a second start opens Harness", through a
//! local endpoint that is not a network server (spec 12.2): an owner-only Unix socket, or a named
//! pipe that rejects remote clients. The lock file decides; the endpoint only carries one short verb.
use crate::paths::{Paths, ensure_private_dir};
use std::io::{Read, Write};
use std::sync::Arc;

const MAX_MESSAGE: usize = 1024;
/// The desktop's proof of a click is a short word. One longer, or with anything else in it, is not one.
const MAX_TOKEN: usize = 512;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Verb {
    /// Shows Harness, at a conversation if one is named.
    Open { conversation: Option<String>, token: Option<String> },
    /// A setup binary repairing this install, or an updater handing off.
    Exit,
}

/// A token as this endpoint and an environment variable can carry it, or none.
pub fn clean_token(token: Option<String>) -> Option<String> {
    token.filter(|token| !token.is_empty() && token != "-" && token.len() <= MAX_TOKEN && token.bytes().all(|b| b.is_ascii_graphic()))
}

/// The request, in words parted by one space. An absent word is a dash.
fn request(verb: Verb, session: &str) -> String {
    match verb {
        Verb::Open { conversation, token } => format!("open {session} {} {}\n", conversation.as_deref().unwrap_or("-"), clean_token(token).as_deref().unwrap_or("-")),
        Verb::Exit => format!("exit {session}\n"),
    }
}

/// Holding this means this process is the user's one instance.
pub struct InstanceGuard {
    _lock: std::fs::File,
}

/// Tries to become the instance. `Ok(None)`: another process holds it.
pub fn try_acquire(paths: &Paths) -> std::io::Result<Option<InstanceGuard>> {
    ensure_private_dir(&paths.data).map_err(|e| std::io::Error::other(e.to_string()))?;
    let file = std::fs::OpenOptions::new().create(true).truncate(false).read(true).write(true).open(paths.instance_lock())?;
    match file.try_lock() {
        Ok(()) => Ok(Some(InstanceGuard { _lock: file })),
        Err(std::fs::TryLockError::WouldBlock) => Ok(None),
        Err(std::fs::TryLockError::Error(e)) => Err(e),
    }
}

/// True while some process holds the instance. Used by a launcher waiting out a handoff.
pub fn instance_running(paths: &Paths) -> bool {
    matches!(try_acquire(paths), Ok(None))
}

/// The reply a running instance gave.
#[derive(Debug, PartialEq, Eq)]
pub enum Reply {
    Done,
    /// The instance runs in another graphical session; nothing was shown here.
    OtherSession,
}

/// What the instance does with a request. It returns quickly, and says whether the instance took it: one that is ending does not,
/// and gives no answer.
pub type Handler = Arc<dyn Fn(Verb) -> bool + Send + Sync>;

/// Starts the endpoint on its own thread.
pub fn serve(paths: &Paths, handler: Handler) -> std::io::Result<()> {
    platform::serve(paths, handler)
}

pub fn send(paths: &Paths, verb: Verb) -> std::io::Result<Reply> {
    let mut stream = platform::connect(paths)?;
    stream.write_all(request(verb, &crate::platform::session_id()).as_bytes())?;
    stream.flush()?;
    let mut reply = String::new();
    let mut limited = stream.take(MAX_MESSAGE as u64);
    limited.read_to_string(&mut reply)?;
    // An instance that is ending closes without an answer, and nothing was done.
    if reply.trim().is_empty() {
        return Err(std::io::ErrorKind::UnexpectedEof.into());
    }
    Ok(if reply.trim() == "other-session" { Reply::OtherSession } else { Reply::Done })
}

fn answer(request: &[u8], handler: &Handler) -> &'static str {
    let text = String::from_utf8_lossy(request);
    let mut words = text.trim_end_matches('\n').split(' ');
    let (verb, session) = (words.next().unwrap_or_default(), words.next().unwrap_or_default());
    let mut word = || words.next().filter(|word| *word != "-").map(str::to_owned);
    let verb = match verb {
        "exit" => Verb::Exit,
        "open" if session != crate::platform::session_id() => return "other-session",
        "open" => Verb::Open { conversation: word().filter(|id| harness_companion_chat::is_conversation(id)), token: clean_token(word()) },
        _ => return "refused",
    };
    if handler(verb) { "done" } else { "" }
}

#[cfg(unix)]
mod platform {
    use super::*;
    use std::os::unix::fs::MetadataExt;
    use std::os::unix::net::{UnixListener, UnixStream};
    use std::time::Duration;

    const IO_TIMEOUT: Duration = Duration::from_secs(2);

    pub(super) fn socket_path(paths: &Paths) -> std::path::PathBuf {
        paths.runtime.join("instance.sock")
    }

    pub fn connect(paths: &Paths) -> std::io::Result<UnixStream> {
        let stream = UnixStream::connect(socket_path(paths))?;
        stream.set_read_timeout(Some(IO_TIMEOUT))?;
        stream.set_write_timeout(Some(IO_TIMEOUT))?;
        Ok(stream)
    }

    pub fn serve(paths: &Paths, handler: Handler) -> std::io::Result<()> {
        ensure_private_dir(&paths.runtime).map_err(|e| std::io::Error::other(e.to_string()))?;
        let path = socket_path(paths);
        // The instance lock is held, so any socket here is a stale one of ours.
        let _ = std::fs::remove_file(&path);
        let listener = UnixListener::bind(&path)?;
        std::thread::Builder::new().name("instance-ipc".into()).spawn(move || {
            // SAFETY: geteuid has no preconditions.
            let uid = unsafe { libc::geteuid() };
            for stream in listener.incoming().flatten() {
                let _ = stream.set_read_timeout(Some(IO_TIMEOUT));
                let _ = stream.set_write_timeout(Some(IO_TIMEOUT));
                // The directory is owner-only; the peer check holds even if it is ever not.
                if !peer_is(&stream, uid) {
                    continue;
                }
                handle(stream, &handler);
            }
        })?;
        // Sanity: the directory must be ours and private, or the guarantee above is false.
        let metadata = std::fs::metadata(&paths.runtime)?;
        if metadata.uid() != unsafe { libc::geteuid() } {
            return Err(std::io::Error::other("the runtime directory belongs to another user"));
        }
        Ok(())
    }

    fn peer_is(stream: &UnixStream, uid: u32) -> bool {
        use std::os::fd::AsRawFd;
        let mut credentials = libc::ucred { pid: 0, uid: u32::MAX, gid: 0 };
        let mut length = std::mem::size_of::<libc::ucred>() as libc::socklen_t;
        // SAFETY: the out pointers are valid and sized for SO_PEERCRED.
        let status = unsafe { libc::getsockopt(stream.as_raw_fd(), libc::SOL_SOCKET, libc::SO_PEERCRED, (&raw mut credentials).cast(), &mut length) };
        status == 0 && credentials.uid == uid
    }

    fn handle(mut stream: UnixStream, handler: &Handler) {
        let mut buffer = [0u8; MAX_MESSAGE];
        let mut used = 0;
        while used < buffer.len() {
            match stream.read(&mut buffer[used..]) {
                Ok(0) | Err(_) => break,
                Ok(n) => {
                    used += n;
                    if buffer[..used].contains(&b'\n') {
                        break;
                    }
                }
            }
        }
        let reply = answer(&buffer[..used], handler);
        let _ = stream.write_all(reply.as_bytes());
    }
}

#[cfg(windows)]
mod platform {
    use super::*;
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
    use std::time::Duration;
    use windows_sys::Win32::Foundation::{ERROR_BROKEN_PIPE, ERROR_FILE_NOT_FOUND, ERROR_IO_PENDING, ERROR_PIPE_BUSY, ERROR_PIPE_CONNECTED, ERROR_PIPE_NOT_CONNECTED, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0};
    use windows_sys::Win32::Security::Authorization::{ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1};
    use windows_sys::Win32::Security::SECURITY_ATTRIBUTES;
    use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_FIRST_PIPE_INSTANCE, FILE_FLAG_OVERLAPPED, FlushFileBuffers, PIPE_ACCESS_DUPLEX, ReadFile, WriteFile};
    use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
    use windows_sys::Win32::System::Pipes::{ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_READMODE_BYTE, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE, PIPE_WAIT};
    use windows_sys::Win32::System::Threading::{CreateEventW, INFINITE, WaitForSingleObject};

    /// Unix has socket timeouts; here the bound is on the operation itself.
    const IO_TIMEOUT: Duration = Duration::from_secs(2);
    /// Between attempts to create the endpoint again: a failure may pass, and with no endpoint a second
    /// launch cannot reach this instance.
    const RECREATE_WAIT: Duration = Duration::from_secs(5);

    /// Per user: derived from the user's own data path, in the machine-wide pipe namespace, so it
    /// is the same name from all of that user's sessions.
    fn pipe_name(paths: &Paths) -> String {
        let digest = harness_companion_trust::sha256_hex(paths.data.display().to_string().to_lowercase().as_bytes());
        format!(r"\\.\pipe\HarnessCompanion-{}", &digest[..32])
    }

    /// An overlapped client: a plain `File` read could block for good on a wedged instance.
    pub struct Client {
        file: std::fs::File,
    }

    impl Read for Client {
        fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
            let handle = self.file.as_raw_handle() as HANDLE;
            // SAFETY: `buffer` stays valid until `overlapped_io` has finished or cancelled the operation.
            overlapped_io(handle, |overlapped| unsafe { ReadFile(handle, buffer.as_mut_ptr(), buffer.len() as u32, std::ptr::null_mut(), overlapped) })
        }
    }

    impl Write for Client {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            let handle = self.file.as_raw_handle() as HANDLE;
            // SAFETY: as in `read`.
            overlapped_io(handle, |overlapped| unsafe { WriteFile(handle, bytes.as_ptr(), bytes.len() as u32, std::ptr::null_mut(), overlapped) })
        }
        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }

    pub fn connect(paths: &Paths) -> std::io::Result<Client> {
        use std::os::windows::fs::OpenOptionsExt;
        let deadline = std::time::Instant::now() + IO_TIMEOUT;
        loop {
            match std::fs::OpenOptions::new().read(true).write(true).custom_flags(FILE_FLAG_OVERLAPPED).open(pipe_name(paths)) {
                Ok(file) => return Ok(Client { file }),
                // One instance at a time, with a moment between them when the name does not exist.
                Err(error) if matches!(error.raw_os_error(), Some(code) if code == ERROR_FILE_NOT_FOUND as i32 || code == ERROR_PIPE_BUSY as i32) && std::time::Instant::now() < deadline => {
                    std::thread::sleep(Duration::from_millis(50));
                }
                Err(error) => return Err(error),
            }
        }
    }

    /// Runs one overlapped operation to completion within `IO_TIMEOUT`, and cancels it past that. On
    /// return the operation has ended, so its buffer is free.
    fn overlapped_io(handle: HANDLE, start: impl FnOnce(*mut OVERLAPPED) -> i32) -> std::io::Result<usize> {
        // SAFETY: null attributes and name are permitted; the event is owned just below.
        let event = unsafe { CreateEventW(std::ptr::null(), 1, 0, std::ptr::null()) };
        if event.is_null() {
            return Err(std::io::Error::last_os_error());
        }
        // SAFETY: a new handle owned here.
        let event = unsafe { OwnedHandle::from_raw_handle(event as _) };
        // SAFETY: OVERLAPPED is plain data for which zero is valid.
        let mut overlapped: OVERLAPPED = unsafe { std::mem::zeroed() };
        overlapped.hEvent = event.as_raw_handle() as HANDLE;
        // The peer closing, or a server disconnecting after its answer, is how this byte stream ends.
        let ended = |error: &std::io::Error| matches!(error.raw_os_error(), Some(code) if code == ERROR_BROKEN_PIPE as i32 || code == ERROR_PIPE_NOT_CONNECTED as i32);
        let started = start(&raw mut overlapped);
        if started == 0 {
            let error = std::io::Error::last_os_error();
            if ended(&error) {
                return Ok(0);
            }
            if error.raw_os_error() != Some(ERROR_IO_PENDING as i32) {
                return Err(error);
            }
        }
        let millis = IO_TIMEOUT.as_millis() as u32;
        // SAFETY: the event outlives the wait; the operation is cancelled and awaited before `overlapped` goes.
        unsafe {
            if WaitForSingleObject(overlapped.hEvent, millis) != WAIT_OBJECT_0 {
                CancelIoEx(handle, &raw const overlapped);
                let mut ignored = 0u32;
                GetOverlappedResult(handle, &raw const overlapped, &mut ignored, 1);
                return Err(std::io::ErrorKind::TimedOut.into());
            }
            let mut transferred = 0u32;
            if GetOverlappedResult(handle, &raw const overlapped, &mut transferred, 0) == 0 {
                let error = std::io::Error::last_os_error();
                return if ended(&error) { Ok(0) } else { Err(error) };
            }
            Ok(transferred as usize)
        }
    }

    /// Waits as long as it takes for a client, without an upper bound: there is nothing else to do.
    fn wait_for_client(pipe: HANDLE) -> bool {
        // SAFETY: as in `overlapped_io`; INFINITE means the operation has ended when the wait returns.
        unsafe {
            let event = CreateEventW(std::ptr::null(), 1, 0, std::ptr::null());
            if event.is_null() {
                return false;
            }
            let event = OwnedHandle::from_raw_handle(event as _);
            let mut overlapped: OVERLAPPED = std::mem::zeroed();
            overlapped.hEvent = event.as_raw_handle() as HANDLE;
            if ConnectNamedPipe(pipe, &raw mut overlapped) != 0 {
                return true;
            }
            match std::io::Error::last_os_error().raw_os_error() {
                Some(code) if code == ERROR_PIPE_CONNECTED as i32 => true,
                Some(code) if code == ERROR_IO_PENDING as i32 => {
                    WaitForSingleObject(overlapped.hEvent, INFINITE);
                    let mut ignored = 0u32;
                    GetOverlappedResult(pipe, &raw const overlapped, &mut ignored, 0) != 0
                }
                _ => false,
            }
        }
    }

    pub fn serve(paths: &Paths, handler: Handler) -> std::io::Result<()> {
        let name: Vec<u16> = std::ffi::OsStr::new(&pipe_name(paths)).encode_wide().chain(Some(0)).collect();
        let sddl: Vec<u16> = std::ffi::OsStr::new("D:P(A;;GA;;;OW)").encode_wide().chain(Some(0)).collect();
        let mut descriptor = std::ptr::null_mut();
        // SAFETY: `sddl` is NUL-terminated. The block lives for the life of the process, as the pipe does.
        if unsafe { ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.as_ptr(), SDDL_REVISION_1, &mut descriptor, std::ptr::null_mut()) } == 0 {
            return Err(std::io::Error::last_os_error());
        }
        let descriptor = descriptor as usize;
        // SAFETY: `name` is NUL-terminated and `attributes` outlives the call. The default security would let
        // any user read, enough to hold this one instance open, so the pipe names its owner alone, and the
        // first-instance flag fails on a name someone else took first. PIPE_REJECT_REMOTE_CLIENTS keeps it
        // off the network.
        let create = move |name: &[u16]| unsafe {
            let attributes = SECURITY_ATTRIBUTES { nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32, lpSecurityDescriptor: descriptor as *mut _, bInheritHandle: 0 };
            CreateNamedPipeW(name.as_ptr(), PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE | FILE_FLAG_OVERLAPPED, PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, MAX_MESSAGE as u32, MAX_MESSAGE as u32, 0, &attributes)
        };
        // Before returning: a launch right after this one must find the name, and a name that cannot be
        // taken is this caller's to report.
        let first = create(&name);
        if first == INVALID_HANDLE_VALUE {
            return Err(std::io::Error::last_os_error());
        }
        let first = first as usize;
        std::thread::Builder::new().name("instance-ipc".into()).spawn(move || {
            let mut next = Some(first as HANDLE);
            loop {
                let pipe = next.take().unwrap_or_else(|| create(&name));
                if pipe == INVALID_HANDLE_VALUE {
                    std::thread::sleep(RECREATE_WAIT);
                    continue;
                }
                // SAFETY: a new handle owned here, so every path closes it.
                let owned = unsafe { OwnedHandle::from_raw_handle(pipe as _) };
                if wait_for_client(pipe) {
                    let mut buffer = [0u8; MAX_MESSAGE];
                    // A client that connects and says nothing is dropped, so it cannot hold the only instance.
                    // SAFETY: `buffer` stays valid until `overlapped_io` has ended the operation.
                    let read = overlapped_io(pipe, |overlapped| unsafe { ReadFile(pipe, buffer.as_mut_ptr(), buffer.len() as u32, std::ptr::null_mut(), overlapped) });
                    if let Ok(read) = read {
                        let reply = answer(&buffer[..read], &handler);
                        // SAFETY: `reply` is static.
                        let written = overlapped_io(pipe, |overlapped| unsafe { WriteFile(pipe, reply.as_ptr(), reply.len() as u32, std::ptr::null_mut(), overlapped) });
                        if written.is_ok() {
                            // SAFETY: the handle is valid.
                            unsafe { FlushFileBuffers(pipe) };
                        }
                    }
                    // SAFETY: the handle is valid.
                    unsafe { DisconnectNamedPipe(pipe) };
                }
                drop(owned);
            }
        })?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[cfg(unix)]
    #[test]
    fn an_instance_that_closes_without_answering_is_not_an_answer() {
        let root = std::env::temp_dir().join(format!("hc-ipc-{}", &uuid::Uuid::new_v4().to_string()[..8]));
        let paths = Paths::under(&root);
        std::fs::create_dir_all(&paths.runtime).unwrap();
        let listener = std::os::unix::net::UnixListener::bind(platform::socket_path(&paths)).unwrap();
        let dying = std::thread::spawn(move || {
            // It reads the request and then is gone, with no reply.
            let (mut stream, _) = listener.accept().unwrap();
            let mut request = [0u8; 64];
            let _ = stream.read(&mut request);
        });
        assert_eq!(send(&paths, Verb::Open { conversation: None, token: None }).unwrap_err().kind(), std::io::ErrorKind::UnexpectedEof);
        dying.join().unwrap();
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn a_single_holder_and_a_second_launch_reaches_it() {
        let root = std::env::temp_dir().join(format!("hc-ipc-{}", &uuid::Uuid::new_v4().to_string()[..8]));
        let paths = Paths::under(&root);
        let guard = try_acquire(&paths).unwrap().expect("first acquire");
        assert!(try_acquire(&paths).unwrap().is_none(), "one instance per user");
        assert!(instance_running(&paths));
        let heard = Arc::new(std::sync::Mutex::new(Vec::new()));
        let hears = heard.clone();
        serve(&paths, Arc::new(move |verb| {
            // The first is taken, as each until the instance ends.
            let mut heard = hears.lock().unwrap();
            heard.push(verb);
            heard.len() == 1
        }))
        .unwrap();
        let open = |conversation: Option<&str>, token: Option<&str>| Verb::Open { conversation: conversation.map(str::to_owned), token: token.map(str::to_owned) };
        let id = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11";
        let longest = "t".repeat(MAX_TOKEN);
        for (sent, received) in [
            (open(None, None), open(None, None)),
            (open(Some(id), Some("shell/1-host_TIME5")), open(Some(id), Some("shell/1-host_TIME5"))),
            (open(None, Some(&longest)), open(None, Some(&longest))),
            // Neither can say anything else to the instance.
            (open(Some("x"), Some("two words")), open(None, None)),
            (Verb::Exit, Verb::Exit),
        ] {
            assert_eq!(send(&paths, sent).unwrap(), Reply::Done);
            assert_eq!(heard.lock().unwrap().pop(), Some(received));
        }
        heard.lock().unwrap().push(Verb::Exit);
        assert_eq!(send(&paths, open(None, None)).unwrap_err().kind(), std::io::ErrorKind::UnexpectedEof, "an instance that is ending takes no more");
        drop(guard);
        // Another test's fork can briefly share the descriptor until its exec closes it.
        let until = std::time::Instant::now() + std::time::Duration::from_secs(5);
        while instance_running(&paths) && std::time::Instant::now() < until {
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        assert!(try_acquire(&paths).unwrap().is_some(), "free again after the holder exits");
        let _ = std::fs::remove_dir_all(&root);
    }
}
