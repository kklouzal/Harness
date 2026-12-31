//! One authenticated WSS session (spec 8.6): hello/welcome, heartbeats and liveness, inbound frames,
//! and outbound priority. A call never runs here; the dispatcher takes it off this loop.
use crate::exec::{Dispatcher, SessionLink};
use crate::failure::{Failure, codes};
use crate::flow::{AckError, FlowControl};
use crate::http::parse_error_body;
use crate::tls::{self, ClientIdentity, PresentedCert, TrustSource};
use crate::transfer::{ChunkError, InboundTransfers, parse_transfer_id};
use futures_util::{SinkExt, StreamExt};
use harness_companion_protocol::{ARTIFACT_CHUNK_BYTES, ARTIFACT_HEADER_BYTES, ArtifactAckFrame, ArtifactChunkHeader, CONTROL_MESSAGE_BYTES, Frame, HelloFrame, HeartbeatAckFrame, HeartbeatFrame, REVISION, RefusedFrame, WelcomeFrame};
use std::sync::Arc;
use std::time::{Duration, Instant};
use tokio::sync::{Notify, mpsc};
use tokio_tungstenite::WebSocketStream;
use tokio_tungstenite::tungstenite::protocol::{Message, WebSocketConfig};

const CONNECT_TIMEOUT: Duration = Duration::from_secs(20);
const WELCOME_TIMEOUT: Duration = Duration::from_secs(20);
const WRITE_TIMEOUT: Duration = Duration::from_secs(30);
/// How long a planned reconnect spends sending what is already queued. Well inside the margins of the reconnects
/// that are forced, and enough for a queue of ordinary results on any link that is working.
const PLANNED_DRAIN: Duration = Duration::from_secs(5);
const CONTROL_QUEUE: usize = 256;
/// Chunks waiting for disk. A peer inside its 4 MiB credit cannot fill this, so a full queue means
/// a protocol violation and ends the connection rather than stalling the network loop.
const INBOUND_QUEUE: usize = 32;

fn max_message() -> usize {
    (CONTROL_MESSAGE_BYTES.max(ARTIFACT_CHUNK_BYTES + ARTIFACT_HEADER_BYTES)) as usize
}

pub type Stream = WebSocketStream<tls::TlsStream>;

pub struct Established {
    pub socket: Stream,
    pub welcome: WelcomeFrame,
}

/// Why a session ended, for the supervisor.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SessionEnd {
    Failure(Failure),
    /// A planned reconnect, for instance onto a new credential or address.
    Reconnect,
    /// The app is exiting.
    Shutdown,
}

/// TLS with full verification and the device credential, then the WebSocket upgrade.
pub async fn connect_socket(control_url: &str, trust: &TrustSource, identity: &ClientIdentity) -> Result<(Stream, Option<PresentedCert>), Failure> {
    let uri: http::Uri = control_url.parse().map_err(|_| Failure::new(codes::SETUP_INVALID, "The control URL is invalid."))?;
    let authority = uri.authority().ok_or_else(|| Failure::new(codes::SETUP_INVALID, "The control URL has no host."))?;
    if uri.scheme_str() != Some("wss") {
        return Err(Failure::new(codes::SETUP_INVALID, "The control URL must use wss."));
    }
    let host = authority.host().to_string();
    let port = authority.port_u16().unwrap_or(443);
    let (config, seen) = tls::client_config(trust, Some(identity))?;
    let stream = tls::connect(&host, port, config, CONNECT_TIMEOUT).await?;
    let mut ws_config = WebSocketConfig::default();
    ws_config.max_message_size = Some(max_message());
    ws_config.max_frame_size = Some(max_message());
    let upgrade = tokio_tungstenite::client_async_with_config(control_url, stream, Some(ws_config));
    let (socket, _) = match tokio::time::timeout(CONNECT_TIMEOUT, upgrade).await {
        Ok(Ok(pair)) => pair,
        Ok(Err(tokio_tungstenite::tungstenite::Error::Http(response))) => {
            let status = response.status();
            let body = response.into_body().unwrap_or_default();
            return Err(parse_error_body(status, &body));
        }
        Ok(Err(e)) => return Err(Failure::retryable(codes::SERVER_UNREACHABLE, format!("The WebSocket upgrade failed: {e}"))),
        Err(_) => return Err(Failure::retryable(codes::SERVER_UNREACHABLE, "The WebSocket upgrade timed out.")),
    };
    Ok((socket, seen.get()))
}

