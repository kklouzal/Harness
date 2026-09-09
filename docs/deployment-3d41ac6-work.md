# Deployment 3d41ac6

Authorized: commit and push all reviewed native subagent and goal-failure changes, rebuild all three images and redeploy canonical Kubernetes Harness.

Source commit: `3d41ac6e4ed5ee58b6c57ea90b5a33d9042aff39`, pushed to origin/master. Verified all 54 source hashes against the final remediation manifest before committing. Prior gates: backend 2,354 passed/0 failed/6 opt-in live skipped; goal-focused179 passed; frontend281 passed; backend/frontend builds and formatting passed.

Deployment scope: Harness server, execution-runtime sidecar and web only; existing provider containers, role selections, credentials and persistent workspaces remain managed by their existing configuration. Single server/Recreate invariant retained. Build from committed source; update source/tag annotations; import images into k8s.io on all three schedulable nodes; check dry-run/diff, rollout, health, startup migrations and served web assets.

- [x] Commit/push reviewed source.
- [x] Build and image smoke checks.
- [x] Import/verify images on all schedulable nodes.
- [x] Commit/push deployment manifests before apply.
- [x] Apply and verify canonical rollout, health, migrations and assets.

Deployment completed on 2026-09-09. Deployment manifests were committed and pushed as `050af47` before apply. All three built image digests were verified on all three nodes. Built-image Codex JavaScript/callback/shutdown smoke passed. Both rollouts succeeded; server, execution sidecar and web are ready with zero restarts. Live/ready endpoints and execution lifecycle passed. All ten served web files match their image hashes. Database subagent table, goal warning/rejected-proposal columns and bounded proposal constraint are present. All three PVCs remain Bound. Post-deployment Kubernetes diff is empty.

Evidence: [deployment artifacts](evidence/deployment-3d41ac6/). Startup logs show no application failure; the existing ASP.NET HTTP_PORTS/URLS precedence warning is informational. Verification covers deployment readiness and the previously passed implementation tests; no new live model conversation or provider restart was performed.
