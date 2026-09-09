# Deployment a557b70

Authorized: commit/push all pending corrections and evidence, rebuild all three Harness images, and redeploy canonical Kubernetes. Provider settings and containers remain unchanged.

Source a557b70. Existing verification: 2,259 backend tests passed, zero failures, five opt-in live tests skipped; separate live results and the remaining adverse skill-review limitation are recorded in qwen36-remediation-2026-09-09.md.

Completed 2026-09-09 at approximately 17:27 UTC. Source `a557b708d39d8b1ff203df9228cee761663d0f01` and deployment manifests `1f5e6f3` were pushed before apply. All three images built and imported successfully on all three schedulable nodes. Both rollouts passed; server 2/2 and web 1/1 ready with zero restarts. All three PVCs remain Bound.

Server, database readiness and execution runtime checks passed. Served HTML and all nine referenced assets match the built web image. Codex JavaScript/dynamic-tool/shutdown smoke and launcher lifecycle tests passed. Server and execution startup logs contain no failure/critical/unhandled-exception markers. Server-side dry run passed, pre-apply diff contained only image/revision metadata, LAN IP ownership was verified, and post-apply manifest diff is empty. No active runs, exec jobs or skill jobs existed at the predeployment check. Goal status and skill settings were identical before/after (goal shadow mode with Qwen 3.6, skills disabled). No provider restart or settings mutation. No new live inference was initiated for this deployment.

Image OCI index digests:
- Server: `sha256:f0cea6ae7dd4f7e11269b498fc0a305f7ad8b37893462b29fb410e68f024b185`
- Execution: `sha256:7a7ec5db4ac331653f8413d5aba919abed67706362e306d15b0f305416533606`
- Web: `sha256:382314cce8d2184c8c312d17678fbde4fe8e0526e7ce0adaa7772bd596e07e9a`

Two operator command corrections are retained transparently in evidence: the first web build used the wrong context and failed before building; the corrected repository-root build passed. The launcher script lacked executable permission; invoking its declared Bash interpreter passed. Neither required a code change.

Evidence: [deployment-a557b70](evidence/deployment-a557b70/). The earlier remediation ledger describes predeployment investigation; this ledger records the subsequent authorized deployment. Qwen 3.6's adverse skill-review limitation remains open.
