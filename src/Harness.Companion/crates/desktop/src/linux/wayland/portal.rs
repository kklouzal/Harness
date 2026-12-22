//! The thread that talks to the portal. It owns the session and serializes every request, so input
//! stays ordered. Requests that can wait on another application, such as clipboard transfers, run on
//! their own short-lived threads and report back here.
use super::pipewire_thread::PipewireHandle;
use super::{PortalStream, SessionKind, Shared, Status};
use ashpd::desktop::clipboard::{Clipboard, SetSelectionOptions};
use ashpd::desktop::remote_desktop::{Axis, DeviceType, KeyState, RemoteDesktop, SelectDevicesOptions};
use ashpd::desktop::screencast::{CursorMode, Screencast, SelectSourcesOptions, SourceType};
use ashpd::desktop::{PersistMode, Session};
use ashpd::enumflags2::BitFlags;
use futures_util::StreamExt;
use futures_util::stream::{LocalBoxStream, select_all};
use std::io::{Read, Write};
use std::os::fd::OwnedFd;
use std::path::Path;
use std::sync::Arc;
use std::sync::mpsc::Sender;
use std::time::{Duration, Instant};

/// How long a person may leave the dialog open before the request counts as unanswered.
const DIALOG_TIMEOUT: Duration = Duration::from_secs(300);
/// Previous clipboard contents larger than this are not kept.
const MAX_RESTORE_BYTES: usize = 4 * 1024 * 1024;
const CLIPBOARD_READ_TIMEOUT: Duration = Duration::from_secs(1);
const TEXT_MIME_TYPES: [&str; 3] = ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING"];
/// KDE's marker for text a clipboard manager must not keep. Offered only with pasted text, so a tool's
/// text stays out of history, and history's newest entry stays the person's own.
const SECRET_HINT_MIME_TYPE: &str = "x-kde-passwordManagerHint";
const PASTE_MIME_TYPES: [&str; 4] = ["text/plain;charset=utf-8", "text/plain", "UTF8_STRING", SECRET_HINT_MIME_TYPE];

pub(crate) enum InputOp {
    Motion { node_id: u32, x: f64, y: f64 },
    Button { code: i32, down: bool },
    Wheel { dx: i32, dy: i32 },
    Smooth { dx: f64, dy: f64 },
    Key { keysym: i32, down: bool },
}

/// What the clipboard held before a paste.
pub(crate) enum PreviousClipboard {
    Empty,
    Text { text: Vec<u8>, lost_formats: Vec<String> },
    Unrestorable(String),
}

pub(crate) enum Command {
    StartSession,
    Input(InputOp, Sender<Result<(), String>>),
    ReadClipboard(Sender<PreviousClipboard>),
    /// Offers text; each transfer that finishes is reported on the channel.
    Offer(Vec<u8>, Sender<Result<(), String>>, Sender<()>),
    /// Puts text back, or empties the selection for `None`.
    RestoreClipboard(Option<Vec<u8>>, Sender<Result<(), String>>),
    /// The PipeWire side lost a stream, so the session is no use any more.
    StreamLost(String),
    /// A clipboard writer thread finished.
    TransferDone(u32, bool),
    HintDone(u32, bool),
    SessionClosed,
    /// The backend is gone: close the session and end this thread.
    Shutdown,
    Transfer(String, u32),
    OwnerChanged { mime_types: Vec<String>, is_owner: bool },
}

