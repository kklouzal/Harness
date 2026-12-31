# Companion HTTP contract (client view)

Authoritative for the wire shape of `/api/companion/*` HTTP routes and the setup trailer, as the
Rust companion implements them. The spec (`docs/design/companion-implementation.md`) owns behavior;
this file owns field names. Frames and RPC methods live in `protocol/protocol.json`.

Conventions:

- All JSON is UTF-8, `Content-Type: application/json`. Unknown response fields are ignored.
- Timestamps are RFC 3339 UTC (`2026-11-02T18:00:00Z`). UUIDs are lowercase hyphenated.
- `*_sha256` values are lowercase hex. `csr_der` is base64url without padding.
- Certificate serials are lowercase hex of the big-endian serial bytes with leading zero bytes
  removed. The same form is used in `hello.credential_serial` and `server_cert.serial`.
- `platform` is `windows` or `linux`; `arch` is `x86_64`. Treat both as open-ended strings.
- Redirects are never followed; a 3xx is an error to the client.
- Client certificates: only `connect`, `updates/*` and `unregister` present one. `enroll`,
  `certificate-challenges`, `certificate-renewals` and `trust` never do, so an expired leaf cannot
  fail the TLS handshake at the proxy.

## Error body

Every non-2xx response, including a refused WebSocket upgrade:

```json
{ "code": "enrollment_conflict", "message": "human text", "retryable": false, "retry_after_seconds": 5 }
```

`retry_after_seconds` is optional. The client acts on `code` only; the HTTP status is informational.
A non-JSON error body (a proxy page, or a Harness release predating this feature) is treated as
`server_unreachable` and retried with backoff.

| Code | Suggested status | Used by |
| --- | --- | --- |
| `setup_invalid` | 400 | enroll: malformed request, bad CSR profile or signature |
| `wrong_instance` | 400 | enroll, challenges, renewals |
| `setup_expired` | 410 | enroll: expired secret with no operation bound |
| `enrollment_conflict` | 409 | enroll: different key/CSR/operation for a bound enrollment; wrong secret |
| `enrollment_revoked` | 403 | enroll |
| `registration_removed` | 403 | challenges, renewals, connect, updates, enroll for a revoked device |
| `registration_required` | 404 | challenges, renewals, connect, updates: unknown device or serial not in issuance records |
| `issuance_pending` | 503, retryable | enroll, renewals |
| `certificate_invalid` | 400 | renewals: CSR profile, key or digest mismatch; connect: bad leaf |
| `certificate_expired` | 401 | connect, updates |
| `proof_invalid` | 400 | renewals: JWS, audience, nonce, claim or replay failure |
| `challenge_expired` | 400 | renewals |
| `renewal_conflict` | 409 | renewals: changed CSR under an existing operation |
| `overload` | 429, retryable | challenges: 16 outstanding for the device, or the proxy's limit per address |
| `protocol_unsupported` | 426 | connect (or a `refused` frame) |
| `identity_conflict` | 409, retryable | connect (or a `refused` frame) |

## POST /api/companion/enroll

No client certificate.

```json
{
  "instance_id": "uuid", "device_id": "uuid", "enrollment_id": "uuid", "operation_id": "uuid",
  "enrollment_secret": "<base64url from the registration file>",
  "csr_der": "<base64url DER PKCS#10>",
  "hostname": "dev-01", "platform": "linux", "arch": "x86_64", "os_version": "Ubuntu 26.04", "version": "0.1.0+abcdef012345"
}
```

Success is 200 with a **certificate response**:

```json
{
  "instance_id": "uuid", "device_id": "uuid",
  "certificate_chain_pem": ["<leaf PEM>", "<device CA PEM>"],
  "serial": "01ab", "not_before": "2026-11-02T18:00:00Z", "not_after": "2027-01-31T18:00:00Z",
  "trust_generation": 1, "device_ca_generation": 1,
  "harness_url": "https://harness.example.com",
  "companion_url": "https://harness-companion.example.com",
  "control_url": "wss://harness-companion.example.com/api/companion/connect"
}
```

The same operation with the same CSR returns the same result, even after the secret's expiry
(spec 7.3). `issuance_pending` means retry with the exact same request.

## POST /api/companion/certificate-challenges

No client certificate. The companion proxy allows 4 a minute after a burst of 4 from one address, and
answers more with 429 `overload`, retryable after 60 seconds.

Request: `{ "instance_id": "uuid", "device_id": "uuid", "operation_id": "uuid", "csr_sha256": "hex" }`

Response 200:

