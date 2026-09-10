# Harness production-snapshot remediation — round 2

## 1. Authority, scope, and release status

This is a **complete copy of the user's newly uploaded production snapshot with actual code/test edits**. The authoritative input is `Harness-master(1).zip`, whose archive comment records `c411c0354a453a21b2829a01bca217b82521ec94`. Its SHA-256 is `dd2193543acef2f3a65e9baf08b12fb02ac5ad8183579183610582cc30d3e009`.

All **1,615 original files** remain. There are **23 modified original files and three new regression-test files**, producing **1,618 application/source/history files** before this round's report/evidence. Changes affect **15 production paths and 11 test paths**. No original file was deleted. There are no dependency upgrades/downgrades, new production services, changes to deployment configuration, new schema migrations, repository pushes, or deployments.

**This is not deployment-certified or an exhaustive proof that every possible branch is defect-free.** The source inventory is complete and the relevant implementation paths were statically traced, but the environment does not provide the .NET SDK, PostgreSQL, Docker, or all pinned frontend/Cloak dependencies. C# changes and their regression tests have **not been compiled or executed**. Full browser and live-provider integration are unverified. Treat those as release gates, not successful tests.

The preceding `REMEDIATION.md` and its `review/remediation/` artifacts are preserved as input history. They describe the preceding snapshot and review, not this round's results. This report and `review/remediation-round2/verification-summary.json` describe the new edits and actual checks.

## 2. Merge preservation

The input differs from the preceding repaired ZIP in 13 existing paths and adds 58 files. Three changed production logic paths are `PersistentGoalLedger.cs`, `RunWorker.cs`, and `web/src/App.tsx`; the other differences are tests, documentation, deployment YAML and evidence.

The user intentionally removed action-preamble/promise-detection retries from the main execution paths. **Those heuristics are not restored.** The current required-function routing, provider budgets, native continuation policy, goal-analysis correction behavior and error handling remain except for the explicit text-boundary changes below. The improved goal parser diagnostics and fixed frontend conflict-handler return type are preserved. This round does not revert earlier merged tests or rebuild the source from the older ZIP.

`PersistentGoalLedger.cs`, `web/src/App.tsx`, README, existing documentation and deployment manifests remain byte-identical to this input. The changes within `RunWorker.cs` are limited to persisted diagnostic bounding and final provider-text validation. Input-to-prior diffs are included to establish what was preserved.

## 3. Applied repair groups

### R2-01 — Streaming provider text is checked before publication or accumulation

**Production:** `OpenAiChatStreamParser.cs`.

`JsonDocument` can retain malformed surrogate escapes until `GetString` is called. Previously, decoding relevant streaming strings could throw an `InvalidOperationException` outside the parser's protocol-failure classification, bypassing its accepted-prefix failure object. Decoded NUL was also accepted into assistant/reasoning buffers and later PostgreSQL text writes.

A local parser decoder now classifies malformed Unicode and rejects unpersistable decoded text before buffering or publishing it. It covers assistant/reasoning fragments, roles, finish reasons, tool IDs/types/names and argument fragments. Protocol failures use the existing partial-output path. Subscriber failures are not wrapped as provider errors by a broad catch around callback execution. Literal JSON argument escapes remain literal serialized input, and valid supplementary characters are unchanged.

**Tests:** new `StreamingTextBoundaryTests.cs` exercises nine field locations with malformed high/low surrogates and NUL, prior accepted assistant/reasoning preservation, absence of invalid callbacks, valid supplementary text and escaped tool input, and callback-exception identity. These C# tests are authored, not executed here. This is not a claim that every provider metadata dialect or ignored extension field was exhaustively fuzzed.

### R2-02 — Common provider contracts and native accumulators reject invalid persisted text

**Production:** `ProviderContracts.cs`, `CodexAppServerRuntime.cs`, `RunWorker.cs`.

