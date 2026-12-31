//! Small OS facts and interactions, each with one implementation per platform (spec 2.3).
use crate::failure::Failure;
use std::path::Path;

pub const ARCH: &str = std::env::consts::ARCH;

#[cfg(windows)]
pub const OS_NAME: &str = "windows";
#[cfg(not(windows))]
pub const OS_NAME: &str = "linux";

/// Starting at sign-in, in the enrolling user's context (spec 11.2, 11.3).
pub trait Startup {
    fn enable(&self, launcher: &Path) -> Result<(), Failure>;
    fn disable(&self) -> Result<(), Failure>;
    fn is_enabled(&self) -> bool;
}

/// `os-version` text for diagnostics and the Devices page.
#[cfg(unix)]
pub fn os_version() -> String {
    std::fs::read_to_string("/etc/os-release")
        .ok()
        .and_then(|text| text.lines().find_map(|line| line.strip_prefix("PRETTY_NAME=").map(|v| v.trim_matches('"').to_string())))
        .unwrap_or_else(|| "Linux".to_string())
}

#[cfg(unix)]
pub fn hostname() -> String {
    let mut buffer = [0u8; 256];
    // SAFETY: the buffer is writable for its stated length; the result is NUL-terminated below.
    let result = unsafe { libc::gethostname(buffer.as_mut_ptr().cast(), buffer.len() - 1) };
    if result != 0 {
        return "unknown".to_string();
    }
    let end = buffer.iter().position(|b| *b == 0).unwrap_or(buffer.len());
    String::from_utf8_lossy(&buffer[..end]).into_owned()
}

/// Identifies this graphical session, so a second launch can tell it is in another one (spec 12.2).
#[cfg(unix)]
pub fn session_id() -> String {
    std::env::var("XDG_SESSION_ID").unwrap_or_default()
}

/// Whether programs can run from this directory (spec 11.3).
#[cfg(unix)]
pub fn executable_filesystem(dir: &Path) -> Result<bool, Failure> {
    use std::os::unix::ffi::OsStrExt;
    let path = std::ffi::CString::new(dir.as_os_str().as_bytes()).map_err(|_| Failure::io("install path", "it contains NUL"))?;
    // SAFETY: `path` is NUL-terminated and `stats` is a valid out pointer.
    unsafe {
        let mut stats: libc::statvfs = std::mem::zeroed();
        if libc::statvfs(path.as_ptr(), &mut stats) != 0 {
            return Err(Failure::io(&dir.display().to_string(), std::io::Error::last_os_error()));
        }
        Ok(stats.f_flag & libc::ST_NOEXEC == 0)
    }
}

/// One argument as `CommandLineToArgvW` reads it back: backslashes double only before a quote, which
/// includes the closing one. Kept outside the Windows module so its test runs everywhere.
#[cfg_attr(unix, allow(dead_code))]
pub(crate) fn quote_windows_argument(argument: &str) -> String {
    let mut out = String::with_capacity(argument.len() + 2);
    out.push('"');
    let mut backslashes = 0usize;
    for character in argument.chars() {
        match character {
            '\\' => backslashes += 1,
            '"' => {
                out.extend(std::iter::repeat_n('\\', backslashes * 2 + 1));
                out.push('"');
                backslashes = 0;
            }
            other => {
                out.extend(std::iter::repeat_n('\\', backslashes));
                out.push(other);
                backslashes = 0;
            }
        }
    }
    out.extend(std::iter::repeat_n('\\', backslashes * 2));
    out.push('"');
    out
}

/// Tells the person running setup or a second launch something.
#[cfg(unix)]
pub fn notify_user(_title: &str, text: &str) {
    eprintln!("{text}");
}

/// Whether a window could be shown to the person running this.
#[cfg(unix)]
pub fn has_display() -> bool {
    ["DISPLAY", "WAYLAND_DISPLAY"].iter().any(|name| std::env::var_os(name).is_some_and(|value| !value.is_empty()))
}

/// The progress page's trust step. The question can come in a terminal, which is behind this window.
#[cfg(unix)]
pub const TRUST_STEP: &str = "Adding the Harness root certificate (if it seems stuck, look for a password window or a question in your terminal)";
#[cfg(unix)]
pub const ELEVATION_NOTE: &str = "Your system may ask for your password for that one step.";
/// How a person passes `--replace` to a setup file, after every message that tells them to.
#[cfg(unix)]
pub const REPLACE_HOW: &str = "In a terminal, type the file's path, then a space and --replace.";
#[cfg(unix)]
pub const TRAY_NOTE: &str = "Look for the Harness icon in your system tray or panel, or for its small window on a desktop without one. Click it to open Harness in its own window. Its menu also has Activity, Settings, Stop Agent and Exit.";

