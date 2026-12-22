# Accounts

What happens when an Administrator changes an account: disabling, changing a role, reactivating and deleting. The contract is
[section 16 of the multi-user design](design/multi-user-implementation.md#16-revocation-and-autonomous-work); this page is how it
works and what to do when it does not finish.

## What each change does

| Change | Browser | Work |
|---|---|---|
| Disable | Sessions end and streams close before the request returns. | Everything the account has running is cancelled, its Pod is drained, its schedules and wakes wait. Its data stays. |
| Change role to User | Sessions end; the next login is a User's. | Its channel bindings suspend and their unsent work is settled. Private Chat, Cron, native providers and its Pod carry on. |
| Change role to Administrator | Sessions end. | Nothing resumes by itself; suspended bindings stay closed until the owner reopens them. |
| Reactivate | A fresh login is required. | New work only. What was cancelled stays cancelled, and no ambiguous effect is replayed. |
| Delete | As disable, and irreversible. | Settles as disable, then removes everything the account owns. |
| Assign remote roots | Nothing changes. | Where the account may create projects on NFS or SMB ([Approved roots](remote-storage.md#approved-roots)). A removed root stops new mounts at once, and the storage monitor unmounts the projects it covered within one probe interval; their files stay on the share. |

Logging out, a password change and a lockout are different: they end browser sessions and the sign-ins those sessions started, and
leave the account's cron, jobs and devices running. A wrong current password on the Account page, or a wrong one when a sensitive
change asks to confirm it, counts toward the lockout like a failed login; while the account is locked out, both say so.

## Forgotten passwords

With SMTP saved under Settings → Accounts → Email recovery, a person whose recovery email is confirmed (Account → Profile and security shows the confirmed address) can request a reset link from the sign-in page. The link is single-use and valid for 30 minutes. Using it ends that account's sessions and does not sign the browser in. A link that was used or has expired says so when it is opened. Asking again leaves an earlier link valid for its 30 minutes; using one ends them all, and ends a lockout. Recovery mail is sent after its request returns and a delivery failure is only logged, so after saving the settings use **Send test message** there: it waits for the mail server and shows its refusal. Each account's row in Settings → Accounts says whether its recovery email is confirmed. The row also shows the account's last sign-in, taken from the audit's `session.login` events, and the Audit list below filters by area and account.

The mail server must offer implicit TLS on port 465, or STARTTLS on any other port, with a certificate the server trusts and whose revocation it can check: the certificate must name a revocation list (CRL) or OCSP responder the server can reach, as public mail providers' certificates do. For a mail server certified by a private CA, give the server process that CA and publish its CRL: the server reads OpenSSL's `SSL_CERT_FILE` (a bundle that replaces the default one, so it must hold the system roots as well, for example `/etc/ssl/certs/ca-certificates.crt` with the CA appended). Mount the bundle read-only into the server container and set the variable. **Send test message** names what failed, including an untrusted certificate or a revocation list it could not reach.

Without SMTP, or without a verified address, recovery is the deployment operator's. Administrators cannot issue a reset for someone else, so an Administrator cannot take over another account (spec 5.3, owner decision OD13). The operator copies the account ID from that account's row in Settings → Accounts, then runs:

```bash
kubectl -n harness exec deploy/harness-server -c server -- \
  dotnet /app/Harness.Server.dll --recover-account --target <account-id>
```

It ends the account's sessions, revokes its old password and outstanding links, records an audit event, and prints a one-time link valid for an hour. The link also works for a disabled account: the password is set, the page tells its holder that the account is disabled and that an Administrator can reactivate it, and sign-in stays refused until then. Pass the link to its owner over a channel you trust. Each owner changes their own password on their Account page.

## Cloak user id

Account → Profile and security → **Cloak user id** (owner decision 2026-11-15) is each person's own Cloak account user id. Harness uses this to recognise you in group channels; your statements there then carry owner authority for memory, as in a private chat with your agent (see [multi-user channels](channels.md#multi-user-channels)). Without it, you are a participant of a group channel like anyone else.

- **Format.** A Cloak user id is a UUID: 32 hexadecimal digits, entered with or without hyphens (8-4-4-4-12), in any case, with surrounding spaces trimmed. It is stored as Cloak compares ids: lowercase, without hyphens (`users.cloak_user_id`, schema 41). Anything else is refused (`400 cloak_user_id_invalid`).
- **One account each.** An id belongs to at most one account of the Harness instance (`409 cloak_user_id_taken` for a second one). Saving the field empty removes it, which frees it for another account.
- **A password check.** It gives that Cloak user the account's authority over memory in group channels, so saving it needs a password confirmed in the last five minutes, like the recovery address. The account audit records `account.cloak_user_id` with whether it was set or removed, never the id itself.
- **For all bindings.** It is one setting per account and applies to every Cloak binding the account owns. A message counts as the owner's when its sender's native user id, compared without hyphens and case, equals it (`harness_memory_evidence_provenance` compares it for a Cloak binding's owner). Other channel types are a different id namespace and never match.

The routes are `GET /api/me` (`cloakUserId`) and `PUT /api/account/cloak-user-id` ([API](api.md#accounts-and-sessions)). Deleting the account removes it with the account row.

## Settlement

The account's state, the end of its sessions and a row in `account_lifecycle_settlements` commit together, so the account is denied from
that moment whatever happens next. Settlement then runs in this order, and repeats until everything has ended:

1. **Server**: runs (a subagent's child run is a run), background jobs, terminals, project analyses. Messages that were waiting to be sent
   (the [message queue](api.md#the-message-queue), and steering not yet delivered) are discarded with the runs they waited behind: none
   becomes a turn, and a reactivated account sends nothing it queued before. Their staged files stay staged.
2. **Device**: new work is fenced and work connections close. A disabled device keeps its maintenance connection; a deleted account's
   registrations are revoked. `DeviceJobSupervisor` ends the account's device jobs from their rows.
3. **Provider**: background model calls, compaction and media compression in this process, which settlement then waits for (each such piece of work enters its fence and then rechecks the account before any provider or data work, so one chosen just before the disablement is refused); that account's live MCP sessions (a demotion leaves them, since a User still consumes shared servers; no new one opens for an account that is not active); pending elicitations. A pending native sign-in has already ended with its session.
4. **Channel**: bindings suspend and unsent delivery settles, as `ChannelRouteLifecycle` does for any closed route.
5. **Pod**: the owner's Pod is deleted by its exact UID, live work or not. It counts as stopped only with the proof spec 13 requires.

An Administrator's request gives the first pass ten seconds; `AccountLifecycleWorker` owns the rest, and resumes after a restart.
The worker also adopts an account put in `disabled` or `deleting` by anything other than the server, and reopens a settled account if
work appears on it after a late admission.

`GET /api/admin/accounts` shows each account's `settlement`: a `phase` and a bounded `blocker`, never private detail. A deletion whose
account row the purge already removed (step 4 below) stays listed until it completes, as `{ id, removed: true, state: "deleting",
settlement }` with no name, so a blocker in its file phase is still visible. Settings → Accounts rereads the list every five
seconds while any entry is still settling and the page is visible, so a finished disablement or deletion shows without a reload.

| Blocker | Meaning | What to do |
|---|---|---|
| `runtime_quarantined`, `runtime_unavailable`, `runtime_draining` | The Pod's end is not proved. | Wait; if a node is partitioned, fence it. There is no force-and-replace path ([Execution](execution.md)). |
| `runs_active`, `jobs_active`, `job_process_unsettled`, `subagents_unsettled` | Rows have not reached a terminal state yet. | Usually seconds. A long wait points to a stuck worker: check server logs. |
| `device_calls_active` | A device call is still open. | Ends when its connection closes. |
| `background_work_live` | Background work in this process (a curator, skill learning, goal ledger, compaction or media call) was cancelled but has not ended within five seconds. | Usually the next pass. A long wait points to a call that ignores cancellation: check server logs. |
| `terminals_unsettled`, `mcp_closing` | A project terminal's or MCP session's close did not finish within five seconds, or could not be confirmed. | Retried; the close goes on by itself. |
| `channel_sending`, `voice_playing` | A send is inside its lease. | Ends with the lease, as sent or as unknown. |
| `run_still_finishing`, `browser_cleanup_unconfirmed` | A run or a browser in this process has not let go. | Retried. |
| `project_share_unavailable`, `share_still_mounted` | A remote project's share cannot be unmounted. | Fix the share or the storage helper. |
| `storage_unavailable` | The backing store is not mounted, or refused a removal. | Fix the mount or permissions. An absent tree on the wrong disk proves nothing, so it is never taken as deleted. |
| `database_unavailable`, `kubernetes_unavailable`, `settlement_timed_out`, `settlement_failed` | An attempt failed. | Retried with backoff, up to five minutes apart. Details are in the server log; `settlement_failed` for an unexpected error is logged as a defect. |

Whatever the blocker, the account stays denied and nothing is reassigned to anyone.

## Dispatch

Authority is read live at every boundary, not cached: the run predicate `RunWorker.ExecutionAuthoritySql` includes the account's state,
so each provider request, tool start and frame reads it. A run or job claim holds the account row until it commits, so a disablement
either sees the work it must cancel or commits first and nothing is claimed. Acquiring the owner's runtime checks the account under the same gate the
drain takes. Streams end through `AccountAuthorityRegistry`; a monitor rechecks durable state every three seconds, gives each check two, and closes delivery if a check fails or is late, so an outside change ends a stream within five seconds.

## Deletion

`DELETE /api/admin/accounts/{id}` needs an Administrator, a password verified in the last five minutes, and another usable Administrator; it
answers 202 and a repeat is harmless. There is no way back from `deleting`.

Once settlement finishes, the purge runs under the account's row, serialized with shared-provider removal and channel changes, in the
serving role's own row-level security context (no bypass; foreign-key cascades reach the route tables that role cannot write):

1. Retirement copies are captured and retired while their rows and roots still exist.
2. Agents go one at a time, under the same lease a user's agent deletion takes, with conversations in small transactions.
3. Projects: a local project's directory is removed. A remote project's share is **unmounted and left as it is**: a repository on the user's own share is the user's data.
4. The account row and what remains of its private tables, in one transaction with the move to the next phase. Its [feedback](feedback.md), screenshots and review threads go with the row, and its submissions leave their overview topics; review decisions it made as an Administrator keep no name.
5. The owner's native home (both kinds, credentials, sessions, journals), which refuses until the runtime is proved stopped. Then the tree
   `users/<id>` (agent workspaces, projects, derived media) and control leaves, through descriptors, following no link. It stops if a mount is still inside the tree. The owner's directory, `projects` and any unmounted share points belong to root, so the server removes everything else and asks the storage helper to `rmdir` those; the helper refuses while anything is mounted or left inside.

The phase is durable, so a crash resumes where it stopped and the database half never repeats after it committed.

What stays:

- A **tombstone**: the row in `account_lifecycle_settlements` (identifiers, timestamps, a count of open receipts) and audit events. No username or content.
- **Open attachment retirement receipts** and their private quarantine copies, when a copy could not be proved exact. They outlive the
  account by design, the tombstone counts them, and storage governance keeps visiting their owner.
- **Channel event receipts and route tombstones**, which stop a replay. They hold opaque IDs and expire on their own schedule.
- **Shared configuration** the account created. It was never the account's: `created_by` columns are attribution.

The username becomes available again, under a new identity. A UUID is never reused.

## Retention

The worker sweeps hourly: sessions past their absolute deadline, expired invitations and email verifications, and one-time reset records older than
twice the reset lifetime. Media, capture and staged-file retention stay with their own workers, which visit every account in any state.

Native session, rollout and prompt-history files under each owner's native home go after 30 days, or oldest first past 2 GiB per owner, in any account state. It runs only with that owner's runtime proved stopped, and never touches credentials, configuration or Harness's journals. A native continuation whose file went is rebuilt from settled history. An owner whose Pod never stops is not swept until it does.

## Restoring a database

See [Setup](setup.md#restoring-a-database).
