//! WebKitGTK 6.0, opened at run time: the companion must start on a desktop that does not have it, and one program carries every
//! role. Everything here runs on the thread that runs GTK, except the orders, which reach it through `g_idle_add`.
use crate::site::{Site, Verdict, show_script};
use crate::{NO_ANSWER, Order, Placement, Report, Start, UNTRUSTED, follow_orders, is_gateway_failure, report, state, unreachable_page, user_agent};
use std::cell::{Cell, RefCell};
use std::collections::VecDeque;
use std::ffi::{CStr, CString, c_char, c_double, c_int, c_uint, c_ulong, c_void};
use std::os::unix::ffi::OsStrExt;
use std::path::Path;
use std::sync::Mutex;

pub const ENGINE_HELP: &str = "To get Harness in its own window, install WebKitGTK 6.0 (Ubuntu: libwebkitgtk-6.0-4, Arch: webkitgtk-6.0).";

type Ptr = *mut c_void;
type Text = *const c_char;
type Finished = unsafe extern "C" fn(Ptr, Ptr, Ptr);

macro_rules! library {
    ($($file:literal { $(fn $name:ident($($arg:ty),*) $(-> $ret:ty)?;)* })*) => {
        /// The functions used, each found by name in its library.
        struct Library { $($($name: unsafe extern "C" fn($($arg),*) $(-> $ret)?,)*)* }

        impl Library {
            fn open() -> Result<Self, String> {
                // SAFETY: each symbol has the signature that library's documentation gives for the version its file name states.
                unsafe {
                    Ok(Self { $($($name: std::mem::transmute::<Ptr, unsafe extern "C" fn($($arg),*) $(-> $ret)?>(symbol(concat!($file, "\0"), concat!(stringify!($name), "\0"))?),)*)* })
                }
            }
        }
    };
}