Shared identifier, streamed-delta, text-completion, ordered-output and partial-output contracts did not consistently reject NUL or malformed UTF-16. Native append/replacement helpers could mutate a buffer with invalid text before downstream validation. Final turn fields could likewise reach persistence unchecked.

The existing `TextBounds.IsPersistable` guard is applied at those boundaries. Native append/replace methods reject before changing accepted content. Final assistant/reasoning and native continuation identifiers are checked before persistence. Rejected stream deltas do not advance the accepted byte counter. This introduces no provider retry, required-tool heuristic, role rewrite or additional model call.

**Tests:** new `ProviderTextPersistenceTests.cs` covers common contracts, counters, three native accumulator operations, final envelope fields and valid literal escapes. C# execution remains pending.

### R2-03 — Binary foreground output keeps a bounded, persistable preview and truthful spill

**Production:** `ExecTool.cs`.

The decoded stdout/stderr preview can contain NUL, which PostgreSQL `text` cannot store. Replacing invalid UTF-8 bytes with U+FFFD also expands their UTF-8 representation: an input below the raw-byte cap can exceed the rendered inline cap. Previously that expansion could silently omit captured bytes while reporting neither truncation nor spill.

The decoded preview maps NUL to U+FFFD, accounts for its encoded size and records how many raw bytes were consumed. If the complete captured raw buffer cannot fit the rendered-text budget, the existing confined spill mechanism preserves the exact raw buffer, and the existing marker reports its path and byte count. A completed partial UTF-8 tail is represented without falsely claiming truncation when the replacement fits. Spill failure remains explicit; it does not claim the original data was preserved. The exceptional new spill write is bounded by the existing 64 KiB captured buffer, not an unbounded new copy.

Raw byte counts remain raw counts. Small nonspilled binary output is a normalized text preview, **not** a byte-for-byte binary archive. The existing `file_read` binary modes and spill reads remain the appropriate ways to consume exact bytes. Normal UTF-8, separate stdout/stderr behavior, process ownership, timeout and termination policy remain unchanged.

**Tests:** new `ExecOutputBoundaryTests.cs` covers mixed binary/supplementary output on both streams, replacement expansion below the raw cap, byte-identical spill content, a confined spill-path failure and a complete invalid tail. These actual C# execution tests are not run here.

### R2-04 — Command inputs reject NUL without banning raw terminal data

**Production:** `ExecTool.cs`, `ExecInteractiveTool.cs`.

A command with decoded NUL could pass parsing and reach database or process-launch failure. Command parsing, browser-session command wrapping and the execution-runtime command validator now reject nonpersistable text before accepting the command.

The rule applies to **commands**, not general file bytes or interactive input. Raw `exec_interactive` input and `input_hex` still permit NUL/control bytes, and literal backslash escape text remains unchanged. Existing command length, timeout and background policies are preserved.

**Tests:** `ExecOutputBoundaryTests.cs` checks both foreground/background command parsing and distinguishes rejected interactive commands from supported raw/hex input. C# tests are unrun.

### R2-05 — Terminal event streaming waits when UTF-8 decoding makes no progress

**Production:** `InteractiveTerminalEvents.cs`.

An interactive stream may have unread raw bytes that are only the leading bytes of a multibyte UTF-8 character. The decoder correctly returns no completed text and leaves its raw offset unchanged while the session is running. The SSE path previously treated `HasMore` alone as a reason for another zero-wait read, creating repeated runtime reads and heartbeats until another byte arrived.

Immediate draining now requires both raw backlog and positive decoded-offset progress. Otherwise the next read uses the normal long-poll wait. Fully decodable backlogs still drain without waiting, and the normal terminal state path remains intact. No polling timer or extra worker is introduced.

**Tests:** two added PostgreSQL-backed terminal-endpoint cases cover no-progress partial UTF-8 and normal backlog, including exact requested offsets/wait values. They have not been executed.

### R2-06 — Interactive output keeps raw offsets while producing persistable audit text

**Production:** `ExecInteractiveRuntime.cs`.

