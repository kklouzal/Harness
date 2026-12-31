//! The Harness companion: one binary with the installer, launcher and app roles (spec 6.3), the
//! enrollment and connection state machines, and execution of tools on this computer.
pub mod activity;
pub mod app;
pub mod artifacts;
pub mod cancel;
pub mod credentials;
pub mod csr;
pub mod desktop_ops;
pub mod exec;
pub mod failure;
pub mod files;
pub mod flow;
pub mod http;
pub mod install;
pub mod ipc;
pub mod jobs;
pub mod journal;
pub mod jws;
pub mod keystore;
pub mod machine_trust;
pub mod notices;
pub mod output;
pub mod paths;
pub mod platform;
pub mod process;
pub mod registration;
pub mod session;
pub mod state;
pub mod tls;
pub mod transfer;
pub mod update;
pub mod window;

/// Semantic version plus a hash of the companion's source tree, including the lockfile (spec 18.1).
pub const VERSION: &str = env!("HARNESS_COMPANION_VERSION");
