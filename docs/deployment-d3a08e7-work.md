# Deployment d3a08e7

Authorized: rebuild and redeploy the committed Harness application to the canonical Kubernetes cluster. Source d3a08e78b7e20a13c1ae88bb2edf4314affa0d98 is pushed; prior verification passed 1,961 backend and 267 frontend tests.

Plan: build the server, execution sidecar and web images with immutable source tags; import into all three schedulable nodes; validate rendered manifests and LAN IP ownership; apply with the existing Recreate server strategy; verify image identity, readiness, health and web assets. Preserve persistent volumes, credentials and unrelated cluster resources. No model inference is needed.

Checkpoint: all three images built successfully with the source revision label. Server image verifies ffprobe 6.1.1 and Codex CLI 0.149.0. Server-side Kubernetes dry run passed; manifest diff contains only intended version metadata and image changes. Image distribution and rollout pending.
