//! Whether the session's screen locker is active, from `org.freedesktop.ScreenSaver`, which KDE's
//! locker implements. The state follows signals on a thread that sleeps between them, so readiness and
//! capture read one atomic. Without a session bus or the service the state is unknown and reads as
//! unlocked: capture then still reports what it actually sees.
use futures_util::StreamExt;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

const INITIAL_WAIT: Duration = Duration::from_millis(500);

#[derive(Clone, Default)]
pub(crate) struct LockWatch {
    locked: Arc<AtomicBool>,
}

impl LockWatch {
    pub fn start() -> Self {
        let watch = Self::default();
        let locked = watch.locked.clone();
        let (known, wait_known) = std::sync::mpsc::channel();
        let spawned = std::thread::Builder::new().name("session-lock-watch".into()).spawn(move || {
            let _ = zbus::block_on(follow(&locked, &known));
            // The watcher lost the bus, so the state is no longer known.
            locked.store(false, Ordering::SeqCst);
        });
        // So the first readiness is already right when the bus answers normally.
        if spawned.is_ok() {
            let _ = wait_known.recv_timeout(INITIAL_WAIT);
        }
        watch
    }

    pub fn is_locked(&self) -> bool {
        self.locked.load(Ordering::SeqCst)
    }
}

async fn follow(locked: &AtomicBool, known: &std::sync::mpsc::Sender<()>) -> zbus::Result<()> {
    let connection = zbus::connection::Builder::session().method_timeout(Duration::from_secs(2)).build().await?;
    let proxy = zbus::Proxy::new(&connection, "org.freedesktop.ScreenSaver", "/ScreenSaver", "org.freedesktop.ScreenSaver").await?;
    // Subscribe before reading, so a change in between is not lost.
    let mut signals = proxy.receive_signal("ActiveChanged").await?;
    if let Ok(active) = proxy.call::<_, _, bool>("GetActive", &()).await {
        locked.store(active, Ordering::SeqCst);
    }
    let _ = known.send(());
    while let Some(signal) = signals.next().await {
        locked.store(signal.body().deserialize::<bool>()?, Ordering::SeqCst);
    }
    Ok(())
}
