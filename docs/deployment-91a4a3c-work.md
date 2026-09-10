# Promise heuristic removal deployment

Source `91a4a3c27b4908342a80f28b49033195f02e7a66` committed and pushed. User authorized commit/push/build/Kubernetes deployment. 290 related tests passed, no failures/skips; source hashes verified against promise-removal manifest. No provider restart or settings change in this deployment. Preserve Recreate/single-server policy and PVCs.

- [x] Commit and push source.
- [x] Build all three images and run built-image smoke.
- [x] Import and verify images on all schedulable nodes.
- [x] Commit/push manifest tags and verify dry-run/diff.
- [x] Apply, verify rollout/readiness/runtime/web assets, save evidence.

Deployment completed 2026-09-10. Source `91a4a3c`; manifest commit `9ebca22`, both pushed before deployment. All three images built and imported to k8s.io on all three schedulable nodes; nine tag/index digests verified. Built-image Codex JavaScript/callback/shutdown smoke passed. Both rollouts succeeded. Live, database readiness and execution lifecycle endpoints passed; all ten served web files match the built image. Two release pods remain ready with zero restarts; old pods removed. Spec tags, source annotations and runtime image-content digests verified. Web container status reports its prior equivalent tag alias because image content is unchanged; actual config digest matches the new build. The initial status-tag assertion was replaced by spec-tag plus content-digest verification, not bypassed.

PVC bindings/capacity/access modes unchanged. Final Kubernetes diff empty. Startup logs show only address-configuration precedence warnings, with the intended HTTP and Unix socket listeners active. No external provider restarted. The 290-test implementation evidence remains valid for deployed source; deployment checks above are readiness/identity checks, not a fresh live-model workflow.

Evidence: [deployment artifacts](evidence/deployment-91a4a3c/).
