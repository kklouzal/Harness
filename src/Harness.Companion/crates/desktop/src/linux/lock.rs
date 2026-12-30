//! Whether the session's screen is locked. Two services are asked, because no desktop answers both the same way:
//! `org.freedesktop.ScreenSaver`, which KDE's locker implements and GNOME refuses, and the session's `LockedHint` in
//! logind, which KDE and GNOME keep and most other lock screens never set. The answers follow signals on a thread that
//! sleeps between them, so readiness and capture read atomics. What neither service answers is unknown, never unlocked.
use futures_util::StreamExt;
use std::future::Future;
use std::os::unix::fs::MetadataExt;
use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::time::{Duration, Instant};

const INITIAL_WAIT: Duration = Duration::from_millis(500);
const CALL_TIMEOUT: Duration = Duration::from_secs(2);
/// Lock screens of Wayland desktops that report nothing: while one runs, the screen is locked.
const LOCK_PROGRAMS: [&str; 4] = ["swaylock", "hyprlock", "gtklock", "waylock"];
/// How long one look at the running programs holds.
const PROGRAMS_VALID: Duration = Duration::from_millis(500);

/// Shown with a desktop that works but whose lock state nothing reports.
const UNKNOWN_NOTE: &str = "This desktop does not say whether the screen is locked, so Harness can miss a lock screen it does not know.";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum LockState {
    Unknown,
    Unlocked,
    Locked,
}

/// What one service last said; unknown while it cannot be asked.
#[derive(Default)]
struct Source(AtomicU8);

impl Source {
    fn set(&self, state: LockState) {
        self.0.store(state as u8, Ordering::SeqCst);
    }

    fn get(&self) -> LockState {
        match self.0.load(Ordering::SeqCst) {
            1 => LockState::Unlocked,
            2 => LockState::Locked,
            _ => LockState::Unknown,
        }
    }
}

#[derive(Default)]
struct Sources {
    screensaver: Source,
    logind: Source,
    programs: Mutex<Option<(Instant, bool)>>,
}

/// The default watches nothing and always reads as unlocked: for a display outside this process's session.
#[derive(Clone, Default)]
pub(crate) struct LockWatch(Option<Arc<Sources>>);

impl LockWatch {
    pub fn start() -> Self {
        let sources = Arc::new(Sources::default());
        let (known, wait_known) = mpsc::channel();
        let watched = sources.clone();
        let spawned = std::thread::Builder::new().name("session-lock-watch".into()).spawn(move || {
            zbus::block_on(futures_util::future::join(
                watch(&watched.screensaver, |source| follow_screensaver(source, known.clone())),
                watch(&watched.logind, |source| follow_logind(source, known.clone())),
            ));
        });
        // So the first readiness is already right when both services answer normally.
        if spawned.is_ok() {
            let deadline = Instant::now() + INITIAL_WAIT;
            for _ in 0..2 {
                let _ = wait_known.recv_timeout(deadline.saturating_duration_since(Instant::now()));
            }
        }
        Self(Some(sources))
    }

    pub fn state(&self) -> LockState {
        let Some(sources) = &self.0 else { return LockState::Unlocked };
        match combine([sources.screensaver.get(), sources.logind.get()]) {
            LockState::Unknown if sources.lock_program_runs() => LockState::Locked,
            state => state,
        }
    }

    pub fn is_locked(&self) -> bool {
        self.state() == LockState::Locked
    }

    /// What to say with a desktop that works.
    pub fn note(&self) -> Option<String> {
        (self.state() == LockState::Unknown).then(|| UNKNOWN_NOTE.into())
    }
}

/// One service that knows of a lock is enough, and one that reliably says otherwise settles the rest.
fn combine(states: [LockState; 2]) -> LockState {
    [LockState::Locked, LockState::Unlocked].into_iter().find(|state| states.contains(state)).unwrap_or(LockState::Unknown)
}

impl Sources {
    fn lock_program_runs(&self) -> bool {
        let mut last = self.programs.lock().unwrap();
        if let Some((at, runs)) = *last
            && at.elapsed() < PROGRAMS_VALID
        {
            return runs;
        }
        let runs = own_program_runs(&LOCK_PROGRAMS);
        *last = Some((Instant::now(), runs));
        runs
    }
}

