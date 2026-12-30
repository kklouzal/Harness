//! The thread that talks to the portal. It owns the session and serializes every request, so input
//! stays ordered. Requests that can wait on another application, such as clipboard transfers, run on
//! their own short-lived threads and report back here.
use super::clipboard::{self, PreviousClipboard};
use super::pipewire_thread::PipewireHandle;
use super::{InputPath, PortalStream, SessionKind, Shared, Status, direct};
use ashpd::desktop::clipboard::{Clipboard, SetSelectionOptions};
use ashpd::desktop::remote_desktop::{Axis, DeviceType, KeyState, RemoteDesktop, SelectDevicesOptions, StartOptions};
use ashpd::desktop::screencast::{CursorMode, IsScreencastSession, Screencast, SelectSourcesOptions, SourceType, StartCastOptions, Stream};
use ashpd::desktop::{PersistMode, Request, Session};
use futures_util::StreamExt;
use futures_util::future::Either;
use futures_util::stream::{LocalBoxStream, select_all};
use serde::Serialize;
use serde::de::DeserializeOwned;
use std::collections::HashMap;
use std::fmt::Debug;
use std::io::Write;
use std::os::fd::OwnedFd;
use std::path::Path;
use std::sync::Arc;
use std::sync::mpsc::Sender;
use std::time::{Duration, Instant};
use zbus::wire::serialized::Context;
use zbus::wire::{LE, OwnedVariant, Type, to_bytes};

/// How long a person may leave the dialog open before the request counts as unanswered.
const DIALOG_TIMEOUT: Duration = Duration::from_secs(300);
/// How often a lock is looked for meanwhile.
const LOCK_LOOK: Duration = Duration::from_millis(500);
/// How long the portal may take to hand the clipboard over. Its owner's own time to write comes after that.
const CLIPBOARD_ANSWER: Duration = Duration::from_secs(1);

pub(crate) enum InputOp {
    Motion { node_id: u32, x: f64, y: f64 },
    Button { code: i32, down: bool },
    Wheel { dx: i32, dy: i32 },
    Smooth { dx: f64, dy: f64, finish: bool },
    Key { keysym: i32, down: bool },
    /// A key by its place on the keyboard.
    KeyCode { code: i32, down: bool },
}

pub(crate) enum Command {
    /// Finds out what the portal offers, and restores a session a person granted earlier.
    Prepare,
    StartSession,
    Input(InputOp, Sender<Result<(), String>>),
    ReadClipboard(Sender<PreviousClipboard>),
    /// Offers text; each transfer that finishes is reported on the channel.
    Offer(Vec<u8>, Sender<Result<(), String>>, Sender<()>),
    /// Puts text back, or empties the selection for `None`.
    RestoreClipboard(Option<Vec<u8>>, Sender<Result<(), String>>),
    /// The PipeWire side lost a stream, so the session is no use any more.
    StreamLost(String),
    /// The desktop took away a stream it shared.
    SharingEnded,
    /// A clipboard writer thread finished.
    TransferDone(u32, bool),
    HintDone(u32, bool),
    SessionClosed,
    /// The backend is gone: close the session and end this thread.
    Shutdown,
    Transfer(String, u32),
    OwnerChanged { mime_types: Vec<String>, is_owner: bool },
}

/// The session a person granted.
enum Live {
    Full(Box<FullSession>),
    /// The screen alone.
    Screen {
        session: Arc<Session<Screencast>>,
        /// Closing this ends the signal thread.
        _signals: async_channel::Sender<()>,
        pipewire: PipewireHandle,
    },
}

/// Input and the clipboard, with the screen except in a test.
struct FullSession {
    proxy: RemoteDesktop,
    clipboard: Arc<Clipboard>,
    session: Arc<Session<RemoteDesktop>>,
    /// Closing this ends the signal thread.
    _signals: async_channel::Sender<()>,
    clipboard_enabled: bool,
    offered: Option<Vec<u8>>,
    /// Told when a transfer of what is offered finishes.
    transfers_done: Option<Sender<()>>,
    /// Formats the current owner offers, from the last owner-change signal.
    owner_formats: Option<Vec<String>>,
    /// This session holds the selection, as far as the signals say.
    is_owner: bool,
    pipewire: Option<PipewireHandle>,
}

