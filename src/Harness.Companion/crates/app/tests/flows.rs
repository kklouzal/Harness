//! Whole flows against a fake Harness over real TLS: enrollment, renewal, connection, execution,
//! artifacts, desktop ownership, Stop Agent, Exit, hostname moves and updates.
mod common;

use common::*;
use harness_companion::app::Connection;
use harness_companion::credentials;
use harness_companion::failure::codes;
use harness_companion::keystore::{FileKeyStore, KeyStore};
use harness_companion::registration::Registration;
use harness_companion::state::{ConfigStore, RegistrationState};
use harness_companion_desktop::Button;
use harness_companion_protocol::{self as wire, ArtifactChunkHeader, Frame};
use std::time::{Duration, Instant};
use tokio_tungstenite::tungstenite::protocol::Message;

async fn enrolled_bed(harness: &FakeHarness) -> Bed {
    let bed = Bed::new();
    let store = ConfigStore::load(&bed.paths).unwrap();
    credentials::begin_enrollment(&store, &harness.registration(now() + 3600), "owner-only file", now()).unwrap();
    bed
}

/// Enrolls and connects a fresh app.
async fn connected(harness: &FakeHarness) -> (Bed, FakeDesktop, std::sync::Arc<harness_companion::app::App>, Session) {
    let bed = enrolled_bed(harness).await;
    let fake = FakeDesktop::default();
    let app = bed.app(harness.trust(), &fake);
    app.start();
    let session = harness.next_session().await;
    // The fake has the session at the handshake, before the app records it as connected (which clears its last error):
    // a test acting on the app at once would race that.
    wait_for("Connected", || app.connection() == Connection::Connected).await;
    (bed, fake, app, session)
}

/// Connecting checks for updates once; arrange an offer only after that check has passed.
async fn settle_first_update_check(harness: &FakeHarness) {
    wait_for("the check at connect", || harness.observed(|o| o.manifest_requests >= 1)).await;
    tokio::time::sleep(Duration::from_millis(100)).await;
}

fn sh(script: &str) -> serde_json::Value {
    serde_json::json!({ "executable": "/bin/sh", "args": ["-c", script], "runtime_timeout_ms": 60_000, "output_limit_bytes": 1_048_576 })
}

async fn job_finished(session: &mut Session, job_id: &str) -> serde_json::Value {
    let until = Instant::now() + Duration::from_secs(30);
    loop {
        let inspect = session.call_ok("process.inspect", serde_json::json!({ "job_id": job_id }), None).await;
        if inspect["state"] != "running" {
            return inspect;
        }
        assert!(Instant::now() < until, "job did not finish");
        tokio::time::sleep(Duration::from_millis(30)).await;
    }
}