library! {
    "libgobject-2.0.so.0" {
        fn g_object_new_with_properties(usize, c_uint, *const Text, *const Value) -> Ptr;
        fn g_object_ref(Ptr) -> Ptr;
        fn g_object_unref(Ptr);
        fn g_signal_connect_data(Ptr, Text, *const c_void, Ptr, Ptr, c_int) -> c_ulong;
        fn g_type_check_instance_is_a(Ptr, usize) -> c_int;
        fn g_value_init(*mut Value, usize) -> *mut Value;
        fn g_value_set_object(*mut Value, Ptr);
        fn g_value_unset(*mut Value);
    }
    "libglib-2.0.so.0" {
        fn g_free(Ptr);
        fn g_get_user_special_dir(c_int) -> Text;
        fn g_idle_add(unsafe extern "C" fn(Ptr) -> c_int, Ptr) -> c_uint;
        fn g_list_append(Ptr, Ptr) -> Ptr;
        fn g_list_free(Ptr);
        fn g_main_context_iteration(Ptr, c_int) -> c_int;
        fn g_set_application_name(Text);
        fn g_set_prgname(Text);
    }
    "libgio-2.0.so.0" {
        fn g_file_get_path(Ptr) -> *mut c_char;
        fn g_file_new_for_path(Text) -> Ptr;
        fn g_io_error_quark() -> u32;
        fn g_tls_error_quark() -> u32;
    }
    "libgtk-4.so.1" {
        fn gdk_texture_new_from_filename(Text, *mut *mut Error) -> Ptr;
        fn gdk_toplevel_set_icon_list(Ptr, Ptr);
        fn gtk_alert_dialog_choose(Ptr, Ptr, Ptr, Option<Finished>, Ptr);
        fn gtk_alert_dialog_choose_finish(Ptr, Ptr, *mut *mut Error) -> c_int;
        fn gtk_alert_dialog_get_type() -> usize;
        fn gtk_alert_dialog_set_buttons(Ptr, *const Text);
        fn gtk_alert_dialog_set_cancel_button(Ptr, c_int);
        fn gtk_alert_dialog_set_detail(Ptr, Text);
        fn gtk_alert_dialog_set_message(Ptr, Text);
        fn gtk_event_controller_get_widget(Ptr) -> Ptr;
        fn gtk_event_controller_key_new() -> Ptr;
        fn gtk_event_controller_set_propagation_phase(Ptr, c_int);
        fn gtk_file_dialog_new() -> Ptr;
        fn gtk_file_dialog_save(Ptr, Ptr, Ptr, Option<Finished>, Ptr);
        fn gtk_file_dialog_save_finish(Ptr, Ptr, *mut *mut Error) -> Ptr;
        fn gtk_file_dialog_set_initial_folder(Ptr, Ptr);
        fn gtk_file_dialog_set_initial_name(Ptr, Text);
        fn gtk_init_check() -> c_int;
        fn gtk_label_new(Text) -> Ptr;
        fn gtk_native_get_surface(Ptr) -> Ptr;
        fn gtk_overlay_add_overlay(Ptr, Ptr);
        fn gtk_overlay_new() -> Ptr;
        fn gtk_overlay_set_child(Ptr, Ptr);
        fn gtk_widget_add_controller(Ptr, Ptr);
        fn gtk_widget_get_root(Ptr) -> Ptr;
        fn gtk_widget_realize(Ptr);
        fn gtk_widget_set_visible(Ptr, c_int);
        fn gtk_window_destroy(Ptr);
        fn gtk_window_get_default_size(Ptr, *mut c_int, *mut c_int);
        fn gtk_window_is_active(Ptr) -> c_int;
        fn gtk_window_is_maximized(Ptr) -> c_int;
        fn gtk_window_maximize(Ptr);
        fn gtk_window_new() -> Ptr;
        fn gtk_window_present(Ptr);
        fn gtk_window_set_child(Ptr, Ptr);
        fn gtk_window_set_default_size(Ptr, c_int, c_int);
        fn gtk_window_set_startup_id(Ptr, Text);
        fn gtk_window_set_title(Ptr, Text);
    }
    "libwebkitgtk-6.0.so.4" {
        fn webkit_cookie_manager_set_persistent_storage(Ptr, Text, c_int);
        fn webkit_clipboard_permission_request_get_type() -> usize;
        fn webkit_download_cancel(Ptr);
        fn webkit_download_set_allow_overwrite(Ptr, c_int);
        fn webkit_download_set_destination(Ptr, Text);
        fn webkit_navigation_action_get_request(Ptr) -> Ptr;
        fn webkit_navigation_policy_decision_get_navigation_action(Ptr) -> Ptr;
        fn webkit_network_error_quark() -> u32;
        fn webkit_network_session_get_cookie_manager(Ptr) -> Ptr;
        fn webkit_network_session_new(Text, Text) -> Ptr;
        fn webkit_network_session_set_tls_errors_policy(Ptr, c_int);
        fn webkit_permission_request_allow(Ptr);
        fn webkit_permission_request_deny(Ptr);
        fn webkit_policy_decision_download(Ptr);
        fn webkit_policy_decision_ignore(Ptr);
        fn webkit_policy_error_quark() -> u32;
        fn webkit_response_policy_decision_get_response(Ptr) -> Ptr;
        fn webkit_response_policy_decision_is_main_frame_main_resource(Ptr) -> c_int;
        fn webkit_response_policy_decision_is_mime_type_supported(Ptr) -> c_int;
        fn webkit_settings_get_user_agent(Ptr) -> Text;
        fn webkit_settings_set_enable_media_stream(Ptr, c_int);
        fn webkit_settings_set_user_agent(Ptr, Text);
        fn webkit_uri_request_get_uri(Ptr) -> Text;
        fn webkit_uri_response_get_status_code(Ptr) -> c_uint;
        fn webkit_uri_response_get_uri(Ptr) -> Text;
        fn webkit_user_media_permission_is_for_audio_device(Ptr) -> c_int;
        fn webkit_user_media_permission_is_for_video_device(Ptr) -> c_int;
        fn webkit_user_media_permission_request_get_type() -> usize;
        fn webkit_web_view_evaluate_javascript(Ptr, Text, isize, Text, Text, Ptr, Option<Finished>, Ptr);
        fn webkit_web_view_get_is_web_process_responsive(Ptr) -> c_int;
        fn webkit_web_view_get_settings(Ptr) -> Ptr;
        fn webkit_web_view_get_title(Ptr) -> Text;
        fn webkit_web_view_get_type() -> usize;
        fn webkit_web_view_get_uri(Ptr) -> Text;
        fn webkit_web_view_get_zoom_level(Ptr) -> c_double;
        fn webkit_web_view_load_alternate_html(Ptr, Text, Text, Text);
        fn webkit_web_view_load_uri(Ptr, Text);
        fn webkit_web_view_reload(Ptr);
        fn webkit_web_view_set_zoom_level(Ptr, c_double);
        fn webkit_web_view_try_close(Ptr);
    }
}

/// `GValue`: a type and two words the library fills in.
#[repr(C)]
#[derive(Clone, Copy)]
struct Value([u64; 3]);

/// `GError`.
#[repr(C)]
struct Error {
    domain: u32,
    code: c_int,
    message: *mut c_char,
}

// Constants of WebKitGTK 6.0 and GTK 4 as their headers define them.
const TLS_ERRORS_FAIL: c_int = 1;
const USER_DIRECTORY_DOWNLOAD: c_int = 2;
const COOKIES_SQLITE: c_int = 1;
const DECISION_RESPONSE: c_int = 2;
const LOAD_COMMITTED: c_int = 2;
const ERROR_CANCELLED: c_int = 302;
const ERROR_INTERRUPTED_BY_POLICY: c_int = 102;
/// How WebKit says that it gave up a connection nobody answered, after 10 seconds.
const IO_ERROR_CANCELLED: c_int = 19;
const PHASE_CAPTURE: c_int = 1;
const CONTROL_MASK: c_int = 1 << 2;