/// Sends `hello` and waits for `welcome` or `refused` (spec 8.6).
pub async fn handshake(mut socket: Stream, hello: HelloFrame) -> Result<Established, Failure> {
    let text = serde_json::to_string(&Frame::Hello(hello)).map_err(|e| Failure::new(codes::INVALID_PARAMS, e.to_string()))?;
    tokio::time::timeout(WRITE_TIMEOUT, socket.send(Message::text(text)))
        .await
        .map_err(|_| Failure::retryable(codes::SERVER_UNREACHABLE, "Sending hello timed out."))?
        .map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("Sending hello failed: {e}")))?;
    let until = Instant::now() + WELCOME_TIMEOUT;
    loop {
        let remaining = until.saturating_duration_since(Instant::now());
        let next = tokio::time::timeout(remaining, socket.next()).await.map_err(|_| Failure::retryable(codes::SERVER_UNREACHABLE, "Harness did not answer hello."))?;
        let message = next
            .ok_or_else(|| Failure::retryable(codes::SERVER_UNREACHABLE, "The connection closed during the handshake."))?
            .map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("The handshake failed: {e}")))?;
        let Message::Text(text) = message else {
            if matches!(message, Message::Close(_)) {
                return Err(Failure::retryable(codes::SERVER_UNREACHABLE, "The connection closed during the handshake."));
            }
            continue;
        };
        match serde_json::from_str::<Frame>(text.as_str()) {
            Ok(Frame::Welcome(welcome)) => {
                if welcome.protocol < harness_companion_protocol::MINIMUM_REVISION || welcome.protocol > REVISION {
                    return Err(Failure::new(codes::PROTOCOL_UNSUPPORTED, format!("Harness selected protocol revision {}, outside this version's range.", welcome.protocol)));
                }
                if welcome.session_id.is_empty() {
                    return Err(Failure::new(codes::PROTOCOL_UNSUPPORTED, "Harness's welcome has no session."));
                }
                return Ok(Established { socket, welcome });
            }
            Ok(Frame::Refused(RefusedFrame { code, message, retryable })) => return Err(Failure { code, message, retryable }),
            Ok(_) => continue,
            Err(e) => return Err(Failure::new(codes::PROTOCOL_UNSUPPORTED, format!("Harness sent an unreadable handshake frame: {e}"))),
        }
    }
}

pub struct SessionChannels {
    pub link: Arc<SessionLink>,
    control_rx: mpsc::Receiver<Frame>,
    binary_rx: mpsc::Receiver<Vec<u8>>,
}

pub fn channels(session_id: &str) -> SessionChannels {
    let (control, control_rx) = mpsc::channel(CONTROL_QUEUE);
    // One chunk at a time, so credit never sits in an unbounded library queue (spec 16.2).
    let (binary, binary_rx) = mpsc::channel(1);
    let link = Arc::new(SessionLink {
        session_id: session_id.to_string(),
        control,
        binary,
        flow: Arc::new(FlowControl::default()),
        inbound: Arc::new(InboundTransfers::default()),
        end_connection: Arc::new(Notify::new()),
    });
    SessionChannels { link, control_rx, binary_rx }
}

/// Sends what is already queued, each frame flushed before the next, so a planned reconnect does not lose the
/// last call's result. Only for `limit`: a reconnect forced by a certificate's expiry must not wait on a slow link,
/// and a result that misses it is reported as a lost connection, like any other.
async fn drain_control<S: futures_util::Sink<Message> + Unpin>(sink: &mut S, control_rx: &mut mpsc::Receiver<Frame>, limit: Duration) {
    let drain = async {
        while let Ok(frame) = control_rx.try_recv() {
            let Ok(text) = serde_json::to_string(&frame) else { continue };
            if sink.send(Message::text(text)).await.is_err() {
                return;
            }
        }
    };
    let _ = tokio::time::timeout(limit, drain).await;
}

