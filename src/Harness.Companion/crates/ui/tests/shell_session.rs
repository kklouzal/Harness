//! The real shell on real servers: a private session bus and a private Xvfb, started by re-running
//! this binary under `dbus-run-session`. `harness = false` because windows need the main thread. Input
//! only reaches windows of this test, on its own server. Requires `Xvfb` and `dbus-run-session`.
#[cfg(not(target_os = "linux"))]
fn main() {}

#[cfg(target_os = "linux")]
fn main() {
    linux::main();
}

#[cfg(target_os = "linux")]
mod linux {
    use harness_companion_desktop::DesktopBackend;
    use harness_companion_desktop::linux::x11::X11Backend;
    use harness_companion_ui::{ActivitySnapshot, NotificationsOff, SettingsSnapshot, TrayDetail, TrayState, UiHost, run};
    use std::collections::HashMap;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Arc, Mutex};
    use std::time::{Duration, Instant};
    use x11rb::connection::Connection;
    use x11rb::protocol::xproto::{AtomEnum, ClientMessageEvent, ConnectionExt as _, CreateWindowAux, EventMask, InputFocus, Window, WindowClass};
    use x11rb::rust_connection::RustConnection;
    use zbus::{OwnedObjectPath, OwnedVariant, Variant, block_on};

    #[derive(Default)]
    struct Host {
        stopped: AtomicBool,
        exiting: AtomicBool,
        show_settings: AtomicBool,
        state: Mutex<Option<TrayState>>,
        calls: Mutex<Vec<String>>,
    }

    impl UiHost for Host {
        fn tray_state(&self) -> TrayState {
            if self.stopped.load(Ordering::SeqCst) {
                return TrayState::Stopped;
            }
            self.state.lock().unwrap().unwrap_or(TrayState::Idle)
        }
        fn tray_detail(&self) -> TrayDetail {
            TrayDetail { agent_stopped: self.stopped.load(Ordering::SeqCst), reason: "server_unreachable".into(), ..Default::default() }
        }
        fn activity(&self) -> ActivitySnapshot {
            ActivitySnapshot::default()
        }
        fn settings(&self) -> SettingsSnapshot {
            SettingsSnapshot {
                connection: "Connected".into(),
                computer_name: "test".into(),
                ..Default::default()
            }
        }
        fn stop_agent(&self) {
            self.stopped.store(true, Ordering::SeqCst);
            self.calls.lock().unwrap().push("stop".into());
        }
        fn resume_agent(&self) {
            self.stopped.store(false, Ordering::SeqCst);
            self.calls.lock().unwrap().push("resume".into());
        }
        fn exit(&self) {
            self.calls.lock().unwrap().push("exit".into());
            self.exiting.store(true, Ordering::SeqCst);
        }
        fn retry_connection(&self) {}
        fn set_start_at_sign_in(&self, _: bool) {}
        fn set_direct_control(&self, _: bool) {}
        fn set_glow(&self, _: bool) {}
        fn set_notifications_off(&self, _: NotificationsOff) {}
        fn open_harness(&self, _: Option<String>) {
            self.calls.lock().unwrap().push("open".into());
        }
        fn import_registration(&self, _: &std::path::Path) -> Result<String, String> {
            Err("no".into())
        }
        fn diagnostics(&self) -> String {
            String::new()
        }
        fn should_exit(&self) -> bool {
            self.exiting.load(Ordering::SeqCst)
        }
        fn take_show_settings_request(&self) -> bool {
            self.show_settings.swap(false, Ordering::SeqCst)
        }
        fn request_desktop_permission(&self) {
            self.calls.lock().unwrap().push("permission".into());
        }
    }

    fn wait_until(what: &str, seconds: u64, mut done: impl FnMut() -> bool) {
        let started = Instant::now();
        while !done() {
            if started.elapsed() > Duration::from_secs(seconds) {
                eprintln!("FAILED: timed out waiting for {what}");
                std::process::exit(1);
            }
            std::thread::sleep(Duration::from_millis(50));
        }
    }

    /// Top-level windows of the test's server, by title.
    fn windows_by_title(display: &str) -> HashMap<String, Window> {
        let (conn, screen) = RustConnection::connect(Some(display)).unwrap();
        let root = conn.setup().roots[screen].root;
        let mut found = HashMap::new();
        let mut pending = vec![root];
        while let Some(window) = pending.pop() {
            let Ok(cookie) = conn.query_tree(window) else { continue };
            let Ok(tree) = cookie.reply() else { continue };
            pending.extend(tree.children);
            let name = conn.get_property(false, window, AtomEnum::WM_NAME, AtomEnum::ANY, 0, 256).unwrap().reply().ok();
            let mapped = conn.get_window_attributes(window).unwrap().reply().is_ok_and(|attributes| attributes.map_state == x11rb::protocol::xproto::MapState::VIEWABLE);
            if let Some(name) = name
                && mapped
                && !name.value.is_empty()
            {
                found.insert(String::from_utf8_lossy(&name.value).into_owned(), window);
            }
        }
        found
    }

    fn focus(display: &str, window: Window) {
        let (conn, _) = RustConnection::connect(Some(display)).unwrap();
        conn.set_input_focus(InputFocus::PARENT, window, x11rb::CURRENT_TIME).unwrap().check().unwrap();
    }

    /// Asks a window to close, as a window manager or a taskbar does.
    fn close(display: &str, title: &str) {
        let (conn, _) = RustConnection::connect(Some(display)).unwrap();
        let atom = |name: &str| conn.intern_atom(false, name.as_bytes()).unwrap().reply().unwrap().atom;
        let message = ClientMessageEvent::new(32, windows_by_title(display)[title], atom("WM_PROTOCOLS"), [atom("WM_DELETE_WINDOW"), 0, 0, 0, 0]);
        conn.send_event(false, message.window, EventMask::NO_EVENT, message).unwrap().check().unwrap();
    }

    /// A window over the whole screen, so the ones under it are not drawn until it goes with this connection.
    fn cover(display: &str) -> RustConnection {
        let (conn, screen) = RustConnection::connect(Some(display)).unwrap();
        let (root, window) = (conn.setup().roots[screen].root, conn.generate_id().unwrap());
        let look = CreateWindowAux::new().override_redirect(1).background_pixel(0);
        conn.create_window(x11rb::COPY_DEPTH_FROM_PARENT, window, root, 0, 0, 1280, 800, 0, WindowClass::INPUT_OUTPUT, 0, &look).unwrap().check().unwrap();
        conn.map_window(window).unwrap().check().unwrap();
        // Time for the server's word on it to reach the windows underneath.
        std::thread::sleep(Duration::from_secs(1));
        conn
    }

    /// Presses Tab `tabs` times then Space through XTEST, which activates a focused egui button.
    fn activate_button(display: &str, tabs: usize) {
        let backend = X11Backend::open_unwatched(display).unwrap();
        let mut input = backend.input().unwrap();
        for _ in 0..tabs {
            input.key("TAB", true).unwrap();
            input.key("TAB", false).unwrap();
            std::thread::sleep(Duration::from_millis(150));
        }
        input.key("SPACE", true).unwrap();
        std::thread::sleep(Duration::from_millis(80));
        input.key("SPACE", false).unwrap();
    }

    struct Watcher {
        items: Arc<Mutex<Vec<String>>>,
    }

    #[zbus::interface(name = "org.kde.StatusNotifierWatcher")]
    impl Watcher {
        fn register_status_notifier_item(&self, service: &str, #[zbus(header)] header: zbus::message::Header<'_>) {
            let sender = header.sender().map(ToString::to_string).unwrap_or_default();
            // An item may register by object path, with the sender as its service.
            let service = if service.starts_with('/') { sender } else { service.to_owned() };
            self.items.lock().unwrap().push(service);
        }
        fn register_status_notifier_host(&self, _service: &str) {}
        #[zbus(property)]
        fn is_status_notifier_host_registered(&self) -> bool {
            true
        }
        #[zbus(property)]
        fn protocol_version(&self) -> i32 {
            0
        }
        #[zbus(property)]
        fn registered_status_notifier_items(&self) -> Vec<String> {
            self.items.lock().unwrap().clone()
        }
    }

    fn start_watcher(items: &Arc<Mutex<Vec<String>>>) -> zbus::Connection {
        let watcher = zbus::connection::Builder::session()
            .name("org.kde.StatusNotifierWatcher")
            .serve_at("/StatusNotifierWatcher", Watcher { items: items.clone() })
            .build();
        block_on(watcher).unwrap()
    }

    type IconList = Vec<(i32, i32, Vec<u8>)>;

    async fn item_proxy<'a>(bus: &'a zbus::Connection, service: &'a str) -> zbus::Proxy<'a> {
        zbus::Proxy::new(bus, service.to_owned(), "/StatusNotifierItem", "org.kde.StatusNotifierItem").await.unwrap()
    }

    async fn menu_proxy<'a>(bus: &'a zbus::Connection, service: &'a str) -> zbus::Proxy<'a> {
        let path: OwnedObjectPath = item_proxy(bus, service).await.get_property("Menu").await.unwrap();
        zbus::Proxy::new(bus, service.to_owned(), path, "com.canonical.dbusmenu").await.unwrap()
    }

    fn pixmap(bus: &zbus::Connection, service: &str) -> IconList {
        block_on(async { item_proxy(bus, service).await.get_property("IconPixmap").await }).unwrap()
    }

    fn tooltip(bus: &zbus::Connection, service: &str) -> String {
        let (_, _, _, description): (String, IconList, String, String) =
            block_on(async { item_proxy(bus, service).await.get_property("ToolTip").await }).unwrap();
        description
    }

    /// The menu's entries as (id, label), from `GetLayout`.
    fn menu_entries(bus: &zbus::Connection, service: &str) -> Vec<(i32, String)> {
        type MenuNode = (i32, HashMap<String, OwnedVariant>, Vec<OwnedVariant>);
        let (_, layout): (u32, MenuNode) =
            block_on(async { menu_proxy(bus, service).await.call("GetLayout", &(0i32, -1i32, Vec::<String>::new())).await }).unwrap();
        let mut entries = Vec::new();
        for child in layout.2 {
            let Variant::Structure(structure) = &*child else { continue };
            let fields = structure.fields();
            let Variant::I32(id) = fields[0] else { continue };
            let Variant::Dict(properties) = &fields[1] else { continue };
            let label: Option<String> = properties.get(&"label").ok().flatten();
            if let Some(label) = label {
                entries.push((id, label));
            }
        }
        entries
    }

    fn click_menu(bus: &zbus::Connection, service: &str, label: &str) {
        let entries = menu_entries(bus, service);
        let id = entries.iter().find(|entry| entry.1 == label).unwrap_or_else(|| panic!("{label} is not in {entries:?}")).0;
        let _: () = block_on(async { menu_proxy(bus, service).await.call("Event", &(id, "clicked", Variant::from(0i32), 0u32)).await }).unwrap();
    }

    /// With no watcher on the bus: the always-visible window, its actions, and it refuses to close.
    fn no_tray_scenario(display: String) {
        let host = Arc::new(Host::default());
        let driver_host = host.clone();
        let driver = std::thread::spawn(move || {
            let host = driver_host;
            wait_until("the always-visible window", 30, || windows_by_title(&display).contains_key("Harness Companion"));
            std::thread::sleep(Duration::from_millis(500));
            let window = windows_by_title(&display)["Harness Companion"];
            focus(&display, window);
            std::thread::sleep(Duration::from_millis(300));
            // Open Harness, Activity, Settings, Stop Agent, Exit: four tabs reach Stop Agent.
            activate_button(&display, 4);
            wait_until("Stop Agent through the window", 10, || host.stopped.load(Ordering::SeqCst));

            // The button now resumes, in the same place. Focus stays on it, so Space is enough.
            activate_button(&display, 0);
            wait_until("Resume Agent through the window", 10, || !host.stopped.load(Ordering::SeqCst));

            // Activity from the window opens the read-only view beside it.
            let window = windows_by_title(&display)["Harness Companion"];
            focus(&display, window);
            std::thread::sleep(Duration::from_millis(200));
            let backend = X11Backend::open_unwatched(&display).unwrap();
            let mut input = backend.input().unwrap();
            input.key("SHIFT", true).unwrap();
            input.key("TAB", true).unwrap();
            input.key("TAB", false).unwrap();
            std::thread::sleep(Duration::from_millis(100));
            input.key("TAB", true).unwrap();
            input.key("TAB", false).unwrap();
            input.key("SHIFT", false).unwrap();
            drop(input);
            std::thread::sleep(Duration::from_millis(200));
            activate_button(&display, 0);
            wait_until("the Activity window", 20, || windows_by_title(&display).contains_key("Harness Companion Activity"));

            // A second launch's request opens Settings too.
            host.show_settings.store(true, Ordering::SeqCst);
            wait_until("the Settings window", 20, || windows_by_title(&display).contains_key("Harness Companion Settings"));
            // Exit from the host closes everything and `run` returns.
            host.exiting.store(true, Ordering::SeqCst);
        });
        run(host.clone()).unwrap();
        driver.join().unwrap();
        let calls = host.calls.lock().unwrap().clone();
        assert_eq!(calls, ["stop", "resume"], "{calls:?}");
        println!("no tray scenario: ok");
    }

    fn tray_scenario(display: String) {
        let items = Arc::new(Mutex::new(Vec::new()));
        let watcher = start_watcher(&items);
        let host = Arc::new(Host::default());
        let driver_host = host.clone();
        let driver_items = items.clone();
        let driver = std::thread::spawn(move || {
            let host = driver_host;
            let items = driver_items;
            let bus = block_on(zbus::Connection::session()).unwrap();
            wait_until("the item to register", 20, || !items.lock().unwrap().is_empty());
            let service = items.lock().unwrap()[0].clone();

            // No window while a tray is hosted: nothing rendered until someone asks.
            assert!(windows_by_title(&display).is_empty(), "{:?}", windows_by_title(&display));

            let labels = |bus: &zbus::Connection| -> Vec<String> { menu_entries(bus, &service).into_iter().map(|entry| entry.1).collect() };
            wait_until("the menu", 10, || labels(&bus) == ["Open Harness", "Activity", "Settings", "Stop Agent", "Turn Off Screen Glow", "Exit"]);

            // Every state has its own icon, and the tooltip says what it means.
            let mut seen: Vec<IconList> = Vec::new();
            for (state, text) in [
                (TrayState::Idle, "Idle"),
                (TrayState::Working, "Working"),
                (TrayState::Controlling, "Controlling"),
                (TrayState::Disconnected, "Disconnected: server_unreachable"),
            ] {
                *host.state.lock().unwrap() = Some(state);
                wait_until(text, 10, || tooltip(&bus, &service).starts_with(text));
                let icon = pixmap(&bus, &service);
                assert!(!icon.is_empty());
                assert!(!seen.contains(&icon), "{text} repeats another state's icon");
                seen.push(icon);
            }
            *host.state.lock().unwrap() = Some(TrayState::Idle);

            // Stop Agent from the menu, which then offers Resume Agent and shows the Stopped state.
            click_menu(&bus, &service, "Stop Agent");
            wait_until("Stop Agent", 10, || host.stopped.load(Ordering::SeqCst));
            wait_until("the Resume Agent label", 10, || labels(&bus) == ["Open Harness", "Activity", "Settings", "Resume Agent", "Turn Off Screen Glow", "Exit"]);
            wait_until("the Stopped tooltip", 10, || tooltip(&bus, &service).starts_with("Stopped"));
            assert!(!seen.contains(&pixmap(&bus, &service)), "Stopped has its own icon");
            click_menu(&bus, &service, "Resume Agent");
            wait_until("Resume Agent", 10, || !host.stopped.load(Ordering::SeqCst));

            // Harness from the menu, and from a click on the icon itself.
            click_menu(&bus, &service, "Open Harness");
            wait_until("Open Harness", 10, || host.calls.lock().unwrap().iter().filter(|call| *call == "open").count() == 1);
            let _: () = block_on(async { item_proxy(&bus, &service).await.call("Activate", &(0i32, 0i32)).await }).unwrap();
            wait_until("the icon's click", 10, || host.calls.lock().unwrap().iter().filter(|call| *call == "open").count() == 2);

            // Menu entries open windows, and a window can be closed again.
            click_menu(&bus, &service, "Activity");
            wait_until("the Activity window", 30, || windows_by_title(&display).contains_key("Harness Companion Activity"));
            let open = |title: &str| windows_by_title(&display).contains_key(title);
            let (activity, settings) = ("Harness Companion Activity", "Harness Companion Settings");
            click_menu(&bus, &service, "Settings");
            wait_until("the Settings window", 20, || open(settings));
            std::thread::sleep(Duration::from_secs(1));
            assert!(open(settings) && open(activity), "opening Settings must leave Activity open");
            close(&display, activity);
            wait_until("Activity to close and Settings to stay", 10, || !open(activity) && open(settings));

            // A window nobody can see is not drawn, and neither is one opened from it: the menu must still open it…
            let covered = cover(&display);
            click_menu(&bus, &service, "Activity");
            wait_until("Activity opened from under another window", 20, || open(activity) && open(settings));
            // …and closing one from the taskbar must close it for good.
            drop(covered);
            let covered = cover(&display);
            close(&display, settings);
            wait_until("Settings to close under another window", 10, || !open(settings) && open(activity));
            std::thread::sleep(Duration::from_secs(1));
            assert!(!open(settings), "the closed window came back");
            drop(covered);

            // Exit from the menu ends `run`, with the windows open.
            click_menu(&bus, &service, "Exit");
        });
        run(host.clone()).unwrap();
        driver.join().unwrap();
        assert_eq!(*host.calls.lock().unwrap(), ["stop", "resume", "open", "open", "exit"]);
        drop(watcher);
        println!("tray scenario: ok");
    }

    /// The host going away brings the always-visible window, and its return takes it away.
    fn watcher_loss_scenario(display: String) {
        let items = Arc::new(Mutex::new(Vec::new()));
        let watcher = start_watcher(&items);
        let host = Arc::new(Host::default());
        let driver_host = host.clone();
        let driver_items = items.clone();
        let driver = std::thread::spawn(move || {
            let host = driver_host;
            wait_until("the item to register", 20, || !driver_items.lock().unwrap().is_empty());
            assert!(windows_by_title(&display).is_empty());
            drop(watcher);
            wait_until("the window after the host left", 30, || windows_by_title(&display).contains_key("Harness Companion"));
            driver_items.lock().unwrap().clear();
            let watcher = start_watcher(&driver_items);
            wait_until("the window closing when a host returned", 30, || !windows_by_title(&display).contains_key("Harness Companion"));
            host.exiting.store(true, Ordering::SeqCst);
            drop(watcher);
        });
        run(host).unwrap();
        driver.join().unwrap();
        println!("watcher loss scenario: ok");
    }

    pub fn main() {
        const MARKER: &str = "HARNESS_UI_TEST_INSIDE";
        if std::env::var_os(MARKER).is_none() {
            let filter_args: Vec<String> = std::env::args().skip(1).collect();
            if filter_args.iter().any(|argument| argument == "--list") {
                return;
            }
            let mut xvfb = std::process::Command::new("Xvfb")
                // Else the server resets whenever its last client leaves, and refuses who connects meanwhile.
                .args(["-displayfd", "1", "-noreset", "-nolisten", "tcp", "-screen", "0", "1280x800x24"])
                .stdout(std::process::Stdio::piped())
                .stderr(std::process::Stdio::null())
                .spawn()
                .expect("Xvfb is required for this test");
            let mut line = String::new();
            std::io::BufRead::read_line(&mut std::io::BufReader::new(xvfb.stdout.take().unwrap()), &mut line).unwrap();
            let display = format!(":{}", line.trim());
            let runtime = std::env::temp_dir().join(format!("hcui-{}", std::process::id()));
            std::fs::create_dir_all(&runtime).unwrap();
            std::fs::set_permissions(&runtime, std::os::unix::fs::PermissionsExt::from_mode(0o700)).unwrap();
            let done = std::env::temp_dir().join(format!("hcui-done-{}", std::process::id()));
            let status = std::process::Command::new("dbus-run-session")
                .arg("--")
                .arg(std::env::current_exe().unwrap())
                .env(MARKER, &done)
                .env("DISPLAY", &display)
                .env("XDG_SESSION_TYPE", "x11")
                .env("XDG_RUNTIME_DIR", &runtime)
                .env_remove("WAYLAND_DISPLAY")
                .env_remove("XAUTHORITY")
                .status()
                .unwrap();
            let _ = xvfb.kill();
            let _ = xvfb.wait();
            let _ = std::fs::remove_dir_all(&runtime);
            assert!(status.success(), "the session failed: {status}");
            assert!(std::fs::read_to_string(&done).is_ok_and(|text| text == "done"), "the scenarios did not all finish");
            let _ = std::fs::remove_file(done);
            return;
        }
        // A driver's failed check would otherwise leave `run` waiting on the main thread for good.
        let report = std::panic::take_hook();
        std::panic::set_hook(Box::new(move |panic| {
            report(panic);
            std::process::exit(1);
        }));
        let display = std::env::var("DISPLAY").unwrap();
        no_tray_scenario(display.clone());
        tray_scenario(display.clone());
        watcher_loss_scenario(display);
        // A marker file, because a stray process exit would also report success.
        std::fs::write(std::env::var_os(MARKER).unwrap(), "done").unwrap();
    }
}