/// SAFETY: both texts end in NUL, and the caller gives the symbol its documented type.
unsafe fn symbol(file: &str, name: &str) -> Result<Ptr, String> {
    // SAFETY: as above. A library stays open for the life of the process, and opening it again returns the same one.
    unsafe {
        let library = libc::dlopen(file.as_ptr().cast(), libc::RTLD_NOW);
        if library.is_null() {
            return Err(dl_error());
        }
        let found = libc::dlsym(library, name.as_ptr().cast());
        if found.is_null() { Err(dl_error()) } else { Ok(found) }
    }
}

fn dl_error() -> String {
    // SAFETY: dlerror returns null or a string that is valid until this thread's next dl call.
    let error = unsafe { libc::dlerror() };
    if error.is_null() { "a system library could not be opened".into() } else { read(error).unwrap_or_default() }
}

/// SAFETY of the call: `text` is null or a NUL-terminated string of the library that just returned it.
fn read(text: Text) -> Option<String> {
    // SAFETY: every caller passes such a string.
    (!text.is_null()).then(|| unsafe { CStr::from_ptr(text) }.to_string_lossy().into_owned())
}

/// Text for the libraries, which end it at the first NUL.
fn text(value: &str) -> CString {
    CString::new(value.replace('\0', " ")).unwrap_or_default()
}

fn path_text(path: &Path) -> Result<CString, String> {
    CString::new(path.as_os_str().as_bytes()).map_err(|_| format!("{} is not a usable path.", path.display()))
}

struct Ui {
    lib: Library,
    site: Site,
    window: Ptr,
    view: Ptr,
    /// Lies over the view until its first page.
    opening: Ptr,
    session: Ptr,
    icon: std::path::PathBuf,
    placement: std::path::PathBuf,
    orders: Mutex<VecDeque<Order>>,
    reported: RefCell<Option<Report>>,
    /// A page has been shown, so this computer can show the window.
    shown: Cell<bool>,
    /// What is shown is a page of this program's own, whatever the address says.
    own_shown: Cell<bool>,
    /// The microphone was allowed: asked once for as long as the window is open.
    microphone: Cell<bool>,
    ended: Cell<Option<Result<(), String>>>,
}

/// The one `Ui`, which lives until the process ends.
///
/// SAFETY: `data` is the pointer every handler was connected with.
unsafe fn ui(data: Ptr) -> &'static Ui {
    unsafe { &*data.cast::<Ui>() }
}

