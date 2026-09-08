# Expanded media_view previews

Task: Show the exact viewed image/video when a successful media_view bubble is expanded.

Invariants: preview comes from the same immutable validated bytes as native input; atomically commit preview and tool success; no workspace reread, transcript reinjection, generated attachment, or channel delivery. Owner-scoped lazy metadata/content fetch. Keep native model inputs transient; UI snapshots persist with tool history and cascade on deletion. Historical no-snapshot calls show unavailable. Unsupported browser codecs offer original-byte download.

Decision: one bounded one-to-one tool_media_previews table; existing tool completion SQL owns atomicity. Small metadata endpoint avoids blob reads on collapse/listing. Existing image_generate preview remains intact. No new service, cache, transcoding, or content-deduplication system.

Completed: storage/migration, snapshot propagation and atomic persistence, owner-scoped endpoints, lazy image/video UI, download fallback, and documentation. Independent read-only design review found no blocker.

Verification: focused preview tests passed 19/19, including exact PNG/MP4/WebM snapshots after workspace mutation, rollback on invalid insertion, owner isolation, ranges, download, cascade, no message attachments, and no provider callback snapshot. Web tests passed 264/264; TypeScript/Vite production build passed. Chromium smoke passed collapsed lazy loading, image decode, WebM playback without autoplay, historical unavailable state, decode fallback, and cancellation on collapse. Used the installed Chromium 1234 executable explicitly because the local Playwright prerelease expected an uncached revision; no browser installation was needed.

Resource decision: reuse the validated bytes and existing completion round trip; no extra provider request or model-context payload. Closed bubbles fetch nothing; metadata avoids reading stored content. Playback range responses currently materialize one bounded (at most 10 MiB) snapshot per request. No measured provider-token or latency claim.

Final verification: full backend suite passed 1922/1922 with isolated PostgreSQL via scripts/with-kubernetes-test-postgres dotnet test --solution Harness.slnx --no-build (3m40s). dotnet format Harness.slnx --verify-no-changes --no-restore and git diff --check passed. Server build passed without warnings/errors. No pending implementation tasks. No deployment or live provider inference performed.
