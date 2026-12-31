//! Windows toasts under the companion's own name. The program has no package, so the name is one the app registers for this user.
use super::{APP_ID, Notice, toast_xml};
use std::sync::mpsc::Receiver;
use windows::Data::Xml::Dom::XmlDocument;
use windows::UI::Notifications::{ToastNotification, ToastNotificationManager};
use windows::core::{HSTRING, Result};

pub(super) fn serve(notices: &Receiver<Notice>) {
    for notice in notices {
        // Off for this program or for all of them is the person's choice, and Windows then says no here.
        if let Err(error) = show(&notice) {
            eprintln!("harness-companion: a notification could not be shown: {error}");
        }
    }
}

fn show(notice: &Notice) -> Result<()> {
    let document = XmlDocument::new()?;
    document.LoadXml(&HSTRING::from(toast_xml(notice)))?;
    let toast = ToastNotification::CreateToastNotification(&document)?;
    // One with the same tag replaces the one before it.
    toast.SetTag(&HSTRING::from(notice.conversation.as_deref().unwrap_or("harness")))?;
    ToastNotificationManager::CreateToastNotifierWithId(&HSTRING::from(APP_ID))?.Show(&toast)
}

pub(super) fn clear() -> Result<()> {
    ToastNotificationManager::History()?.ClearWithId(&HSTRING::from(APP_ID))
}
