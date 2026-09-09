# Separate skill-learning provider and deployment — 2026-09-09

## Authorized scope

Add an independent provider selection in Settings for hidden skill discovery, candidate generation and review. Verify the affected paths, commit and push all accumulated reviewed work, rebuild images and redeploy canonical Kubernetes. Prior private-function implementation and audit artifacts are included. Do not restart upstream providers or change other defaults.

## Contracts and decisions

- Reuse the existing provider-default interface and capability eligibility. New optional `skillLearning` purpose and `default-skill-learning` endpoint pair; no parallel settings store or fallback chain.
- Skill learning resolves its own selected provider at each stage. Clearing that selection holds new learning work under the existing failure/retry policy; it does not silently select chat or goals.
- One-time migration preserves the currently effective goal selection as the initial skill selection for existing owners. Later edits and explicit clears survive restart. Current production Qwen selection therefore remains the initial choice for both systems, independently editable after migration.
- Keep source/reference validation, per-stage submission functions, admission limits, foreground priority, usage accounting, publication CAS and explicit held-job retry unchanged.
- Provider update/deletion protection must include this new default. Frontend selection only lists eligible enabled providers; backend remains authoritative for owner and capability validation.
- Quality/correctness and existing resource bounds are hard constraints; this is a settings separation, not an inference optimization. No additional model call is required for setting changes or verification.

## Work and gates

- Backend schema/migration, registry, API, worker and regression tests: implemented; solution build passed with zero warnings/errors.
- Frontend Settings, badges/paths/capability contract and tests/build: implemented;279 tests passed, final TypeScript/Vite build passed.
- Integrated build/full isolated PostgreSQL tests and final source review: passed.2,175 backend tests,0 failures,2 opt-in live tests skipped;5m20.861s. Formatting verification exit0 after whitespace-only cleanup; final web build exit0.
- Commit/push, immutable image build/distribution and canonical rollout: completed; source `d2d6794`, manifests `787e477`, both pushed before apply.
- Live health, migrated independent defaults, settings rendering and image identity verification: passed.


## Review notes

The migration is one atomic column/FK/backfill operation under the existing initializer transaction. Column presence is its one-time marker, avoiding a per-owner mutable fallback or repeated null fill. Temporary-table regression verifies inheritance, repeat execution and owner fencing without mutating shared test schema. Separate API integration checks ownership, enabled/capability requirements, different goal and skill defaults, default disable/delete protection and explicit clear surviving full reinitialization. Worker fixtures expose only the dedicated skill getter, covering the complete learner path without a goal fallback.

Source review confirmed response ordinals, all provider-purpose switches, public API documentation and Settings controls align. The runtime goal status label no longer calls function eligibility a structured-output guarantee. The first format check found four whitespace-only issues in the previously audited goal-schema initializer; corrected without changing schema output or behavior. No model calls were needed in this implementation pass.

Pre-release verification evidence: [backend build](evidence/skill-provider-setting-2026-09-09/build.log), [full PostgreSQL suite](evidence/skill-provider-setting-2026-09-09/full-postgres-tests.log), [web tests](evidence/skill-provider-setting-2026-09-09/web-tests.log), [web build](evidence/skill-provider-setting-2026-09-09/web-build.log). `git diff --check` passed.


## Release checkpoint

Source commit `d2d6794e30bdc9fdada925d4e2f619d2c7e898bc` committed and pushed to `origin/master`. This includes all accumulated private-function implementation, source audits, live retest evidence and independent skill-provider settings. Source/documentation whitespace checks pass. Staging previously untracked raw evidence surfaced trailing whitespace/CR and final blank lines in captured logs/SQL; retained those evidence bytes verbatim rather than rewriting the observations. These are not source formatting failures.

Building immutable `d2d6794` server, execution-runtime and web images with source-revision labels. Kubernetes manifests now reference that source. Distribution, server-side validation and rollout verification remain pending.


## Deployment completed

Server, execution runtime and web built from `d2d6794e30bdc9fdada925d4e2f619d2c7e898bc`, labeled with that revision and imported into `k8s.io` on all three schedulable nodes. Image index digests matched across nodes:

- Server: `sha256:e05967831cec71d654f4f2c19222073dde39bf5dacf1f41bbf068d4510bb61f1`.
- Execution runtime: `sha256:d85e3a0236d49b80643b3f9bd8cbf98bdc9c8174613b199e810c2624a3968a1d`.
- Web: `sha256:f34742474107be895d8cc4f85acf2f529263c9e8fa7a1035fa393c2a22b092d9`.

Native code-mode host smoke passed protocol negotiation, JavaScript execution, one dynamic-tool callback and shutdown without inference. Server-side dry run passed; pre-apply diff had only intended source/image/version and generation changes. Canonical LAN IP ownership verified before apply. Both rollouts succeeded; server2/2 and web1/1 ready, zero restarts, old pods removed, all three PVCs Bound. Post-apply manifest diff is empty. Readiness verifies PostgreSQL, runtime reports execution available, and the migrated goal and independent skill selections both remain Qwen3.8 27B.

Browser smoke on the live deployment verified separate clear-goal/clear-skill controls for Qwen, enabled skill selection on another eligible provider and no skill control for Codex; no page errors or setting mutations. The initial test harness needed an explicit installed Chromium1234 executable (its package default browser1243 was absent) and an anchored provider-card locator to exclude reorder buttons; the corrected smoke passed. HTML and all nine referenced assets match the built web image byte for byte. One startup HTTPS automation read timed out; a later bounded live `/api/https` check returned200. No persistent readiness failure or unrelated configuration change was needed.

Release logs and verification artifacts are retained under [release evidence](evidence/skill-provider-setting-2026-09-09/). No upstream provider restart or further model evaluation was performed. Current skill mode and other provider defaults were preserved. The earlier Gemma model-quality limitations and unrelated audit findings are not claimed resolved by deployment.
