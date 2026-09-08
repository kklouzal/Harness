# media_view consolidation checkpoint

Task: Replace image_view/video_view with one content-detected media_view tool, reduce recurring context overhead, preserve both modalities and resource limits. Do not add speculative audio support or deployment work.

Invariants: one workspace handle/snapshot; content signatures determine MIME and route; fail unsupported modalities before probe/encoding/provider traffic; no discovery calls; preserve image/video validation, payloads, budgets, token accounting, live-media retention/release, and historical receipts.

Decision: one public schema/parser/worker branch. Keep the existing specialized video inspector; image inspection stays direct. No alias catalog or persistence migration: old tool names are historical transcript data, and existing catalog fingerprints reset native continuations. Independent read-only review confirmed these contracts.

Candidates: combine public tool definitions and worker dispatch (selected); provider auto-detection cannot replace the typed image_url/video_url wire contract; generic modality registry and new audio pathways are outside scope. Detect from a small header before allocating the full snapshot, then read the same open handle once; no redundant workspace reads or ffprobe on images.

Completion checks: catalog-byte measurement; implementation; routing, capability, historical-replay and regression tests; build/format/full isolated PostgreSQL test; final review (results below). Preserve the unrelated dynamic-skills specification unchanged.

Implementation: replaced two schemas/parsers/worker branches with one media_view; removed old first-party tool definitions, renamed the shared budget/retention helpers, and retained a specialized VideoMediaReader. Generated-image guidance and current docs now name media_view. Historical replay retains old names without aliases. Header detection gates unsupported modalities before full-snapshot allocation; the completed snapshot is rechecked and feeds the existing image/video validation and payloads.

Measurement: .NET JSON serialization of the actual current catalog versus the exact pre-consolidation image/video descriptors with the unchanged shared path schema: 26 tools / 21,008 bytes before; 25 tools / 20,278 bytes after. Savings: 730 bytes per catalog (3.47%). Viewing declarations including their separating comma: 1,559 bytes -> 829 bytes (46.83%). This is serialized prompt/schema size, not a model-token estimate or GPU/latency claim; media bytes and provider preprocessing are unchanged. No inference/discovery calls were needed for measurement.

Verification checkpoint: build passed (zero warnings/errors), formatting passed, all 259 web tests passed. Full isolated PostgreSQL suite running. Independent review identified an inherited double-Length allocation race in the extracted shared reader; capture the checked length once and retain the incremental growth limit. Added deterministic growth/allocation regression coverage; final build and affected/full verification pending after that fix.

Final-code checkpoint: checked-length allocation race fixed and deterministic growth tests added. First full consolidated suite passed all 1919 tests, zero skipped. Final code builds with zero warnings/errors and passes formatting. Final full suite (including the added reader regression) is running. No deployment or live inference performed.

Completed: final `scripts/with-kubernetes-test-postgres dotnet test --solution Harness.slnx --no-build` passed all 1920 tests, zero failures/skips, in 3m21s. `dotnet build Harness.slnx --no-restore`, `dotnet format Harness.slnx --verify-no-changes --no-restore`, all 259 `web/npm test` cases, and `git diff --check` passed. Requested consolidation, integration, resource-race fix, documentation and verification are complete. Exact model token savings/live inference remain unmeasured; no deployment performed.
