//! Harness's turn notifications on this computer's desktop: which are shown, what they say, and which this computer already knows.
use crate::failure::Failure;
use crate::paths::Paths;
use crate::state::{read_json_or_default, write_json};
use harness_companion_protocol::{MissedNotificationsFrame, NotificationFrame};
use harness_companion_ui::{Notice, NotificationsOff};
use serde::{Deserialize, Serialize};
use std::sync::Mutex;

/// The last event this computer was told of, for one Harness: event numbers mean nothing in another.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
struct Known {
    instance_id: String,
    last_event_id: Option<i64>,
}

/// `last_event_id` as Harness is told it at each connection, so that what happened meanwhile becomes one summary.
pub struct NoticeLog {
    path: std::path::PathBuf,
    known: Mutex<Known>,
}

impl NoticeLog {
    /// An unreadable record is a fresh one: Harness then counts from now, and nothing is told twice.
    pub fn open(paths: &Paths) -> Self {
        let path = paths.data.join("notifications.json");
        let known = Mutex::new(read_json_or_default(&path).unwrap_or_default());
        Self { path, known }
    }

    pub fn last(&self, instance_id: &str) -> Option<i64> {
        let known = self.known.lock().expect("notice log lock");
        (known.instance_id == instance_id).then_some(known.last_event_id).flatten()
    }

    fn set(&self, instance_id: &str, change: impl FnOnce(Option<i64>) -> i64) -> Result<(), Failure> {
        let mut known = self.known.lock().expect("notice log lock");
        let before = known.last_event_id.filter(|_| known.instance_id == instance_id);
        let next = Known { instance_id: instance_id.to_owned(), last_event_id: Some(change(before)) };
        if *known == next {
            return Ok(());
        }
        *known = next;
        write_json(&self.path, &*known)
    }

    /// An event told as it happened.
    pub fn told(&self, instance_id: &str, event_id: i64) -> Result<(), Failure> {
        self.set(instance_id, |before| before.map_or(event_id, |known| known.max(event_id)))
    }

    /// Harness's own count at the start of a session replaces this computer's, which after a restored database can be the higher
    /// one and would hide everything until the numbers catch up. `live` is the last event this session told as it happened.
    pub fn counted(&self, instance_id: &str, last_event_id: i64, live: i64) -> Result<(), Failure> {
        self.set(instance_id, |_| last_event_id.max(live))
    }
}

/// What to show for one event, in the words of Harness's own notifications (web/src/notifications.ts), or nothing if the person
/// switched its kind off.
pub fn notice_for(event: &NotificationFrame, off: NotificationsOff) -> Option<Notice> {
    let (kind_off, title, body) = match event.kind.as_str() {
        "needs_input" => (off.needs_input, format!("{} {}", event.agent_name, if event.approval == Some(true) { "needs approval" } else { "needs input" }), None),
        "needs_input_reminder" => (off.needs_input, format!("{} is still waiting", event.agent_name), None),
        "turn_completed" if event.heartbeat == Some(true) => (off.completed, format!("Heartbeat report from {}", event.agent_name), Some("Open Run history to read it.")),
        "turn_completed" => (off.completed, "Turn complete".into(), None),
        "turn_failed" if event.heartbeat == Some(true) => (off.failed, format!("{}\u{2019}s heartbeat was switched off", event.agent_name), Some("It failed five times in a row.")),
        "turn_failed" => (off.failed, "Turn failed".into(), None),
        "turn_cancelled" => (off.failed, "Turn cancelled".into(), None),
        // A kind a newer Harness added means nothing here.
        _ => return None,
    };
    (!off.all && !kind_off).then(|| Notice {
        conversation: harness_companion_chat::is_conversation(&event.conversation_id).then(|| event.conversation_id.clone()),
        title,
        body: body.map_or_else(|| event.conversation_title.clone(), str::to_owned),
    })
}

