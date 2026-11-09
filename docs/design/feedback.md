# Feedback (design)

Status: **implemented** on branch `audit2/feedback` (schema version 10, not yet released): sections 1 to 6. The as-built record,
evidence and deviations are in `review/feedback/implementation.md`; the user contract is [`docs/feedback.md`](../feedback.md) and the
routes are in [`docs/api.md#feedback`](../api.md#feedback). Section 7 is a **proposal for owner approval** (curation of each
submission by a model), not built. Owner decisions are marked **(owner)**.

## 1. What it does

A **Feedback** button, the right-most item of the header on every page **(owner)**, opens a modal dialog (not another view)
**(owner)**. The user picks a category, writes the feedback, optionally adds PNG screenshots (paste, drop, choose files, or *Take
screenshot* of Harness without the dialog) **(owner)**, keeps or removes the diagnostic details, and sends it. Administrators list,
read and triage every submission **(owner)**; submitters see their own and its status.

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
| Rate | 10 submissions per account in any 10 minutes | Room for a burst of genuine reports. Counted in the database under a per-account transaction lock, so it holds across restarts and replicas and concurrent requests cannot pass it. Worst case 160 MB of screenshots per account per 10 minutes; a storage budget is an open owner decision. |
| Status | `new`, `triaged`, `planned`, `done`, `declined`, `duplicate`; any to any, Administrators only | **(owner)**. Triage is not a strict workflow. |
| Duplicate | `duplicate` needs `duplicate_of` naming another submission that is not itself a duplicate; other statuses clear it | No chains, hence no cycles (each link's target was a non-duplicate when linked; updates are serialized by one transaction lock). If the original is deleted (its submitter's account), the link becomes null and the status stays: an honest "duplicate of something gone". |
| Note | ≤ 4,000 characters, Administrators only, not shown to the submitter | A triage note may name other accounts' reports. Telling the submitter something is a separate, later feature (owner decision). |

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
unchanged CSP, asks no permission, works on phones, and captures nothing outside Harness. Two Harness-specific steps close its gaps:
each inline SVG icon is painted onto a `<canvas>` of the same size in html2canvas's clone (paths and rounded rectangles with their
computed fill, stroke, width, caps and joins, which is all Harness icons use), and screen-reader-only text and unfocused skip links
are left out, as the screen does. The library is pinned, bundled (no CDN) and loaded on first use, so the entry bundle does not grow
(a separate 199 KB / 47 KB chunk; the smoke asserts it). Its last release is from 2022: no known issue applies to Harness's CSS (no
`oklch`, `color()` or `color-mix`), and a CSS feature it cannot draw degrades fidelity, not safety. A second path is not justified:
nothing essential failed to render. Relaxing the CSP (for example `img-src blob:`) was not needed and is not proposed.

Behaviour: the dialog gets a class that hides it and makes its backdrop transparent, two frames pass, the page is rendered at the
device pixel ratio leaving out the dialog, the class is removed. A PNG over 1 MB is scaled by √(1 MB / size) × 0.95 (at most 0.9) and
re-encoded, up to eight times; it stays PNG. Thumbnails in the dialog are drawn onto canvases from `createImageBitmap`, because the
CSP admits no `blob:` image; the Administrator's view loads screenshots from their authorized same-origin route.

## 4. Storage (schema 10)

`FeedbackSchema.Sql` (`src/Harness.Server/Feedback/FeedbackSchema.cs`), applied after schema 9's step:

- `feedback`: `id`, `owner_user_id` (the submitter; `ON DELETE CASCADE`), `category`, `body`, `context jsonb` (nullable), `status`
  (default `new`), `duplicate_of` (self-reference, `ON DELETE SET NULL`), `admin_note`, `status_changed_by` (`ON DELETE SET NULL`),
  `status_changed_at`, `revision` (optimistic concurrency), `created_at`, `updated_at`; checks for every bound above; indexes for the
  submitter's list, the global list and the duplicate link.
- `feedback_screenshots`: `id`, `feedback_id` (`ON DELETE CASCADE`), `ordinal` 0–15 unique per feedback, `width`, `height`,
  `byte_length` ≤ 1 MiB, `content bytea` (storage `EXTERNAL`: PNG does not compress further).

Screenshots are stored in the database, not the managed attachment store: an attachment row requires an agent, a conversation and a
workspace path (`message_attachments`), and a screenshot belongs to none of them (S2: the existing store does not fit the contract).

Row-level security (`RowLevelSecurity.FeedbackTables`) uses the existing owner setting plus an Administrator predicate read from
`users` (role `Administrator`, state `active`): `feedback` read = own or Administrator; insert = own; update = Administrator; no
delete policy. `feedback_screenshots` read follows the feedback's visibility; insert only into one's own feedback. The routes apply
the same role gate first; the database is the backstop, so a demoted or disabled Administrator's transaction sees no one else's.

Account deletion (`AccountPurge`, last step) deletes the account row in its own owner transaction; the cascade removes its feedback
and screenshots (referential actions are not subject to row security), clears links to it and the status-changer reference.

Down-migration: `SchemaVersionTenPostgreSqlTests.RestoreSchemaNineSql` drops both tables.

## 5. Web

- `FeedbackProvider` (in the App, inside the session boundary) owns the draft for the page session, the dialog and an Administrator's
  count of `new` submissions (polled once a minute while visible with the existing `pollWhileVisible`, and after a submission or a
  triage save; no new socket protocol). The draft is cleared by sending or by *Discard draft* (confirmed); closing keeps it and the
  button's name becomes "Feedback (draft saved)"; signing out unmounts it.
