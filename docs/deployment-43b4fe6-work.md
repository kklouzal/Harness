# Deployment 43b4fe6

Authorized: rebuild and redeploy canonical Kubernetes Harness. Source `43b4fe69939c059b838b2fc233854a5037fb4090` is committed/pushed; working tree clean at build start. Scope includes earlier offline round1/round2 integrations plus recent prompt, goal-budget, message-usage and timer changes since deployed `91a4a3c`. Existing validation: round2 full backend2467 passed; latest scoped prompt409 passed2 live skips; budget214 passed; message/API140 passed; frontend316 passed; builds and format/diff checks passed.

Preserve single-server Recreate strategy, three PVCs, all provider settings and provider containers. Build server/exec-runtime/web, smoke built Codex host, import images into k8s.io on all three Ready/schedulable nodes, verify LAN IP ownership and server dry-run/diff, commit/push manifest tags, apply and verify rollouts, migrations, health and served assets. No new live inference for deployment verification.

Completed 2026-09-10 at approximately 14:56 UTC. Deployment manifests were committed/pushed as `014cadf` before apply. All three image indexes match on all three nodes; running container configuration digests match the saved build manifests.

Both rollouts succeeded. Server2/2 and web1/1 ready, zero restarts, previous pods removed; all three PVCs remain Bound. LAN IP ownership verified immediately before apply. Post-deployment `kubectl diff -k deploy/kubernetes` is empty. Server liveness, PostgreSQL readiness and runtime API return HTTP200; execution runtime reports available. Settings API exposes goalLedgerMaxTokens16384. Database message completion/cumulative columns and the goal budget column exist with expected bigint/integer types. All12 served web files match built-image SHA256 hashes. Startup server/sidecar logs contain no fail/critical/unhandled-exception markers.

Built-image Codex JavaScript execution, dynamic callback delivery and shutdown passed. Launcher lifecycle tests passed via `bash scripts/test-exec-launcher` (script lacks executable mode); the emitted cleanup diagnostics are expected injected failure-path checks. No provider container restart, provider role changes, manual production data repair or test model generation was performed. Deployment checks establish image/configuration identity, migrations and service readiness, not live model-quality guarantees.

Evidence: `docs/evidence/deployment-43b4fe6/`. The owned temporary image archive is removed after verification; tagged Docker/containerd images remain available. All authorized deployment work complete.
