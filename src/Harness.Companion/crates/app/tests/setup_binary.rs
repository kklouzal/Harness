//! The real binary in its roles, in a private XDG environment (spec 6.3, 18.3). No machine state is
//! touched: `--no-trust-prompt` stands in for the person declining the elevation prompt.
#![cfg(unix)]
mod common;

use common::{DEVICE, FakeHarness, INSTANCE, now, secret};
use harness_companion::registration::append_trailer;
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

const BIN: &str = env!("CARGO_BIN_EXE_harness-companion");

struct Env {
    root: PathBuf,
}

/// Another process copies it into place. A file this process wrote cannot run while a program another test is starting still
/// holds it open ("Text file busy").
fn write_program(path: &Path, bytes: &[u8]) {
    let part = path.with_extension("part");
    std::fs::write(&part, bytes).unwrap();
    assert!(Command::new("install").args(["-m", "755"]).args([&part, path]).status().unwrap().success());
    std::fs::remove_file(&part).unwrap();
}

impl Env {
    fn new() -> Self {
        let root = std::env::temp_dir().join(format!("hc-e2e-{}", &uuid::Uuid::new_v4().to_string()[..12]));
        std::fs::create_dir_all(root.join("home")).unwrap();
        std::fs::create_dir_all(root.join("downloads")).unwrap();
        Self { root }
    }

    fn command(&self, program: &Path) -> Command {
        let mut command = Command::new(program);
        command
            .env_clear()
            .env("HOME", self.root.join("home"))
            .env("XDG_DATA_HOME", self.root.join("data"))
            .env("XDG_CONFIG_HOME", self.root.join("config"))
            .env("XDG_RUNTIME_DIR", self.root.join("run"))
            .env("PATH", "/usr/bin:/bin")
            .stdin(std::process::Stdio::null());
        command
    }

    fn install_root(&self) -> PathBuf {
        self.root.join("data/harness-companion")
    }

    fn paths(&self) -> harness_companion::paths::Paths {
        harness_companion::paths::Paths {
            install_root: self.install_root(),
            data: self.install_root().join("state"),
            runtime: self.root.join("run/harness-companion"),
            autostart: self.root.join("config/autostart"),
            menu: self.root.join("data/applications"),
        }
    }

    fn setup_file(&self, name: &str, registration_json: &[u8]) -> PathBuf {
        let bytes = append_trailer(&std::fs::read(BIN).unwrap(), registration_json);
        let path = self.root.join("downloads").join(name);
        write_program(&path, &bytes);
        path
    }

    fn run_setup(&self, setup: &Path, extra: &[&str]) -> Output {
        self.command(setup).args(["setup", "--no-launch", "--no-trust-prompt"]).args(extra).output().unwrap()
    }

    fn version(&self) -> String {
        let output = Command::new(BIN).arg("print-version").output().unwrap();
        String::from_utf8(output.stdout).unwrap().trim().to_string()
    }

    fn config(&self) -> serde_json::Value {
        serde_json::from_slice(&std::fs::read(self.install_root().join("state/config.json")).unwrap()).unwrap()
    }
}