pub(crate) fn run(shared: &Arc<Shared>, commands: &async_channel::Receiver<Command>) {
    async_io::block_on(actor(shared, commands));
}

async fn actor(shared: &Arc<Shared>, commands: &async_channel::Receiver<Command>) {
    let mut live: Option<Live> = None;
    while let Ok(command) = commands.recv().await {
        // The session its own commands need.
        let full = match &mut live {
            Some(Live::Full(session)) => Some(&mut **session),
            _ => None,
        };
        match command {
            Command::Prepare => {
                let token = match find_portal(shared).await {
                    Ok(Portal::RemoteDesktop(_)) => shared.token_path.clone(),
                    Ok(Portal::Screen) => shared.screen_token_path(),
                    // The first use finds out again.
                    Err(_) => continue,
                };
                if token.exists() {
                    shared.request_session();
                }
            }
            Command::StartSession => {
                if live.is_some() {
                    continue;
                }
                match start_session(shared).await {
                    Ok(session) => live = Some(session),
                    Err(status) => shared.state.lock().unwrap().status = status,
                }
            }
            Command::StreamLost(reason) => {
                if let Some(session) = live.take() {
                    close(session).await;
                    end_session(shared, Status::Denied { at: Instant::now(), reason });
                }
            }
            Command::SharingEnded => {
                if let Some(session) = live.take() {
                    close(session).await;
                    end_session(shared, Status::NotRequested);
                }
            }
            Command::Shutdown => {
                if let Some(session) = live.take() {
                    close(session).await;
                }
                return;
            }
            Command::SessionClosed => {
                if live.take().is_some() {
                    end_session(shared, Status::NotRequested);
                }
            }
            Command::Input(op, reply) => {
                let result = match full {
                    Some(session) => send_input(session, op).await.map_err(|error| error.to_string()),
                    None => Err("no portal session".into()),
                };
                let _ = reply.send(result);
            }
            Command::ReadClipboard(reply) => match full {
                Some(session) => read_clipboard(session, reply).await,
                None => {
                    let _ = reply.send(PreviousClipboard::Unrestorable("no portal session".into()));
                }
            },
            Command::Offer(text, reply, done) => {
                let result = match full {
                    Some(session) if session.clipboard_enabled => {
                        let outcome = session.clipboard.set_selection(&*session.session, SetSelectionOptions::default().set_mime_types(clipboard::formats(true))).await;
                        if outcome.is_ok() {
                            session.offered = Some(text);
                            session.transfers_done = Some(done);
                            session.is_owner = true;
                        }
                        outcome.map_err(|error| error.to_string())
                    }
                    Some(_) => Err("the portal session has no clipboard access".into()),
                    None => Err("no portal session".into()),
                };
                let _ = reply.send(result);
            }
            Command::RestoreClipboard(data, reply) => {
                let result = match full {
                    // Someone else copied during the paste, and that is what stays.
                    Some(session) if !session.is_owner => Err(clipboard::TAKEN.into()),
                    Some(session) => {
                        session.transfers_done = None;
                        let mime_types: &[&str] = if data.is_some() { clipboard::formats(false) } else { &[] };
                        session.is_owner = data.is_some();
                        session.offered = data;
                        session.clipboard.set_selection(&*session.session, SetSelectionOptions::default().set_mime_types(mime_types)).await.map_err(|error| error.to_string())
                    }
                    None => Err("no portal session".into()),
                };
                let _ = reply.send(result);
            }
            // A clipboard manager reading the hint says nothing about the target having read the text.
            Command::HintDone(serial, success) => {
                if let Some(session) = full {
                    let _ = session.clipboard.selection_write_done(&*session.session, serial, success).await;
                }
            }
            Command::TransferDone(serial, success) => {
                if let Some(session) = full {
                    let _ = session.clipboard.selection_write_done(&*session.session, serial, success).await;
                    if let Some(done) = &session.transfers_done {
                        let _ = done.send(());
                    }
                }
            }
            Command::Transfer(mime_type, serial) => {
                if let Some(session) = full {
                    serve_transfer(shared, session, &mime_type, serial).await;
                }
            }
            Command::OwnerChanged { mime_types, is_owner } => {
                // KDE also signals an empty list around this session's own changes, which says nothing
                // about another owner, so only a list with formats counts.
                if let Some(session) = full {
                    if is_owner {
                        session.is_owner = true;
                    } else if !mime_types.is_empty() {
                        session.owner_formats = Some(mime_types);
                        session.is_owner = false;
                    }
                }
            }
        }
    }
}

