# Development and verification

## Repository map

| Path | Responsibility |
|---|---|
| `src/Harness.Server/` | Core/API, concrete stores and readers, provider/channel adapters, hosted work and execution control. |
| `src/Harness.ExecLauncher/` | Native command and PTY supervision/confinement. |
| `src/Harness.CloakAdapter/` | SDK messaging and voice bridge with pinned dependencies. |
| `src/Harness.BrowserRuntime/` | Pinned Playwright distribution. |
| `web/` | React/Vite client and frontend tests. |
| `tests/` | Deterministic, HTTP, provider, database and execution regression fixtures. |
| `scripts/` | Checked-in native/UI/test-database helpers. |
| `deploy/` | Compose initialization and site-specific Kubernetes resources/runbook. |
| `docs/` | Maintained guides and route/configuration references. |
| `review/` | Historical audits and evidence; not application build input. |

Keep the modular monolith. Consolidate concrete identical policies, not merely similar-looking code with different scope, locks, lifetime, credential or failure semantics. Do not edit third-party packages or delete sparse-reference native/ABI members without verifying their external contract. Runtime providers receive compact component instructions and source data, not the documentation corpus.

## Toolchain and workspace

The server targets .NET 10; use Node.js 24 and exact npm lockfiles for supported builds. `global.json` selects Microsoft Testing Platform, and the test project selects the xUnit runner. It does not pin a .NET patch SDK or justify mixing test protocols. Package files/Dockerfiles determine the current TypeScript, SDK and execution-image versions.

Agent workspaces are a different environment from this repository’s host build. Keep commands at the intended project root, prefer bounded scripts with verified inputs, inspect actual toolchain availability, and preserve artifacts under the workspace. Do not repeatedly try system package installation in the read-only exec image. See [Execution](execution.md).

## Model-facing tool failures

When a received tool call fails, return its failure through the matching tool response with the specific reason and applicable corrective action. Preserve the call identity, sibling responses, and original failure status through persistence, replay, compaction and provider translation. A follow-up user message must not substitute for that receipt. Use `PrivateToolFeedback` for private model workflows; its replay metadata preserves the original call when provider templates require normalized IDs or safe argument placeholders.

Recovery belongs to the workflow that owns the operation. Keep attempts, deadlines, input bounds and usage accounting explicit; validate before mutation, and distinguish correctable submissions from cancellation, provider failures and uncertain side effects. Do not fabricate a tool response when no trustworthy call was received.

New user requests, task guidance, historical evidence submitted to a separate summarizer, and later notifications for previously accepted background work have their own input contracts. They do not replace the original tool response. For Chat Completions visual attachments, retain the textual tool receipt before adding the provider's separate visual input.

## Verification

Run from the repository root on the actual intended checkout:

```bash
dotnet restore Harness.slnx
dotnet build Harness.slnx --no-restore
dotnet test --solution Harness.slnx --no-build
dotnet format Harness.slnx --verify-no-changes --no-restore
bash scripts/test-exec-launcher
(cd web && npm ci && npm test && npm run build)
(cd src/Harness.CloakAdapter && npm ci && npm test)
docker compose config --quiet
git diff --check
```

Linux/GCC headers are required for native launcher checks. Complete frontend tests require the pinned React packages; missing-module load errors are not passing or skipped assertions. A supplemental TypeScript syntax check does not replace the project’s actual compiler/build.

### Isolated PostgreSQL

The full backend integration suite requires a disposable **`harness_test`** database. Never use the production `harness` database or its `harness-postgres-client` secret. Without `HARNESS_TEST_POSTGRES`, database-backed facts are skipped and must be reported as such.

For the checked-in Kubernetes test environment:

```bash
scripts/test-with-kubernetes-test-postgres
scripts/with-kubernetes-test-postgres \
  dotnet test --solution Harness.slnx --no-build
```

Run one database test process at a time against this shared test database. Separate test processes can conflict during fixture setup and cleanup, leaving rows that interfere with tests of global work selection.