fn own_program_runs(names: &[&str]) -> bool {
    // SAFETY: `geteuid` cannot fail and touches no memory.
    let user = unsafe { libc::geteuid() };
    let Ok(processes) = std::fs::read_dir("/proc") else { return false };
    processes.flatten().any(|process| {
        process.file_name().as_encoded_bytes().first().is_some_and(u8::is_ascii_digit)
            && std::fs::read_to_string(process.path().join("comm")).is_ok_and(|name| names.contains(&name.trim_end()))
            && process.metadata().is_ok_and(|process| process.uid() == user)
    })
}

/// Follows one service until it cannot be followed any more, which leaves its answer unknown.
async fn watch<'a, F: Future<Output = zbus::Result<()>>>(source: &'a Source, follow: impl FnOnce(&'a Source) -> F) {
    let _ = follow(source).await;
    source.set(LockState::Unknown);
}

async fn follow_screensaver(source: &Source, known: mpsc::Sender<()>) -> zbus::Result<()> {
    let answer = |locked: bool| source.set(if locked { LockState::Locked } else { LockState::Unlocked });
    let connection = zbus::connection::Builder::session().method_timeout(CALL_TIMEOUT).build().await?;
    let proxy = zbus::Proxy::new(&connection, "org.freedesktop.ScreenSaver", "/ScreenSaver", "org.freedesktop.ScreenSaver").await?;
    // Subscribe before reading, so a change in between is not lost.
    let mut signals = proxy.receive_signal("ActiveChanged").await?;
    if let Ok(active) = proxy.call::<_, _, bool>("GetActive", &()).await {
        answer(active);
    }
    let _ = known.send(());
    while let Some(signal) = signals.next().await {
        answer(signal.body().deserialize::<bool>()?);
    }
    Ok(())
}

async fn follow_logind(source: &Source, known: mpsc::Sender<()>) -> zbus::Result<()> {
    const SERVICE: &str = "org.freedesktop.login1";
    const SESSION: &str = "org.freedesktop.login1.Session";
    let connection = zbus::connection::Builder::system().method_timeout(CALL_TIMEOUT).build().await?;
    // A program systemd started for the user belongs to no session, and "auto" then means the user's graphical one.
    // Signals come from the session's own path only.
    let id = match std::env::var("XDG_SESSION_ID") {
        Ok(id) if !id.is_empty() => id,
        _ => zbus::Proxy::new(&connection, SERVICE, "/org/freedesktop/login1/session/auto", SESSION).await?.get_property::<String>("Id").await?,
    };
    let manager = zbus::Proxy::new(&connection, SERVICE, "/org/freedesktop/login1", "org.freedesktop.login1.Manager").await?;
    let path: zbus::wire::OwnedObjectPath = manager.call("GetSession", &(id,)).await?;
    let session = zbus::Proxy::new(&connection, SERVICE, path, SESSION).await?;
    // The hint starts as "not locked" everywhere, so that answer counts only where something keeps it.
    let mut kept = super::desktop_is("KDE") || super::desktop_is("GNOME");
    let mut answer = |locked: bool| {
        kept |= locked;
        source.set(match locked {
            true => LockState::Locked,
            false if kept => LockState::Unlocked,
            false => LockState::Unknown,
        });
    };
    let mut changes = session.receive_property_changed::<bool>("LockedHint").await;
    answer(session.get_property("LockedHint").await?);
    let _ = known.send(());
    while let Some(change) = changes.next().await {
        answer(change.get().await?);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_unanswered_question_is_unknown_and_one_lock_is_enough() {
        use LockState::{Locked, Unknown, Unlocked};
        for (screensaver, logind, expected) in [
            (Unknown, Unknown, Unknown),
            (Unlocked, Unknown, Unlocked),
            (Unknown, Unlocked, Unlocked),
            (Unlocked, Locked, Locked),
            (Locked, Unlocked, Locked),
            (Locked, Unknown, Locked),
        ] {
            assert_eq!(combine([screensaver, logind]), expected, "{screensaver:?}, {logind:?}");
        }
        assert_eq!(LockWatch::default().state(), Unlocked, "a display that is not watched");
        assert_eq!(Source::default().get(), Unknown);
    }

    #[test]
    fn a_running_lock_program_is_recognized() {
        let own = std::fs::read_to_string("/proc/self/comm").unwrap();
        assert!(own_program_runs(&[own.trim_end()]));
        assert!(!own_program_runs(&["no-such-lock"]));
    }
}