```json
{
  "challenge_id": "uuid", "nonce": "<base64url of 32 bytes>",
  "audience": "https://harness-companion.example.com/api/companion/certificate-renewals",
  "purpose": "renew-device-certificate",
  "instance_id": "uuid", "device_id": "uuid", "operation_id": "uuid",
  "csr_sha256": "hex", "key_id": "<hex SHA-256 of the registered SPKI DER>",
  "expires_at": "2026-11-02T18:02:00Z"
}
```

The client refuses to sign unless instance, device, operation, CSR digest, purpose and key id equal
what it expects and the audience's origin equals its configured `companion_url` with the exact path
`/api/companion/certificate-renewals`.

## POST /api/companion/certificate-renewals

No client certificate.

Request: `{ "device_id": "uuid", "operation_id": "uuid", "csr_der": "<base64url>", "proof": "<compact JWS>" }`

JWS protected header, in full: `{"alg":"ES256","typ":"harness-device-renewal+jwt","kid":"<key_id>"}`.
Signature is raw R‖S per RFC 7518, base64url. Claims:

```json
{
  "challenge_id": "uuid", "nonce": "<as issued>", "instance_id": "uuid", "device_id": "uuid",
  "operation_id": "uuid", "aud": "<audience as issued>", "purpose": "renew-device-certificate",
  "csr_sha256": "hex", "exp": 1793736120
}
```

`exp` is the challenge's `expires_at` as Unix seconds. Success is 200 with the certificate response
above. A fresh challenge for an existing operation returns its immutable result (spec 9.2). If that
result has expired, the client starts a new `operation_id` with the same key.

## GET /api/companion/trust

No client certificate. Public data, at most 65,536 bytes. Also what the companion writes to the
machine spool for the trust helper, unchanged, so the helper can parse the same document.

```json
{
  "schema": 1, "instance_id": "uuid", "trust_generation": 1,
  "companion_url": "https://harness-companion.example.com",
  "phase": "stable",
  "roots": [ { "certificate_pem": "<PEM>", "fingerprint_sha256": "hex" } ],
  "steps": [ { "root_pem": "<new root PEM>", "cross_certificate_pem": "<PEM>" } ],
  "retirements": [ "<retirement leaf PEM>" ],
  "transition": { "started_at": "...", "cutover_at": "...", "failure": null },
  "device_ca": { "active_generation": 1, "staged_generation": null },
  "roots_to_retire": ["hex"]
}
```

`phase` is one of `stable`, `staging`, `cutover`, `cleanup`, `blocked`. `transition` may be null.
`steps` is every still-published step, ascending; a step's generation and instance come only from
the signed cross-certificate URI SAN `urn:harness:root:<instance>:<generation>`.
A retirement is a leaf with URI SAN `urn:harness:retire:<instance>:<sha256-of-old-root>`.

When `device_ca.staged_generation` is above the generation of the device's current credential and
the device has reported `successor_root_installed`, the device renews early and Harness issues from
the staged device CA.

## GET /api/companion/connect (WebSocket)

Client certificate required. Refusal before upgrade uses the error body. After upgrade the first
frame is `hello`, answered by `welcome` or `refused`. `identity_conflict` and `protocol_unsupported`
may come either way; the client handles both.

A `refused` frame during a session states why Harness is ending it, for instance `registration_removed`
on revocation, and is how a live device learns that. Any other closure is treated as connection loss.
A frame the device cannot parse ends the connection with no effect, and it reconnects with backoff.

## GET /api/companion/updates/manifest?platform=&arch=

Client certificate required. Shape frozen permanently (spec 18.1).

```json
{
  "version": "0.1.0+abcdef012345", "sha256": "hex", "size": 12345678, "format": "executable",
  "protocol_min": 1, "protocol_max": 1, "os_minimum": "26.04", "launcher_contract": 2
}
```

404 with `{ "code": "update_unavailable", ... }` when Harness carries no payload for that platform.
`launcher_contract` is an integer that changes only if the launcher must be replaced with the slot. It is 2
since the launcher takes `--open [conversation]` and passes it on.

## GET /api/companion/updates/{version}/{platform}/{arch}

Client certificate required. Frozen. Raw payload, `Content-Type: application/octet-stream`.
Supports `Range: bytes=N-`, answering 206 with `Content-Range: bytes N-M/TOTAL`. A 200 answer to a
ranged request restarts the download from zero. `{version}` is percent-encoded (`+` as `%2B`).

## POST /api/companion/unregister

Client certificate required. Body `{}`. Best-effort uninstall revocation (spec 18.3); the device is
revoked as in section 18.2. 204 on success. Local uninstall ignores any failure.

