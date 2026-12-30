//! Whether the session's screen is locked. Three are asked, because no desktop answers them all:
//! `org.freedesktop.ScreenSaver`, which KDE's locker implements and GNOME refuses; the session's `LockedHint` in logind,
//! which KDE and GNOME keep and most other lock screens never set; and the compositor, which only Hyprland answers.
//! Where the desktop has no lock screen of its own, a running lock program counts too. The answers follow signals on
//! threads that sleep between them, so readiness and capture read atomics. What none of them answers is unknown, never
//! unlocked.
use futures_util::StreamExt;
use std::future::Future;
use std::os::unix::fs::MetadataExt;
use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::time::{Duration, Instant};

const INITIAL_WAIT: Duration = Duration::from_millis(500);
const CALL_TIMEOUT: Duration = Duration::from_secs(2);
/// Lock screens of Wayland desktops that have none of their own: while one runs, the screen is locked.
const LOCK_PROGRAMS: [&str; 4] = ["swaylock", "hyprlock", "gtklock", "waylock"];
/// How long one look at the running programs holds for what is shown.
const PROGRAMS_VALID: Duration = Duration::from_millis(500);
/// The same before a use of the desktop: a lock program has the keyboard moments after it starts, and typed text must
/// not land in its password field. A look costs a few milliseconds at most.
const PROGRAMS_VALID_FOR_USE: Duration = Duration::from_millis(20);

/// Shown with a desktop that works but whose lock state nothing reports.
const UNKNOWN_NOTE: &str = "This desktop does not say whether the screen is locked, so Harness can miss a lock screen it does not know.";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum LockState {
    Unknown,
    Unlocked,
    Locked,
}

impl LockState {
    fn from_answer(locked: bool) -> Self {
        if locked { Self::Locked } else { Self::Unlocked }
    }
}

/// What one of them last said; unknown while it cannot be asked.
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
    /// The desktop has its own lock screen, and says when it shows it.
    desktop_locks: bool,
    screensaver: Source,
    logind: Source,
    compositor: Source,
    programs: Mutex<Option<(Instant, bool)>>,
}

/// The default watches nothing and always reads as unlocked: for a display outside this process's session.
#[derive(Clone, Default)]
pub(crate) struct LockWatch(Option<Arc<Sources>>);

impl LockWatch {
    pub fn start() -> Self {
        let sources = Arc::new(Sources { desktop_locks: has_own_lock_screen(), ..Sources::default() });
        let (known, wait_known) = mpsc::channel();
        let (watched, first) = (sources.clone(), known.clone());
        let services = std::thread::Builder::new().name("session-lock-watch".into()).spawn(move || {
            zbus::block_on(futures_util::future::join(
                watch(&watched.screensaver, &first, |source| follow_screensaver(source, &first)),
                watch(&watched.logind, &first, |source| follow_logind(source, &first)),
            ));
        });
        let watched = sources.clone();
        let compositor = std::thread::Builder::new().name("compositor-lock-watch".into()).spawn(move || {
            super::hyprland_lock::follow(move |locked| {
                watched.compositor.set(locked.map_or(LockState::Unknown, LockState::from_answer));
                let _ = known.send(());
            });
        });
        // So the first readiness is already right when they answer normally.
        let deadline = Instant::now() + INITIAL_WAIT;
        for _ in 0..2 * usize::from(services.is_ok()) + usize::from(compositor.is_ok()) {
            let _ = wait_known.recv_timeout(deadline.saturating_duration_since(Instant::now()));
        }
        Self(Some(sources))
    }

    fn state(&self, programs_valid: Duration) -> LockState {
        let Some(sources) = &self.0 else { return LockState::Unlocked };
        settle([sources.screensaver.get(), sources.logind.get()], sources.desktop_locks, sources.compositor.get(), || sources.lock_program_runs(programs_valid))
    }

    /// For showing.
    pub fn is_locked(&self) -> bool {
        self.state(PROGRAMS_VALID) == LockState::Locked
    }

    /// Asked before every use of the desktop.
    pub fn refuses_use(&self) -> bool {
        self.state(PROGRAMS_VALID_FOR_USE) == LockState::Locked
    }

    /// What to say with a desktop that works.
    pub fn note(&self) -> Option<String> {
        (self.state(PROGRAMS_VALID) == LockState::Unknown).then(|| UNKNOWN_NOTE.into())
    }
}

