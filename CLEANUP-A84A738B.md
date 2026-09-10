# Harness source cleanup — a84a738b

## Package identity and verification boundary

This archive contains the **entire uploaded source snapshot with applied cleanups**, not a partial source bundle or a proposed implementation document.

- Uploaded file: `Harness-master-latest.zip`.
- Commit recorded in its archive comment: `a84a738bb4a7624830551854ec032ea23641fb65`.
- Original ZIP SHA-256: `94e27654b050cf4f4316da135373c6cbf49d4175a4d8863230f879dae69d9ec1`.
- All **1,728 original files** are retained; **26 original files are modified** and **10 production/test files are added**.
- The resulting source/test tree has **1,738 files** before this report and the new review evidence. Production changes span **29 paths** and reduce production code by **301 lines overall**, counting the five new helpers. Seven test paths are changed/added. Line reduction is descriptive, not a correctness metric.

The supplied snapshot is authoritative. Previously merged fixes and newer media functionality are not replaced with another round's source. Dependency versions, package locks, deployment manifests, existing documentation/evidence, native launcher code, and database schema/migration literals are unchanged. No GitHub push or deployment was performed. Local Git metadata, temporary tools and third-party runtime libraries are excluded from the ZIP.

**This is not deployment-certified.** The available environment has Node 22.16.0, Python 3.13.5 and GCC, but no .NET SDK, PostgreSQL or Docker. Complete pinned React/Cloak dependencies are unavailable, and the required package-host DNS lookups failed. The repository specifies .NET 10, Node 24 and TypeScript 7.0.2; supplemental TypeScript checking here used 5.8.3. C# changes and new C#/PostgreSQL tests have **not been compiled or executed**. Passing source-equivalence checks is not a substitute for those tests.

## Review approach

The complete uploaded inventory was hashed and preserved. Source-wide duplicate-block and reference-candidate scans, followed by caller/contract inspection, identified the concrete cleanups below. Mechanical search was used to discover candidates, not to decide that every low-reference field or repeated expression was safe to remove.

Verified consolidation retained each caller's scope, input policy, ordering, resource limits, transaction boundaries, cancellation, exception type and output shape. Distinct execution lifecycles, provider authentication/configuration contracts, query policies and native ABI fields were not folded together merely because some statements looked similar. Raw scan suggestions are not presented as a defect inventory or exhaustive proof of unused code.

The review does not establish that every possible runtime branch, provider implementation, database interleaving, input or environment is correct, or that no future cleanup could be worthwhile. It establishes the narrower source-backed changes and verification recorded here.

## Applied cleanup groups

### 1. One frontend JSON object-shape predicate

**New:** `web/src/jsonValues.ts`, `web/src/jsonValues.test.ts`.

**Updated callers:** `appState.ts`, `assistantDelta.ts`, `interactiveTerminal.ts`, `notifications.ts`, `providerAuth.ts`, `providerRegistry.ts`, `providerTelemetry.ts`, and `channelManagement.ts`.

Seven identical `isRecord` implementations now share one predicate. Channel management retains its existing nullable object-return wrapper using that predicate; it does not change to a different return contract. Field parsing, per-API limits, error messages, discriminators and validation order stay in their existing decoders.

The predicate intentionally preserves the existing “non-null, non-array object” semantics, rather than introducing a stricter plain-object rule. It does not enumerate properties or invoke getters.

**Evidence:** the original eight implementations were extracted from original source and compared with the actual shared implementation over 22 representative inputs each. All comparisons match. Seventeen new Node tests pass. The affected modules pass the focused executable suite and supplemental strict type checks.

### 2. One bounded attachment writer with caller-owned errors

**New:** `src/Harness.Server/AttachmentWriteStream.cs`.

**Updated callers:** `AttachmentTools.cs`, `ChannelAttachmentIngress.cs`.

Removed the duplicated nested synthesized-audio and channel-attachment write wrappers. Both now use one small stream wrapper, parameterized by the byte limit and a caller-supplied exception factory. Existing exception types and exact messages remain caller-owned: synthesized audio still reports its provider-protocol limit, and channel ingress still reports its channel limit.

Accounting remains reserved **before** forwarding each write, as in the original code. A failed downstream write is not refunded into another quota attempt. Caller-owned buffers remain open on wrapper disposal; unsupported read/seek/length changes remain unsupported. No general stream framework, new ownership policy, dependency or increased size limit is introduced.

**Tests added:** mixed sync/async quota consumption, exact-boundary empty writes, oversized writes before forwarding, zero quota, exception policies, retained reservation after failure/cancellation, unsupported operations, and inner-buffer ownership. These C# tests are authored but unexecuted here.

### 3. Shared attachment SQL expressions without changing queries

**New:** `src/Harness.Server/AttachmentSql.cs`.

Two literal fragments replace eight copies:

