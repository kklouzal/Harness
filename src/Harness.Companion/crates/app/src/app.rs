//! The running companion: state, the connection supervisor, periodic maintenance, Stop Agent, Exit,
//! and the UI's view of all of it (spec 3.3, 12).
use crate::activity::Activity;
use crate::artifacts::ArtifactStore;
use crate::credentials::{self, DeviceFacts};
use crate::desktop_ops::DesktopManager;
use crate::exec::{Dispatcher, Services, SessionLink, WorkGate};
use crate::failure::{Failure, codes};
use crate::http::HttpClient;
use crate::jobs::JobManager;
use crate::journal::Journal;
use crate::keystore::KeyStore;
use crate::machine_trust::{self, TrustDocument};
use crate::notices::{NoticeLog, notice_for, summary_for};
use crate::paths::Paths;
use crate::platform;
use crate::registration::{Registration, check_origin, control_url_for, format_time};
use crate::session::{self, Backoff, RetryPolicy, SessionEnd, policy_for};
use crate::state::{ConfigStore, RegistrationState};
use crate::tls::{PresentedCert, TrustSource};
use crate::window::{HarnessWindow, Target, WindowOptions};
use crate::update::{self, ApplyAction, Manifest, ReadyVersion, UpdateFailure, UpdateRecord, plan_apply, wants_offer};
use harness_companion_desktop::DesktopBackend;
use harness_companion_protocol as wire;
use harness_companion_protocol::{DesktopReadiness, DeviceStateFrame, Frame, HelloFrame, ServerCertSeen, TrustState, UpdateState};
use harness_companion_trust::MachinePaths;
use harness_companion_ui::{ActivitySnapshot, NotificationsOff, SettingsSnapshot, Toaster, TrayDetail, TrayState, UiHost};
use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tokio::sync::Notify;

const SLOW_RETRY: Duration = Duration::from_secs(300);
const TRUST_POLL: Duration = Duration::from_secs(30);
const TRUST_REFRESH_SECONDS: i64 = 3600;
const RENEWAL_CHECK_SECONDS: i64 = 3600;
/// A renewal the device CA's move asks for is retried after a failure this long, doubling to the hourly check.
const FORCED_RENEWAL_RETRY_SECONDS: i64 = 60;
const HOSTNAME_REFRESH_SECONDS: i64 = 600;
const URL_RETRY_SECONDS: i64 = 600;
/// Running work can hold a verified move this long, well inside the 30 days the old name is kept, and then new work is refused…
const ADDRESS_MOVE_DRAIN_AFTER_SECONDS: i64 = 7 * 86_400;
/// …until this, when the move happens whatever is running.
const ADDRESS_MOVE_LIMIT_SECONDS: i64 = ADDRESS_MOVE_DRAIN_AFTER_SECONDS + DRAIN_BEFORE_EXPIRY_SECONDS;
const MAINTENANCE_TICK: Duration = Duration::from_secs(15);

#[derive(PartialEq, Eq, Debug)]
pub enum AddressMove {
    Wait,
    Drain,
    Reconnect,
}

/// When a verified new address is taken up. Idle, at once. A job is not ended for this until the limit, and then it is:
/// running work could otherwise hold the old name to the end of its overlap and past it.
pub fn plan_address_move(busy: bool, waited_seconds: i64) -> AddressMove {
    if !busy || waited_seconds >= ADDRESS_MOVE_LIMIT_SECONDS {
        AddressMove::Reconnect
    } else if waited_seconds >= ADDRESS_MOVE_DRAIN_AFTER_SECONDS {
        AddressMove::Drain
    } else {
        AddressMove::Wait
    }
}
/// A required validity deadline outranks draining: stop admitting this long before it…
const DRAIN_BEFORE_EXPIRY_SECONDS: i64 = 4200;
/// …and reconnect regardless, cancelling what remains, this long before it (spec 8.6).
const RECONNECT_BEFORE_EXPIRY_SECONDS: i64 = 600;
const DIAGNOSTIC_EVENTS: usize = 256;
pub const HANDOFF_WAIT: Duration = Duration::from_secs(10);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Connection {
    Unconfigured,
    TrustPending,
    EnrollmentPending,
    Connecting,
    Connected,
    Reconnecting,
    RenewalPending,
    RegistrationRemoved,
    RepairRequired,
    Exiting,
}

impl Connection {
    pub fn label(self) -> &'static str {
        match self {
            Self::Unconfigured => "Not set up",
            Self::TrustPending => "Waiting for trust approval",
            Self::EnrollmentPending => "Registering with Harness",
            Self::Connecting => "Connecting",
            Self::Connected => "Connected",
            Self::Reconnecting => "Reconnecting",
            Self::RenewalPending => "Renewing the certificate",
            Self::RegistrationRemoved => "Registration removed",
            Self::RepairRequired => "Repair required",
            Self::Exiting => "Exiting",
        }
    }
}

struct Status {
    connection: Connection,
    last_error: Option<Failure>,
    /// How many errors were ever recorded: a success clears only what was recorded before it began.
    errors_recorded: u64,
    session_id: Option<String>,
    server_cert: Option<PresentedCert>,
    url_error: Option<String>,
    /// A verified new address waiting for running work, as Settings and the Devices page show it.
    address_move: Option<String>,
    session_leaf_not_after: i64,
    session_serial: String,
}

/// Bounded, secret-free events for diagnostics (spec 19). Never commands, text or screen content.
#[derive(Debug, Clone)]
struct DiagEvent {
    at: i64,
    operation: &'static str,
    detail: String,
}

/// What differs between production and a test.
pub struct AppOptions {
    pub paths: Paths,
    pub machine: MachinePaths,
    pub trust: TrustSource,
    pub backend: Result<Arc<dyn DesktopBackend>, String>,
    pub keys: Box<dyn KeyStore>,
    pub version: String,
    pub window: WindowOptions,
    pub toaster: Arc<dyn Toaster>,
}

pub struct App {
    pub options: AppOptions,
    pub config: ConfigStore,
    pub gate: Arc<WorkGate>,
    dispatcher: Arc<Dispatcher>,
    jobs: Arc<JobManager>,
    desktop: Arc<DesktopManager>,
    artifacts: Arc<ArtifactStore>,
    journal: Arc<Journal>,
    activity: Arc<Activity>,
    link: Arc<Mutex<Option<Arc<SessionLink>>>>,
    window: HarnessWindow,
    notices: NoticeLog,
    /// The last event this session told as it happened.
    live_event: AtomicI64,
    status: Mutex<Status>,
    /// Retry, or a configuration change the supervisor should see at once.
    wake: Notify,
    shutdown: Arc<Notify>,
    planned_reconnect: Arc<Notify>,
    exit_done: AtomicBool,
    show_settings: AtomicBool,
    update_record_writes: Mutex<()>,
    update_state: Mutex<UpdateState>,
    update_check_at: Mutex<i64>,
    update_interval: Mutex<i64>,
    maintaining: AtomicBool,
    update_checking: AtomicBool,
    health_reported: AtomicBool,
    started: Instant,
    trust_document: Mutex<Option<TrustDocument>>,
    trust_refresh_at: Mutex<i64>,
    /// Held from asking for the trust document to the end of what it changes. Nothing in a document orders it against
    /// another of the same generation, so this does: an answer that arrives late cannot undo what a newer one changed.
    trust_turn: tokio::sync::Mutex<()>,
    /// Stop, Resume and a retried save each read and write both the stopped flag and its saved copy.
    stop_transition: Mutex<()>,
    /// Whether switching direct control off still has to be saved. Held while either way is switched.
    direct_control_unsaved: Mutex<bool>,
    renewal_check_at: Mutex<i64>,
    /// When a forced renewal may be tried again, and how many have failed in a row.
    forced_renewal_retry: Mutex<(i64, u32)>,
    hostname: Mutex<(String, i64)>,
    url_retry_at: Mutex<i64>,
    diagnostics: Mutex<VecDeque<DiagEvent>>,
    runtime: tokio::runtime::Handle,
}

fn jitter() -> f64 {
    f64::from(uuid::Uuid::new_v4().as_bytes()[0]) / 256.0
}

fn now() -> i64 {
    harness_companion_trust::now_unix()
}

