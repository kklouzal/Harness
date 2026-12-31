//! The WebView2 Runtime, which Windows 11 has and most of Windows 10 got through updates. Microsoft's own loader finds it. That
//! loader is a library, so this one program carries it and writes it into the window's own folder.
//!
//! Everything here runs on the thread that made the window, except the reading of orders, which sends it a message.
use crate::site::{Site, Verdict, show_script};
use crate::{NO_ANSWER, Order, Placement, Report, Start, UNTRUSTED, follow_orders, is_gateway_failure, opening_page, report, state, unreachable_page, user_agent};
use std::cell::{Cell, RefCell};
use std::collections::VecDeque;
use std::ffi::c_void;
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use webview2_com::Microsoft::Web::WebView2::Win32::*;
use webview2_com::{
    AcceleratorKeyPressedEventHandler, CoreWebView2EnvironmentOptions, CreateCoreWebView2ControllerCompletedHandler, CreateCoreWebView2EnvironmentCompletedHandler, DocumentTitleChangedEventHandler, ExecuteScriptCompletedHandler,
    NavigationCompletedEventHandler, NavigationStartingEventHandler, NewWindowRequestedEventHandler, PermissionRequestedEventHandler, ProcessFailedEventHandler, ServerCertificateErrorDetectedEventHandler, SourceChangedEventHandler,
    WindowCloseRequestedEventHandler, take_pwstr,
};
use windows::Win32::Foundation::{HANDLE, HINSTANCE, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
use windows::Win32::Graphics::Gdi::{COLOR_WINDOW, GetMonitorInfoW, GetSysColorBrush, MONITOR_DEFAULTTONEAREST, MONITORINFO, MonitorFromWindow};
use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx};
use windows::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW};
use windows::Win32::UI::HiDpi::{AdjustWindowRectExForDpi, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, GetDpiForWindow, SetProcessDpiAwarenessContext};
use windows::Win32::UI::Input::KeyboardAndMouse::{GetKeyState, VK_CONTROL, VK_W};
use windows::Win32::UI::Shell::ShellExecuteW;
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::{BOOL, Error, HRESULT, HSTRING, Interface, PCWSTR, PWSTR, Result as WinResult, s, w};

pub const ENGINE_HELP: &str = "To get Harness in its own window, install the Runtime: developer.microsoft.com/microsoft-edge/webview2";

/// See webview2/README.md.
const LOADER: &[u8] = include_bytes!("../webview2/WebView2Loader.dll");
/// Its license asks to be with every copy.
const LOADER_LICENSE: &[u8] = include_bytes!("../webview2/LICENSE.txt");
/// The first Runtime with everything used here; the newest of it is the event about a certificate.
const OLDEST_RUNTIME: &str = "102.0.1245.22";

const CLASS: PCWSTR = w!("HarnessWindow");
const STYLE: WINDOW_STYLE = WS_OVERLAPPEDWINDOW;
/// An order is waiting.
const ORDER: u32 = WM_APP;
/// The page said that closing would lose something.
const LOSES_WORK: u32 = WM_APP + 1;
/// A page that does not answer that question in this time is closed.
const LEAVE_TIMER: usize = 1;
const LEAVE_WAIT_MS: u32 = 3000;
/// Asks the page as closing a tab does: its handler cancels the event when a queued message or a file would be lost.
const LEAVE_SCRIPT: PCWSTR = w!("dispatchEvent(new Event('beforeunload', { cancelable: true }))");

type CreateEnvironment = unsafe extern "system" fn(PCWSTR, PCWSTR, *mut c_void, *mut c_void) -> HRESULT;
type FindRuntime = unsafe extern "system" fn(PCWSTR, *mut PWSTR) -> HRESULT;

/// One window with one page: Harness itself, or a page of its own that it opened beside itself.
#[derive(Clone)]
struct Pane {
    window: HWND,
    controller: ICoreWebView2Controller,
    view: ICoreWebView2,
}

