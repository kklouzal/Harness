//! The Harness window as the companion runs it: a process of its own (crates/chat) started when a person opens Harness, told what to
//! show, and gone when they close it. Where this computer cannot show it, the browser opens the same address instead.
use crate::paths::ensure_private_dir;
use harness_companion_chat::{ENGINE_HELP, Order, Report, Site, Start};
use harness_companion_ui::{Notice, Toaster};
use std::ffi::OsString;
use std::io::{BufRead, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, ChildStdout, Command, Stdio};
use std::sync::{Arc, Condvar, Mutex, MutexGuard};
use std::time::{Duration, Instant};

/// How long a window may take to close before its process is ended.
const CLOSE_WAIT: Duration = Duration::from_secs(3);

/// How the window starts, and what opens an address when it cannot.
#[derive(Clone)]
pub struct WindowOptions {
    pub command: Vec<OsString>,
    pub browser: Arc<dyn Fn(&str) -> bool + Send + Sync>,
}

impl WindowOptions {
    /// This program in its window role, and the person's browser.
    pub fn system() -> std::io::Result<Self> {
        Ok(Self { command: vec![std::env::current_exe()?.into(), "chat-window".into()], browser: Arc::new(harness_companion_chat::open_outside) })
    }
}

/// What a window shows, and for which Harness.
pub struct Target {
    pub site: Site,
    pub instance_id: String,
    pub conversation: Option<String>,
    /// The desktop's proof that a person asked, which lets the window come forward.
    pub token: Option<String>,
}

pub struct HarnessWindow {
    shared: Arc<Shared>,
    /// `chat/<instance>` in the companion's data: the sign-in and storage of each Harness.
    profiles: PathBuf,
    placement: PathBuf,
    icon: PathBuf,
    version: String,
}

struct Shared {
    options: WindowOptions,
    toaster: Arc<dyn Toaster>,
    state: Mutex<State>,
    ended: Condvar,
}

#[derive(Default)]
struct State {
    window: Option<Window>,
    /// Numbers the windows, so that the end of one is not taken for the end of the next.
    started: u64,
    /// Why the browser is used, once it was.
    problem: Option<String>,
    exiting: bool,
}

struct Window {
    number: u64,
    site: Site,
    orders: ChildStdin,
    process: Arc<Mutex<Child>>,
    asked: Option<String>,
    address: String,
    focused: bool,
}

impl Window {
    fn order(&mut self, order: &Order) -> std::io::Result<()> {
        send(&mut self.orders, order)
    }
}

fn send(orders: &mut ChildStdin, line: &impl serde::Serialize) -> std::io::Result<()> {
    let mut bytes = serde_json::to_vec(line)?;
    bytes.push(b'\n');
    orders.write_all(&bytes)?;
    orders.flush()
}

impl HarnessWindow {
    pub fn new(options: WindowOptions, toaster: Arc<dyn Toaster>, data: &Path, icon: PathBuf, version: String) -> Self {
        let shared = Arc::new(Shared { options, toaster, state: Mutex::default(), ended: Condvar::new() });
        Self { shared, profiles: data.join("chat"), placement: data.join("chat-window.json"), icon, version }
    }

    /// Opens the window, or brings the open one forward, at the conversation if one is named.
    pub fn open(&self, target: Target) {
        let mut state = self.shared.state();
        if state.exiting {
            return;
        }
        if let Some(window) = state.window.as_mut().filter(|window| window.site == target.site) {
            crate::platform::let_come_forward(window.process.lock().expect("window process lock").id());
            if window.order(&Order::Open { conversation: target.conversation.clone(), token: target.token.clone() }).is_ok() {
                window.asked = target.conversation.or(window.asked.take());
                return;
            }
        }
        // None is open, or it shows another address of Harness. Dropping it closes it.
        state.window = None;
        match self.start(&target, state.started + 1) {
            Ok((window, reports)) => {
                let (number, process, shared) = (window.number, window.process.clone(), self.shared.clone());
                state.started = number;
                state.window = Some(window);
                drop(state);
                let _ = std::thread::Builder::new().name("harness-window".into()).spawn(move || shared.follow(number, &process, reports));
            }
            Err(error) => {
                drop(state);
                self.shared.use_browser(&target.site.address(target.conversation.as_deref()), format!("The Harness window could not start: {error}"));
            }
        }
    }