/// Asks a yes/no question. On Linux only a terminal can answer; no answer means no.
#[cfg(unix)]
pub fn confirm(_title: &str, text: &str) -> bool {
    use std::io::{BufRead, IsTerminal, Read, Write};
    let stdin = std::io::stdin();
    if !stdin.is_terminal() {
        return false;
    }
    eprint!("{text} [y/N] ");
    let _ = std::io::stderr().flush();
    let mut line = String::new();
    let _ = stdin.lock().take(16).read_line(&mut line);
    matches!(line.trim(), "y" | "Y" | "yes" | "Yes")
}

/// Runs this exact program elevated and waits. `Ok(false)` means the person declined or could not
/// authorize. Called only from a setup binary the user ran (spec 11.1).
#[cfg(unix)]
pub fn run_elevated(program: &Path, args: &[&str]) -> Result<bool, Failure> {
    const PKEXEC: &str = "/usr/bin/pkexec";
    if !Path::new(PKEXEC).exists() {
        return Err(Failure::new(crate::failure::codes::TRUST_APPROVAL_REQUIRED, "pkexec is not available, so the root certificate cannot be installed."));
    }
    let mut command = std::process::Command::new(PKEXEC);
    let unseen = has_display() && !in_terminal_window();
    if unseen {
        // With no agent in the desktop session pkexec asks on the controlling terminal, and for a program the desktop
        // started that is the console behind it, where nobody ever sees the question.
        command.arg("--disable-internal-agent");
    }
    let status = command.arg(program).args(args).status().map_err(|e| Failure::new(crate::failure::codes::TRUST_APPROVAL_REQUIRED, format!("pkexec: {e}")))?;
    if unseen && status.code() == Some(PKEXEC_NOT_AUTHORIZED) {
        return Err(Failure::new(
            crate::failure::codes::TRUST_APPROVAL_REQUIRED,
            "Your password was not accepted, or this desktop could not ask for it. If no password window came up, start a polkit agent first, or run this in a terminal.",
        ));
    }
    Ok(status.success())
}

/// What pkexec exits with when nobody could authorize, as opposed to somebody closing the question.
#[cfg(unix)]
const PKEXEC_NOT_AUTHORIZED: i32 = 127;

/// Whether this program's terminal is a window or a remote login, not a console or nothing.
#[cfg(unix)]
fn in_terminal_window() -> bool {
    std::fs::read_to_string("/proc/self/stat").ok().and_then(|stat| controlling_terminal(&stat)).is_some_and(|device| (136..=143).contains(&libc::major(device)))
}

/// The device number in a `/proc/PID/stat` line. The program's name before it can hold anything, brackets too.
#[cfg(unix)]
fn controlling_terminal(stat: &str) -> Option<libc::dev_t> {
    stat.rsplit_once(')')?.1.split_whitespace().nth(4)?.parse().ok()
}

/// A native file choice for the generic installer: Linux relies on the command line or a prompt.
#[cfg(unix)]
pub fn pick_registration_file() -> Option<std::path::PathBuf> {
    use std::io::{BufRead, IsTerminal, Write};
    if !std::io::stdin().is_terminal() {
        return None;
    }
    eprint!("Path of the Harness registration file: ");
    let _ = std::io::stderr().flush();
    let mut line = String::new();
    std::io::stdin().lock().read_line(&mut line).ok()?;
    let trimmed = line.trim();
    (!trimmed.is_empty()).then(|| trimmed.into())
}

/// Harness's logo, for the menu entry, the Harness window and its notifications: a state of the tray's icon beside them would be
/// read as part of what they say.
fn logo_png() -> Result<Vec<u8>, Failure> {
    const SIZE: u32 = 256;
    let mut bytes = Vec::new();
    let mut encoder = png::Encoder::new(&mut bytes, SIZE, SIZE);
    encoder.set_color(png::ColorType::Rgba);
    encoder.set_depth(png::BitDepth::Eight);
    let failed = |e: png::EncodingError| Failure::io("menu icon", e);
    let mut writer = encoder.write_header().map_err(failed)?;
    writer.write_image_data(&harness_companion_ui::render_logo(SIZE)).map_err(failed)?;
    writer.finish().map_err(failed)?;
    Ok(bytes)
}

#[cfg(unix)]
const DESKTOP_FILE: &str = "harness-companion.desktop";

/// A desktop entry that runs the launcher. `extra` is whole lines for what differs between its uses.
#[cfg(unix)]
fn desktop_entry(launcher: &Path, arguments: &str, extra: &str) -> String {
    let exec = exec_argument(&launcher.display().to_string());
    format!("[Desktop Entry]\nType=Application\nName=Harness Companion\nComment=Connects this computer to Harness\nExec={exec} {arguments}\nTerminal=false\n{extra}Categories=Utility;\n")
}