The decoded interactive output is used directly in the tool's PostgreSQL audit text. NUL was a valid decoded Rune and therefore could cause that audit write to fail even though the terminal session itself remained functional.

Only the decoded view maps NUL to U+FFFD before enforcing its output byte budget. Raw session bytes, offsets and binary input remain unchanged. A chunk can consume fewer raw bytes when replacements expand; continuation resumes at the exact raw offset. The existing `HasMore`/terminal behavior remains the authority for pagination.

**Tests:** an added real-process C# test produces 30,000 NUL bytes and a newline, verifies bounded/persistable chunks, final raw offsets and the expected audit view. It is not executed in this environment.

### R2-07 — Error reporting cannot fail on the invalid text it reports

**Production:** `TextBounds.cs`, `RunWorker.cs`, `ExecTool.cs`, `ExecInteractiveRuntime.cs`, `ExecJobWorker.cs`.

An exception message can quote invalid command/provider/runtime text. Truncation alone preserves NUL/unpaired UTF-16 and can turn a failure diagnostic into another failed persistence operation. Background jobs also accept returned runtime error strings directly at final completion.

`TextBounds.BoundDiagnostic` first applies the existing UTF-16 size contract, then repairs only the bounded diagnostic copy when necessary. Execution and run diagnostic helpers reuse it. Foreground tool-error persistence and background terminal-error persistence normalize at their final text boundary, including a returned background result that never threw. Valid diagnostics use the fast path. User input, executable commands, raw terminal bytes and the original exception object are not rewritten.

Background status, cancellation precedence, output paths/counts, wake transaction and quarantine policies remain unchanged. A real database failure still follows existing failure handling; this does not promise that all terminal writes can succeed through an outage.

**Tests:** `TextBoundsTests.cs` checks bounds/source preservation/valid supplementary characters. Two new PostgreSQL-backed background-worker tests inject returned and thrown NUL/surrogate diagnostics, verify terminal status and a completion wake. These tests are authored, not run.

### R2-08 — Wiki frontend query bounds match the Unicode-scalar API contract

**Production:** `web/src/memoryWikiState.ts`.

The frontend used `.slice(0, 200)`, a UTF-16 code-unit limit, while the API uses 200 Unicode scalars. It could split a supplementary character at the boundary and discard half the permissible all-emoji input.

The function now advances through at most 200 code points and slices at the corresponding UTF-16 boundary, without allocating an array for the entire input. Trimming and ASCII semantics remain. This does not add a network request or change the query's meaning.

**Tests actually executed:** both added production-module regressions fail against the original function and pass after the change. The complete `memoryWikiState.test.ts` file passes all seven tests. The before/after logs are included.

### R2-09 — Memory tools and the Wiki query endpoint reject unpersistable text before database work

**Production:** `MemoryTools.cs`, `MemoryWikiEndpoints.cs`.

The flat memory-tool preflight decoded strings to catch malformed Unicode but still admitted NUL in values/names later used by PostgreSQL. The Wiki list endpoint checked trimmed emptiness/scalar count, not persistability.

The memory preflight now rejects decoded NUL and malformed strings with a fixed argument error. The API rejects invalid queries with its ordinary 400 envelope before database access. Literal escape strings, valid accented/CJK/supplementary text and normal empty/length policies remain unchanged. No global binary-data ban or sanitization of user facts is introduced.

**Tests:** new parser theory/positive cases and three TestServer API cases are included. They have not been compiled/executed. The frontend Unicode behavior is independently executed as described above.

### R2-10 — Speech text is validated and malformed transcription is a provider failure

**Production:** `ProviderCapabilities.cs`, `OpenAiSpeechProviderAdapters.cs`.

Speech request/transcription text could contain NUL or malformed UTF-16. A deferred JSON decoding exception in transcription could escape as a generic runtime error instead of a provider protocol failure.

