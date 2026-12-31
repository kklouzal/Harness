//! The Harness window: the real web interface, in the operating system's own web view. It is a process of its own that the companion
//! starts and that ends with the window, so a closed window costs no memory and a web view's crash ends nothing else.
//!
//! The two talk in lines of JSON over the window's standard input and output. The page has no way to call native code: what the
//! companion knows of it, which conversation it shows, is its address.
use serde::{Deserialize, Serialize};
use std::io::{BufRead, Write};
use std::path::PathBuf;

#[cfg(target_os = "linux")]
mod linux;
mod site;
#[cfg(windows)]
mod windows;

#[cfg(target_os = "linux")]
use linux as platform;
#[cfg(windows)]
use windows as platform;

pub use platform::{ENGINE_HELP, open_outside};
pub use site::{Site, is_conversation};

/// The first line to the window.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Start {
    pub origin: String,
    pub conversation: Option<String>,
    /// Holds the sign-in and the page's storage: this window's alone, and for this one Harness.
    pub profile: PathBuf,
    /// Remembers the window's size.
    pub placement: PathBuf,
    pub icon: PathBuf,
    pub version: String,
}

/// Every later line to it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "order", rename_all = "snake_case")]
pub enum Order {
    /// Come forward, and show this conversation if one is named. `token` is the desktop's proof that a person asked.
    Open { conversation: Option<String>, token: Option<String> },
    Close,
}

/// What the window reports.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "report", rename_all = "snake_case")]
pub enum Report {
    /// Where the page is, and whether the window has the focus.
    State { address: String, focused: bool },
    /// This computer cannot show the window.
    Unavailable { reason: String },
    /// The window is closing and takes no more orders.
    Closing,
}

/// The window's size without its frame, in the display's own units, and whether it filled the screen.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
struct Placement {
    width: i32,
    height: i32,
    maximized: bool,
}

impl Placement {
    /// A size nobody could use, from a damaged file or another display, is the first one again.
    fn load(path: &std::path::Path) -> Self {
        let saved: Option<Self> = std::fs::read(path).ok().and_then(|bytes| serde_json::from_slice(&bytes).ok());
        saved.filter(|p| (400..=16_384).contains(&p.width) && (300..=16_384).contains(&p.height)).unwrap_or(Self { width: 1200, height: 800, maximized: false })
    }

    fn save(self, path: &std::path::Path) {
        // Only a convenience: without it the window opens at its first size.
        let _ = serde_json::to_vec(&self).map(|bytes| std::fs::write(path, bytes));
    }
}

/// An address longer than any of Harness's own says nothing the companion needs.
const MAX_ADDRESS: usize = 4096;

fn state(address: String, focused: bool) -> Report {
    Report::State { address: if address.len() > MAX_ADDRESS { String::new() } else { address }, focused }
}

fn report(report: &Report) {
    let Ok(mut line) = serde_json::to_vec(report) else { return };
    line.push(b'\n');
    let mut out = std::io::stdout().lock();
    // A companion that is gone also closes standard input, which ends this process.
    let _ = out.write_all(&line).and_then(|()| out.flush());
}

/// Runs the window until it closes, on the main thread. The error is why there is none.
pub fn run() -> Result<(), String> {
    let mut lines = std::io::stdin().lock().lines();
    let first = lines.next().and_then(Result::ok).ok_or("The Harness window is started by Harness Companion.")?;
    drop(lines);
    let start: Start = serde_json::from_str(&first).map_err(|e| format!("The Harness window's instructions are unreadable: {e}"))?;
    let site = Site::new(&start.origin).ok_or("Harness's address is not valid.")?;
    if start.conversation.as_deref().is_some_and(|id| !is_conversation(id)) {
        return Err("The conversation is not valid.".into());
    }
    platform::run(start, site).inspect_err(|reason| report(&Report::Unavailable { reason: reason.clone() }))
}

/// Reads orders on a thread of its own and hands each to `deliver`. The companion ending is an order to close.
fn follow_orders(deliver: impl Fn(Order) + Send + 'static) -> std::io::Result<()> {
    std::thread::Builder::new().name("orders".into()).spawn(move || {
        for line in std::io::stdin().lock().lines().map_while(Result::ok) {
            if let Ok(order) = serde_json::from_str::<Order>(&line)
                && !matches!(&order, Order::Open { conversation: Some(id), .. } if !is_conversation(id))
            {
                deliver(order);
            }
        }
        deliver(Order::Close);
    })?;
    Ok(())
}

