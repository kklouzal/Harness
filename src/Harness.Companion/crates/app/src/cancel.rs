//! A cancellation request blocking code can wait on, shared with the network side.
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

#[derive(Clone, Default)]
pub struct CancelToken(Arc<(Mutex<bool>, Condvar)>);

impl CancelToken {
    pub fn cancel(&self) {
        *self.0.0.lock().expect("cancel lock") = true;
        self.0.1.notify_all();
    }

    pub fn is_cancelled(&self) -> bool {
        *self.0.0.lock().expect("cancel lock")
    }

    /// Sleeps up to `duration`. True means cancellation arrived, and the sleep was cut short.
    pub fn wait(&self, duration: Duration) -> bool {
        let deadline = Instant::now() + duration;
        let mut cancelled = self.0.0.lock().expect("cancel lock");
        while !*cancelled {
            let now = Instant::now();
            if now >= deadline {
                return false;
            }
            cancelled = self.0.1.wait_timeout(cancelled, deadline - now).expect("cancel lock").0;
        }
        true
    }
}