impl Drop for Env {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

fn contains(haystack: &[u8], needle: &[u8]) -> bool {
    haystack.windows(needle.len()).any(|w| w == needle)
}

fn stderr(output: &Output) -> String {
    String::from_utf8_lossy(&output.stderr).into_owned()
}

#[tokio::test]
async fn a01_a45_a07_setup_installs_tampering_is_caught_and_a_valid_install_survives() {
    let harness = FakeHarness::start().await;
    let env = Env::new();
    let version = env.version();
    assert!(version.contains('+'), "semantic version plus a source hash: {version}");
    let json = serde_json::to_vec(&harness.registration(now() + 3600)).unwrap();

    // A corrupted trailer installs nothing.
    let mut tampered = append_trailer(&std::fs::read(BIN).unwrap(), &json);
    let at = tampered.len() - json.len() - 40;
    tampered[at] ^= 1;
    let corrupt = env.root.join("downloads/corrupt");
    write_program(&corrupt, &tampered);
    let output = env.run_setup(&corrupt, &[]);
    assert!(!output.status.success());
    assert!(stderr(&output).contains("setup_invalid"), "{}", stderr(&output));
    assert!(!env.install_root().join("harness-companion").exists());

    // A good setup file installs as this user, with no secret in the installed copies.
    let setup = env.setup_file("harness-companion-setup-1-x86_64", &json);
    let output = env.run_setup(&setup, &[]);
    assert!(output.status.success(), "{}", stderr(&output));
    assert!(stderr(&output).contains("trust_approval_required"), "{}", stderr(&output));
    let launcher = env.install_root().join("harness-companion");
    let slot = env.install_root().join("versions").join(&version).join("harness-companion");
    for path in [&launcher, &slot] {
        let bytes = std::fs::read(path).unwrap();
        assert!(!contains(&bytes, secret().as_bytes()), "{} carries the secret", path.display());
        assert_eq!(bytes, std::fs::read(BIN).unwrap(), "{} is the payload exactly", path.display());
    }
    let config = env.config();
    assert_eq!(config["state"], "enrollment_pending");
    assert_eq!(config["device_id"], DEVICE);
    assert_eq!(config["instance_id"], INSTANCE);
    assert_eq!(config["enrollment"]["operation_id"], serde_json::Value::Null);
    let mode = std::fs::metadata(env.install_root().join("state/config.json")).unwrap().permissions().mode();
    assert_eq!(mode & 0o777, 0o600, "the file holding the secret is owner-only");
    let autostart = std::fs::read_to_string(env.root.join("config/autostart/harness-companion.desktop")).unwrap();
    assert!(autostart.contains("launcher"));
    assert!(autostart.contains(launcher.to_str().unwrap()));
    // The way to open Harness, and to start it again after Exit: it runs the launcher, shows in the menu, and its icon is a real file.
    let menu = std::fs::read_to_string(env.root.join("data/applications/harness-companion.desktop")).unwrap();
    assert!(menu.contains(&format!("Exec=\"{}\" launcher --open\n", launcher.to_str().unwrap())), "{menu}");
    assert!(!menu.contains("NoDisplay") && !menu.contains("Hidden") && !menu.contains("Autostart"), "{menu}");
    let icon = menu.lines().find_map(|line| line.strip_prefix("Icon=")).expect("an icon");
    assert_eq!(&std::fs::read(icon).unwrap()[..8], b"\x89PNG\r\n\x1a\n");
    assert!(Path::new(icon).starts_with(env.install_root()), "the icon goes with the install tree");

    // Downloading again replaces the secret on Harness, so an unbound enrollment takes the new one.
    let mut redownload = harness.registration(now() + 3600);
    use base64::Engine;
    redownload.enrollment_secret = base64::engine::general_purpose::URL_SAFE_NO_PAD.encode([9u8; 32]);
    let second = env.setup_file("second-download", &serde_json::to_vec(&redownload).unwrap());
    let output = env.run_setup(&second, &[]);
    assert!(output.status.success(), "{}", stderr(&output));
    assert_eq!(env.config()["enrollment"]["secret"], redownload.enrollment_secret.as_str());
    let output = env.run_setup(&setup, &[]);
    assert!(output.status.success(), "{}", stderr(&output));
    assert_eq!(env.config()["device_id"], DEVICE);

    // Once enrollment has bound an operation, a later file repairs and the transaction stays exact.
    let mut bound = env.config();
    bound["enrollment"]["operation_id"] = serde_json::json!("6f3e1a44-5c0e-4f6a-9d7e-444444444444");
    bound["enrollment"]["csr_der_b64"] = serde_json::json!("AAAA");
    std::fs::write(env.install_root().join("state/config.json"), serde_json::to_vec(&bound).unwrap()).unwrap();
    let output = env.run_setup(&second, &[]);
    assert!(output.status.success(), "{}", stderr(&output));
    assert_eq!(env.config()["enrollment"]["operation_id"], "6f3e1a44-5c0e-4f6a-9d7e-444444444444");
    assert_ne!(env.config()["enrollment"]["secret"], redownload.enrollment_secret.as_str());

    // An expired file over a valid install repairs, and never disturbs the identity.
    let expired = serde_json::to_vec(&harness.registration(now() - 100)).unwrap();
    let old = env.setup_file("expired", &expired);
    let output = env.run_setup(&old, &[]);
    assert!(output.status.success(), "{}", stderr(&output));
    assert_eq!(env.config()["device_id"], DEVICE);

    // Another Harness's file is refused without an explicit replacement.
    let mut other = harness.registration(now() + 3600);
    other.instance_id = "6f3e1a44-5c0e-4f6a-9d7e-999999999999".into();
    let foreign = env.setup_file("foreign", &serde_json::to_vec(&other).unwrap());
    let output = env.run_setup(&foreign, &[]);
    assert!(!output.status.success());
    assert!(stderr(&output).contains("wrong_instance"), "{}", stderr(&output));
    assert_eq!(env.config()["instance_id"], INSTANCE);
    // Opened (no option) where the setup window cannot open: the replacement is a choice only that window offers, so
    // without it the refusal stands and nothing is replaced.
    let output = env.command(&foreign).env("DISPLAY", ":4242").output().unwrap();
    assert!(!output.status.success());
    assert!(stderr(&output).contains("the setup window could not open") && stderr(&output).contains("wrong_instance"), "{}", stderr(&output));
    assert_eq!(env.config()["instance_id"], INSTANCE);
    // With the explicit replacement, the identity is new.
    let output = env.run_setup(&foreign, &["--replace"]);
    assert!(output.status.success(), "{}", stderr(&output));
    assert_eq!(env.config()["instance_id"], "6f3e1a44-5c0e-4f6a-9d7e-999999999999");
}

/// What the wizard does when Next is pressed: decide again, from what is installed by then.
#[tokio::test]
async fn setup_decisions_create_nothing_and_follow_what_is_installed_now() {
    use harness_companion::failure::codes;
    use harness_companion::install::{SetupDecision, SetupOptions, decide_setup, replacement_offer};
    use harness_companion::paths::Paths;
    use harness_companion::state::{ConfigStore, RegistrationState, read_config};
    let harness = FakeHarness::start().await;
    let registration = harness.registration(now() + 3600);
    let env = Env::new();
    let root = env.root.join("computer");
    let paths = Paths::under(&root);
    let machine = harness_companion_trust::MachinePaths { ledger: root.join("ledger.json"), spool: root.join("spool"), helper: root.join("helper") };
    let options = SetupOptions::default();
    let decide = |paths: &Paths| decide_setup(&options, &read_config(paths).unwrap(), &registration, &machine, now());

    assert!(!decide(&paths).unwrap().repair, "a fresh computer installs");
    assert!(!root.exists(), "a person who exits at the welcome page leaves nothing behind");

    // Enrolled by something else while the welcome page was open: this is now a repair, not a new identity.
    let store = ConfigStore::load(&paths).unwrap();
    store.update(|config| {
        config.state = RegistrationState::Active;
        config.instance_id = registration.instance_id.clone();
    }).unwrap();
    assert!(decide(&paths).unwrap().repair);

    // Registered with another Harness meanwhile: refused, where the decision from before would have overwritten it.
    store.update(|config| config.instance_id = "another-instance".to_owned()).unwrap();
    let refusal = decide(&paths).unwrap_err();
    assert_eq!(refusal.code, codes::WRONG_INSTANCE);
    assert!(refusal.message.contains(harness_companion::platform::REPLACE_HOW), "{}", refusal.message);
    // A person who opened the file is offered the replacement as an explicit choice (the wizard), for this refusal.
    assert!(replacement_offer(&refusal).is_some_and(|offer| offer.contains("another Harness")));

    // What every message about --replace promises. Without it a removed registration stays removed, and the
    // refusal says how to pass it; with it, a registered or removed computer gets a new identity from an
    // unexpired file, and a computer with no registration installs as it would anyway.
    let replace = SetupOptions { replace: true, ..SetupOptions::default() };
    let decide_replacing = |paths: &Paths| decide_setup(&replace, &read_config(paths).unwrap(), &registration, &machine, now());
    assert_eq!(decide_replacing(&paths).unwrap(), SetupDecision { repair: false, replaces_identity: true }, "another Harness's registration");
    store.update(|config| {
        config.state = RegistrationState::Removed;
        config.instance_id = registration.instance_id.clone();
    }).unwrap();
    let refusal = decide(&paths).unwrap_err();
    assert_eq!(refusal.code, codes::REGISTRATION_REMOVED);
    assert!(refusal.message.contains("--replace") && refusal.message.contains(harness_companion::platform::REPLACE_HOW), "{}", refusal.message);
    assert!(replacement_offer(&refusal).is_some_and(|offer| offer.contains("removed")));
    assert_eq!(decide_replacing(&paths).unwrap(), SetupDecision { repair: false, replaces_identity: true }, "a removed registration");
    // The replacement keeps every check of its own: an expired file replaces nothing, and that refusal offers nothing.
    let expired = harness.registration(now() - 100);
    let refusal = decide_setup(&replace, &read_config(&paths).unwrap(), &expired, &machine, now()).unwrap_err();
    assert_eq!(refusal.code, codes::SETUP_EXPIRED);
    assert!(replacement_offer(&refusal).is_none());
    store.update(|config| config.state = RegistrationState::Active).unwrap();
    assert_eq!(decide_replacing(&paths).unwrap(), SetupDecision { repair: false, replaces_identity: true }, "a registered computer");
    store.update(|config| config.state = RegistrationState::Unconfigured).unwrap();
    assert_eq!(decide_replacing(&paths).unwrap(), SetupDecision { repair: false, replaces_identity: false }, "nothing to replace");
}

#[tokio::test]
async fn a05_an_expired_setup_on_a_fresh_computer_is_refused() {
    let harness = FakeHarness::start().await;
    let env = Env::new();
    let setup = env.setup_file("expired", &serde_json::to_vec(&harness.registration(now() - 100)).unwrap());
    let output = env.run_setup(&setup, &[]);
    assert!(!output.status.success());
    assert!(stderr(&output).contains("setup_expired"), "{}", stderr(&output));
    assert!(!env.install_root().join("harness-companion").exists());
}

#[tokio::test]
async fn a02_the_generic_installer_takes_a_registration_file() {
    let harness = FakeHarness::start().await;
    let env = Env::new();
    let generic = env.root.join("downloads/generic");
    write_program(&generic, &std::fs::read(BIN).unwrap());

    // Without a file and with nobody to ask, it says what it needs.
    let output = env.command(&generic).args(["setup", "--no-launch", "--no-trust-prompt"]).output().unwrap();
    assert!(!output.status.success());
    assert!(stderr(&output).contains("registration"), "{}", stderr(&output));

    let file = env.root.join("downloads/registration.json");
    std::fs::write(&file, serde_json::to_vec(&harness.registration(now() + 3600)).unwrap()).unwrap();
    let output = env.command(&generic).args(["setup", "--no-launch", "--no-trust-prompt", "--registration"]).arg(&file).output().unwrap();
    assert!(output.status.success(), "{}", stderr(&output));
    assert_eq!(env.config()["device_id"], DEVICE);
}

/// I15: a repair from a chosen registration file moves this device's session only to an address that answers
/// for this instance under a root the device already had, and takes the file's roots and trust generation only
/// from a trust step a person confirmed. A setup file's own trailer still repairs everything (a01_a45_a07).
// The fakes answer while this thread waits on the setup process.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a07_a_repair_from_a_file_proves_its_origin_and_takes_no_unconfirmed_roots() {
    let harness = FakeHarness::start().await;
    let stranger = FakeHarness::start().await;
    let env = Env::new();
    let setup = env.setup_file("setup", &serde_json::to_vec(&harness.registration(now() + 3600)).unwrap());
    assert!(env.run_setup(&setup, &[]).status.success());
    // Bound to an operation, so a later file is a repair, and with an address a repair visibly replaces.
    let mut bound = env.config();
    bound["enrollment"]["operation_id"] = serde_json::json!("6f3e1a44-5c0e-4f6a-9d7e-444444444444");
    bound["enrollment"]["csr_der_b64"] = serde_json::json!("AAAA");
    bound["harness_url"] = serde_json::json!("https://old.example");
    std::fs::write(env.install_root().join("state/config.json"), serde_json::to_vec(&bound).unwrap()).unwrap();
    let before = env.config();
    let generic = env.root.join("downloads/generic");
    write_program(&generic, &std::fs::read(BIN).unwrap());
    // The platform store: this Harness's root, and the stranger's standing in for a public CA.
    let platform_roots = env.root.join("platform-roots.pem");
    std::fs::write(&platform_roots, harness.root_ca().cert.pem() + &stranger.root_ca().cert.pem()).unwrap();
    let file = env.root.join("downloads/registration.json");
    let repair = |registration: &harness_companion::registration::Registration, roots: Option<&Path>| {
        std::fs::write(&file, serde_json::to_vec(registration).unwrap()).unwrap();
        let mut command = env.command(&generic);
        command.args(["setup", "--no-launch", "--no-trust-prompt", "--registration"]).arg(&file);
        if let Some(roots) = roots {
            command.env("SSL_CERT_FILE", roots);
        }
        command.output().unwrap()
    };