- The dialog uses the app's `Dialog` primitive (native modal `<dialog>`: inert page, focus inside, Escape and backdrop close, focus
  returns to the button). Visible labels, a category radio group, errors linked by `aria-describedby` and marked `aria-invalid`, a
  polite status for added and removed screenshots. The button keeps its accessible name when its label is hidden (below 1600 px wide).
- Account → Feedback lists one's own submissions; Settings → Feedback (Administrators; the existing Settings sections are where
  instance administration lives) lists all with category and status filters, a detail with a screenshot viewer, and the triage form
  (status, duplicate-of chosen from the loaded list, note). The Settings header entry and section show the count of new submissions.

## 6. Tests

Server: `FeedbackContractTests` (PNG, sizes, count, total, body, category, context), `FeedbackPostgreSqlTests` (ownership and
Administrator access through the API and directly under row-level security, limits over HTTP, status and duplicate rules, revision
conflicts, the rate limit under concurrency, account deletion), `SchemaVersionTenPostgreSqlTests` (in-place migration equals a fresh
schema, policies included; down-SQL), `EndpointClassificationTests`, `RowLevelSecurityPostgreSqlTests`. Web: `feedback.test.ts`;
`scripts/test-feedback.mjs` (`npm run test:feedback`) under the production CSP.

## 7. Proposal: curating each submission (for owner approval; not built)

**Goal.** When feedback arrives, a model call prepares it for the Administrator: a title and summary, a suggested category, likely
duplicates among existing feedback, an assessment of whether it is actionable, and research notes. It suggests; it never changes the
submission's status, category or link by itself. An Administrator applies a suggestion with one action.

**Trigger and execution.** The submission transaction also inserts a `feedback_curation_jobs` row (the pattern of
`memory_wiki_passage_jobs` and the skill-learning jobs: `available_at`, `attempts`, `lease_id`, `locked_at`, `last_error`). A hosted
worker claims due jobs with a lease, takes a background slot from `BackgroundProviderLoadGate` (so curation always yields to
foreground chats), calls the provider, writes the result and deletes the job; failures back off exponentially up to a bounded number
of attempts, then stay visible as failed with a *Retry* action for Administrators. An edit to a submission (none exists today) or an
Administrator's *Curate again* re-arms the job.

**Provider.** A new instance default role, **Feedback curator** (`provider_defaults.default_feedback_curator_provider_id`, shared
providers only, like the memory curator), unset by default: no default, no curation. Proposed default for this deployment: the same
provider as the memory curator. **(owner decision)**

**Inputs.**
1. The submission: category, body, context, and its screenshots as image input when the provider supports images (downscaled to the
   model's media limit; otherwise their count and sizes only).
2. Duplicate candidates: an embedding of title-less text (category + body) with the existing default embedding provider, stored per
   submission and fingerprint (`feedback_embeddings`, as the memory index stores vectors), combined with PostgreSQL full-text search
   (`websearch_to_tsquery` over a generated `tsvector`), reciprocal-rank fused like active memory's retrieval: the top 8 among
   non-duplicate submissions, each given to the model as id, date, category, status and its curated summary (or excerpt).
3. Research: by default the Harness documentation index and the guide the context's `view` points at (static, in the image). Web
   Search (the instance Brave tool) only if the owner allows it, with its per-call limits. **(owner decision)**

**Output** (one JSON object validated against a schema; anything else is a failed attempt): `title` (≤ 120 characters), `summary`
(≤ 1,000), `suggestedCategory`, `duplicates` (≤ 5 of `{ id, confidence 0–1, reason ≤ 300 }`, ids only from the candidates given),
`assessment` (`actionable`, `needs_information`, `not_actionable` or `abusive`, with reasons ≤ 600), `questionsForSubmitter` (≤ 3),
`researchNotes` (≤ 2,000), plus the provider, model, fingerprint and token usage of the call.

**Storage** (this would be added to schema 10 while it is unreleased, else as schema 11):
`feedback_curations (feedback_id PK → feedback ON DELETE CASCADE, attempt, status, provider_id, provider_name, model, output jsonb,
error, input_tokens, output_tokens, created_at)`, `feedback_curation_jobs`, `feedback_embeddings`, and a generated `search_vector` on
`feedback`. Row security: curation rows are Administrators' only (the submitter does not see them). The worker reads every account's
feedback for duplicate candidates, so it needs one bounded `SECURITY DEFINER` function returning only the candidate fields above
(fixed search path, not executable by `PUBLIC`, as the existing ones), rather than a bypass role.

**Web.** In the Administrator's detail: the curated title and summary, the assessment, duplicate candidates with *Mark as duplicate
of this*, the suggested category with *Apply*, research notes, and the attempt state with *Curate again*. The list shows curated
titles when present.

**Privacy and cost.** Curation sends the submission, its screenshots and other submissions' summaries to the configured provider;
with a local provider nothing leaves the deployment. Per call: one embedding and one bounded completion (a proposed 4,096-token output
cap); at the submission rate limit, at most 60 calls per account per hour.

**Owner decisions needed:** the provider role and its default; whether research may use Web Search; whether the submitter ever sees
a curated summary or questions; whether to keep curation in schema 10 (if built before release) or ship schema 10 first.
