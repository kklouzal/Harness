//! Credit accounting for binary artifact transfers (spec 16.2).
//!
//! Sent but unacknowledged payload is bounded per connection. Offsets are absolute. An acknowledgment
//! never goes backward, past bytes sent, or returns credit twice.
use harness_companion_protocol::ARTIFACT_OUTSTANDING_BYTES;
use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, Instant};
use tokio::sync::Notify;

#[derive(Debug, PartialEq, Eq)]
pub enum AckError {
    UnknownTransfer,
    BeyondSent,
}

#[derive(Debug, Default)]
struct Transfer {
    acked: u64,
    sent_end: u64,
}

/// The pure ledger. One per connection.
#[derive(Debug)]
pub struct FlowLedger {
    limit: u64,
    outstanding: u64,
    transfers: HashMap<[u8; 16], Transfer>,
}

impl FlowLedger {
    pub fn new(limit: u64) -> Self {
        Self { limit, outstanding: 0, transfers: HashMap::new() }
    }

    pub fn outstanding(&self) -> u64 {
        self.outstanding
    }

    /// Opens a range. Acknowledged position starts at the requested range start.
    pub fn begin(&mut self, transfer: [u8; 16], start: u64) {
        self.transfers.insert(transfer, Transfer { acked: start, sent_end: start });
    }

    /// Whether `bytes` more may be sent. A single chunk always fits an empty window.
    pub fn has_credit(&self, bytes: u64) -> bool {
        self.outstanding + bytes <= self.limit
    }

    pub fn record_sent(&mut self, transfer: &[u8; 16], offset: u64, bytes: u64) {
        if let Some(entry) = self.transfers.get_mut(transfer) {
            debug_assert_eq!(entry.sent_end, offset);
            entry.sent_end = offset + bytes;
            self.outstanding += bytes;
        }
    }

    /// Applies an acknowledgment. Duplicates are accepted and return no credit.
    pub fn acknowledge(&mut self, transfer: &[u8; 16], next_offset: u64) -> Result<(), AckError> {
        let entry = self.transfers.get_mut(transfer).ok_or(AckError::UnknownTransfer)?;
        if next_offset > entry.sent_end {
            return Err(AckError::BeyondSent);
        }
        if next_offset > entry.acked {
            self.outstanding -= next_offset - entry.acked;
            entry.acked = next_offset;
        }
        Ok(())
    }

    pub fn acked_through(&self, transfer: &[u8; 16]) -> Option<u64> {
        self.transfers.get(transfer).map(|t| t.acked)
    }

    /// Ends a range and releases its credit. Returns the payload still unacknowledged: a caller with any
    /// ends the connection, since an acknowledgment for it may still arrive.
    pub fn finish(&mut self, transfer: &[u8; 16]) -> u64 {
        match self.transfers.remove(transfer) {
            Some(entry) => {
                let unacked = entry.sent_end - entry.acked;
                self.outstanding -= unacked;
                unacked
            }
            None => 0,
        }
    }
}

/// How long after one range Harness is taken to be reading the next: it writes the bytes, then asks again.
const BETWEEN_RANGES: Duration = Duration::from_secs(2);

/// The ledger with waiting, as the network side and call tasks use it.
pub struct FlowControl {
    ledger: Mutex<FlowLedger>,
    changed: Notify,
    last_range: Mutex<Option<Instant>>,
}

impl Default for FlowControl {
    fn default() -> Self {
        Self { ledger: Mutex::new(FlowLedger::new(ARTIFACT_OUTSTANDING_BYTES as u64)), changed: Notify::new(), last_range: Mutex::new(None) }
    }
}

impl FlowControl {
    pub fn begin(&self, transfer: [u8; 16], start: u64) {
        *self.last_range.lock().expect("range lock") = Some(Instant::now());
        self.ledger.lock().expect("flow lock").begin(transfer, start);
    }

    pub fn acknowledge(&self, transfer: &[u8; 16], next_offset: u64) -> Result<(), AckError> {
        let result = self.ledger.lock().expect("flow lock").acknowledge(transfer, next_offset);
        self.changed.notify_waiters();
        result
    }

    /// Whether an artifact is being read. Each range is a call of its own, with nothing in flight between two.
    pub fn is_reading(&self) -> bool {
        self.last_range.lock().expect("range lock").is_some_and(|at| at.elapsed() < BETWEEN_RANGES)
    }

    pub fn finish(&self, transfer: &[u8; 16]) -> u64 {
        *self.last_range.lock().expect("range lock") = Some(Instant::now());
        let unacked = self.ledger.lock().expect("flow lock").finish(transfer);
        self.changed.notify_waiters();
        unacked
    }

