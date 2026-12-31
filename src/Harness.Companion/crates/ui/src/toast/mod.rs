//! The desktop's own notifications, behind one small interface. The desktop decides whether to show one, for how long, and what a
//! locked screen says of it.
#[cfg(target_os = "linux")]
mod linux;
#[cfg(windows)]
mod windows;

use std::path::PathBuf;
use std::sync::Arc;

/// What a notification says. A click on it opens `conversation`, or Harness when there is none.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Notice {
    /// A new notice replaces the one still shown for the same conversation.
    pub conversation: Option<String>,
    pub title: String,
    pub body: String,
}

pub trait Toaster: Send + Sync {
    /// Returns at once. On a desktop without notifications nothing is shown.
    fn show(&self, notice: Notice);
}

/// Waiting notices past this are dropped: a desktop that does not take them is not going to show them in time.
const QUEUE: usize = 16;

/// This desktop's notifications. `icon` is a picture for them, and `open` runs when a person clicks one, with the desktop's proof
/// of the click. On Windows a click starts the launcher instead (`OPEN_SCHEME`), which also works after the companion has ended.
pub fn toaster(icon: PathBuf, open: impl Fn(Option<String>, Option<String>) + Send + Sync + 'static) -> Arc<dyn Toaster> {
    #[cfg(target_os = "linux")]
    return Arc::new(Queue::start(move |notices| linux::serve(&notices, &icon, Arc::new(open))));
    #[cfg(windows)]
    {
        let _ = (icon, open);
        Arc::new(Queue::start(|notices| windows::serve(&notices)))
    }
}

/// Takes the companion's notifications out of Windows's list, where a click on one would find nothing to start after an uninstall.
#[cfg(windows)]
pub fn clear_notices() {
    let _ = windows::clear();
}

/// The name Windows shows notifications and groups windows under. The app registers its title and icon.
pub const APP_ID: &str = "Harness.Companion";
/// The scheme a clicked Windows notification opens; the app registers the launcher for it. The conversation follows the colon.
pub const OPEN_SCHEME: &str = "harness-companion:";

/// Notices on their way to the thread that talks to the desktop, which can be slow to answer.
struct Queue(std::sync::mpsc::SyncSender<Notice>);

impl Queue {
    fn start(serve: impl FnOnce(std::sync::mpsc::Receiver<Notice>) + Send + 'static) -> Self {
        let (sender, notices) = std::sync::mpsc::sync_channel(QUEUE);
        // Without the thread the channel is closed, and nothing is shown.
        let _ = std::thread::Builder::new().name("notices".into()).spawn(move || serve(notices));
        Self(sender)
    }
}

impl Toaster for Queue {
    fn show(&self, notice: Notice) {
        let _ = self.0.try_send(notice);
    }
}

/// Text inside markup: the body a freedesktop server reads, and a Windows toast's document.
fn escape(text: &str) -> String {
    text.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;").replace('"', "&quot;")
}

/// The document of a Windows toast.
#[cfg_attr(not(windows), allow(dead_code))]
fn toast_xml(notice: &Notice) -> String {
    let link = format!("{OPEN_SCHEME}{}", notice.conversation.as_deref().unwrap_or("open"));
    format!(
        "<toast activationType=\"protocol\" launch=\"{}\"><visual><binding template=\"ToastGeneric\"><text>{}</text><text>{}</text></binding></visual></toast>",
        escape(&link),
        escape(&notice.title),
        escape(&notice.body)
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_title_cannot_add_to_a_windows_toast() {
        let notice = Notice { conversation: Some("0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11".into()), title: "Turn complete".into(), body: "</text><image src=\"file:///x\"/>&".into() };
        let xml = toast_xml(&notice);
        assert!(xml.contains("launch=\"harness-companion:0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11\""), "{xml}");
        assert!(xml.contains("<text>&lt;/text&gt;&lt;image src=&quot;file:///x&quot;/&gt;&amp;</text>"), "{xml}");
        assert!(toast_xml(&Notice { conversation: None, ..notice }).contains("launch=\"harness-companion:open\""));
    }
}