- `MessageContent`: the user-only metadata manifest used by `ConversationCompactionMaintenance`, `ConversationContextService`, `RunWorker`, and `ToolPairCompactionMaintenance`.
- `TextPrefix`: the existing bounded MIME-based extraction expression used by three `MemoryMaintenanceStore` queries and one `MemoryTools` query.

These are fixed SQL expressions, not a query builder or repository abstraction. Each caller retains its table ownership checks, execution scope, query order, transaction, lock modes, parameters and reader layout. The prompt manifest stays metadata-only; the semantic prefix still uses its existing SQL allowlist and `@text_prefix_bytes` limit. No new content extraction or index-version change is needed.

**Static evidence:** after expanding the constants, all eight affected query token streams match their originals. The comparison ignores whitespace only outside literal strings. A broader check covers **128 raw literals** across the affected source files; all are token-equivalent. Bootstrap/migration raw literals are also **byte-identical**.

**Tests added:** two PostgreSQL-backed methods exercise actual SQL. They cover user-only manifests, ordinal attachment order, null MIME metadata, empty attachment sets, existing MIME acceptance/rejection and exact byte-prefix bounds. These tests use the existing isolated-test database contract and have not run here.

### 4. One attachment-index row decoder

**Updated:** `AttachmentIndexProjection.cs`, `MemoryMaintenanceStore.cs`, `MemoryTools.cs`.

The existing `AttachmentIndexSource` record now owns a concrete `Read(DbDataReader, offset)` method. It replaces five repeated row mappings, including both zero-offset and one-column-offset queries. Nullable MIME values, byte counts, hashes, optional binary prefix and the prefix-truncated flag use the same typed getter/column positions as before.

This consolidates interpretation of one specific row shape without combining distinct query policies. It does not change the rendered memory projection or source-hash semantics.

**Tests added:** offset handling, null metadata/prefixes, partial UTF-8 byte prefixes, and unchanged value mapping. These are C# reader tests, not executed here.

### 5. Remove a dead C# mirror of the real SQL policy

**Removed symbol:** `AttachmentIndexProjection.IsExtractableText`.

Reference inspection found **zero production callers** and only one test method calling this helper. Runtime extraction is decided by the SQL expression, not this mirror. Keeping a second unused implementation could allow a test to pass while the real database policy differed.

The former theory's **six inputs are all retained in the new test of the actual SQL** (`AttachmentSqlTests.SemanticPrefixKeepsTheExistingAllowlistAndByteBound`), alongside additional cases. Runtime MIME behavior is unchanged. The test migration is explicit: those cases now need PostgreSQL; an unexecuted database test is not reported as having validated them.

No source file was deleted to remove this method. Native ABI fields with sparse managed references were examined and deliberately preserved; lack of ordinary C# reads did not establish that those fields were dead.

### 6. Share REST/SSE response models and row readers

**New:** `src/Harness.Server/ConversationReadModels.cs`.

**Updated callers:** `FeatureEndpoints.cs`, `ConversationEvents.cs`.

Five identical data contracts now have one concrete definition and reader each: message, reasoning message, run, tool execution and conversation compaction. REST and SSE use the same field/default order, null handling, token fields, telemetry decoding and existing question projection. The run reader preserves its configurable offset for combined admission queries. Existing attachment loading remains separate where the query does not contain those columns.

Duplicated private response/state records and reader bodies were removed. Query ownership, snapshot transactions, SSE subscriptions, pagination, cancellation and access checks remain with their callers. The specialized exec-job REST/SSE representations are intentionally not unified because their detail/tail/truncation contracts differ.

**Static evidence:** all five original REST/SSE record field types, names, order and defaults match the new records. Run and compaction reader argument expressions are preserved. Query literals remain equivalent. C# tests also cover field names/order under web JSON serialization, offsets, nulls, token usage, question projection without raw arguments, and compaction units/active markers. Test code uses explicit global production type references where the test namespace has its own response fixtures.

**Boundary:** these field checks are source comparisons; .NET serialization and API suites still need execution on the supported runtime.

### 7. Consolidate identical primitive deployment parsers

**New:** `src/Harness.Server/ConfigurationValue.cs`.

**Updated callers:** `LlamaCppSettings.cs`, `EmbeddingSettings.cs`, `CompactionSettings.cs`, `DatabaseInitializer.cs`.

Four identical required-string parsers and two identical bounded-integer parsers now share two small methods. Existing configuration keys, defaults, trimming, inclusive ranges, parsing semantics and error messages remain unchanged. Provider-specific URI/model validation stays where it was. Configuration code with different whitespace, credential or error behavior was not forced into this helper.

The initializer's SQL is unchanged: this is not a schema migration. Tests cover missing and whitespace-only values, meaningful interior whitespace/Unicode, range endpoints, normal signed parsing, failure diagnostics, existing defaults and provider-specific rejections. These tests have not run here.

### 8. Avoid provider token counts for an absent goal ledger

**Updated:** `GoalLedgerTokenBudget.cs`, `GoalLedgerTokenBudgetTests.cs`.