impl App {
    pub fn new(options: AppOptions, runtime: tokio::runtime::Handle) -> Result<Arc<Self>, Failure> {
        let config = ConfigStore::load(&options.paths)?;
        let journal = Arc::new(Journal::open(&options.paths.journal(), now())?);
        let artifacts = ArtifactStore::open(&options.paths.artifacts())?;
        let link: Arc<Mutex<Option<Arc<SessionLink>>>> = Arc::new(Mutex::new(None));
        let activity = Arc::new(Activity::default());
        let gate = Arc::new(WorkGate::default());
        gate.stopped.store(config.get().agent_stopped, Ordering::SeqCst);

        let job_link = link.clone();
        let job_journal = journal.clone();
        let job_activity = activity.clone();
        let job_events: Arc<dyn Fn(wire::JobStateFrame) + Send + Sync> = Arc::new(move |frame| {
            if frame.state != "running" {
                job_journal.job_finished(&frame.job_id);
                job_activity.job_ended(&frame);
            }
            if let Some(link) = job_link.lock().expect("link lock").as_ref() {
                // Advisory: a lost event is reconciled by inspection.
                let _ = link.control.try_send(Frame::JobState(frame));
            }
        });
        let jobs = Arc::new(JobManager::open(&options.paths.jobs(), artifacts.clone(), job_events, now())?);
        journal.close_jobs_of_earlier_runs();

        let lost_link = link.clone();
        let lost: Arc<dyn Fn(wire::DesktopLostFrame) + Send + Sync> = Arc::new(move |frame| {
            if let Some(link) = lost_link.lock().expect("link lock").as_ref() {
                let _ = link.control.try_send(Frame::DesktopLost(frame));
            }
        });
        let desktop = Arc::new(DesktopManager::new(options.backend.as_ref().map(Arc::clone).map_err(Clone::clone), artifacts.clone(), lost));
        desktop.set_direct_control(config.get().direct_control);
        desktop.set_glow(!config.get().glow_off);
        let services = Services { journal: journal.clone(), artifacts: artifacts.clone(), jobs: jobs.clone(), desktop: desktop.clone(), activity: activity.clone(), gate: gate.clone() };
        let record = UpdateRecord::load(&options.paths)?;
        let update_state = initial_update_state(&record, &options.version);
        let window = HarnessWindow::new(options.window.clone(), options.toaster.clone(), &options.paths.data, platform::icon_file(&options.paths), options.version.clone());
        let notices = NoticeLog::open(&options.paths);
        Ok(Arc::new(Self {
            options,
            config,
            gate,
            dispatcher: Arc::new(Dispatcher::new(services)),
            jobs,
            desktop,
            artifacts,
            journal,
            activity,
            link,
            window,
            notices,
            live_event: AtomicI64::new(0),
            status: Mutex::new(Status { connection: Connection::Unconfigured, last_error: None, errors_recorded: 0, session_id: None, server_cert: None, url_error: None, address_move: None, session_leaf_not_after: 0, session_serial: String::new() }),
            wake: Notify::new(),
            shutdown: Arc::new(Notify::new()),
            planned_reconnect: Arc::new(Notify::new()),
            exit_done: AtomicBool::new(false),
            show_settings: AtomicBool::new(false),
            update_record_writes: Mutex::new(()),
            update_state: Mutex::new(update_state),
            update_check_at: Mutex::new(0),
            update_interval: Mutex::new(wire::UPDATE_CHECK_SECONDS),
            maintaining: AtomicBool::new(false),
            update_checking: AtomicBool::new(false),
            health_reported: AtomicBool::new(false),
            started: Instant::now(),
            trust_document: Mutex::new(None),
            trust_refresh_at: Mutex::new(0),
            trust_turn: tokio::sync::Mutex::new(()),
            stop_transition: Mutex::new(()),
            direct_control_unsaved: Mutex::new(false),
            renewal_check_at: Mutex::new(0),
            forced_renewal_retry: Mutex::new((0, 0)),
            hostname: Mutex::new((platform::hostname(), 0)),
            url_retry_at: Mutex::new(0),
            diagnostics: Mutex::new(VecDeque::new()),
            runtime,
        }))
    }

    /// Starts the background work: the connection supervisor and the off-network timer thread.
    pub fn start(self: &Arc<Self>) {
        let this = self.clone();
        self.runtime.spawn(async move { this.supervise().await });
        let this = self.clone();
        let _ = std::thread::Builder::new().name("companion-ticks".into()).spawn(move || this.ticks());
    }

    fn http(&self) -> HttpClient {
        HttpClient { trust: self.options.trust.clone() }
    }

    fn set_connection(&self, connection: Connection) {
        self.status.lock().expect("status lock").connection = connection;
    }

    fn record_error(&self, operation: &'static str, failure: &Failure) {
        {
            let mut status = self.status.lock().expect("status lock");
            status.last_error = Some(failure.clone());
            status.errors_recorded += 1;
        }
        self.diag(operation, format!("{}: {}", failure.code, failure.message));
    }

    /// Where an operation begins, for `clear_error`.
    fn error_mark(&self) -> u64 {
        self.status.lock().expect("status lock").errors_recorded
    }

    /// An operation that began at `mark` succeeded. An error recorded since then came from another operation
    /// (a Stop whose save failed while this one ran), so it is still the latest and stays.
    fn clear_error(&self, mark: u64) {
        let mut status = self.status.lock().expect("status lock");
        if status.errors_recorded == mark {
            status.last_error = None;
        }
    }

    fn diag(&self, operation: &'static str, detail: String) {
        let mut events = self.diagnostics.lock().expect("diagnostics lock");
        events.push_back(DiagEvent { at: now(), operation, detail: detail.chars().take(300).collect() });
        if events.len() > DIAGNOSTIC_EVENTS {
            events.pop_front();
        }
    }

    pub fn connection(&self) -> Connection {
        self.status.lock().expect("status lock").connection
    }

    pub fn last_error(&self) -> Option<Failure> {
        self.status.lock().expect("status lock").last_error.clone()
    }

    fn device_facts(&self) -> DeviceFacts {
        DeviceFacts { hostname: self.hostname.lock().expect("hostname lock").0.clone(), platform: platform::OS_NAME.to_string(), arch: platform::ARCH.to_string(), os_version: platform::os_version(), version: self.options.version.clone() }
    }

    fn exiting(&self) -> bool {
        self.gate.exiting.load(Ordering::SeqCst)
    }

    /// Sleeps, or returns early for Retry, a configuration change or Exit.
    async fn pause(&self, duration: Option<Duration>) {
        let woken = self.wake.notified();
        match duration {
            Some(duration) => {
                let _ = tokio::time::timeout(duration, woken).await;
            }
            None => woken.await,
        }
    }

    // ---- Supervisor (spec 12.2) ----------------------------------------------------------------

    async fn supervise(self: Arc<Self>) {
        let mut backoff = Backoff::default();
        loop {
            if self.exiting() {
                return;
            }
            let state = self.config.get().state;
            let outcome = match state {
                RegistrationState::Unconfigured => {
                    self.set_connection(Connection::Unconfigured);
                    self.report_health("server_unreachable", None);
                    self.pause(None).await;
                    continue;
                }
                RegistrationState::Removed => {
                    self.set_connection(Connection::RegistrationRemoved);
                    self.pause(None).await;
                    continue;
                }
                RegistrationState::EnrollmentPending => self.step_enrollment().await,
                RegistrationState::Active => self.step_connect(&mut backoff).await,
            };
            let Err(failure) = outcome else { continue };
            if self.exiting() {
                return;
            }
            self.record_error("connection", &failure);
            self.apply_terminal_state(&failure);
            let policy = policy_for(&failure.code, failure.retryable);
            self.report_failure_health(&failure);
            if failure.code == codes::PROTOCOL_UNSUPPORTED {
                // Outside the protocol window, the frozen update routes are the way back (spec 18.1).
                self.check_updates().await;
                self.plan_update();
            }
            match policy {
                RetryPolicy::Backoff => {
                    self.set_reconnecting();
                    self.pause(Some(backoff.next_delay(jitter()))).await;
                }
                RetryPolicy::Renew => {
                    // The server refused this credential; the next pass renews it.
                    let _ = self.config.update(|c| c.credential = None);
                    self.pause(Some(backoff.next_delay(jitter()))).await;
                }
                RetryPolicy::Slow => {
                    self.set_reconnecting();
                    // A person may be approving trust right now, so that one is checked sooner.
                    let wait = if failure.code == codes::TRUST_APPROVAL_REQUIRED { TRUST_POLL } else { SLOW_RETRY };
                    self.pause(Some(wait)).await;
                }
                RetryPolicy::Stop => {
                    self.pause(None).await;
                }
            }
        }
    }

    fn set_reconnecting(&self) {
        let mut status = self.status.lock().expect("status lock");
        let repair = status.last_error.as_ref().is_some_and(|e| e.code == codes::SERVER_UNTRUSTED || e.code == codes::TRUST_REPAIR_REQUIRED);
        if repair {
            // Automatic recovery may still arrive through the helper; until then, this is what to do.
            status.connection = Connection::RepairRequired;
        } else if status.connection != Connection::TrustPending && status.connection != Connection::EnrollmentPending {
            status.connection = Connection::Reconnecting;
        }
    }

    /// Permanent server answers change local state: nothing auto-enrolls or checks updates after this.
    fn apply_terminal_state(&self, failure: &Failure) {
        if failure.code == codes::REGISTRATION_REMOVED || failure.code == codes::ENROLLMENT_REVOKED {
            let _ = self.config.update(|c| {
                c.state = RegistrationState::Removed;
                c.enrollment = None;
                c.renewal = None;
            });
            self.set_connection(Connection::RegistrationRemoved);
        }
    }

    async fn step_enrollment(&self) -> Result<(), Failure> {
        let mark = self.error_mark();
        self.set_connection(Connection::EnrollmentPending);
        self.require_trust()?;
        credentials::run_enrollment(&self.http(), &self.config, self.options.keys.as_ref(), &self.device_facts(), now()).await?;
        self.diag("enrollment", "completed".into());
        self.clear_error(mark);
        Ok(())
    }

    fn require_trust(&self) -> Result<(), Failure> {
        let config = self.config.get();
        if self.options.trust.contains_fingerprint(&config.root_fingerprints) {
            return Ok(());
        }
        // An installed root that authorized a newer one still validates, through the cross-certificate.
        let view = machine_trust::read_machine_view(&self.options.machine, &config.instance_id);
        if view.fingerprints.iter().any(|f| self.options.trust.contains_fingerprint(std::slice::from_ref(f))) {
            return Ok(());
        }
        self.set_connection(Connection::TrustPending);
        Err(Failure::new(codes::TRUST_APPROVAL_REQUIRED, "The Harness root certificate is not installed on this computer. Run the setup file again to approve it."))
    }