    /// Waits for credit and takes it in one step, so concurrent ranges cannot pass the limit together.
    /// False if the deadline passed first.
    pub async fn reserve_and_record(&self, transfer: &[u8; 16], offset: u64, bytes: u64, deadline: Instant) -> bool {
        loop {
            let notified = self.changed.notified();
            tokio::pin!(notified);
            notified.as_mut().enable();
            {
                let mut ledger = self.ledger.lock().expect("flow lock");
                if ledger.has_credit(bytes) {
                    ledger.record_sent(transfer, offset, bytes);
                    return true;
                }
            }
            let Some(remaining) = deadline.checked_duration_since(Instant::now()).filter(|d| *d > Duration::ZERO) else { return false };
            if tokio::time::timeout(remaining, notified).await.is_err() {
                let mut ledger = self.ledger.lock().expect("flow lock");
                if ledger.has_credit(bytes) {
                    ledger.record_sent(transfer, offset, bytes);
                    return true;
                }
                return false;
            }
        }
    }

    /// Waits until a range is acknowledged through `end`. False if the deadline passed first.
    pub async fn wait_acked(&self, transfer: &[u8; 16], end: u64, deadline: Instant) -> bool {
        self.wait_until(deadline, |ledger| ledger.acked_through(transfer).is_some_and(|a| a >= end)).await
    }

    async fn wait_until(&self, deadline: Instant, ready: impl Fn(&FlowLedger) -> bool) -> bool {
        loop {
            let notified = self.changed.notified();
            tokio::pin!(notified);
            notified.as_mut().enable();
            if ready(&self.ledger.lock().expect("flow lock")) {
                return true;
            }
            let Some(remaining) = deadline.checked_duration_since(Instant::now()).filter(|d| *d > Duration::ZERO) else { return false };
            if tokio::time::timeout(remaining, notified).await.is_err() {
                return ready(&self.ledger.lock().expect("flow lock"));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const T: [u8; 16] = [7; 16];

    #[test]
    fn acknowledgments_are_monotonic_bounded_and_never_double_credit() {
        let mut ledger = FlowLedger::new(1000);
        ledger.begin(T, 100);
        assert_eq!(ledger.acked_through(&T), Some(100));
        ledger.record_sent(&T, 100, 300);
        assert_eq!(ledger.outstanding(), 300);
        assert!(!ledger.has_credit(701));
        assert!(ledger.has_credit(700));
        assert_eq!(ledger.acknowledge(&T, 401), Err(AckError::BeyondSent));
        ledger.acknowledge(&T, 200).unwrap();
        assert_eq!(ledger.outstanding(), 200);
        // Duplicate and older acknowledgments return nothing.
        ledger.acknowledge(&T, 200).unwrap();
        ledger.acknowledge(&T, 150).unwrap();
        assert_eq!(ledger.outstanding(), 200);
        ledger.acknowledge(&T, 400).unwrap();
        assert_eq!(ledger.outstanding(), 0);
        assert_eq!(ledger.acknowledge(&[1; 16], 1), Err(AckError::UnknownTransfer));
    }

    #[test]
    fn finish_reports_stale_payload_and_releases_its_credit() {
        let mut ledger = FlowLedger::new(1000);
        ledger.begin(T, 0);
        ledger.record_sent(&T, 0, 500);
        ledger.acknowledge(&T, 100).unwrap();
        assert_eq!(ledger.finish(&T), 400);
        assert_eq!(ledger.outstanding(), 0);
    }

    #[tokio::test]
    async fn waiting_sees_credit_and_deadlines() {
        let flow = std::sync::Arc::new(FlowControl::default());
        flow.begin(T, 0);
        assert!(flow.reserve_and_record(&T, 0, ARTIFACT_OUTSTANDING_BYTES as u64, Instant::now()).await);
        assert!(!flow.reserve_and_record(&[9; 16], 0, 1, Instant::now() + Duration::from_millis(30)).await);
        let waiter = {
            let flow = flow.clone();
            tokio::spawn(async move { flow.reserve_and_record(&[9; 16], 0, 10, Instant::now() + Duration::from_secs(5)).await })
        };
        tokio::time::sleep(Duration::from_millis(20)).await;
        flow.acknowledge(&T, 10).unwrap();
        assert!(waiter.await.unwrap());
        assert!(flow.wait_acked(&T, 10, Instant::now() + Duration::from_millis(5)).await);
        assert!(!flow.wait_acked(&T, 11, Instant::now() + Duration::from_millis(5)).await);
    }
}