struct Live {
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
        match command {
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
            Command::Shutdown => {
                if let Some(session) = live.take() {
                    close(session).await;
                }
                return;
            }
            Command::SessionClosed => {
                if let Some(session) = live.take() {
                    drop(session.pipewire);
                    end_session(shared, Status::NotRequested);
                }
            }
            Command::Input(op, reply) => {
                let result = match &live {
                    Some(session) => send_input(session, op).await.map_err(|error| error.to_string()),
                    None => Err("no portal session".into()),
                };
                let _ = reply.send(result);
            }
            Command::ReadClipboard(reply) => match &live {
                Some(session) => read_clipboard(session, reply).await,
                None => {
                    let _ = reply.send(PreviousClipboard::Unrestorable("no portal session".into()));
                }
            },
            Command::Offer(text, reply, done) => {
                let result = match &mut live {
                    Some(session) if session.clipboard_enabled => {
                        let outcome = session.clipboard.set_selection(&*session.session, SetSelectionOptions::default().set_mime_types(&PASTE_MIME_TYPES)).await;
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
                let result = match &mut live {
                    // Someone else copied during the paste, and that is what stays.
                    Some(session) if !session.is_owner => Err("something else took the clipboard during the paste".into()),
                    Some(session) => {
                        session.transfers_done = None;
                        let mime_types: &[&str] = if data.is_some() { &TEXT_MIME_TYPES } else { &[] };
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
                if let Some(session) = &live {
                    let _ = session.clipboard.selection_write_done(&*session.session, serial, success).await;
                }
            }
            Command::TransferDone(serial, success) => {
                if let Some(session) = &live {
                    let _ = session.clipboard.selection_write_done(&*session.session, serial, success).await;
                    if let Some(done) = &session.transfers_done {
                        let _ = done.send(());
                    }
                }
            }
            Command::Transfer(mime_type, serial) => {
                if let Some(session) = &live {
                    serve_transfer(shared, session, &mime_type, serial).await;
                }
            }
            Command::OwnerChanged { mime_types, is_owner } => {
                // KDE also signals an empty list around this session's own changes, which says nothing
                // about another owner, so only a list with formats counts.
                if let Some(session) = &mut live {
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
fn forward_signals(session: Arc<Session<RemoteDesktop>>, clipboard: Arc<Clipboard>, commands: async_channel::Sender<Command>) -> async_channel::Sender<()> {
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
            if let Ok(transfers) = clipboard.receive_selection_transfer::<RemoteDesktop>().await {
                let mine = &mine;
                streams.push(transfers.filter_map(move |(from, mime_type, serial)| futures_util::future::ready(mine(&from).then_some(Command::Transfer(mime_type, serial)))).boxed_local());
            }
            if let Ok(owners) = clipboard.receive_selection_owner_changed::<RemoteDesktop>().await {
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
                    futures_util::future::Either::Left((Some(command), _)) => {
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
    state.clipboard_enabled = false;
    state.generation += 1;
}

async fn close(session: Live) {
    drop(session.pipewire);
    let _ = session.session.close().await;
}

async fn start_session(shared: &Arc<Shared>) -> Result<Live, Status> {
    let unavailable = |error: ashpd::Error| Status::Unavailable { at: Instant::now(), reason: format!("The desktop portal is unavailable: {error}") };
    let denied = |reason: String| Status::Denied { at: Instant::now(), reason };

    let proxy = RemoteDesktop::new().await.map_err(unavailable)?;
    let screencast = Screencast::new().await.map_err(unavailable)?;
    let clipboard = Clipboard::new().await.map_err(unavailable)?;
    let session = proxy.create_session(Default::default()).await.map_err(unavailable)?;

    let token = read_token(&shared.token_path);
    let selected_devices = proxy
        .select_devices(
            &session,
            SelectDevicesOptions::default()
                .set_devices(DeviceType::Keyboard | DeviceType::Pointer)
                .set_persist_mode(PersistMode::ExplicitlyRevoked)
                .set_restore_token(token.as_deref()),
        )
        .await;
    if let Err(error) = selected_devices {
        // A damaged token is refused outright. It is only ever a request, so it goes, and the person
        // is asked again. Removing it first means this happens once.
        if token.is_some() && token_refused(&error) && std::fs::remove_file(&shared.token_path).is_ok() {
            let _ = session.close().await;
            return Box::pin(start_session(shared)).await;
        }
        let _ = session.close().await;
        return Err(unavailable(error));
    }
    if shared.kind == SessionKind::Full {
        let sources = screencast
            .select_sources(
                &session,
                SelectSourcesOptions::default().set_sources(BitFlags::from(SourceType::Monitor)).set_multiple(true).set_cursor_mode(CursorMode::Embedded),
            )
            .await
            .map_err(unavailable);
        closed(&session, sources).await?;
    }
    // Optional: a desktop without the clipboard portal still has capture and input.
    let clipboard_requested = clipboard.request(&session, Default::default()).await.is_ok();

    let request = proxy.start(&session, None, Default::default());
    let timeout = async {
        async_io::Timer::after(DIALOG_TIMEOUT).await;
    };
    let request = {
        futures_util::pin_mut!(request);
        futures_util::pin_mut!(timeout);
        match futures_util::future::select(request, timeout).await {
            futures_util::future::Either::Left((request, _)) => closed(&session, request.map_err(|error| denied(error.to_string()))).await?,
            futures_util::future::Either::Right(_) => {
                let _ = session.close().await;
                return Err(denied("the permission dialog was not answered".into()));
            }
        }
    };
    let selected = request.response().map_err(|error| match error {
        ashpd::Error::Response(ashpd::desktop::ResponseError::Cancelled) => denied("the request was cancelled in the permission dialog".into()),
        other => denied(other.to_string()),
    });
    let selected = closed(&session, selected).await?;

    // Every Start replaces the previous token; a stale one must not survive.
    if let Some(token) = selected.restore_token() {
        write_token(&shared.token_path, token);
    } else {
        let _ = std::fs::remove_file(&shared.token_path);
    }
    let required = DeviceType::Keyboard | DeviceType::Pointer;
    if !selected.devices().contains(required) {
        let _ = session.close().await;
        return Err(denied("keyboard and pointer access were not both granted".into()));
    }
    let streams: Vec<PortalStream> = selected
        .streams()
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
            }
        })
        .collect();
    let pipewire = if shared.kind == SessionKind::Full {
        if streams.is_empty() {
            let _ = session.close().await;
            return Err(denied("no screen was selected".into()));
        }
        let fd = screencast.open_pipe_wire_remote(&session, Default::default()).await.map_err(unavailable);
        let fd: OwnedFd = closed(&session, fd).await?;
        let started = PipewireHandle::start(fd, None, streams.iter().map(|stream| stream.node_id).collect(), shared.frames.clone(), shared.commands.clone())
            .map_err(|reason| Status::Unavailable { at: Instant::now(), reason: format!("PipeWire could not start: {reason}") });
        Some(closed(&session, started).await?)
    } else {
        None
    };

    let clipboard_enabled = clipboard_requested && selected.is_clipboard_enabled();
    {
        let mut state = shared.state.lock().unwrap();
        state.status = Status::Granted(streams);
        state.clipboard_enabled = clipboard_enabled;
        state.generation += 1;
    }
    let (session, clipboard) = (Arc::new(session), Arc::new(clipboard));
    let signals = forward_signals(session.clone(), clipboard.clone(), shared.commands.clone());
    Ok(Live { proxy, clipboard, session, _signals: signals, clipboard_enabled, offered: None, transfers_done: None, owner_formats: None, is_owner: false, pipewire })
}

/// ashpd's `Session` has no `Drop`: one left behind by an early return stays on the shared bus connection, with
/// whatever the person granted it, so every failure after `create_session` closes it.
async fn closed<T>(session: &Session<RemoteDesktop>, result: Result<T, Status>) -> Result<T, Status> {
    if result.is_err() {
        let _ = session.close().await;
    }
    result
}

/// Whether the portal refused the token itself. Any other failure says nothing about it: at logout the
/// portal can go before this process does, and that must not cost the person their grant.
fn token_refused(error: &ashpd::Error) -> bool {
    matches!(error, ashpd::Error::Portal(ashpd::PortalError::InvalidArgument(_)))
}

async fn send_input(session: &Live, op: InputOp) -> ashpd::Result<()> {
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
        InputOp::Smooth { dx, dy } => proxy.notify_pointer_axis(handle, dx, dy, ashpd::desktop::remote_desktop::NotifyPointerAxisOptions::default().set_finish(true)).await,
        InputOp::Key { keysym, down } => proxy.notify_keyboard_keysym(handle, keysym, key_state(down), Default::default()).await,
    }
}

fn key_state(down: bool) -> KeyState {
    if down { KeyState::Pressed } else { KeyState::Released }
}

async fn read_clipboard(session: &Live, reply: Sender<PreviousClipboard>) {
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
    let chosen = match &formats {
        Some(formats) if formats.is_empty() => {
            let _ = reply.send(PreviousClipboard::Empty);
            return;
        }
        Some(formats) => TEXT_MIME_TYPES.iter().find(|mime_type| formats.iter().any(|format| format == *mime_type)).copied(),
        None => Some(TEXT_MIME_TYPES[0]),
    };
    let Some(mime_type) = chosen else {
        let _ = reply.send(PreviousClipboard::Unrestorable("the clipboard held no text, so its contents were not restored".into()));
        return;
    };
    let lost_formats: Vec<String> = formats
        .unwrap_or_default()
        .into_iter()
        .filter(|format| !format.starts_with("text/plain") && !matches!(format.as_str(), "UTF8_STRING" | "STRING" | "TEXT" | "COMPOUND_TEXT" | "SAVE_TARGETS" | "TARGETS" | "TIMESTAMP" | "MULTIPLE"))
        .collect();
    match session.clipboard.selection_read(&*session.session, mime_type).await {
        Err(_) => {
            // The signal may simply not have come yet; an empty read is the honest result.
            let _ = reply.send(PreviousClipboard::Empty);
        }
        Ok(fd) => {
            let thread = std::thread::Builder::new().name("portal-clipboard-read".into()).spawn(move || {
                let _ = reply.send(read_bounded(fd.into(), lost_formats));
            });
            drop(thread);
        }
    }
}

fn read_bounded(fd: OwnedFd, lost_formats: Vec<String>) -> PreviousClipboard {
    use std::os::fd::AsRawFd;
    let mut file = std::fs::File::from(fd);
    let raw = file.as_raw_fd();
    let deadline = Instant::now() + CLIPBOARD_READ_TIMEOUT;
    let mut data = Vec::new();
    let mut chunk = [0u8; 16 * 1024];
    loop {
        let remaining = deadline.saturating_duration_since(Instant::now());
        let mut poll = libc::pollfd { fd: raw, events: libc::POLLIN, revents: 0 };
        // SAFETY: `poll` is one valid pollfd for the duration of the call.
        let ready = unsafe { libc::poll(&mut poll, 1, remaining.as_millis() as libc::c_int) };
        if ready <= 0 {
            return PreviousClipboard::Unrestorable("the clipboard's owner did not answer in time, so it was not restored".into());
        }
        match file.read(&mut chunk) {
            Ok(0) => break,
            Ok(count) => {
                data.extend_from_slice(&chunk[..count]);
                if data.len() > MAX_RESTORE_BYTES {
                    return PreviousClipboard::Unrestorable(format!("the clipboard held over {MAX_RESTORE_BYTES} bytes, so it was not restored"));
                }
            }
            Err(error) if error.kind() == std::io::ErrorKind::Interrupted => {}
            Err(error) => return PreviousClipboard::Unrestorable(format!("reading the clipboard failed: {error}")),
        }
    }
    if data.is_empty() { PreviousClipboard::Empty } else { PreviousClipboard::Text { text: data, lost_formats } }
}

async fn serve_transfer(shared: &Arc<Shared>, session: &Live, mime_type: &str, serial: u32) {
    let hint = mime_type == SECRET_HINT_MIME_TYPE;
    let data = if hint { session.transfers_done.as_ref().map(|_| b"secret".to_vec()) } else { session.offered.clone().filter(|_| TEXT_MIME_TYPES.contains(&mime_type)) };
    let Some(data) = data else {
        let _ = session.clipboard.selection_write_done(&*session.session, serial, false).await;
        return;
    };
    match session.clipboard.selection_write(&*session.session, serial).await {
        Ok(fd) => {
            let commands = shared.commands.clone();
            // A target that reads slowly stalls only this thread, and ends it by closing the pipe.
            let spawned = std::thread::Builder::new().name("portal-clipboard-write".into()).spawn(move || {
                let mut file = std::fs::File::from(OwnedFd::from(fd));
                let success = file.write_all(&data).and_then(|()| file.flush()).is_ok();
                drop(file);
                let _ = commands.try_send(if hint { Command::HintDone(serial, success) } else { Command::TransferDone(serial, success) });
            });
            drop(spawned);
        }
        Err(_) => {
            let _ = session.clipboard.selection_write_done(&*session.session, serial, false).await;
        }
    }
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
    use super::token_refused;

    #[test]
    fn only_a_refusal_of_the_token_costs_the_grant() {
        assert!(token_refused(&ashpd::Error::Portal(ashpd::PortalError::InvalidArgument("Restore token is not a valid UUID string".into()))));
        assert!(!token_refused(&ashpd::Error::Zbus(zbus::Error::InvalidReply)), "a portal that has gone says nothing about the token");
        assert!(!token_refused(&ashpd::Error::Portal(ashpd::PortalError::Failed("unavailable".into()))));
        assert!(!token_refused(&ashpd::Error::NoResponse));
    }
}