/// Forwards the session's signals to the actor from a thread that lives as long as the returned
/// sender. The subscriptions exist before this returns, so no signal after that point is missed.
fn forward_signals<T: IsScreencastSession + Send + Sync + 'static>(session: Arc<Session<T>>, clipboard: Option<Arc<Clipboard>>, commands: async_channel::Sender<Command>) -> async_channel::Sender<()> {
    let (stop, stopped) = async_channel::bounded::<()>(1);
    let (subscribed, wait_subscribed) = std::sync::mpsc::channel();
    let spawned = std::thread::Builder::new().name("portal-signals".into()).spawn(move || {
        async_io::block_on(async {
            // Clipboard signals arrive for every session on the shared bus connection.
            let ours = format!("{session:?}");
            let mine = |other: &Session<RemoteDesktop>| format!("{other:?}") == ours;
            let mut streams: Vec<LocalBoxStream<'_, Command>> = Vec::new();
            if let Ok(closed) = session.receive_closed().await {
                streams.push(closed.map(|_| Command::SessionClosed).boxed_local());
            }
            if let Some(clipboard) = &clipboard
                && let Ok(transfers) = clipboard.receive_selection_transfer::<RemoteDesktop>().await
            {
                let mine = &mine;
                streams.push(transfers.filter_map(move |(from, mime_type, serial)| futures_util::future::ready(mine(&from).then_some(Command::Transfer(mime_type, serial)))).boxed_local());
            }
            if let Some(clipboard) = &clipboard
                && let Ok(owners) = clipboard.receive_selection_owner_changed::<RemoteDesktop>().await
            {
                let mine = &mine;
                streams.push(
                    owners
                        .filter_map(move |(from, change)| {
                            futures_util::future::ready(mine(&from).then(|| Command::OwnerChanged { mime_types: change.mime_types().to_vec(), is_owner: change.session_is_owner().unwrap_or(false) }))
                        })
                        .boxed_local(),
                );
            }
            let _ = subscribed.send(());
            let mut merged = select_all(streams);
            loop {
                let next = merged.next();
                let stop_waiting = stopped.recv();
                futures_util::pin_mut!(next, stop_waiting);
                match futures_util::future::select(next, stop_waiting).await {
                    Either::Left((Some(command), _)) => {
                        if commands.send(command).await.is_err() {
                            return;
                        }
                    }
                    _ => return,
                }
            }
        });
    });
    if spawned.is_ok() {
        let _ = wait_subscribed.recv_timeout(Duration::from_secs(5));
    }
    stop
}

fn end_session(shared: &Shared, status: Status) {
    let mut state = shared.state.lock().unwrap();
    state.status = status;
    state.ended_at = Some(Instant::now());
    state.clipboard_enabled = false;
    state.generation += 1;
    drop(state);
    // It lasts only as long as the person shares the screen.
    shared.end_direct_control();
}

async fn close(session: Live) {
    match session {
        Live::Full(session) => {
            drop(session.pipewire);
            let _ = session.session.close().await;
        }
        Live::Screen { session, pipewire, .. } => {
            drop(pipewire);
            let _ = session.close().await;
        }
    }
}

