# Harness structural cleanup — follow-up to a84a738b

## Input and delivered scope

This package contains the **entire preceding cleaned source archive with an additional cleanup pass applied**. Input: `Harness-cleaned-a84a738b.zip`, SHA-256 `d234c8caa7b96efeb39699e04cd9712f4074b78fc1ebf4b60272c14666f96eae`. Its source baseline is `a84a738bb4a7624830551854ec032ea23641fb65`; it already incorporates the preceding cleanup. No later GitHub source or older remediation snapshot was substituted.

All **1,762 input files remain**. This pass changes **22 existing files** and adds **three production/test files**, producing **1,765 source/test/historical-evidence files before this new report and its evidence**. The changes cover 14 production-source paths, one build-context configuration path and ten test paths. Production source is reduced by **65 lines overall**, counting the new helper. Line reduction is descriptive, not evidence that behavior is universally optimal.

The previous `CLEANUP-A84A738B.md` report and historical review artifacts remain unchanged. Dependency manifests/locks, Dockerfiles, Compose/Kubernetes deployment manifests, SQL migrations/bootstrap, native launcher, provider protocols, foreground execution ownership, skill/goal lifecycle policy and previously merged remediation behavior are not redesigned by this pass. `.dockerignore` alone receives the explicitly documented build-context rules below. No repository push or deployment was performed.

**Release boundary:** this is a complete source delivery with source-backed cleanup, not a deployment-certified release or proof that every conceivable optimization has been exhausted. The environment lacks .NET, PostgreSQL, Docker and complete pinned React/Cloak dependencies. C# edits and tests were not compiled or executed. The available Node is 22.16.0 and supplemental TypeScript 5.8.3, versus the repository's declared Node 24/TypeScript 7.0.2/.NET 10 toolchain. No tests were weakened or dependency-load failures relabeled as passes.

## Applied cleanup

### 1. Share goal-hierarchy validation and remove repeated ancestor work

**Files:** `web/src/goalReferences.ts`, `goalHistory.ts`, `appState.ts`, and the two goal reference/history test files.

The snapshot and history validators had equivalent cycle loops that re-walked shared ancestor chains from each node. One iterative `hasGoalParentCycle` now tracks finished branches so each in-view parent link is inspected once. It detects cycles without recursion, handles disconnected components and preserves the existing allowance for parent nodes outside a partial view. The outer snapshot/history validation differences remain in their callers.

Goal/detail reference validation also reuses the existing shared `isRecord` predicate and precompiled alias patterns rather than constructing a regular expression per reference and repeating casts. Existing optional-field, uniqueness, maximum-length and support-pending semantics are preserved. This pass does not quietly change alias syntax or unify different UUID/page limits.

**Executed evidence:** both actual original cycle loops were extracted and compared with the new helper over **2,401 four-node graph cases**; all results match. The old/new reference predicates match on **330 metadata cases**. A 1,000-node chain required **500,500 parent-map reads** with the old loop and **1,000** with the new helper. This is a concrete operation-count measurement, not a claimed end-to-end rendering speedup. A new unit case covers 4,000 nodes without recursive-stack use. Six new Node cases pass as part of the 55-case focused suite.

### 2. Consolidate stored configuration mechanics, not configuration policy

**New:** `src/Harness.Server/ConfigurationJson.cs`. **Callers:** `ProviderConfiguration.cs`, `ChannelConfiguration.cs`.

Identical persisted-object parsing now uses one helper. It retains depth 16, no comments/trailing commas, object-only shape, the existing byte-count check and error/cause behavior, and a cloned `JsonElement` that outlives the parsed document. Each domain supplies its own byte bound and diagnostic. Duplicate-property behavior of the stored JSON parser is deliberately unchanged; untrusted submission validation remains elsewhere.

The exact common flat-jsonb formatting allowance is also shared. Domain descriptors, credentials, field constraints, defaults and caller normalization are not combined. No configurable validation registry, additional dependencies or new database behavior is introduced.

The old/new parser bodies are token-equivalent after substituting the bound and diagnostic parameters. Seven new C# test methods represent 22 declared cases for ownership/lifetime, malformed shapes, depth/UTF-8 limits, duplicate-field policy, formatting bounds and messages. **Those C# cases are authored, not executed here.**

### 3. Give the durable transcript row shapes one reader each

**Files:** `HarnessTranscript.cs`, `ConversationContextService.cs`, `ConversationCompactionMaintenance.cs`, `RunWorker.cs`.