struct Ui {
    site: Site,
    /// Harness's own window. The others exist only as panes.
    window: HWND,
    placement: PathBuf,
    icons: [HANDLE; 2],
    /// How the page knows it is in this window (web/src/companionWindow.ts).
    version: String,
    environment: RefCell<Option<ICoreWebView2Environment>>,
    panes: RefCell<Vec<Pane>>,
    orders: Arc<Mutex<VecDeque<Order>>>,
    reported: RefCell<Option<Report>>,
    /// Where the page was last sent.
    wanted: RefCell<String>,
    /// A page of this program's own is on its way, or shown.
    own_coming: Cell<bool>,
    own_shown: Cell<bool>,
    /// The page on its way met a certificate this computer does not trust. The end of its navigation does not name that reason.
    distrusted: Cell<bool>,
    active: Cell<bool>,
    /// The page has been asked whether closing loses something.
    leaving: Cell<bool>,
    ended: Cell<Option<Result<(), String>>>,
}

thread_local! {
    /// The one `Ui`, for the window procedure. It lives until the process ends.
    static UI: Cell<Option<&'static Ui>> = const { Cell::new(None) };
}

pub fn run(start: Start, site: Site) -> Result<(), String> {
    let failed = |error: Error| format!("The Harness window could not open: {}", error.message());
    let (create_environment, find_runtime) = open_loader(&start.profile)?;
    // SAFETY: every call is made on this thread, in the order its documentation asks for, and every text outlives its call.
    unsafe {
        let mut version = PWSTR::null();
        if find_runtime(PCWSTR::null(), &mut version).is_err() || take_pwstr(version).is_empty() {
            return Err("The Microsoft Edge WebView2 Runtime is not installed on this computer.".into());
        }
        // Without it, on a system that refuses, Windows scales the window itself.
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok().map_err(failed)?;
        let class = WNDCLASSW { lpfnWndProc: Some(on_message), hInstance: instance(), lpszClassName: CLASS, hCursor: LoadCursorW(None, IDC_ARROW).map_err(failed)?, hbrBackground: GetSysColorBrush(COLOR_WINDOW), ..Default::default() };
        if RegisterClassW(&class) == 0 {
            return Err(failed(Error::from_thread()));
        }
        let window = new_window().map_err(failed)?;
        let placement = Placement::load(&start.placement);
        let orders = Arc::new(Mutex::new(VecDeque::new()));
        let ui: &'static Ui = Box::leak(Box::new(Ui {
            wanted: RefCell::new(site.address(start.conversation.as_deref())),
            site,
            window,
            placement: start.placement,
            icons: [load_icon(&start.icon, SM_CXICON), load_icon(&start.icon, SM_CXSMICON)],
            version: start.version,
            environment: RefCell::new(None),
            panes: RefCell::new(Vec::new()),
            orders: orders.clone(),
            reported: RefCell::new(None),
            own_coming: Cell::new(false),
            own_shown: Cell::new(false),
            distrusted: Cell::new(false),
            active: Cell::new(false),
            leaving: Cell::new(false),
            ended: Cell::new(None),
        }));
        UI.set(Some(ui));
        ui.set_icons(window);
        place(window, placement.width, placement.height);
        let _ = ShowWindow(window, if placement.maximized { SW_SHOWMAXIMIZED } else { SW_SHOWNORMAL });
        let _ = SetForegroundWindow(window);

        let target = window.0 as isize;
        follow_orders(move |order| {
            orders.lock().expect("orders lock").push_back(order);
            // It fails once the window is gone, and nobody waits for the order then.
            let _ = PostMessageW(Some(HWND(target as *mut c_void)), ORDER, WPARAM(0), LPARAM(0));
        })
        .map_err(|e| format!("The Harness window could not start: {e}"))?;

        let created = CreateCoreWebView2EnvironmentCompletedHandler::create(Box::new(move |result, environment| {
            ui.start(result.and_then(|()| environment.ok_or_else(Error::empty)));
            Ok(())
        }));
        let options = CoreWebView2EnvironmentOptions::default();
        options.set_target_compatible_browser_version(OLDEST_RUNTIME.into());
        let options: ICoreWebView2EnvironmentOptions = options.into();
        create_environment(PCWSTR::null(), PCWSTR(HSTRING::from(start.profile.as_path()).as_ptr()), options.as_raw(), created.as_raw()).ok().map_err(failed)?;

        let mut message = MSG::default();
        while GetMessageW(&mut message, None, 0, 0).0 > 0 {
            let _ = TranslateMessage(&message);
            DispatchMessageW(&message);
            if let Some(result) = ui.ended.take() {
                // Closing a view hands the page's last writes to the browser process, which outlives this one for that.
                for pane in ui.panes.take() {
                    let _ = pane.controller.Close();
                }
                return result;
            }
        }
        Ok(())
    }
}

