//! Per-user install and data locations (spec 6.3). Tests root everything in a temporary directory.
use crate::failure::Failure;
use std::path::{Path, PathBuf};

#[cfg(windows)]
pub const EXE_NAME: &str = "harness-companion.exe";
#[cfg(not(windows))]
pub const EXE_NAME: &str = "harness-companion";

#[derive(Debug, Clone)]
pub struct Paths {
    pub install_root: PathBuf,
    pub data: PathBuf,
    /// Directory of the single-instance endpoint on Unix.
    pub runtime: PathBuf,
    /// XDG autostart directory on Linux.
    pub autostart: PathBuf,
    /// XDG applications directory on Linux, for the menu entry. Windows asks the shell for its folder.
    pub menu: PathBuf,
}

impl Paths {
    #[cfg(unix)]
    pub fn for_user() -> Result<Self, Failure> {
        let home = home_dir().ok_or_else(|| Failure::new(crate::failure::codes::FILE_IO_ERROR, "HOME is not set"))?;
        let xdg = |name: &str, fallback: PathBuf| std::env::var_os(name).map(PathBuf::from).filter(|p| p.is_absolute()).unwrap_or(fallback);
        let data_home = xdg("XDG_DATA_HOME", home.join(".local/share"));
        let install_root = data_home.join("harness-companion");
        // Not a shared temporary directory, where another user could create this name first.
        let runtime = xdg("XDG_RUNTIME_DIR", install_root.join("run")).join("harness-companion");
        Ok(Self { data: install_root.join("state"), install_root, runtime, autostart: xdg("XDG_CONFIG_HOME", home.join(".config")).join("autostart"), menu: data_home.join("applications") })
    }

    #[cfg(windows)]
    pub fn for_user() -> Result<Self, Failure> {
        let local = std::env::var_os("LOCALAPPDATA").map(PathBuf::from).ok_or_else(|| Failure::new(crate::failure::codes::FILE_IO_ERROR, "LOCALAPPDATA is not set"))?;
        let data = local.join("Harness Companion");
        Ok(Self { install_root: local.join("Programs").join("Harness Companion"), runtime: data.join("run"), autostart: PathBuf::new(), menu: PathBuf::new(), data })
    }

    pub fn under(root: &Path) -> Self {
        Self { install_root: root.join("install"), data: root.join("install/state"), runtime: root.join("run"), autostart: root.join("autostart"), menu: root.join("applications") }
    }

    pub fn launcher(&self) -> PathBuf {
        self.install_root.join(EXE_NAME)
    }
    pub fn versions(&self) -> PathBuf {
        self.install_root.join("versions")
    }
    pub fn slot(&self, version: &str) -> PathBuf {
        self.versions().join(version).join(EXE_NAME)
    }
    pub fn config(&self) -> PathBuf {
        self.data.join("config.json")
    }
    pub fn update_state(&self) -> PathBuf {
        self.data.join("update.json")
    }
    pub fn health_report(&self) -> PathBuf {
        self.data.join("update-health.json")
    }
    pub fn staging(&self) -> PathBuf {
        self.data.join("update-staging")
    }
    pub fn key_file(&self) -> PathBuf {
        self.data.join("device-key.p8")
    }
    pub fn journal(&self) -> PathBuf {
        self.data.join("journal")
    }
    pub fn artifacts(&self) -> PathBuf {
        self.data.join("artifacts")
    }
    pub fn jobs(&self) -> PathBuf {
        self.data.join("jobs")
    }
    pub fn instance_lock(&self) -> PathBuf {
        self.data.join("instance.lock")
    }
    pub fn spool_file_name(&self, device_id: &str) -> String {
        format!("{device_id}.json")
    }
}

#[cfg(unix)]
pub fn home_dir() -> Option<PathBuf> {
    std::env::var_os("HOME").map(PathBuf::from).filter(|p| p.is_absolute())
}

#[cfg(windows)]
pub fn home_dir() -> Option<PathBuf> {
    std::env::var_os("USERPROFILE").map(PathBuf::from).filter(|p| p.is_absolute())
}

/// Owner-only directory for companion state.
pub fn ensure_private_dir(dir: &Path) -> Result<(), Failure> {
    std::fs::create_dir_all(dir).map_err(|e| Failure::io(&dir.display().to_string(), e))?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(dir, std::fs::Permissions::from_mode(0o700)).map_err(|e| Failure::io(&dir.display().to_string(), e))?;
    }
    Ok(())
}

/// Atomic owner-only replacement of a state file (spec 4.3).
pub fn write_private(path: &Path, bytes: &[u8]) -> Result<(), Failure> {
    harness_companion_trust::write_atomic(path, bytes, 0o600).map_err(|e| Failure::io(&path.display().to_string(), e))
}