/// What the desktop's portal has for this program.
enum Portal {
    /// Screen, input and clipboard in one session.
    RemoteDesktop(RemoteDesktop),
    /// The screen alone.
    Screen,
}

const INPUT_DEVICES: DeviceType = DeviceType::KEYBOARD.union(DeviceType::POINTER);

/// KDE and GNOME have the full portal, so whatever goes wrong with it there is an error to report and never a reason to
/// do without it.
pub(super) fn always_takes_input(kind: SessionKind) -> bool {
    kind == SessionKind::InputOnly || crate::linux::desktop_is("KDE") || crate::linux::desktop_is("GNOME")
}

/// Goes by what the portal answers, not by the desktop's name, and records how input works here.
async fn find_portal(shared: &Shared) -> ashpd::Result<Portal> {
    let always = always_takes_input(shared.kind);
    let proxy = match RemoteDesktop::new().await {
        Err(error) if !always && is_missing(&error) => None,
        proxy => Some(proxy?),
    };
    let found = match proxy {
        Some(proxy) if always || proxy.available_device_types().await?.contains(INPUT_DEVICES) => Portal::RemoteDesktop(proxy),
        _ => Portal::Screen,
    };
    let input = match &found {
        Portal::RemoteDesktop(_) => InputPath::Portal,
        Portal::Screen if direct::offered() => InputPath::Compositor,
        Portal::Screen => InputPath::None,
    };
    shared.state.lock().unwrap().input = input;
    Ok(found)
}

/// Whether the portal has no such interface. `ashpd` means to say so itself, but `zbus` reads the properties while the
/// proxy is built and so fails first, with the portal's own answer.
fn is_missing(error: &ashpd::Error) -> bool {
    use zbus::fdo::Error::{InvalidArgs, UnknownInterface};
    match error {
        ashpd::Error::PortalNotFound(_) => true,
        ashpd::Error::Zbus(zbus::Error::FDO(answer)) => matches!(**answer, InvalidArgs(_) | UnknownInterface(_)),
        _ => false,
    }
}

fn unavailable(error: ashpd::Error) -> Status {
    let hint = if crate::linux::desktop_is("GNOME") { ". If this stays so, sign out of the desktop and in again" } else { "" };
    Status::Unavailable { at: Instant::now(), reason: format!("The desktop portal is unavailable: {error}{hint}") }
}

fn denied(reason: impl Into<String>) -> Status {
    Status::Denied { at: Instant::now(), reason: reason.into() }
}

async fn start_session(shared: &Arc<Shared>) -> Result<Live, Status> {
    match find_portal(shared).await.map_err(unavailable)? {
        Portal::RemoteDesktop(proxy) => start_full(shared, proxy).await.map(|session| Live::Full(Box::new(session))),
        Portal::Screen => start_screen(shared).await,
    }
}