pub fn run(start: Start, site: Site) -> Result<(), String> {
    let lib = Library::open().map_err(|error| format!("WebKitGTK 6.0 is not installed ({error})."))?;
    // SAFETY: GTK is used from this thread only, after gtk_init_check, and every pointer below is what the call before returned.
    unsafe {
        // The desktop entry's name, so the desktop shows this window as Harness Companion's.
        (lib.g_set_prgname)(c"harness-companion".as_ptr());
        (lib.g_set_application_name)(c"Harness".as_ptr());
        if (lib.gtk_init_check)() == 0 {
            return Err("There is no display to show a window on.".into());
        }
        let data = path_text(&start.profile.join("data"))?;
        let cache = path_text(&start.profile.join("cache"))?;
        let session = (lib.webkit_network_session_new)(data.as_ptr(), cache.as_ptr());
        (lib.webkit_network_session_set_tls_errors_policy)(session, TLS_ERRORS_FAIL);
        let cookies = path_text(&start.profile.join("cookies.sqlite"))?;
        (lib.webkit_cookie_manager_set_persistent_storage)((lib.webkit_network_session_get_cookie_manager)(session), cookies.as_ptr(), COOKIES_SQLITE);
        let window = (lib.gtk_window_new)();
        let view = new_view(&lib, c"network-session", session);
        // A label, since WebKit draws nothing new from the moment it asks Harness until the answer, which can take half a minute.
        let opening = (lib.gtk_label_new)(c"Opening Harness\u{2026}".as_ptr());
        let layers = (lib.gtk_overlay_new)();
        (lib.gtk_overlay_set_child)(layers, view);
        (lib.gtk_overlay_add_overlay)(layers, opening);
        (lib.gtk_window_set_child)(window, layers);
        let settings = (lib.webkit_web_view_get_settings)(view);
        let agent = CStr::from_ptr((lib.webkit_settings_get_user_agent)(settings)).to_string_lossy().into_owned();
        (lib.webkit_settings_set_user_agent)(settings, text(&user_agent(&agent, &start.version)).as_ptr());
        (lib.webkit_settings_set_enable_media_stream)(settings, 1);

        let ui: &'static Ui = Box::leak(Box::new(Ui {
            lib,
            site,
            window,
            view,
            opening,
            session,
            icon: start.icon,
            placement: start.placement,
            orders: Mutex::new(VecDeque::new()),
            reported: RefCell::new(None),
            shown: Cell::new(false),
            own_shown: Cell::new(false),
            microphone: Cell::new(false),
            ended: Cell::new(None),
        }));
        let lib = &ui.lib;
        ui.fill(window, view);
        ui.connect(session, c"download-started", download_started as *const c_void);
        ui.connect(view, c"load-changed", load_changed as *const c_void);
        ui.connect(view, c"load-failed", load_failed as *const c_void);
        ui.connect(view, c"web-process-terminated", page_ended as *const c_void);
        ui.connect(view, c"close", page_closed as *const c_void);
        ui.connect(view, c"notify::uri", state_changed as *const c_void);
        ui.connect(window, c"notify::is-active", state_changed as *const c_void);
        ui.connect(window, c"close-request", close_requested as *const c_void);

        let placement = Placement::load(&ui.placement);
        (lib.gtk_window_set_title)(window, c"Harness".as_ptr());
        (lib.gtk_window_set_default_size)(window, placement.width, placement.height);
        if placement.maximized {
            (lib.gtk_window_maximize)(window);
        }
        let data = ui.data() as usize;
        follow_orders(move |order| {
            // g_idle_add may be called from any thread, and the `Ui` lives as long as the process.
            let ui = self::ui(data as Ptr);
            ui.orders.lock().expect("orders lock").push_back(order);
            (ui.lib.g_idle_add)(take_orders, data as Ptr);
        })
        .map_err(|e| format!("The Harness window could not start: {e}"))?;
        let address = ui.site.address(start.conversation.as_deref());
        (lib.webkit_web_view_load_uri)(view, text(&address).as_ptr());
        (lib.gtk_window_present)(window);
        loop {
            (lib.g_main_context_iteration)(std::ptr::null_mut(), 1);
            if let Some(result) = ui.ended.take() {
                // The page's last writes reach the network process while the window goes.
                (lib.gtk_window_destroy)(window);
                while (lib.g_main_context_iteration)(std::ptr::null_mut(), 0) != 0 {}
                (lib.g_object_unref)(ui.session);
                return result;
            }
        }
    }
}

/// A web view with one property that only its making can set.
///
/// SAFETY: `value` is an object of the type that property takes.
unsafe fn new_view(lib: &Library, property: &CStr, value: Ptr) -> Ptr {
    // SAFETY: a zeroed GValue is an uninitialized one, which g_value_init takes. The names and values outlive the call.
    unsafe {
        let kind = *value.cast::<*const usize>();
        let mut held = Value([0; 3]);
        (lib.g_value_init)(&mut held, *kind);
        (lib.g_value_set_object)(&mut held, value);
        let view = (lib.g_object_new_with_properties)((lib.webkit_web_view_get_type)(), 1, [property.as_ptr()].as_ptr(), &held);
        (lib.g_value_unset)(&mut held);
        view
    }
}

impl Ui {
    fn data(&'static self) -> Ptr {
        (&raw const *self).cast_mut().cast()
    }

    /// SAFETY: `handler` has the signature of that signal's handler.
    unsafe fn connect(&'static self, object: Ptr, signal: &CStr, handler: *const c_void) {
        unsafe { (self.lib.g_signal_connect_data)(object, signal.as_ptr(), handler, self.data(), std::ptr::null_mut(), 0) };
    }

    /// What holds for every view and its window: the icon, where the view may go, what it may ask for, and the keys.
    unsafe fn fill(&'static self, window: Ptr, view: Ptr) {
        let lib = &self.lib;
        // SAFETY: both are live objects, and each handler has its signal's signature.
        unsafe {
            self.connect(view, c"decide-policy", decide_policy as *const c_void);
            self.connect(view, c"create", create as *const c_void);
            self.connect(view, c"permission-request", permission_requested as *const c_void);
            self.connect(view, c"notify::title", title_changed as *const c_void);
            let keys = (lib.gtk_event_controller_key_new)();
            (lib.gtk_event_controller_set_propagation_phase)(keys, PHASE_CAPTURE);
            (lib.g_signal_connect_data)(keys, c"key-pressed".as_ptr(), key_pressed as *const c_void, self.data(), std::ptr::null_mut(), 0);
            (lib.gtk_widget_add_controller)(view, keys);
            self.set_icon(window);
        }
    }