The wrapper validates the test-only secret’s host, port, database, username and password selectors against its metadata, refuses the production secret, and supplies credentials to the validator over standard input rather than printing them. Use nonsecret namespace/secret-name overrides only when they select another deliberately provisioned test target. Do not place a test connection string in `.env`, shell startup, history or committed fixtures.

Test fresh bootstrap and repeat upgrades, active-run exclusion, request/attachment identity, scope isolation, source/version races, cancellation/settlement, summary input/admission, and role-specific providers. Use deterministic barriers instead of sleeps for lock races, controlled clocks for retention, and real saved output for outcome checks. A mock response proves only the mocked contract.

### Browser and provider checks

With existing Chromium/FFmpeg and installed browser-runtime dependencies:

```bash
npm --prefix web run test:media
npm --prefix web run test:skills
```

These use the project’s UI smoke harnesses; they do not install browsers automatically or certify a real model’s visual understanding. The native `src/Harness.BrowserRuntime` npm dependencies must also be installed from its own lockfile (`npm --prefix src/Harness.BrowserRuntime ci`); `web` dependency installation alone does not populate that directory. Set `HARNESS_TEST_CHROMIUM_EXECUTABLE` only to an installed compatible executable when needed. Test the relevant live provider’s schema/tokenization/tool/media boundary separately without unbounded exploratory calls or production mutations.

The native Codex code-mode host check has its own script and prerequisites; read its header before execution. Passing generic HTTP tests does not establish that the pinned app-server protocol or authenticated deployment works.

## Local development

Use Compose for the complete topology when possible. Running `dotnet run` alone does not create the execution sidecar, authentication state, database extension, or secrets. For split host development, explicitly configure the required server keys, provide the authenticated exec socket/token and workspace mapping, and preserve the same security boundaries. Do not copy an obsolete one-line startup command that omits the sidecar.

The web dev server is started from `web` after `npm ci`. Inspect `vite.config.ts` for the configured API proxy and bind the backend to that intended address. Endpoint defaults differ between container and host loopback; test reachability from the actual caller.

## Change discipline

Keep changes focused and source-backed. Preserve authorization, source ownership, callback ordering, transaction boundaries, cancellation, payload budgets and unknown/failure semantics. Add a regression that fails on the original behavior when possible. Updating a test to call the real production seam is appropriate; removing an assertion to make a missing environment look green is not.

Do not claim a model/provider is current from an archived log, a path is safe from its extension, or a method is unused solely from a text search. Exact byte comparisons and type/contract checks constrain a refactor but do not execute its database or runtime behavior.

## Documentation maintenance

The root README contains orientation, quick start and links—not every tool argument, API row, incident and provider investigation. `docs/README.md` is the active index. Keep one home for each contract; link to source for implementation detail. When behavior changes, update the affected guide and API/configuration entry rather than appending another competing work-note document.

Put dated investigations, proposed plans, rollout evidence and raw logs in a separate indexed historical bundle under `review/`. Label baseline, status, whether checks actually ran, and sensitive-data handling. Historical documents are not automatically promotion-ready instructions. Avoid archiving secrets, and do not publish the preserved diagnostic archive without review: existing records may contain private conversation or environment information.

Before publishing documentation changes, verify relative file/heading links, match API rows to their registrations, and check examples against the current source contracts. Keep versioned review results in the [review index](../review/README.md), not as claims about what the current tree has passed. Documentation checks do not replace compilation, database tests, or provider validation.

## Implementation reference

[`Harness.Server.csproj`](../src/Harness.Server/Harness.Server.csproj); [`Harness.Server.Tests.csproj`](../tests/Harness.Server.Tests/Harness.Server.Tests.csproj); [`global.json`](../global.json); [`package.json`](../web/package.json); [`with-kubernetes-test-postgres`](../scripts/with-kubernetes-test-postgres); [`test-exec-launcher`](../scripts/test-exec-launcher); [`test-media-previews.mjs`](../scripts/test-media-previews.mjs).

[Documentation index](README.md) · [Project README](../README.md)