    async fn step_connect(self: &Arc<Self>, backoff: &mut Backoff) -> Result<(), Failure> {
        // Step 4: required trust, and any pending trust document.
        self.require_trust()?;
        let _ = tokio::time::timeout(Duration::from_secs(10), self.refresh_trust()).await;

        // Step 5: renew or recover before control.
        let key = self.options.keys.open()?.ok_or_else(|| Failure::new(codes::KEY_UNAVAILABLE, format!("The device key is missing. Remove this device on the Devices page, then add it again by running a fresh setup file with --replace (opening the file only repairs). {}", platform::REPLACE_HOW)))?;
        let config = self.config.get();
        let forced = config.renew_for_device_ca.is_some();
        if forced || credentials::renewal_due(config.credential.as_ref(), now()) {
            self.set_connection(Connection::RenewalPending);
            let mark = self.error_mark();
            match credentials::run_renewal(&self.http(), &self.config, &key, now()).await {
                Ok(()) => {
                    self.diag("renewal", "completed".into());
                    self.clear_error(mark);
                }
                Err(failure) => {
                    // A still-valid credential keeps working; the retry comes with maintenance.
                    let usable = self.config.get().credential.is_some_and(|c| c.not_after > now());
                    if !usable || policy_for(&failure.code, failure.retryable) == RetryPolicy::Stop {
                        return Err(failure);
                    }
                    self.record_error("renewal", &failure);
                }
            }
        }
        let config = self.config.get();
        let credential = config.credential.clone().ok_or_else(|| Failure::retryable(codes::CERTIFICATE_EXPIRED, "No device certificate is available yet."))?;
        if credential.not_after <= now() {
            return Err(Failure::retryable(codes::CERTIFICATE_EXPIRED, "The device certificate has expired and could not be renewed yet."));
        }

        // Step 6: connect and exchange capabilities. Earlier errors, this pass's renewal among them, end with the
        // session; one another operation records during the handshake does not.
        let mark = {
            let mut status = self.status.lock().expect("status lock");
            if status.connection != Connection::Reconnecting {
                status.connection = Connection::Connecting;
            }
            status.errors_recorded
        };
        let identity = credentials::identity_of(&credential, key.clone())?;
        let (socket, server_cert) = session::connect_socket(&config.control_url, &self.options.trust, &identity).await?;
        let hello = self.build_hello(&credential.serial, server_cert.as_ref());
        let established = session::handshake(socket, hello).await?;
        let welcome = established.welcome.clone();
        let channels = session::channels(&welcome.session_id);
        *self.link.lock().expect("link lock") = Some(channels.link.clone());
        // Before this session shows as connected: a pass that saw it connected with the move still unacknowledged
        // would plan the move again and end the very session that completes it.
        self.acknowledge_address();
        {
            let mut status = self.status.lock().expect("status lock");
            status.connection = Connection::Connected;
            status.session_id = Some(welcome.session_id.clone());
            status.server_cert = server_cert;
            status.session_leaf_not_after = credential.not_after;
            status.session_serial = credential.serial.clone();
            if status.errors_recorded == mark {
                status.last_error = None;
            }
        }
        self.gate.draining.store(false, Ordering::SeqCst);
        self.diag("session", format!("connected {} protocol {}", welcome.session_id, welcome.protocol));

        // Step 7: only a real authenticated session is `Connected` to the launcher.
        self.report_health("connected", None);
        self.on_welcome(&welcome);

        let maintenance = {
            let this = self.clone();
            self.runtime.spawn(async move { this.maintain_while_connected().await })
        };
        let connected_at = Instant::now();
        self.live_event.store(0, Ordering::SeqCst);
        let notices = {
            let this = self.clone();
            Arc::new(move |frame| this.on_notice(frame))
        };
        let end = session::run(established, channels, self.dispatcher.clone(), self.shutdown.clone(), self.planned_reconnect.clone(), notices).await;
        maintenance.abort();
        // A request this session ended before reaching is met by its end, and must not end the next one too. The
        // session is gone first, so a plan still under way cannot request it again after the clear (for_session).
        self.status.lock().expect("status lock").session_id = None;
        let _ = futures_util::FutureExt::now_or_never(self.planned_reconnect.notified());
        *self.link.lock().expect("link lock") = None;
        self.gate.draining.store(false, Ordering::SeqCst);
        if connected_at.elapsed() >= Duration::from_secs(wire::RECONNECT_RESET_SECONDS as u64) {
            backoff.reset();
        }
        if !self.exiting() {
            self.cancel_owned_work("The connection to Harness was lost.");
        }
        match end {
            SessionEnd::Shutdown => Ok(()),
            SessionEnd::Reconnect => {
                self.set_connection(Connection::Reconnecting);
                Ok(())
            }
            SessionEnd::Failure(failure) => Err(failure),
        }
    }

    fn build_hello(&self, credential_serial: &str, cert: Option<&PresentedCert>) -> HelloFrame {
        let config = self.config.get();
        let facts = self.device_facts();
        let mut capabilities: Vec<String> = ["process", "pty", "file", "artifact", wire::NOTIFICATIONS_CAPABILITY].iter().map(|s| s.to_string()).collect();
        if self.options.backend.is_ok() {
            capabilities.push("desktop".into());
            capabilities.push("recording".into());
        }
        HelloFrame {
            protocol_min: wire::MINIMUM_REVISION,
            protocol_max: wire::REVISION,
            hostname: facts.hostname,
            os: facts.platform,
            os_version: facts.os_version,
            arch: facts.arch,
            version: facts.version,
            capabilities,
            desktop: self.desktop.readiness(),
            shells: crate::jobs::discover_shells(),
            credential_serial: credential_serial.to_string(),
            trust: self.trust_state(),
            server_cert: cert_seen(cert),
            agent_stopped: self.gate.stopped.load(Ordering::SeqCst),
            update: self.update_state.lock().expect("update lock").clone(),
            home: crate::paths::home_dir().map(|p| p.display().to_string()).unwrap_or_default(),
            companion_url: config.companion_url,
            last_notification_id: self.notices.last(&config.instance_id),
        }
    }

    /// The trust state as Harness is told it.
    pub fn trust_state(&self) -> TrustState {
        let config = self.config.get();
        let view = machine_trust::read_machine_view(&self.options.machine, &config.instance_id);
        let document = self.trust_document.lock().expect("trust lock").clone();
        let installed = document.as_ref().and_then(TrustDocument::highest_step_generation).filter(|g| view.generation.is_some_and(|have| have >= *g));
        let in_use = document.as_ref().and_then(|d| d.device_ca.staged_generation).filter(|g| config.credential.as_ref().is_some_and(|c| c.device_ca_generation >= *g));
        let error = if view.helper_outdated { Some(codes::TRUST_HELPER_OUTDATED.to_string()) } else { None };
        TrustState { generation: view.generation.unwrap_or(config.trust_generation).max(config.trust_generation), successor_root_installed: installed, successor_credential_in_use: in_use, error }
    }

    fn send_state(&self, frame: DeviceStateFrame) {
        if let Some(link) = self.link.lock().expect("link lock").as_ref() {
            let _ = link.control.try_send(Frame::DeviceState(frame));
        }
    }

    fn empty_state() -> DeviceStateFrame {
        DeviceStateFrame { hostname: None, desktop: None, agent_stopped: None, update: None, trust: None, companion_url_ack: None, companion_url_error: None, server_cert: None }
    }

    /// A session made through a moved address acknowledges it (spec 8.2 step 2): the move is done.
    fn acknowledge_address(&self) {
        let config = self.config.get();
        if config.companion_url_ack_pending.as_deref() == Some(config.companion_url.as_str()) {
            let mut state = Self::empty_state();
            state.companion_url_ack = Some(config.companion_url.clone());
            self.send_state(state);
            let _ = self.config.update(|c| c.companion_url_ack_pending = None);
            self.status.lock().expect("status lock").address_move = None;
        }
    }

    /// Applies a plan's decision (a planned reconnect, or draining) to `session`, the session the plan read, only while it
    /// is still the connected one. Checked under the status lock, which a session's start and end change: a decision
    /// reached on one session cannot outlive it and end, or drain, the next one as it starts.
    fn for_session(&self, session: &str, act: impl FnOnce()) {
        let status = self.status.lock().expect("status lock");
        if status.connection == Connection::Connected && status.session_id.as_deref() == Some(session) {
            act();
        }
    }

    /// The connected session's ID, or None between sessions.
    fn connected_session(&self) -> Option<String> {
        let status = self.status.lock().expect("status lock");
        if status.connection == Connection::Connected { status.session_id.clone() } else { None }
    }

    /// Applies what `welcome` announced (spec 8.6, 18.1).
    fn on_welcome(&self, welcome: &wire::WelcomeFrame) {
        let config = self.config.get();
        // This session's first pass reads the document, which publishes the same address and generation and is the newer word:
        // a check of the copy here could end after the address had changed again, and move the device back.
        if welcome.companion_url != config.companion_url || welcome.trust_generation > config.trust_generation {
            *self.trust_refresh_at.lock().expect("trust lock") = 0;
        }
        // The browser's address can change too, and the window goes there. The page's own certificate check guards it.
        if let Some(url) = &welcome.harness_url
            && *url != config.harness_url
            && check_origin(url, "https").is_ok()
            && let Err(failure) = self.config.update(|c| c.harness_url = url.clone())
        {
            self.record_error("harness address", &failure);
        }
        // Check at every connect (spec 18.1), unless failed checks are backing off.
        if welcome.update.is_some() || *self.update_interval.lock().expect("update lock") >= wire::UPDATE_CHECK_SECONDS {
            *self.update_check_at.lock().expect("update lock") = 0;
        }
    }

