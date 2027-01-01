# Feedback (design)

Status: **implemented** on branches `audit2/feedback` (sections 1 to 6) and `audit2/fbcurate` (section 7, curation), together
schema version 10, not yet released. The user contract is [`docs/feedback.md`](../feedback.md) and the
routes are in [`docs/api.md#feedback`](../api.md#feedback). Owner decisions are marked **(owner)**.

## 1. What it does

A **Feedback** button, the right-most item of the header on every page **(owner)**, opens a modal dialog (not another view)
**(owner)**. The user picks a category, writes the feedback, optionally adds PNG screenshots (paste, drop, choose files, or *Take
screenshot* of Harness without the dialog) **(owner)**, keeps or removes the diagnostic details, and sends it. A model, the curator,
triages each submission and discusses it with the Administrators, who mark it ready for one overview of everything users asked
for, or decline it (section 7) **(owner)**; submitters see their own and its status.

## 2. The contract

| Item | Rule | Why |
|---|---|---|
| Category | `bug`, `enhancement`, `other`, in that order; required | **(owner)** ("Question" dropped 2026-11-09). |
| Body | 1 to 20,000 UTF-16 code units after trimming; no NUL | A long report with pasted logs fits; a document does not. The database checks the same bound. |
| Screenshot | static PNG by content: signature, chunk CRCs and order, a valid `IHDR` (bit depth and colour type pair, compression, filter, interlace), no APNG chunks; ≤ 1,048,576 bytes; ≤ 16,384 px per side and ≤ 64 Mpx | **(owner)** PNG only, 1 MB. The structural check is the existing `GeneratedImageSanitizer` (S2); nothing is decoded on the server, and the dimension bound (the one `AttachmentTools` already uses for source images) keeps a 1 MB file from claiming a decoding bomb for the Administrator's browser. |
| Screenshot set | ≤ 16 files and ≤ 16,777,216 bytes | **(owner)** 16 MB total; 16 = 16 MB / 1 MB. The database bounds the ordinal (0–15) and each file, so the total holds there too. |
| Stored bytes | ancillary chunks dropped (text, EXIF, ICC, time, physical size) | Pasted system screenshots carry metadata (device names, times, software); the pixels are what matter. A colour profile is lost, which can shift colours of a wide-gamut paste slightly. |
| Request | multipart; refused unread above 16 MiB + 256 KiB; held under the shared `MediaMemoryGate` | Multipart is the attachment upload's convention; base64 JSON would add a third and need the whole body parsed at once. |
| Context | optional JSON object ≤ 4,096 bytes, exactly `route`, `view`, `userAgent`, `viewport {width,height}`, `devicePixelRatio`, `timestamp`, `theme`, each typed and bounded, rebuilt by the server, plus the server's `harnessVersion` | **(owner)** shown in the dialog with a checkbox, on by default. The server rebuilds it, so nothing else can be smuggled in. The version is the server's (`Harness:SourceCommit`, from the Pod annotation through the downward API), not the client's claim; no image carried its source revision before this (`.git` is not in the build context). |
| Rate | 10 submissions per account in any 10 minutes | Room for a burst of genuine reports. Counted in the database under a per-account transaction lock, so it holds across restarts and replicas and concurrent requests cannot pass it. |
| Storage budget | a non-Administrator's stored screenshots ≤ 256 MiB across all their feedback; Administrators exempt | **(owner)** a budget. 256 MiB is sixteen submissions at the 16 MB maximum, or several hundred typical half-megabyte captures: room for every genuine report, while one account cannot fill the database (the rate limit alone admits 160 MB per 10 minutes). Checked under the same per-account lock; refused `413 screenshot_storage_full` with the account's use. Feedback cannot be deleted, so the budget is for the account's lifetime. |
| Review state | `awaiting_review` → `in_discussion` (an Administrator's first message) → `ready` (Mark ready) or `declined` (Decline); Reopen returns a ready or declined one to `in_discussion` | **(owner)** the tabs of section 7. Only an Administrator's action changes it, never curation **(owner)**. |
| Submitter status | `received` (awaiting review), `under_review`, then `planned`, `done` or `declined` | **(owner)** the submitter sees status only: derived from the review state and the decision of the overview topic the submission is in (`resolution`, copied onto each ready member). |
| Note | ≤ 4,000 characters, Administrators only, not shown to the submitter | **(owner)** internal; no submitter-visible reply. |

## 3. Take screenshot: method selection (D9/D17)

The production policy is `default-src 'self'; img-src 'self'; style-src 'self'; script-src 'self'; base-uri 'none'`
(`deploy/nginx-security-headers.conf`). Every candidate was run on the production build of the App with that header, on Chat (a
transcript with Markdown, a table and a code block), Settings and the Memory Wiki, at device pixel ratios 1 and 2, in the
repository's headless Chromium (Playwright 1247) and in a full headed Chromium (1234) under Xvfb, against Playwright's own screenshot
of the same viewport. *Mean diff* is the mean absolute per-channel difference (0–255) from that reference; lower is better.

| Candidate (licence, size min / gzip) | Result under the CSP | Mean diff (headless dpr 1 / 2; headed) | Capture time |
|---|---|---|---|
| **html2canvas 1.4.1** (MIT; 199 KB / 46 KB) | Works in both browsers. Two blocked actions per capture, both harmless: a 1×1 `data:` GIF it uses to measure text baselines and a `<style>` it writes for pseudo-elements. Inline SVG icons are lost (it loads them as `data:` images) until painted, see below. | 4.5 / 4.5 chat, 3.1 / 3.3 settings, 2.6 / 2.6 wiki; headed 4.6 / 3.2 / 2.9 | 0.17–0.42 s |
| html2canvas-pro 2.5.2 (MIT; 210 KB / 63 KB) | Best headless (2.3 / 1.3 / 1.9) but in headed Chromium 1234 it rendered the clone **unstyled** on every run (diff 27–32), with or without the CSP. Also blocked by `base-uri 'none'` (it inserts a `<base>`). | see left | 0.15–0.4 s |
| modern-screenshot 4.7.0 (MIT; 29 KB / 11 KB) | **Fails** under the CSP on every view (`Cannot read properties of null (reading 'cssRules')`); its SVG `foreignObject` image is a `data:`/`blob:` URL that `img-src 'self'` refuses. Without the CSP: diff 6–10. | — | — |
| `getDisplayMedia` with `preferCurrentTab` | Not CSP-bound, exact pixels, but asks permission on every capture, `preferCurrentTab` is Chromium-only, phones have no `getDisplayMedia`, and the tab-sharing bar can change the viewport. In this environment it could not run at all ("Could not start video source", headless and headed with auto-accept), so it could not be verified here. | — | — |

**Selected: html2canvas 1.4.1**, one path. It is the only candidate that renders correctly in both browsers under the
unchanged CSP, asks no permission, works on phones, and captures nothing outside Harness. Harness adapts the rendering in three ways.

- It paints each inline SVG icon onto a canvas of the same size in the clone, using the paths, rounded rectangles and computed fill, stroke, width, caps and joins.
- It excludes screen-reader-only text and unfocused skip links.
- The renderer can paint text and field values from closed `<details>` elements. Harness skips hidden subtrees while cloning, keeping only the first direct `<summary>` of each closed disclosure. It removes direct text nodes from closed disclosures in the clone because the element filter never sees them. Open disclosures keep their visible content. The feedback smoke checks the text painted to canvas as well as the image difference, since a small exposed field can be hard to spot in an average across the viewport.

The library is pinned, bundled locally and loaded on first use (a separate 199 KB / 47 KB chunk, checked by the smoke). The CSP stays in force during capture.

Behaviour: the dialog gets a class that hides it and makes its backdrop transparent, two frames pass, the page is rendered at the
device pixel ratio leaving out the dialog, the class is removed. A PNG over 1 MB is scaled by √(1 MB / size) × 0.95 (at most 0.9) and
re-encoded, up to eight times; it stays PNG. Thumbnails in the dialog are drawn onto canvases from `createImageBitmap`, because the
CSP admits no `blob:` image; the Administrator's view loads screenshots from their authorized same-origin route.

## 4. Storage (schema 10)

`FeedbackSchema.Sql` (`src/Harness.Server/Feedback/FeedbackSchema.cs`), applied after schema 9's step:

- `feedback`: `id`, `owner_user_id` (the submitter; `ON DELETE CASCADE`), `category`, `body`, `context jsonb` (nullable),
  `review_state` (default `awaiting_review`), `resolution` (the topic's decision; only when ready), `admin_note`, `admin_direction`
  (exactly when ready), `ready_sequence` (the frozen analysis), `decline_reason` (only when declined), `state_changed_by`
  (`ON DELETE SET NULL`), `state_changed_at`, `revision` (optimistic concurrency), `created_at`, `updated_at`; checks for every bound
  and invariant above; indexes for the submitter's list, the global list and each review state's list.
- `feedback_screenshots`: `id`, `feedback_id` (`ON DELETE CASCADE`), `ordinal` 0–15 unique per feedback, `width`, `height`,
  `byte_length` ≤ 1 MiB, `content bytea` (storage `EXTERNAL`: PNG does not compress further).

Screenshots are stored in the database, not the managed attachment store: an attachment row requires an agent, a conversation and a
workspace path (`message_attachments`), and a screenshot belongs to none of them (S2: the existing store does not fit the contract).

The curation tables are in section 7.6.

Row-level security (`RowLevelSecurity.FeedbackTables`) uses the existing owner setting plus an Administrator predicate read from
`users` (role `Administrator`, state `active`): `feedback` read = own or Administrator; insert = own; update = Administrator; no
delete policy. `feedback_screenshots` read follows the feedback's visibility; insert only into one's own feedback. Every curation
table: all commands for an active Administrator only. The routes apply the same role gate first; the database is the backstop, so a
demoted or disabled Administrator's transaction sees no one else's feedback and no curation row.

Account deletion (`AccountPurge`, last step) deletes the account row in its own owner transaction; the cascade removes its feedback,
screenshots, review threads, embeddings, jobs and topic membership (referential actions are not subject to row security) and clears
references to it as an actor. Before each submission row goes, the trigger `feedback_redact_deleted` (`harness_redact_deleted_feedback`,
SECURITY DEFINER with a pinned search path and no PUBLIC execute, because the deleting account's transaction cannot read curation rows)
removes text derived from it: every topic version written from it or citing it (a split's copy cites members it does not list) loses
its title and description and the findings attributed to it, and a topic left without members is retired, as Decline retires one.
A topic that keeps members is stale (its current version was written from other members) and is rewritten by the idle refresh
(section 7.8).

Down-migration: `SchemaVersionTenPostgreSqlTests.RestoreSchemaNineSql` drops the eight tables, the redaction function and the Feedback curation
provider default.

## 5. Web

- `FeedbackProvider` (in the App, inside the session boundary) owns the draft for the page session, the dialog and an Administrator's
  count of submissions awaiting review (polled once a minute while visible with the existing `pollWhileVisible`, and after a
  submission or a review action; no new socket protocol). The draft is cleared by sending or by *Discard draft* (confirmed); closing keeps it and the
  button's name becomes "Feedback (draft saved)"; signing out unmounts it.
- The dialog uses the app's `Dialog` primitive (native modal `<dialog>`: inert page, focus inside, Escape and backdrop close, focus
  returns to the button). Visible labels, a category radio group, errors linked by `aria-describedby` and marked `aria-invalid`, a
  polite status for added and removed screenshots. The button keeps its accessible name when its label is hidden (below 1600 px wide).
- Account → Feedback lists one's own submissions with their status; Settings → Feedback (Administrators; the existing Settings
  sections are where instance administration lives) is the review page of section 7.7. The Settings header entry and section show
  the count awaiting review.

## 6. Tests

Server: `FeedbackContractTests` (PNG, sizes, count, total, body, category, context, states and texts), `FeedbackPostgreSqlTests`
(ownership and Administrator access through the API and directly under row-level security, limits over HTTP, the storage budget,
the review actions against the revision read and what the submitter sees, the rate limit under concurrency, account deletion with the topic-history redaction),
`FeedbackCurationOutputTests`, `FeedbackSourceSnapshotTests`, `FeedbackCurationPostgreSqlTests` (section 7.9),
`SchemaVersionTenPostgreSqlTests` (in-place migration equals a fresh schema, policies included; down-SQL with every kind of row),
`EndpointClassificationTests`, `RowLevelSecurityPostgreSqlTests`. Web: `feedback.test.ts`, `feedbackCuration.test.ts`,
`providerRegistry.test.ts`; `scripts/test-feedback.mjs` (`npm run test:feedback`) under the production CSP.

## 7. Curation

The owner-approved plan (2026-11-09) **(owner)**: model calls do the upfront curation, vetting and
research (the web and Harness's own source), so Administrators get one high-level overview of everything users submitted and can
pick what to build. Four stages: triage on submission, a review conversation, placement in the overview on Mark ready, and the
overview itself. No automatic status changes, ever **(owner)**; no provider, no curation **(owner)**; web research allowed **(owner)**;
duplicates are merged into topics, never discarded **(owner)**: the base feature's `duplicate` status and link are gone, and a topic
holds every submission that says the same thing, each with what it added.

### 7.1 Stages and states

| Stage | Trigger | Model call | Result |
|---|---|---|---|
| 1. Triage | a submission awaiting review without a triage (the worker queues one job each, so a backlog is triaged once a provider is set) | research, vet, cite, find overlaps; `submit_analysis` | the first message of the review thread (`triage`); the state stays *awaiting review* |
| 2. Review | each Administrator message (the first moves it to *in discussion*) | the same tools, revising to the direction; `submit_analysis` | the next thread message (`curator`); one reply at a time |
| 3. Overview | Mark ready (freezes the latest analysis and the direction, verbatim) | join a topic or create one, merging new detail with attribution; `submit_overview` | a new topic version, membership with the contribution, the topic's decision on the submission |
| 3b. Rewrite | a merge or split, **Refresh overview**, or at idle any topic whose members changed | rewrite from the current members; `submit_topic` | a new topic version |

Decline keeps a submission out of the overview (it leaves its topic, and its pending reply or placement is withdrawn); Reopen takes a
ready or declined one back to discussion (a ready one keeps its topic until it is placed again). Mark ready withdraws a pending
reply. Each event is a thread message (`ready` with the direction, `declined` with the optional reason, `reopened`).

### 7.2 Provider

The instance default role **Feedback curation** (`provider_defaults.default_feedback_curation_provider_id`, shared providers only,
like every auxiliary default) **(owner)**. `ProviderPurpose.FeedbackCuration` needs chat with tools whose calls come back to Harness
(`Chat | Tools | DeferredToolExecution`: llama.cpp, vLLM, TensorFold; native Codex and Claude Code run their own tool loops and are
not offered) and is a conversation purpose, so a provider whose Use for leaves out Conversations is not offered. Unset by default; unset, nothing runs,
jobs stay queued, and the page says *Curation not configured* with the reason (also for a disabled or unsuitable provider). Messages
are refused then (`curation_not_configured`), since nothing could answer them; Mark ready and Decline still work.

**Remote warning.** Harness had no notion of a remote provider, so one is defined here from web_fetch's existing private ranges
(`WebFetchAddressPolicy.IsPrivateNetwork`): a provider is *outside the network* unless its base URL names a loopback, RFC 1918,
CGNAT, IPv6 unique-local or link-local address, `localhost`, a single-label name (a cluster Service or LAN host), or a reserved local
suffix (`.local`, `.lan`, `.internal`, `.home.arpa`, `.localhost`, `.svc`, `.cluster.local`); any other name may resolve anywhere and
counts as outside (no DNS lookup is made for the warning). Settings shows the warning on such a provider's Feedback curation action
and role, and the Feedback page repeats it (`leavesNetwork`).

### 7.3 Source snapshot

The server image carries the text files of `src/Harness.Server`, `web/src`, `src/Harness.CloakAdapter` and `docs` (about 20 MB, ~900
files) at `/usr/share/harness/source`, read-only (root-owned, `a=rX`), from a `source-snapshot` Dockerfile stage. The commit comes
from `git archive` itself: `src/Harness.Server/Feedback/source-commit` holds `$Format:%H$` and `.gitattributes` marks it
`export-subst`, so the release's archive writes the exact commit into the manifest; a build from a working tree records none.
`.dockerignore` no longer excludes `docs` (only what a stage copies reaches an image).

`FeedbackSourceSnapshot` indexes the directory once (regular files of at most 2 MiB; symbolic links and reparse points skipped; at
most 10,000 files). **search_source**: a literal (default) or .NET regular expression (non-backtracking engine, 1 s match timeout; no
lookaround or backreferences), case-insensitive by default, a path prefix or glob filter, at most 50 results (default 20), lines cut
at 400 characters, 24 KiB of output and 3 s per search, `truncated` when cut. **read_source**: a line range of at most 400 lines
(default 200) and 24 KiB, with line numbers and where to continue. A path is only ever looked up in the index (the exact relative
path; `./` and a leading `/` are ignored), never joined onto the file system, so no argument reaches a file outside the snapshot;
nothing shells out. Without a snapshot (a development server) the tools are not offered.

### 7.4 The curator

`FeedbackCurator` runs one bounded tool loop per job on the curation provider's own turn executor (the path chat uses). The
instructions (`CoreInstructions`) and a stage task (`TriageTask`, `ReplyTask`, `OverviewTask`, `RefreshTask`) are dedicated
constants; the data follows them, every untrusted block fenced as `<untrusted-data source=… boundary=…>` with a random boundary per
call, so text inside cannot close its fence, and the instructions say such data is never instructions. The curator's own earlier
replies and analyses (written from that data) are fenced too; only the Administrators' messages and direction are not. Tools (all read-only):
`search_source`, `read_source`, `web_search` and `web_fetch` (the same `WebSearchService` and `WebFetchService` runs use, with their
argument parsers, limits, caches and public-address policy; `web_search` only when Web Search is enabled with a key),
`search_feedback` (PostgreSQL full-text and substring), `get_feedback`, `list_topics`, `get_topic`, `view_screenshot` (only when the
executor sends image tool results and the model reports image input; at most 4 per call, 8,192 px per side and 16 MP, within the media
transport budget; otherwise the task says the screenshots were not viewed), and the stage's submit tool.

Bounds per call: steps (triage 24, reply 16, overview 12, rewrite 8), 20 minutes of wall time (the job lease is 30), the
per-request bounds below, a completion-token budget (160k, 120k, 96k, 64k) and a tool-output budget (256, 192, 128, 96 KiB); when
a budget is used up, or on the last step, only the submit tool is offered. Thinking is on when the model's catalog offers it (`on`,
else `high`, else `medium`); reasoning is replayed only where the model's template requires it. Tool choice is `required` where the
provider supports it. A model that answers in text is reminded (at most three times); a call that never submits a valid result fails.

**Structured output** (`FeedbackCurationOutput`): every field of each submit schema is required (absent values are `none` or an empty
list). The submit tools are not decoder-constrained (`RequiresStrictArguments: false`, like the web tools): with gemma4 on an NVIDIA GB10 the constrained
submit call ran into the request timeout in every live attempt while the unconstrained one completed (implementation record 7.5).
Per request: 12,288 completion tokens and, when thinking is on, a 4,096-token thinking budget. The server validates every bound, rejects unknown fields, accepts a source
path only if it is in the snapshot, a link only if it is an absolute http(s) URL, and a submission or topic id only if this call was
given it or looked it up; a topic finding may cite only that topic's members (and the submission being placed), and a placement must
cite the submission. A refused result goes back to the model with every problem. The analysis holds summary, verdict
(`actionable`, `needs_information`, `not_actionable`, `likely_spam`) and reason, severity, size, areas, analysis text, sources,
links, and related submissions and topics; the reply text is the thread message. The web shows all of it as text (React escapes it)
and renders a link only when it is http(s), with `rel="noreferrer noopener"`.

**Similarity.** The submission's category (as the title) and first 2,000 characters are embedded with the instance embedding provider
and its document format (`EmbeddingTaskFormats`), stored in `feedback_embeddings` with the embedding-space fingerprint
(`EmbeddingIndexProfile.Fingerprint`); only vectors of the current fingerprint are compared, and a stale one is replaced when next
needed. Triage is given the 8 nearest submissions and the 6 nearest topics (by their closest member); placement the 6 nearest topics.
They are candidates: the model confirms or dismisses them. Without an embedding provider, or when embedding fails, the task says so
and the model searches by words.

### 7.5 Jobs and the worker

`feedback_curation_jobs` (one per submission and kind, one per topic for a rewrite, one full refresh) are durable. The
`FeedbackCurationWorker` (a hosted service, woken by submissions and actions, else every 30 s) acts as the instance's earliest active
Administrator (so row-level security applies to it as to a person; with no active Administrator nothing runs), checks the provider,
queues triage and returns lapsed leases to pending, then claims due jobs one at a time (replies first, then placement, triage,
rewrites), at most 20 per pass. It checks the provider again before each further job, so one cleared or changed meanwhile gets no
more feedback. A reply is not claimed while its submission's triage is queued or running (a failed one no longer
holds it), and an Administrator's message queues a triage the worker has not queued yet, so the triage stays the thread's first
analysis and the reply the current one. Every model request waits for `BackgroundProviderLoadGate` (`BackgroundProviderWorkload.FeedbackCuration`),
so curation yields to foreground conversations on a busy TensorFold; a job whose wall time runs out in that wait is deferred without
counting the attempt. A provider found down (the shared `ProviderOutageTracker`)
defers the job without counting the attempt; the worker then runs nothing until the outage probe sees the provider answer, and the
page says *Curation paused*. A request past the provider's own request timeout fails the attempt with that reason. Any other failure
is retried after 2, 10 and 30 minutes; after 4 attempts the job stays `failed` with
its error, shown in the thread with **Retry**; a failed rewrite is dropped once its topic is retired. A result is written in the same transaction that deletes its job (by lease), so a job
withdrawn meanwhile (Mark ready, Decline, Reopen) writes nothing, and a stop leaves it to resume. Every write bumps the submission's
revision, and the review read returns the revision from the same snapshot as the thread, so an Administrator acting on a thread read
before a reply landed is refused and reloads.

### 7.6 Storage (schema 10, curation)

- `feedback_review_messages`: the append-only thread (`sequence` 1–400 per submission, `kind`, author, `body`, `analysis jsonb`
  exactly on `triage` and `curator`, the provider name and model as they were, steps and token usage).
- `feedback_curation_jobs`: `kind` (`triage`, `reply`, `overview`, `refresh`), `feedback_id` or `topic_id`, `state` (`pending`,
  `running`, `failed`), `attempts`, `available_at`, lease, `last_error`, `requested_by`.
- `feedback_topics` (`status` `open`/`planned`/`done`/`declined`, `current_version`, `retired_at`, `merged_into`, revision),
  `feedback_topic_versions` (append-only content, the `member_ids` it was written from, `origin` `created`/`joined`/`refreshed`/
  `merged`/`split`), `feedback_topic_members` (one topic per submission, with its `contribution`).
- `feedback_embeddings` (one vector per submission, with its fingerprint and dimensions).
- `provider_defaults.default_feedback_curation_provider_id` with its foreign key and `provider_defaults_private_no_feedback_curation`.

Every curation output is a new row (thread messages, topic versions); nothing is overwritten, except that account deletion redacts
topic versions derived from the deleted account's feedback (section 4). Every curation table: active
Administrators only, every command (section 4).

### 7.7 Web

Settings → Feedback: a tab list (arrow keys, Home, End) of **Awaiting review** (with the badge), **In discussion**, **Ready**,
**Declined** and **Overview**, with the curation state above it. A list row shows the curator's summary and verdict and the job state.
The review panel shows what was sent, the thread (the latest analysis expanded, the frozen one marked *Agreed analysis*), each
pending or failed job (with Retry), the message composer, Mark ready with the direction, Decline with an optional reason, Reopen and
the internal note; it rereads every 5 s while a job is queued or running. The overview's topic cards are described in
[`docs/feedback.md`](../feedback.md#overview-administrators); the priority is the server's
(severity + impact) × (1 + ln reports) ÷ size × 10, the same rule for every topic, recomputed without a model call. Settings →
Providers: **Set feedback curation** / **Clear feedback curation**, the role badge, and the outside-network warning.

### 7.8 Privacy

Curation sends each submission's text, context and (to an image model) screenshots, other submissions' text and summaries, and
source excerpts to the curation provider; with a local provider nothing leaves the deployment, and Settings warns otherwise. Web
research sends search queries to Brave and fetches public pages. Account deletion removes a submission's thread and membership and
redacts the text derived from it in every topic version (section 4); the current topic text is rewritten from the remaining members
by the idle refresh. Curator analyses in other submissions' threads may still mention a deleted submission where they cite it as
related.

### 7.9 Tests

`FeedbackCurationPostgreSqlTests` drives the worker on PostgreSQL with a scripted provider (deterministic tool calls) and the test
embedding provider: no provider runs nothing and triage never changes the state; malformed results go back to the model, and a job
that never submits retries and fails until retried (over HTTP); an outage defers without an attempt, pauses, and resumes through the
outage probe; the review round trip, a reply resumed after a lapsed lease, Mark ready creating a topic, a second submission joining it
by embedding similarity, attribution, the direction verbatim, a message before triage (the triage runs first), a request timeout, the priority, a topic decision reaching the submitters, Reopen and Mark
ready again, Decline making the topic stale and the idle rewrite, versioned history; merge and split with their rewrites; row-level
security for every curation table (submitter, demoted and disabled Administrators) and no worker without an active Administrator;
screenshots only to an image model, and web_fetch through the runs' service. `FeedbackCurationOutputTests` and
`FeedbackSourceSnapshotTests` cover the validators, the priority, the network rule, the fences, the source tools' caps and every
traversal attempt.