async fn start_full(shared: &Arc<Shared>, proxy: RemoteDesktop) -> Result<FullSession, Status> {
    let screencast = Screencast::new().await.map_err(unavailable)?;
    let clipboard = Clipboard::new().await.map_err(unavailable)?;
    let session = proxy.create_session(Default::default()).await.map_err(unavailable)?;

    let token = read_token(&shared.token_path);
    let selected_devices = proxy
        .select_devices(
            &session,
            SelectDevicesOptions::default()
                .set_devices(INPUT_DEVICES)
                .set_persist_mode(PersistMode::ExplicitlyRevoked)
                .set_restore_token(token.as_deref()),
        )
        .await;
    if let Err(error) = selected_devices {
        let _ = session.close().await;
        if forget_refused_token(&error, token.as_deref(), &shared.token_path) {
            return Box::pin(start_full(shared, proxy)).await;
        }
        return Err(unavailable(error));
    }
    if shared.kind == SessionKind::Full {
        let sources = screencast.select_sources(&session, monitors()).await.map_err(unavailable);
        closed(&session, sources).await?;
    }
    // Optional: a desktop without the clipboard portal still has capture and input.
    let clipboard_requested = clipboard.request(&session, Default::default()).await.is_ok();

    let options = StartOptions::default();
    let question = question(&proxy, &options);
    let selected = closed(&session, answer(shared, question, proxy.start(&session, None, options)).await).await?;
    let granted = selected.devices().contains(INPUT_DEVICES);
    // Remembering a lesser grant would restore it without asking, so the person could never add to it.
    keep_token(&shared.token_path, selected.restore_token().filter(|_| granted));
    if !granted {
        let _ = session.close().await;
        let hint = if crate::linux::desktop_is("GNOME") { "; turn on \"Allow Remote Interaction\" in the permission dialog" } else { "" };
        return Err(denied(format!("keyboard and pointer access were not both granted{hint}")));
    }
    let streams = portal_streams(selected.streams());
    let pipewire = if shared.kind == SessionKind::Full {
        let started = start_pipewire(shared, &screencast, &session, &streams).await;
        Some(closed(&session, started).await?)
    } else {
        None
    };

    let clipboard_enabled = clipboard_requested && selected.is_clipboard_enabled();
    begin_session(shared, streams, clipboard_enabled);
    let (session, clipboard) = (Arc::new(session), Arc::new(clipboard));
    let signals = forward_signals(session.clone(), Some(clipboard.clone()), shared.commands.clone());
    Ok(FullSession { proxy, clipboard, session, _signals: signals, clipboard_enabled, offered: None, transfers_done: None, owner_formats: None, is_owner: false, pipewire })
}

async fn start_screen(shared: &Arc<Shared>) -> Result<Live, Status> {
    let screencast = Screencast::new().await.map_err(unavailable)?;
    let session = screencast.create_session(Default::default()).await.map_err(unavailable)?;

    let token_path = shared.screen_token_path();
    let token = read_token(&token_path);
    let options = monitors().set_persist_mode(PersistMode::ExplicitlyRevoked).set_restore_token(token.as_deref());
    if let Err(error) = screencast.select_sources(&session, options).await {
        let _ = session.close().await;
        if forget_refused_token(&error, token.as_deref(), &token_path) {
            return Box::pin(start_screen(shared)).await;
        }
        return Err(unavailable(error));
    }
    let options = StartCastOptions::default();
    let question = question(&screencast, &options);
    let selected = closed(&session, answer(shared, question, screencast.start(&session, None, options)).await).await?;
    keep_token(&token_path, selected.restore_token());
    let streams = portal_streams(selected.streams());
    let started = start_pipewire(shared, &screencast, &session, &streams).await;
    let pipewire = closed(&session, started).await?;

    begin_session(shared, streams, false);
    let session = Arc::new(session);
    let signals = forward_signals(session.clone(), None, shared.commands.clone());
    Ok(Live::Screen { session, _signals: signals, pipewire })
}

fn monitors() -> SelectSourcesOptions {
    SelectSourcesOptions::default().set_sources(SourceType::MONITOR).set_multiple(true).set_cursor_mode(CursorMode::EMBEDDED)
}

/// A dialog on the screen. The library hands its request out only once it is answered, so taking it back needs the path
/// that the portal's specification gives it.
struct Question {
    connection: zbus::Connection,
    path: Option<String>,
}

fn question(proxy: &zbus::Proxy<'_>, options: &(impl Serialize + Type)) -> Question {
    let connection = proxy.connection().clone();
    let path = connection.unique_name().and_then(|sender| request_path(sender, options));
    Question { connection, path }
}

fn request_path(sender: &str, options: &(impl Serialize + Type)) -> Option<String> {
    let bytes = to_bytes(Context::new(LE, 0), options).ok()?;
    let (mut fields, _): (HashMap<String, OwnedVariant>, _) = bytes.deserialize().ok()?;
    let token: String = fields.remove("handle_token")?.try_into().ok()?;
    Some(format!("/org/freedesktop/portal/desktop/request/{}/{token}", sender.trim_start_matches(':').replace('.', "_")))
}

