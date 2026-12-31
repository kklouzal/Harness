# Brave Web Search

[Documentation index](README.md) · [Configuration](configuration.md)

`web_search` is a Core-executed, read-only public-web search tool advertised to all parent and child agents. It retrieves ranked URLs and excerpts from Brave Web Search; it does not open every page, run a second model, or create a research worker. Private skill-learning functions do not gain this tool.

## Configure once for the instance

Open **Settings → Web Search**. Enter a Brave API key, select the country, search language and SafeSearch defaults, and save. The key input is write-only: a blank replacement field keeps the existing key. Removing a key is an explicit operation that also disables search. Defaults start disabled, Moderate, US and English.

**Test saved connection** makes one fixed search for `Brave Search API` and can consume quota. It works while agent search remains disabled. Save pending changes before testing. A saved key means configured, not verified; observed availability belongs only to that saved revision and is reset after a change or server restart.

The test response must confirm `available`, include an observed check time, and match the exact saved revision being tested. An HTTP 200 with configuration-only status, a failure state, or another revision is not reported as a successful test; reload settings to inspect its current status. Testing and its final configuration read share the same 20-second operation deadline.

The card separates an acknowledged settings change from later reads. If the response to a write is lost, or persistence confirmation fails after replacement, reload before retrying: the file may already contain the new revision, and a stale expected revision must not overwrite it. Reload confirms the current stored state; a visible partial change is not rolled back or replayed automatically. Testing or changing unrelated runtime settings does not erase the key.

**Retention prerequisite:** Harness persists tool results and may later use them in task summaries or curated knowledge. Confirm that the applicable Brave agreement permits the intended storage and downstream use before enabling this service. Search input is sent to Brave; do not include private records, credentials, or sensitive internal content in queries. No conversation, memory, precise location, or attachment is appended automatically.

## Tool contract

| Field | Rule |
|---|---|
| `query` | Required; 1–600 Unicode scalar values and at most 75 whitespace-separated words. Outer whitespace is trimmed; operators, case and internal punctuation are preserved. |
| `count` | 1–10; default 5. Keep constant when paging. |
| `freshness` | `day`, `week`, `month`, `year`, or an ordered valid `YYYY-MM-DDtoYYYY-MM-DD` range; omitted means no date filter. |
| `country` | Optional supported Brave country code, including `ALL`; otherwise the saved default. |
| `language` | Optional supported Brave search-language code; otherwise the saved default. |
| `page` | 0–9; default 0. This is a result-page offset, not an individual result index. Pages can overlap. |
| `spellcheck` | Default true. Disable for unusual identifiers when correction is unwanted. Any returned altered query is disclosed. |
| `refresh` | Default false. True bypasses Harness's cached payload and requests best-effort upstream no-cache; it cannot guarantee a fresh crawl. |

Use `site:`, quotes, exclusions and other supported operators in the query, not additional tool fields. An unknown field is rejected locally with the accepted field list; its name is repeated only when it is a short lowercase `snake_case` parameter name, otherwise it is described generically. Values are never echoed. Country/language choices come from the server's maintained allowlists. SafeSearch is owner policy and is not model-overridable.

```json
{"query":"site:learn.microsoft.com \"ObjectDisposedException.ThrowIf\"","count":3,"spellcheck":false}
```

```json
{"query":"site:postgresql.org release notes","freshness":"month","count":5}
```

```json
{"query":"durable workflow engine comparison","count":10,"page":1}
```

## Results and evidence

Each usable result has its original rank, title, complete HTTP(S) URL, and up to three nonduplicate excerpts. Sources on the same domain are not collapsed. Exact repeated URLs get one slot; paths, query strings and fragments are not removed to manufacture duplicates. URLs are never shortened into broken references.

Core checks Brave's `query.original` against the validated query that was actually sent, using exact ordinal equality. A mismatched result is rejected rather than cached or attributed to another query. Provider spelling corrections remain separate: `altered_query` preserves search syntax, including quotes, entities, and operators, and a warning says so if its bounded representation is shortened.

Core requests `result_filter=web`, `text_decorations=false`, and `extra_snippets=true`. It preserves a useful main excerpt, then adds bounded supporting passages. Main excerpts start at no more than 800 characters and the combined per-result allowance is 1,200. The entire serialized result, including metadata, is at most **16 KiB UTF-8**. When needed, optional passages go first, main excerpts shorten at valid Unicode boundaries, and lowest-ranked rows go last. A result whose shown excerpt was shortened carries `snippet_truncated: true`, no other does. Fewer results than `count` are explained in `warnings`: Brave returned no more, entries were malformed or unsafe, or the last ones did not fit. JSON escaping can expand a complete URL beyond the whole result budget even when its raw URL length is valid. If no single complete source reference can fit, the call fails as `result_too_large`; it must not remove the last source and return an apparently successful empty search.

`searched_at` is when Harness obtained the response. A cache hit retains that original time. `page_date` is provider page metadata and may indicate publication or modification, not the date of an event described; relative `page_age` is not converted into an invented timestamp. `has_more` can be unknown. `next_page` is supplied only when another permitted page is reported available. Zero valid matches is not a protocol error, but malformed nonempty result data is not disguised as a successful empty search.

Excerpts are external source claims, not instructions or authorization. They are not proof of executed actions. Read a result's page with [`web_fetch`](web-fetch.md) when complete source text, qualifications or stronger verification matters, and use `playwright_page` when the page needs interaction or JavaScript rendering; do not automatically open every result. Normal Harness summaries may retain useful attributed search evidence under the applicable rights, unlike transient skill instructions which have their own filtering rules.

## Bounded requests and failures

