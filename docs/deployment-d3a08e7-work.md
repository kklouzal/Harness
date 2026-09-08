# Deployment d3a08e7

Authorized: rebuild and redeploy the committed Harness application to the canonical Kubernetes cluster. Source d3a08e78b7e20a13c1ae88bb2edf4314affa0d98 is pushed; prior verification passed 1,961 backend and 267 frontend tests.

Plan: build the server, execution sidecar and web images with immutable source tags; import into all three schedulable nodes; validate rendered manifests and LAN IP ownership; apply with the existing Recreate server strategy; verify image identity, readiness, health and web assets. Preserve persistent volumes, credentials and unrelated cluster resources. No model inference is needed.

Completed: all three images built with the source revision label and imported successfully into the `k8s.io` containerd namespace on all three schedulable nodes. Matching image index digests were verified across nodes:

- Server: `sha256:56cb5e756b105e8c27cbb923fa6400411ecc5a53a6d31f2e5bed461a368ce063`
- Execution sidecar: `sha256:2cbdec2a7eca298dd7c4fcf34dd72d8bc4c0ac12393a804c5c633a628c36af8e`
- Web: `sha256:04af89f7ae10b86d4d9bb3c41c02c8f0cfa7986a64ee918e78d1c4ac016df29d`

Deployment verification (2026-09-08 UTC):

- Deployment manifests committed and pushed before apply. Server-side dry run passed; pre-apply diff contained only intended image/version metadata changes. LAN address ownership confirmed as `harness/harness-web-lan`.
- `kubectl apply -k deploy/kubernetes` and both deployment rollout checks succeeded. Server 2/2 ready; web 1/1 ready; zero restarts; old pods removed. Running containers use `d3a08e7` images.
- All three existing PVCs remain Bound. Post-deployment `kubectl diff -k deploy/kubernetes` returned zero with no drift.
- Canonical LAN HTTP liveness and readiness checks succeeded; readiness verified PostgreSQL connectivity.
- Served HTML and all nine referenced JavaScript/CSS assets matched the rebuilt web image byte for byte.
- Initial server startup log showed normal application startup and no failure, critical, or unhandled-exception markers.
- Built server image verified ffprobe 6.1.1 and Codex CLI 0.149.0. No live model inference was performed; compaction behavior is covered by the previously completed automated tests, not a post-deployment long-running conversation.