/// Microsoft's loader and its two functions. The file is written again when it is not, byte for byte, the one in this program.
fn open_loader(folder: &Path) -> Result<(CreateEnvironment, FindRuntime), String> {
    let file = folder.join("WebView2Loader.dll");
    if std::fs::read(&file).ok().as_deref() != Some(LOADER) {
        let written = std::fs::write(folder.join("WebView2Loader.license.txt"), LOADER_LICENSE).and_then(|()| std::fs::write(&file, LOADER));
        written.map_err(|e| format!("Harness's folder on this computer cannot be written: {e}"))?;
    }
    let failed = |error: Error| format!("The WebView2 loader did not start: {}", error.message());
    // SAFETY: the library stays loaded until the process ends, and the two types are its documented signatures.
    unsafe {
        let library = LoadLibraryExW(PCWSTR(HSTRING::from(file.as_path()).as_ptr()), None, LOAD_LIBRARY_SEARCH_SYSTEM32).map_err(failed)?;
        let create = GetProcAddress(library, s!("CreateCoreWebView2EnvironmentWithOptions")).ok_or_else(|| failed(Error::from_thread()))?;
        let find = GetProcAddress(library, s!("GetAvailableCoreWebView2BrowserVersionString")).ok_or_else(|| failed(Error::from_thread()))?;
        Ok((std::mem::transmute::<unsafe extern "system" fn() -> isize, CreateEnvironment>(create), std::mem::transmute::<unsafe extern "system" fn() -> isize, FindRuntime>(find)))
    }
}

fn instance() -> HINSTANCE {
    // SAFETY: a null name asks for the program itself, which is always there.
    unsafe { GetModuleHandleW(None) }.map(Into::into).unwrap_or_default()
}

fn new_window() -> WinResult<HWND> {
    // SAFETY: the class is registered and the texts are constants.
    unsafe { CreateWindowExW(WINDOW_EX_STYLE(0), CLASS, w!("Harness"), STYLE, CW_USEDEFAULT, CW_USEDEFAULT, CW_USEDEFAULT, CW_USEDEFAULT, None, None, Some(instance()), None) }
}

fn load_icon(file: &Path, size: SYSTEM_METRICS_INDEX) -> HANDLE {
    let file: Vec<u16> = file.as_os_str().encode_wide().chain([0]).collect();
    // SAFETY: the path outlives the call. A window without this icon gets the system's.
    unsafe {
        let size = GetSystemMetrics(size);
        LoadImageW(None, PCWSTR(file.as_ptr()), IMAGE_ICON, size, size, LR_LOADFROMFILE).unwrap_or_default()
    }
}

/// How much the frame and the title add to a page's size.
fn frame(window: HWND) -> (i32, i32) {
    let mut frame = RECT::default();
    // SAFETY: the window is live and the pointer is valid for the call.
    let _ = unsafe { AdjustWindowRectExForDpi(&mut frame, STYLE, false, WINDOW_EX_STYLE(0), GetDpiForWindow(window)) };
    (frame.right - frame.left, frame.bottom - frame.top)
}

