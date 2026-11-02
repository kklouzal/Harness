//! What the Activity window shows (spec 3.3). In memory only: this is never written to disk or
//! included in a diagnostics export. Typed text is cut to its first 80 characters here.
use crate::registration::now_rfc3339;
use harness_companion_protocol::{ACTIVITY_EVENTS, ACTIVITY_TEXT_CHARS, CallFrame};
use harness_companion_ui::ActivityEvent;
use std::collections::{HashMap, VecDeque};
use std::sync::Mutex;
use std::time::Instant;

const SUMMARY_CHARS: usize = 400;

#[derive(Default)]
struct Inner {
    current: HashMap<String, ActivityEvent>,
    recent: VecDeque<ActivityEvent>,
    last_work: Option<Instant>,
}

#[derive(Default)]
pub struct Activity {
    inner: Mutex<Inner>,
}

impl Activity {
    pub fn begin(&self, call: &CallFrame) {
        let mut inner = self.inner.lock().expect("activity lock");
        inner.last_work = Some(Instant::now());
        inner.current.insert(call.call_id.clone(), ActivityEvent {
            at: now_rfc3339(),
            agent: call.origin.as_ref().and_then(|o| o.agent.clone()),
            conversation: call.origin.as_ref().and_then(|o| o.conversation.clone()),
            summary: summarize(&call.method, &call.params),
            status: "running".into(),
        });
    }

    pub fn end(&self, call_id: &str, status: &str) {
        let mut inner = self.inner.lock().expect("activity lock");
        inner.last_work = Some(Instant::now());
        if let Some(mut event) = inner.current.remove(call_id) {
            event.status = status.to_string();
            inner.recent.push_back(event);
            if inner.recent.len() > ACTIVITY_EVENTS as usize {
                inner.recent.pop_front();
            }
        }
    }

    /// A local event, such as the user stopping the agent.
    pub fn note(&self, summary: &str, status: &str) {
        let mut inner = self.inner.lock().expect("activity lock");
        inner.recent.push_back(ActivityEvent { at: now_rfc3339(), agent: None, conversation: None, summary: bounded(summary), status: status.to_string() });
        if inner.recent.len() > ACTIVITY_EVENTS as usize {
            inner.recent.pop_front();
        }
    }

    pub fn snapshot(&self) -> (Vec<ActivityEvent>, Vec<ActivityEvent>) {
        let inner = self.inner.lock().expect("activity lock");
        let mut current: Vec<ActivityEvent> = inner.current.values().cloned().collect();
        current.sort_by(|a, b| a.at.cmp(&b.at));
        (current, inner.recent.iter().cloned().collect())
    }

    pub fn current_count(&self) -> usize {
        self.inner.lock().expect("activity lock").current.len()
    }

    /// When work last began or ended, for the update idle check.
    pub fn last_work(&self) -> Option<Instant> {
        self.inner.lock().expect("activity lock").last_work
    }
}

fn bounded(text: &str) -> String {
    text.chars().take(SUMMARY_CHARS).collect()
}

fn text_field(params: &serde_json::Value, name: &str) -> String {
    params.get(name).and_then(|v| v.as_str()).unwrap_or("").to_string()
}

/// A readable line per method. What ran is shown; typed text is truncated.
pub fn summarize(method: &str, params: &serde_json::Value) -> String {
    let line = match method {
        "process.start" => {
            let args: Vec<&str> = params.get("args").and_then(|a| a.as_array()).map(|a| a.iter().filter_map(|v| v.as_str()).collect()).unwrap_or_default();
            format!("Running {} {} in {}", text_field(params, "executable"), args.join(" "), params.get("cwd").and_then(|c| c.as_str()).unwrap_or("the home directory"))
        }
        "file.read" | "file.stat" | "file.list" | "file.search" => format!("Reading {}", text_field(params, "path")),
        "file.write" | "artifact.write_begin" => format!("Writing {}", text_field(params, "path")),
        "artifact.from_path" => format!("Copying {}", text_field(params, "path")),
        "desktop.perform" => {
            let actions = params.get("actions").and_then(|a| a.as_array());
            let parts: Vec<String> = actions.map(|a| a.iter().take(8).map(summarize_action).collect()).unwrap_or_default();
            format!("Desktop: {}", parts.join(", "))
        }
        "desktop.capture" => "Taking a screenshot".to_string(),
        "desktop.acquire" => "Taking control of the desktop".to_string(),
        "recording.start" => "Recording the screen".to_string(),
        other => other.to_string(),
    };
    bounded(&line)
}

fn summarize_action(action: &serde_json::Value) -> String {
    let op = text_field(action, "op");
    match op.as_str() {
        "text" => {
            let shown: String = text_field(action, "text").chars().take(ACTIVITY_TEXT_CHARS as usize).collect();
            format!("type {shown:?}")
        }
        "key_chord" | "key_down" | "key_up" | "hold" => {
            let keys: Vec<&str> = action.get("keys").and_then(|k| k.as_array()).map(|k| k.iter().filter_map(|v| v.as_str()).collect()).unwrap_or_default();
            format!("{op} {}", keys.join("+"))
        }
        _ => match (action.get("x").and_then(|v| v.as_i64()), action.get("y").and_then(|v| v.as_i64())) {
            (Some(x), Some(y)) => format!("{op} at {x},{y}"),
            _ => op,
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn typed_text_is_cut_to_eighty_characters() {
        let long = "é".repeat(200);
        let summary = summarize("desktop.perform", &serde_json::json!({"actions": [{"op": "text", "text": long}]}));
        assert!(summary.contains(&"é".repeat(80)));
        assert!(!summary.contains(&"é".repeat(81)));
    }

    #[test]
    fn ring_holds_the_last_two_hundred() {
        let activity = Activity::default();
        for index in 0..(ACTIVITY_EVENTS + 5) {
            activity.note(&format!("event {index}"), "ok");
        }
        let (_, recent) = activity.snapshot();
        assert_eq!(recent.len(), ACTIVITY_EVENTS as usize);
        assert_eq!(recent[0].summary, "event 5");
    }
}
