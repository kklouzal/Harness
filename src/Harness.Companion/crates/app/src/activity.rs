//! What the Activity window shows (spec 3.3). In memory only: this is never written to disk or
//! included in a diagnostics export. Typed text is cut to its first 80 characters here.
use crate::registration::now_rfc3339;
use harness_companion_protocol::{ACTIVITY_EVENTS, ACTIVITY_TEXT_CHARS, CallFrame, JobStateFrame};
use harness_companion_ui::ActivityEvent;
use std::collections::{HashMap, VecDeque};
use std::sync::Mutex;
use std::time::Instant;

const SUMMARY_CHARS: usize = 400;

#[derive(Default)]
struct Inner {
    current: HashMap<String, ActivityEvent>,
    /// Job to the call that started it. That call stays in progress until the job ends.
    jobs: HashMap<String, String>,
    recent: VecDeque<ActivityEvent>,
    last_work: Option<Instant>,
}

#[derive(Default)]
pub struct Activity {
    inner: Mutex<Inner>,
}

impl Inner {
    fn finish(&mut self, call_id: &str, status: &str) {
        if let Some(mut event) = self.current.remove(call_id) {
            event.status = status.to_string();
            self.recent.push_back(event);
            if self.recent.len() > ACTIVITY_EVENTS as usize {
                self.recent.pop_front();
            }
        }
    }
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

    /// A `process.start` returns at once, and what a person wants to see is the command still running.
    /// Called before the job can end or its supervisor exist, so `job_ended` always finds this.
    pub fn attach_job(&self, call_id: &str, job_id: &str) {
        self.inner.lock().expect("activity lock").jobs.insert(job_id.to_string(), call_id.to_string());
    }

    pub fn end(&self, call_id: &str, status: &str) {
        let mut inner = self.inner.lock().expect("activity lock");
        inner.last_work = Some(Instant::now());
        if status == "ok" && inner.jobs.values().any(|call| call == call_id) {
            return;
        }
        inner.jobs.retain(|_, call| call != call_id);
        inner.finish(call_id, status);
    }

    /// A job's terminal state, with the result a person can read at a glance.
    pub fn job_ended(&self, frame: &JobStateFrame) {
        let status = match frame.state.as_str() {
            "exited" if frame.exit_code == Some(0) => "ok",
            "cancelled" => "cancelled",
            "unknown" => "unknown",
            _ => "error",
        };
        let mut inner = self.inner.lock().expect("activity lock");
        inner.last_work = Some(Instant::now());
        if let Some(call) = inner.jobs.remove(&frame.job_id) {
            inner.finish(&call, status);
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

    fn call(id: &str) -> CallFrame {
        serde_json::from_value(serde_json::json!({
            "protocol": 1, "session_id": "s", "call_id": id, "method": "process.start", "timeout_ms": 1000,
            "expires_at": "2026-11-04T00:00:00Z", "params": { "executable": "/bin/sleep", "args": ["300"], "cwd": "/srv" },
            "origin": { "agent": "Claudia", "conversation": "Build" },
        }))
        .unwrap()
    }

    fn ended(job: &str, state: &str, code: Option<i32>) -> JobStateFrame {
        JobStateFrame { job_id: job.into(), state: state.into(), exit_code: code, signal: None, reason: None }
    }

    /// The spec's "the work in progress: command with its working directory". The call that started a
    /// job finishes at once, and the window said "Nothing is running" over the job's own live output.
    #[test]
    fn a_running_job_stays_in_progress_with_who_asked_until_it_ends() {
        let activity = Activity::default();
        activity.begin(&call("c1"));
        activity.attach_job("c1", "j1");
        activity.end("c1", "ok");
        let (current, recent) = activity.snapshot();
        assert_eq!(current.len(), 1);
        assert_eq!(current[0].status, "running");
        assert_eq!(current[0].summary, "Running /bin/sleep 300 in /srv");
        assert_eq!(current[0].conversation.as_deref(), Some("Build"));
        assert!(recent.is_empty());
        assert_eq!(activity.current_count(), 1);

        activity.job_ended(&ended("j1", "exited", Some(3)));
        let (current, recent) = activity.snapshot();
        assert!(current.is_empty());
        assert_eq!(recent[0].status, "error", "a command that failed reads as failed");
    }

    #[test]
    fn a_job_ending_before_its_call_returns_is_not_left_running() {
        let activity = Activity::default();
        activity.begin(&call("c1"));
        activity.attach_job("c1", "j1");
        activity.job_ended(&ended("j1", "exited", Some(0)));
        activity.end("c1", "ok");
        let (current, recent) = activity.snapshot();
        assert!(current.is_empty());
        assert_eq!(recent.len(), 1);
        assert_eq!(recent[0].status, "ok");
    }

    #[test]
    fn a_start_that_fails_after_spawning_ends_at_once() {
        let activity = Activity::default();
        activity.begin(&call("c1"));
        activity.attach_job("c1", "j1");
        activity.end("c1", "error");
        assert_eq!(activity.current_count(), 0);
        // No job is left for a later terminal event to find.
        activity.job_ended(&ended("j1", "failed", None));
        assert_eq!(activity.snapshot().1.len(), 1);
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
