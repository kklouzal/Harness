//! `org.freedesktop.Notifications` on the session bus.
use super::{Notice, escape};
use futures_util::StreamExt;
use std::collections::HashMap;
use std::path::Path;
use std::sync::mpsc::Receiver;
use std::sync::{Arc, Mutex};
use std::time::Duration;
use zbus::proxy::SignalStream;
use zbus::{Proxy, Variant, block_on};

const SERVICE: &str = "org.freedesktop.Notifications";
const OBJECT: &str = "/org/freedesktop/Notifications";
const CALL_TIMEOUT: Duration = Duration::from_secs(10);
/// The desktop's own time on screen.
const DEFAULT_EXPIRY: i32 = -1;
/// The action a click on the notification itself invokes.
const DEFAULT_ACTION: &str = "default";
/// Notices remembered for a later click. A server need not say when one is gone.
const REMEMBERED: usize = 64;

type Open = dyn Fn(Option<String>, Option<String>) + Send + Sync;
/// The notices shown, oldest first, by the server's number for each.
type Shown = Arc<Mutex<Vec<(u32, Option<String>)>>>;

pub(super) fn serve(notices: &Receiver<Notice>, icon: &Path, open: Arc<Open>) {
    let shown = Shown::default();
    let mut server: Option<Server> = None;
    for notice in notices {
        // The connection is made for the first notice, and again after one that failed, since a desktop can restart its server.
        let result = block_on(async {
            if server.is_none() {
                server = Some(Server::connect(&open, &shown).await?);
            }
            server.as_ref().expect("just connected").show(&notice, icon, &shown).await
        });
        if let Err(error) = result {
            eprintln!("harness-companion: a notification could not be shown: {error}");
            // The thread that follows the clicks holds the connection too, and ends only when it is closed.
            if let Some(server) = server.take() {
                let _ = block_on(server.proxy.connection().clone().close());
            }
        }
    }
}

struct Server {
    proxy: Proxy<'static>,
    actions: bool,
    markup: bool,
}

impl Server {
    async fn connect(open: &Arc<Open>, shown: &Shown) -> zbus::Result<Self> {
        let bus = zbus::connection::Builder::session().method_timeout(CALL_TIMEOUT).build().await?;
        let proxy = Proxy::new(&bus, SERVICE, OBJECT, SERVICE).await?;
        let capabilities: Vec<String> = proxy.call("GetCapabilities", &()).await?;
        let has = |name: &str| capabilities.iter().any(|known| known == name);
        let (actions, markup) = (has("actions"), has("body-markup"));
        if actions {
            // Before the first notice, so that no click can be missed. The signals end with the connection.
            let signals = proxy.receive_all_signals().await?;
            let (open, shown) = (open.clone(), shown.clone());
            std::thread::Builder::new().name("notice-clicks".into()).spawn(move || follow_clicks(signals, &open, &shown)).map_err(|e| zbus::Error::InputOutput(Arc::new(e)))?;
        }
        Ok(Self { proxy, actions, markup })
    }

    async fn show(&self, notice: &Notice, icon: &Path, shown: &Shown) -> zbus::Result<()> {
        let replaces = notice.conversation.as_ref().and_then(|_| shown.lock().expect("notices lock").iter().find(|(_, about)| *about == notice.conversation).map(|(id, _)| *id)).unwrap_or(0);
        let body = if self.markup { escape(&notice.body) } else { notice.body.clone() };
        let actions: &[&str] = if self.actions { &[DEFAULT_ACTION, "Open"] } else { &[] };
        let hints = HashMap::from([("desktop-entry", Variant::from("harness-companion")), ("category", Variant::from("im.received"))]);
        let id: u32 = self.proxy.call("Notify", &("Harness", replaces, icon.display().to_string(), &notice.title, body, actions, hints, DEFAULT_EXPIRY)).await?;
        let mut shown = shown.lock().expect("notices lock");
        shown.retain(|(known, _)| *known != id && *known != replaces);
        shown.push((id, notice.conversation.clone()));
        if shown.len() > REMEMBERED {
            shown.remove(0);
        }
        Ok(())
    }
}

fn follow_clicks(mut signals: SignalStream<'static>, open: &Arc<Open>, shown: &Shown) {
    // The desktop sends the proof of a click just before the click.
    let mut proof: Option<(u32, String)> = None;
    while let Some(message) = block_on(signals.next()) {
        let header = message.header();
        let member = header.member().map(|name| name.as_str().to_owned()).unwrap_or_default();
        let body = message.body();
        match member.as_str() {
            "ActivationToken" => proof = body.deserialize::<(u32, String)>().ok(),
            "ActionInvoked" => {
                let Ok((id, action)) = body.deserialize::<(u32, String)>() else { continue };
                // Every program's clicks arrive here; only the numbers say which are ours.
                let about = shown.lock().expect("notices lock").iter().find(|(known, _)| *known == id).map(|(_, about)| about.clone());
                if let Some(about) = about.filter(|_| action == DEFAULT_ACTION) {
                    open(about, proof.take().filter(|(known, _)| *known == id).map(|(_, token)| token));
                }
            }
            "NotificationClosed" => {
                if let Ok((id, _reason)) = body.deserialize::<(u32, u32)>() {
                    shown.lock().expect("notices lock").retain(|(known, _)| *known != id);
                }
            }
            _ => {}
        }
    }
}