/// Runs the established session until it ends. `shutdown` ends it for Exit, and `planned` for a
/// scheduled reconnect. Reader and writer share this task, but neither can block the other.
pub async fn run(established: Established, channels: SessionChannels, dispatcher: Arc<Dispatcher>, shutdown: Arc<Notify>, planned: Arc<Notify>, notices: Arc<dyn Fn(Frame) + Send + Sync>) -> SessionEnd {
    let Established { socket, welcome } = established;
    let (mut sink, mut stream) = socket.split();
    let SessionChannels { link, mut control_rx, mut binary_rx } = channels;
    let heartbeat = Duration::from_secs(u64::from(welcome.heartbeat_seconds.clamp(1, 60) as u32));
    let liveness = Duration::from_secs(u64::from(welcome.liveness_seconds.clamp(2, 300) as u32));

    let (inbound_tx, inbound_rx) = mpsc::channel::<Vec<u8>>(INBOUND_QUEUE);
    let violated = Arc::new(Notify::new());
    let inbound_worker = tokio::spawn(run_inbound(inbound_rx, link.clone(), violated.clone()));

    let writer = async {
        let mut ticker = tokio::time::interval(heartbeat);
        ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        let mut seq = 0i64;
        loop {
            // Control first, and between every chunk (spec 13.4, 16.2).
            let message = tokio::select! {
                biased;
                () = planned.notified() => {
                    drain_control(&mut sink, &mut control_rx, PLANNED_DRAIN).await;
                    return SessionEnd::Reconnect;
                }
                frame = control_rx.recv() => match frame {
                    Some(frame) => match serde_json::to_string(&frame) {
                        Ok(text) => Message::text(text),
                        Err(_) => continue,
                    },
                    None => return SessionEnd::Reconnect,
                },
                _ = ticker.tick() => {
                    seq += 1;
                    match serde_json::to_string(&Frame::Heartbeat(HeartbeatFrame { seq })) {
                        Ok(text) => Message::text(text),
                        Err(_) => continue,
                    }
                }
                chunk = binary_rx.recv() => match chunk {
                    Some(chunk) => Message::binary(chunk),
                    None => return SessionEnd::Reconnect,
                },
            };
            match tokio::time::timeout(WRITE_TIMEOUT, sink.send(message)).await {
                Ok(Ok(())) => {}
                Ok(Err(e)) => return SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, format!("The connection failed: {e}"))),
                Err(_) => return SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, "The connection is too slow to satisfy liveness.")),
            }
        }
    };

    let reader = async {
        loop {
            let next = match tokio::time::timeout(liveness, stream.next()).await {
                Ok(next) => next,
                Err(_) => return SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, format!("Nothing was heard from Harness for {} seconds.", liveness.as_secs()))),
            };
            let message = match next {
                Some(Ok(message)) => message,
                Some(Err(e)) => return SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, format!("The connection failed: {e}"))),
                None => return SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, "The connection closed.")),
            };
            match message {
                Message::Text(text) => {
                    if text.len() as i64 > CONTROL_MESSAGE_BYTES {
                        return violation("Harness sent an oversized control message.");
                    }
                    match serde_json::from_str::<Frame>(text.as_str()) {
                        Ok(frame) => {
                            if let Some(end) = handle_frame(frame, &link, &dispatcher, &*notices) {
                                return end;
                            }
                        }
                        Err(e) => return violation(&format!("Harness sent an unreadable frame: {e}")),
                    }
                }
                Message::Binary(bytes) => {
                    if bytes.len() as i64 > ARTIFACT_CHUNK_BYTES + ARTIFACT_HEADER_BYTES {
                        return violation("Harness sent an oversized artifact message.");
                    }
                    if inbound_tx.try_send(bytes.to_vec()).is_err() {
                        return violation("Harness exceeded the artifact credit window.");
                    }
                }
                Message::Close(_) => return SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, "Harness closed the connection.")),
                _ => {}
            }
        }
    };

    let end = tokio::select! {
        biased;
        _ = shutdown.notified() => SessionEnd::Shutdown,
        _ = link.end_connection.notified() => SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, "A transfer exceeded its deadline with unacknowledged data.")),
        _ = violated.notified() => violation("Harness violated the artifact protocol."),
        end = reader => end,
        end = writer => end,
    };
    inbound_worker.abort();
    link.inbound.abort_all();
    end
}

/// A bad frame ends this connection with no effect, and reconnecting with backoff is how to recover.
fn violation(message: &str) -> SessionEnd {
    SessionEnd::Failure(Failure::retryable(codes::SERVER_UNREACHABLE, message))
}