impl Question {
    async fn withdraw(self) {
        if let Some(path) = self.path {
            // The person may be answering at this very moment, and then there is nothing to close.
            let _ = self.connection.call_method(Some("org.freedesktop.portal.Desktop"), path, Some("org.freedesktop.portal.Request"), "Close", &()).await;
        }
    }
}

/// Waits for the person's answer to the dialog that starting a session shows.
///
/// On GNOME the question does not outlive a lock, and is asked again after it: an answer to the old dialog crashes
/// GNOME 51's part of the portal, and then no program can share the screen until the next sign-in.
async fn answer<T: DeserializeOwned + Type + Debug>(shared: &Shared, question: Question, start: impl Future<Output = ashpd::Result<Request<T>>>) -> Result<T, Status> {
    let given_up = async {
        let asked = Instant::now();
        loop {
            async_io::Timer::after(LOCK_LOOK).await;
            if asked.elapsed() >= DIALOG_TIMEOUT {
                return denied("the permission dialog was not answered");
            }
            if crate::linux::desktop_is("GNOME") && shared.lock.is_locked() {
                shared.state.lock().unwrap().ask_after_lock = true;
                return Status::NotRequested;
            }
        }
    };
    futures_util::pin_mut!(start);
    futures_util::pin_mut!(given_up);
    let request = match futures_util::future::select(start, given_up).await {
        Either::Left((request, _)) => request.map_err(|error| denied(error.to_string()))?,
        Either::Right((status, _)) => {
            question.withdraw().await;
            return Err(status);
        }
    };
    request.response().map_err(|error| match error {
        ashpd::Error::Response(ashpd::desktop::ResponseError::Cancelled) => denied("the request was cancelled in the permission dialog"),
        other => denied(other.to_string()),
    })
}

fn portal_streams(streams: &[Stream]) -> Vec<PortalStream> {
    streams
        .iter()
        .enumerate()
        .map(|(index, stream)| {
            let (x, y) = stream.position().unwrap_or((0, 0));
            PortalStream {
                node_id: stream.pipe_wire_node_id(),
                // KDE's portal gives no stream id, and a node id changes with every session. The
                // position stays while the layout does, which is what a display id has to mean.
                id: stream.id().map_or_else(|| format!("display-{index}-{x}-{y}"), str::to_owned),
                x,
                y,
                logical: stream.size().and_then(|(width, height)| Some((u32::try_from(width).ok()?, u32::try_from(height).ok()?))),
                output: stream.mapping_id().map(str::to_owned),
            }
        })
        .collect()
}

async fn start_pipewire<T: IsScreencastSession>(shared: &Shared, screencast: &Screencast, session: &Session<T>, streams: &[PortalStream]) -> Result<PipewireHandle, Status> {
    if streams.is_empty() {
        return Err(denied("no screen was selected"));
    }
    let fd: OwnedFd = screencast.open_pipe_wire_remote(session, Default::default()).await.map_err(unavailable)?;
    PipewireHandle::start(fd, None, streams.iter().map(|stream| stream.node_id).collect(), shared.frames.clone(), shared.commands.clone())
        .map_err(|reason| Status::Unavailable { at: Instant::now(), reason: format!("PipeWire could not start: {reason}") })
}

fn begin_session(shared: &Shared, streams: Vec<PortalStream>, clipboard_enabled: bool) {
    let mut state = shared.state.lock().unwrap();
    state.status = Status::Granted(streams);
    state.clipboard_enabled = clipboard_enabled;
    state.generation += 1;
}

/// ashpd's `Session` has no `Drop`: one left behind by an early return stays on the shared bus connection, with
/// whatever the person granted it, so every failure after `create_session` closes it.
async fn closed<S: IsScreencastSession, T>(session: &Session<S>, result: Result<T, Status>) -> Result<T, Status> {
    if result.is_err() {
        let _ = session.close().await;
    }
    result
}