The shared speech contracts require persistable text. The transcription parser narrowly translates invalid JSON string decoding into a fixed `ProviderProtocolException`, while preserving existing protocol exceptions and successful trimming behavior. Voice/language metadata uses the strengthened common text contract. Audio bytes, formats, streaming limits, existing TTS chunking and provider settings are unchanged.

**Tests:** five adapter-response theory cases plus a contract case with invalid/valid text are added; they are not run here.

## 4. Verification actually performed

| Check | Observed result | Meaning |
|---|---|---|
| Original complete web command | 278 pass, six files fail to load | Baseline dependency limitations recorded, not a green full suite. |
| Final complete web command | 280 pass, same six files fail to load | Two new successful query regressions; full command still exits nonzero. |
| All runnable web files selected explicitly | 35 files; 280 pass, zero fail | Missing-dependency files are listed as excluded, not silently called passing. |
| Wiki production-module before/after | Original five pass/two fail; patched seven pass | Actual regression reproduction, not a rewritten reference model. |
| Native launcher relay lifecycle | Pass before and after | Existing native suite executed. |
| Native launcher command lifecycle | Pass before and after | Intentional fault-injection diagnostics in logs are expected by the suite. |
| GCC launcher static analysis | `-O2 -Wall -Wextra -Werror -fanalyzer`, exit 0 | Native code unchanged; the analyzer reported no diagnostics. |
| TypeScript syntax | 90 TS/TSX files, zero parse diagnostics | Supplemental TypeScript 5.8.3, not pinned full-project type checking. |
| Strict changed-module checking | `memoryWikiState.ts`, zero diagnostics | Real strictness flags, no React/type stubs, no Vite build claim. |
| Cloak bridge/voice syntax | Pass | Node syntax only. |
| Cloak full test command | Dependency-load failures | SDK/native dependencies unavailable; no successful integration claim. |
| Patch applied to clean original ZIP extraction | Pass; 1,618 files compared byte-for-byte | Actual full-source patch verification, not excerpt fixtures. |
| `git diff --check` | Pass | Source/test whitespace check, not `dotnet format`. |

There are **24 added C# test methods / 52 declared Fact or InlineData cases**, including four PostgreSQL-backed test methods. Some cases iterate several inputs internally; those loops are not inflated into a claim of additional executed tests. **All 52 remain uncompiled/unrun.** The inventory lists each method and its file. Existing C# tests are retained without weakening expectations to make unavailable execution look successful.

The six unavailable frontend files are `GoalLedgerTree.test.ts`, `execJobs.test.ts`, `generatedToolImage.test.ts`, `messageBody.test.ts`, `toolMediaPreview.test.ts`, and `transcriptView.test.ts`. Their missing packages are React/ReactDOM. No stub dependencies were installed to bypass them.

Environment: Node 22.16.0, npm 10.9.2, Python 3.13.5, GCC 14.2.0, supplemental TypeScript 5.8.3. Repository-prescribed .NET 10, Node 24/pinned dependencies and TypeScript 7.0.2 are not replaced in source. `dotnet`, C# compilers, PostgreSQL and Docker are unavailable. Package-host DNS was unavailable; historical deployment logs included in the upload do not substitute for current testing.

## 5. Review coverage and unchanged behavior

Every original archive file was inventoried and retained, and changed paths are explicit. The review followed subsystem paths and their supporting tests rather than pretending that reading an inventory executes every branch.