/// The engine's user agent with this window named in it, by which the page knows where it is (web/src/companionWindow.ts). It stands
/// right after the engine's own name because Harness keeps only the start of a user agent with a sign-in.
fn user_agent(engine: &str, version: &str) -> String {
    let (after, name) = ("like Gecko) ", format!("HarnessCompanion/{version}"));
    if engine.contains(after) { engine.replacen(after, &format!("{after}{name} "), 1) } else { format!("{engine} {name}") }
}

/// Why a page did not open when its certificate is the reason. There is no way past it here: setup is where a person approves a root.
const UNTRUSTED: &str = "This computer does not trust the certificate Harness answered with. If this computer was set up without the root certificate, run its setup file again and approve it.";

const NO_ANSWER: &str = "Harness did not answer.";

/// Whether a page is one a proxy wrote because it could not reach Harness, which writes no page with these itself.
fn is_gateway_failure(status: i64) -> bool {
    (502..=504).contains(&status)
}

fn escape(text: &str) -> String {
    text.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;").replace('"', "&quot;")
}

/// A page of this program's own, which goes to Harness after so many seconds. It stays until Harness answers.
fn own_page(address: &str, seconds: u32, content: &str) -> String {
    format!(
        "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"{seconds}; url={}\"><title>Harness</title>\
<style>:root{{color-scheme:light dark}}body{{font:16px system-ui,sans-serif;display:grid;place-content:center;min-height:90vh;margin:0 auto;max-width:34rem;padding:0 1rem}}</style>\
{content}</html>",
        escape(address)
    )
}

/// The first page on Windows: a computer that is off, or a network away from Harness, can take half a minute to give no answer. Its
/// text waits a second, so that it does not flash by when Harness answers at once. On Linux a label in the window says it.
#[cfg(any(windows, test))]
fn opening_page(address: &str) -> String {
    own_page(address, 0, "<style>h1{animation:late 0s 1s backwards}@keyframes late{from{visibility:hidden}}</style><h1>Opening Harness\u{2026}</h1>")
}

/// The page shown when Harness cannot be reached. It tries again by itself, since a server that restarts comes back.
fn unreachable_page(address: &str, problem: &str) -> String {
    let content = format!("<h1>Harness could not be opened</h1><p>{}</p><p>This window tries again every 10 seconds. <a href=\"{}\">Try now</a></p>", escape(problem), escape(address));
    own_page(address, 10, &content)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_lines_between_the_companion_and_the_window_read_back() {
        let id = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11".to_string();
        for order in [Order::Open { conversation: Some(id), token: Some("a b".into()) }, Order::Open { conversation: None, token: None }, Order::Close] {
            let line = serde_json::to_string(&order).unwrap();
            assert!(!line.contains('\n'));
            assert_eq!(serde_json::from_str::<Order>(&line).unwrap(), order);
        }
        assert_eq!(serde_json::to_string(&Report::State { address: "https://h/".into(), focused: true }).unwrap(), r#"{"report":"state","address":"https://h/","focused":true}"#);
    }

    #[test]
    fn the_window_is_named_within_what_harness_keeps_of_a_user_agent() {
        for engine in [
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36 Edg/142.0.0.0",
            "Mozilla/5.0 (X11; Ubuntu; Linux x86_64) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/60.5 Safari/605.1.15",
        ] {
            let agent = user_agent(engine, "0.1.0+0123456789ab");
            assert!(agent[..128].contains(" HarnessCompanion/0.1.0+0123456789ab "), "{agent}");
            assert_eq!(agent.replace("HarnessCompanion/0.1.0+0123456789ab ", ""), engine);
        }
        assert_eq!(user_agent("Engine/1", "2"), "Engine/1 HarnessCompanion/2");
    }

    #[test]
    fn a_size_nobody_could_use_is_not_kept() {
        let path = std::env::temp_dir().join(format!("hc-placement-{}", std::process::id()));
        let first = Placement { width: 1200, height: 800, maximized: false };
        assert_eq!(Placement::load(&path), first);
        let wanted = Placement { width: 900, height: 700, maximized: true };
        wanted.save(&path);
        assert_eq!(Placement::load(&path), wanted);
        Placement { width: 5, ..wanted }.save(&path);
        assert_eq!(Placement::load(&path), first);
        std::fs::write(&path, b"{").unwrap();
        assert_eq!(Placement::load(&path), first);
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn a_servers_words_cannot_become_markup_in_the_page() {
        let page = unreachable_page("https://h.example/?a=1&b=\"2\"", "<script>x</script>");
        assert!(!page.contains("<script>") && page.contains("&lt;script&gt;x"));
        for page in [page, opening_page("https://h.example/?a=1&b=\"2\"")] {
            assert!(page.contains("url=https://h.example/?a=1&amp;b=&quot;2&quot;\""));
        }
    }
}