/// A damaged token is refused outright. It is only ever a request, so it goes, and the person is asked again. True only
/// once it is gone, so that this happens once.
fn forget_refused_token(error: &ashpd::Error, token: Option<&str>, path: &Path) -> bool {
    token.is_some() && token_refused(error) && std::fs::remove_file(path).is_ok()
}

/// Every Start replaces the previous token; a stale one must not survive.
fn keep_token(path: &Path, token: Option<&str>) {
    match token {
        Some(token) => write_token(path, token),
        None => {
            let _ = std::fs::remove_file(path);
        }
    }
}

/// Whether the portal refused the token itself. Any other failure says nothing about it: at logout the
/// portal can go before this process does, and that must not cost the person their grant.
fn token_refused(error: &ashpd::Error) -> bool {
    matches!(error, ashpd::Error::Portal(ashpd::PortalError::InvalidArgument(_)))
}

async fn send_input(session: &FullSession, op: InputOp) -> ashpd::Result<()> {
    let (proxy, handle) = (&session.proxy, &session.session);
    match op {
        InputOp::Motion { node_id, x, y } => proxy.notify_pointer_motion_absolute(handle, node_id, x, y, Default::default()).await,
        InputOp::Button { code, down } => proxy.notify_pointer_button(handle, code, key_state(down), Default::default()).await,
        InputOp::Wheel { dx, dy } => {
            if dy != 0 {
                proxy.notify_pointer_axis_discrete(handle, Axis::Vertical, dy, Default::default()).await?;
            }
            if dx != 0 {
                proxy.notify_pointer_axis_discrete(handle, Axis::Horizontal, dx, Default::default()).await?;
            }
            Ok(())
        }
        InputOp::Smooth { dx, dy, finish } => proxy.notify_pointer_axis(handle, dx, dy, ashpd::desktop::remote_desktop::NotifyPointerAxisOptions::default().set_finish(finish)).await,
        InputOp::Key { keysym, down } => proxy.notify_keyboard_keysym(handle, keysym, key_state(down), Default::default()).await,
        InputOp::KeyCode { code, down } => proxy.notify_keyboard_keycode(handle, code, key_state(down), Default::default()).await,
    }
}

fn key_state(down: bool) -> KeyState {
    if down { KeyState::Pressed } else { KeyState::Released }
}

async fn read_clipboard(session: &FullSession, reply: Sender<PreviousClipboard>) {
    let formats = session.owner_formats.clone();
    if !session.clipboard_enabled {
        let _ = reply.send(PreviousClipboard::Unrestorable("the portal session has no clipboard access, so nothing was restored".into()));
        return;
    }
    // Text this session already holds is here. Asking the portal for it would also deadlock
    // xdg-desktop-portal-kde 6.6, which then waits on its own thread for this session's reply.
    if session.is_owner
        && let Some(text) = &session.offered
    {
        let _ = reply.send(PreviousClipboard::Text { text: text.clone(), lost_formats: Vec::new() });
        return;
    }
    // Without an owner-change signal yet, the formats are unknown, so the standard text one is tried.
    let chosen = formats.map_or(Ok((clipboard::USUAL_FORMAT, Vec::new())), |formats| clipboard::choose_format(&formats));
    let (mime_type, lost_formats) = match chosen {
        Ok(chosen) => chosen,
        Err(previous) => {
            let _ = reply.send(previous);
            return;
        }
    };
    // xdg-desktop-portal-kde answers a format the clipboard lacks with nothing at all, so with an empty clipboard and no
    // signal yet the wait would never end.
    let read = session.clipboard.selection_read(&*session.session, mime_type);
    let too_long = async_io::Timer::after(CLIPBOARD_ANSWER);
    futures_util::pin_mut!(read);
    match futures_util::future::select(read, too_long).await {
        Either::Left((Err(_), _)) | Either::Right(_) => {
            // The signal may simply not have come yet; an empty read is the honest result.
            let _ = reply.send(PreviousClipboard::Empty);
        }
        Either::Left((Ok(fd), _)) => {
            let thread = std::thread::Builder::new().name("portal-clipboard-read".into()).spawn(move || {
                let _ = reply.send(clipboard::read_bounded(fd.into(), lost_formats));
            });
            drop(thread);
        }
    }
}