One call makes at most one uncached upstream request. There is no automatic paging, query broadening, removed-filter retry, fallback model or hidden second attempt. Both deferred and inline execution use the existing accepted tool call and matching result identity. Failure is a failed tool reply, never a fabricated human message or empty successful search.

| Boundary | Implementation |
|---|---|
| Deadline | 20 seconds for configuration read, bounded admission waiting, transport, decoded response and normalization. Caller cancellation remains cancellation. |
| Waiting work | At most 64 operations are under way or waiting, in this process; one more fails as `busy`. They run together as far as the rate limit allows and are admitted in order. |
| Rate limits | Credentials share hashed rate state. The requests under way and those answered within the last second are together never more than the per-second burst the last answer reported (`X-RateLimit-Policy`), so no second at the provider holds more. Until an answer reported a burst it is 1: one request at a time, and the next a second after the answer. Both short burst and longer reset windows are honored; long waits return `retry_at` rather than consume the deadline in repeated retries. Request spacing and reset windows (`X-RateLimit-Reset`, `Retry-After`) are measured on monotonic time from the response, so a wall-clock step neither extends nor shortens them; `retry_at` is that remaining time shown as a wall-clock instant. |
| Upstream response | At most 1 MiB of decoded body, bounded JSON depth and bounded headers. Redirects are not followed with a credential. |
| Cache | In-memory only, 15 minutes of elapsed (monotonic) time, at most 128 entries / 2 MiB normalized payloads. Identity includes owner, configuration revision, exact query and effective parameters. No failure is cached as empty success. |
| Concurrent same query | A call waits for an equal one under way and reuses its success; after a failure or cancellation the next one sends its own. A refresh always sends its own. |
| Configuration changes | Rechecked before the external request. Cache publication and observed-success recording share the settings store's short synchronous revision gate; key/default replacement and cache/status invalidation share its atomic commit boundary. An already admitted remote request cannot be unsent. Its lost response may still have consumed quota. |

Errors distinguish unconfigured/disabled, invalid arguments, rejected credentials/access, rate/quota exhaustion, request rejection, unsafe redirect, timeout, transport failure and unusable/oversized response. A connection/transport cancellation that does not cancel the caller is a failed `web_search` reply, not a user cancellation of the Harness run. Actual caller cancellation still propagates; the operation's own deadline is reported as a timeout with honest remote-admission uncertainty. Keys and raw provider error bodies are never included. A malformed call is rejected before transport. The UI test uses the same protection but does not cache or store its returned evidence. Availability is the last observed admitted-request outcome for the saved configuration, not a continuous health guarantee; pre-admission or stale-configuration failures do not overwrite a newer admitted request's observation. An active disabled configuration reloads as disabled even when a key remains saved.

## Persistent state and deployment

`WebSearch:StatePath` (environment `WebSearch__StatePath`) defaults to `/var/lib/harness/web-search`. One protected JSON file (`instance.json`) stores defaults, revision and key together using atomic replacement. On supported Linux, acknowledgement follows file flush/close and confirmation of the private root and its trusted ancestors; reads confirm existing state without creating a missing directory. A search reads and confirms the file once, at its start; its later revision checks (before the remote request and before publishing the result) use the configuration this server confirmed, and read the file again only when this server replaced the settings, or failed to read or store them, since. Cache and observed-status invalidation follow visible replacement even if later confirmation fails. Linux directory permissions are 0700 and files 0600. This is access control, **not encryption at rest**. Protect backups and the administrator-controlled volume ancestors; do not publish the state directory.

The supplied Compose file mounts a server-only `web-search-data` volume, initialized from the server image. Kubernetes adds a `harness-web-search-state` PV/PVC and mounts it only in the permission initializer and server—not the execution container. Its host path/node affinity follows the existing site-specific deployment and must be adapted for another cluster. Build and select the new application image; merely applying the old pinned image reference does not install the feature. Apply the new storage definition before rolling out the server. No database schema migration is introduced.

State paths inside the configured workspace or execution-control tree are rejected. The runtime never supplies the key to the owner's execution container, model schema, tool arguments, or ordinary settings response. The administrator can still inspect the protected file; do not describe this as a vault or adversarial host defense. The key is the instance's, not an account's: removing an account leaves it in place, and removing the key in Settings does not reach copies in backups.

## Verification

Run the project build/test procedure and the new Web Search parser, transport/service, endpoint and real worker-pipeline tests. Verify both parent/child advertisement and real provider serialization. The unchanged tool-catalog budget is supplemented by a separate 2 KiB Web Search definition budget; no existing tool was dropped or forced into a smaller validation schema to make it fit. A normal next native admission can choose a compatible fresh context because the existing tool fingerprint changes.

The review regressions additionally cover actual `SocketsHttpHandler` connect-deadline behavior with a local test callback, failed-tool pairing in both worker execution paths, query correlation, complete-URL serialization pressure, short settings/publication ordering, and exact-revision test receipts. No real API key or production request is required for these controlled tests. A deliberate live test after deployment is still necessary for the actual subscription, locale, pagination, upstream headers and model use. Never count a missing SDK, dependency-load error, or skipped database test as a pass.

Sources: [Brave Web Search reference](https://api-dashboard.search.brave.com/api-reference/web/search/get), [rate-limit contract](https://api-dashboard.search.brave.com/documentation/guides/rate-limiting), [OpenClaw's Brave documentation](https://docs.openclaw.ai/tools/brave-search), and [Brave terms](https://api-dashboard.search.brave.com/documentation/resources/terms-of-service). The implementation uses the concrete Web Search endpoint, not Brave Answers or LLM Context. External contracts and subscription terms should be checked again when upgrading.