| Domain | Review performed / boundary |
|---|---|
| Merged changes | Compared prior repaired archive to the entire current input; read the three changed production paths and merge-sensitive tests. Preserve current goal diagnostics and deliberate preamble-retry removal. |
| Provider execution | Traced chat parsing, partial-output publication, common contracts, native buffer mutations, final persistence, speech text/media and relevant error boundaries. No live provider or .NET execution. |
| Execution tools | Traced foreground capture/spill, command parsing, background job claim/result/completion, terminal decoding/event progress, native launcher ownership and existing tests. Native C tests/analyzer run; managed execution tests not run. |
| Goals, skills, context | Inspected persisted delta/projection, selection/retention, private learning, source handling and related run integration for interactions with these edits. No goal/skill model call, context rotation or new schema is added. Database and native concurrency remain untested here. |
| API, memory and channels | Reviewed owned memory queries, strict tool parsing, API error boundary, channel conversation/input control and voice/media paths. Changed only validated text boundaries; no authorization model or channel routing changes. |
| Files/media | Reviewed confined file operations, streaming limits, output identity, image/video/audio handling and earlier discovery bound. Binary file and terminal capabilities remain supported. No new claim of full media-codec fuzz coverage. |
| Persistence/retention/startup | Inspected scope assignment, wake associations, source governance and existing lifecycle contracts in relation to changed output/diagnostic data. No migration or speculative lock redesign; PostgreSQL states are not execution-verified. |
| Web/Cloak | Available web tests and all TS/TSX syntax checks run; changed Wiki module strictly checked. Existing comparator/notification/queue fixes retained. React/browser and SDK integration unrun. |
| Deploy/build | Input manifests, package pins and deployment evidence retained. No deploy or package changes. Local native analyzer/test results are separate from earlier reported production deployments. |

Broader current design/completion concerns are **not silently labeled repaired**: automatic skill-selection timing remains at its existing supported boundaries; proof-set retirement suppression remains conservative; identical-body independent evidence merging is not redesigned; runtime admission/cancellation cannot undo external side effects already accepted. These need their own source/database/live-provider validation if changed. Their presence does not justify rolling back tested features or inventing a replacement orchestration system in this patch.

No report can truthfully infer universal branch completeness from the available tests. This package therefore makes a narrower supported claim: the listed defects have concrete source repairs and regression coverage, executable checks passed as itemized, and the complete current source is packaged without reverting merged changes. It does not assert all other possible inputs, process schedules, filesystem failures, database interleavings or native protocol behavior have been proven correct.

## 6. Required release verification

Use the actual pinned toolchain and an isolated, disposable **`harness_test`** PostgreSQL database. Never run database tests against the application database or its production secret. Use the tracked helper with a legitimate test-secret configuration; this review has not invoked remote infrastructure.

Run the repository's existing README verification workflow:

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
git diff --check
```

Explicitly execute the four new PostgreSQL-backed tests, the actual shell/interactive-output cases, the callback identity and prefix-preservation tests, and the speech/HTTP contracts. Exercise process cancellation, delayed multibyte terminal output, binary foreground/background output and a failing execution runtime in integration. Verify ordinary file binary mode, raw terminal input and literal JSON escapes still work. Run native/deferred provider smoke tests and rendered frontend/Cloak tests with real dependencies before deployment. A missing required dependency/test is a recorded limitation, not a pass.

## 7. Evidence and package integrity

`review/remediation-round2/` contains the input/prior merge inventory, old/new changed-path hashes, all source-file hashes, full test logs, declared new C# tests, machine-readable verification summary and the supplementary patch. `remediations.patch` is an alternative review/apply representation, **not** a patch to apply again to this already-modified ZIP. Its clean application was checked against a second extraction of the whole current input, and the resulting 1,618 files matched the working source byte-for-byte.

The TS checker source used here is included as execution evidence; its review-runtime paths and supplemental compiler location describe the actual command, not a replacement for `npm run build`. The source inventory deliberately excludes this round's review evidence to avoid recursive hashes. The final archive validator checks every packaged byte, CRCs, path uniqueness and preservation of all original paths. Git internals, temporary fixtures, local compiled analyzer output and downloaded system/toolchain files are not shipped.

`REMEDIATION-ROUND2.md` is the current report. The outside Markdown copy matches it exactly. The detached `.zip.sha256` hashes the actual final ZIP, not an intermediate build or a Git blob. The ZIP remains a complete source artifact with verified limited repairs, not a deployment image or a claim of a new upstream commit.
