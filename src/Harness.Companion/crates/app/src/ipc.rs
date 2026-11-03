//! One instance per user across graphical sessions, and "second launch opens Settings", through a
//! local endpoint that is not a network server (spec 12.2): an owner-only Unix socket, or a named
//! pipe that rejects remote clients. The lock file decides; the endpoint only carries one short verb.
use crate::paths::{Paths, ensure_private_dir};
use std::io::{Read, Write};
use std::sync::Arc;

const MAX_MESSAGE: usize = 128;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verb {
    ShowSettings,
    /// A setup binary repairing this install, or an updater handing off.
    Exit,
}

impl Verb {
    fn text(self) -> &'static str {
        match self {
            Self::ShowSettings => "show-settings",
            Self::Exit => "exit",
        }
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

/// Starts the endpoint on its own thread. `handler` must return quickly.
pub fn serve(paths: &Paths, handler: Arc<dyn Fn(Verb) + Send + Sync>) -> std::io::Result<()> {
    platform::serve(paths, handler)
}

pub fn send(paths: &Paths, verb: Verb) -> std::io::Result<Reply> {
    let mut stream = platform::connect(paths)?;
    let message = format!("{} {}\n", verb.text(), crate::platform::session_id());
    stream.write_all(message.as_bytes())?;
    stream.flush()?;
    let mut reply = String::new();
    let mut limited = stream.take(MAX_MESSAGE as u64);
    limited.read_to_string(&mut reply)?;
    // An instance dying as it was asked closes without an answer, and nothing was done.
    if reply.trim().is_empty() {
        return Err(std::io::ErrorKind::UnexpectedEof.into());
    }
    Ok(if reply.trim() == "other-session" { Reply::OtherSession } else { Reply::Done })
}

fn answer(request: &[u8], handler: &Arc<dyn Fn(Verb) + Send + Sync>) -> &'static str {
    let text = String::from_utf8_lossy(request);
    let mut parts = text.trim().splitn(2, ' ');
    let verb = match parts.next() {
        Some("show-settings") => Verb::ShowSettings,
        Some("exit") => Verb::Exit,
        _ => return "refused",
    };
    let session = parts.next().unwrap_or("");
    if verb == Verb::ShowSettings && session != crate::platform::session_id() {
        return "other-session";
    }
    handler(verb);
    "done"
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

    pub fn serve(paths: &Paths, handler: Arc<dyn Fn(Verb) + Send + Sync>) -> std::io::Result<()> {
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

    fn handle(mut stream: UnixStream, handler: &Arc<dyn Fn(Verb) + Send + Sync>) {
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
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Security::Authorization::{ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1};
    use windows_sys::Win32::Security::SECURITY_ATTRIBUTES;
    use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_FIRST_PIPE_INSTANCE, FlushFileBuffers, PIPE_ACCESS_DUPLEX, ReadFile, WriteFile};
    use windows_sys::Win32::System::Pipes::{
        ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_READMODE_BYTE, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE, PIPE_WAIT,
    };

    /// Per user: derived from the user's own data path, in the machine-wide pipe namespace, so it
    /// is the same name from all of that user's sessions.
    fn pipe_name(paths: &Paths) -> String {
        let digest = harness_companion_trust::sha256_hex(paths.data.display().to_string().to_lowercase().as_bytes());
        format!(r"\\.\pipe\HarnessCompanion-{}", &digest[..32])
    }

    pub fn connect(paths: &Paths) -> std::io::Result<std::fs::File> {
        std::fs::OpenOptions::new().read(true).write(true).open(pipe_name(paths))
    }

    pub fn serve(paths: &Paths, handler: Arc<dyn Fn(Verb) + Send + Sync>) -> std::io::Result<()> {
        let name: Vec<u16> = std::ffi::OsStr::new(&pipe_name(paths)).encode_wide().chain(Some(0)).collect();
        let sddl: Vec<u16> = std::ffi::OsStr::new("D:P(A;;GA;;;OW)").encode_wide().chain(Some(0)).collect();
        let mut descriptor = std::ptr::null_mut();
        // SAFETY: `sddl` is NUL-terminated. The block lives for the life of the process, as the pipe does.
        if unsafe { ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.as_ptr(), SDDL_REVISION_1, &mut descriptor, std::ptr::null_mut()) } == 0 {
            return Err(std::io::Error::last_os_error());
        }
        let descriptor = descriptor as usize;
        std::thread::Builder::new().name("instance-ipc".into()).spawn(move || {
            let attributes = SECURITY_ATTRIBUTES { nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32, lpSecurityDescriptor: descriptor as *mut _, bInheritHandle: 0 };
            loop {
                // SAFETY: `name` is NUL-terminated and `attributes` outlives the call. The default
                // security would let any user read, enough to hold this one instance open, so the
                // pipe names its owner alone, and the first-instance flag fails on a name someone
                // else took first. PIPE_REJECT_REMOTE_CLIENTS keeps it off the network.
                let pipe = unsafe {
                    CreateNamedPipeW(name.as_ptr(), PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE, PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 256, 256, 0, &attributes)
                };
                if pipe == INVALID_HANDLE_VALUE {
                    return;
                }
                // SAFETY: `pipe` is valid; buffers below are valid for their stated lengths; the handle is closed.
                unsafe {
                    if ConnectNamedPipe(pipe, std::ptr::null_mut()) != 0 || std::io::Error::last_os_error().raw_os_error() == Some(535) {
                        let mut buffer = [0u8; MAX_MESSAGE];
                        let mut read = 0u32;
                        if ReadFile(pipe, buffer.as_mut_ptr(), buffer.len() as u32, &mut read, std::ptr::null_mut()) != 0 {
                            let reply = answer(&buffer[..read as usize], &handler);
                            let mut written = 0u32;
                            WriteFile(pipe, reply.as_ptr(), reply.len() as u32, &mut written, std::ptr::null_mut());
                            FlushFileBuffers(pipe);
                        }
                        DisconnectNamedPipe(pipe);
                    }
                    CloseHandle(pipe);
                }
            }
        })?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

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
        assert_eq!(send(&paths, Verb::ShowSettings).unwrap_err().kind(), std::io::ErrorKind::UnexpectedEof);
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
        let hits = Arc::new(AtomicUsize::new(0));
        let counter = hits.clone();
        serve(&paths, Arc::new(move |verb| {
            if verb == Verb::ShowSettings {
                counter.fetch_add(1, Ordering::SeqCst);
            }
        }))
        .unwrap();
        assert_eq!(send(&paths, Verb::ShowSettings).unwrap(), Reply::Done);
        assert_eq!(hits.load(Ordering::SeqCst), 1);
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