    /// A turn's event, or the count of those this computer missed. Runs on the session's task, in the order Harness sent them.
    fn on_notice(&self, frame: Frame) {
        let config = self.config.get();
        let (notice, kept) = match frame {
            Frame::Notification(event) => {
                self.live_event.fetch_max(event.event_id, Ordering::SeqCst);
                (notice_for(&event, config.notifications_off), self.notices.told(&config.instance_id, event.event_id))
            }
            Frame::MissedNotifications(missed) => (summary_for(&missed, config.notifications_off), self.notices.counted(&config.instance_id, missed.last_event_id, self.live_event.load(Ordering::SeqCst))),
            _ => return,
        };
        if let Err(failure) = kept {
            self.diag("notifications", format!("{}: {}", failure.code, failure.message));
        }
        // To a person looking at Harness in the window, the page itself says it.
        if let Some(notice) = notice.filter(|_| !self.window.is_watched()) {
            self.options.toaster.show(notice);
        }
    }

    /// Verifies the new address with full TLS checks and only then persists it (spec 8.2 step 2).
    async fn verify_companion_url(&self, url: &str) {
        let config = self.config.get();
        let result: Result<(), Failure> = async {
            let origin = check_origin(url, "https").map_err(|e| Failure::new(codes::SETUP_INVALID, e))?;
            machine_trust::fetch(&self.http(), url, &config.instance_id, 0).await?;
            let control = control_url_for(&origin);
            // A Settings import may have brought this address meanwhile, and then it is no new move.
            self.config.update(|c| {
                if c.companion_url != url {
                    c.companion_url = url.to_string();
                    c.control_url = control;
                    c.companion_url_ack_pending = Some(url.to_string());
                    c.companion_url_moved_at = now();
                }
            })?;
            Ok(())
        }
        .await;
        match result {
            Ok(()) => {
                self.status.lock().expect("status lock").url_error = None;
                self.diag("hostname", format!("moved to {url}"));
                self.plan_address_move();
            }
            Err(failure) => {
                *self.url_retry_at.lock().expect("url lock") = now() + URL_RETRY_SECONDS;
                let message = format!("{url}: {}", failure.message);
                self.status.lock().expect("status lock").url_error = Some(message.clone());
                self.diag("hostname", message.clone());
                let mut state = Self::empty_state();
                state.companion_url_error = Some(message);
                self.send_state(state);
            }
        }
    }

    /// Fetches the trust document, spools it for the helper and works out what to acknowledge.
    pub async fn refresh_trust(self: &Arc<Self>) {
        let _turn = self.trust_turn.lock().await;
        let config = self.config.get();
        match machine_trust::fetch(&self.http(), &config.companion_url, &config.instance_id, config.trust_generation).await {
            Ok((document, bytes)) => {
                let view = machine_trust::read_machine_view(&self.options.machine, &config.instance_id);
                let file = self.options.paths.spool_file_name(&config.device_id);
                if let Err(failure) = machine_trust::sync_spool(&self.options.machine, &file, &document, &bytes, &view) {
                    self.record_error("trust", &failure);
                }
                let installed = document.highest_step_generation().filter(|g| view.generation.is_some_and(|have| have >= *g));
                let staged = document.device_ca.staged_generation;
                let credential_generation = config.credential.as_ref().map(|c| c.device_ca_generation).unwrap_or(0);
                let active = document.device_ca.active_generation;
                let move_credential = match (staged, installed) {
                    (Some(g), Some(_)) if g > credential_generation => Some(g),
                    // Past cutover, a leaf from the older device CA can no longer connect at all, so a device
                    // returning from offline moves now. Renewal needs no client certificate and no new root,
                    // since the server's chain still reaches the old root through the cross-certificate.
                    _ if config.credential.is_some() && active > credential_generation => Some(active),
                    _ => None,
                };
                let _ = self.config.update(|c| {
                    c.trust_generation = c.trust_generation.max(view.generation.unwrap_or(0));
                    c.successor_root_acknowledged = installed.or(c.successor_root_acknowledged);
                    if move_credential.is_some() {
                        c.renew_for_device_ca = move_credential;
                    }
                });
                let published = document.companion_url.clone();
                *self.trust_document.lock().expect("trust lock") = Some(document);
                let mut state = Self::empty_state();
                state.trust = Some(self.trust_state());
                self.send_state(state);
                self.follow_published_address(&published).await;
            }
            Err(failure) => {
                self.diag("trust", format!("{}: {}", failure.code, failure.message));
                // `welcome` may have named what this did not reach, so it does not wait for the hourly refresh.
                let mut at = self.trust_refresh_at.lock().expect("trust lock");
                *at = (*at).min(now() + URL_RETRY_SECONDS);
            }
        }
    }

    /// A session can outlive a hostname change by weeks, and `welcome` comes only at its start, so the trust document is how a
    /// connected device learns one (spec 8.2 steps 1 and 2).
    async fn follow_published_address(self: &Arc<Self>, published: &str) {
        if published.is_empty() {
            return;
        }
        let current = self.config.get().companion_url;
        if published != current {
            self.verify_companion_url(published).await;
            return;
        }
        // The name was changed back before this device could reach the other: nothing is left to retry or to warn about.
        if self.status.lock().expect("status lock").url_error.take().is_some() {
            let mut state = Self::empty_state();
            state.companion_url_ack = Some(current);
            self.send_state(state);
        }
    }

    // ---- Periodic work while connected --------------------------------------------------------