    /// The window list on X11 shows this; Wayland takes the desktop entry's.
    unsafe fn set_icon(&self, window: Ptr) {
        let lib = &self.lib;
        let Ok(icon) = path_text(&self.icon) else { return };
        // SAFETY: a realized window has a surface, and that of a top-level window is a GdkToplevel, which keeps its own reference.
        unsafe {
            (lib.gtk_widget_realize)(window);
            let texture = (lib.gdk_texture_new_from_filename)(icon.as_ptr(), std::ptr::null_mut());
            if !texture.is_null() {
                let list = (lib.g_list_append)(std::ptr::null_mut(), texture);
                (lib.gdk_toplevel_set_icon_list)((lib.gtk_native_get_surface)(window), list);
                (lib.g_list_free)(list);
                (lib.g_object_unref)(texture);
            }
        }
    }

    fn address(&self) -> String {
        // SAFETY: the view is live.
        read(unsafe { (self.lib.webkit_web_view_get_uri)(self.view) }).unwrap_or_default()
    }

    fn report_state(&self) {
        // Nothing of Harness is shown by this program's own pages, so nothing in the window tells of a turn either.
        let address = if self.own_shown.get() { String::new() } else { self.address() };
        // SAFETY: the window is live.
        let state = state(address, unsafe { (self.lib.gtk_window_is_active)(self.window) } != 0);
        if self.reported.borrow().as_ref() != Some(&state) {
            report(&state);
            *self.reported.borrow_mut() = Some(state);
        }
    }

    fn follow(&'static self, order: Order) {
        let lib = &self.lib;
        match order {
            Order::Close => self.close(),
            // SAFETY: the window and the view are live, and the texts outlive the calls.
            Order::Open { conversation, token } => unsafe {
                if let Some(token) = token {
                    (lib.gtk_window_set_startup_id)(self.window, text(&token).as_ptr());
                }
                (lib.gtk_window_present)(self.window);
                let Some(id) = conversation else { return };
                if self.site.is_app(&self.address()) {
                    let script = text(&show_script(&self.site, &id));
                    (lib.webkit_web_view_evaluate_javascript)(self.view, script.as_ptr(), -1, std::ptr::null(), std::ptr::null(), std::ptr::null_mut(), None, std::ptr::null_mut());
                } else {
                    (lib.webkit_web_view_load_uri)(self.view, text(&self.site.address(Some(&id))).as_ptr());
                }
            },
        }
    }

    /// The person closes the window. The page may ask first, when a queued message or a file would be lost; its answer is the signal
    /// "close". A page that does not respond is not asked.
    fn ask_to_close(&self) {
        // SAFETY: the view is live.
        unsafe {
            if (self.lib.webkit_web_view_get_is_web_process_responsive)(self.view) != 0 {
                (self.lib.webkit_web_view_try_close)(self.view);
            } else {
                self.close();
            }
        }
    }

    fn close(&self) {
        let (mut width, mut height) = (0, 0);
        // SAFETY: the window is live and the pointers are valid for the call. GTK keeps the size as the person left it, apart from maximizing.
        let maximized = unsafe {
            (self.lib.gtk_window_get_default_size)(self.window, &mut width, &mut height);
            (self.lib.gtk_window_is_maximized)(self.window) != 0
        };
        Placement { width, height, maximized }.save(&self.placement);
        report(&Report::Closing);
        self.ended.set(Some(Ok(())));
    }

    fn show_failure(&self, address: &str, problem: &str) {
        self.own_shown.set(true);
        let page = text(&unreachable_page(address, problem));
        // SAFETY: the view is live and the texts outlive the call.
        unsafe { (self.lib.webkit_web_view_load_alternate_html)(self.view, page.as_ptr(), text(address).as_ptr(), std::ptr::null()) };
        self.report_state();
    }

    /// A question or a message over the window. `answered` gets the dialog, the result and `data`.
    unsafe fn ask(&self, message: &str, detail: &str, buttons: &[&CStr], answered: Option<Finished>, data: Ptr) {
        let lib = &self.lib;
        // SAFETY: the texts and the button list, which ends in null, outlive the calls that copy them. The dialog keeps itself alive while it is open.
        unsafe {
            let dialog = (lib.g_object_new_with_properties)((lib.gtk_alert_dialog_get_type)(), 0, std::ptr::null(), std::ptr::null());
            (lib.gtk_alert_dialog_set_message)(dialog, text(message).as_ptr());
            (lib.gtk_alert_dialog_set_detail)(dialog, text(detail).as_ptr());
            let names: Vec<Text> = buttons.iter().map(|name| name.as_ptr()).chain([std::ptr::null()]).collect();
            (lib.gtk_alert_dialog_set_buttons)(dialog, names.as_ptr());
            (lib.gtk_alert_dialog_set_cancel_button)(dialog, 0);
            (lib.gtk_alert_dialog_choose)(dialog, self.window, std::ptr::null_mut(), answered, data);
            (lib.g_object_unref)(dialog);
        }
    }
}