    // This instance's identifiers, this Harness's root beside the stranger's, and the stranger's address.
    let mut redirect = stranger.registration(now() + 3600);
    redirect.root_certificates_pem.extend(harness.registration(now() + 3600).root_certificates_pem);
    let output = repair(&redirect, Some(&platform_roots));
    assert!(!output.status.success(), "the session moved to an address that did not prove itself");
    // Refused by the TLS check against this instance's roots: the stranger answers, as this instance even.
    assert!(stderr(&output).contains("could not be verified") && stderr(&output).contains("server_untrusted"), "{}", stderr(&output));
    assert_eq!(env.config(), before, "nothing changed");

    // None of this instance's roots is in the store, so nothing can prove the address.
    let output = repair(&harness.registration(now() + 3600), None);
    assert!(!output.status.success());
    assert!(stderr(&output).contains("trust_repair_required"), "{}", stderr(&output));
    assert_eq!(env.config(), before);

    // The real address proves itself and the addresses are repaired. The prompt was not approved, so the file's
    // extra root and inflated generation, both unsigned, are not taken.
    let mut honest = harness.registration(now() + 3600);
    honest.trust_generation = 9;
    honest.root_certificates_pem.push(stranger.root_ca().cert.pem());
    let output = repair(&honest, Some(&platform_roots));
    assert!(output.status.success(), "{}", stderr(&output));
    assert!(stderr(&output).contains("trust_approval_required"), "{}", stderr(&output));
    let after = env.config();
    assert_eq!(after["harness_url"], harness.url.as_str());
    assert_eq!(after["companion_url"], before["companion_url"]);
    assert_eq!(after["root_fingerprints"], before["root_fingerprints"]);
    assert_eq!(after["trust_generation"], 1);
    assert_eq!(after["device_id"], DEVICE);
    assert_eq!(after["enrollment"], before["enrollment"], "a repair redeems nothing");
}