The existing `HarnessDurableMessage` and `HarnessDurableToolExecution` records now own concrete `Read(DbDataReader, ...)` methods for the fixed completed-history row layouts. They replace three identical message mappings and three equivalent tool mappings.

The readers preserve column order, nullable run/assistant IDs, sequence, arguments and result fallbacks, summary-derived arguments, completion timestamps, and the exact skill-lookup receipt rule at an adopted compaction boundary. Query ownership, SQL, transactions, cancellation and surrounding context projection stay with the callers. Live tool-pair maintenance is deliberately separate because its status/raw-payload contract differs.

**Source evidence:** all six original reader-expression lists match the shared methods after the documented equivalent ternary normalization. Five new C# methods with 15 declared cases cover nullability, raw versus summarized payloads and before/equal/after compaction boundaries. No SQL/provider/serialization runtime execution is implied by expression comparison.

### 4. Share the identical Dream attachment read/build step

**File:** `MemoryMaintenanceStore.cs`.

Both bounded stage-one message batches and stored Dream pages loaded the same ordered attachment metadata/text prefix and built the same indexed content. One private `ProjectDreamAttachmentsAsync` now owns that common step.

Each caller still selects and scopes its messages, handles an empty collection, owns the open connection and preserves its return type, paging/HasMore behavior and message fields. The attachment query, parameters, limit, order, row decoder and content builder are unchanged. Exactly one redundant query literal was removed; no query policy, prompt, index version or retention rule changed.

This is a concrete helper for two matching callers, not a generic data-access abstraction. Existing database-backed tests need execution on the supported test environment.

### 5. Remove three uncalled alternate entry points and test the real paths

Reference inspection found each of the following symbols only at its production declaration, with tests calling it:

| Removed internal member | Existing production path now exercised by those tests |
|---|---|
| `OpenAiEmbeddingTransport.ParseEmbeddingResponse` | `ParseEmbeddingBatchResponse(..., expectedCount: 1)` |
| `CodexAppServerRuntime.ReplaceBoundedContent` | `ReplaceBoundedSuffix` with zero prefix/start offsets |
| `OpenAiCompatibleContextService.GetCapabilityAsync` | `GetMetadataAsync(...).Capability` |

The wrappers/duplicate implementation are removed, and every affected assertion is retained against the real deployed path. Tests still check validation, output preservation, limits, capability status and cancellation. This avoids an unused mirror appearing correct while the production method changes separately.

No public protocol or provider contract is removed. Native ABI slots, lifecycle wrappers and merely low-reference methods were not deleted without checking their actual ownership or external use. Current source/test searches contain no calls to the removed names; old historical reports are not treated as runtime references.

### 6. Keep review artifacts out of the application build context

**File:** `.dockerignore`.

The root rules `review`, `CLEANUP*.md` and `REMEDIATION*.md` exclude historical audit artifacts from the application Docker context, without removing them from the source/archive. This applies to the previous and current review reports; application source remains available.

An executed static check verifies all **17 local filesystem COPY inputs** in the server/web Dockerfiles remain accessible. The new patterns exclude **77 files totaling 2,962,097 bytes from the incoming archive's potential build context**, before this round's new evidence is added. No engine build, transfer-time or build-time saving was measured; BuildKit behavior and cache state affect the practical result.

The semantics follow Docker's official build-context documentation: https://docs.docker.com/build/concepts/context/ . A new C# configuration test checks the required patterns and local COPY boundaries but is unexecuted here. Dockerfiles, dependency/build steps and deployment configuration remain unchanged.

## Structural decisions deliberately preserved

Broad discovery scans covered duplicate blocks and low-reference declarations, followed by caller checks for actual candidates. They are not a static proof that all other symbols are used or every path is correct. Repeated schema creation/upgrade declarations are retained because fresh-install and migration paths are different. Similar channel/provider validators remain separate where secret, whitespace, error or capability policy differs. The live tool-pair reader is not merged with completed-history decoding.

Large execution/UI modules were not split into many files merely to make the directory tree appear organized. Their provider/callback/cancellation and component ownership would need a separately validated seam; moving them without such evidence adds churn rather than efficiency. The existing modular monolith, build entry points, source layout and test/deployment contracts are retained. Shared code is introduced only for concrete repeated behavior.

All previous remediation/cleanup evidence stays in the full source ZIP. Build-context filtering solves deployment-input hygiene without destructively erasing provenance. No reflection/native field was called dead from reference count alone, and no whole documentation directory was removed to inflate line savings.