    async fn maintain_while_connected(self: Arc<Self>) {
        let mut ticker = tokio::time::interval(MAINTENANCE_TICK);
        ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            ticker.tick().await;
            if self.exiting() {
                return;
            }
            self.maintenance_pass().await;
        }
    }

    pub async fn maintenance_pass(self: &Arc<Self>) {
        // A session's end aborts this task mid-pass, so the flag is cleared by a guard.
        let Some(_running) = SingleFlight::try_enter(&self.maintaining) else { return };
        let time = now();
        let due = |slot: &Mutex<i64>, every: i64| {
            let mut at = slot.lock().expect("timer lock");
            if time >= *at {
                *at = time + every;
                true
            } else {
                false
            }
        };
        if due(&self.trust_refresh_at, TRUST_REFRESH_SECONDS) {
            self.refresh_trust().await;
        }
        let forced = self.config.get().renew_for_device_ca.is_some() && time >= self.forced_renewal_retry.lock().expect("renewal lock").0;
        if due(&self.renewal_check_at, RENEWAL_CHECK_SECONDS) || forced {
            self.renew_if_due().await;
        }
        self.plan_credential_reconnect();
        self.plan_address_move();
        self.refresh_hostname(time);
        self.retry_url(time).await;
        let interval = *self.update_interval.lock().expect("update lock");
        if due(&self.update_check_at, interval) {
            self.check_updates().await;
        }
        self.plan_update();
    }

    async fn renew_if_due(&self) {
        let config = self.config.get();
        if config.renew_for_device_ca.is_none() && !credentials::renewal_due(config.credential.as_ref(), now()) {
            return;
        }
        let key = match self.options.keys.open() {
            Ok(Some(key)) => key,
            Ok(None) => return,
            Err(failure) => {
                self.record_error("renewal", &failure);
                return;
            }
        };
        match credentials::run_renewal(&self.http(), &self.config, &key, now()).await {
            Ok(()) => {
                *self.forced_renewal_retry.lock().expect("renewal lock") = (0, 0);
                self.diag("renewal", "completed".into());
            }
            Err(failure) => {
                {
                    // A refusal that persists must not become a challenge and a renewal request every pass.
                    let mut retry = self.forced_renewal_retry.lock().expect("renewal lock");
                    let wait = (FORCED_RENEWAL_RETRY_SECONDS << retry.1.min(6)).min(RENEWAL_CHECK_SECONDS);
                    *retry = (now() + wait, retry.1.saturating_add(1));
                }
                self.record_error("renewal", &failure);
                self.apply_terminal_state(&failure);
                if failure.code == codes::REGISTRATION_REMOVED {
                    self.planned_reconnect.notify_one();
                }
            }
        }
    }

    /// After a credential change, the session moves onto it when idle (spec 8.6). A required validity
    /// deadline takes precedence over draining. Without a new credential a reconnect would present the
    /// same leaf again, so the session keeps it until the server ends it at expiry.
    fn plan_credential_reconnect(&self) {
        let (session, not_after, serial) = {
            let status = self.status.lock().expect("status lock");
            (status.session_id.clone(), status.session_leaf_not_after, status.session_serial.clone())
        };
        let Some(session) = session else { return };
        if !self.config.get().credential.is_some_and(|c| c.serial != serial) {
            return;
        }
        let left = not_after - now();
        if left <= RECONNECT_BEFORE_EXPIRY_SECONDS || !self.is_busy() {
            self.for_session(&session, || self.planned_reconnect.notify_one());
        } else if left <= DRAIN_BEFORE_EXPIRY_SECONDS {
            self.for_session(&session, || self.gate.draining.store(true, Ordering::SeqCst));
        }
    }

    /// Saved and verified already, so this session's end cannot strand the device on the old name: only the reconnect, through
    /// which it acknowledges (spec 8.2 step 2), waits for the work running on this session.
    fn plan_address_move(&self) {
        // The session first: a session through the new address acknowledged it before it showed as connected.
        let Some(session) = self.connected_session() else { return };
        let config = self.config.get();
        if config.companion_url_ack_pending.as_deref() != Some(config.companion_url.as_str()) {
            return;
        }
        let plan = plan_address_move(self.is_busy(), now() - config.companion_url_moved_at);
        match plan {
            AddressMove::Reconnect => {
                self.for_session(&session, || self.planned_reconnect.notify_one());
                return;
            }
            AddressMove::Drain => self.for_session(&session, || self.gate.draining.store(true, Ordering::SeqCst)),
            AddressMove::Wait => {}
        }
        let limit = format_time(config.companion_url_moved_at + ADDRESS_MOVE_LIMIT_SECONDS);
        let url = &config.companion_url;
        let message = if plan == AddressMove::Drain {
            format!("{url}: verified. This computer is refusing new work so its running work can finish, and by {limit} it moves anyway, ending whatever still runs.")
        } else {
            format!("{url}: verified. This computer moves to it when its running work ends, and by {limit} whatever still runs.")
        };
        let mut status = self.status.lock().expect("status lock");
        if status.address_move.as_ref() == Some(&message) {
            return;
        }
        status.address_move = Some(message.clone());
        drop(status);
        self.diag("hostname", message.clone());
        let mut state = Self::empty_state();
        state.companion_url_error = Some(message);
        self.send_state(state);
    }

    fn refresh_hostname(&self, time: i64) {
        let changed = {
            let mut slot = self.hostname.lock().expect("hostname lock");
            if time < slot.1 {
                return;
            }
            slot.1 = time + HOSTNAME_REFRESH_SECONDS;
            let current = platform::hostname();
            let changed = current != slot.0;
            slot.0 = current.clone();
            changed.then_some(current)
        };
        if let Some(hostname) = changed {
            let mut state = Self::empty_state();
            state.hostname = Some(hostname);
            self.send_state(state);
        }
    }

    async fn retry_url(self: &Arc<Self>, time: i64) {
        let _turn = self.trust_turn.lock().await;
        if self.status.lock().expect("status lock").url_error.is_none() || time < *self.url_retry_at.lock().expect("url lock") {
            return;
        }
        // What is published now, since the name that failed may have been changed since.
        let published = self.trust_document.lock().expect("trust lock").as_ref().map(|d| d.companion_url.clone());
        if let Some(url) = published {
            self.follow_published_address(&url).await;
        }
    }

    fn is_busy(&self) -> bool {
        let (owner, recording) = self.desktop.owner_summary();
        let transferring = self.link.lock().expect("link lock").as_ref().is_some_and(|link| link.is_transferring());
        owner || recording || transferring || self.jobs.active_count() > 0 || self.dispatcher.inflight_count() > 0
    }

    fn set_update_state(&self, state: UpdateState) {
        *self.update_state.lock().expect("update lock") = state.clone();
        let mut frame = Self::empty_state();
        frame.update = Some(state);
        self.send_state(frame);
    }

    /// Checks the frozen manifest route and stages an offered version (spec 18.1).
    pub async fn check_updates(self: &Arc<Self>) {
        let Some(_running) = SingleFlight::try_enter(&self.update_checking) else { return };
        self.check_updates_once().await;
    }

    /// The record as it stands on disk. The launcher promotes a version while that version runs, so a
    /// copy read at startup goes stale, and saving it would bring the old `current` and `pending` back.
    fn update_record(&self) -> UpdateRecord {
        UpdateRecord::load(&self.options.paths).unwrap_or_else(|failure| {
            self.diag("update", format!("{}: {}", failure.code, failure.message));
            UpdateRecord::default()
        })
    }

    /// Read, change and save as one step, so this process's writers cannot lose each other's change.
    /// A record that cannot be read is an error here, since saving over it would lose what it says.
    fn change_update_record(&self, change: impl FnOnce(&mut UpdateRecord)) -> Result<(), Failure> {
        let _writing = self.update_record_writes.lock().expect("update lock");
        let mut record = UpdateRecord::load(&self.options.paths)?;
        change(&mut record);
        record.save(&self.options.paths)
    }

    async fn check_updates_once(self: &Arc<Self>) {
        let config = self.config.get();
        if config.state != RegistrationState::Active {
            return;
        }
        let Some(credential) = config.credential.clone() else { return };
        let key = match self.options.keys.open() {
            Ok(Some(key)) => key,
            _ => return,
        };
        let Ok(identity) = credentials::identity_of(&credential, key) else { return };
        let path = format!("/api/companion/updates/manifest?platform={}&arch={}", platform::OS_NAME, platform::ARCH);
        let manifest: Manifest = match self.http().get_json(&config.companion_url, &path, Some(&identity)).await {
            Ok(manifest) => manifest,
            Err(failure) if failure.code == codes::UPDATE_UNAVAILABLE => {
                *self.update_interval.lock().expect("update lock") = wire::UPDATE_CHECK_SECONDS;
                self.withdraw_ready(None);
                return;
            }
            Err(failure) => {
                self.update_check_failed(&failure);
                return;
            }
        };
        let record = self.update_record();
        if record.pending.as_deref() == Some(self.options.version.as_str()) {
            // This process is the version under test: the launcher owns the record until it decides.
            return;
        }
        self.withdraw_ready(Some(&manifest.version));
        if !wants_offer(&record, &self.options.version, &manifest.version) {
            *self.update_interval.lock().expect("update lock") = wire::UPDATE_CHECK_SECONDS;
            return;
        }
        self.set_update_state(UpdateState { state: "downloading".into(), version: Some(manifest.version.clone()), error: None });
        let staged = update::download(&self.http(), &config.companion_url, &identity, &manifest, &self.options.paths, |_| {}).await;
        let staged = match staged {
            Ok(staged) => staged,
            Err(failure) => {
                self.update_stage_failed(&manifest.version, &failure);
                return;
            }
        };
        let paths = self.options.paths.clone();
        let version = manifest.version.clone();
        let installed = tokio::task::spawn_blocking(move || update::install_slot(&paths, &version, &staged)).await;
        let installed = installed.unwrap_or_else(|e| Err(Failure::io("update slot", e)));
        if let Err(failure) = installed {
            self.update_stage_failed(&manifest.version, &failure);
            return;
        }
        let replace_launcher = manifest.launcher_contract != 0 && manifest.launcher_contract != update::LAUNCHER_CONTRACT;
        let readied = self.change_update_record(|record| {
            record.ready = Some(ReadyVersion { version: manifest.version.clone(), ready_at: now(), replace_launcher });
            // A newer version supersedes what happened to an earlier one, which the next process would report.
            record.failure = None;
        });
        if let Err(failure) = readied {
            self.record_error("update", &failure);
            return;
        }
        *self.update_interval.lock().expect("update lock") = wire::UPDATE_CHECK_SECONDS;
        self.set_update_state(UpdateState { state: "ready".into(), version: Some(manifest.version), error: None });
    }

    /// Forgets a version made ready that Harness no longer offers, as after its own rollback. Applying it would
    /// leave Harness's version, and Harness refusing it would mark it bad here for good.
    fn withdraw_ready(&self, offered: Option<&str>) {
        if self.update_record().ready.is_none_or(|ready| Some(ready.version.as_str()) == offered) {
            return;
        }
        if let Err(failure) = self.change_update_record(|record| record.ready = None) {
            self.record_error("update", &failure);
            return;
        }
        // What else waits for work to end asks for this again on its next pass.
        self.gate.draining.store(false, Ordering::SeqCst);
        self.set_update_state(initial_update_state(&self.update_record(), &self.options.version));
    }

    fn update_check_failed(&self, failure: &Failure) {
        self.diag("update", format!("{}: {}", failure.code, failure.message));
        // Back off, never a full-rate loop: 5 minutes, doubling to the normal 6-hour interval.
        let mut interval = self.update_interval.lock().expect("update lock");
        *interval = if *interval >= wire::UPDATE_CHECK_SECONDS { 300 } else { (*interval * 2).min(wire::UPDATE_CHECK_SECONDS) };
        *self.update_check_at.lock().expect("update lock") = now() + *interval;
    }

    fn update_stage_failed(&self, version: &str, failure: &Failure) {
        self.update_check_failed(failure);
        let code = if failure.code == codes::UPDATE_BLOCKED { codes::UPDATE_BLOCKED } else { codes::UPDATE_FAILED };
        self.set_update_state(UpdateState { state: code.to_string(), version: Some(version.to_string()), error: Some(failure.message.clone()) });
        if failure.code == codes::UPDATE_BLOCKED {
            let refused = self.change_update_record(|record| {
                record.bad.push(update::BadVersion { version: version.to_string(), reason: failure.message.clone() });
                record.failure = Some(UpdateFailure { code: code.to_string(), version: version.to_string(), reason: failure.message.clone() });
            });
            if let Err(failure) = refused {
                self.record_error("update", &failure);
            }
        }
    }

    /// Step 4 and 5 of the update sequence: wait for idle, drain if needed, hand off to the launcher.
    fn plan_update(self: &Arc<Self>) {
        let ready = self.update_record().ready;
        let Some(ready) = ready else { return };
        let busy = self.is_busy();
        let idle_for = self.activity.last_work().unwrap_or(self.started).elapsed();
        let since_ready = Duration::from_secs((now() - ready.ready_at).max(0) as u64);
        match plan_apply(busy, self.window.shown().is_some(), idle_for, since_ready) {
            ApplyAction::Wait => {
                // A window opened during draining holds the update again, and refusing work until it closes would help nobody.
                if self.update_state.lock().expect("update lock").state == "draining" {
                    self.gate.draining.store(false, Ordering::SeqCst);
                    self.set_update_state(UpdateState { state: "ready".into(), version: Some(ready.version), error: None });
                }
            }
            ApplyAction::BeginDraining => {
                if !self.gate.draining.swap(true, Ordering::SeqCst) {
                    self.set_update_state(UpdateState { state: "draining".into(), version: Some(ready.version.clone()), error: None });
                }
            }
            ApplyAction::Apply => self.apply_update(&ready),
        }
    }

    fn apply_update(self: &Arc<Self>, ready: &ReadyVersion) {
        let launcher = self.options.paths.launcher();
        if !launcher.is_file() {
            self.set_update_state(UpdateState { state: codes::UPDATE_FAILED.into(), version: Some(ready.version.clone()), error: Some("The launcher is missing. Run a setup file to repair this install.".into()) });
            return;
        }
        let handed_off = self.change_update_record(|record| {
            if record.current.is_none() {
                record.current = Some(self.options.version.clone());
            }
            record.pending = Some(ready.version.clone());
            record.replace_launcher = ready.replace_launcher;
            record.ready = None;
        });
        if let Err(failure) = handed_off {
            self.record_error("update", &failure);
            return;
        }
        self.set_update_state(UpdateState { state: "applying".into(), version: Some(ready.version.clone()), error: None });
        let mut command = std::process::Command::new(&launcher);
        // The window closes with this version, and the next one opens it again where it was.
        command.args(["launcher", "--handoff"]).args(update::opening_arguments(&self.window.shown())).stdin(std::process::Stdio::null()).stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null());
        #[cfg(unix)]
        {
            use std::os::unix::process::CommandExt;
            command.process_group(0);
        }
        match command.spawn() {
            Ok(_) => self.begin_exit(),
            Err(e) => self.set_update_state(UpdateState { state: codes::UPDATE_BLOCKED.into(), version: Some(ready.version.clone()), error: Some(format!("The launcher could not start: {e}")) }),
        }
    }

    /// Tells the launcher how a version under test is doing, once (spec 18.1).
    fn report_health(&self, state: &str, reason: Option<&str>) {
        let pending = self.update_record().pending;
        if pending.as_deref() == Some(self.options.version.as_str()) && !self.health_reported.swap(true, Ordering::SeqCst) {
            let _ = update::write_health(&self.options.paths, &self.options.version, state, reason);
        }
    }

    fn report_failure_health(&self, failure: &Failure) {
        let rejected = matches!(
            failure.code.as_str(),
            codes::REGISTRATION_REMOVED | codes::REGISTRATION_REQUIRED | codes::CERTIFICATE_EXPIRED | codes::CERTIFICATE_INVALID | codes::PROTOCOL_UNSUPPORTED | codes::KEY_UNAVAILABLE | codes::WRONG_INSTANCE
        );
        if rejected {
            self.report_health("rejected", Some(&failure.code));
        } else {
            self.report_health("server_unreachable", None);
        }
    }

    // ---- Stop, Exit and owned work ------------------------------------------------------------

    /// Cancels queued input, batches, recording and owned jobs, and releases held input (spec 12.4
    /// steps 2 to 4). Runs off the network loop; `wait` bounds by the shared shutdown deadline.
    fn cancel_owned_work_threads(self: &Arc<Self>, reason: &str) -> std::sync::mpsc::Receiver<()> {
        self.dispatcher.cancel_all();
        let grace = Duration::from_secs(wire::CANCEL_GRACE_SECONDS as u64);
        let total = Duration::from_secs(wire::SHUTDOWN_DEADLINE_SECONDS as u64);
        let start = Instant::now();
        let (done, finished) = std::sync::mpsc::channel();
        let desktop_done = done.clone();
        let desktop = self.desktop.clone();
        let desktop_reason = reason.to_string();
        let _ = std::thread::Builder::new().name("end-desktop".into()).spawn(move || {
            desktop.end_ownership(&desktop_reason, true);
            let _ = desktop_done.send(());
        });
        let jobs = self.jobs.clone();
        let job_reason = reason.to_string();
        let _ = std::thread::Builder::new().name("end-jobs".into()).spawn(move || {
            let left = jobs.cancel_all(start + grace, start + total, &job_reason);
            if !left.is_empty() {
                eprintln!("{} jobs did not end within the shutdown deadline", left.len());
            }
            let _ = done.send(());
        });
        finished
    }

    fn cancel_owned_work(self: &Arc<Self>, reason: &str) {
        let _ = self.cancel_owned_work_threads(reason);
    }

    pub fn stop_agent(self: &Arc<Self>) {
        // At once, whatever the disk is doing, and durable straight after, so a restart cannot quietly hand control back.
        self.gate.stopped.store(true, Ordering::SeqCst);
        let saved = {
            let _transition = self.stop_transition.lock().expect("stop transition lock");
            // Again: a Resume finishing while this waited has just cleared it.
            self.gate.stopped.store(true, Ordering::SeqCst);
            self.config.update(|c| c.agent_stopped = true)
        };
        match saved {
            Ok(()) => self.activity.note("Agent stopped by the user", "ok"),
            // Stopped all the same. Said plainly, because a restart before the retry in `ticks`
            // succeeds would resume: nothing else can keep that promise with a disk that refuses it.
            Err(failure) => {
                self.record_error("stop agent", &failure);
                self.activity.note("Agent stopped by the user, but this could not be saved yet, so a restart would resume it", "error");
            }
        }
        self.cancel_owned_work("A person stopped the agent on this computer.");
        let mut state = Self::empty_state();
        state.agent_stopped = Some(true);
        self.send_state(state);
    }

    pub fn resume_agent(self: &Arc<Self>) {
        {
            let _transition = self.stop_transition.lock().expect("stop transition lock");
            if let Err(failure) = self.config.update(|c| c.agent_stopped = false) {
                self.record_error("resume agent", &failure);
                return;
            }
            self.gate.stopped.store(false, Ordering::SeqCst);
        }
        self.activity.note("Agent resumed by the user", "ok");
        let mut state = Self::empty_state();
        state.agent_stopped = Some(false);
        self.send_state(state);
    }

    /// Orderly Exit (spec 12.4). Bounded by the shared local deadline; it never waits on the network.
    pub fn begin_exit(self: &Arc<Self>) {
        if self.gate.exiting.swap(true, Ordering::SeqCst) {
            return;
        }
        self.set_connection(Connection::Exiting);
        let finished = self.cancel_owned_work_threads("The companion is exiting.");
        let this = self.clone();
        let _ = std::thread::Builder::new().name("exit".into()).spawn(move || {
            let until = Instant::now() + Duration::from_secs(wire::SHUTDOWN_DEADLINE_SECONDS as u64);
            this.window.close();
            for _ in 0..2 {
                let left = until.saturating_duration_since(Instant::now());
                if finished.recv_timeout(left).is_err() {
                    break;
                }
            }
            this.desktop.wait_for_glow_to_go();
            // Step 5, after owned work: close the connection, without waiting on the network.
            this.shutdown.notify_one();
            this.wake.notify_one();
            this.exit_done.store(true, Ordering::SeqCst);
        });
    }

    pub fn exit_finished(&self) -> bool {
        self.exit_done.load(Ordering::SeqCst)
    }

    fn ticks(self: Arc<Self>) {
        let mut count: u64 = 0;
        while !self.exit_done.load(Ordering::SeqCst) {
            std::thread::sleep(Duration::from_millis(250));
            count += 1;
            // Every two seconds, starting with the first pass, since Settings shows what this finds.
            if let Some(readiness) = self.desktop.tick(count % 8 == 1) {
                self.report_desktop(readiness);
            }
            if count % 8 == 1 {
                self.retry_saving_stop();
                self.retry_saving_direct_control();
            }
            if count.is_multiple_of(240) {
                let time = now();
                // What could not be removed stays counted and is retried by the next sweep.
                if let Err(error) = self.artifacts.sweep(time) {
                    self.diag("artifact_sweep", error.to_string());
                }
                self.jobs.sweep(time);
                // A failed compaction keeps the current log; it is retried at the next pass.
                if let Err(failure) = self.journal.maintain(time) {
                    self.diag("journal_maintain", format!("{}: {}", failure.code, failure.message));
                }
            }
        }
    }

    /// A Stop Agent the disk refused keeps trying, so the promise that a restart cannot resume is kept
    /// as soon as the disk allows it.
    pub fn retry_saving_stop(&self) {
        // Held from the check to the write, or a Resume inside that span would be written back to stopped.
        let _transition = self.stop_transition.lock().expect("stop transition lock");
        if !self.gate.stopped.load(Ordering::SeqCst) || self.config.get().agent_stopped {
            return;
        }
        if self.config.update(|c| c.agent_stopped = true).is_ok() {
            self.activity.note("The stopped state was saved", "ok");
        }
    }

    /// The person's direct control switch (spec 11.3). Only the UI on this device calls it; nothing Harness sends does.
    pub fn set_direct_control(&self, on: bool) {
        if !on {
            // At once, whatever the disk is doing.
            self.desktop.set_direct_control(false);
        }
        let mut unsaved = self.direct_control_unsaved.lock().expect("direct control lock");
        let saved = self.config.update(|c| c.direct_control = on);
        // Off again too: switching on, finishing while this waited, has just undone it.
        self.desktop.set_direct_control(on && saved.is_ok());
        *unsaved = !on && saved.is_err();
        match saved {
            Ok(()) if on => self.activity.note("Direct control turned on by the user", "ok"),
            Ok(()) => self.activity.note("Direct control turned off by the user", "ok"),
            Err(failure) => {
                self.record_error("direct control", &failure);
                if !on {
                    self.activity.note("Direct control turned off by the user, but this could not be saved yet, so a restart would turn it on again", "error");
                }
            }
        }
    }

    fn retry_saving_direct_control(&self) {
        let mut unsaved = self.direct_control_unsaved.lock().expect("direct control lock");
        if *unsaved && self.config.update(|c| c.direct_control = false).is_ok() {
            *unsaved = false;
            self.activity.note("Direct control being off was saved", "ok");
        }
    }

    fn report_desktop(&self, readiness: DesktopReadiness) {
        let mut state = Self::empty_state();
        state.desktop = Some(readiness);
        self.send_state(state);
    }

    // ---- UI views -------------------------------------------------------------------------------

    pub fn tray_state(&self) -> TrayState {
        if self.gate.stopped.load(Ordering::SeqCst) {
            return TrayState::Stopped;
        }
        if self.connection() != Connection::Connected {
            return TrayState::Disconnected;
        }
        let (owner, recording) = self.desktop.owner_summary();
        if owner || recording {
            TrayState::Controlling
        } else if self.jobs.active_count() > 0 || self.activity.current_count() > 0 {
            TrayState::Working
        } else {
            TrayState::Idle
        }
    }

    pub fn activity_snapshot(&self) -> ActivitySnapshot {
        let (mut current, recent) = self.activity.snapshot();
        // Long after the calls that began them: control of the desktop, and a recording.
        current.extend(self.desktop.activity_events());
        current.sort_by(|a, b| a.at.cmp(&b.at));
        ActivitySnapshot { current, recent, outputs: self.jobs.activity_outputs() }
    }

    pub fn tray_detail(&self) -> TrayDetail {
        let status = self.status.lock().expect("status lock");
        let base = status.connection.label();
        let reason = match (&status.last_error, status.connection) {
            (Some(error), connection) if connection != Connection::Connected => format!("{base}: {}", error.message),
            _ => base.to_string(),
        };
        TrayDetail { agent_stopped: self.gate.stopped.load(Ordering::SeqCst), direct_control: self.desktop.direct_control() == Some(true), glow_off: self.desktop.glow_off(), reason }
    }

    pub fn settings_snapshot(&self) -> SettingsSnapshot {
        let config = self.config.get();
        let status = self.status.lock().expect("status lock");
        let last_error = status.last_error.as_ref().map(|e| format!("{} ({})", e.message, e.code)).or_else(|| status.url_error.clone()).or_else(|| status.address_move.clone());
        let connection = status.connection.label().to_string();
        drop(status);
        // What the last check found, not a fresh one: on X11 that holds the capture lock through round
        // trips to the server, and this runs on the window's thread.
        let readiness = self.desktop.last_readiness();
        let update = self.update_state.lock().expect("update lock").clone();
        let window_holds_update = update.state == "ready" && self.window.shown().is_some();
        SettingsSnapshot {
            computer_name: self.hostname.lock().expect("hostname lock").0.clone(),
            harness_url: config.harness_url.clone(),
            instance_id: config.instance_id.clone(),
            registration: format!("{}; device key in {}", config.state.label(), self.options.keys.backend()),
            connection,
            last_error,
            certificate_expiry: config.credential.as_ref().map(|c| format_time(c.not_after)),
            trust: self.trust_summary(&config.instance_id),
            start_at_sign_in: platform::startup_for(&self.options.paths).is_enabled(),
            desktop_readiness: match readiness {
                DesktopReadiness { ready: true, backend, reason } => {
                    let ready = format!("Ready ({}).", backend.unwrap_or_default());
                    reason.into_iter().fold(ready, |ready, note| format!("{ready} {note}"))
                }
                DesktopReadiness { reason, .. } => reason.unwrap_or_else(|| "Not ready".into()),
            },
            desktop_permission_required: self.desktop.permission_required(),
            direct_control: self.desktop.direct_control(),
            glow_off: self.desktop.glow_off(),
            notifications_off: config.notifications_off,
            window_problem: self.window.problem(),
            version: self.options.version.clone(),
            update_state: {
                // The state is a wire word such as `update_failed`; the Devices page shows it with spaces too.
                let state = update.state.replace('_', " ");
                match (update.error, update.version) {
                    (Some(error), _) => format!("{state}: {error}"),
                    (None, Some(version)) if window_holds_update => format!("{state} {version}, waiting for you to close the Harness window, at most a day"),
                    (None, Some(version)) => format!("{state} {version}"),
                    (None, None) => state,
                }
            },
        }
    }

    fn trust_summary(&self, instance_id: &str) -> String {
        let view = machine_trust::read_machine_view(&self.options.machine, instance_id);
        let state = self.trust_state();
        let document = self.trust_document.lock().expect("trust lock").clone();
        let mut parts = vec![format!("Trust generation {}", state.generation)];
        if !view.helper_installed {
            parts.push("trust helper not installed".into());
        } else if view.helper_outdated {
            parts.push("the trust helper needs a freshly downloaded setup file".into());
        }
        if let Some(document) = document {
            if document.phase == "blocked" {
                parts.push(format!("root transition blocked ({})", codes::ROOT_TRANSITION_BLOCKED));
            } else if document.phase != "stable" {
                parts.push(format!("root transition: {}", document.phase));
            }
        }
        if !view.policy_conflicts.is_empty() {
            parts.push(format!("another browser policy also sets CACertificates: {}", view.policy_conflicts.join(", ")));
        }
        parts.join("; ")
    }

    /// Secret-free metadata for telling apart browser trust, native TLS trust, an expired identity,
    /// clock problems, desktop permission and update state (spec 19). Never Activity data.
    pub fn diagnostics_text(&self) -> String {
        let config = self.config.get();
        let view = machine_trust::read_machine_view(&self.options.machine, &config.instance_id);
        let status = self.status.lock().expect("status lock");
        let mut out = String::new();
        let line = |out: &mut String, key: &str, value: String| {
            out.push_str(key);
            out.push_str(": ");
            out.push_str(&value);
            out.push('\n');
        };
        line(&mut out, "version", self.options.version.clone());
        line(&mut out, "time", format_time(now()));
        line(&mut out, "platform", format!("{} {} {}", platform::OS_NAME, platform::ARCH, platform::os_version()));
        line(&mut out, "hostname", self.hostname.lock().expect("hostname lock").0.clone());
        line(&mut out, "instance", config.instance_id.clone());
        line(&mut out, "device", config.device_id.clone());
        line(&mut out, "registration", format!("{:?}", config.state));
        line(&mut out, "harness_url", config.harness_url.clone());
        line(&mut out, "companion_url", config.companion_url.clone());
        line(&mut out, "connection", status.connection.label().to_string());
        line(&mut out, "session", status.session_id.clone().unwrap_or_default());
        line(&mut out, "key_store", self.options.keys.backend().to_string());
        if let Some(credential) = &config.credential {
            line(&mut out, "certificate_serial", credential.serial.clone());
            line(&mut out, "certificate_not_after", format_time(credential.not_after));
            line(&mut out, "device_ca_generation", credential.device_ca_generation.to_string());
        } else {
            line(&mut out, "certificate", "none".to_string());
        }
        if let Some(cert) = &status.server_cert {
            line(&mut out, "server_certificate_serial", cert.serial.clone());
            line(&mut out, "server_certificate_not_after", cert.not_after_text.clone());
        }
        line(&mut out, "enrollment_pending", config.enrollment.is_some().to_string());
        line(&mut out, "renewal_pending", config.renewal.is_some().to_string());
        line(&mut out, "trust_generation", config.trust_generation.to_string());
        line(&mut out, "native_tls_trusts_root", self.options.trust.contains_fingerprint(&config.root_fingerprints).to_string());
        line(&mut out, "trust_helper_installed", view.helper_installed.to_string());
        line(&mut out, "trust_helper_outdated", view.helper_outdated.to_string());
        line(&mut out, "machine_generation", view.generation.map(|g| g.to_string()).unwrap_or_default());
        line(&mut out, "machine_roots", view.fingerprints.join(","));
        line(&mut out, "browser_policy_conflicts", view.policy_conflicts.join(","));
        let readiness = self.desktop.readiness();
        line(&mut out, "desktop_ready", readiness.ready.to_string());
        line(&mut out, "desktop_backend", readiness.backend.unwrap_or_default());
        line(&mut out, "desktop_reason", readiness.reason.unwrap_or_default());
        line(&mut out, "direct_control", self.desktop.direct_control().map_or("not used by this desktop", |on| if on { "on" } else { "off" }).to_string());
        line(&mut out, "screen_glow", if self.desktop.glow_off() { "off".into() } else { self.desktop.glow_problem().map_or("on".into(), |problem| format!("on, but the last one failed: {problem}")) });
        line(&mut out, "harness_window", self.window.problem().unwrap_or_else(|| if self.window.shown().is_some() { "open" } else { "closed" }.into()));
        line(&mut out, "notifications", format!("off: {:?}", config.notifications_off));
        line(&mut out, "last_notification", self.notices.last(&config.instance_id).map(|id| id.to_string()).unwrap_or_default());
        line(&mut out, "agent_stopped", self.gate.stopped.load(Ordering::SeqCst).to_string());
        let record = self.update_record();
        line(&mut out, "update_current", record.current.unwrap_or_default());
        line(&mut out, "update_previous", record.previous.unwrap_or_default());
        line(&mut out, "update_pending", record.pending.unwrap_or_default());
        line(&mut out, "update_bad", record.bad.iter().map(|b| b.version.clone()).collect::<Vec<_>>().join(","));
        let update = self.update_state.lock().expect("update lock").clone();
        line(&mut out, "update_state", format!("{} {}", update.state, update.version.unwrap_or_default()));
        if let Some(error) = &status.last_error {
            line(&mut out, "last_error", format!("{}: {}", error.code, error.message));
        }
        drop(status);
        out.push_str("events:\n");
        for event in self.diagnostics.lock().expect("diagnostics lock").iter() {
            out.push_str(&format!("  {} {} {}\n", format_time(event.at), event.operation, event.detail));
        }
        out
    }

    /// The Settings import (spec 3.2): repair by default, never adding a root by itself.
    pub fn import_registration(self: &Arc<Self>, path: &std::path::Path) -> Result<String, String> {
        // Bounded by the read itself, not by a size checked before it: the file can grow in between.
        let registration = crate::install::read_registration_file(path).map_err(|f| f.message)?;
        let config = self.config.get();
        let roots = registration.roots().map_err(|f| f.message)?;
        let fingerprints: Vec<String> = roots.iter().map(|r| r.fingerprint.clone()).collect();
        if !self.options.trust.contains_fingerprint(&fingerprints) {
            return Err(format!(
                "This file names a root certificate this computer does not trust ({}). It was not applied. Run a freshly downloaded setup file from the Add device page, and compare this fingerprint there.",
                fingerprints.join(", ")
            ));
        }
        match config.state {
            _ if config.state == RegistrationState::Unconfigured || (config.enrollment_unbound() && config.instance_id == registration.instance_id) => {
                credentials::begin_enrollment(&self.config, &registration, self.options.keys.backend(), now()).map_err(|f| f.message)?;
                {
                    // Another device's registration turns direct control off, here as on disk.
                    let _switch = self.direct_control_unsaved.lock().expect("direct control lock");
                    self.desktop.set_direct_control(self.config.get().direct_control);
                }
                self.wake.notify_one();
                Ok("Registration accepted. The companion is registering this computer.".to_string())
            }
            RegistrationState::Removed => Err(format!("This computer's registration was removed. Add it as a new device with a fresh setup file: open it and choose to replace the registration, or run it with --replace. {}", platform::REPLACE_HOW)),
            _ if config.instance_id != registration.instance_id => Err(format!("This file belongs to another Harness. To replace this computer's registration, open that Harness's setup file and choose to replace it, or run the file with --replace. {}", platform::REPLACE_HOW)),
            _ => {
                self.prove_repair_origin(&registration)?;
                credentials::apply_verified_origin(&self.config, &registration).map_err(|f| f.message)?;
                self.wake.notify_one();
                self.planned_reconnect.notify_one();
                Ok("Connection details updated. The device identity is unchanged.".to_string())
            }
        }
    }

    /// [`credentials::prove_repair_origin`], from the Settings window's thread.
    fn prove_repair_origin(self: &Arc<Self>, registration: &Registration) -> Result<(), String> {
        let config = self.config.get();
        let probe = credentials::prove_repair_origin(&self.options.trust, &self.options.machine, &config, registration);
        // The Settings window's thread has no runtime of its own, and a caller already on one must not block it.
        let result = if tokio::runtime::Handle::try_current().is_ok() {
            tokio::task::block_in_place(|| self.runtime.block_on(probe))
        } else {
            self.runtime.block_on(probe)
        };
        result.map_err(|failure| failure.message)
    }

    pub fn set_start_at_sign_in(&self, enabled: bool) {
        let startup = platform::startup_for(&self.options.paths);
        let result = if enabled { startup.enable(&self.options.paths.launcher()) } else { startup.disable() };
        if let Err(failure) = result.and_then(|()| self.config.update(|c| c.start_at_sign_in = enabled)) {
            self.record_error("startup", &failure);
        }
    }

    /// The person's switch for the glow on a screen an agent uses, which counts at once even if it cannot be saved.
    pub fn set_glow(&self, on: bool) {
        self.desktop.set_glow(on);
        if let Err(failure) = self.config.update(|c| c.glow_off = !on) {
            self.record_error("screen glow", &failure);
        }
    }

    /// The person's choice of notifications on this computer.
    pub fn set_notifications_off(&self, off: NotificationsOff) {
        if let Err(failure) = self.config.update(|c| c.notifications_off = off) {
            self.record_error("notifications", &failure);
        }
    }

    /// Shows Harness, at a conversation if one is named. A computer that was never set up has no address to show, so it gets Settings.
    /// False when the companion is ending and opens nothing more.
    pub fn open_harness(&self, conversation: Option<String>, token: Option<String>) -> bool {
        if self.exiting() {
            return false;
        }
        let config = self.config.get();
        let site = check_origin(&config.harness_url, "https").ok().and_then(|origin| harness_companion_chat::Site::new(&format!("https://{}", origin.authority)));
        match site {
            Some(site) => self.window.open(Target { site, instance_id: config.instance_id, conversation, token }),
            None => self.request_show_settings(),
        }
        true
    }

    /// Settings' request for the desktop's permission dialog, off the UI thread.
    pub fn request_desktop_permission(&self) {
        let desktop = self.desktop.clone();
        let _ = std::thread::Builder::new().name("desktop-permission".into()).spawn(move || desktop.request_permission());
    }

    fn request_show_settings(&self) {
        self.show_settings.store(true, Ordering::SeqCst);
    }

    pub fn wake_supervisor(&self) {
        self.wake.notify_one();
    }
}