fn has_own_lock_screen() -> bool {
    super::desktop_is("KDE") || super::desktop_is("GNOME")
}

/// One that knows of a lock is enough. A desktop that locks by itself settles it with its own "unlocked". Elsewhere a
/// program locks, and it has the keyboard some milliseconds before the compositor's signal is here, so the running
/// program counts whatever the others say. That includes the screen saver interface: hypridle answers it for others, and
/// knows of Hyprland's locks only, so on Sway it says "unlocked" behind a lock screen.
fn settle(desktop: [LockState; 2], desktop_locks: bool, compositor: LockState, lock_program_runs: impl FnOnce() -> bool) -> LockState {
    let states = [desktop[0], desktop[1], compositor];
    if states.contains(&LockState::Locked) || (!(desktop_locks && desktop.contains(&LockState::Unlocked)) && lock_program_runs()) {
        LockState::Locked
    } else if states.contains(&LockState::Unlocked) {
        LockState::Unlocked
    } else {
        LockState::Unknown
    }
}

impl Sources {
    fn lock_program_runs(&self, valid: Duration) -> bool {
        let mut last = self.programs.lock().unwrap();
        if let Some((at, runs)) = *last
            && at.elapsed() < valid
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
async fn watch<'a, F: Future<Output = zbus::Result<()>>>(source: &'a Source, known: &mpsc::Sender<()>, follow: impl FnOnce(&'a Source) -> F) {
    let _ = follow(source).await;
    source.set(LockState::Unknown);
    let _ = known.send(());
}

async fn follow_screensaver(source: &Source, known: &mpsc::Sender<()>) -> zbus::Result<()> {
    let answer = |locked| source.set(LockState::from_answer(locked));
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

async fn follow_logind(source: &Source, known: &mpsc::Sender<()>) -> zbus::Result<()> {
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
    let mut kept = has_own_lock_screen();
    let mut answer = |locked: bool| {
        kept |= locked;
        source.set(if kept { LockState::from_answer(locked) } else { LockState::Unknown });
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
impl LockWatch {
    /// One that says what a test tells it.
    pub fn told(locked: bool) -> Self {
        let watch = Self(Some(Arc::new(Sources { desktop_locks: true, ..Sources::default() })));
        watch.tell(locked);
        watch
    }

    pub fn tell(&self, locked: bool) {
        self.0.as_ref().expect("it has sources").screensaver.set(LockState::from_answer(locked));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_unanswered_question_is_unknown_and_one_lock_is_enough() {
        use LockState::{Locked, Unknown, Unlocked};
        for (desktop, compositor, program_runs, expected) in [
            ([Unknown, Unknown], Unknown, false, Unknown),
            ([Unlocked, Unknown], Unknown, false, Unlocked),
            ([Unknown, Unlocked], Unknown, false, Unlocked),
            ([Unknown, Unknown], Unlocked, false, Unlocked),
            ([Unlocked, Locked], Unknown, false, Locked),
            ([Locked, Unlocked], Unknown, false, Locked),
            ([Unlocked, Unknown], Locked, false, Locked),
            ([Unknown, Unknown], Unknown, true, Locked),
            ([Unknown, Unknown], Unlocked, true, Locked),
            // hypridle on Sway, and on Hyprland before its signal is here.
            ([Unlocked, Unknown], Unknown, true, Locked),
            ([Unlocked, Unlocked], Unlocked, true, Locked),
        ] {
            assert_eq!(settle(desktop, false, compositor, || program_runs), expected, "{desktop:?}, {compositor:?}, {program_runs}");
        }
        assert_eq!(settle([Unlocked, Unknown], true, Unknown, || panic!("a desktop that answers needs no look at the programs")), Unlocked);
        assert_eq!(settle([Unknown, Unknown], true, Unknown, || true), Locked, "one that does not answer needs it");
        assert_eq!(LockWatch::default().state(PROGRAMS_VALID), Unlocked, "a display that is not watched");
        assert_eq!(Source::default().get(), Unknown);
    }

    #[test]
    fn a_running_lock_program_is_recognized() {
        let own = std::fs::read_to_string("/proc/self/comm").unwrap();
        assert!(own_program_runs(&[own.trim_end()]));
        assert!(!own_program_runs(&["no-such-lock"]));
    }
}