/// One quoted Exec argument, in the Desktop Entry specification's two layers: the quoting rule's backslashes first,
/// then the string escape every value gets, which doubles them. A literal `%` would otherwise read as a field code.
#[cfg(unix)]
fn exec_argument(value: &str) -> String {
    let quoted = value.replace('\\', "\\\\").replace('"', "\\\"").replace('`', "\\`").replace('$', "\\$");
    format!("\"{}\"", string_value(&quoted).replace('%', "%%"))
}

/// A Desktop Entry string value's escape.
#[cfg(unix)]
fn string_value(value: &str) -> String {
    value.replace('\\', "\\\\").replace('\n', "\\n")
}

/// The picture of the menu entry, the Harness window and its notifications. It lives in the install root, so it goes with the uninstall.
#[cfg(unix)]
pub fn icon_file(paths: &crate::paths::Paths) -> std::path::PathBuf {
    paths.install_root.join("harness-companion.png")
}

/// The application menu's entry, the way to open Harness, and to start the companion again after Exit (spec 12.4). The startup
/// notice carries the desktop's proof of the click to the window.
#[cfg(unix)]
fn menu_entry(paths: &crate::paths::Paths) -> String {
    let extra = format!("Icon={}\nStartupNotify=true\n", string_value(&icon_file(paths).display().to_string()));
    desktop_entry(&paths.launcher(), "launcher --open", &extra)
}

#[cfg(unix)]
pub fn add_menu_entry(paths: &crate::paths::Paths) -> Result<(), Failure> {
    std::fs::create_dir_all(&paths.menu).map_err(|e| Failure::io("applications directory", e))?;
    harness_companion_trust::write_atomic(&icon_file(paths), &logo_png()?, 0o644).map_err(|e| Failure::io("menu icon", e))?;
    harness_companion_trust::write_atomic(&paths.menu.join(DESKTOP_FILE), menu_entry(paths).as_bytes(), 0o644).map_err(|e| Failure::io("menu entry", e))
}

/// Brings an entry an earlier version wrote up to this one. One the person deleted stays deleted.
#[cfg(unix)]
pub fn refresh_menu_entry(paths: &crate::paths::Paths) -> Result<(), Failure> {
    match std::fs::read_to_string(paths.menu.join(DESKTOP_FILE)) {
        Ok(text) if text != menu_entry(paths) => add_menu_entry(paths),
        _ => Ok(()),
    }
}

#[cfg(unix)]
pub fn remove_menu_entry(paths: &crate::paths::Paths) -> Result<(), Failure> {
    match std::fs::remove_file(paths.menu.join(DESKTOP_FILE)) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(Failure::io("menu entry", e)),
    }
}

#[cfg(unix)]
pub struct XdgAutostart {
    pub dir: std::path::PathBuf,
}

#[cfg(unix)]
impl XdgAutostart {
    fn file(&self) -> std::path::PathBuf {
        self.dir.join(DESKTOP_FILE)
    }
}

#[cfg(unix)]
impl Startup for XdgAutostart {
    fn enable(&self, launcher: &Path) -> Result<(), Failure> {
        std::fs::create_dir_all(&self.dir).map_err(|e| Failure::io("autostart directory", e))?;
        harness_companion_trust::write_atomic(&self.file(), desktop_entry(launcher, "launcher", "X-GNOME-Autostart-enabled=true\n").as_bytes(), 0o644).map_err(|e| Failure::io("autostart entry", e))
    }

    fn disable(&self) -> Result<(), Failure> {
        match std::fs::remove_file(self.file()) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(Failure::io("autostart entry", e)),
        }
    }

    fn is_enabled(&self) -> bool {
        self.file().exists()
    }
}

#[cfg(unix)]
pub fn startup_for(paths: &crate::paths::Paths) -> Box<dyn Startup + Send + Sync> {
    Box::new(XdgAutostart { dir: paths.autostart.clone() })
}

#[cfg(windows)]
pub use self::windows::*;

/// The RunOnce value and command that delete `path` at the next sign-in. One value per file: a second uninstall before
/// that sign-in adds its own value instead of replacing the first one's, which would leave that copy behind.
#[cfg(any(windows, test))]
fn signin_cleanup(path: &Path) -> (String, String) {
    let file = path.file_name().map(|name| name.to_string_lossy().into_owned()).unwrap_or_default();
    (format!("Harness Companion Cleanup {file}"), format!("cmd.exe /c del /q \"{}\"", path.display()))
}