    fn start(&self, target: &Target, number: u64) -> std::io::Result<(Window, ChildStdout)> {
        let private = |dir: &Path| ensure_private_dir(dir).map_err(|failure| std::io::Error::other(failure.message));
        let profile = self.profiles.join(&target.instance_id);
        private(&self.profiles)?;
        private(&profile)?;
        remove_others(&self.profiles, &profile);
        let (program, arguments) = self.shared.options.command.split_first().ok_or(std::io::ErrorKind::NotFound)?;
        let mut command = Command::new(program);
        command.args(arguments).stdin(Stdio::piped()).stdout(Stdio::piped());
        // What started the companion is not what asked for this window.
        for name in ["XDG_ACTIVATION_TOKEN", "DESKTOP_STARTUP_ID"] {
            match &target.token {
                Some(token) => command.env(name, token),
                None => command.env_remove(name),
            };
        }
        let mut child = command.spawn()?;
        crate::platform::let_come_forward(child.id());
        let (Some(mut orders), Some(reports)) = (child.stdin.take(), child.stdout.take()) else { return Err(std::io::ErrorKind::BrokenPipe.into()) };
        let process = Arc::new(Mutex::new(child));
        let start = Start { origin: target.site.origin().to_owned(), conversation: target.conversation.clone(), profile, placement: self.placement.clone(), icon: self.icon.clone(), version: self.version.clone() };
        // One that has already ended is seen by the thread that follows it, with its reason.
        let _ = send(&mut orders, &start);
        Ok((Window { number, site: target.site.clone(), orders, process, asked: target.conversation.clone(), address: String::new(), focused: false }, reports))
    }

    /// Whether a person is looking at Harness in the window, which then tells them of a turn by itself.
    pub fn is_watched(&self) -> bool {
        self.shared.state().window.as_ref().is_some_and(|window| window.focused && window.site.is_app(&window.address))
    }

    /// Whether the window is open, and the conversation it shows.
    pub fn shown(&self) -> Option<Option<String>> {
        self.shared.state().window.as_ref().map(|window| window.site.conversation(&window.address))
    }

    /// Why Harness opens in the browser, once it did.
    pub fn problem(&self) -> Option<String> {
        self.shared.state().problem.clone()
    }

    /// Closes the window for good, for the companion's exit, and waits until it is gone.
    pub fn close(&self) {
        let mut state = self.shared.state();
        state.exiting = true;
        if let Some(window) = &mut state.window {
            // A process that takes no orders is ended below.
            let _ = window.order(&Order::Close);
        }
        let Some(process) = state.window.as_ref().map(|window| window.process.clone()) else { return };
        // The thread that follows the window sees its end, and ends a process that takes too long over it.
        let running = |_: &mut State| process.lock().expect("window process lock").try_wait().is_ok_and(|status| status.is_none());
        let (_state, waited) = self.shared.ended.wait_timeout_while(state, CLOSE_WAIT, running).expect("window lock");
        if waited.timed_out() {
            let _ = process.lock().expect("window process lock").kill();
        }
    }
}

impl Shared {
    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().expect("window lock")
    }

    /// Reads one window's reports until it ends.
    fn follow(&self, number: u64, process: &Mutex<Child>, reports: ChildStdout) {
        let (mut seen, mut problem) = (false, None);
        for line in std::io::BufReader::new(reports).lines().map_while(Result::ok) {
            match serde_json::from_str(&line) {
                Ok(Report::State { address, focused }) => {
                    seen = true;
                    let mut state = self.state();
                    // A window that opens again after an installation answers what Settings said.
                    state.problem = None;
                    if let Some(window) = state.window.as_mut().filter(|window| window.number == number) {
                        (window.address, window.focused) = (address, focused);
                    }
                }
                Ok(Report::Unavailable { reason }) => problem = Some(reason),
                // Harness opened from here on takes a new window.
                Ok(Report::Closing) => break,
                Err(_) => {}
            }
        }
        let mut state = self.state();
        let ended = state.window.take_if(|window| window.number == number);
        let exiting = state.exiting;
        drop(state);
        reap(process);
        // Under the lock, so that `close` cannot miss it between its look and its wait.
        let state = self.state();
        self.ended.notify_all();
        drop(state);
        if let Some(window) = ended {
            if problem.is_none() && !seen {
                problem = Some("The Harness window ended before it opened.".into());
            }
            if let Some(problem) = problem.filter(|_| !exiting) {
                self.use_browser(&window.site.address(window.asked.as_deref()), problem);
            }
        }
    }

    /// Opens the browser, and says why the first time.
    fn use_browser(&self, address: &str, problem: String) {
        let opened = (self.options.browser)(address);
        let (title, instead) = if opened { ("Harness opened in your browser", "Harness opens in your browser instead.") } else { ("Harness could not be opened", "Your browser could not be opened either.") };
        // The desktop shows four lines at most, so what the title says is only in the settings window's text.
        if self.state().problem.replace(format!("{problem} {instead} {ENGINE_HELP}")).is_none() {
            self.toaster.show(Notice { conversation: None, title: title.into(), body: format!("{problem} {ENGINE_HELP}") });
        }
    }
}