fn b64(value: &serde_json::Value) -> Vec<u8> {
    use base64::Engine;
    base64::engine::general_purpose::STANDARD.decode(value.as_str().unwrap()).unwrap()
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a01_enrolls_connects_and_reports_what_it_saw() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, session) = connected(&harness).await;
    assert_eq!(session.hello.server_cert.serial, "5e", "hello reports the certificate actually presented");
    assert!(!session.hello.server_cert.not_after.is_empty());
    assert_eq!(session.hello.protocol_max, wire::REVISION);
    assert!(!session.hello.credential_serial.is_empty());
    assert!(session.hello.capabilities.iter().any(|c| c == "process"));
    wait_for("Connected", || app.connection() == Connection::Connected).await;

    let config = app.config.get();
    assert_eq!(config.state, RegistrationState::Active);
    assert!(config.enrollment.is_none(), "the consumed secret is cleared");
    let saved = std::fs::read_to_string(bed.paths.config()).unwrap();
    assert!(!saved.contains(&secret()), "the secret is not on disk after enrollment");
    assert_eq!(config.credential.as_ref().unwrap().chain_pem.len(), 2, "leaf plus device CA");
    let requests = harness.observed(|o| o.enroll_requests.len());
    assert_eq!(requests, 1);
    assert!(!harness.observed(|o| o.no_cert_routes_saw_cert), "enroll, trust and renewal present no client certificate");
    assert_eq!(harness.observed(|o| o.connect_client_cert.clone()), vec![true]);
    let diagnostics = app.diagnostics_text();
    assert!(!diagnostics.contains(&secret()));
    assert!(diagnostics.contains("key_store: owner-only file"));
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a04_a05_a_lost_response_replays_the_exact_operation_and_issues_once() {
    let harness = FakeHarness::start().await;
    harness.script(|s| {
        s.lose_responses = 1;
        s.issuance_pending = 1;
    });
    let (_bed, _fake, app, _session) = connected(&harness).await;
    let requests = harness.observed(|o| o.enroll_requests.clone());
    assert!(requests.len() >= 3, "pending, lost, then answered: {}", requests.len());
    for request in &requests {
        assert_eq!(request["operation_id"], requests[0]["operation_id"], "the same operation");
        assert_eq!(request["csr_der"], requests[0]["csr_der"], "the exact persisted CSR");
    }
    assert_eq!(harness.observed(|o| o.issuances), 1, "no repeated issuance");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a05_expiry_blocks_only_an_unbound_credential() {
    let harness = FakeHarness::start().await;
    let bed = Bed::new();
    let store = ConfigStore::load(&bed.paths).unwrap();
    let keys = FileKeyStore { path: bed.paths.key_file() };
    let http = harness_companion::http::HttpClient { trust: harness.trust() };
    let facts = credentials::DeviceFacts { hostname: "h".into(), platform: "linux".into(), arch: "x86_64".into(), os_version: "t".into(), version: "1".into() };

    // An expired file cannot start anything.
    let expired = harness.registration(now() - 10);
    assert_eq!(credentials::begin_enrollment(&store, &expired, "file", now()).unwrap_err().code, codes::SETUP_EXPIRED);

    // Started in time but not bound before the deadline: refused locally, nothing sent.
    credentials::begin_enrollment(&store, &harness.registration(now() + 3600), "file", now()).unwrap();
    let late = now() + 7200;
    assert_eq!(credentials::run_enrollment(&http, &store, &keys, &facts, late).await.unwrap_err().code, codes::SETUP_EXPIRED);
    assert_eq!(harness.observed(|o| o.enroll_requests.len()), 0);

    // Bound while valid: a retry after the deadline still finishes. Crash before the response.
    harness.script(|s| s.lose_responses = 1);
    assert!(credentials::run_enrollment(&http, &store, &keys, &facts, now()).await.is_err());
    let bound = store.get().enrollment.unwrap();
    assert!(bound.operation_id.is_some() && bound.csr_der_b64.is_some(), "durable before the request");
    store.update(|c| c.enrollment.as_mut().unwrap().expires_at = harness_companion::registration::format_time(now() - 100)).unwrap();
    credentials::run_enrollment(&http, &store, &keys, &facts, now()).await.unwrap();
    assert_eq!(store.get().state, RegistrationState::Active);
    assert_eq!(harness.observed(|o| o.issuances), 1);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a06_a_consumed_setup_with_another_key_is_a_conflict_that_stops() {
    let harness = FakeHarness::start().await;
    let first = Bed::new();
    let store = ConfigStore::load(&first.paths).unwrap();
    let keys = FileKeyStore { path: first.paths.key_file() };
    let http = harness_companion::http::HttpClient { trust: harness.trust() };
    let facts = credentials::DeviceFacts { hostname: "h".into(), platform: "linux".into(), arch: "x86_64".into(), os_version: "t".into(), version: "1".into() };
    credentials::begin_enrollment(&store, &harness.registration(now() + 3600), "file", now()).unwrap();
    credentials::run_enrollment(&http, &store, &keys, &facts, now()).await.unwrap();

    // The same setup on another computer: another key, another operation.
    let second = Bed::new();
    let other_store = ConfigStore::load(&second.paths).unwrap();
    let other_keys = FileKeyStore { path: second.paths.key_file() };
    credentials::begin_enrollment(&other_store, &harness.registration(now() + 3600), "file", now()).unwrap();
    let failure = credentials::run_enrollment(&http, &other_store, &other_keys, &facts, now()).await.unwrap_err();
    assert_eq!(failure.code, codes::ENROLLMENT_CONFLICT);
    assert_eq!(harness_companion::session::policy_for(&failure.code, failure.retryable), harness_companion::session::RetryPolicy::Stop);
    assert!(other_store.get().credential.is_none(), "no cloned identity");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a15_renewal_recovers_an_expired_leaf_with_the_same_key_and_a_verified_proof() {
    let harness = FakeHarness::start().await;
    let bed = Bed::new();
    let store = ConfigStore::load(&bed.paths).unwrap();
    let keys = FileKeyStore { path: bed.paths.key_file() };
    let http = harness_companion::http::HttpClient { trust: harness.trust() };
    let facts = credentials::DeviceFacts { hostname: "h".into(), platform: "linux".into(), arch: "x86_64".into(), os_version: "t".into(), version: "1".into() };
    credentials::begin_enrollment(&store, &harness.registration(now() + 3600), "file", now()).unwrap();
    credentials::run_enrollment(&http, &store, &keys, &facts, now()).await.unwrap();
    let first = store.get().credential.unwrap();
    assert!(!credentials::renewal_due(Some(&first), now()));
    assert!(credentials::renewal_due(Some(&first), first.not_after - 86_400), "due with 30 days left");

    // The clock moves past the leaf: only the proof protocol gets a new one, with no client certificate.
    let key = keys.open().unwrap().unwrap();
    credentials::run_renewal(&http, &store, &key, now()).await.unwrap();
    let second = store.get().credential.unwrap();
    assert_ne!(first.serial, second.serial);
    assert_eq!(harness.observed(|o| o.renewals), 1);
    assert!(store.get().renewal.is_none());
    assert!(!harness.observed(|o| o.no_cert_routes_saw_cert));

    // A lost response keeps the transaction: the retry finds the same immutable result.
    harness.script(|s| s.lose_responses = 1);
    assert!(credentials::run_renewal(&http, &store, &key, now()).await.is_err());
    let pending = store.get().renewal.expect("the operation is durable across the failure");
    credentials::run_renewal(&http, &store, &key, now()).await.unwrap();
    assert_eq!(harness.observed(|o| o.renewals), 2, "one issuance per operation");
    assert!(store.get().renewal.is_none());
    assert_ne!(pending.operation_id, "");

    // Revocation denies recovery, and the supervisor's policy stops on it.
    harness.script(|s| s.revoked = true);
    let failure = credentials::run_renewal(&http, &store, &key, now()).await.unwrap_err();
    assert_eq!(failure.code, codes::REGISTRATION_REMOVED);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a04_an_expired_cached_result_starts_a_fresh_operation() {
    let harness = FakeHarness::start().await;
    let bed = Bed::new();
    let store = ConfigStore::load(&bed.paths).unwrap();
    let keys = FileKeyStore { path: bed.paths.key_file() };
    let http = harness_companion::http::HttpClient { trust: harness.trust() };
    let facts = credentials::DeviceFacts { hostname: "h".into(), platform: "linux".into(), arch: "x86_64".into(), os_version: "t".into(), version: "1".into() };
    credentials::begin_enrollment(&store, &harness.registration(now() + 3600), "file", now()).unwrap();
    // Enrollment's result expired during a long offline period.
    harness.script(|s| s.leaf_seconds = -10);
    credentials::run_enrollment(&http, &store, &keys, &facts, now()).await.unwrap();
    assert_eq!(store.get().state, RegistrationState::Active, "reconciled, identity preserved");
    assert!(store.get().credential.is_none(), "an expired leaf is not installed");
    harness.script(|s| s.leaf_seconds = 86_400 * 90);
    let key = keys.open().unwrap().unwrap();
    credentials::run_renewal(&http, &store, &key, now()).await.unwrap();
    assert!(store.get().credential.unwrap().not_after > now());
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a10_wrong_name_or_unknown_root_is_denied_with_no_insecure_retry() {
    // The certificate does not name the host in the URL.
    let wrong_name = FakeHarness::start_with_names(vec!["other.example.com".to_string()]).await;
    let http = harness_companion::http::HttpClient { trust: wrong_name.trust() };
    let failure = http.get_bytes(&wrong_name.url, "/api/companion/trust", 65536).await.unwrap_err();
    assert_eq!(failure.code, codes::HOSTNAME_MISMATCH);
    assert!(!failure.retryable);

    // A root this computer does not trust.
    let harness = FakeHarness::start().await;
    let stranger = FakeHarness::start().await;
    let http = harness_companion::http::HttpClient { trust: stranger.trust() };
    let failure = http.get_bytes(&harness.url, "/api/companion/trust", 65536).await.unwrap_err();
    assert_eq!(failure.code, codes::SERVER_UNTRUSTED);
    assert_eq!(harness_companion::session::policy_for(&failure.code, failure.retryable), harness_companion::session::RetryPolicy::Slow);

    // Nothing connects: enrollment needs the trusted root first.
    let bed = enrolled_bed(&harness).await;
    let fake = FakeDesktop::default();
    let app = bed.app(stranger.trust(), &fake);
    app.start();
    // The state is shown as the check returns, and the supervisor records its error just after.
    wait_for("the trust state", || app.connection() == Connection::TrustPending && app.last_error().is_some()).await;
    assert_eq!(app.last_error().unwrap().code, codes::TRUST_APPROVAL_REQUIRED);
    assert_eq!(harness.observed(|o| o.enroll_requests.len()), 0);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a14_identity_conflict_is_temporary_and_retried() {
    let harness = FakeHarness::start().await;
    harness.script(|s| {
        s.refuse_hello.push(wire::RefusedFrame { code: codes::IDENTITY_CONFLICT.into(), message: "in use".into(), retryable: true });
        s.refuse_upgrade.push((409, serde_json::json!({ "code": codes::IDENTITY_CONFLICT, "message": "in use", "retryable": true })));
    });
    let (_bed, _fake, app, _session) = connected(&harness).await;
    wait_for("Connected", || app.connection() == Connection::Connected).await;
    assert!(harness.observed(|o| o.connect_client_cert.len()) >= 3, "two refusals, then a session");
    app.begin_exit();
}

/// Inside the last ten minutes of a leaf, only a replaced credential is worth a reconnect: the same leaf again changes nothing,
/// and every session end cancels the device's work.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_leaf_near_expiry_is_not_reconnected_in_a_loop() {
    let harness = FakeHarness::start().await;
    harness.script(|s| s.leaf_seconds = 300);
    let (_bed, _fake, app, _session) = connected(&harness).await;
    // The first pass renews (the leaf is due) and moves onto the new one; after that nothing changes.
    tokio::time::sleep(Duration::from_millis(1500)).await;
    let connects = harness.observed(|o| o.connect_client_cert.len());
    tokio::time::sleep(Duration::from_millis(1500)).await;
    assert_eq!(harness.observed(|o| o.connect_client_cert.len()), connects, "no reconnect loop on an unchanged leaf");
    assert!(connects <= 2, "{connects} connects");
    app.begin_exit();
}

/// A renewal the device CA's move asks for is retried after a failure with a growing wait, not on every 15-second pass.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_forced_renewal_that_keeps_failing_backs_off() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, _session) = connected(&harness).await;
    tokio::time::sleep(Duration::from_millis(300)).await;
    let before = harness.observed(|o| o.challenge_keys.len());
    harness.script(|s| s.lose_responses = 100);
    app.config.update(|c| c.renew_for_device_ca = Some(2)).unwrap();
    for _ in 0..3 {
        app.maintenance_pass().await;
    }
    assert_eq!(harness.observed(|o| o.challenge_keys.len()) - before, 1, "one attempt, then a wait");
    assert!(app.config.get().renew_for_device_ca.is_some());
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a09_revocation_at_upgrade_stops_and_is_shown() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, session) = connected(&harness).await;
    harness.script(|s| s.revoked = true);
    drop(session);
    wait_for("registration removed", || app.connection() == Connection::RegistrationRemoved).await;
    let connects = harness.observed(|o| o.connect_client_cert.len());
    tokio::time::sleep(Duration::from_millis(1500)).await;
    assert_eq!(harness.observed(|o| o.connect_client_cert.len()), connects, "no silent retry loop after removal");
    assert_eq!(app.config.get().state, RegistrationState::Removed);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a47_a_malformed_frame_ends_the_session_with_no_effect() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, session) = connected(&harness).await;
    let _ = session.to_device.send(Message::text("{ not json"));
    let again = harness.next_session().await;
    assert_ne!(again.session_id, session.session_id);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn admission_rejects_what_it_should_before_anything_runs() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let marker = std::env::temp_dir().join(format!("hc-admit-{}", uuid::Uuid::new_v4()));
    let touch = sh(&format!("touch {}", marker.display()));

    // Unknown method.
    assert_eq!(session.call_err("process.teleport", serde_json::json!({}), None).await.error.unwrap().code, codes::UNKNOWN_METHOD);
    // Malformed parameters.
    assert_eq!(session.call_err("process.start", serde_json::json!({"nope": 1}), None).await.error.unwrap().code, codes::INVALID_PARAMS);
    // Another session's call.
    let id = uuid::Uuid::new_v4().to_string();
    session.send(&Frame::Call(wire::CallFrame { protocol: wire::REVISION, session_id: "other".into(), call_id: id.clone(), run_id: None, origin: None, method: "process.start".into(), expires_at: harness_companion::registration::format_time(now() + 30), timeout_ms: 15000, params: touch.clone() }));
    assert_eq!(session.result_of(&id).await.error.unwrap().code, codes::INVALID_PARAMS);
    // Expired: past its deadline by more than the five-minute clock tolerance.
    let id = uuid::Uuid::new_v4().to_string();
    session.send(&Frame::Call(wire::CallFrame { protocol: wire::REVISION, session_id: session.session_id.clone(), call_id: id.clone(), run_id: None, origin: None, method: "process.start".into(), expires_at: harness_companion::registration::format_time(now() - 301), timeout_ms: 15000, params: touch.clone() }));
    let expired = session.result_of(&id).await.error.unwrap();
    assert_eq!(expired.code, codes::REQUEST_EXPIRED);
    assert!(expired.message.contains("seconds ago"), "{}", expired.message);
    // A deadline wildly past its timeout means the clocks disagree.
    let id = uuid::Uuid::new_v4().to_string();
    session.send(&Frame::Call(wire::CallFrame { protocol: wire::REVISION, session_id: session.session_id.clone(), call_id: id.clone(), run_id: None, origin: None, method: "process.start".into(), expires_at: harness_companion::registration::format_time(now() + 86_400), timeout_ms: 15000, params: touch.clone() }));
    let refused = session.result_of(&id).await.error.unwrap();
    assert_eq!(refused.code, codes::REQUEST_EXPIRED);
    assert!(refused.message.contains("clock"));
    // Timeout out of range.
    let id = uuid::Uuid::new_v4().to_string();
    session.call_full(&id, "process.start", touch, None, wire::RPC_TIMEOUT_MAX_MS + 1);
    assert_eq!(session.result_of(&id).await.error.unwrap().code, codes::INVALID_PARAMS);
    assert!(!marker.exists(), "no effect from any refused call");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a35_a36_duplicates_run_once_and_conflicts_are_explicit() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let counter = std::env::temp_dir().join(format!("hc-dup-{}", uuid::Uuid::new_v4()));
    let params = sh(&format!("echo x >> {}", counter.display()));
    let id = uuid::Uuid::new_v4().to_string();
    session.call_with_id(&id, "process.start", params.clone(), Some("run-1"));
    let first = session.result_of(&id).await;
    assert_eq!(first.status, "ok");
    let job = first.result.as_ref().unwrap()["job_id"].as_str().unwrap().to_string();
    job_finished(&mut session, &job).await;

    // The same request returns the same recorded result, and the process did not run again.
    session.call_with_id(&id, "process.start", params.clone(), Some("run-1"));
    let again = session.result_of(&id).await;
    assert_eq!(again.result, first.result);
    assert_eq!(std::fs::read_to_string(&counter).unwrap().lines().count(), 1);

    // The same ID with a changed request.
    session.call_with_id(&id, "process.start", sh("true"), Some("run-1"));
    assert_eq!(session.result_of(&id).await.error.unwrap().code, codes::DUPLICATE_ID_CONFLICT);
    session.call_with_id(&id, "process.start", params, Some("run-2"));
    assert_eq!(session.result_of(&id).await.error.unwrap().code, codes::DUPLICATE_ID_CONFLICT);

    // Reconciliation by inspection.
    let inspected = session.call_ok("call.inspect", serde_json::json!({ "call_id": id }), None).await;
    assert_eq!(inspected["state"], "completed");
    assert_eq!(inspected["job_id"], job.as_str());
    let unknown = session.call_ok("call.inspect", serde_json::json!({ "call_id": uuid::Uuid::new_v4().to_string() }), None).await;
    assert_eq!(unknown["state"], "not_found");
    assert_eq!(unknown["error"]["code"], codes::RESULT_EXPIRED);
    let _ = std::fs::remove_file(&counter);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a33_a34_processes_report_output_by_offset_and_correct_diagnostics() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    assert!(session.hello.shells.iter().any(|s| s.name == "sh"), "shells are discovered");

    // Output on both streams with a real exit code.
    let result = session.call_ok("process.start", sh("printf out; printf err >&2; exit 7"), None).await;
    let finished = job_finished(&mut session, result["job_id"].as_str().unwrap()).await;
    assert_eq!(finished["state"], "exited");
    assert_eq!(finished["exit_code"], 7);
    assert_eq!(b64(&finished["stdout"]["data_b64"]), b"out");
    assert_eq!(b64(&finished["stderr"]["data_b64"]), b"err");
    assert_eq!(finished["stdout"]["next_offset"], 3);

    // Missing executable and working directory get their own codes, and nothing substitutes.
    let missing = session.call_err("process.start", serde_json::json!({"executable": "/no/such/program", "args": [], "runtime_timeout_ms": 1000, "output_limit_bytes": 1000}), None).await;
    assert_eq!(missing.error.unwrap().code, codes::EXECUTABLE_MISSING);
    let missing = session.call_err("process.start", serde_json::json!({"executable": "no-such-program-anywhere", "args": [], "runtime_timeout_ms": 1000, "output_limit_bytes": 1000}), None).await;
    assert_eq!(missing.error.unwrap().code, codes::EXECUTABLE_MISSING);
    let bad_cwd = session.call_err("process.start", serde_json::json!({"executable": "/bin/sh", "args": [], "cwd": "/no/such/dir", "runtime_timeout_ms": 1000, "output_limit_bytes": 1000}), None).await;
    assert_eq!(bad_cwd.error.unwrap().code, codes::CWD_INVALID);

    // A child writing far past the cap keeps running to its end, and truncation is explicit.
    let params = serde_json::json!({ "executable": "/bin/sh", "args": ["-c", "head -c 2000000 /dev/zero; echo done"], "runtime_timeout_ms": 60_000, "output_limit_bytes": 65536 });
    let result = session.call_ok("process.start", params, None).await;
    let finished = job_finished(&mut session, result["job_id"].as_str().unwrap()).await;
    assert_eq!(finished["state"], "exited");
    assert_eq!(finished["exit_code"], 0);
    assert_eq!(finished["stdout"]["truncated"], true);
    let earliest = finished["stdout"]["earliest_offset"].as_i64().unwrap();
    assert!(earliest > 1_900_000, "only the newest bytes are retained: {earliest}");
    let tail = session.call_ok("process.inspect", serde_json::json!({ "job_id": result["job_id"], "stdout_offset": 2_000_000 }), None).await;
    assert_eq!(b64(&tail["stdout"]["data_b64"]), b"done\n", "retained bytes by absolute offset");
    assert_eq!(tail["stdout"]["next_offset"], 2_000_005);

    // Bounds are enforced, never silently raised.
    let too_big = session.call_err("process.inspect", serde_json::json!({ "job_id": result["job_id"], "max_bytes": wire::PROCESS_CHUNK_BYTES + 1 }), None).await;
    assert_eq!(too_big.error.unwrap().code, codes::INVALID_PARAMS);
    let too_long = session.call_err("process.start", serde_json::json!({"executable": "/bin/sh", "args": [], "runtime_timeout_ms": wire::JOB_RUNTIME_MAX_MS + 1, "output_limit_bytes": 1000}), None).await;
    assert_eq!(too_long.error.unwrap().code, codes::INVALID_PARAMS);
    let huge = "x".repeat(wire::PROCESS_SPAWN_ARGS_BYTES as usize);
    let too_large = session.call_err("process.start", serde_json::json!({"executable": "/bin/sh", "args": [huge], "runtime_timeout_ms": 1000, "output_limit_bytes": 1000}), None).await;
    assert_eq!(too_large.error.unwrap().code, codes::REQUEST_TOO_LARGE);
    app.begin_exit();
}

#[cfg(unix)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn jobs_take_input_time_out_cancel_their_tree_and_respect_the_limit() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;

    // stdin and EOF.
    let result = session.call_ok("process.start", sh("cat"), None).await;
    let job = result["job_id"].as_str().unwrap().to_string();
    use base64::Engine;
    let data = base64::engine::general_purpose::STANDARD.encode(b"piped\n");
    session.call_ok("process.stdin", serde_json::json!({ "job_id": job, "data_b64": data, "eof": true }), None).await;
    let finished = job_finished(&mut session, &job).await;
    assert_eq!(b64(&finished["stdout"]["data_b64"]), b"piped\n");

    // Runtime limit: reported as timed_out, not as a generic failure.
    let params = serde_json::json!({ "executable": "/bin/sh", "args": ["-c", "sleep 60"], "runtime_timeout_ms": 200, "output_limit_bytes": 1000 });
    let result = session.call_ok("process.start", params, None).await;
    let finished = job_finished(&mut session, result["job_id"].as_str().unwrap()).await;
    assert_eq!(finished["state"], "timed_out");

    // Cancel takes the whole group, including a grandchild ignoring nothing in particular.
    let pidfile = std::env::temp_dir().join(format!("hc-grand-{}", uuid::Uuid::new_v4()));
    let script = format!("sleep 300 & echo $! > {}; wait", pidfile.display());
    let result = session.call_ok("process.start", sh(&script), None).await;
    let job = result["job_id"].as_str().unwrap().to_string();
    wait_for("the grandchild's PID", || std::fs::read_to_string(&pidfile).is_ok_and(|t| t.ends_with('\n'))).await;
    let grandchild: i32 = std::fs::read_to_string(&pidfile).unwrap().trim().parse().unwrap();
    session.call_ok("process.cancel", serde_json::json!({ "job_id": job }), None).await;
    let finished = job_finished(&mut session, &job).await;
    assert_eq!(finished["state"], "cancelled");
    assert!(finished["signal"].is_i64() || finished["exit_code"].is_i64());
    // SAFETY: signal 0 only checks existence.
    wait_for("the grandchild to end", || unsafe { libc::kill(grandchild, 0) } != 0).await;
    let _ = std::fs::remove_file(&pidfile);

    // Four at once, and a fifth is refused.
    let mut running = Vec::new();
    for _ in 0..wire::MANAGED_JOBS {
        let result = session.call_ok("process.start", sh("sleep 300"), None).await;
        running.push(result["job_id"].as_str().unwrap().to_string());
    }
    let over = session.call_err("process.start", sh("true"), None).await;
    let over = over.error.unwrap();
    assert_eq!(over.code, codes::JOB_LIMIT);
    assert!(over.retryable);
    for job in &running {
        session.call_ok("process.cancel", serde_json::json!({ "job_id": job }), None).await;
    }
    assert_eq!(session.call_err("process.inspect", serde_json::json!({ "job_id": "nope" }), None).await.error.unwrap().code, codes::JOB_UNKNOWN);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_terminal_job_echoes_resizes_and_ends() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let params = serde_json::json!({ "executable": "/bin/sh", "args": ["-c", "stty size; read line; echo got-$line; exit 3"], "runtime_timeout_ms": 30_000, "output_limit_bytes": 65536, "pty_rows": 30, "pty_columns": 90 });
    let result = session.call_ok("process.start", params, None).await;
    let job = result["job_id"].as_str().unwrap().to_string();
    let until = Instant::now() + Duration::from_secs(10);
    loop {
        let inspect = session.call_ok("process.inspect", serde_json::json!({ "job_id": job }), None).await;
        if String::from_utf8_lossy(&b64(&inspect["stdout"]["data_b64"])).contains("30 90") {
            break;
        }
        assert!(Instant::now() < until, "stty did not report the size");
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    session.call_ok("process.resize", serde_json::json!({ "job_id": job, "rows": 40, "columns": 100 }), None).await;
    use base64::Engine;
    let data = base64::engine::general_purpose::STANDARD.encode(b"hello\n");
    session.call_ok("process.stdin", serde_json::json!({ "job_id": job, "data_b64": data }), None).await;
    let finished = job_finished(&mut session, &job).await;
    assert_eq!(finished["state"], "exited");
    assert_eq!(finished["exit_code"], 3);
    assert!(String::from_utf8_lossy(&b64(&finished["stdout"]["data_b64"])).contains("got-hello"));
    // Resize on a pipe job is refused.
    let result = session.call_ok("process.start", sh("sleep 5"), None).await;
    let refused = session.call_err("process.resize", serde_json::json!({ "job_id": result["job_id"], "rows": 40, "columns": 100 }), None).await;
    assert_eq!(refused.error.unwrap().code, codes::INVALID_PARAMS);
    session.call_ok("process.cancel", serde_json::json!({ "job_id": result["job_id"] }), None).await;
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn device_files_round_trip_through_the_wire() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, mut session) = connected(&harness).await;
    let path = bed.root.join("note.txt").display().to_string();
    use base64::Engine;
    let data = base64::engine::general_purpose::STANDARD.encode(b"line one\nline two\n");
    let written = session.call_ok("file.write", serde_json::json!({ "path": path, "data_b64": data }), None).await;
    let digest = written["sha256"].as_str().unwrap().to_string();
    let read = session.call_ok("file.read", serde_json::json!({ "path": path, "offset": 5, "max_bytes": 3 }), None).await;
    assert_eq!(b64(&read["data_b64"]), b"one");
    assert_eq!(read["sha256"], digest.as_str());
    let found = session.call_ok("file.search", serde_json::json!({ "path": bed.root.display().to_string(), "pattern": "line two", "glob": "*.txt" }), None).await;
    assert_eq!(found["matches"][0]["line"], 2);
    let stale = session.call_err("file.write", serde_json::json!({ "path": path, "data_b64": data, "expected_sha256": "0".repeat(64) }), None).await;
    assert_eq!(stale.error.unwrap().code, codes::FILE_CHANGED);
    assert_eq!(session.call_err("file.stat", serde_json::json!({ "path": bed.root.join("absent").display().to_string() }), None).await.error.unwrap().code, codes::PATH_NOT_FOUND);
    assert_eq!(session.call_err("file.read", serde_json::json!({ "path": "relative/path" }), None).await.error.unwrap().code, codes::PATH_INVALID);
    app.begin_exit();
}

fn transfer_id() -> (String, [u8; 16]) {
    let id = uuid::Uuid::new_v4();
    (id.to_string(), *id.as_bytes())
}

/// Reads one range the way Harness does: a call, one framed chunk, an acknowledgment, then the result.
async fn read_range(session: &mut Session, artifact: &str, offset: u64, length: u64) -> (Vec<u8>, serde_json::Value) {
    let (text, id) = transfer_id();
    let call = session.call("artifact.read", serde_json::json!({ "artifact_id": artifact, "offset": offset, "length": length, "transfer_id": text }), None);
    let mut payload = Vec::new();
    loop {
        match session.next_message().await {
            Message::Binary(bytes) => {
                let (header, body) = ArtifactChunkHeader::parse(&bytes).unwrap();
                assert_eq!(header.transfer_id, id);
                assert_eq!(header.offset, offset);
                assert!(i64::from(header.length) <= wire::ARTIFACT_CHUNK_BYTES);
                payload.extend_from_slice(body);
                let next = (header.offset + u64::from(header.length)) as i64;
                session.send(&Frame::ArtifactAck(wire::ArtifactAckFrame { transfer_id: text.clone(), next_offset: next }));
            }
            Message::Text(message) => {
                if let Ok(Frame::Result(result)) = serde_json::from_str::<Frame>(message.as_str())
                    && result.call_id == call
                {
                    assert_eq!(result.status, "ok", "{:?}", result.error);
                    return (payload, result.result.unwrap());
                }
            }
            _ => {}
        }
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn captures_map_coordinates_and_artifacts_transfer_with_acknowledgment() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    fake.0.lock().unwrap().origin = (-100, -50);

    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    let owner = acquired["desktop_session_id"].as_str().unwrap().to_string();
    // Fit to half size: screenshot pixels, not OS units.
    let frame = session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": owner, "max_width": 32 }), Some("run-1")).await;
    assert_eq!((frame["width"].as_i64(), frame["height"].as_i64()), (Some(32), Some(16)));
    assert_eq!(frame["mime_type"], "image/png");

    // The artifact's bytes come back exactly, in ranges, with the whole file's digest.
    let artifact = frame["artifact_id"].as_str().unwrap().to_string();
    let total = frame["size"].as_u64().unwrap();
    let (first, meta) = read_range(&mut session, &artifact, 0, 20).await;
    assert_eq!(first.len(), 20);
    assert_eq!(meta["total"].as_u64(), Some(total));
    assert_eq!(&first[..4], b"\x89PNG");
    let (rest, _) = read_range(&mut session, &artifact, 20, total).await;
    let whole = [first, rest].concat();
    assert_eq!(harness_companion_trust::sha256_hex(&whole), frame["sha256"].as_str().unwrap());
    // Over one chunk is refused before any allocation or send.
    let (text, _) = transfer_id();
    let over = session.call_err("artifact.read", serde_json::json!({ "artifact_id": artifact, "offset": 0, "length": wire::ARTIFACT_CHUNK_BYTES + 1, "transfer_id": text }), None).await;
    assert_eq!(over.error.unwrap().code, codes::INVALID_PARAMS);

    // A click in screenshot coordinates lands at the right OS position, center of the pixel.
    let batch = serde_json::json!({ "desktop_session_id": owner, "frame_id": frame["frame_id"], "actions": [
        { "op": "click", "x": 10, "y": 5, "button": "left", "count": 2 },
        { "op": "text", "text": "CTRL+A" },
        { "op": "key_chord", "keys": ["CTRL", "A"] },
        { "op": "scroll", "dy": 3, "unit": "wheel_ticks" }
    ]});
    let done = session.call_ok("desktop.perform", batch, Some("run-1")).await;
    assert_eq!(done["completed"], 4);
    let events = fake.0.lock().unwrap().events.clone();
    assert_eq!(events[0], InputEvent::Move(-100 + 21, -50 + 11));
    assert_eq!(events[1], InputEvent::Button(Button::Left, true));
    assert_eq!(events[2], InputEvent::Button(Button::Left, false));
    assert_eq!(events[3], InputEvent::Button(Button::Left, true));
    assert_eq!(events[5], InputEvent::Type("CTRL+A".into()), "a literal string stays text");
    assert_eq!(events[6], InputEvent::Key("CTRL".into(), true));
    assert_eq!(events[7], InputEvent::Key("A".into(), true));
    assert_eq!(events[8], InputEvent::Key("A".into(), false));
    assert_eq!(events[9], InputEvent::Key("CTRL".into(), false));
    assert_eq!(events[10], InputEvent::Scroll(0, 3));

    // Paste is its own path, and its note reaches the result.
    let pasted = session.call_ok("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "actions": [{ "op": "text", "text": "x", "method": "paste" }] }), Some("run-1")).await;
    assert_eq!(pasted["notes"][0], "The clipboard could not be restored.");
    app.begin_exit();
}

/// An action of several events can fail between them: the model must look before it repeats it.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_first_action_that_failed_part_way_says_it_may_have_had_an_effect() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    let mut attempt = async |events: usize, action: serde_json::Value| {
        {
            let mut desktop = fake.0.lock().unwrap();
            desktop.events.clear();
            desktop.fail_input_after = Some(events);
        }
        let error = session.call_err("desktop.perform", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"], "actions": [action] }), Some("run-1")).await.error.unwrap();
        assert_eq!(error.code, codes::INPUT_FAILED);
        error.may_have_executed
    };
    let chord = serde_json::json!({ "op": "key_chord", "keys": ["CTRL", "A"] });
    assert!(!attempt(0, chord.clone()).await, "its first key never went down");
    assert!(attempt(2, chord).await, "CTRL+A was pressed");
    assert!(attempt(0, serde_json::json!({ "op": "text", "text": "ab", "method": "type" })).await, "some of the text may be typed");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a29_geometry_changes_stop_the_batch_with_partial_progress() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    let owner = acquired["desktop_session_id"].as_str().unwrap().to_string();
    let frame = session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;

    // Stale before the batch: nothing runs.
    fake.0.lock().unwrap().generation = 1;
    let refused = session.call_err("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "frame_id": frame["frame_id"], "actions": [{ "op": "move", "x": 1, "y": 1 }] }), Some("run-1")).await;
    let error = refused.error.unwrap();
    assert_eq!(error.code, codes::DISPLAY_CHANGED);
    assert!(!error.may_have_executed);
    assert!(fake.0.lock().unwrap().events.is_empty());

    // Changes between two actions: the first stands, the rest stop, progress is reported.
    let frame = session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
    let flipper = fake.clone();
    let batch = serde_json::json!({ "desktop_session_id": owner, "frame_id": frame["frame_id"], "actions": [
        { "op": "move", "x": 1, "y": 1 },
        { "op": "wait", "duration_ms": 400 },
        { "op": "move", "x": 2, "y": 2 },
        { "op": "move", "x": 3, "y": 3 }
    ]});
    let call = session.call("desktop.perform", batch, Some("run-1"));
    tokio::time::sleep(Duration::from_millis(150)).await;
    flipper.0.lock().unwrap().generation = 2;
    let result = session.result_of(&call).await;
    assert_eq!(result.status, "error");
    let error = result.error.unwrap();
    assert_eq!(error.code, codes::DISPLAY_CHANGED);
    assert!(error.may_have_executed);
    let progress = result.result.unwrap();
    assert_eq!(progress["completed"], 2);
    assert_eq!(progress["failed_index"], 2);
    assert_eq!(fake.0.lock().unwrap().events.len(), 1, "no action used the stale mapping");

    // Out of range is refused, never clamped.
    let frame = session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
    let refused = session.call_err("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "frame_id": frame["frame_id"], "actions": [{ "op": "move", "x": 64, "y": 0 }] }), Some("run-1")).await;
    assert_eq!(refused.error.unwrap().code, codes::COORDINATES_INVALID);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a27_ownership_spans_reasoning_and_excludes_others_immediately() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    let owner = acquired["desktop_session_id"].as_str().unwrap().to_string();

    // A second run: immediately busy, naming the holder, retryable.
    let busy = session.call_err("desktop.acquire", serde_json::Value::Null, Some("run-2")).await.error.unwrap();
    assert_eq!(busy.code, codes::DESKTOP_BUSY);
    assert!(busy.retryable);
    assert!(busy.message.contains("Fix the build"));
    // Another run cannot use, keep alive or release this ownership.
    let wrong = session.call_err("desktop.capture", serde_json::json!({ "desktop_session_id": owner }), Some("run-2")).await.error.unwrap();
    assert_eq!(wrong.code, codes::DESKTOP_SESSION_INVALID);
    let wrong = session.call_err("desktop.keepalive", serde_json::json!({ "desktop_session_id": owner }), Some("run-2")).await.error.unwrap();
    assert_eq!(wrong.code, codes::DESKTOP_SESSION_INVALID);
    let wrong = session.call_err("desktop.release", serde_json::json!({ "desktop_session_id": owner }), Some("run-2")).await.error.unwrap();
    assert_eq!(wrong.code, codes::DESKTOP_SESSION_INVALID);
    session.call_ok("desktop.keepalive", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;

    // Recording stops before anyone else can own the desktop; its artifact stays readable.
    let recording = session.call_ok("recording.start", serde_json::json!({ "desktop_session_id": owner, "seconds": 5, "fps": 5, "byte_cap": 1_000_000 }), Some("run-1")).await;
    let recording_id = recording["recording_id"].as_str().unwrap().to_string();
    let busy = session.call_err("recording.start", serde_json::json!({ "desktop_session_id": owner, "seconds": 5, "fps": 5, "byte_cap": 1_000_000 }), Some("run-1")).await.error.unwrap();
    assert_eq!(busy.code, codes::RECORDING_BUSY);
    let inspected = session.call_ok("recording.inspect", serde_json::json!({ "recording_id": recording_id }), None).await;
    assert_eq!(inspected["state"], "recording");
    let frame = session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
    session.call_ok("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "actions": [{ "op": "key_down", "keys": ["SHIFT"] }] }), Some("run-1")).await;
    session.call_ok("desktop.release", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
    // Asking again is not an error: Stop Agent ends ownership before the run's own release arrives.
    session.call_ok("desktop.release", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
    assert!(fake.0.lock().unwrap().recording_stopped);
    assert!(fake.0.lock().unwrap().events.contains(&InputEvent::Key("SHIFT".into(), false)), "held input released");
    let finished = session.call_ok("recording.inspect", serde_json::json!({ "recording_id": recording_id }), None).await;
    assert_eq!(finished["state"], "complete");
    let artifact = finished["artifact_id"].as_str().unwrap().to_string();
    let (bytes, _) = read_range(&mut session, &artifact, 0, 64).await;
    assert_eq!(bytes, b"matroska-bytes");

    // The old ownership and its frames are gone; a new owner must take a new screenshot.
    let stale = session.call_err("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "frame_id": frame["frame_id"], "actions": [{ "op": "move", "x": 1, "y": 1 }] }), Some("run-1")).await.error.unwrap();
    assert_eq!(stale.code, codes::DESKTOP_SESSION_INVALID);
    let next = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-2")).await;
    let refused = session.call_err("desktop.perform", serde_json::json!({ "desktop_session_id": next["desktop_session_id"], "frame_id": frame["frame_id"], "actions": [{ "op": "move", "x": 1, "y": 1 }] }), Some("run-2")).await.error.unwrap();
    assert_eq!(refused.code, codes::FRAME_UNKNOWN, "frames belong to their ownership");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a31_cancel_stops_a_batch_and_releases_tracked_input() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    let owner = acquired["desktop_session_id"].as_str().unwrap().to_string();
    let batch = serde_json::json!({ "desktop_session_id": owner, "actions": [{ "op": "hold", "keys": ["SHIFT"], "duration_ms": 5000 }, { "op": "wait", "duration_ms": 10 }] });
    let call = session.call("desktop.perform", batch, Some("run-1"));
    wait_for("the key to go down", || fake.0.lock().unwrap().events.contains(&InputEvent::Key("SHIFT".into(), true))).await;
    let started = Instant::now();
    session.send(&Frame::Cancel(wire::CancelFrame { call_id: call.clone() }));
    let result = session.result_of(&call).await;
    assert_eq!(result.status, "cancelled");
    assert!(started.elapsed() < Duration::from_secs(2), "the hold did not run its course");
    assert_eq!(result.result.unwrap()["completed"], 0);
    assert_eq!(fake.0.lock().unwrap().events.last(), Some(&InputEvent::Key("SHIFT".into(), false)), "released on cancel");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn the_hold_limit_releases_input_on_its_own_and_reports_it() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    let owner = acquired["desktop_session_id"].as_str().unwrap().to_string();
    session.call_ok("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "actions": [{ "op": "pointer_down", "button": "left" }] }), Some("run-1")).await;
    let started = Instant::now();
    let until = started + Duration::from_secs(wire::HOLD_MS_MAX as u64 / 1000 + 5);
    while !fake.0.lock().unwrap().events.contains(&InputEvent::Button(Button::Left, false)) {
        assert!(Instant::now() < until, "the button was never released");
        session.call_ok("desktop.keepalive", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
        tokio::time::sleep(Duration::from_millis(200)).await;
    }
    let held = started.elapsed();
    assert!(held >= Duration::from_millis(wire::HOLD_MS_MAX as u64 - 1000), "released after the limit, not early: {held:?}");
    let report = session.call_ok("desktop.perform", serde_json::json!({ "desktop_session_id": owner, "actions": [{ "op": "wait", "duration_ms": 1 }] }), Some("run-1")).await;
    assert!(report["notes"][0].as_str().unwrap().contains("released automatically"));
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a12_a_lost_connection_cancels_owned_work_and_a_new_session_reconciles() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    let result = session.call_ok("process.start", sh("echo partial; sleep 300"), None).await;
    let job = result["job_id"].as_str().unwrap().to_string();
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    session.call_ok("desktop.perform", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"], "actions": [{ "op": "key_down", "keys": ["CTRL"] }] }), Some("run-1")).await;
    tokio::time::sleep(Duration::from_millis(100)).await;

    drop(session);
    let mut next = harness.next_session().await;
    let finished = job_finished(&mut next, &job).await;
    assert_eq!(finished["state"], "cancelled", "disconnect cancels managed jobs");
    assert!(String::from_utf8_lossy(&b64(&finished["stdout"]["data_b64"])).contains("partial"), "partial output survives by offset");
    assert!(fake.0.lock().unwrap().events.contains(&InputEvent::Key("CTRL".into(), false)), "held input released");
    // Ownership ended with the connection; anyone can take it now.
    next.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-9")).await;
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a78_activity_names_the_work_in_progress_after_its_call_has_returned() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let summaries = |app: &harness_companion::app::App| app.activity_snapshot().current.iter().map(|event| event.summary.clone()).collect::<Vec<_>>();
    assert!(summaries(&app).is_empty());

    let result = session.call_ok("process.start", sh("sleep 300"), None).await;
    let job = result["job_id"].as_str().unwrap().to_string();
    let running = summaries(&app);
    assert_eq!(running.len(), 1, "{running:?}");
    assert!(running[0].contains("sleep 300"), "{running:?}");

    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    assert!(summaries(&app).iter().any(|summary| summary == "Controlling the desktop"), "{:?}", summaries(&app));
    let recording = session.call_ok("recording.start", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"], "seconds": 30, "fps": 5, "byte_cap": 1_048_576 }), Some("run-1")).await;
    assert!(summaries(&app).iter().any(|summary| summary == "Recording the screen"), "{:?}", summaries(&app));
    session.call_ok("recording.stop", serde_json::json!({ "recording_id": recording["recording_id"] }), Some("run-1")).await;
    assert!(!summaries(&app).iter().any(|summary| summary == "Recording the screen"));
    session.call_ok("desktop.release", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"] }), Some("run-1")).await;
    assert!(!summaries(&app).iter().any(|summary| summary == "Controlling the desktop"));

    session.call_ok("process.cancel", serde_json::json!({ "job_id": job }), None).await;
    job_finished(&mut session, &job).await;
    wait_for("the job to leave Activity", || summaries(&app).is_empty()).await;
    let recent = app.activity_snapshot().recent;
    let finished = recent.iter().find(|event| event.summary.contains("sleep 300")).expect("the job's line");
    assert_eq!(finished.status, "cancelled");
    app.begin_exit();
}

#[cfg(unix)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a77_a_stop_the_disk_refused_is_said_plainly_and_saved_when_it_can_be() {
    use std::os::unix::fs::PermissionsExt;
    let harness = FakeHarness::start().await;
    let (bed, fake, app, session) = connected(&harness).await;
    let directory = bed.paths.data.clone();
    let writable = std::fs::metadata(&directory).unwrap().permissions();
    std::fs::set_permissions(&directory, std::fs::Permissions::from_mode(0o500)).unwrap();

    app.stop_agent();
    assert_eq!(app.tray_state(), harness_companion_ui::TrayState::Stopped, "stopped now, whatever the disk says");
    let recent = app.activity_snapshot().recent;
    let line = recent.last().unwrap();
    assert_eq!(line.status, "error");
    assert!(line.summary.contains("restart would resume"), "{}", line.summary);
    assert!(app.last_error().is_some());

    std::fs::set_permissions(&directory, writable).unwrap();
    wait_for("the state to be saved", || std::fs::read_to_string(bed.paths.config()).is_ok_and(|text| text.contains("\"agent_stopped\": true"))).await;
    app.begin_exit();
    wait_for("exit", || app.exit_finished()).await;
    drop(session);

    let app = bed.app(harness.trust(), &fake);
    app.start();
    let session = harness.next_session().await;
    assert!(session.hello.agent_stopped, "a restart does not hand control back");
    app.begin_exit();
}

/// A connection clears the errors that came before it, but not one another operation records while it is being made:
/// that one is still the latest.
#[cfg(unix)]
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a77_a_stop_the_disk_refused_during_a_handshake_stays_the_last_error() {
    use std::os::unix::fs::PermissionsExt;
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, session) = connected(&harness).await;
    let gate = std::sync::Arc::new(tokio::sync::Notify::new());
    harness.script(|s| s.hold_welcome = Some(gate.clone()));
    let hellos = harness.observed(|o| o.seen_serials.len());
    drop(session);
    wait_for("the next hello", || harness.observed(|o| o.seen_serials.len()) > hellos).await;
    assert_ne!(app.connection(), Connection::Connected);

    let directory = bed.paths.data.clone();
    let writable = std::fs::metadata(&directory).unwrap().permissions();
    std::fs::set_permissions(&directory, std::fs::Permissions::from_mode(0o500)).unwrap();
    app.stop_agent();
    let refused = app.last_error().expect("the refused save is the last error");
    std::fs::set_permissions(&directory, writable).unwrap();

    gate.notify_one();
    let _session = harness.next_session().await;
    wait_for("Connected", || app.connection() == Connection::Connected).await;
    assert_eq!(app.last_error(), Some(refused), "the connection cleared an error recorded while it was being made");
    app.begin_exit();
}

/// A run's end sends a release under a short deadline, and a cancel can overtake it on the device. Seen for real on Wayland: the
/// release came back cancelled, and the next conversation found the desktop held until the lease ran out.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a27_a_cancel_cannot_lose_a_release() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    for attempt in 0..100 {
        let run = format!("run-{attempt}");
        let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some(&run)).await;
        let id = acquired["desktop_session_id"].as_str().unwrap().to_string();
        let call = uuid::Uuid::new_v4().to_string();
        session.call_full(&call, "desktop.release", serde_json::json!({ "desktop_session_id": id }), Some(&run), wire::RPC_TIMEOUT_DEFAULT_MS);
        session.send(&Frame::Cancel(wire::CancelFrame { call_id: call.clone() }));
        session.result_of(&call).await;
        let again = session.call_ok("desktop.acquire", serde_json::Value::Null, Some(&format!("next-{attempt}"))).await;
        let held = again["desktop_session_id"].as_str().unwrap().to_string();
        session.call_ok("desktop.release", serde_json::json!({ "desktop_session_id": held }), Some(&format!("next-{attempt}"))).await;
    }
    app.begin_exit();
}

/// The save a Stop retries runs every two seconds, and it decides from the stopped flag, which Resume clears only after its own save:
/// a retry landing inside that save wrote the stop back, so the next launch was Stopped with no one having asked. Seen for real on a
/// loaded machine: e2e/logs/hostnames.log's device, after tray_stop's Resume.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a77_a_retried_stop_cannot_undo_a_resume() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, session) = connected(&harness).await;
    let done = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
    let retries = {
        let (app, done) = (app.clone(), done.clone());
        std::thread::spawn(move || {
            while !done.load(std::sync::atomic::Ordering::SeqCst) {
                app.retry_saving_stop();
            }
        })
    };
    let mut undone = 0;
    for _ in 0..200 {
        app.stop_agent();
        app.resume_agent();
        // Long enough for a retry already past its check to have written.
        std::thread::sleep(std::time::Duration::from_millis(10));
        let saved = std::fs::read_to_string(bed.paths.config()).unwrap();
        if saved.contains("\"agent_stopped\": true") {
            undone += 1;
        }
    }
    done.store(true, std::sync::atomic::Ordering::SeqCst);
    retries.join().unwrap();
    assert_eq!(undone, 0, "a resume was written back to stopped {undone} times in 200");
    assert_eq!(app.tray_state(), harness_companion_ui::TrayState::Idle);
    app.begin_exit();
    wait_for("exit", || app.exit_finished()).await;
    drop(session);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn the_glow_shows_while_an_agent_uses_the_screen_and_follows_the_persons_switch() {
    let harness = FakeHarness::start().await;
    let (bed, fake, app, mut session) = connected(&harness).await;
    let shown = || fake.0.lock().unwrap().glow.last().cloned().unwrap_or_default();
    let times = || fake.0.lock().unwrap().glow.len();
    let act = |owner: &serde_json::Value| serde_json::json!({ "desktop_session_id": owner, "actions": [{ "op": "wait", "duration_ms": 1 }] });
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    let owner = &acquired["desktop_session_id"];
    assert_eq!(times(), 0, "holding the desktop is not using it");
    session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
    assert_eq!(shown(), ["0"]);
    // Another use shows it again, so it comes in front of what the last one opened.
    let before = times();
    session.call_ok("desktop.perform", act(owner), Some("run-1")).await;
    assert!(times() > before && shown() == ["0"]);

    app.set_glow(false);
    assert_eq!(shown(), [""; 0], "off at once");
    session.call_ok("desktop.perform", act(owner), Some("run-1")).await;
    assert_eq!(shown(), [""; 0]);
    assert!(app.settings_snapshot().glow_off && app.tray_detail().glow_off);
    assert!(std::fs::read_to_string(bed.paths.config()).unwrap().contains("\"glow_off\": true"));
    app.set_glow(true);
    assert_eq!(shown(), ["0"], "on at once, while the agent is at it");
    session.call_ok("desktop.release", serde_json::json!({ "desktop_session_id": owner }), Some("run-1")).await;
    assert_eq!(shown(), [""; 0], "the agent is done");

    // An action with no screenshot before it, a recording, and Stop Agent.
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-2")).await;
    session.call_ok("desktop.perform", act(&acquired["desktop_session_id"]), Some("run-2")).await;
    assert_eq!(shown(), ["0"]);
    session.call_ok("desktop.release", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"] }), Some("run-2")).await;
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-3")).await;
    session.call_ok("recording.start", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"], "seconds": 30, "fps": 5, "byte_cap": 1_048_576 }), Some("run-3")).await;
    wait_for("the glow of a recording", || shown() == ["0"]).await;
    app.stop_agent();
    wait_for("the glow to end with Stop Agent", || shown().is_empty()).await;
    app.begin_exit();
}

/// Only the person's switch turns direct control on, it is kept over a restart, and turning it off never waits for the disk.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn direct_control_starts_off_and_follows_the_persons_switch() {
    let harness = FakeHarness::start().await;
    let (bed, fake, app, mut session) = connected(&harness).await;
    assert_eq!(app.settings_snapshot().direct_control, None, "a desktop with its own permission has no switch");
    fake.0.lock().unwrap().direct_control = Some(false);
    let off = session.call_ok("desktop.describe", serde_json::Value::Null, None).await;
    assert_eq!((off["ready"].as_bool(), &off["buttons"], &off["scroll_units"], &off["text_methods"]), (Some(true), &serde_json::json!([]), &serde_json::json!([]), &serde_json::json!([])));

    app.set_direct_control(true);
    assert_eq!((app.settings_snapshot().direct_control, app.tray_detail().direct_control), (Some(true), true));
    let on = session.call_ok("desktop.describe", serde_json::Value::Null, None).await;
    assert_eq!(on["buttons"].as_array().map(Vec::len), Some(3));

    // The next start is on, on a desktop that itself starts off.
    fake.0.lock().unwrap().direct_control = Some(false);
    let next = bed.app(harness.trust(), &fake);
    assert_eq!(next.settings_snapshot().direct_control, Some(true));
    drop(next);

    // With a disk that refuses the change it is off all the same, and saved as soon as it can be.
    std::fs::remove_file(bed.paths.config()).unwrap();
    std::fs::create_dir(bed.paths.config()).unwrap();
    app.set_direct_control(false);
    assert_eq!(app.settings_snapshot().direct_control, Some(false));
    assert!(app.activity_snapshot().recent.iter().any(|event| event.summary.contains("could not be saved")));
    std::fs::remove_dir(bed.paths.config()).unwrap();
    wait_for("the switch to be saved", || std::fs::read_to_string(bed.paths.config()).is_ok_and(|saved| saved.contains("\"direct_control\": false"))).await;
    app.begin_exit();
    wait_for("exit", || app.exit_finished()).await;
}

/// Neither another account on the same Harness nor another Harness inherits the person's choice; a repair keeps it.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_new_registration_starts_with_direct_control_off() {
    let harness = FakeHarness::start().await;
    let bed = Bed::new();
    let store = ConfigStore::load(&bed.paths).unwrap();
    let first = harness.registration(now() + 3600);
    credentials::begin_enrollment(&store, &first, "file", now()).unwrap();
    assert!(!store.get().direct_control);
    let other_device = Registration { device_id: uuid::Uuid::new_v4().to_string(), ..first.clone() };
    let other_harness = Registration { instance_id: uuid::Uuid::new_v4().to_string(), ..first.clone() };
    for (registration, kept) in [(&first, true), (&other_device, false), (&other_harness, false)] {
        credentials::begin_enrollment(&store, &first, "file", now()).unwrap();
        store.update(|c| c.direct_control = true).unwrap();
        credentials::begin_enrollment(&store, registration, "file", now()).unwrap();
        assert_eq!(store.get().direct_control, kept, "{} {}", registration.instance_id, registration.device_id);
    }
    credentials::begin_enrollment(&store, &first, "file", now()).unwrap();
    store.update(|c| c.direct_control = true).unwrap();
    credentials::apply_repair(&store, &first).unwrap();
    assert!(store.get().direct_control, "a repair is the same device");

    // Imported in Settings, it turns off what already runs too.
    let fake = FakeDesktop::default();
    fake.0.lock().unwrap().direct_control = Some(false);
    let app = bed.app(harness.trust(), &fake);
    assert_eq!(app.settings_snapshot().direct_control, Some(true));
    let file = bed.paths.data.join("registration.json");
    std::fs::write(&file, serde_json::to_vec(&other_device).unwrap()).unwrap();
    app.import_registration(&file).unwrap();
    assert_eq!(app.settings_snapshot().direct_control, Some(false));
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a77_stop_agent_ends_work_refuses_new_work_survives_restart_and_only_resume_ends_it() {
    let harness = FakeHarness::start().await;
    let (bed, fake, app, mut session) = connected(&harness).await;
    let result = session.call_ok("process.start", sh("sleep 300"), None).await;
    let job = result["job_id"].as_str().unwrap().to_string();
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    session.call_ok("desktop.perform", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"], "actions": [{ "op": "key_down", "keys": ["SHIFT"] }] }), Some("run-1")).await;

    let started = Instant::now();
    app.stop_agent();
    let state = session.device_state(|s| s.agent_stopped.is_some()).await;
    assert_eq!(state.agent_stopped, Some(true));
    let stopped = session.call_err("process.start", sh("true"), None).await.error.unwrap();
    assert_eq!(stopped.code, codes::DEVICE_STOPPED_BY_USER);
    assert!(!stopped.retryable);
    assert_eq!(session.call_err("desktop.acquire", serde_json::Value::Null, Some("run-1")).await.error.unwrap().code, codes::DEVICE_STOPPED_BY_USER);
    assert_eq!(session.call_err("file.stat", serde_json::json!({ "path": "/" }), None).await.error.unwrap().code, codes::DEVICE_STOPPED_BY_USER);
    let finished = job_finished(&mut session, &job).await;
    assert_eq!(finished["state"], "cancelled");
    // On a thread of its own, so not always before the job.
    wait_for("held input released", || fake.0.lock().unwrap().events.contains(&InputEvent::Key("SHIFT".into(), false))).await;
    assert!(started.elapsed() < Duration::from_secs(5));
    assert_eq!(app.tray_state(), harness_companion_ui::TrayState::Stopped);
    assert!(app.connection() == Connection::Connected, "stays connected");

    // Restart keeps it stopped: hello says so, and new work stays refused.
    app.begin_exit();
    wait_for("exit", || app.exit_finished()).await;
    drop(session);
    let app = bed.app(harness.trust(), &fake);
    app.start();
    let mut session = harness.next_session().await;
    assert!(session.hello.agent_stopped);
    assert_eq!(session.call_err("process.start", sh("true"), None).await.error.unwrap().code, codes::DEVICE_STOPPED_BY_USER);

    app.resume_agent();
    assert_eq!(session.device_state(|s| s.agent_stopped.is_some()).await.agent_stopped, Some(false));
    session.call_ok("process.start", sh("true"), None).await;
    assert_ne!(app.tray_state(), harness_companion_ui::TrayState::Stopped);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a38_a41_exit_ends_stubborn_jobs_within_the_shared_deadline() {
    let harness = FakeHarness::start().await;
    let (_bed, fake, app, mut session) = connected(&harness).await;
    let mut jobs = Vec::new();
    for _ in 0..wire::MANAGED_JOBS {
        // Ignores the graceful signal, so only the forced phase can end it.
        let result = session.call_ok("process.start", sh("trap '' TERM; while :; do sleep 1; done"), None).await;
        jobs.push(result["job_id"].as_str().unwrap().to_string());
    }
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("run-1")).await;
    session.call_ok("recording.start", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"], "seconds": 5, "fps": 5, "byte_cap": 1_000_000 }), Some("run-1")).await;
    tokio::time::sleep(Duration::from_millis(200)).await;

    let started = Instant::now();
    app.begin_exit();
    wait_for("exit", || app.exit_finished()).await;
    let took = started.elapsed();
    assert!(took >= Duration::from_secs(wire::CANCEL_GRACE_SECONDS as u64 - 1), "the graceful phase was given: {took:?}");
    assert!(took <= Duration::from_secs(wire::SHUTDOWN_DEADLINE_SECONDS as u64 + 1), "the shared deadline held: {took:?}");
    assert!(fake.0.lock().unwrap().recording_stopped);
    assert!(app.gate.exiting.load(std::sync::atomic::Ordering::SeqCst));
    // The connection closes without waiting for any acknowledgment.
    let closed = tokio::time::timeout(Duration::from_secs(5), async { while session.from_device.recv().await.is_some() {} }).await;
    assert!(closed.is_ok(), "Exit closes the session");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a37_a_restart_marks_jobs_unknown_and_keeps_their_output() {
    let harness = FakeHarness::start().await;
    let bed = enrolled_bed(&harness).await;
    let fake = FakeDesktop::default();
    let app = bed.app(harness.trust(), &fake);
    app.start();
    let mut session = harness.next_session().await;
    let params = sh("echo kept");
    let result = session.call_ok("process.start", params, None).await;
    let finished_job = result["job_id"].as_str().unwrap().to_string();
    job_finished(&mut session, &finished_job).await;
    app.begin_exit();
    wait_for("exit", || app.exit_finished()).await;
    drop(session);

    // A record left running by a crash, for a recycled PID: reported unknown, and nothing is killed.
    let crashed = bed.paths.jobs().join("crashed-job");
    std::fs::create_dir_all(&crashed).unwrap();
    std::fs::write(crashed.join("stdout.0"), b"before the crash").unwrap();
    std::fs::write(crashed.join("job.json"), serde_json::json!({ "job_id": "crashed-job", "pid": std::process::id(), "pid_start": 1, "output_limit": 1000, "started_at": now() - 5, "state": "running", "exit_code": null, "signal": null, "reason": null, "finished_at": null }).to_string()).unwrap();

    let app = bed.app(harness.trust(), &fake);
    app.start();
    let mut session = harness.next_session().await;
    let inspect = session.call_ok("process.inspect", serde_json::json!({ "job_id": "crashed-job" }), None).await;
    assert_eq!(inspect["state"], "unknown");
    assert_eq!(b64(&inspect["stdout"]["data_b64"]), b"before the crash");
    let inspect = session.call_ok("process.inspect", serde_json::json!({ "job_id": finished_job }), None).await;
    assert_eq!(inspect["state"], "exited");
    assert_eq!(b64(&inspect["stdout"]["data_b64"]), b"kept\n");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn artifact_write_flows_to_disk_with_acks_and_digest_checks() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, mut session) = connected(&harness).await;
    let target = bed.root.join("pushed.bin");
    let body: Vec<u8> = (0..300_000u32).map(|i| (i % 251) as u8).collect();
    let (text, id) = transfer_id();
    session.call_ok("artifact.write_begin", serde_json::json!({ "transfer_id": text, "path": target.display().to_string(), "size": body.len(), "sha256": harness_companion_trust::sha256_hex(&body) }), None).await;
    let mut offset = 0u64;
    for chunk in body.chunks(wire::ARTIFACT_CHUNK_BYTES as usize) {
        let header = ArtifactChunkHeader { version: wire::REVISION as u8, transfer_id: id, offset, length: chunk.len() as u32 };
        let mut message = header.encode().to_vec();
        message.extend_from_slice(chunk);
        let _ = session.to_device.send(Message::binary(message));
        offset += chunk.len() as u64;
    }
    loop {
        if let Message::Text(message) = session.next_message().await
            && let Ok(Frame::ArtifactAck(ack)) = serde_json::from_str::<Frame>(message.as_str())
            && ack.next_offset as u64 == offset
        {
            break;
        }
    }
    assert!(!target.exists(), "nothing is visible before the end");
    let written = session.call_ok("artifact.write_end", serde_json::json!({ "transfer_id": text }), None).await;
    assert_eq!(written["sha256"], harness_companion_trust::sha256_hex(&body));
    assert_eq!(std::fs::read(&target).unwrap(), body);

    // Making an artifact from a device file, the other half of node_copy.
    let info = session.call_ok("artifact.from_path", serde_json::json!({ "path": target.display().to_string() }), None).await;
    assert_eq!(info["sha256"], written["sha256"]);
    let (bytes, _) = read_range(&mut session, info["artifact_id"].as_str().unwrap(), 299_990, 64).await;
    assert_eq!(bytes, body[299_990..]);
    session.call_ok("artifact.delete", serde_json::json!({ "artifact_id": info["artifact_id"] }), None).await;
    let gone = session.call_err("artifact.delete", serde_json::json!({ "artifact_id": info["artifact_id"] }), None).await.error.unwrap();
    assert_eq!(gone.code, codes::ARTIFACT_UNKNOWN);

    // A chunk for no open transfer is a protocol violation that ends the connection, not a stall.
    let (_, stray) = transfer_id();
    let header = ArtifactChunkHeader { version: wire::REVISION as u8, transfer_id: stray, offset: 0, length: 1 };
    let mut message = header.encode().to_vec();
    message.push(0);
    let _ = session.to_device.send(Message::binary(message));
    let again = harness.next_session().await;
    assert_ne!(again.session_id, session.session_id);
    app.begin_exit();
}

/// Stop Agent refuses an upload's end as it does anything that changes this computer, and nothing of it is left behind.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn an_upload_cut_short_by_stop_agent_leaves_nothing() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, mut session) = connected(&harness).await;
    let folder = bed.root.join("uploads");
    std::fs::create_dir(&folder).unwrap();
    let files = || std::fs::read_dir(&folder).unwrap().count();
    let mut begin = Vec::new();
    for name in ["ended.txt", "aborted.txt"] {
        let (text, _) = transfer_id();
        session.call_ok("artifact.write_begin", serde_json::json!({ "transfer_id": text, "path": folder.join(name).display().to_string(), "size": 0, "sha256": harness_companion_trust::sha256_hex(b"") }), None).await;
        begin.push(text);
    }
    assert_eq!(files(), 2);
    app.stop_agent();
    let refused = session.call_err("artifact.write_end", serde_json::json!({ "transfer_id": begin[0] }), None).await.error.unwrap();
    assert_eq!(refused.code, codes::DEVICE_STOPPED_BY_USER);
    assert_eq!(files(), 1);
    session.call_ok("artifact.write_abort", serde_json::json!({ "transfer_id": begin[1] }), None).await;
    assert_eq!(files(), 0);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn acknowledging_bytes_never_sent_ends_the_connection() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let acquired = session.call_ok("desktop.acquire", serde_json::Value::Null, Some("r")).await;
    let frame = session.call_ok("desktop.capture", serde_json::json!({ "desktop_session_id": acquired["desktop_session_id"] }), Some("r")).await;
    let (text, _) = transfer_id();
    session.call("artifact.read", serde_json::json!({ "artifact_id": frame["artifact_id"], "offset": 0, "length": 16, "transfer_id": text }), None);
    loop {
        if let Message::Binary(_) = session.next_message().await {
            break;
        }
    }
    session.send(&Frame::ArtifactAck(wire::ArtifactAckFrame { transfer_id: text, next_offset: 1_000_000 }));
    let again = harness.next_session().await;
    assert_ne!(again.session_id, session.session_id);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a57a_a_new_address_is_used_only_after_it_verifies() {
    let harness = FakeHarness::start().await;
    let moved = harness.second_listener().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let original = app.config.get().companion_url;

    // Without DNS (here, nothing listening), the old address keeps working and the failure shows.
    let dead = {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        drop(listener);
        format!("https://localhost:{port}")
    };
    harness.script(|s| s.announce_url = Some(dead.clone()));
    drop(session);
    session = harness.next_session().await;
    let state = session.device_state(|s| s.companion_url_error.is_some()).await;
    assert!(state.companion_url_error.unwrap().contains(&dead));
    assert_eq!(app.config.get().companion_url, original);
    assert!(app.settings_snapshot().last_error.unwrap().contains(&dead));

    // With a working address: verified from the trust route before connecting, persisted, connected through it and acknowledged.
    harness.script(|s| s.announce_url = Some(moved.clone()));
    drop(session);
    let mut through_new = harness.next_session().await;
    assert_eq!(app.config.get().companion_url, moved);
    assert_eq!(through_new.hello.companion_url, moved);
    let port = moved.rsplit(':').next().unwrap();
    assert!(app.config.get().control_url.contains(port));
    let ack = through_new.device_state(|s| s.companion_url_ack.is_some()).await;
    assert_eq!(ack.companion_url_ack.as_deref(), Some(moved.as_str()));
    app.begin_exit();
}

fn published_address(harness: &FakeHarness, url: &str) -> serde_json::Value {
    serde_json::json!({
        "schema": 1, "instance_id": INSTANCE, "trust_generation": 1, "companion_url": url, "phase": "stable",
        "roots": [{ "certificate_pem": harness.root_ca().cert.pem(), "fingerprint_sha256": harness.root_ca().fingerprint() }],
        "steps": [], "retirements": [], "transition": null,
        "device_ca": { "active_generation": 1, "staged_generation": null }, "roots_to_retire": []
    })
}

async fn start_long_job(session: &mut Session) -> String {
    let started = session.call_ok("process.start", sh("sleep 300"), None).await;
    started["job_id"].as_str().unwrap().to_string()
}

/// A session can live for weeks, and `welcome` comes only at its start: the trust document is what reaches it. The move waits for a
/// running job, and says so, and the job is untouched.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a57a_a_connected_device_learns_a_new_address_and_moves_when_its_work_ends() {
    let harness = FakeHarness::start().await;
    let moved = harness.second_listener().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let job = start_long_job(&mut session).await;
    let document = published_address(&harness, &moved);
    harness.script(|s| s.trust_document = Some(document));

    app.refresh_trust().await;
    assert_eq!(app.config.get().companion_url, moved, "verified and saved, so no end of this session can strand it");
    let waiting = session.device_state(|s| s.companion_url_error.is_some()).await.companion_url_error.unwrap();
    assert!(waiting.contains("moves to it when its running work ends"), "{waiting}");
    assert!(app.settings_snapshot().last_error.unwrap().contains("running work ends"));
    app.maintenance_pass().await;
    assert_eq!(app.connection(), Connection::Connected, "a running job holds the reconnect");
    let inspect = session.call_ok("process.inspect", serde_json::json!({ "job_id": job }), None).await;
    assert_eq!(inspect["state"], "running");

    session.call_ok("process.cancel", serde_json::json!({ "job_id": job }), None).await;
    let mut through_new = {
        let waiter = tokio::spawn({
            let app = app.clone();
            async move {
                loop {
                    app.maintenance_pass().await;
                    tokio::time::sleep(Duration::from_millis(100)).await;
                }
            }
        });
        let next = harness.next_session().await;
        waiter.abort();
        next
    };
    assert_eq!(through_new.hello.companion_url, moved);
    let ack = through_new.device_state(|s| s.companion_url_ack.is_some()).await;
    assert_eq!(ack.companion_url_ack.as_deref(), Some(moved.as_str()));
    assert_eq!(app.settings_snapshot().last_error, None);
    app.begin_exit();
}

/// An upload is several calls with only chunks between them, and the connection's end loses it: whatever waits for this
/// computer to be idle waits for its end too, and lets it end.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a57a_an_upload_under_way_is_work_and_may_finish() {
    let harness = FakeHarness::start().await;
    let moved = harness.second_listener().await;
    let (bed, _fake, app, mut session) = connected(&harness).await;
    let target = bed.root.join("pushed.txt");
    let (text, id) = transfer_id();
    session.call_ok("artifact.write_begin", serde_json::json!({ "transfer_id": text, "path": target.display().to_string(), "size": 5, "sha256": harness_companion_trust::sha256_hex(b"hello") }), None).await;

    // Taken up long ago, so it moves at once unless something runs, and then refuses new work.
    let document = published_address(&harness, &moved);
    harness.script(|s| s.trust_document = Some(document));
    app.refresh_trust().await;
    app.config.update(|c| c.companion_url_moved_at -= 7 * 86_400).unwrap();
    // A pass already under way, from the session's own timer, takes this one's place: the state it sends is what to wait for.
    let passes = tokio::spawn({
        let app = app.clone();
        async move {
            loop {
                app.maintenance_pass().await;
                tokio::time::sleep(Duration::from_millis(50)).await;
            }
        }
    });
    session.device_state(|s| s.companion_url_error.as_deref().is_some_and(|t| t.contains("refusing new work"))).await;
    let refused = session.call_err("process.start", sh("true"), None).await.error.expect("this session goes on, and refuses new work");
    assert_eq!(refused.code, codes::DEVICE_UPDATING);

    let header = ArtifactChunkHeader { version: wire::REVISION as u8, transfer_id: id, offset: 0, length: 5 };
    let mut message = header.encode().to_vec();
    message.extend_from_slice(b"hello");
    let _ = session.to_device.send(Message::binary(message));
    session.call_ok("artifact.write_end", serde_json::json!({ "transfer_id": text }), None).await;
    assert_eq!(std::fs::read(&target).unwrap(), b"hello");
    assert_eq!(harness.next_session().await.hello.companion_url, moved);
    passes.abort();
    app.begin_exit();
}

/// Never idle: a job cannot hold the old name for good. New work is refused first, as retryable, and at the limit the move ends the
/// job, which the device reports the way any lost connection is: cancelled, with the connection named, and its output kept.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a57a_a_device_that_is_never_idle_still_moves_by_the_limit() {
    let harness = FakeHarness::start().await;
    let moved = harness.second_listener().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let job = start_long_job(&mut session).await;
    let document = published_address(&harness, &moved);
    harness.script(|s| s.trust_document = Some(document));
    app.refresh_trust().await;
    let day = 86_400;

    app.config.update(|c| c.companion_url_moved_at -= 7 * day).unwrap();
    // A pass already under way, from the session's own timer, takes this one's place: the state it sends is what to wait for.
    let passes = tokio::spawn({
        let app = app.clone();
        async move {
            loop {
                app.maintenance_pass().await;
                tokio::time::sleep(Duration::from_millis(50)).await;
            }
        }
    });
    let draining = session.device_state(|s| s.companion_url_error.as_deref().is_some_and(|t| t.contains("refusing new work"))).await.companion_url_error.unwrap();
    assert!(draining.contains("moves anyway"), "{draining}");
    assert_eq!(app.connection(), Connection::Connected, "not yet");
    let refused = session.call_err("process.start", sh("true"), None).await.error.unwrap();
    assert_eq!(refused.code, codes::DEVICE_UPDATING);
    assert!(refused.retryable, "the model can wait this out");

    app.config.update(|c| c.companion_url_moved_at -= 2 * 3600).unwrap();
    let mut through_new = harness.next_session().await;
    passes.abort();
    assert_eq!(through_new.hello.companion_url, moved);
    let ack = through_new.device_state(|s| s.companion_url_ack.is_some()).await;
    assert_eq!(ack.companion_url_ack.as_deref(), Some(moved.as_str()));
    // The lost connection's cancellation runs on its own threads (signal, grace, report), so the new session can be acknowledged
    // before the job has ended: wait for its end, then require it to be the cancellation.
    let ended = job_finished(&mut through_new, &job).await;
    assert_eq!(ended["state"], "cancelled");
    assert!(ended["reason"].as_str().unwrap().contains("connection to Harness was lost"), "{ended}");
    through_new.call_ok("process.start", sh("true"), None).await;
    app.begin_exit();
}

/// Harness answered a check before the address changed, and the answer came after a later check had already followed the change:
/// what it said is old, and must not move the device back.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a57a_a_late_answer_cannot_undo_a_newer_address() {
    let harness = FakeHarness::start().await;
    let moved = harness.second_listener().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let _job = start_long_job(&mut session).await;
    let original = app.config.get().companion_url;
    let answer = std::sync::Arc::new(tokio::sync::Notify::new());
    harness.script(|s| s.hold_trust = Some((original, answer.clone())));
    let refresh = |app: &std::sync::Arc<harness_companion::app::App>| {
        let app = app.clone();
        tokio::spawn(async move { app.refresh_trust().await })
    };
    // The session's own first pass may be the one held here, which is the same case.
    let earlier = refresh(&app);
    wait_for("the earlier check's answer to be under way", || harness.observed(|o| o.trust_held) == 1).await;

    let document = published_address(&harness, &moved);
    harness.script(|s| s.trust_document = Some(document));
    let mut later = refresh(&app);
    // Long enough for the later check to finish, if it does not wait for the earlier one.
    let _ = tokio::time::timeout(Duration::from_secs(1), &mut later).await;
    answer.notify_one();
    earlier.await.unwrap();
    if !later.is_finished() {
        later.await.unwrap();
    }
    app.refresh_trust().await;
    assert_eq!(app.config.get().companion_url, moved);
    let moves = app.diagnostics_text().matches("hostname moved to").count();
    assert_eq!(moves, 1, "the late answer moved the device back in between:\n{}", app.diagnostics_text());
    app.begin_exit();
}

/// `welcome` names an address, and it changes again before the device has checked that one. The document its session then reads
/// is the newer word, however long the address in `welcome` takes to answer.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a57a_the_address_in_welcome_cannot_undo_a_newer_document() {
    let harness = FakeHarness::start().await;
    let (named_by_welcome, newest) = (harness.second_listener().await, harness.second_listener().await);
    let (_bed, _fake, app, session) = connected(&harness).await;
    let welcome = std::sync::Arc::new(tokio::sync::Notify::new());
    harness.script(|s| s.hold_welcome = Some(welcome.clone()));
    let hellos = harness.observed(|o| o.seen_serials.len());
    drop(session);
    wait_for("the next hello", || harness.observed(|o| o.seen_serials.len()) > hellos).await;

    let answer = std::sync::Arc::new(tokio::sync::Notify::new());
    let document = published_address(&harness, &newest);
    harness.script(|s| {
        s.announce_url = Some(named_by_welcome.clone());
        s.trust_document = Some(document);
        s.hold_trust = Some((named_by_welcome.clone(), answer.clone()));
    });
    welcome.notify_one();
    let announced = harness.next_session().await;
    harness.script(|s| s.announce_url = None);
    // Time for a check of the welcome's address to be asked, if one is made; it must not outlive this session.
    tokio::time::sleep(Duration::from_millis(300)).await;
    drop(announced);
    let through_newest = harness.next_session().await;
    assert_eq!(through_newest.hello.companion_url, newest);
    answer.notify_one();
    // Time for a check of the older address to finish, if one is waiting for that answer.
    tokio::time::sleep(Duration::from_millis(500)).await;
    assert_eq!(app.config.get().companion_url, newest);
    let events = app.diagnostics_text();
    assert!(!events.contains(&format!("moved to {named_by_welcome}")), "a check of the older address moved the device:\n{events}");
    app.begin_exit();
}

/// The owner changed the name back before this device could reach the other: the warning and its retries end.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a57a_an_address_changed_back_ends_the_warning_about_it() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, mut session) = connected(&harness).await;
    let original = app.config.get().companion_url;
    let dead = {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        drop(listener);
        format!("https://localhost:{port}")
    };
    let document = published_address(&harness, &dead);
    harness.script(|s| s.trust_document = Some(document));
    app.refresh_trust().await;
    session.device_state(|s| s.companion_url_error.is_some()).await;
    assert_eq!(app.config.get().companion_url, original, "not verified, so not saved");
    assert!(app.settings_snapshot().last_error.unwrap().contains(&dead));

    let document = published_address(&harness, &original);
    harness.script(|s| s.trust_document = Some(document));
    app.refresh_trust().await;
    assert_eq!(app.settings_snapshot().last_error, None);
    let cleared = session.device_state(|s| s.companion_url_ack.is_some()).await;
    assert_eq!(cleared.companion_url_ack.as_deref(), Some(original.as_str()));
    app.begin_exit();
}

#[test]
fn a57a_the_limit_on_a_move_is_well_inside_the_overlap() {
    use harness_companion::app::{AddressMove, plan_address_move};
    let day = 86_400;
    assert_eq!(plan_address_move(false, 0), AddressMove::Reconnect, "idle: at once");
    assert_eq!(plan_address_move(true, 0), AddressMove::Wait);
    assert_eq!(plan_address_move(true, 7 * day - 1), AddressMove::Wait);
    assert_eq!(plan_address_move(true, 7 * day), AddressMove::Drain);
    assert_eq!(plan_address_move(false, 7 * day), AddressMove::Reconnect, "draining finishes as soon as work does");
    assert_eq!(plan_address_move(true, 8 * day), AddressMove::Reconnect, "and not long after, whatever is running");
}

const CONVERSATION: &str = "0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11";

fn turn(event_id: i64, kind: &str) -> Frame {
    Frame::Notification(wire::NotificationFrame {
        event_id,
        kind: kind.into(),
        conversation_id: CONVERSATION.into(),
        conversation_title: "Fix the build".into(),
        agent_name: "Nova".into(),
        heartbeat: None,
        approval: None,
    })
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_turn_is_told_as_it_happens_and_what_was_missed_is_one_notice() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, session) = connected(&harness).await;
    assert!(session.hello.capabilities.iter().any(|c| c == wire::NOTIFICATIONS_CAPABILITY));
    assert_eq!(session.hello.last_notification_id, None, "a new computer missed nothing");
    session.send(&Frame::MissedNotifications(wire::MissedNotificationsFrame { last_event_id: 4, needs_input: 0, turn_completed: 0, turn_failed: 0 }));
    session.send(&turn(5, "turn_completed"));
    wait_for("the first notice", || !bed.toaster.titles().is_empty()).await;
    {
        let shown = bed.toaster.0.lock().unwrap();
        assert_eq!((shown[0].title.as_str(), shown[0].body.as_str(), shown[0].conversation.as_deref()), ("Turn complete", "Fix the build", Some(CONVERSATION)));
    }

    // A kind the person switched off is known, but not shown. The one after it proves that it was read.
    app.set_notifications_off(harness_companion_ui::NotificationsOff { completed: true, ..Default::default() });
    session.send(&turn(6, "turn_completed"));
    session.send(&turn(7, "needs_input"));
    wait_for("the second notice", || bed.toaster.titles().len() > 1).await;
    assert_eq!(bed.toaster.titles(), ["Turn complete", "Nova needs input"]);
    app.set_notifications_off(Default::default());

    drop(session);
    let session = harness.next_session().await;
    assert_eq!(session.hello.last_notification_id, Some(7), "so that Harness counts from there");
    session.send(&Frame::MissedNotifications(wire::MissedNotificationsFrame { last_event_id: 40, needs_input: 1, turn_completed: 32, turn_failed: 0 }));
    wait_for("the summary", || bed.toaster.titles().len() > 2).await;
    assert_eq!(bed.toaster.0.lock().unwrap()[2].body, "1 question waits for you, 32 turns are complete.");

    drop(session);
    assert_eq!(harness.next_session().await.hello.last_notification_id, Some(40), "and never tells them twice");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn the_window_shows_the_browser_address_and_tells_of_a_turn_itself_while_a_person_looks_at_it() {
    let harness = FakeHarness::start().await;
    harness.script(|s| s.browser_url = Some("https://harness.example".into()));
    let (bed, _fake, app, session) = connected(&harness).await;
    wait_for("the browser address", || app.settings_snapshot().harness_url == "https://harness.example").await;

    app.open_harness(None, None);
    wait_for("the window", || bed.window_lines().len() == 1).await;
    let start: serde_json::Value = serde_json::from_str(&bed.window_lines()[0]).unwrap();
    assert_eq!((start["origin"].as_str(), start["conversation"].as_str()), (Some("https://harness.example"), None));
    assert_eq!(start["profile"].as_str(), bed.paths.data.join("chat").join(INSTANCE).to_str());
    // The window's own word that it is in front is on its way.
    let mut event = 0;
    loop {
        event += 1;
        let before = bed.toaster.titles().len();
        session.send(&turn(event, "turn_completed"));
        let known = format!("last_notification: {event}");
        wait_for("the event", || app.diagnostics_text().contains(&known)).await;
        // The notice follows the record of it at once, if it comes.
        tokio::time::sleep(Duration::from_millis(50)).await;
        if bed.toaster.titles().len() == before {
            break;
        }
        assert!(event < 100, "a person looking at Harness is told by the page alone");
    }

    app.open_harness(Some(CONVERSATION.into()), Some("proof".into()));
    wait_for("the order", || bed.window_lines().len() == 2).await;
    assert_eq!(bed.window_lines()[1], format!(r#"{{"order":"open","conversation":"{CONVERSATION}","token":"proof"}}"#), "the same window goes there");
    app.begin_exit();
    wait_for("the end of the companion", || app.exit_finished()).await;
    assert_eq!(bed.window_lines()[2], r#"{"order":"close"}"#, "the window ends with the companion");
    assert!(app.diagnostics_text().contains("harness_window: closed"));
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a42_an_offered_update_downloads_resumably_verifies_and_is_ready() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, _session) = connected(&harness).await;
    settle_first_update_check(&harness).await;
    let version = "2.0.0+abc";
    let payload = format!("#!/bin/sh\necho {version}\n").into_bytes();
    let digest = harness_companion_trust::sha256_hex(&payload);
    harness.script(|s| {
        s.payload = payload.clone();
        s.truncate_next_payload = Some(10);
        s.manifest = Some(serde_json::json!({ "version": version, "sha256": digest, "size": payload.len(), "format": "executable", "protocol_min": 1, "protocol_max": 1, "os_minimum": "26.04", "launcher_contract": 1 }));
    });

    // The first attempt stops part-way; the check reports and backs off rather than failing hard.
    app.check_updates().await;
    assert_eq!(std::fs::metadata(bed.paths.staging().join(format!("{version}.part"))).unwrap().len(), 10);
    assert!(!bed.paths.slot(version).exists());

    // The second resumes by range.
    app.check_updates().await;
    assert_eq!(harness.observed(|o| o.range_requests.clone()), vec![None, Some("bytes=10-".to_string())]);
    assert!(bed.paths.slot(version).exists());
    assert!(!bed.paths.staging().join(format!("{version}.part")).exists());
    let record = harness_companion::update::UpdateRecord::load(&bed.paths).unwrap();
    assert_eq!(record.ready.as_ref().unwrap().version, version);
    // A later check of the same offer does nothing more.
    let requests = harness.observed(|o| o.range_requests.len());
    app.check_updates().await;
    assert_eq!(harness.observed(|o| o.range_requests.len()), requests);
    assert!(app.settings_snapshot().update_state.contains("ready"));

    // Harness was rolled back before it was applied: what it no longer offers is not installed.
    harness.script(|s| s.manifest.as_mut().unwrap()["version"] = serde_json::json!("1.0.0"));
    app.check_updates().await;
    assert_eq!(harness_companion::update::UpdateRecord::load(&bed.paths).unwrap().ready, None);
    assert!(!app.settings_snapshot().update_state.contains("ready"));
    app.begin_exit();
}

/// An open window holds an update for up to a day. Refusing an agent's work for that long would bring the update no nearer.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_window_opened_while_an_update_waits_for_work_lets_agents_work_again() {
    use harness_companion::update::{ReadyVersion, UpdateRecord};
    let harness = FakeHarness::start().await;
    harness.script(|s| s.browser_url = Some("https://harness.example".into()));
    let (bed, _fake, app, mut session) = connected(&harness).await;
    settle_first_update_check(&harness).await;
    start_long_job(&mut session).await;
    let ready = ReadyVersion { version: "2.0.0".into(), ready_at: now() - 3 * 3600, replace_launcher: false };
    UpdateRecord { current: Some("1.0.0".into()), ready: Some(ready), ..Default::default() }.save(&bed.paths).unwrap();
    let state = |wanted: &'static str| move |frame: &wire::DeviceStateFrame| frame.update.as_ref().is_some_and(|update| update.state == wanted);
    app.maintenance_pass().await;
    session.device_state(state("draining")).await;
    assert_eq!(session.call_err("process.start", sh("true"), None).await.error.unwrap().code, codes::DEVICE_UPDATING);

    app.open_harness(None, None);
    app.maintenance_pass().await;
    session.device_state(state("ready")).await;
    session.call_ok("process.start", sh("true"), None).await;
    app.begin_exit();
    wait_for("the end of the companion", || app.exit_finished()).await;
}

/// The real run's defect: an app started under test kept the record as it read it, then wrote it back
/// after the launcher had promoted it. `pending` returned, and the next launch discarded the rollback
/// slot and the ready version.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_version_promoted_while_running_keeps_the_launchers_record() {
    use harness_companion::update::{BadVersion, UpdateFailure, UpdateRecord};
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, _session) = connected(&harness).await;
    settle_first_update_check(&harness).await;
    let version = "2.0.0+abc";
    let payload = format!("#!/bin/sh\necho {version}\n").into_bytes();
    let digest = harness_companion_trust::sha256_hex(&payload);
    harness.script(|s| {
        s.payload = payload.clone();
        s.manifest = Some(serde_json::json!({ "version": version, "sha256": digest, "size": payload.len(), "format": "executable", "protocol_min": 1, "protocol_max": 1 }));
    });

    // Under test, the launcher owns the record: the app writes nothing and downloads nothing.
    let under_test = UpdateRecord {
        current: Some("0.9.0".into()),
        pending: Some("1.0.0".into()),
        failure: Some(UpdateFailure { code: "update_blocked".into(), version: "1.5.0".into(), reason: "blocked".into() }),
        bad: vec![BadVersion { version: "1.5.0".into(), reason: "blocked".into() }],
        ..Default::default()
    };
    under_test.save(&bed.paths).unwrap();
    app.check_updates().await;
    assert!(!bed.paths.slot(version).exists());
    assert_eq!(UpdateRecord::load(&bed.paths).unwrap().pending.as_deref(), Some("1.0.0"));

    // The launcher promotes it; the same process then readies the next version.
    let promoted = UpdateRecord { current: Some("1.0.0".into()), previous: Some("0.9.0".into()), pending: None, failure: under_test.failure.clone(), bad: under_test.bad.clone(), ..Default::default() };
    promoted.save(&bed.paths).unwrap();
    app.check_updates().await;
    let record = UpdateRecord::load(&bed.paths).unwrap();
    assert_eq!(record.current.as_deref(), Some("1.0.0"));
    assert_eq!(record.previous.as_deref(), Some("0.9.0"));
    assert_eq!(record.pending, None);
    assert_eq!(record.ready.as_ref().unwrap().version, version);
    assert_eq!(record.failure, None, "a newer version supersedes what happened to an earlier one");
    assert_eq!(record.bad.len(), 1, "the bad list still prevents a retry");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_digest_mismatch_or_blocked_payload_keeps_the_current_version() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, _session) = connected(&harness).await;
    settle_first_update_check(&harness).await;
    let payload = b"#!/bin/sh\necho 3.0.0\n".to_vec();
    harness.script(|s| {
        s.payload = payload.clone();
        s.manifest = Some(serde_json::json!({ "version": "3.0.0", "sha256": "0".repeat(64), "size": payload.len(), "format": "executable" }));
    });
    app.check_updates().await;
    assert!(!bed.paths.slot("3.0.0").exists(), "a digest mismatch installs nothing");
    assert!(!bed.paths.staging().join("3.0.0.part").exists());
    assert!(app.settings_snapshot().update_state.starts_with("update failed: "), "{}", app.settings_snapshot().update_state);

    // It verifies but cannot run: update_blocked, remembered so there is no retry loop.
    let digest = harness_companion_trust::sha256_hex(b"#!/bin/sh\nexit 9\n");
    harness.script(|s| {
        s.payload = b"#!/bin/sh\nexit 9\n".to_vec();
        s.manifest = Some(serde_json::json!({ "version": "4.0.0", "sha256": digest, "size": 17, "format": "executable" }));
    });
    app.check_updates().await;
    assert!(app.settings_snapshot().update_state.starts_with("update blocked: "), "{}", app.settings_snapshot().update_state);
    assert!(!bed.paths.slot("4.0.0").exists());
    let requests = harness.observed(|o| o.range_requests.len());
    app.check_updates().await;
    assert_eq!(harness.observed(|o| o.range_requests.len()), requests, "the blocked version is not tried again");
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a55_a_refused_protocol_is_shown_and_the_frozen_routes_still_work() {
    let harness = FakeHarness::start().await;
    harness.script(|s| s.refuse_hello.push(wire::RefusedFrame { code: codes::PROTOCOL_UNSUPPORTED.into(), message: "too old".into(), retryable: false }));
    let bed = enrolled_bed(&harness).await;
    let fake = FakeDesktop::default();
    let app = bed.app(harness.trust(), &fake);
    app.start();
    wait_for("the refusal", || app.last_error().is_some_and(|e| e.code == codes::PROTOCOL_UNSUPPORTED)).await;
    assert!(app.settings_snapshot().last_error.unwrap().contains(codes::PROTOCOL_UNSUPPORTED));
    let payload = b"#!/bin/sh\necho 5.0.0\n".to_vec();
    let digest = harness_companion_trust::sha256_hex(&payload);
    harness.script(|s| {
        s.payload = payload.clone();
        s.manifest = Some(serde_json::json!({ "version": "5.0.0", "sha256": digest, "size": payload.len(), "format": "executable" }));
    });
    let until = Instant::now() + Duration::from_secs(20);
    while !bed.paths.slot("5.0.0").exists() {
        assert!(Instant::now() < until, "an old companion can still update itself");
        app.check_updates().await;
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a03_a07_settings_import_repairs_but_never_adds_a_root_or_redeems() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, _session) = connected(&harness).await;
    let before = app.config.get();
    let file = bed.root.join("registration.json");
    // Settings' Registration row says the state in words, not the enum's name.
    assert_eq!(app.settings_snapshot().registration, format!("{}; device key in {}", RegistrationState::Active.label(), app.options.keys.backend()));
    assert!(app.settings_snapshot().registration.starts_with("Registered; "), "{}", app.settings_snapshot().registration);

    // A root this computer does not trust: not applied, fingerprint named, identity intact.
    let stranger = FakeHarness::start().await;
    let mut foreign = stranger.registration(now() + 3600);
    foreign.instance_id = common::INSTANCE.into();
    std::fs::write(&file, serde_json::to_vec(&foreign).unwrap()).unwrap();
    let refusal = app.import_registration(&file).unwrap_err();
    assert!(refusal.contains(&stranger.root_ca().fingerprint()));
    assert!(refusal.contains("setup file"));
    assert_eq!(app.config.get(), before);

    // Another instance's file, with a root we trust: refused without --replace.
    let mut other = harness.registration(now() + 3600);
    other.instance_id = "6f3e1a44-5c0e-4f6a-9d7e-999999999999".into();
    std::fs::write(&file, serde_json::to_vec(&other).unwrap()).unwrap();
    let refusal = app.import_registration(&file).unwrap_err();
    assert!(refusal.contains("another Harness") && refusal.contains(harness_companion::platform::REPLACE_HOW), "{refusal}");
    assert_eq!(app.config.get(), before);

    // Garbage.
    std::fs::write(&file, b"{}").unwrap();
    assert!(app.import_registration(&file).is_err());

    // An expired same-instance file repairs without redeeming anything.
    let enrolls = harness.observed(|o| o.enroll_requests.len());
    std::fs::write(&file, serde_json::to_vec(&harness.registration(now() - 100)).unwrap()).unwrap();
    assert!(app.import_registration(&file).unwrap().contains("identity is unchanged"));
    let after = app.config.get();
    assert_eq!(after.device_id, before.device_id);
    assert_eq!(after.credential, before.credential);
    assert!(after.enrollment.is_none(), "the file's unused credential is discarded");
    assert_eq!(harness.observed(|o| o.enroll_requests.len()), enrolls);
    let saved = std::fs::read_to_string(bed.paths.config()).unwrap();
    assert!(!saved.contains(&secret()));

    // A file naming this Harness's root beside its own, and its own address: it may not move the
    // session anywhere that cannot prove itself under a root this instance already had.
    let mut redirect = stranger.registration(now() + 3600);
    redirect.instance_id = common::INSTANCE.into();
    redirect.root_certificates_pem.extend(harness.registration(now() + 3600).root_certificates_pem);
    std::fs::write(&file, serde_json::to_vec(&redirect).unwrap()).unwrap();
    let refusal = app.import_registration(&file).unwrap_err();
    assert!(refusal.contains("could not be verified"), "{refusal}");
    assert_eq!(app.config.get().companion_url, after.companion_url);

    // An unsigned, inflated generation must not make this device refuse its real trust documents.
    let mut inflated = harness.registration(now() + 3600);
    inflated.trust_generation = 9;
    std::fs::write(&file, serde_json::to_vec(&inflated).unwrap()).unwrap();
    assert!(app.import_registration(&file).unwrap().contains("identity is unchanged"));
    assert_eq!(app.config.get().trust_generation, after.trust_generation);
    assert_eq!(app.config.get().root_fingerprints, after.root_fingerprints);
    app.begin_exit();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a72_a_published_step_reaches_the_spool_and_is_acknowledged_after_the_ledger_shows_it() {
    let harness = FakeHarness::start().await;
    let (bed, _fake, app, mut session) = connected(&harness).await;
    use harness_companion_trust::ledger::{InstanceEntry, Ledger};

    // A successor signed by the installed root, as the rotator publishes it.
    let root = harness.root_ca();
    let successor = Ca::root("Harness Root 2");
    let mut cross = rcgen::CertificateParams::default();
    cross.distinguished_name = successor.params.distinguished_name.clone();
    cross.is_ca = rcgen::IsCa::Ca(rcgen::BasicConstraints::Unconstrained);
    cross.subject_alt_names = vec![rcgen::SanType::URI(format!("urn:harness:root:{INSTANCE}:2").try_into().unwrap())];
    let cross = cross.signed_by(&successor.key, &root.issuer()).unwrap();
    harness.script(|s| {
        s.trust_document = Some(serde_json::json!({
            "schema": 1, "instance_id": INSTANCE, "trust_generation": 1, "companion_url": harness.url, "phase": "staging",
            "steps": [{ "root_pem": successor.cert.pem(), "cross_certificate_pem": cross.pem() }],
            "retirements": [], "device_ca": { "active_generation": 1, "staged_generation": 2 }, "roots_to_retire": []
        }));
    });
    // The ledger shows generation 1, as the trust step left it.
    let mut ledger = Ledger::empty();
    ledger.instances.push(InstanceEntry { instance_id: INSTANCE.into(), generation: 1, roots: Vec::new() });
    ledger.save(&bed.machine.ledger).unwrap();

    app.refresh_trust().await;
    let spooled = bed.machine.spool.join(format!("{DEVICE}.json"));
    assert!(spooled.exists(), "the document waits for the helper as this user's own file");
    assert_eq!(app.trust_state().successor_root_installed, None);
    assert!(app.config.get().renew_for_device_ca.is_none(), "no credential move before the root is installed");

    // The helper applied it; the next refresh acknowledges, removes its file and moves the credential.
    ledger.instance_mut(INSTANCE).unwrap().generation = 2;
    ledger.save(&bed.machine.ledger).unwrap();
    app.refresh_trust().await;
    assert!(!spooled.exists());
    let state = session.device_state(|s| s.trust.as_ref().is_some_and(|t| t.successor_root_installed == Some(2))).await;
    assert_eq!(state.trust.unwrap().generation, 2);
    assert_eq!(app.config.get().renew_for_device_ca, Some(2));
    assert_eq!(app.config.get().trust_generation, 2);
    app.begin_exit();
}

/// The real rehearsal's defect: an offline device came back after cutover with a leaf the proxy now refuses. The
/// document names no staged generation any more, so nothing moved the credential and it retried forever.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a72_a_device_returning_after_cutover_moves_its_credential() {
    let harness = FakeHarness::start().await;
    let (_bed, _fake, app, _session) = connected(&harness).await;
    app.refresh_trust().await;
    assert!(app.config.get().renew_for_device_ca.is_none(), "a credential on the active generation stays");

    harness.script(|s| {
        s.trust_document = Some(serde_json::json!({
            "schema": 1, "instance_id": INSTANCE, "trust_generation": 2, "companion_url": harness.url, "phase": "cutover",
            "steps": [], "retirements": [], "device_ca": { "active_generation": 2, "staged_generation": null }, "roots_to_retire": []
        }));
    });
    app.refresh_trust().await;
    assert_eq!(app.config.get().renew_for_device_ca, Some(2), "with no new root installed yet, renewal is still how it comes back");
    app.begin_exit();
}
