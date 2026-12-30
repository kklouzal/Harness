//! Durable local records with atomic replacement (spec 4.2, 4.3).
use crate::failure::{Failure, codes};
use crate::paths::{Paths, ensure_private_dir, write_private};
use serde::{Deserialize, Serialize};
use std::sync::{Arc, Mutex};

#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq, Default)]
#[serde(rename_all = "snake_case")]
pub enum RegistrationState {
    #[default]
    Unconfigured,
    EnrollmentPending,
    Active,
    Removed,
}

impl RegistrationState {
    /// What Settings shows, in the words of the Devices page.
    pub fn label(self) -> &'static str {
        match self {
            Self::Unconfigured => "Not registered",
            Self::EnrollmentPending => "Registering",
            Self::Active => "Registered",
            Self::Removed => "Removed",
        }
    }
}

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq, Default)]
pub struct PendingEnrollment {
    pub secret: String,
    pub expires_at: String,
    /// Set durably before the first request, together with the CSR.
    pub operation_id: Option<String>,
    pub csr_der_b64: Option<String>,
}

impl std::fmt::Debug for PendingEnrollment {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("PendingEnrollment").field("expires_at", &self.expires_at).field("operation_id", &self.operation_id).finish_non_exhaustive()
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct PendingRenewal {
    pub operation_id: String,
    pub csr_der_b64: String,
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct Credential {
    pub chain_pem: Vec<String>,
    pub serial: String,
    pub not_before: i64,
    pub not_after: i64,
    pub device_ca_generation: i64,
}

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq, Default, Debug)]
pub struct Config {
    pub schema: u32,
    pub state: RegistrationState,
    pub instance_id: String,
    pub device_id: String,
    pub enrollment_id: String,
    pub harness_url: String,
    pub companion_url: String,
    pub control_url: String,
    /// A verified-only candidate name announced by Harness (spec 8.2 step 2).
    #[serde(default)]
    pub companion_url_ack_pending: Option<String>,
    /// When that name was verified, which starts the limit on how long running work can hold the move.
    #[serde(default)]
    pub companion_url_moved_at: i64,
    pub trust_generation: i64,
    pub root_fingerprints: Vec<String>,
    /// Key-store backend that holds this device's key.
    pub key_backend: Option<String>,
    pub enrollment: Option<PendingEnrollment>,
    pub renewal: Option<PendingRenewal>,
    pub credential: Option<Credential>,
    /// Generation of the staged device CA the device must move to (spec 10.3).
    #[serde(default)]
    pub renew_for_device_ca: Option<i64>,
    #[serde(default)]
    pub successor_root_acknowledged: Option<i64>,
    pub agent_stopped: bool,
    pub start_at_sign_in: bool,
    /// Direct control (spec 11.3), which only a person at this device switches on.
    #[serde(default)]
    pub direct_control: bool,
    /// The person at this device wants no glow on a screen an agent uses.
    #[serde(default)]
    pub glow_off: bool,
    #[serde(default)]
    pub notifications_off: harness_companion_ui::NotificationsOff,
}

impl Config {
    /// Enrollment material nothing has been bound to yet. Harness replaces a pending setup's secret
    /// on every download, so a newer file must replace it here too, or the two could never match.
    pub fn enrollment_unbound(&self) -> bool {
        self.state == RegistrationState::EnrollmentPending && self.enrollment.as_ref().is_some_and(|e| e.operation_id.is_none())
    }
}

pub const CONFIG_SCHEMA: u32 = 1;

/// What is on disk now, with defaults for a fresh computer. Creates nothing, so setup can decide before anyone agrees to it.
pub fn read_config(paths: &Paths) -> Result<Config, Failure> {
    let config = match std::fs::read(paths.config()) {
        Ok(bytes) => {
            let config: Config = serde_json::from_slice(&bytes).map_err(|e| Failure::new(codes::SETUP_INVALID, format!("The companion's configuration is unreadable: {e}")))?;
            if config.schema != CONFIG_SCHEMA {
                return Err(Failure::new(codes::SETUP_INVALID, format!("Configuration schema {} is not supported.", config.schema)));
            }
            config
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Config { schema: CONFIG_SCHEMA, start_at_sign_in: true, ..Config::default() },
        Err(e) => return Err(Failure::io("configuration", e)),
    };
    Ok(config)
}

/// The single owner of `config.json`. Every change is durable before it is visible to callers.
#[derive(Clone)]
pub struct ConfigStore {
    path: std::path::PathBuf,
    inner: Arc<Mutex<Config>>,
}

impl ConfigStore {
    pub fn load(paths: &Paths) -> Result<Self, Failure> {
        ensure_private_dir(&paths.data)?;
        let config = read_config(paths)?;
        Ok(Self { path: paths.config(), inner: Arc::new(Mutex::new(config)) })
    }

    pub fn get(&self) -> Config {
        self.inner.lock().expect("config lock").clone()
    }

    /// Applies a change only if it can be stored; on a write failure memory keeps the old value.
    pub fn update<R>(&self, change: impl FnOnce(&mut Config) -> R) -> Result<R, Failure> {
        let mut guard = self.inner.lock().expect("config lock");
        let mut next = guard.clone();
        let result = change(&mut next);
        if next != *guard {
            let bytes = serde_json::to_vec_pretty(&next).map_err(|e| Failure::io("configuration", e))?;
            write_private(&self.path, &bytes)?;
            *guard = next;
        }
        Ok(result)
    }
}

/// Reads a JSON state file; a missing file is the default value.
pub fn read_json_or_default<T: for<'a> Deserialize<'a> + Default>(path: &std::path::Path) -> Result<T, Failure> {
    match std::fs::read(path) {
        Ok(bytes) => serde_json::from_slice(&bytes).map_err(|e| Failure::io(&path.display().to_string(), e)),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(T::default()),
        Err(e) => Err(Failure::io(&path.display().to_string(), e)),
    }
}

pub fn write_json<T: Serialize>(path: &std::path::Path, value: &T) -> Result<(), Failure> {
    if let Some(parent) = path.parent() {
        ensure_private_dir(parent)?;
    }
    let bytes = serde_json::to_vec_pretty(value).map_err(|e| Failure::io("state", e))?;
    write_private(path, &bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Settings shows these, so each state reads differently and none falls back to the enum's name.
    #[test]
    fn every_registration_state_has_its_own_label_in_the_devices_pages_words() {
        let labels = [
            (RegistrationState::Unconfigured, "Not registered"),
            (RegistrationState::EnrollmentPending, "Registering"),
            (RegistrationState::Active, "Registered"),
            (RegistrationState::Removed, "Removed"),
        ];
        for (state, expected) in labels {
            // A new variant fails to compile here until it is given a label above.
            match state {
                RegistrationState::Unconfigured | RegistrationState::EnrollmentPending | RegistrationState::Active | RegistrationState::Removed => {}
            }
            assert_eq!(state.label(), expected);
            assert!(!state.label().is_empty());
            assert!(!state.label().to_lowercase().contains("enroll"), "{state:?}");
        }
        let distinct: std::collections::HashSet<_> = labels.iter().map(|(state, _)| state.label()).collect();
        assert_eq!(distinct.len(), labels.len());
    }
}