async fn serve_transfer(shared: &Arc<Shared>, session: &FullSession, mime_type: &str, serial: u32) {
    let contents = session.offered.as_deref().and_then(|text| clipboard::contents_for(mime_type, text, session.transfers_done.is_some()));
    if let Some(contents) = contents
        && let Ok(fd) = session.clipboard.selection_write(&*session.session, serial).await
    {
        let commands = shared.commands.clone();
        clipboard::write_in_background(fd.into(), contents.data, move |success| {
            let _ = commands.try_send(if contents.is_text { Command::TransferDone(serial, success) } else { Command::HintDone(serial, success) });
        });
        return;
    }
    let _ = session.clipboard.selection_write_done(&*session.session, serial, false).await;
}

fn read_token(path: &Path) -> Option<String> {
    std::fs::read_to_string(path).ok().map(|token| token.trim().to_owned()).filter(|token| !token.is_empty())
}

/// Replaces the token atomically, readable by this user only.
fn write_token(path: &Path, token: &str) {
    use std::os::unix::fs::OpenOptionsExt;
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let temporary = path.with_extension("tmp");
    let written = std::fs::OpenOptions::new()
        .write(true)
        .create(true)
        .truncate(true)
        .mode(0o600)
        .open(&temporary)
        .and_then(|mut file| file.write_all(token.as_bytes()).and_then(|()| file.sync_all()))
        .and_then(|()| std::fs::rename(&temporary, path));
    if written.is_err() {
        // Without a stored token the next start asks again, which is the safe direction.
        let _ = std::fs::remove_file(&temporary);
    }
}

#[cfg(test)]
mod tests {
    use super::{StartCastOptions, StartOptions, is_missing, request_path, token_refused};

    /// The library keeps the token to itself, so an update of it must not lose it unseen.
    #[test]
    fn an_open_question_has_the_path_the_portal_gives_it() {
        for path in [request_path(":1.42", &StartOptions::default()), request_path(":1.42", &StartCastOptions::default())] {
            let path = path.expect("the token is in the options");
            let token = path.strip_prefix("/org/freedesktop/portal/desktop/request/1_42/").expect(&path);
            assert!(token.len() > 8 && token.chars().all(|c| c.is_ascii_alphanumeric() || c == '_'), "{path}");
        }
    }

    /// The first is how Hyprland's portal and `zbus` really answer.
    #[test]
    fn a_portal_without_remote_desktop_is_known_from_one_that_fails() {
        let answer = |error: zbus::fdo::Error| ashpd::Error::from(error);
        assert!(is_missing(&answer(zbus::fdo::Error::InvalidArgs("No such interface “org.freedesktop.portal.RemoteDesktop”".into()))));
        assert!(!is_missing(&answer(zbus::fdo::Error::ServiceUnknown("the portal is not running".into()))));
        assert!(!is_missing(&answer(zbus::fdo::Error::NoReply("it took too long".into()))));
    }

    #[test]
    fn only_a_refusal_of_the_token_costs_the_grant() {
        assert!(token_refused(&ashpd::Error::Portal(ashpd::PortalError::InvalidArgument("Restore token is not a valid UUID string".into()))));
        assert!(!token_refused(&ashpd::Error::Zbus(zbus::Error::InvalidReply)), "a portal that has gone says nothing about the token");
        assert!(!token_refused(&ashpd::Error::Portal(ashpd::PortalError::Failed("unavailable".into()))));
        assert!(!token_refused(&ashpd::Error::NoResponse));
    }
}