/// One holder of a flag at a time. Dropping the holder clears it, even when its task is aborted.
struct SingleFlight<'a>(&'a AtomicBool);

impl<'a> SingleFlight<'a> {
    fn try_enter(flag: &'a AtomicBool) -> Option<Self> {
        (!flag.swap(true, Ordering::SeqCst)).then_some(Self(flag))
    }
}

impl Drop for SingleFlight<'_> {
    fn drop(&mut self) {
        self.0.store(false, Ordering::SeqCst);
    }
}

fn cert_seen(cert: Option<&PresentedCert>) -> ServerCertSeen {
    match cert {
        Some(cert) => ServerCertSeen { serial: cert.serial.clone(), not_after: cert.not_after_text.clone() },
        None => ServerCertSeen { serial: String::new(), not_after: String::new() },
    }
}

fn initial_update_state(record: &UpdateRecord, version: &str) -> UpdateState {
    match &record.failure {
        Some(failure) => UpdateState { state: failure.code.clone(), version: Some(failure.version.clone()), error: Some(failure.reason.clone()) },
        None => UpdateState { state: "current".into(), version: Some(version.to_string()), error: None },
    }
}

/// The UI's handle on the app. All calls return quickly, except the import the UI runs on its own thread.
pub struct UiBridge(pub Arc<App>);