## Notifications

A device whose `hello` names the capability `notifications` is told of its owner's turns. The frames and fields
came later than protocol revision 1 and leave it as it is: a companion without the capability never gets the
frames, and unknown fields are ignored on both sides.

- `notification` is one event, sent as it happens and never answered. `kind` is `needs_input`,
  `needs_input_reminder`, `turn_completed`, `turn_failed` or `turn_cancelled`; a device shows nothing for another.
  `heartbeat: true` marks an agent's heartbeat and `approval: true` a device confirmation. `event_id` grows with
  every event. The title and the name are one line of at most `NOTIFICATION_TEXT_CHARS` characters.
- `hello.last_notification_id` is the last `event_id` the device was told of, or absent when it knows none.
- `missed_notifications` follows `welcome` once: the newest `event_id`, which the device keeps in place of its own,
  and how many events of the last 24 hours came after the device's. Without `last_notification_id` all counts are 0.
  Questions count while they still wait. A single missed event is sent as its own `notification` instead, before a
  `missed_notifications` that counts nothing.

An event published while the device is offline is among the missed ones of the next connection. So is one that a full
connection does not take, unless a later one gets through. A disabled account's devices get neither frame.

`welcome.harness_url` is the address of the web interface, `https://<managed hostname>`, for the companion's Harness
window. It is absent while no hostname is managed, and the device then keeps the address it has.

## Device method conventions

String values the schema leaves open, as the companion produces or accepts them:

| Field | Values |
| --- | --- |
| `InspectResult.state`, `job_state.state` | `running`, `exited`, `timed_out`, `cancelled`, `failed` (could not be terminated or observed), `unknown` (the companion restarted). A spawn that fails returns an error from `process.start` with no job. |
| `CallInspectResult.state` | `accepted`, `started`, `completed`, `error`, `cancelled`, `unknown`, `not_found` (with `result_expired`) |
| `RecordingResult.state` | `recording`, `complete`, `capped`, `partial`, `failed` |
| `UpdateState.state` | `current`, `downloading`, `ready`, `draining`, `applying`, `update_failed`, `update_blocked` |
| `Action.op` | `move`, `click`, `pointer_down`, `pointer_up`, `drag`, `scroll`, `text`, `key_chord`, `key_down`, `key_up`, `hold`, `wait` |
| `Action.button` | `left`, `right`, `middle` (default `left`) |
| `Action.unit` | `pixels`, `wheel_ticks`, as advertised by `desktop.describe` |
| `Action.method` | `auto`, `type`, `paste` (default `auto`) |
| `hello.capabilities` | `process`, `pty`, `file`, `artifact`, `notifications`, plus `desktop` and `recording` when a backend opened |

`file.list` with `recursive` names each `.git` directory below `path` and does not enter it.
`file.read` returns at most 128 KiB per call, and its `sha256` covers the whole file, empty above
64 MiB. `file.write` carries at most 180 KiB of raw data per call; larger files use
`artifact.write_begin`, binary chunks, then `artifact.write_end`. `artifact.read` is one range of at
most one chunk: the device sends one binary frame, Harness answers `artifact_ack` with
`next_offset`, and only then does the call's `result` arrive. A zero-length range (at the end of the
artifact) sends no frame. For `artifact.write_*`, the device answers each binary frame with
`artifact_ack`, and with no `expected_sha256` the write creates: an existing file stays, with `file_changed`. `create_under` in
`file.write` and `artifact.write_begin` names the approved folder the destination lies in: only there does
the device create the folders the path misses, `create_under` itself included when its parent exists.
Otherwise a missing folder is `path_not_found`. `desktop.acquire` from the same session and run returns the same `desktop_session_id`.

## Setup artifact trailer

Harness appends to the prebuilt binary, byte for byte:

```text
<registration JSON, UTF-8, spec 6.1>
<JSON length: u64 big-endian, 8 bytes>
<SHA-256 of the JSON: 32 bytes>
<magic: ASCII "HARNESS-SETUP-v1", 16 bytes>
```

The JSON is at most 1 MiB. The file name and generic form are in spec 6.3. Installed copies have the
trailer removed, so no slot or launcher carries a secret.

## Registration file

Exactly the JSON of spec 6.1. `root_certificates_pem` is an array of PEM strings, one certificate
each, at most 8 entries of at most 16 KiB, ascending by generation: the last entry is generation
`trust_generation`, so during a staged transition a new setup carries both roots with
`trust_generation` set to the successor's. `enrollment_secret` decodes to 32 bytes.
