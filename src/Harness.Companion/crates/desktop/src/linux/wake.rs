//! Wakes a thread that sleeps in `poll` on a connection.
use std::io;
use std::os::fd::{AsRawFd, FromRawFd, OwnedFd, RawFd};
use std::time::Duration;

pub(crate) struct Wake(OwnedFd);

impl Wake {
    pub fn new() -> io::Result<Self> {
        // SAFETY: takes no pointers; the result is checked before it is owned.
        let fd = unsafe { libc::eventfd(0, libc::EFD_CLOEXEC | libc::EFD_NONBLOCK) };
        if fd < 0 {
            return Err(io::Error::last_os_error());
        }
        // SAFETY: a new descriptor that nothing else owns.
        Ok(Self(unsafe { OwnedFd::from_raw_fd(fd) }))
    }

    pub fn signal(&self) {
        let one = 1u64;
        // Can only fail with a count that is full, and then the thread wakes anyway.
        // SAFETY: eight valid bytes, which is what an eventfd takes.
        let _ = unsafe { libc::write(self.0.as_raw_fd(), (&raw const one).cast(), size_of_val(&one)) };
    }

    /// Forgets the signals so far.
    pub fn clear(&self) {
        let mut count = 0u64;
        // SAFETY: eight writable bytes, which is what an eventfd gives.
        let _ = unsafe { libc::read(self.0.as_raw_fd(), (&raw mut count).cast(), size_of_val(&count)) };
    }

    /// Sleeps until `other` can be read, a signal comes or the time is up.
    pub fn wait_with(&self, other: RawFd, timeout: Option<Duration>) -> io::Result<()> {
        let readable = |fd| libc::pollfd { fd, events: libc::POLLIN, revents: 0 };
        let mut polls = [readable(other), readable(self.0.as_raw_fd())];
        let longest = timeout.map_or(-1, |timeout| timeout.as_millis() as libc::c_int);
        // SAFETY: `polls` is a valid array of that length for the duration of the call.
        if unsafe { libc::poll(polls.as_mut_ptr(), polls.len() as libc::nfds_t, longest) } < 0 {
            let error = io::Error::last_os_error();
            if error.kind() != io::ErrorKind::Interrupted {
                return Err(error);
            }
        }
        Ok(())
    }
}