impl UiHost for UiBridge {
    fn tray_state(&self) -> TrayState {
        self.0.tray_state()
    }
    fn tray_detail(&self) -> TrayDetail {
        self.0.tray_detail()
    }
    fn activity(&self) -> ActivitySnapshot {
        self.0.activity_snapshot()
    }
    fn settings(&self) -> SettingsSnapshot {
        self.0.settings_snapshot()
    }
    fn stop_agent(&self) {
        self.0.stop_agent();
    }
    fn resume_agent(&self) {
        self.0.resume_agent();
    }
    fn exit(&self) {
        self.0.begin_exit();
    }
    fn retry_connection(&self) {
        self.0.wake_supervisor();
    }
    fn set_start_at_sign_in(&self, enabled: bool) {
        self.0.set_start_at_sign_in(enabled);
    }
    fn import_registration(&self, path: &std::path::Path) -> Result<String, String> {
        self.0.import_registration(path)
    }
    fn diagnostics(&self) -> String {
        self.0.diagnostics_text()
    }
    fn should_exit(&self) -> bool {
        self.0.exit_finished()
    }
    fn take_show_settings_request(&self) -> bool {
        self.0.show_settings.swap(false, Ordering::SeqCst)
    }
    fn request_desktop_permission(&self) {
        self.0.request_desktop_permission();
    }
    fn set_direct_control(&self, on: bool) {
        self.0.set_direct_control(on);
    }
    fn set_glow(&self, on: bool) {
        self.0.set_glow(on);
    }
    fn open_harness(&self, token: Option<String>) {
        self.0.open_harness(None, token);
    }
    fn set_notifications_off(&self, off: NotificationsOff) {
        self.0.set_notifications_off(off);
    }
}

/// Waits for an exiting instance's lock, for a launcher started as part of a handoff.
pub fn wait_for_handoff(paths: &Paths) {
    let until = Instant::now() + HANDOFF_WAIT;
    while crate::ipc::instance_running(paths) && Instant::now() < until {
        std::thread::sleep(Duration::from_millis(100));
    }
}