/// Waits for a process that said it is closing, or whose output has ended. The lock is free in between, for whoever has to end it.
fn reap(process: &Mutex<Child>) {
    let until = Instant::now() + CLOSE_WAIT;
    loop {
        let mut child = process.lock().expect("window process lock");
        match child.try_wait() {
            Ok(None) if Instant::now() < until => {}
            Ok(None) => {
                let _ = child.kill();
                let _ = child.wait();
                return;
            }
            Ok(Some(_)) | Err(_) => return,
        }
        drop(child);
        std::thread::sleep(Duration::from_millis(20));
    }
}

/// A sign-in to a Harness this computer no longer belongs to. What cannot be removed now goes at the next opening.
fn remove_others(profiles: &Path, keep: &Path) {
    for entry in std::fs::read_dir(profiles).into_iter().flatten().flatten() {
        if entry.path() != keep {
            let _ = std::fs::remove_dir_all(entry.path());
        }
    }
}

/// Windows made of a shell script: they say what a test needs, and write down what they are told.
#[cfg(all(test, unix))]
mod tests {
    use super::*;

    const ID: &str = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11";
    /// Keeps every line in the file named by the second argument, and ends when told to.
    const FOLLOW: &str = r#"while read -r line; do printf '%s\n' "$line" >> "$1"; case $line in *'"close"'*) exit 0 ;; esac; done"#;

    #[derive(Default)]
    struct Shown(Mutex<Vec<Notice>>);

    impl Toaster for Shown {
        fn show(&self, notice: Notice) {
            self.0.lock().unwrap().push(notice);
        }
    }

    struct Bed {
        root: PathBuf,
        window: HarnessWindow,
        notices: Arc<Shown>,
        browsed: Arc<Mutex<Vec<String>>>,
    }

    impl Bed {
        fn new(script: &str) -> Self {
            Self::with(vec!["/bin/sh".into(), "-c".into(), script.into(), "window".into()])
        }

        fn with(mut command: Vec<OsString>) -> Self {
            let root = std::env::temp_dir().join(format!("hc-window-{}", uuid::Uuid::new_v4()));
            ensure_private_dir(&root).unwrap();
            command.push(root.join("lines").into());
            let (notices, browsed) = (Arc::new(Shown::default()), Arc::new(Mutex::new(Vec::new())));
            let opened = browsed.clone();
            let browser = Arc::new(move |address: &str| {
                opened.lock().unwrap().push(address.to_owned());
                true
            });
            let window = HarnessWindow::new(WindowOptions { command, browser }, notices.clone(), &root, root.join("icon"), "1.0.0".into());
            Self { root, window, notices, browsed }
        }

        fn open(&self, origin: &str, conversation: Option<&str>) {
            self.window.open(Target { site: Site::new(origin).unwrap(), instance_id: "one".into(), conversation: conversation.map(str::to_owned), token: None });
        }

        fn lines(&self) -> Vec<String> {
            std::fs::read_to_string(self.root.join("lines")).unwrap_or_default().lines().map(str::to_owned).collect()
        }
    }

    impl Drop for Bed {
        fn drop(&mut self) {
            self.window.close();
            let _ = std::fs::remove_dir_all(&self.root);
        }
    }

    fn wait_for(what: &str, mut done: impl FnMut() -> bool) {
        let until = Instant::now() + Duration::from_secs(20);
        while !done() {
            assert!(Instant::now() < until, "timed out waiting for {what}");
            std::thread::sleep(Duration::from_millis(10));
        }
    }