#[cfg(windows)]
mod windows {
    use super::*;
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{CloseHandle, ERROR_SUCCESS, MAX_PATH};
    use windows_sys::Win32::System::Registry::{
        HKEY, HKEY_CURRENT_USER, KEY_READ, KEY_SET_VALUE, REG_DWORD, REG_SZ, RegCloseKey, RegCreateKeyExW, RegDeleteTreeW, RegDeleteValueW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
    };
    use windows_sys::Win32::System::SystemInformation::{ComputerNameDnsHostname, GetComputerNameExW};
    use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;
    use windows_sys::Win32::System::Threading::{GetCurrentProcessId, INFINITE, WaitForSingleObject};
    use windows_sys::Win32::UI::Controls::Dialogs::{GetOpenFileNameW, OFN_FILEMUSTEXIST, OFN_PATHMUSTEXIST, OPENFILENAMEW};
    use windows_sys::Win32::UI::Shell::{SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW, SetCurrentProcessExplicitAppUserModelID, ShellExecuteExW};
    use windows_sys::Win32::UI::WindowsAndMessaging::{AllowSetForegroundWindow, GetForegroundWindow, IDYES, MB_ICONINFORMATION, MB_ICONQUESTION, MB_OK, MB_SETFOREGROUND, MB_TOPMOST, MB_YESNO, MessageBoxW};

    const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
    const RUN_VALUE: &str = "Harness Companion";
    const UNINSTALL_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\HarnessCompanion";
    /// What notifications show the companion as, by its name for Windows (`APP_ID`).
    const IDENTITY_KEY: &str = r"Software\Classes\AppUserModelId\Harness.Companion";
    /// What a click on a notification starts (`OPEN_SCHEME`).
    const SCHEME_KEY: &str = r"Software\Classes\harness-companion";

    fn wide(text: &str) -> Vec<u16> {
        std::ffi::OsStr::new(text).encode_wide().chain(Some(0)).collect()
    }