#[tokio::test]
async fn a73a_a_slot_or_launcher_can_neither_run_setup_nor_the_trust_step() {
    let harness = FakeHarness::start().await;
    let env = Env::new();
    let setup = env.setup_file("setup", &serde_json::to_vec(&harness.registration(now() + 3600)).unwrap());
    assert!(env.run_setup(&setup, &[]).status.success());
    let version = env.version();
    let slot = env.install_root().join("versions").join(&version).join("harness-companion");
    let launcher = env.install_root().join("harness-companion");
    for binary in [&slot, &launcher] {
        for args in [vec!["trust-apply"], vec!["setup", "--no-trust-prompt", "--no-launch"]] {
            let output = env.command(binary).args(&args).output().unwrap();
            assert!(!output.status.success(), "{} {args:?}", binary.display());
            assert!(stderr(&output).contains("trust_approval_required"), "{} {args:?}: {}", binary.display(), stderr(&output));
        }
    }
}

#[tokio::test]
async fn a48_uninstall_works_offline_and_preserves_user_files() {
    let harness = FakeHarness::start().await;
    let env = Env::new();
    let setup = env.setup_file("setup", &serde_json::to_vec(&harness.registration(now() + 3600)).unwrap());
    assert!(env.run_setup(&setup, &[]).status.success());
    assert!(env.root.join("data/applications/harness-companion.desktop").exists());
    let project = env.root.join("home/project.txt");
    std::fs::write(&project, b"mine").unwrap();
    let permissions = env.root.join("home/.local/state/harness-companion");
    std::fs::create_dir_all(&permissions).unwrap();
    std::fs::write(permissions.join("wayland-portal-token"), b"token").unwrap();
    let launcher = env.install_root().join("harness-companion");
    let output = env.command(&launcher).args(["uninstall", "--keep-trust"]).output().unwrap();
    assert!(output.status.success(), "{}", stderr(&output));
    assert!(!env.install_root().exists());
    assert!(!permissions.exists(), "a later installation asks for the screen again");
    assert!(!env.root.join("config/autostart/harness-companion.desktop").exists());
    assert!(!env.root.join("data/applications/harness-companion.desktop").exists());
    assert_eq!(std::fs::read(&project).unwrap(), b"mine");
}