The existing transient envelope omits empty/whitespace-only sections. Their incremental token cost is therefore known to be zero without measuring either prompt. The budget helper now returns `current=0`, status `empty`, before provider availability and prior measurement-failure handling.

Caller cancellation is still checked first. An unchanged user baseline remains reusable for later nonempty projections; a changed user invalidates it. A failed nonempty measurement remains unknown and does not gain a new retry just because an empty measurement succeeded. No approximate nonzero counts, global cache or model-generation call is introduced.

**Tests added:** empty/whitespace projections, no provider, failed tokenizer, baseline reuse, changed user and cancellation. The test sources verify expected zero-call behavior, but they have not been executed in this environment.

## Verification performed

| Check | Result | Qualification |
|---|---|---|
| Complete original-source patch application | Passed | Applied to a clean extraction of the entire baseline, not excerpt fixtures. |
| Resulting source/test file comparison | 1,738 files match byte-for-byte | Includes all 1,728 original files and ten added source/test files. |
| Focused frontend execution | 137 passed, zero failed | Includes 17 new shared-predicate cases and existing affected module tests. |
| Full frontend command | 301 passed; six test files failed to load | The six files are dependency-blocked, not passed or silently skipped. |
| Baseline full frontend command | 284 passed; the same six load failures | The added 17 executed cases account for the increased pass count. |
| Original-vs-shared object predicates | Eight implementations × 22 inputs matched | Actual source implementations, not a separately invented behavior model. |
| SQL/raw-literal source comparison | 128 literals equivalent | String literals preserved; no database query execution implied. |
| REST/SSE contract comparison | Five shapes unchanged | Types, names, order and defaults compared in source. |
| Database bootstrap/migration literal comparison | Byte-identical | No changed SQL migration payload. |
| Supplemental strict TypeScript | Nine entry points / 13 reached repository modules passed | TypeScript 5.8.3, not pinned TypeScript 7 or a full React/Vite build. |
| TS/TSX syntax-only checks | 93 files, zero syntax errors | Not dependency or runtime validation. |
| Native launcher relay/command lifecycle tests | Both passed before and after cleanup | Production native launcher source unchanged. |
| GCC analyzer compilation | Passed | `-O0 -Wall -Wextra -Werror -fanalyzer`; not a formal all-path proof. |
| Configuration/script checks | 1 Python AST, 4 XML, 8 JSON, 4 shell syntax, 7 JavaScript syntax checks passed | Structural checks only. |
| Cloak test command | Two files failed to load | Required SDK/native dependencies unavailable. |
| Patch whitespace | Passed | `git diff --check`. |
| C# build/test/format, PostgreSQL regressions | Not executed | No SDK/database available. |
| Browser rendering, live providers, container deployment | Not executed | Dependencies/infrastructure unavailable. |

The six web load-blocked files are `GoalLedgerTree.test.ts`, `execJobs.test.ts`, `generatedToolImage.test.ts`, `messageBody.test.ts`, `toolMediaPreview.test.ts`, and `transcriptView.test.ts`. Their failures are present in the full logs; their assertions never ran.

There are **21 new C# test methods with 37 declared cases**, including the two database-backed methods. One unused-mirror theory with six inputs is replaced by coverage of the real SQL as described above. Counts do not imply that any C# case passed here. Existing tests were not weakened to report a successful unavailable environment.

## Preserved boundaries and non-goals

No provider protocol, model prompt, tool catalog, context compaction lifecycle, goal mutation semantics, skill learning behavior, retention policy, subagent scheduling or native process isolation was redesigned for this cleanup. The only intended call-count change is eliminating unnecessary counts for an absent ledger. The newer media-view feature and previous merged work remain present.

No whole-report deletion, archive pruning or dependency-library modification was used to manufacture a smaller codebase. Shared helpers exist only where multiple concrete implementations have matching semantics. No broad generic mapper, validation registry, query builder or cleanup service was introduced.

The source-wide inventory/reference scans help avoid missed callers; they do not prove that a reflected member, ABI slot or dynamically reached path is unused. Native ABI padding and lifecycle wrappers were retained when their external or timing contract mattered. Broader functional opportunities not verified in this pass remain outside the completion claim.

## Required release verification

Use a clean extraction and the repository's pinned .NET 10/Node 24 toolchain. Install the lockfile dependencies and run the existing checks, including the new tests. Do not direct database tests at production.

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

The checked-in PostgreSQL helper verifies the isolated `harness_test` database and its dedicated secret. In its absence, PostgreSQL facts can be skipped; that is not confirmation of SQL behavior. Execute fresh/repeated initialization and the REST/SSE integration suite to verify the centralized readers and expressions under the real runtime.

`review/cleanup-a84a738b/` contains baseline/final logs, change and test inventories, static equivalence records, patch verification, source hashes and a supplementary patch. The source in this ZIP already includes the patch; do not apply it again. Final ZIP integrity/byte/per-file-permission verification establishes package completeness, not application deployment safety.