unsafe extern "C" fn take_orders(data: Ptr) -> c_int {
    let ui = unsafe { ui(data) };
    loop {
        let next = ui.orders.lock().expect("orders lock").pop_front();
        match next {
            Some(order) => ui.follow(order),
            None => return 0,
        }
    }
}

unsafe extern "C" fn close_requested(_window: Ptr, data: Ptr) -> c_int {
    unsafe { ui(data) }.ask_to_close();
    1
}

unsafe extern "C" fn page_closed(_view: Ptr, data: Ptr) {
    unsafe { ui(data) }.close();
}

unsafe extern "C" fn state_changed(_object: Ptr, _property: Ptr, data: Ptr) {
    unsafe { ui(data) }.report_state();
}

unsafe extern "C" fn title_changed(view: Ptr, _property: Ptr, data: Ptr) {
    let ui = unsafe { ui(data) };
    // SAFETY: the signal's own view is live, and its root is the window it is in, or null once it left it.
    unsafe {
        let (window, title) = ((ui.lib.gtk_widget_get_root)(view), (ui.lib.webkit_web_view_get_title)(view));
        if !window.is_null() {
            let empty = title.is_null() || *title == 0;
            (ui.lib.gtk_window_set_title)(window, if empty { c"Harness".as_ptr() } else { title });
        }
    }
}

unsafe extern "C" fn load_changed(_view: Ptr, event: c_int, data: Ptr) {
    let ui = unsafe { ui(data) };
    if event == LOAD_COMMITTED {
        ui.shown.set(true);
        // SAFETY: the label is live as long as the window.
        unsafe { (ui.lib.gtk_widget_set_visible)(ui.opening, 0) };
        // The address after a failure is often the one before it, and then nothing else says that the page is back.
        ui.report_state();
    }
}

unsafe extern "C" fn load_failed(_view: Ptr, _event: c_int, address: Text, error: *mut Error, data: Ptr) -> c_int {
    let ui = unsafe { ui(data) };
    // SAFETY: the signal passes a live error.
    let (domain, code, mut message) = unsafe { ((*error).domain, (*error).code, read((*error).message).unwrap_or_default()) };
    if domain == unsafe { (ui.lib.g_tls_error_quark)() } {
        message = UNTRUSTED.into();
    } else if domain == unsafe { (ui.lib.g_io_error_quark)() } && code == IO_ERROR_CANCELLED {
        message = NO_ANSWER.into();
    }
    let replaced = unsafe { domain == (ui.lib.webkit_network_error_quark)() && code == ERROR_CANCELLED || domain == (ui.lib.webkit_policy_error_quark)() && code == ERROR_INTERRUPTED_BY_POLICY };
    if !replaced {
        ui.show_failure(&read(address).unwrap_or_default(), &message);
    }
    1
}

/// The process that draws the page ended by itself. Before a first page, it cannot run on this computer at all.
unsafe extern "C" fn page_ended(_view: Ptr, _reason: c_int, data: Ptr) {
    let ui = unsafe { ui(data) };
    if ui.shown.get() {
        ui.show_failure(&ui.address(), "The page stopped working on this computer.");
    } else {
        ui.ended.set(Some(Err("WebKitGTK could not show a page on this computer.".into())));
    }
}

unsafe extern "C" fn decide_policy(view: Ptr, decision: Ptr, kind: c_int, data: Ptr) -> c_int {
    let ui = unsafe { ui(data) };
    let lib = &ui.lib;
    // SAFETY: the kind says which of the two decision types this live object is.
    unsafe {
        if kind == DECISION_RESPONSE {
            let page = (lib.webkit_response_policy_decision_is_main_frame_main_resource)(decision) != 0;
            let response = (lib.webkit_response_policy_decision_get_response)(decision);
            if page && view == ui.view && is_gateway_failure((lib.webkit_uri_response_get_status_code)(response).into()) {
                let address = read((lib.webkit_uri_response_get_uri)(response)).unwrap_or_default();
                (lib.webkit_policy_decision_ignore)(decision);
                ui.show_failure(&address, NO_ANSWER);
                return 1;
            }
            // A file the page cannot show is one to save.
            let save = page && (lib.webkit_response_policy_decision_is_mime_type_supported)(decision) == 0;
            if save {
                (lib.webkit_policy_decision_download)(decision);
            }
            return c_int::from(save);
        }
        let action = (lib.webkit_navigation_policy_decision_get_navigation_action)(decision);
        let address = read((lib.webkit_uri_request_get_uri)((lib.webkit_navigation_action_get_request)(action))).unwrap_or_default();
        let verdict = ui.site.judge(&address);
        if verdict == Verdict::Inside {
            // A page of this program's own is no address of Harness's.
            if view == ui.view && address != "about:blank" {
                ui.own_shown.set(false);
            }
            return 0;
        }
        (lib.webkit_policy_decision_ignore)(decision);
        if verdict == Verdict::Outside {
            open_outside(&address);
        }
        // A second window that has shown nothing was only on its way there.
        let nothing = read((lib.webkit_web_view_get_uri)(view)).is_none_or(|shown| shown.is_empty() || shown == "about:blank");
        if view != ui.view && nothing {
            let window = (lib.gtk_widget_get_root)(view);
            if !window.is_null() {
                (lib.gtk_window_destroy)(window);
            }
        }
        1
    }
}