/// One summary of what happened while this computer was away, of the kinds the person wants.
pub fn summary_for(missed: &MissedNotificationsFrame, off: NotificationsOff) -> Option<Notice> {
    if off.all {
        return None;
    }
    let part = |off: bool, count: i32, one: &str, many: &str| match count {
        _ if off => None,
        i32::MIN..=0 => None,
        1 => Some(format!("1 {one}")),
        count => Some(format!("{count} {many}")),
    };
    let parts: Vec<String> = [
        part(off.needs_input, missed.needs_input, "question waits for you", "questions wait for you"),
        part(off.completed, missed.turn_completed, "turn is complete", "turns are complete"),
        part(off.failed, missed.turn_failed, "turn failed or was cancelled", "turns failed or were cancelled"),
    ]
    .into_iter()
    .flatten()
    .collect();
    (!parts.is_empty()).then(|| Notice { conversation: None, title: "While this computer was offline".into(), body: format!("{}.", parts.join(", ")) })
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &str = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11";

    fn event(kind: &str) -> NotificationFrame {
        NotificationFrame { event_id: 1, kind: kind.into(), conversation_id: ID.into(), conversation_title: "Fix the build".into(), agent_name: "Nova".into(), created_at: "2026-12-30T10:00:00Z".into(), heartbeat: None, approval: None }
    }

    #[test]
    fn every_kind_says_what_happened_and_can_be_switched_off_by_itself() {
        let on = NotificationsOff::default();
        let said = |event: &NotificationFrame| notice_for(event, on).map(|notice| (notice.title, notice.body));
        let title = || "Fix the build".to_string();
        assert_eq!(said(&event("needs_input")), Some(("Nova needs input".into(), title())));
        assert_eq!(said(&NotificationFrame { approval: Some(true), ..event("needs_input") }), Some(("Nova needs approval".into(), title())));
        assert_eq!(said(&event("needs_input_reminder")), Some(("Nova is still waiting".into(), title())));
        assert_eq!(said(&event("turn_completed")), Some(("Turn complete".into(), title())));
        assert_eq!(said(&event("turn_failed")), Some(("Turn failed".into(), title())));
        assert_eq!(said(&event("turn_cancelled")), Some(("Turn cancelled".into(), title())));
        assert_eq!(said(&NotificationFrame { heartbeat: Some(true), ..event("turn_completed") }), Some(("Heartbeat report from Nova".into(), "Open Run history to read it.".into())));
        assert_eq!(said(&event("something_newer")), None);

        let kinds = ["needs_input", "needs_input_reminder", "turn_completed", "turn_failed", "turn_cancelled"];
        let shown = |off: NotificationsOff| kinds.iter().filter(|kind| notice_for(&event(kind), off).is_some()).copied().collect::<Vec<_>>();
        assert_eq!(shown(NotificationsOff { all: true, ..on }), Vec::<&str>::new());
        assert_eq!(shown(NotificationsOff { needs_input: true, ..on }), ["turn_completed", "turn_failed", "turn_cancelled"]);
        assert_eq!(shown(NotificationsOff { completed: true, ..on }), ["needs_input", "needs_input_reminder", "turn_failed", "turn_cancelled"]);
        assert_eq!(shown(NotificationsOff { failed: true, ..on }), ["needs_input", "needs_input_reminder", "turn_completed"]);
        assert_eq!(notice_for(&NotificationFrame { conversation_id: "x' y".into(), ..event("turn_failed") }, on).unwrap().conversation, None);
    }

    #[test]
    fn what_was_missed_is_one_sentence_of_the_kinds_wanted() {
        let missed = MissedNotificationsFrame { last_event_id: 9, needs_input: 1, turn_completed: 3, turn_failed: 0 };
        let on = NotificationsOff::default();
        assert_eq!(summary_for(&missed, on).unwrap().body, "1 question waits for you, 3 turns are complete.");
        assert_eq!(summary_for(&missed, NotificationsOff { completed: true, ..on }).unwrap().body, "1 question waits for you.");
        assert_eq!(summary_for(&missed, NotificationsOff { all: true, ..on }), None);
        assert_eq!(summary_for(&MissedNotificationsFrame { needs_input: 0, turn_completed: 0, ..missed }, on), None);
    }

    #[test]
    fn the_last_event_is_kept_for_one_harness_and_follows_a_restored_database() {
        let root = std::env::temp_dir().join(format!("hc-notices-{}", uuid::Uuid::new_v4()));
        let paths = Paths::under(&root);
        crate::paths::ensure_private_dir(&paths.data).unwrap();
        let log = NoticeLog::open(&paths);
        assert_eq!(log.last("a"), None, "nothing is known yet, so Harness counts from now");
        log.told("a", 7).unwrap();
        log.told("a", 5).unwrap();
        assert_eq!(NoticeLog::open(&paths).last("a"), Some(7), "it survives a restart, and never goes back by itself");
        assert_eq!(log.last("b"), None);
        log.counted("a", 3, 0).unwrap();
        assert_eq!(log.last("a"), Some(3));
        log.counted("a", 3, 4).unwrap();
        assert_eq!(log.last("a"), Some(4), "one told live after the count was made");
        std::fs::write(paths.data.join("notifications.json"), b"{").unwrap();
        assert_eq!(NoticeLog::open(&paths).last("a"), None);
        let _ = std::fs::remove_dir_all(&root);
    }
}
