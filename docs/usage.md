# Usage

The **Usage** view shows how many tokens each account's model calls used, how fast the providers answered and what the
calls cost, over any range up to 400 days. Every account sees its own usage; an Administrator also sees each account's
and the whole Harness's. Usage holds counts, timings, prices and provider names, never conversation content.

## What is counted

Every model call Harness sends is recorded against the account it ran for, with what it was for:

| Kind | Purposes |
|---|---|
| You (the account's own work) | Chat (including channel conversations), Subagents, Cron jobs, Side questions (`/btw`) |
| System (background work Harness did for the account) | Compaction, Tool output compaction, Skill learning, Dreaming, Memory consolidation, Memory curator, Active memory, Active memory calibration, Feedback curation; also Goal tracking and Goal summaries, for calls recorded before schema version 59 |

Feedback curation counts against the Administrator whose curation provider ran it, not the person who sent the feedback.

One row per call holds: the provider and model as they were then, the outcome (succeeded, failed or cancelled), input,
cached input, cache-write input and output tokens as the provider reported them, and the provider's timings: queue
time, time to first token, prefill and decode duration, prefill and decode tokens per second. Input includes its
cached and cache-write parts. A failed call keeps whatever usage its failure carried (a reply cut off at its output
limit, a refused reply or function submission, a native turn's last reported usage); one with none is counted as a call
with unknown tokens, never as zero.

- **Harness-run providers** (llama.cpp, vLLM, TensorFold): one row per HTTP call, streaming or not. Rates come from the
  provider's own report where it gives one (llama.cpp `timings`, TensorFold's `tensorfold` or `providerone` block, vLLM
  `metrics`), else from the same call's phase durations. Prefill counts only uncached input, so a fully cached prompt has no
  prefill rate.
- **Codex and Claude Code**: one row per native turn with the turn's total usage (a turn can make several model
  requests inside the CLI). They report no timings, so they have no rates.
- **Not counted yet**: embeddings, reranking, speech, image and audio generation.

Recording happens after the call, beside the run's next work, and never changes its result; a run waits for it before its next call and before it ends. If the database refuses or cannot take the row, the
server logs a warning naming the call; the call itself is unaffected.

## Retention

Per-call rows are kept **90 days** and feed the Recent calls table. Each call is also added to an hourly summary per
account, purpose and provider, kept for as long as the account exists, so totals and charts cover any range. Summaries
keep each hour's lowest, highest and mean rate, so a long range shows the per-period range of rates, not percentiles.
Deleting an account deletes its usage. Hour charts are in UTC hours; day and week charts start at local midnight in the
browser's time zone (weeks on Monday). Days and weeks are built from the UTC hour summaries, so in a zone whose offset
is not a whole number of hours (India, for example) the hour that straddles local midnight counts toward the day it
starts in.

## Prices and costs

Each text-generating provider can have four prices in US dollars per million tokens: uncached input, cached input,
cache-write input and output. The Usage view's **Pricing** panel edits them with the provider's own authority: an
Administrator prices shared providers, each person prices their own Codex and Claude Code configurations
(`PUT /api/providers/{id}/pricing`, body `{"pricing": null}` to remove them).

A call's cost is fixed when it is recorded:
`(input − cached − cache write) × input price + cached × cached price + cache write × cache-write price + output × output price`,
divided by a million. Changing a price applies to later calls only. Calls on an unpriced provider, and calls with
unknown tokens, have no cost and are shown as unpriced.

When no call in a period reports tokens or has a price, that measure is absent from the corresponding chart.
A dash in a table marks an unknown measurement. **Unpriced** means no call in the row has a price. An explicit
zero price still displays as zero. For mixed rows, the estimate covers the priced calls and the report shows
how many calls had no price.

## Administrators

The Usage view's **All accounts** table lists every account with its totals for the range, its background (system)
calls and its last call; selecting one opens that account's report, read-only. **Whole Harness** is every account
together. Row-level security enforces this in the database: an account writes and reads only its own usage rows; an
active Administrator also reads everyone's ([architecture](architecture.md#private-data)).

## API

`GET /api/usage`, `GET /api/admin/usage[?user=<id>]` and `GET /api/admin/usage/users` take `from` and `to` (ISO
instants, at most 400 days apart); the first two also take `bucket` (`hour` for at most 7 days, `day`, `week`) and `tz`
(an IANA zone).
