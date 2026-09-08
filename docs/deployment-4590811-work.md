# Deployment 4590811

Authorized: commit/push the reviewed goal and execution reliability changes, rebuild all three Harness images, and redeploy the canonical Kubernetes cluster. Application source 4590811111c5105c870a221dae3457373e2f474b is committed and pushed. Verification: 2,024 backend and 278 frontend tests passed, both builds, launcher lifecycle checks, and formatting/diff checks passed.

Completed 2026-09-08 UTC:
- Built server, execution-runtime, and web images tagged `4590811` with source revision labels; imported them into all three schedulable nodes and verified matching image index digests.
- Server: `sha256:6f349365e8ae8d9579c41731c3a86a319cce308006f2c2b3ac2da6abb9405186`.
- Execution runtime: `sha256:369eacc99f1fb2bf693564769dab2a3f6357a630e9fc40c9c96ac93250cd7c1c`.
- Web: `sha256:e27189e10c11623de0c70bf7a19ab08fd318078b52191ca0e2b21ab0adf6d0a7`.
- Built execution image passed an isolated, network-disabled PTY smoke test, including the positive launcher cleanup acknowledgment.
- Deployment manifests committed and pushed before apply. Server-side dry run passed; pre-apply diff contained only intended source/image/version metadata and deployment generations. LAN IP ownership was rechecked immediately before apply.
- Applied the existing Recreate server deployment. Both rollouts succeeded; server 2/2 and web 1/1 ready, zero restarts, previous pods removed. Running image identities match the built images.
- All three persistent volumes remain bound; credentials and existing application state were preserved. Post-deployment manifest diff is empty.
- Canonical LAN HTTP liveness and PostgreSQL readiness checks passed; runtime metadata endpoint returned HTTP 200. Startup logs contained no failure, critical, or unhandled-exception markers.
- Served HTML and all nine referenced JavaScript/CSS assets match the built web image byte for byte.

No live model inference was initiated for verification. Automated tests cover the reviewed semantics; rollout health is not a live model-quality evaluation.