## Checks actually performed

| Check | Result | Boundary |
|---|---|---|
| Full original cleaned-tree patch application | Passed | Applied to a clean extraction of the complete input, not selected excerpts. |
| Patched tree compared with delivered source/test tree | **1,765 files identical** | Includes all 1,762 input files and three new source/test files. |
| Baseline web command | 301 passed; six files failed to load | Missing React/ReactDOM; those assertions did not run. |
| Final web command | **307 passed; the same six load failures** | Includes six new cases; not a passed full web build/render suite. |
| Focused frontend execution | **55 passed, zero failed** | Reference, history and app-state tests under available Node. |
| Actual old/new goal-cycle comparisons | **2,401 graphs × two original loops match** | Actual source algorithms; not a rendered UI benchmark. |
| Actual old/new reference predicate comparison | **330 cases match** | Preserves existing accepted/rejected metadata behavior. |
| Parent-map operation count on a 1,000-node chain | **500,500 → 1,000 reads** | Algorithmic work measurement, not general application speedup. |
| Source-equivalence/reference checks | **24 passed** | Six reader mappings; config parsers; raw literals; unused entry points; unchanged critical files. |
| Local Docker COPY boundary check | **17 inputs preserved** | Static inspection of new ignore rules; no engine build. |
| Native launcher lifecycle suites | **Both passed before and after** | Launcher source unchanged. |
| GCC compilation with static analyzer | **Passed** | `-O0 -Wall -Wextra -Werror -fanalyzer`; not a formal all-path proof. |
| Supplemental strict TypeScript | **Four entry points / eight modules passed** | TypeScript 5.8.3, not pinned TypeScript 7. |
| TS/TSX syntax transpilation | **93 files, zero errors** | Does not resolve all dependencies or certify rendering. |
| Script/configuration structure | **1 Python, 4 XML, 8 JSON, 4 shell, 7 JS checks passed** | Syntax/shape checks only. |
| Cloak command | **Two files failed to load** | Required dependencies unavailable; no claim of successful execution. |
| Patch whitespace | **Passed** | `git diff --check`. |
| C#/.NET/database, full frontend build, live providers and container deployment | **Not executed** | Required SDK/services/dependencies unavailable. |

The six web dependency-blocked files are `GoalLedgerTree.test.ts`, `execJobs.test.ts`, `generatedToolImage.test.ts`, `messageBody.test.ts`, `toolMediaPreview.test.ts`, and `transcriptView.test.ts`. The new C# sources contain **13 added methods / 38 declared cases**: 22 configuration, 15 durable-row and one build-input case. None has been compiled or executed in this environment. Existing wrapper-specific tests were redirected, not dropped.

The repeated raw-literal checks cover four affected data-access files: 81 original literals become 80 solely by removing one identical attachment-query copy. All surviving inspected literal bytes are unchanged. Broader critical-file checks show the initializer, execution-scope schema, skill store, dependency manifests/locks and Compose configuration remain byte-identical. These are source checks, not database execution.

## Required release verification

Use the project's pinned .NET 10/Node 24 toolchain and lockfile dependencies. Do not point tests at production credentials. Run all original and added cases, including the database-backed suites using the existing isolated test database helper:

```bash
dotnet restore Harness.slnx
dotnet build Harness.slnx --no-restore
dotnet test --solution Harness.slnx --no-build
dotnet format Harness.slnx --verify-no-changes --no-restore
bash scripts/test-exec-launcher
(cd web && npm ci && npm test && npm run build)
(cd src/Harness.CloakAdapter && npm ci && npm test)
scripts/test-with-kubernetes-test-postgres
scripts/with-kubernetes-test-postgres dotnet test --solution Harness.slnx --no-build
docker compose config --quiet
```

Confirm runtime row typing, real stored-configuration error handling and foreground/estimate/compaction outputs on that environment. The absence of a test database causes PostgreSQL facts to be skipped, not passed. The native provider and memory semantics were not redesigned, but their integration suites remain necessary after shared-reader changes. No report assertion authorizes deployment before those checks.

`review/cleanup-followup-a84a738b/` contains baseline/final logs, the source-equivalence and old/new behavior records, build-context inspection, scope/candidate dispositions, change/test inventories, full source hashes and clean-patch proof. The supplementary patch describes changes relative to the preceding cleaned archive. The delivered files already include it; do **not** apply that patch again to this ZIP.