/// Gives the page this size, in units of 1/96 inch, in the middle of the display the window is on, or as much of it as fits there.
fn place(window: HWND, width: i32, height: i32) {
    // SAFETY: the window is live and the pointers are valid for each call.
    unsafe {
        let mut info = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
        if !GetMonitorInfoW(MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST), &mut info).as_bool() {
            return;
        }
        let (dpi, frame, room) = (GetDpiForWindow(window) as i32, frame(window), info.rcWork);
        let width = (width * dpi / 96 + frame.0).min(room.right - room.left);
        let height = (height * dpi / 96 + frame.1).min(room.bottom - room.top);
        let _ = SetWindowPos(window, None, (room.left + room.right - width) / 2, (room.top + room.bottom - height) / 2, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

/// A text one of the engine's calls hands over. One it does not hand over is empty, which no address of Harness's is.
fn read(get: impl FnOnce(*mut PWSTR) -> WinResult<()>) -> String {
    let mut text = PWSTR::null();
    if get(&mut text).is_ok() { take_pwstr(text) } else { String::new() }
}

impl Ui {
    fn pane(&self, window: HWND) -> Option<Pane> {
        self.panes.borrow().iter().find(|pane| pane.window == window).cloned()
    }

    fn set_icons(&self, window: HWND) {
        for (which, icon) in [ICON_BIG, ICON_SMALL].into_iter().zip(self.icons) {
            // SAFETY: the window is live, and the icons stay loaded until the process ends.
            unsafe { SendMessageW(window, WM_SETICON, Some(WPARAM(which as usize)), Some(LPARAM(icon.0 as isize))) };
        }
    }

    fn start(&'static self, environment: WinResult<ICoreWebView2Environment>) {
        let end = |error: Error| self.ended.set(Some(Err(format!("The WebView2 Runtime could not start: {}", error.message()))));
        let made = environment.and_then(|environment| {
            *self.environment.borrow_mut() = Some(environment);
            self.fill(self.window, move |pane| match pane {
                Ok(pane) => {
                    let page = opening_page(&self.wanted.borrow());
                    self.show_own(&page);
                    if self.active.get() {
                        // SAFETY: the view is live.
                        let _ = unsafe { pane.controller.MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC) };
                    }
                }
                Err(error) => end(error),
            })
        });
        if let Err(error) = made {
            end(error);
        }
    }

    /// Puts a view in a window, ready for its first page.
    fn fill(&'static self, window: HWND, done: impl FnOnce(WinResult<Pane>) + 'static) -> WinResult<()> {
        let environment = self.environment.borrow().clone().ok_or_else(Error::empty)?;
        let created = CreateCoreWebView2ControllerCompletedHandler::create(Box::new(move |result, controller| {
            // SAFETY: the engine calls this on the window's thread with a controller that is live.
            done(result.and_then(|()| controller.ok_or_else(Error::empty)).and_then(|controller| unsafe {
                let pane = Pane { window, view: controller.CoreWebView2()?, controller };
                self.prepare(&pane)?;
                self.panes.borrow_mut().push(pane.clone());
                self.fit(window);
                Ok(pane)
            }));
            Ok(())
        }));
        // SAFETY: the window is live.
        unsafe { environment.CreateCoreWebView2Controller(window, &created) }
    }

    /// What holds for every view: no way into this program, where it may go, and what it may ask for.
    unsafe fn prepare(&'static self, pane: &Pane) -> WinResult<()> {
        let (window, main) = (pane.window, pane.window == self.window);
        let (view, mut token) = (&pane.view, 0i64);
        // SAFETY: the view is live, and the engine keeps each handler as long as the view.
        unsafe {
            let settings = view.Settings()?;
            settings.SetAreDevToolsEnabled(false)?;
            settings.SetAreHostObjectsAllowed(false)?;
            settings.SetIsWebMessageEnabled(false)?;
            settings.SetIsBuiltInErrorPageEnabled(false)?;
            let settings: ICoreWebView2Settings2 = settings.cast()?;
            settings.SetUserAgent(&HSTRING::from(user_agent(&read(|out| settings.UserAgent(out)), &self.version)))?;

            let starting = NavigationStartingEventHandler::create(Box::new(move |_, args| args.map_or(Ok(()), |args| self.navigation_starting(window, &args))));
            view.add_NavigationStarting(&starting, &mut token)?;
            let asked = NewWindowRequestedEventHandler::create(Box::new(move |_, args| args.map_or(Ok(()), |args| self.window_requested(&args))));
            view.add_NewWindowRequested(&asked, &mut token)?;
            let asked = PermissionRequestedEventHandler::create(Box::new(move |_, args| args.map_or(Ok(()), |args| self.permission_requested(&args))));
            view.add_PermissionRequested(&asked, &mut token)?;
            // Without this the engine shows a page of its own, which offers to go on to a server nobody can vouch for.
            let distrusted = ServerCertificateErrorDetectedEventHandler::create(Box::new(move |_, args| {
                self.distrusted.set(self.distrusted.get() || main);
                args.map_or(Ok(()), |args| args.SetAction(COREWEBVIEW2_SERVER_CERTIFICATE_ERROR_ACTION_CANCEL))
            }));
            view.cast::<ICoreWebView2_14>()?.add_ServerCertificateErrorDetected(&distrusted, &mut token)?;
            let titled = DocumentTitleChangedEventHandler::create(Box::new(move |view, _| {
                let title = view.map(|view| read(|out| view.DocumentTitle(out))).unwrap_or_default();
                SetWindowTextW(window, &HSTRING::from(if title.is_empty() { "Harness" } else { &title }))
            }));
            view.add_DocumentTitleChanged(&titled, &mut token)?;
            let closing = WindowCloseRequestedEventHandler::create(Box::new(move |_, _| {
                // Not from inside the view's own event.
                PostMessageW(Some(window), WM_CLOSE, WPARAM(0), LPARAM(0))
            }));
            view.add_WindowCloseRequested(&closing, &mut token)?;
            let pressed = AcceleratorKeyPressedEventHandler::create(Box::new(move |_, args| {
                let Some(args) = args else { return Ok(()) };
                let (mut kind, mut key) = (COREWEBVIEW2_KEY_EVENT_KIND::default(), 0);
                args.KeyEventKind(&mut kind)?;
                args.VirtualKey(&mut key)?;
                if kind == COREWEBVIEW2_KEY_EVENT_KIND_KEY_DOWN && key == u32::from(VK_W.0) && GetKeyState(i32::from(VK_CONTROL.0)) < 0 {
                    args.SetHandled(true)?;
                    PostMessageW(Some(window), WM_CLOSE, WPARAM(0), LPARAM(0))?;
                }
                Ok(())
            }));
            pane.controller.add_AcceleratorKeyPressed(&pressed, &mut token)?;
            if !main {
                return Ok(());
            }
            let moved = SourceChangedEventHandler::create(Box::new(move |_, _| {
                self.report_state();
                Ok(())
            }));
            view.add_SourceChanged(&moved, &mut token)?;
            let completed = NavigationCompletedEventHandler::create(Box::new(move |_, args| args.map_or(Ok(()), |args| self.navigation_completed(&args))));
            view.add_NavigationCompleted(&completed, &mut token)?;
            let ended = ProcessFailedEventHandler::create(Box::new(move |_, args| {
                let mut kind = COREWEBVIEW2_PROCESS_FAILED_KIND::default();
                args.map_or(Ok(()), |args| args.ProcessFailedKind(&mut kind))?;
                match kind {
                    COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED => self.show_failure("The page stopped working on this computer."),
                    // Every view is gone with it. The engine starts the other processes again by itself.
                    COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED => self.close(),
                    _ => {}
                }
                Ok(())
            }));
            view.add_ProcessFailed(&ended, &mut token)
        }
    }

    unsafe fn navigation_starting(&self, window: HWND, args: &ICoreWebView2NavigationStartingEventArgs) -> WinResult<()> {
        // SAFETY: the arguments are live during their event.
        unsafe {
            let address = read(|out| args.Uri(out));
            // A page this program wrote arrives as an address with the whole page in it.
            if window == self.window && self.own_coming.take() && address.starts_with("data:text/html") {
                return Ok(());
            }
            let verdict = self.site.judge(&address);
            if verdict == Verdict::Inside {
                if window == self.window && address != "about:blank" {
                    self.own_shown.set(false);
                    self.distrusted.set(false);
                    *self.wanted.borrow_mut() = address;
                }
                return Ok(());
            }
            args.SetCancel(true)?;
            if verdict == Verdict::Outside {
                open_outside(&address);
            }
            // A second window that has shown nothing was only on its way there.
            let shown = self.pane(window).map(|pane| read(|out| pane.view.Source(out))).unwrap_or_default();
            if window != self.window && (shown.is_empty() || shown == "about:blank") {
                PostMessageW(Some(window), WM_CLOSE, WPARAM(0), LPARAM(0))?;
            }
            Ok(())
        }
    }

    unsafe fn navigation_completed(&self, args: &ICoreWebView2NavigationCompletedEventArgs) -> WinResult<()> {
        let (mut good, mut status, mut answer) = (BOOL::default(), COREWEBVIEW2_WEB_ERROR_STATUS::default(), 0);
        // SAFETY: the arguments are live during their event, and the pointers are valid for each call.
        unsafe {
            args.IsSuccess(&mut good)?;
            args.WebErrorStatus(&mut status)?;
            args.cast::<ICoreWebView2NavigationCompletedEventArgs2>()?.HttpStatusCode(&mut answer)?;
        }
        // Any other answer that is an error, such as 404, is a page the server wrote.
        if (good.as_bool() || answer != 0) && !is_gateway_failure(answer.into()) {
            self.report_state();
            return Ok(());
        }
        self.show_failure(match status {
            _ if self.distrusted.get() => UNTRUSTED,
            // Another page, or this program's own rule, took its place.
            COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED => return Ok(()),
            COREWEBVIEW2_WEB_ERROR_STATUS_HOST_NAME_NOT_RESOLVED => "This computer did not find Harness's address on the network.",
            COREWEBVIEW2_WEB_ERROR_STATUS_DISCONNECTED => "This computer is not connected to a network.",
            _ => NO_ANSWER,
        });
        Ok(())
    }

    /// Harness opens some of its own pages beside itself, such as an attachment in full size. They get a window with the same limits.
    unsafe fn window_requested(&'static self, args: &ICoreWebView2NewWindowRequestedEventArgs) -> WinResult<()> {
        // SAFETY: the deferral keeps the arguments live until it completes.
        unsafe {
            let address = read(|out| args.Uri(out));
            args.SetHandled(true)?;
            match self.site.judge(&address) {
                Verdict::Refused => return Ok(()),
                Verdict::Outside => {
                    open_outside(&address);
                    return Ok(());
                }
                Verdict::Inside => {}
            }
            let (deferral, args, window) = (args.GetDeferral()?, args.clone(), new_window()?);
            self.set_icons(window);
            place(window, 1000, 760);
            self.fill(window, move |pane| {
                match pane.and_then(|pane| args.SetNewWindow(&pane.view)) {
                    Ok(()) => {
                        let _ = ShowWindow(window, SW_SHOWNORMAL);
                    }
                    Err(_) => self.close_second(window),
                }
                let _ = deferral.Complete();
            })
            .inspect_err(|_| self.close_second(window))
        }
    }

    /// The microphone and the clipboard, about which the engine asks the person, and no other hardware or data. Harness's own pages only.
    unsafe fn permission_requested(&self, args: &ICoreWebView2PermissionRequestedEventArgs) -> WinResult<()> {
        let mut kind = COREWEBVIEW2_PERMISSION_KIND::default();
        // SAFETY: the arguments are live during their event.
        unsafe {
            args.PermissionKind(&mut kind)?;
            let known = [COREWEBVIEW2_PERMISSION_KIND_MICROPHONE, COREWEBVIEW2_PERMISSION_KIND_CLIPBOARD_READ, COREWEBVIEW2_PERMISSION_KIND_AUTOPLAY, COREWEBVIEW2_PERMISSION_KIND_MULTIPLE_AUTOMATIC_DOWNLOADS].contains(&kind);
            let inside = self.site.judge(&read(|out| args.Uri(out))) == Verdict::Inside;
            args.SetState(if known && inside { COREWEBVIEW2_PERMISSION_STATE_DEFAULT } else { COREWEBVIEW2_PERMISSION_STATE_DENY })
        }
    }

    fn address(&self) -> String {
        // SAFETY: a pane's view is live.
        self.pane(self.window).map(|pane| read(|out| unsafe { pane.view.Source(out) })).unwrap_or_default()
    }

    fn report_state(&self) {
        // Nothing of Harness is shown by this program's own pages, so nothing in the window tells of a turn either.
        let state = state(if self.own_shown.get() { String::new() } else { self.address() }, self.active.get());
        if self.reported.borrow().as_ref() != Some(&state) {
            report(&state);
            *self.reported.borrow_mut() = Some(state);
        }
    }

    fn show_failure(&self, problem: &str) {
        let page = unreachable_page(&self.wanted.borrow(), problem);
        self.show_own(&page);
        self.report_state();
    }

    fn show_own(&self, page: &str) {
        self.own_shown.set(true);
        self.own_coming.set(true);
        if let Some(pane) = self.pane(self.window) {
            // SAFETY: the view is live and the text outlives the call.
            let _ = unsafe { pane.view.NavigateToString(&HSTRING::from(page)) };
        }
    }

    fn follow(&self, order: Order) {
        let Order::Open { conversation, .. } = order else { return self.close() };
        // SAFETY: the window and a pane's view are live, and the texts outlive the calls.
        unsafe {
            if IsIconic(self.window).as_bool() {
                let _ = ShowWindow(self.window, SW_RESTORE);
            }
            let _ = SetForegroundWindow(self.window);
            let Some(id) = conversation else { return };
            match self.pane(self.window) {
                Some(pane) if !self.own_shown.get() && self.site.is_app(&self.address()) => {
                    let _ = pane.view.ExecuteScript(&HSTRING::from(show_script(&self.site, &id)), None);
                }
                Some(pane) => {
                    let _ = pane.view.Navigate(&HSTRING::from(self.site.address(Some(&id))));
                }
                // The view is not there yet and goes there first.
                None => *self.wanted.borrow_mut() = self.site.address(Some(&id)),
            }
        }
    }

    /// The person closes the window. The page may ask first, when a queued message or a file would be lost.
    fn ask_to_close(&'static self) {
        let pane = self.pane(self.window).filter(|_| !self.own_shown.get());
        let Some(pane) = pane else { return self.close() };
        if self.leaving.replace(true) {
            return;
        }
        let answered = ExecuteScriptCompletedHandler::create(Box::new(move |result, value| {
            // The timer may have closed the window already.
            if self.leaving.take() {
                // SAFETY: the window is live until the process ends.
                unsafe {
                    let _ = KillTimer(Some(self.window), LEAVE_TIMER);
                    if result.is_ok() && value == "false" {
                        // A question runs its own message loop, which must not happen inside the view's callback.
                        return PostMessageW(Some(self.window), LOSES_WORK, WPARAM(0), LPARAM(0));
                    }
                }
                self.close();
            }
            Ok(())
        }));
        // SAFETY: the window and the view are live.
        unsafe {
            SetTimer(Some(self.window), LEAVE_TIMER, LEAVE_WAIT_MS, None);
            if pane.view.ExecuteScript(LEAVE_SCRIPT, &answered).is_err() {
                self.close();
            }
        }
    }

    fn close(&self) {
        let mut placed = WINDOWPLACEMENT { length: size_of::<WINDOWPLACEMENT>() as u32, ..Default::default() };
        // SAFETY: the window is live and the pointer is valid for the call.
        if unsafe { GetWindowPlacement(self.window, &mut placed) }.is_ok() {
            // The size it has when it neither fills the screen nor is minimized.
            let (size, frame, dpi) = (placed.rcNormalPosition, frame(self.window), unsafe { GetDpiForWindow(self.window) }.max(1) as i32);
            let maximized = placed.showCmd == SW_SHOWMAXIMIZED.0 as u32 || placed.showCmd == SW_SHOWMINIMIZED.0 as u32 && placed.flags.contains(WPF_RESTORETOMAXIMIZED);
            Placement { width: (size.right - size.left - frame.0) * 96 / dpi, height: (size.bottom - size.top - frame.1) * 96 / dpi, maximized }.save(&self.placement);
        }
        report(&Report::Closing);
        self.ended.set(Some(Ok(())));
    }

    fn close_second(&self, window: HWND) {
        let pane = self.pane(window);
        self.panes.borrow_mut().retain(|pane| pane.window != window);
        // SAFETY: the window is live, and its view goes before it.
        unsafe {
            if let Some(pane) = pane {
                let _ = pane.controller.Close();
            }
            let _ = DestroyWindow(window);
        }
    }

    /// The view fills its window, and rests while that is minimized.
    fn fit(&self, window: HWND) {
        let Some(pane) = self.pane(window) else { return };
        // SAFETY: the window and the view are live and the pointer is valid for the call.
        unsafe {
            let (mut area, hidden) = (RECT::default(), IsIconic(window).as_bool());
            let _ = pane.controller.SetIsVisible(!hidden);
            if !hidden && GetClientRect(window, &mut area).is_ok() {
                let _ = pane.controller.SetBounds(area);
            }
        }
    }
}

unsafe extern "system" fn on_message(window: HWND, message: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    // SAFETY: Windows calls this on the window's thread with that message's own parameters.
    unsafe {
        // The first messages arrive while the window is being made.
        let Some(ui) = UI.get() else { return DefWindowProcW(window, message, wparam, lparam) };
        let main = window == ui.window;
        match message {
            WM_SIZE => ui.fit(window),
            WM_MOVE => {
                if let Some(pane) = ui.pane(window) {
                    let _ = pane.controller.NotifyParentWindowPositionChanged();
                }
            }
            WM_DPICHANGED => {
                let area = &*(lparam.0 as *const RECT);
                let _ = SetWindowPos(window, None, area.left, area.top, area.right - area.left, area.bottom - area.top, SWP_NOZORDER | SWP_NOACTIVATE);
            }
            WM_GETMINMAXINFO => (*(lparam.0 as *mut MINMAXINFO)).ptMinTrackSize = POINT { x: 420, y: 340 },
            WM_SETFOCUS => {
                if let Some(pane) = ui.pane(window) {
                    let _ = pane.controller.MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
                }
            }
            WM_ACTIVATE => {
                if main {
                    ui.active.set(wparam.0 & 0xffff != WA_INACTIVE as usize);
                    ui.report_state();
                }
                // The default gives the window the focus.
                return DefWindowProcW(window, message, wparam, lparam);
            }
            WM_CLOSE if main => ui.ask_to_close(),
            WM_CLOSE => ui.close_second(window),
            WM_TIMER if wparam.0 == LEAVE_TIMER => {
                let _ = KillTimer(Some(window), LEAVE_TIMER);
                if ui.leaving.take() {
                    ui.close();
                }
            }
            LOSES_WORK => {
                let question = w!("The page has a queued message or a file that is not sent yet. It is lost when this window closes.\n\nClose Harness?");
                if MessageBoxW(Some(window), question, w!("Harness"), MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2) == IDYES {
                    ui.close();
                }
            }
            ORDER => {
                loop {
                    let next = ui.orders.lock().expect("orders lock").pop_front();
                    let Some(order) = next else { break };
                    ui.follow(order);
                }
            }
            _ => return DefWindowProcW(window, message, wparam, lparam),
        }
        LRESULT(0)
    }
}

/// Opens an address in the person's own browser or mail program.
pub fn open_outside(address: &str) -> bool {
    // SAFETY: the texts outlive the call. The result is a number above 32 when a program took the address.
    unsafe { ShellExecuteW(None, w!("open"), &HSTRING::from(address), None, None, SW_SHOWNORMAL) }.0 as isize > 32
}