/// Handles one inbound control frame without blocking. `Some` ends the session.
fn handle_frame(frame: Frame, link: &Arc<SessionLink>, dispatcher: &Arc<Dispatcher>, notices: &(dyn Fn(Frame) + Send + Sync)) -> Option<SessionEnd> {
    match frame {
        Frame::Heartbeat(HeartbeatFrame { seq }) => {
            // Our own heartbeats also prove liveness, so a full queue may drop one acknowledgment.
            let _ = link.control.try_send(Frame::HeartbeatAck(HeartbeatAckFrame { seq }));
            None
        }
        Frame::HeartbeatAck(_) | Frame::Welcome(_) => None,
        Frame::Call(call) => {
            dispatcher.submit(call, link.clone());
            None
        }
        Frame::Cancel(cancel) => {
            dispatcher.cancel(&cancel.call_id);
            None
        }
        Frame::ArtifactAck(ArtifactAckFrame { transfer_id, next_offset }) => {
            let Ok(transfer) = parse_transfer_id(&transfer_id) else {
                return Some(violation("An artifact acknowledgment names no valid transfer."));
            };
            match link.flow.acknowledge(&transfer, next_offset.max(0) as u64) {
                // A late acknowledgment of a finished range is harmless and returns no credit.
                Ok(()) | Err(AckError::UnknownTransfer) => None,
                Err(AckError::BeyondSent) => Some(violation("Harness acknowledged artifact bytes that were never sent.")),
            }
        }
        Frame::Notification(_) | Frame::MissedNotifications(_) => {
            notices(frame);
            None
        }
        // A refusal mid-session is how Harness tells a live device why it is ending (spec 18.2).
        Frame::Refused(RefusedFrame { code, message, retryable }) => Some(SessionEnd::Failure(Failure { code, message, retryable })),
        Frame::Hello(_) | Frame::Result(_) | Frame::JobState(_) | Frame::DeviceState(_) | Frame::DesktopLost(_) => {
            Some(violation("Harness sent a frame only a device sends."))
        }
    }
}

/// Disk writes for inbound artifact chunks, away from the network loop, in order.
async fn run_inbound(mut chunks: mpsc::Receiver<Vec<u8>>, link: Arc<SessionLink>, violated: Arc<Notify>) {
    while let Some(message) = chunks.recv().await {
        let transfers = link.inbound.clone();
        let outcome = tokio::task::spawn_blocking(move || {
            let (header, payload) = ArtifactChunkHeader::parse(&message).map_err(|_| ChunkError::UnknownTransfer)?;
            let next = transfers.accept_chunk(&header, payload)?;
            Ok::<_, ChunkError>((header.transfer_id, next))
        })
        .await;
        match outcome {
            Ok(Ok((transfer, next))) => {
                let frame = ArtifactAckFrame { transfer_id: uuid::Uuid::from_bytes(transfer).to_string(), next_offset: next as i64 };
                let _ = link.control.send(Frame::ArtifactAck(frame)).await;
            }
            _ => {
                violated.notify_one();
                return;
            }
        }
    }
}

/// Reconnect delay (spec 5.3): 1–30 seconds, exponential with jitter, reset after 60 healthy seconds.
#[derive(Debug, Default)]
pub struct Backoff {
    attempt: u32,
}

impl Backoff {
    /// `jitter` is in [0, 1): full-range jitter over the upper half of the current ceiling.
    pub fn next_delay(&mut self, jitter: f64) -> Duration {
        let ceiling = (harness_companion_protocol::RECONNECT_MIN_SECONDS as f64 * 2f64.powi(self.attempt.min(16) as i32)).min(harness_companion_protocol::RECONNECT_MAX_SECONDS as f64);
        self.attempt = self.attempt.saturating_add(1);
        Duration::from_secs_f64((ceiling * (0.5 + 0.5 * jitter)).max(harness_companion_protocol::RECONNECT_MIN_SECONDS as f64))
    }

    pub fn reset(&mut self) {
        self.attempt = 0;
    }
}

/// How the supervisor answers a failure. Temporary connectivity retries with backoff; things only a
/// person or a new Harness can fix do not become a silent full-rate loop (spec 19).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RetryPolicy {
    Backoff,
    /// Keep trying rarely: the helper may install a root, or a fix may arrive.
    Slow,
    /// Until something changes: a person or a new file.
    Stop,
    /// Renew the credential, then connect.
    Renew,
}