    fn says(address: &str, focused: bool) -> String {
        format!(r#"echo '{{"report":"state","address":"{address}","focused":{focused}}}'"#)
    }

    #[test]
    fn one_window_goes_where_it_is_told_and_keeps_its_own_folder() {
        let bed = Bed::new(&format!("{}\n{FOLLOW}", says(&format!("https://h.example/?conversation={ID}#/chat"), true)));
        std::fs::create_dir_all(bed.root.join("chat/another/deep")).unwrap();
        assert_eq!(bed.window.shown(), None);
        bed.open("https://h.example", None);
        wait_for("the conversation", || bed.window.shown() == Some(Some(ID.into())));
        assert!(bed.window.is_watched());
        bed.open("https://h.example", Some(ID));
        wait_for("both lines", || bed.lines().len() == 2);
        let start: Start = serde_json::from_str(&bed.lines()[0]).unwrap();
        assert_eq!((start.origin.as_str(), start.conversation.as_deref(), start.profile), ("https://h.example", None, bed.root.join("chat/one")));
        assert_eq!(serde_json::from_str::<Order>(&bed.lines()[1]).unwrap(), Order::Open { conversation: Some(ID.into()), token: None });
        assert!(bed.root.join("chat/one").is_dir() && !bed.root.join("chat/another").exists(), "the sign-in to a Harness this computer left is gone");

        bed.window.close();
        assert_eq!(bed.window.shown(), None);
        bed.open("https://h.example", None);
        assert_eq!((bed.window.shown(), bed.lines().len()), (None, 3), "none opens while the companion ends");
        assert!(bed.browsed.lock().unwrap().is_empty() && bed.notices.0.lock().unwrap().is_empty());
    }

    #[test]
    fn harness_at_another_address_gets_a_new_window() {
        let bed = Bed::new(FOLLOW);
        bed.open("https://h.example", None);
        bed.open("https://moved.example", None);
        wait_for("the second start", || bed.lines().iter().any(|line| line.contains("moved.example")));
        assert_eq!(bed.lines().iter().filter(|line| line.contains("origin")).count(), 2);
        assert_eq!(bed.window.shown(), Some(None));
    }

    #[test]
    fn a_person_who_is_signed_out_or_elsewhere_is_not_told_by_the_page() {
        for (address, focused) in [("https://h.example/", true), ("https://h.example/#/chat", false), ("", true)] {
            let bed = Bed::new(&format!("{}\necho '{{\"report\":\"new\"}}'\ntouch \"$1.said\"\n{FOLLOW}", says(address, focused)));
            bed.open("https://h.example", None);
            wait_for("the report", || bed.root.join("lines.said").exists());
            assert!(!bed.window.is_watched(), "{address:?} {focused}");
        }
    }

    #[test]
    fn the_browser_takes_over_where_no_window_opens_and_the_reason_is_told_once() {
        let unavailable = r#"read -r start; echo '{"report":"unavailable","reason":"No engine."}'; exit 1"#;
        for (bed, reason) in [
            (Bed::new(unavailable), "No engine."),
            (Bed::new("exit 0"), "The Harness window ended before it opened."),
            (Bed::with(vec!["/nonexistent/window".into()]), "The Harness window could not start:"),
        ] {
            for round in 1..=2 {
                bed.open("https://h.example", Some(ID));
                wait_for("the browser", || bed.browsed.lock().unwrap().len() == round);
            }
            assert_eq!(*bed.browsed.lock().unwrap(), [format!("https://h.example/?conversation={ID}"), format!("https://h.example/?conversation={ID}")]);
            wait_for("the reason", || bed.window.problem().is_some());
            let problem = bed.window.problem().unwrap();
            assert!(problem.starts_with(reason) && problem.contains("Harness opens in your browser instead.") && problem.contains(ENGINE_HELP), "{problem}");
            wait_for("the notice", || !bed.notices.0.lock().unwrap().is_empty());
            let notices = bed.notices.0.lock().unwrap();
            assert_eq!((notices.len(), notices[0].title.as_str(), notices[0].body.as_str()), (1, "Harness opened in your browser", problem.replace("Harness opens in your browser instead. ", "").as_str()));
        }
    }

    #[test]
    fn a_window_that_does_not_close_is_ended() {
        let bed = Bed::new("trap '' TERM; echo $$ > \"$1\"; while :; do sleep 0.1; done");
        bed.open("https://h.example", None);
        wait_for("the window", || !bed.lines().is_empty());
        let process = PathBuf::from(format!("/proc/{}", bed.lines()[0]));
        assert!(process.exists());
        let started = Instant::now();
        bed.window.close();
        assert!(started.elapsed() < CLOSE_WAIT * 2);
        wait_for("its end", || !process.exists());
    }
}
