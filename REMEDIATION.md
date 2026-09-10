# Harness remediation report

## Archive identity and verification boundary

This package contains the **entire supplied source snapshot with applied code changes**, not just a patch or implementation plan. Base commit recorded in the uploaded ZIP comment: `3eabaa10e3a3a7c2ce3bd84d9210f037c2ae7088`. Input ZIP SHA-256: `e1eebb667154c9c1a54031d99a82a06ceb8be64f1ba0c5b43a7f7f19b7d4427f`.

All **1,528 original files** are retained. Changes affect **27 production-code files and 17 test files (12 C# and five TypeScript)**, including new files. Repository code was not pushed or deployed. The local review Git metadata is not distributed. Package managers, provider versions, production settings and deployed infrastructure were not upgraded as part of these changes.

**This is not deployment-certified.** The environment has Node 22.16.0, Python 3.13.5 and GCC 14.2.0, but no .NET SDK, PostgreSQL, Docker or the repository's complete pinned npm dependencies. Network DNS did not resolve the required package hosts. Consequently the C# changes and new database tests have **not been compiled or executed**, React/browser integration and live providers have not been validated, and the full application test suite is not claimed to pass. The repository calls for .NET 10 and Node 24; the supplemental TypeScript checker here is 5.8.3 rather than the pinned TypeScript 7.0.2.

The source inventory is complete, but inventory and static review are not exhaustive execution of every possible input, concurrency schedule, database state or provider response. The following entries separate source-validated remediations from executed regressions. No new test is labeled passed merely because its source exists.

## Applied remediation groups

### 1. Goal focus survives hierarchical lifecycle changes correctly

**Files:** `PersistentGoalLedger.cs`, `PersistentGoalLedgerTests.cs`.

A parent pause/cancellation changes descendants' resulting lifecycle state. Previously, old focus was cleared only when the focused goal itself had an explicit state operation. A focused descendant could therefore become paused implicitly and cause final validation to reject the whole otherwise valid update. The validator now checks the final focused-node state, while preserving strict rejection of an explicitly requested invalid focus. Moving a child out of the changed branch retains its independently valid state. No synthetic new focus or replacement ledger is introduced.

Added regression coverage for implicit pause/cancel, explicit invalid selection, preserved original snapshot and moved descendants. These C# cases are **not executed here**.

### 2. Operational goal diagnostics do not repeat model-authored private text

**Files:** `PersistentGoalLedger.cs`, `PersistentGoalLedgerTests.cs`.

A capacity decline previously concatenated its model-supplied reason into the operational exception. Parsing exceptions could likewise carry model-controlled keys/content. Public failure text now uses fixed categories; explicit schema-owned messages remain available. A recognized malformed capacity decline remains a decline/error, not an apply proposal entitled to the goal observer's correction attempt. The existing single bounded repair of an actual rejected apply proposal is preserved.

### 3. Invalid persisted text is rejected at the input boundary

**Files:** `TextBounds.cs`, `PersistentGoalLedger.cs`, `SubagentTools.cs`, `AskUserTool.cs`, `FeatureEndpoints.cs`, `ProviderRegistry.cs`, `ProviderConfiguration.cs`, `ChannelManagementContracts.cs`, `ChannelPresentations.cs`, and their tests.

Decoded NUL cannot be stored in PostgreSQL text/jsonb. Several validated inputs previously allowed it to reach a database failure, including goal details/references, child task title/prompt, questions/choices, agent/conversation fields, turn/steering IDs and content, provider fields and channel identifiers/presentations. These paths now reject invalid values before persistence. The reusable `TextBounds.IsPersistable` also rejects malformed UTF-16 rather than silently encoding replacement characters. Length, emptiness and trimming policies remain with existing callers; valid accents, CJK, supplementary Unicode, tabs and line breaks are not indiscriminately removed.

HTTP regression cases expect the normal 400 validation envelope before database access, not a persistence-driven 500. These checks are selective validated boundaries, not a claim that every possible external provider payload has been sanitized. All new C# tests remain unexecuted in this environment.

### 4. Skill queries retain current-goal terms

**Files:** `SkillContextSession.cs`, `SkillContextTests.cs`.

The 1,024-scalar retrieval descriptor previously let the original task consume the whole budget. The query keeps the current user task first while reserving up to 384 scalars for supplied goal context; unused reserve is reused. Empty/equivalent inputs are handled without duplicate text, and truncation respects Unicode scalar boundaries. This changes no provider prompt budget and adds no model call.

The old test explicitly requiring long tasks to crowd out goals was replaced with boundedness, task-first, goal-preservation and Unicode assertions.

### 5. Failed skill selection no longer poisons the successful-query cache

**Files:** `SkillContextSession.cs`, `SkillEvidenceRegressionTests.cs`.

`lastQuery` was assigned before mode lookup/search completed. A transient selection timeout could suppress a later legitimate retry for that same query. Cache assignment now occurs only after successful active selection; failed/inactive selection is not mistaken for a successful result. Retained historical context survives a selection failure. A database test exhausts a bounded connection pool, releases it and verifies same-query recovery without creating a retry loop.

### 6. Current skill need is distinct from retained historical guidance

**Files:** `SkillContextSession.cs`, `SkillEvidenceRegressionTests.cs`.

Successful selection now replaces `currentNeed`; it does not union every old goal's selection indefinitely. Stale **unsent** proposals are removed before projection, while actually submitted historical bodies remain stable. This prevents an unrelated later selection from renewing inactive historical skills or dispatching never-sent stale suggestions. Submission/presence/protection/usage remain separate. Existing cumulative budgets and additive-context behavior are preserved.

The change operates at existing `PrepareAsync` calls; it does not claim to implement an additional mid-run native advisory transport.

### 7. Acknowledged input appends do not retire established procedural evidence

**Files:** `SkillStore.cs`, `SkillEvidenceRegressionTests.cs`.

The skill source UPDATE trigger previously treated all changed message text as an adverse correction. It now recognizes a longer acknowledged append only when the existing BEFORE-trigger's `conversation_input_appends` record has the exact original/new offsets and appended-byte hash. Prefix similarity alone is not sufficient. A genuine unmarked edit still clears append markers through the existing path and invalidates affected skills. No second provenance system or new migration table is added; the existing idempotent schema initialization installs the revised trigger.

The original procedure source hash is not fabricated or rewritten. Pending analysis with a changed full-message snapshot may still become stale conservatively. The regression distinguishes user steering, internal wake appends and a superficially similar actual correction.

### 8. Delegated work retains its real learning provenance

**Files:** `SkillLearningContracts.cs`, `SkillLearningStore.cs`, `SubagentEvidenceTests.cs`.

Child task prompts stored under the user role are now projected as `delegated_instruction`, not new human requests. Internal continuation requests, scheduled requests, child reports and original human requests have separate server-derived origin tags. IDs and hashes still refer to original evidence bytes. Existing frozen evidence can use the default `unspecified` origin until reloaded.

`subagent_create/status/cancel/wait` control receipts are excluded from fresh routine-discovery windows and useful-execution group counts; already frozen control references remain readable but are labeled. The learning prompt explains that delegation admission and repeated reports are not independent proof of successful work. Genuine child execution is retained. This adds no agent, model call or transcript copy.

### 9. New child tools and provider invocations recheck parent authority

**Files:** `RunWorker.cs`, `SubagentAuthorityTests.cs`.

The existing startup eligibility predicate is shared with both provider-execution lanes and the pending-to-running tool transition. A committed parent cancellation/failure, changed parent autonomous epoch, expired child lifetime or scheduled cancellation now prevents the next admission even before periodic reconciliation marks the child terminal. The check no longer depends on Skills being enabled. A successful parent that yielded while children work remains allowed.

**Boundary:** these are admission checks, not revocation of external actions already accepted or an atomic database/network transaction. No database lock is held across model inference. Already-running processes continue to use existing cancellation/cleanup ownership. Database regressions cover child rows intentionally left running after parent authority changes; those tests have not run here.

### 10. Child cleanup diagnostic failures remain contained

**Files:** `CleanupDiagnostic.cs`, `RunWorker.cs`, `CleanupDiagnosticTests.cs`.

The second, child-specific cleanup diagnostic write was outside the transient-failure protection used for the first write. A timeout after the shared deadline expired could escape the cleanup handler and fault shared run processing. Both writes now use the same small helper. It contains only transient Npgsql failures, timeouts and cancellation of the passed diagnostic token; unrelated cancellation and permanent/programming faults still propagate. Conversation quarantine is not released or weakened when diagnostic persistence fails.

### 11. Child report forwarding obeys the wake text contract

**Files:** `SubagentStore.cs`, `SubagentToolsTests.cs`.

The forwarded bounded report trims its ending before entering wake validation, retains leading indentation, uses the existing Unicode-safe truncation helper and preserves the empty-report fallback. The actual stored child transcript is unchanged. Tests include null/blank input, trailing whitespace, leading layout and a supplementary character at the truncation boundary.

### 12. Skill lookup does not invert its evidence writer's lock order

**Files:** `SkillLookupDelivery.cs`, `SkillEvidenceRegressionTests.cs`.

Lookup held `FOR UPDATE` on its conversation before waiting on source rows. A source editor can already hold its message row and require the conversation's `FOR KEY SHARE` evidence stamp, forming a circular wait. Lookup now takes the compatible `FOR KEY SHARE` conversation fence: owning deletion is still blocked while source-writer stamping can proceed. Source row locks, active-revision checks, mode checks, active-run checks and atomic result/usage persistence remain.

The regression explicitly holds the editor source row, waits for lookup's real lock wait via `pg_blocking_pids`, performs the edit with a short lock timeout, then verifies the cancelled run cannot complete the lookup or renew usage. It accounts for the existing source-correction trigger cancelling active work. **This database regression is authored, not executed.** PostgreSQL lock-mode rationale: https://www.postgresql.org/docs/17/explicit-locking.html .

### 13. File discovery enforces its work bound before materialization

**Files:** `FileTools.cs`, `WorkspaceDiscoveryBudgetTests.cs`.

The directory walk used `.ToArray()` before enforcing its 100,000-entry limit. A very wide directory could consume unbounded discovery work/memory first. Enumeration now reserves from one shared work budget before metadata collection and descendant queuing, including unsuccessful attribute reads. Cancellation is checked during enumeration. Results within the bounded collected subset remain sorted; truncated discovery reports incompleteness instead of claiming a full global ordering. Exact complete flat directories do not falsely report truncation. Symlink confinement and existing traversal policy are preserved.

Removed one unused private `ReadAllBytesConfinedAsync` overload; the directory-handle overload used by file mutations remains. The tests use small explicit budgets to cover depth/breadth, exact-boundary, cancellation and skipped-entry accounting without huge fixtures.

### 14. Frontend timestamp ordering preserves actual precision

**Files:** `timestampOrder.ts`, `appApi.ts`, `appState.ts`, `runStatus.ts`, `transcript.ts`, tests.

Lexical ISO ordering fails when fractional zeros are omitted; JavaScript Date alone loses sub-millisecond chronology. One shared comparator now compares UTC milliseconds and remaining fractional digits, with deterministic invalid-input and identity tie-break behavior. It is used for merged history, run selection, tool ordering and transcript/compaction event ordering. Display durations keep their existing millisecond meaning.

Actual original-source comparisons reproduced wrong merge, latest-run and transcript ordering. Patched comparisons pass. Tests also check equivalent offsets/padding, invalid input and 1,000 exact-fraction pairs.

### 15. Stale job snapshots cannot regress terminal state

**Files:** `execJobState.ts`, `execJobs.ts`, tests.

Reconciliation enforces queued → running → terminal phase progression when older REST/SSE snapshots arrive. Same-phase metadata still updates and precise creation ordering is preserved. The pure state function is separated from the React renderer and re-exported through the existing public module. Actual original-source comparison reproduces completed → running regression; patched behavior retains completion.

### 16. Queued-dispatch ownership covers asynchronous conflict recovery

**Files:** `App.tsx`, `queuedDispatch.test.ts`.

The conflict handler now returns its refresh promise through the outer chain, so one final cleanup releases the dispatch guard after recovery completes. Duplicate nested cleanup is removed. Null-normalized missing latest-run IDs avoid treating an empty refresh as a newly identified contender and silently requeueing forever. Permanent conflicts remain explicit; previously implemented request/question identity handling is preserved.

Tests execute the actual extracted App effect with controlled asynchronous boundaries, not a rewritten state-machine approximation. Both tests fail on original source and pass on modified source. This is not a full rendered-browser test.

### 17. Push setup waits for the registered worker to become active

**Files:** `notifications.ts`, `serviceWorkerActivation.test.ts`.

Registration completion is not proof of an active worker suitable for push subscription. The code now waits for the exact registration, follows installation/waiting transitions, handles redundant failure, bounds the wait and removes listeners/timers. It does not use an unrelated indefinite `serviceWorker.ready` wait. Permission-request ordering stays within the existing user-triggered path. Original-source and patched-source comparisons reproduce and resolve the race.

### 18. Blocked browser storage cannot prevent unsubscribe

**Files:** `notifications.ts`, `notifications.test.ts`.

Cached subscription IDs/preferences are best effort. Browser unsubscription occurs before bounded server cleanup; failed storage/server cleanup cannot prevent it. A successful server registration is not reported as failed just because optional cache writes are unavailable. Actual browser unsubscribe errors remain visible. Tests cover blocked reads/writes, remote failures and browser errors. Four new notification checks fail against original source and pass against the modified implementation.

## Verification actually executed

| Check | Result | Interpretation |
|---|---|---|
| Full existing web test command with added tests | 278 passed; six test files failed to load | Missing React/ReactDOM dependencies, not a passed full web suite. Files that never loaded did not run their assertions. |
| Focused changed/new frontend regression set | 39 passed, zero failed | Actual production modules and the extracted App dispatch effect under Node 22. |
| Original-source notification/dispatch regressions | 10 passed, six expected failures | Reproduces defects using original production code and current regression cases. |
| Five actual-source comparative witnesses | Original behavior wrong in all five; modified behavior correct | Merge, latest-run, transcript precision, terminal job reconciliation and activation timing. |
| Native launcher relay lifecycle | Passed | Existing C suite compiled and executed. |
| Native launcher command lifecycle | Passed | Existing C suite compiled and executed. |
| Native launcher static compiler analysis | Passed | GCC `-O0 -Wall -Wextra -Werror -fanalyzer -c`; not an all-path formal proof. |
| Selected strict TypeScript check | Passed | Seven changed production entry points, ten repository modules reached, TypeScript 5.8.3; not the pinned full React build. |
| TypeScript/TSX syntax-only transpilation | 90 files, zero syntax diagnostics | Does not resolve all dependencies or certify runtime behavior. |
| Cloak test command | Two test files failed to load | Missing pinned SDK/native FFI packages; not run successfully. |
| Script/configuration checks | 1 Python AST, 4 project/solution XML, 8 JSON configs, 4 shell syntax, 7 JavaScript syntax checks passed | Targeted structural checks, not deployment validation. |
| Patch application against complete original source | Passed | Clean original snapshot patched; all 1,540 resulting source/test files match the delivered working tree byte-for-byte. |
| Patch whitespace | Passed | `git diff --check`. |
| C# tests, PostgreSQL races, full .NET build/format | Not executed | Required environment unavailable. |
| Live providers, rendered UI/media, container build/deployment | Not executed | Required runtimes/dependencies unavailable. |

The six web load-blocked files are `GoalLedgerTree.test.ts`, `execJobs.test.ts`, `generatedToolImage.test.ts`, `messageBody.test.ts`, `toolMediaPreview.test.ts`, and `transcriptView.test.ts`. Do not convert those failures into skips or reduce their assertions to report a clean run. The added pure `execJobState.test.ts` exercises state reconciliation without replacing the existing UI tests.

Full logs, comparative results, environment data and a source patch are under `review/remediation/`. The source patch is supplementary; this archive already contains the edited files and can be used without applying that patch again. Generated audit tools/dependencies and local Git metadata are not part of the application archive.

## Review scope and work not misrepresented as finished

The review inspected goal validation/observation and private submission boundaries, procedural selection and learning provenance, publication/usage/source triggers, subagent admission/settlement/reporting, run provider/tool boundaries, cancellation/continuation integration, file discovery, selected HTTP/provider/channel input validation, and frontend queue/order/push paths. Related tests, bootstrap functions, deployment/test instructions and the native launcher suites were examined to constrain the changes. Every original file is inventoried and retained; unrelated evidence documents are not described as manually line-by-line audited application code.

Several broader behaviors remain intentionally unchanged and are **not claimed remediated**: automatic selection still occurs at the existing run-start/context-preparation boundaries rather than through a new mid-turn native advisory transport; same-proof-set retirement suppression remains the current conservative policy; identical-body publication does not gain a new evidence-merging subsystem; duplicate/private-source handling and compaction/native account lifecycles otherwise retain current implementation. Those are separate feature/completeness and integration questions, not justification for introducing untested orchestration or schema changes into this repair archive.

Database changes here revise an existing trigger and existing query locks, not the full execution-scope schema. They require the real fresh-bootstrap and repeat-startup database suites. Parent admission checks do not close the fundamental interval between a database decision and an already accepted external action. Live cancellation, provider stream callback ordering, summary exclusion, retention races and child process settlement still require end-to-end integration testing. A potentially valid larger refactor was not applied merely to increase the patch count.

## Required release verification on the real toolchain

Extract into a clean working directory. Use the repository's pinned .NET 10/Node 24 toolchain and install the pinned package-lock dependencies. Do not install or run database tests against production credentials. Preserve the supplied failure expectations and new tests.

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

The checked-in PostgreSQL helper verifies the isolated `harness_test` target and uses its test-only Secret. Without a valid test database, PostgreSQL facts are skipped; that is not proof of the database changes. Run the new lock-order case with real PostgreSQL and explicit barriers. Run the parent-revocation cases in deferred and native integration, and test cleanup timeouts through the hosted worker. Full browser tests must confirm actual state rendering and permission behavior, beyond the pure/effect-level tests executed here.

Use the checked-in bootstrap path normally so the idempotent trigger definition is updated; do not manually edit a production trigger as a substitute for the tested deployment. No assertion in this report authorizes an automatic deployment.
