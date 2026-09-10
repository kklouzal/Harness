# Promise heuristic removal deployment

Source `91a4a3c27b4908342a80f28b49033195f02e7a66` committed and pushed. User authorized commit/push/build/Kubernetes deployment. 290 related tests passed, no failures/skips; source hashes verified against promise-removal manifest. No provider restart or settings change in this deployment. Preserve Recreate/single-server policy and PVCs.

- [x] Commit and push source.
- [ ] Build all three images and run built-image smoke.
- [ ] Import and verify images on all schedulable nodes.
- [ ] Commit/push manifest tags and verify dry-run/diff.
- [ ] Apply, verify rollout/readiness/runtime/web assets, save evidence.