#[tokio::test]
async fn a46_a_second_launch_opens_harness_in_the_running_instance() {
    let env = Env::new();
    let paths = env.paths();
    let _instance = harness_companion::ipc::try_acquire(&paths).unwrap().expect("the instance lock");
    let (seen, verbs) = std::sync::mpsc::channel();
    let seen = std::sync::Mutex::new(seen);
    harness_companion::ipc::serve(&paths, std::sync::Arc::new(move |verb| seen.lock().unwrap().send(verb).is_ok())).unwrap();
    // This process's session is the instance's.
    let session = harness_companion::platform::session_id();
    let conversation = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11".to_string();
    // The app role sees the same instance too, and does not start a second one.
    for (args, shown) in [(vec!["launcher"], None), (vec!["launcher", "--open", &conversation], Some(conversation.clone())), (vec!["app"], None)] {
        let output = env.command(Path::new(BIN)).args(&args).env("XDG_SESSION_ID", &session).env("XDG_ACTIVATION_TOKEN", "proof").output().unwrap();
        assert!(output.status.success(), "{args:?}: {}", stderr(&output));
        let opened = harness_companion::ipc::Verb::Open { conversation: shown, token: Some("proof".into()) };
        assert_eq!(verbs.recv_timeout(std::time::Duration::from_secs(5)).unwrap(), opened, "{args:?}");
    }
    // Without a session in common, the instance says so and shows nothing here.
    let output = env.command(Path::new(BIN)).arg("launcher").env("XDG_SESSION_ID", "another-session").output().unwrap();
    assert!(output.status.success(), "{}", stderr(&output));
    assert!(stderr(&output).contains("another session"), "{}", stderr(&output));
    assert!(verbs.recv_timeout(std::time::Duration::from_millis(200)).is_err());
}