    pub fn os_version() -> String {
        // Harness reads the build from the registry value Windows itself reports to applications.
        let build = reg_read_string(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", true);
        format!("Windows build {}", build.unwrap_or_else(|| "unknown".to_string()))
    }

    fn reg_read_string(subkey: &str, value: &str, machine: bool) -> Option<String> {
        use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;
        let (subkey, value) = (wide(subkey), wide(value));
        let root = if machine { HKEY_LOCAL_MACHINE } else { HKEY_CURRENT_USER };
        let mut key: HKEY = std::ptr::null_mut();
        // SAFETY: strings are NUL-terminated and `key` is a valid out pointer, closed below.
        unsafe {
            if RegOpenKeyExW(root, subkey.as_ptr(), 0, KEY_READ, &mut key) != ERROR_SUCCESS {
                return None;
            }
            let mut buffer = [0u16; 1024];
            let mut size = (buffer.len() * 2) as u32;
            let status = RegQueryValueExW(key, value.as_ptr(), std::ptr::null(), std::ptr::null_mut(), buffer.as_mut_ptr().cast(), &mut size);
            RegCloseKey(key);
            if status != ERROR_SUCCESS {
                return None;
            }
            let units = (size as usize / 2).min(buffer.len());
            let end = buffer[..units].iter().position(|c| *c == 0).unwrap_or(units);
            Some(String::from_utf16_lossy(&buffer[..end]))
        }
    }

    pub fn hostname() -> String {
        let mut buffer = [0u16; 256];
        let mut size = buffer.len() as u32;
        // SAFETY: the buffer and size are valid for the call.
        if unsafe { GetComputerNameExW(ComputerNameDnsHostname, buffer.as_mut_ptr(), &mut size) } == 0 {
            return "unknown".to_string();
        }
        String::from_utf16_lossy(&buffer[..size as usize])
    }

    pub fn session_id() -> String {
        let mut session = 0u32;
        // SAFETY: `session` is a valid out pointer.
        unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut session) };
        session.to_string()
    }

    /// Windows has no noexec mount option; Smart App Control and antivirus report at run time.
    pub fn executable_filesystem(_dir: &Path) -> Result<bool, Failure> {
        Ok(true)
    }

    /// Windows always has a desktop to draw on, and a window that cannot open falls back to the plain path.
    pub fn has_display() -> bool {
        true
    }

    /// What the wizard says about the one elevated step.
    pub const TRUST_STEP: &str = "Adding the Harness root certificate (answer the Windows prompt if it asks)";
    pub const ELEVATION_NOTE: &str = "Windows may ask for your permission for that one step, and the prompt will say the publisher is unknown, because this program is not code-signed.";
    /// Opening the file from Explorer passes no options, so this names the way that does. (The setup window offers the
    /// replacement itself only where plain setup would refuse: another Harness, or a removed registration.)
    pub const REPLACE_HOW: &str = "In Command Prompt, type the file's path (in quotes if it has spaces), then a space and --replace.";
    pub const TRAY_NOTE: &str = "Look for the Harness icon in your system tray, which may be under the arrow by the clock. Click it to open Harness in its own window. Its menu also has Activity, Settings, Stop Agent and Exit.";

    pub fn notify_user(title: &str, text: &str) {
        let (title, text) = (wide(title), wide(text));
        // SAFETY: both strings are NUL-terminated; a null owner is permitted.
        unsafe { MessageBoxW(std::ptr::null_mut(), text.as_ptr(), title.as_ptr(), MB_OK | MB_ICONINFORMATION) };
    }

    pub fn confirm(title: &str, text: &str) -> bool {
        let (title, text) = (wide(title), wide(text));
        // SAFETY: both strings are NUL-terminated; a null owner is permitted.
        unsafe { MessageBoxW(std::ptr::null_mut(), text.as_ptr(), title.as_ptr(), MB_YESNO | MB_ICONQUESTION | MB_SETFOREGROUND | MB_TOPMOST) == IDYES }
    }

    pub fn run_elevated(program: &Path, args: &[&str]) -> Result<bool, Failure> {
        let file: Vec<u16> = program.as_os_str().encode_wide().chain(Some(0)).collect();
        let quoted: Vec<String> = args.iter().map(|a| quote_windows_argument(a)).collect();
        let parameters = wide(&quoted.join(" "));
        let verb = wide("runas");
        // SAFETY: the structure is plain data and all strings outlive the call.
        unsafe {
            let mut info: SHELLEXECUTEINFOW = std::mem::zeroed();
            info.cbSize = std::mem::size_of::<SHELLEXECUTEINFOW>() as u32;
            info.fMask = SEE_MASK_NOCLOSEPROCESS;
            // Owned by what the person is looking at, so the prompt comes up in front instead of blinking in the taskbar.
            info.hwnd = GetForegroundWindow();
            info.lpVerb = verb.as_ptr();
            info.lpFile = file.as_ptr();
            info.lpParameters = parameters.as_ptr();
            info.nShow = 1;
            if ShellExecuteExW(&mut info) == 0 {
                // The person declined the prompt, or it could not be shown.
                return Ok(false);
            }
            if info.hProcess.is_null() {
                return Ok(false);
            }
            WaitForSingleObject(info.hProcess, INFINITE);
            let mut code = 1u32;
            windows_sys::Win32::System::Threading::GetExitCodeProcess(info.hProcess, &mut code);
            CloseHandle(info.hProcess);
            Ok(code == 0)
        }
    }

    pub fn pick_registration_file() -> Option<std::path::PathBuf> {
        let mut buffer = vec![0u16; MAX_PATH as usize * 4];
        let filter: Vec<u16> = "Harness registration (*.json)\0*.json\0All files\0*.*\0\0".encode_utf16().collect();
        let title = wide("Choose the Harness registration file");
        // SAFETY: the structure is plain data; all pointers outlive the call.
        unsafe {
            let mut dialog: OPENFILENAMEW = std::mem::zeroed();
            dialog.lStructSize = std::mem::size_of::<OPENFILENAMEW>() as u32;
            dialog.lpstrFilter = filter.as_ptr();
            dialog.lpstrFile = buffer.as_mut_ptr();
            dialog.nMaxFile = buffer.len() as u32;
            dialog.lpstrTitle = title.as_ptr();
            dialog.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST;
            if GetOpenFileNameW(&mut dialog) == 0 {
                return None;
            }
        }
        let end = buffer.iter().position(|c| *c == 0).unwrap_or(buffer.len());
        Some(String::from_utf16_lossy(&buffer[..end]).into())
    }

    fn set_string(key: HKEY, name: &str, value: &str) -> Result<(), Failure> {
        let (name, value) = (wide(name), wide(value));
        // SAFETY: the key is open and the buffers are valid for their stated byte length.
        let status = unsafe { RegSetValueExW(key, name.as_ptr(), 0, REG_SZ, value.as_ptr().cast(), (value.len() * 2) as u32) };
        if status != ERROR_SUCCESS {
            return Err(Failure::io("registry", std::io::Error::from_raw_os_error(status as i32)));
        }
        Ok(())
    }

    fn set_dword(key: HKEY, name: &str, value: u32) -> Result<(), Failure> {
        let name = wide(name);
        // SAFETY: the key is open and the value is valid for 4 bytes.
        let status = unsafe { RegSetValueExW(key, name.as_ptr(), 0, REG_DWORD, (&raw const value).cast(), 4) };
        if status != ERROR_SUCCESS {
            return Err(Failure::io("registry", std::io::Error::from_raw_os_error(status as i32)));
        }
        Ok(())
    }

    fn create_key(subkey: &str) -> Result<HKEY, Failure> {
        let subkey = wide(subkey);
        let mut key: HKEY = std::ptr::null_mut();
        // SAFETY: the string is NUL-terminated and `key` is a valid out pointer.
        let status = unsafe { RegCreateKeyExW(HKEY_CURRENT_USER, subkey.as_ptr(), 0, std::ptr::null(), 0, KEY_SET_VALUE, std::ptr::null(), &mut key, std::ptr::null_mut()) };
        if status != ERROR_SUCCESS {
            return Err(Failure::io("registry", std::io::Error::from_raw_os_error(status as i32)));
        }
        Ok(key)
    }

    pub struct HkcuRun;

    impl Startup for HkcuRun {
        fn enable(&self, launcher: &Path) -> Result<(), Failure> {
            let key = create_key(RUN_KEY)?;
            let result = set_string(key, RUN_VALUE, &format!("\"{}\" launcher", launcher.display()));
            // SAFETY: the key came from RegCreateKeyExW and is closed once.
            unsafe { RegCloseKey(key) };
            result
        }

        fn disable(&self) -> Result<(), Failure> {
            let key = create_key(RUN_KEY)?;
            let name = wide(RUN_VALUE);
            // SAFETY: the key is open; the name is NUL-terminated.
            unsafe {
                RegDeleteValueW(key, name.as_ptr());
                RegCloseKey(key);
            }
            Ok(())
        }

        fn is_enabled(&self) -> bool {
            reg_read_string(RUN_KEY, RUN_VALUE, false).is_some()
        }
    }

    pub fn startup_for(_paths: &crate::paths::Paths) -> Box<dyn Startup + Send + Sync> {
        Box::new(HkcuRun)
    }

    fn set_strings(subkey: &str, values: &[(&str, &str)]) -> Result<(), Failure> {
        let key = create_key(subkey)?;
        let result = values.iter().try_for_each(|(name, value)| set_string(key, name, value));
        // SAFETY: the key came from RegCreateKeyExW and is closed once.
        unsafe { RegCloseKey(key) };
        result
    }

    /// What Windows knows of the companion, for this user: the Apps & features entry (spec 11.2), the name and picture its
    /// notifications carry, and what a click on one starts.
    pub fn register(paths: &crate::paths::Paths, version: &str) -> Result<(), Failure> {
        let launcher = paths.launcher();
        let (picture, icon) = (paths.install_root.join("harness-companion.png"), icon_file(paths));
        if !picture.exists() || !icon.exists() {
            let logo = logo_png()?;
            for (file, bytes) in [(&picture, &logo), (&icon, &ico_from_png(&logo))] {
                harness_companion_trust::write_atomic(file, bytes, 0o644).map_err(|e| Failure::io("logo", e))?;
            }
        }
        let key = create_key(UNINSTALL_KEY)?;
        let command = format!("\"{}\" uninstall", launcher.display());
        let result = set_string(key, "DisplayName", "Harness Companion")
            .and_then(|()| set_string(key, "DisplayVersion", version))
            .and_then(|()| set_string(key, "Publisher", "Unsigned (your Harness)"))
            .and_then(|()| set_string(key, "DisplayIcon", &icon.display().to_string()))
            .and_then(|()| set_string(key, "UninstallString", &command))
            .and_then(|()| set_dword(key, "NoModify", 1))
            .and_then(|()| set_dword(key, "NoRepair", 1));
        // SAFETY: the key came from RegCreateKeyExW and is closed once.
        unsafe { RegCloseKey(key) };
        result?;
        set_strings(IDENTITY_KEY, &[("DisplayName", "Harness"), ("IconUri", &picture.display().to_string())])?;
        set_strings(SCHEME_KEY, &[("", "URL:Harness"), ("URL Protocol", "")])?;
        set_strings(&format!(r"{SCHEME_KEY}\shell\open\command"), &[("", &format!("\"{}\" launcher --open \"%1\"", launcher.display()))])
    }

    pub fn unregister() {
        harness_companion_ui::clear_notices();
        for subkey in [UNINSTALL_KEY, IDENTITY_KEY, SCHEME_KEY] {
            let subkey = wide(subkey);
            // SAFETY: the string is NUL-terminated; a missing key is simply nothing to do.
            unsafe { RegDeleteTreeW(HKEY_CURRENT_USER, subkey.as_ptr()) };
        }
    }

    /// Passes on this process's right to come to the foreground, which it has from a person's click or start.
    pub fn let_come_forward(process: u32) {
        // SAFETY: no preconditions. Without the right the call does nothing, and the window's taskbar button flashes instead.
        unsafe { AllowSetForegroundWindow(process) };
    }

    /// One name for the companion's windows and notifications, before the first of them.
    pub fn name_process() {
        let name = wide(harness_companion_ui::APP_ID);
        // SAFETY: the string is NUL-terminated. A failure leaves the name Windows makes from the path.
        unsafe { SetCurrentProcessExplicitAppUserModelID(name.as_ptr()) };
    }

    const SHORTCUT_FILE: &str = "Harness Companion.lnk";

    /// The per-user Start menu folder, from the shell because a person or policy can move it.
    fn programs_folder() -> Result<std::path::PathBuf, Failure> {
        use ::windows::Win32::System::Com::CoTaskMemFree;
        use ::windows::Win32::UI::Shell::{FOLDERID_Programs, KF_FLAG_DEFAULT, SHGetKnownFolderPath};
        // SAFETY: the returned string is NUL-terminated, read once, and freed once as the call requires.
        unsafe {
            let path = SHGetKnownFolderPath(&FOLDERID_Programs, KF_FLAG_DEFAULT, None).map_err(|e| Failure::io("Start menu folder", e))?;
            let text = path.to_string();
            CoTaskMemFree(Some(path.as_ptr().cast()));
            Ok(std::path::PathBuf::from(text.map_err(|e| Failure::io("Start menu folder", e))?))
        }
    }

    /// An icon file holding one PNG, a form Windows has read since Vista.
    fn ico_from_png(png: &[u8]) -> Vec<u8> {
        let mut ico = Vec::with_capacity(22 + png.len());
        ico.extend_from_slice(&[0, 0, 1, 0, 1, 0]); // Reserved, type icon, one image.
        ico.extend_from_slice(&[0, 0, 0, 0, 1, 0, 32, 0]); // 0 means 256 wide and high; no palette; one plane; 32 bits.
        ico.extend_from_slice(&(png.len() as u32).to_le_bytes());
        ico.extend_from_slice(&22u32.to_le_bytes()); // The image follows this header.
        ico.extend_from_slice(png);
        ico
    }

    fn write_shortcut(shortcut: &Path, launcher: &Path, icon: &Path, working: &Path) -> Result<(), String> {
        use ::windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize, IPersistFile};
        use ::windows::Win32::Storage::EnhancedStorage::PKEY_AppUserModel_ID;
        use ::windows::Win32::System::Com::StructuredStorage::PROPVARIANT;
        use ::windows::Win32::UI::Shell::PropertiesSystem::IPropertyStore;
        use ::windows::Win32::UI::Shell::{IShellLinkW, ShellLink};
        use ::windows::core::{Interface, PCWSTR};
        let text = |value: &std::ffi::OsStr| -> Vec<u16> { value.encode_wide().chain(Some(0)).collect() };
        let (target, directory, icon_path, file) = (text(launcher.as_os_str()), text(working.as_os_str()), text(icon.as_os_str()), text(shortcut.as_os_str()));
        let arguments = text(std::ffi::OsStr::new("launcher --open"));
        let description = text(std::ffi::OsStr::new("Connects this computer to Harness"));
        // SAFETY: this thread is ours and has no apartment yet (the caller made it). The interfaces drop, and an error,
        // which can hold a COM pointer, becomes text, before CoUninitialize. Every string is NUL-terminated and outlives its call.
        unsafe {
            CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok().map_err(|e| e.to_string())?;
            let result = (|| -> ::windows::core::Result<()> {
                let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
                link.SetPath(PCWSTR(target.as_ptr()))?;
                link.SetArguments(PCWSTR(arguments.as_ptr()))?;
                link.SetWorkingDirectory(PCWSTR(directory.as_ptr()))?;
                link.SetDescription(PCWSTR(description.as_ptr()))?;
                link.SetIconLocation(PCWSTR(icon_path.as_ptr()), 0)?;
                // The windows' own name, so that they appear under a pinned shortcut and not beside it.
                let properties = link.cast::<IPropertyStore>()?;
                properties.SetValue(&PKEY_AppUserModel_ID, &PROPVARIANT::from(harness_companion_ui::APP_ID))?;
                properties.Commit()?;
                link.cast::<IPersistFile>()?.Save(PCWSTR(file.as_ptr()), true)
            })()
            .map_err(|e| e.to_string());
            CoUninitialize();
            result
        }
    }

    /// The picture of the Start menu entry and the Harness window, which `register` writes. It lives in the install root, so it goes with
    /// the uninstall.
    pub fn icon_file(paths: &crate::paths::Paths) -> std::path::PathBuf {
        paths.install_root.join("harness-companion.ico")
    }

    /// Brings an entry an earlier version wrote up to this one. One the person deleted stays deleted.
    pub fn refresh_menu_entry(paths: &crate::paths::Paths) -> Result<(), Failure> {
        if programs_folder()?.join(SHORTCUT_FILE).exists() { add_menu_entry(paths) } else { Ok(()) }
    }

    /// The Start menu entry, the way to open Harness, and to start the companion again after Exit (spec 12.4).
    pub fn add_menu_entry(paths: &crate::paths::Paths) -> Result<(), Failure> {
        let shortcut = programs_folder()?.join(SHORTCUT_FILE);
        let (icon, launcher, working) = (icon_file(paths), paths.launcher(), paths.install_root.clone());
        // Its own thread, because COM's apartment belongs to a thread and setup's other work is not to inherit one.
        std::thread::spawn(move || write_shortcut(&shortcut, &launcher, &icon, &working))
            .join()
            .map_err(|_| Failure::io("Start menu entry", "the shortcut's thread ended abnormally"))?
            .map_err(|e| Failure::io("Start menu entry", e))
    }

    pub fn remove_menu_entry(_paths: &crate::paths::Paths) -> Result<(), Failure> {
        match std::fs::remove_file(programs_folder()?.join(SHORTCUT_FILE)) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(Failure::io("Start menu entry", e)),
        }
    }

    /// Deletes a file at the next sign-in, for what a running executable cannot delete now.
    pub fn delete_at_next_signin(path: &Path) {
        if let Ok(key) = create_key(r"Software\Microsoft\Windows\CurrentVersion\RunOnce") {
            let (value, command) = signin_cleanup(path);
            let _ = set_string(key, &value, &command);
            // SAFETY: the key came from RegCreateKeyExW and is closed once.
            unsafe { RegCloseKey(key) };
        }
    }
}

