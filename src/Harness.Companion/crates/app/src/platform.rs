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
    let status = std::process::Command::new(PKEXEC).arg(program).args(args).status().map_err(|e| Failure::new(crate::failure::codes::TRUST_APPROVAL_REQUIRED, format!("pkexec: {e}")))?;
    Ok(status.success())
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

#[cfg(unix)]
pub struct XdgAutostart {
    pub dir: std::path::PathBuf,
}

#[cfg(unix)]
impl XdgAutostart {
    fn file(&self) -> std::path::PathBuf {
        self.dir.join("harness-companion.desktop")
    }
}

#[cfg(unix)]
impl Startup for XdgAutostart {
    fn enable(&self, launcher: &Path) -> Result<(), Failure> {
        std::fs::create_dir_all(&self.dir).map_err(|e| Failure::io("autostart directory", e))?;
        // The Exec field quotes per the Desktop Entry specification.
        let exec = launcher.display().to_string().replace('\\', "\\\\\\\\").replace('"', "\\\"").replace('`', "\\`").replace('$', "\\$");
        let body = format!(
            "[Desktop Entry]\nType=Application\nName=Harness Companion\nComment=Connects this computer to Harness\nExec=\"{exec}\" launcher\nTerminal=false\nX-GNOME-Autostart-enabled=true\nCategories=Utility;\n"
        );
        harness_companion_trust::write_atomic(&self.file(), body.as_bytes(), 0o644).map_err(|e| Failure::io("autostart entry", e))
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
    use windows_sys::Win32::UI::Shell::{SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW, ShellExecuteExW};
    use windows_sys::Win32::UI::WindowsAndMessaging::{IDYES, MB_ICONINFORMATION, MB_ICONQUESTION, MB_OK, MB_YESNO, MessageBoxW};

    const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
    const RUN_VALUE: &str = "Harness Companion";
    const UNINSTALL_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\HarnessCompanion";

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

    pub fn notify_user(title: &str, text: &str) {
        let (title, text) = (wide(title), wide(text));
        // SAFETY: both strings are NUL-terminated; a null owner is permitted.
        unsafe { MessageBoxW(std::ptr::null_mut(), text.as_ptr(), title.as_ptr(), MB_OK | MB_ICONINFORMATION) };
    }

    pub fn confirm(title: &str, text: &str) -> bool {
        let (title, text) = (wide(title), wide(text));
        // SAFETY: both strings are NUL-terminated; a null owner is permitted.
        unsafe { MessageBoxW(std::ptr::null_mut(), text.as_ptr(), title.as_ptr(), MB_YESNO | MB_ICONQUESTION) == IDYES }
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

    /// The per-user Apps & features entry (spec 11.2).
    pub fn register_uninstall(launcher: &Path, version: &str) -> Result<(), Failure> {
        let key = create_key(UNINSTALL_KEY)?;
        let command = format!("\"{}\" uninstall", launcher.display());
        let result = set_string(key, "DisplayName", "Harness Companion")
            .and_then(|()| set_string(key, "DisplayVersion", version))
            .and_then(|()| set_string(key, "Publisher", "Unsigned (your Harness)"))
            .and_then(|()| set_string(key, "UninstallString", &command))
            .and_then(|()| set_dword(key, "NoModify", 1))
            .and_then(|()| set_dword(key, "NoRepair", 1));
        // SAFETY: the key came from RegCreateKeyExW and is closed once.
        unsafe { RegCloseKey(key) };
        result
    }

    pub fn remove_uninstall() {
        let subkey = wide(UNINSTALL_KEY);
        // SAFETY: the string is NUL-terminated; a missing key is simply nothing to do.
        unsafe { RegDeleteTreeW(HKEY_CURRENT_USER, subkey.as_ptr()) };
    }

    /// Deletes a file at the next sign-in, for what a running executable cannot delete now.
    pub fn delete_at_next_signin(path: &Path) {
        if let Ok(key) = create_key(r"Software\Microsoft\Windows\CurrentVersion\RunOnce") {
            let _ = set_string(key, "Harness Companion Cleanup", &format!("cmd.exe /c del /q \"{}\"", path.display()));
            // SAFETY: the key came from RegCreateKeyExW and is closed once.
            unsafe { RegCloseKey(key) };
        }
    }
}

#[cfg(unix)]
pub fn register_uninstall(_launcher: &Path, _version: &str) -> Result<(), Failure> {
    Ok(())
}

#[cfg(unix)]
pub fn remove_uninstall() {}

#[cfg(test)]
mod tests {
    use super::quote_windows_argument as quote;

    #[test]
    fn windows_arguments_survive_their_own_closing_quote() {
        assert_eq!(quote("plain"), r#""plain""#);
        assert_eq!(quote(r"C:\Program Files\a.json"), r#""C:\Program Files\a.json""#);
        assert_eq!(quote(r"C:\dir\"), r#""C:\dir\\""#, "a trailing backslash must not swallow the closing quote");
        assert_eq!(quote(r#"say "hi""#), r#""say \"hi\"""#);
        assert_eq!(quote(r#"back\"quote"#), r#""back\\\"quote""#);
    }
}