/// A click on a notification can come just as an update starts. Its launcher must not start the version under test a second time,
/// whose copy ends at once and looks like a version that cannot run.
#[test]
fn a_start_while_an_update_is_tried_waits_for_it_and_then_opens_harness() {
    use harness_companion::update::UpdateRecord;
    use std::time::Duration;
    let env = Env::new();
    let paths = env.paths();
    harness_companion::paths::ensure_private_dir(&paths.data).unwrap();
    let (slot, started) = (paths.slot("2.0.0"), env.root.join("started"));
    std::fs::create_dir_all(slot.parent().unwrap()).unwrap();
    // It takes a moment to become the instance and another to say that it is well, as a program an antivirus looks at first.
    let app = format!(
        "#!/bin/sh\ntouch {started}\nsleep 1\nexec 9>>{lock}\nflock -n 9 || exit 0\nprintf '{{\"version\":\"2.0.0\",\"pid\":%s,\"state\":\"connected\"}}' $$ > {report}.t && mv {report}.t {report}\nsleep 5\n",
        started = started.display(),
        lock = paths.instance_lock().display(),
        report = paths.health_report().display()
    );
    write_program(&slot, app.as_bytes());
    UpdateRecord { current: Some("1.0.0".into()), pending: Some("2.0.0".into()), ..Default::default() }.save(&paths).unwrap();
    let (seen, verbs) = std::sync::mpsc::channel();
    let seen = std::sync::Mutex::new(seen);
    harness_companion::ipc::serve(&paths, std::sync::Arc::new(move |verb| seen.lock().unwrap().send(verb).is_ok())).unwrap();

    let mut update = env.command(Path::new(BIN)).args(["launcher", "--handoff"]).spawn().unwrap();
    while !started.exists() {
        std::thread::sleep(Duration::from_millis(20));
    }
    let click = env.command(Path::new(BIN)).args(["launcher", "--open"]).env("XDG_SESSION_ID", harness_companion::platform::session_id()).output().unwrap();
    assert!(click.status.success(), "{}", stderr(&click));
    assert_eq!(verbs.recv_timeout(Duration::from_secs(5)).unwrap(), harness_companion::ipc::Verb::Open { conversation: None, token: None });
    assert!(update.wait().unwrap().success());
    let record = UpdateRecord::load(&paths).unwrap();
    assert_eq!((record.current.as_deref(), record.pending, record.bad), (Some("2.0.0"), None, vec![]));
}

#[tokio::test]
async fn a46_with_no_way_to_show_a_window_the_app_exits_rather_than_run_invisibly() {
    let harness = FakeHarness::start().await;
    let env = Env::new();
    let setup = env.setup_file("setup", &serde_json::to_vec(&harness.registration(now() + 3600)).unwrap());
    assert!(env.run_setup(&setup, &[]).status.success());
    let slot = env.install_root().join("versions").join(env.version()).join("harness-companion");
    let started = std::time::Instant::now();
    let output = env.command(&slot).arg("app").output().unwrap();
    assert!(!output.status.success());
    assert!(started.elapsed() < std::time::Duration::from_secs(10), "bounded exit");
    let message = stderr(&output);
    assert!(message.contains("window") || message.contains("no_interactive_desktop"), "{message}");
    // The instance lock went with it.
    let paths = harness_companion::paths::Paths {
        install_root: env.install_root(),
        data: env.install_root().join("state"),
        runtime: env.root.join("run/harness-companion"),
        autostart: env.root.join("config/autostart"),
        menu: env.root.join("data/applications"),
    };
    assert!(!harness_companion::ipc::instance_running(&paths));
}