pub fn policy_for(code: &str, retryable: bool) -> RetryPolicy {
    match code {
        codes::REGISTRATION_REMOVED | codes::ENROLLMENT_REVOKED | codes::SETUP_EXPIRED | codes::SETUP_INVALID | codes::WRONG_INSTANCE | codes::ENROLLMENT_CONFLICT | codes::KEY_UNAVAILABLE => RetryPolicy::Stop,
        codes::CERTIFICATE_EXPIRED | codes::CERTIFICATE_INVALID => RetryPolicy::Renew,
        codes::SERVER_UNTRUSTED | codes::HOSTNAME_MISMATCH | codes::CLOCK_ERROR | codes::PROTOCOL_UNSUPPORTED | codes::REGISTRATION_REQUIRED | codes::TRUST_APPROVAL_REQUIRED | codes::TRUST_REPAIR_REQUIRED => RetryPolicy::Slow,
        _ if retryable => RetryPolicy::Backoff,
        codes::SERVER_UNREACHABLE | codes::IDENTITY_CONFLICT | codes::ISSUANCE_PENDING | codes::OVERLOAD => RetryPolicy::Backoff,
        _ => RetryPolicy::Slow,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    fn queue(seqs: std::ops::Range<i64>) -> mpsc::Receiver<Frame> {
        let (tx, rx) = mpsc::channel(CONTROL_QUEUE);
        for seq in seqs {
            tx.try_send(Frame::HeartbeatAck(HeartbeatAckFrame { seq })).unwrap();
        }
        rx
    }

    #[tokio::test]
    async fn a_planned_reconnect_sends_what_is_queued_first_and_in_order() {
        let seen = Arc::new(Mutex::new(Vec::new()));
        let record = seen.clone();
        let sink = futures_util::sink::unfold((), move |(), message: Message| {
            record.lock().unwrap().push(message.into_text().unwrap().to_string());
            async { Ok::<(), std::convert::Infallible>(()) }
        });
        let mut sink = std::pin::pin!(sink);
        drain_control(&mut sink, &mut queue(0..3), PLANNED_DRAIN).await;
        let seen = seen.lock().unwrap();
        assert_eq!(seen.len(), 3);
        for (seq, text) in seen.iter().enumerate() {
            assert!(text.contains(&format!("\"seq\":{seq}")), "{text}");
        }
    }

    #[tokio::test]
    async fn a_planned_reconnect_does_not_wait_on_a_stalled_link() {
        let sink = futures_util::sink::unfold((), |(), _: Message| std::future::pending::<Result<(), std::convert::Infallible>>());
        let mut sink = std::pin::pin!(sink);
        let started = Instant::now();
        drain_control(&mut sink, &mut queue(0..3), Duration::from_millis(50)).await;
        assert!(started.elapsed() < Duration::from_secs(5), "bounded by its limit, not by the link");
    }

    #[test]
    fn backoff_grows_with_jitter_inside_the_bounds_and_resets() {
        let mut backoff = Backoff::default();
        let delays: Vec<f64> = (0..10).map(|_| backoff.next_delay(0.999).as_secs_f64()).collect();
        assert!(delays[0] >= 1.0 && delays[0] <= 1.0001);
        assert!(delays.windows(2).all(|w| w[1] >= w[0]));
        assert!(delays.iter().all(|d| *d >= 1.0 && *d <= 30.0));
        assert!(delays[9] > 29.0);
        backoff.reset();
        assert!(backoff.next_delay(0.0).as_secs_f64() <= 1.0);
        let mut low = Backoff { attempt: 5 };
        assert_eq!(low.next_delay(0.0), Duration::from_secs(15), "jitter never goes below half the ceiling");
    }

    #[test]
    fn identity_conflict_is_temporary_and_permanent_states_stop() {
        assert_eq!(policy_for(codes::IDENTITY_CONFLICT, true), RetryPolicy::Backoff);
        assert_eq!(policy_for(codes::IDENTITY_CONFLICT, false), RetryPolicy::Backoff);
        assert_eq!(policy_for(codes::SERVER_UNREACHABLE, true), RetryPolicy::Backoff);
        assert_eq!(policy_for(codes::REGISTRATION_REMOVED, false), RetryPolicy::Stop);
        assert_eq!(policy_for(codes::CERTIFICATE_EXPIRED, false), RetryPolicy::Renew);
        assert_eq!(policy_for(codes::SERVER_UNTRUSTED, false), RetryPolicy::Slow);
        assert_eq!(policy_for(codes::HOSTNAME_MISMATCH, false), RetryPolicy::Slow);
        assert_eq!(policy_for(codes::PROTOCOL_UNSUPPORTED, false), RetryPolicy::Slow);
    }
}
