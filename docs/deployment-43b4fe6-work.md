# Deployment 43b4fe6

Authorized: rebuild and redeploy canonical Kubernetes Harness. Source43b4fe69939c059b838b2fc233854a5037fb4090 is committed/pushed; working tree clean at build start. Scope includes earlier offline round1/round2 integrations plus recent prompt, goal-budget, message-usage and timer changes since deployed91a4a3c. Existing validation: round2 full backend2467 passed; latest scoped prompt409 passed2 live skips; budget214 passed; message/API140 passed; frontend316 passed; builds and format/diff checks passed.

Preserve single-server Recreate strategy, three PVCs, all provider settings and provider containers. Build server/exec-runtime/web, smoke built Codex host, import images into k8s.io on all three Ready/schedulable nodes, verify LAN IP ownership and server dry-run/diff, commit/push manifest tags, apply and verify rollouts, migrations, health and served assets. No new live inference for deployment verification.

Progress: images building. Previous server2/2 and web1/1 ready with zero restarts; all PVCs Bound. Existing deployment is source91a4a3c.
