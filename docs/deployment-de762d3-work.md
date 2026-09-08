# Deployment de762d3

Authorized: commit/push all reviewed dynamic-skills changes, use the same explicit provider selection as goal analysis, rebuild all three images, and redeploy canonical Kubernetes.

Source: `de762d32c75f3bd753e1f81517508db66bbf4ece`; deployment manifests: `7bbcc50`. Both pushed before apply. Skill analysis resolves the owner’s goal-ledger default on each stage, with no separate fallback or configuration.

Verification: prior full feature audit 2,097 backend and 278 frontend tests, frontend build and browser smoke passed. Final provider-selection change: worker integration 5/5, build with zero warnings/errors, formatting and diff checks passed. Built execution image passed an isolated network-disabled, non-root, read-only-root PTY smoke and positive cleanup acknowledgment.

Built OCI image index digests:
- Server: `sha256:0662340a2aed8952726514c390d450b6fa60bac06b323777764e670bd1f2c579`.
- Execution runtime: `sha256:faa57777ae7006d29b7592019073f610b44102f7fa82b5c54733ea8cedff7156`.
- Web: `sha256:8a779f8ce387418fbb69fd77767351a9fe64a339ce2e229bb1863f5f1bdff1ba`.

Server-side dry run passed; pre-apply diff contains only intended source/image/version metadata and deployment generations. Image imports and rollout verification are in progress.

Rollout uncovered a pre-existing execution-scope migration restart defect after run-backed compaction: a BEFORE INSERT trigger validates a newly generated scope ID before ON CONFLICT can skip an existing ordinary scope. Startup migration transaction rolled back. Corrective release filters existing scopes before insertion, preserving their authoritative identity and compaction. Added regression runs the full initializer twice with retained run-backed compaction. No manual production data repair or trigger bypass.