#[cfg(unix)]
pub fn register(_paths: &crate::paths::Paths, _version: &str) -> Result<(), Failure> {
    Ok(())
}

#[cfg(unix)]
pub fn unregister() {}

/// Only Windows asks which program may take the foreground; elsewhere the desktop's proof of a click travels with the request.
#[cfg(unix)]
pub fn let_come_forward(_process: u32) {}

/// Only Windows groups windows and notifications by a name the process states; elsewhere the window states it.
#[cfg(unix)]
pub fn name_process() {}

/// For `let_come_forward`: whichever program is next.
pub const ANY_PROCESS: u32 = u32::MAX;

#[cfg(test)]
mod tests {
    use super::quote_windows_argument as quote;

    /// Checked against GLib's own parser; see the ledger for the command.
    #[cfg(unix)]
    #[test]
    fn a_desktop_entry_escapes_both_layers_of_an_exec_path() {
        use super::exec_argument;
        assert_eq!(exec_argument("/home/a b/c"), r#""/home/a b/c""#);
        assert_eq!(exec_argument("/h/$x"), r#""/h/\\$x""#);
        assert_eq!(exec_argument(r#"/h/"x"#), r#""/h/\\"x""#);
        assert_eq!(exec_argument("/h/`x"), r#""/h/\\`x""#);
        assert_eq!(exec_argument(r"/h/\x"), r#""/h/\\\\x""#);
        assert_eq!(exec_argument("/h/a%fb"), r#""/h/a%%fb""#, "not a field code");
        assert_eq!(exec_argument("/h/a\nb"), r#""/h/a\nb""#);
    }

    /// Seen on Hyprland: a program the desktop starts has the compositor's own console, major 4, as its terminal.
    #[cfg(unix)]
    #[test]
    fn a_terminal_window_is_told_from_the_console_behind_the_desktop() {
        let terminal = |stat: &str| super::controlling_terminal(stat).map(|device| (libc::major(device), libc::minor(device)));
        assert_eq!(terminal("637 (a (b) c) S 636 637 460 1026 637 4194560"), Some((4, 2)));
        assert_eq!(terminal("900 (bash) S 899 900 900 34817 900 4194304"), Some((136, 1)));
        assert_eq!(terminal("900 (bash) S 899 900 900 0 -1 4194304"), Some((0, 0)));
        assert_eq!(terminal("garbage"), None);
    }

    /// Two uninstalls before the next sign-in each queue their own copy's deletion (the first was overwritten before).
    #[test]
    fn each_temporary_copy_has_its_own_signin_cleanup() {
        let temp = std::path::Path::new("tmp");
        let (first, first_command) = super::signin_cleanup(&temp.join("harness-companion-uninstall-41.exe"));
        let (second, second_command) = super::signin_cleanup(&temp.join("harness-companion-uninstall-42.exe"));
        assert_ne!(first, second);
        assert!(first.starts_with("Harness Companion Cleanup "), "{first}");
        assert_eq!(first_command, format!("cmd.exe /c del /q \"{}\"", temp.join("harness-companion-uninstall-41.exe").display()));
        assert!(second_command.contains("harness-companion-uninstall-42.exe"), "{second_command}");
    }

    #[test]
    fn windows_arguments_survive_their_own_closing_quote() {
        assert_eq!(quote("plain"), r#""plain""#);
        assert_eq!(quote(r"C:\Program Files\a.json"), r#""C:\Program Files\a.json""#);
        assert_eq!(quote(r"C:\dir\"), r#""C:\dir\\""#, "a trailing backslash must not swallow the closing quote");
        assert_eq!(quote(r#"say "hi""#), r#""say \"hi\"""#);
        assert_eq!(quote(r#"back\"quote"#), r#""back\\\"quote""#);
    }
}