/// Harness opens some of its own pages beside itself, such as an attachment in full size. They get a plain window with the same limits.
unsafe extern "C" fn create(view: Ptr, _action: Ptr, data: Ptr) -> Ptr {
    let ui = unsafe { ui(data) };
    // SAFETY: a related view shares the session and settings of the live view that asks for it.
    unsafe {
        let (window, related) = ((ui.lib.gtk_window_new)(), new_view(&ui.lib, c"related-view", view));
        (ui.lib.gtk_window_set_child)(window, related);
        ui.fill(window, related);
        (ui.lib.gtk_window_set_title)(window, c"Harness".as_ptr());
        (ui.lib.gtk_window_set_default_size)(window, 1000, 760);
        ui.connect(related, c"ready-to-show", second_ready as *const c_void);
        ui.connect(related, c"close", second_closed as *const c_void);
        related
    }
}

unsafe extern "C" fn second_ready(view: Ptr, data: Ptr) {
    let ui = unsafe { ui(data) };
    unsafe { (ui.lib.gtk_window_present)((ui.lib.gtk_widget_get_root)(view)) };
}

unsafe extern "C" fn second_closed(view: Ptr, data: Ptr) {
    let ui = unsafe { ui(data) };
    unsafe { (ui.lib.gtk_window_destroy)((ui.lib.gtk_widget_get_root)(view)) };
}

/// What an open dialog is about, with a reference that keeps it until the answer.
struct Asked {
    ui: &'static Ui,
    about: Ptr,
}

/// The microphone after asking, and the clipboard, which the page asks for only on the person's own click. Nothing else.
unsafe extern "C" fn permission_requested(_view: Ptr, request: Ptr, data: Ptr) -> c_int {
    let ui = unsafe { ui(data) };
    let lib = &ui.lib;
    // SAFETY: the request is live, checked for the type each call takes, and kept by a reference until it is answered.
    unsafe {
        let is = |kind: usize| (lib.g_type_check_instance_is_a)(request, kind) != 0;
        let microphone = is((lib.webkit_user_media_permission_request_get_type)())
            && (lib.webkit_user_media_permission_is_for_audio_device)(request) != 0
            && (lib.webkit_user_media_permission_is_for_video_device)(request) == 0;
        if is((lib.webkit_clipboard_permission_request_get_type)()) || microphone && ui.microphone.get() {
            (lib.webkit_permission_request_allow)(request);
        } else if microphone {
            let asked = Box::new(Asked { ui, about: (lib.g_object_ref)(request) });
            ui.ask("Let Harness use the microphone?", "It stays allowed until you close this window.", &[c"Do not allow", c"Allow"], Some(microphone_answered), Box::into_raw(asked).cast());
        } else {
            (lib.webkit_permission_request_deny)(request);
        }
    }
    1
}

unsafe extern "C" fn microphone_answered(dialog: Ptr, result: Ptr, asked: Ptr) {
    // SAFETY: the box and the reference in it are the ones made when the question was asked, and this is its only answer.
    unsafe {
        let Asked { ui, about } = *Box::from_raw(asked.cast::<Asked>());
        let allowed = (ui.lib.gtk_alert_dialog_choose_finish)(dialog, result, std::ptr::null_mut()) == 1;
        ui.microphone.set(allowed);
        if allowed {
            (ui.lib.webkit_permission_request_allow)(about);
        } else {
            (ui.lib.webkit_permission_request_deny)(about);
        }
        (ui.lib.g_object_unref)(about);
    }
}

unsafe extern "C" fn download_started(_session: Ptr, download: Ptr, data: Ptr) {
    let ui = unsafe { ui(data) };
    unsafe {
        ui.connect(download, c"decide-destination", choose_destination as *const c_void);
        ui.connect(download, c"failed", download_failed as *const c_void);
    }
}

