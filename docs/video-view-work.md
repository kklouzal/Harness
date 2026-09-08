# Native video_view implementation checkpoint

Historical checkpoint: the subsequent [media_view consolidation](media-view-work.md) replaces the two public viewing tools while retaining this video path.

Task: Add native workspace video viewing alongside image_view; user selected native video, not extracted image frames.

Invariants: immutable live video bytes; durable receipt only; exact same vLLM message payload for token measurement and generation; preserve unconsumed media through context maintenance; unsupported providers fail before file read; no audio-understanding or every-frame claim; preserve existing image behavior and unrelated dynamic-skills specification.

Decision: vLLM native video_url data URL, separate executor capability. Codex's pinned dynamic output schema has no video variant. Keep provider/model video preprocessing policy; no Harness frame extraction or invented inputVideo protocol. Validate bounded MP4/WebM snapshots with installed ffprobe before submission. Existing visual transport budget applies jointly to images and videos.

Evidence: vLLM v0.27.1 video media, connector, tokenize serving/protocol sources reviewed independently. /tokenize performs multimodal preprocessing. Provider preprocessing may sample video; no universal frame or audio contract inferred.

Completion checks: implementation, decoding/input failure tests, provider projection/context tests, worker persistence/lifetime tests, canonical build/test and final review (completed below). No deployment authorized in this task.

Implementation checkpoint: native video tool, bounded snapshot/probe, capability gate, vLLM projection/token counting, joint media budget, maintenance retention/release, Codex rejection, documentation and synthetic fixtures implemented. Independent review found and resolved original-error masking during cleanup, cancellation callback exception handling, and test environment restoration on failure.

Verification checkpoint: real MP4/WebM tests passed. First complete isolated PostgreSQL suite: 1919 tests, 1916 passed, 3 stale catalog/budget expectations failed. Updated exact catalog expectations and registered video under the existing per-media-tool 1024-byte allowance; legacy catalog limit unchanged. Added active-probe cancellation coverage. Latest build passed with no warnings/errors. Final full suite and final formatting verification running.

Release boundary: implementation and automated mock-provider verification only. No live vLLM inference or Kubernetes deployment performed. Source metadata limits do not certify provider decode-memory usage or every-frame/audio understanding.

Final verification: `dotnet build Harness.slnx --no-restore` passed (0 warnings/errors); `dotnet format Harness.slnx --verify-no-changes --no-restore` passed; `scripts/with-kubernetes-test-postgres dotnet test --solution Harness.slnx --no-build` passed all 1920 tests, zero skipped, in 3m20s, including active-probe cancellation and video worker persistence/lifetime coverage. `git diff --check` passed. No implementation tasks remain. Live model certification and deployment remain outside the completed automated verification boundary.