unsafe extern "C" fn choose_destination(download: Ptr, name: Text, data: Ptr) -> c_int {
    let ui = unsafe { ui(data) };
    let lib = &ui.lib;
    // SAFETY: the dialog keeps itself while it is open, and the download waits, with a reference, for its answer.
    unsafe {
        let dialog = (lib.gtk_file_dialog_new)();
        (lib.gtk_file_dialog_set_initial_name)(dialog, name);
        let downloads = (lib.g_get_user_special_dir)(USER_DIRECTORY_DOWNLOAD);
        if !downloads.is_null() {
            let folder = (lib.g_file_new_for_path)(downloads);
            (lib.gtk_file_dialog_set_initial_folder)(dialog, folder);
            (lib.g_object_unref)(folder);
        }
        let asked = Box::new(Asked { ui, about: (lib.g_object_ref)(download) });
        (lib.gtk_file_dialog_save)(dialog, ui.window, std::ptr::null_mut(), Some(destination_chosen), Box::into_raw(asked).cast());
        (lib.g_object_unref)(dialog);
    }
    1
}

unsafe extern "C" fn destination_chosen(dialog: Ptr, result: Ptr, asked: Ptr) {
    // SAFETY: as in `microphone_answered`; the file and its path are this function's to free.
    unsafe {
        let Asked { ui, about } = *Box::from_raw(asked.cast::<Asked>());
        let lib = &ui.lib;
        let file = (lib.gtk_file_dialog_save_finish)(dialog, result, std::ptr::null_mut());
        let path = if file.is_null() { std::ptr::null_mut() } else { (lib.g_file_get_path)(file) };
        if path.is_null() {
            (lib.webkit_download_cancel)(about);
        } else {
            // The dialog asked about a file that is already there.
            (lib.webkit_download_set_allow_overwrite)(about, 1);
            (lib.webkit_download_set_destination)(about, path);
        }
        (lib.g_free)(path.cast());
        if !file.is_null() {
            (lib.g_object_unref)(file);
        }
        (lib.g_object_unref)(about);
    }
}

unsafe extern "C" fn download_failed(_download: Ptr, error: *mut Error, data: Ptr) {
    /// `WEBKIT_DOWNLOAD_ERROR_CANCELLED_BY_USER`.
    const CANCELLED_BY_USER: c_int = 400;
    let ui = unsafe { ui(data) };
    // SAFETY: the signal passes a live error.
    unsafe {
        if (*error).code != CANCELLED_BY_USER {
            ui.ask("The file was not saved", &read((*error).message).unwrap_or_default(), &[c"Close"], None, std::ptr::null_mut());
        }
    }
}

/// The keys a browser has for a page. The Windows engine brings its own.
unsafe extern "C" fn key_pressed(keys: Ptr, key: c_uint, _code: c_uint, state: c_int, data: Ptr) -> c_int {
    const F5: c_uint = 0xffc2;
    const KEYPAD: [c_uint; 3] = [0xffab, 0xffad, 0xffb0];
    let ui = unsafe { ui(data) };
    let lib = &ui.lib;
    // SAFETY: the controller is live and its widget is the view it was added to.
    unsafe {
        let view = (lib.gtk_event_controller_get_widget)(keys);
        if key == F5 {
            (lib.webkit_web_view_reload)(view);
            return 1;
        }
        if state & CONTROL_MASK == 0 {
            return 0;
        }
        let zoom = (lib.webkit_web_view_get_zoom_level)(view);
        match char::from_u32(key) {
            Some('r' | 'R') => (lib.webkit_web_view_reload)(view),
            Some('w' | 'W') if view == ui.view => ui.ask_to_close(),
            Some('w' | 'W') => (lib.gtk_window_destroy)((lib.gtk_widget_get_root)(view)),
            Some('+' | '=') => (lib.webkit_web_view_set_zoom_level)(view, (zoom + 0.1).min(3.0)),
            Some('-') => (lib.webkit_web_view_set_zoom_level)(view, (zoom - 0.1).max(0.5)),
            Some('0') => (lib.webkit_web_view_set_zoom_level)(view, 1.0),
            _ if key == KEYPAD[0] => (lib.webkit_web_view_set_zoom_level)(view, (zoom + 0.1).min(3.0)),
            _ if key == KEYPAD[1] => (lib.webkit_web_view_set_zoom_level)(view, (zoom - 0.1).max(0.5)),
            _ if key == KEYPAD[2] => (lib.webkit_web_view_set_zoom_level)(view, 1.0),
            _ => return 0,
        }
    }
    1
}

/// Opens an address in the person's own browser or mail program.
pub fn open_outside(address: &str) -> bool {
    let started = std::process::Command::new("xdg-open").arg(address).stdin(std::process::Stdio::null()).stdout(std::process::Stdio::null()).stderr(std::process::Stdio::null()).spawn();
    match started {
        Ok(mut child) => {
            // It can stay as long as the browser it started.
            let _ = std::thread::Builder::new().name("browser".into()).spawn(move || child.wait());
            true
        }
        Err(_) => false,
    }
}
