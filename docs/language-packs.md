# Language packs

A language pack adds a language server (diagnostics and navigation), optional diagnostics-only linters, an optional formatter, optional on-demand [project checks](#project-checks) and, where the execution image lacks one, a toolchain. Packs are installation-wide tools: an owner installs them from **Settings → Language packs** onto a persistent tools volume that the execution sidecar mounts read-only, so adding a language needs no image rebuild. This guide is the home of the pack format, the install and runtime contracts, and the model-facing behaviour.

## Shipped packs

This server build offers nine packs (`src/Harness.Server/LanguagePacks/*.json`). Every artifact is pinned by URL, exact byte count and sha256 computed from the official release file and compared with the publisher's own digest (release `.sha256` files, the PyPI, npm and Open VSX digests or GitHub's asset digest); the licences were checked in the archive and the upstream repository.

| Pack | Language server | Linter | Formatter | Project checks | Toolchain / image tools |
|---|---|---|---|---|---|
| `c-cpp` | clangd 23.1.0 (`clangd-linux-23.1.0.zip`, Apache-2.0 WITH LLVM-exception), `--clang-tidy` | — | clang-format 23.1.3 (PyPI wheel, Apache-2.0 WITH LLVM-exception), stdin | clang-tidy 23.1.4 (PyPI wheel, same licence), `files`, needs `compile_commands.json` at the root | compilers from the image (`build-essential`, libc headers) |
| `python` | Pyright 1.1.414 (npm, MIT) | `ruff server` 0.17.3 (MIT) | `ruff format`, stdin | `ruff check`, `files` | `ruff` on PATH; `UV_LINK_MODE=hardlink`; needs `/usr/local/bin/node` and `python3` from the image |
| `typescript` | TypeScript 7.0.2 native (`@typescript/typescript-linux-x64`, Apache-2.0), `tsc --lsp` | ESLint language server (vscode-eslint 3.0.34 VSIX from Open VSX, MIT) with the project's own `eslint`, only in roots with an ESLint configuration | Prettier 3.9.10 (MIT), stdin | `tsc --noEmit` (incremental), `project`, needs `tsconfig.json`; the project's `eslint`, `files`, needs an ESLint configuration and `node_modules/eslint` | needs `/usr/local/bin/node` |
| `csharp` | csharp-ls 0.28.0 (NuGet, MIT) on the pack's SDK | — | CSharpier 1.3.0 (NuGet, MIT), stdin | — | .NET SDK 10.0.403 (MIT) on PATH with `DOTNET_ROOT` and telemetry/first-run opt-outs |
| `rust` | rust-analyzer 1.99.1 from the image's toolchain (MIT OR Apache-2.0) with `rust-src` 1.99.1 from the pack (static.rust-lang.org, MIT OR Apache-2.0) | — | rustfmt 1.99.1 from the image, stdin (edition 2021) | `cargo clippy --all-targets --offline`, `project`, needs `Cargo.toml` | cargo, rustc, clippy, rustfmt and rust-analyzer under `/opt/harness-rust` (image) |
| `go` | gopls v0.24.0, built in the image (BSD-3-Clause) | — | gofmt 1.27.3 from the image, stdin | `go vet -json` and staticcheck 2026.2.2 (GitHub release, MIT), `project`, need `go.mod` | go 1.27.3 under `/opt/go` and gopls under `/opt/harness-go-tools` (image); `staticcheck` on PATH |
| `bash` | bash-language-server 5.8.1 (bash-ide-vscode 1.43.2 VSIX from Open VSX, MIT, with its bundled dependencies) with ShellCheck 0.11.0 (GitHub release, GPL-3.0-or-later) | — | — | `shellcheck -f json1`, `files` | `shellcheck` on PATH; needs `/usr/local/bin/node` |
| `yaml` | yaml-language-server (vscode-yaml 2.0.0 VSIX, Red Hat's GitHub release, MIT), schema store off | — | Prettier 3.9.10, stdin | — | needs `/usr/local/bin/node` |
| `json` | VS Code JSON language server 1.95.3 (json-language-features VSIX from Open VSX, MIT), local schemas only | — | Prettier 3.9.10, stdin | — | needs `/usr/local/bin/node` |

Selection notes (measured 2026-10-26 on the host and in the execution image; see the slice report for numbers):

- **Pyright over basedpyright:** equal protocol support, but basedpyright's default mode reported 21 warnings on a plain untyped file where Pyright reported none.
- **TypeScript 7 native over typescript-language-server + TypeScript 6:** the same LSP features, pull diagnostics, about 50 MiB resident instead of 260–480 MiB, and no Node process. npm `typescript@latest` is 7.x, which no longer ships tsserver. Projects pinned to TypeScript 6 or earlier may see slightly different diagnostics; their own `tsc` remains the authoritative build.
- **Prettier over Biome:** it honours the `.prettierrc`/`.editorconfig` files most projects already have.
- **csharp-ls over the Roslyn LSP:** a standard LSP server on nuget.org; the Roslyn server needs editor-specific project-loading notifications and a separate feed.
- **CSharpier over `dotnet format`:** `dotnet format whitespace --folder` enumerates every directory above the file for `.editorconfig` and fails inside the sandbox (the parent of a workspace is not readable). CSharpier uses its own fixed style (`.csharpierrc`), so enable formatting only for projects that use it; project-mode `dotnet format` still works from `exec`.
- **.NET SDK 10.0.403 over 10.0.401:** it carries two later runtime security releases with identical behaviour.

## Manifest format (`harness.language-pack/1`)

A manifest is one UTF-8 JSON object of at most 64 KiB. Parsing is strict: unknown or repeated properties, out-of-range values and undeclared placeholders are rejected with the JSON path of the first problem (`LanguagePackManifest.Parse`).

| Field | Contract |
|---|---|
| `schema` | `"harness.language-pack/1"`. |
| `id`, `version` | Pack identity; `id` matches `^[a-z][a-z0-9-]{0,31}$`, `version` is letters, digits and `. + _ -` without `..`. Both are path segments of the install. |
| `language`, `summary`, `notes` | Display text; `notes` (≤ 2,000 characters) are the toolchain notes shown in Settings and offered to the coding overlay. |
| `files` | 1–32 `{pattern, language_id}`: `*.ext` or an exact file name, matched case-sensitively on the file name; `language_id` is the LSP language identifier. Installed packs may not share a pattern. |
| `requires` | Image tools `{name, path}` (absolute). A pack whose tool is missing reports `unavailable` instead of starting. |
| `components` | 1–8 `{id, name, version, licence (SPDX), licence_url, artifact, executables?}`. `artifact` = `{url (https), bytes (exact), sha256, archive ("zip" or "tar.gz"), strip_prefix?, max_unpacked_bytes, max_entries}`. `executables` are paths after stripping that must exist and are made `0755`. |
| `language_server` | `{id, command, args?, environment?, initialization_options?, settings?, memory_limit_mib (64–4096), startup_timeout_seconds (1–120), idle_timeout_minutes? (1–240)}`. `settings` answers `workspace/configuration` by section (the empty section is the whole object) and is sent once with `workspace/didChangeConfiguration`. `idle_timeout_minutes` is the session's idle grace (default 60; see [Runtime](#runtime-in-the-execution-sidecar)). |
| `linters` | 0–2 more servers of the same shape (without `idle_timeout_minutes`) whose diagnostics are merged (navigation uses the language server only). `when_files?` (1–16 root marker names, `*` wildcards) starts a linter only in roots holding one of them, so a project without, for example, an ESLint configuration pays nothing for it; the root is re-checked on every request and a session whose linter set changed (a configuration created or removed) is restarted. |
| `formatter` | `{id, command, args?, environment?, mode ("stdin" or "in_place"), timeout_seconds (1–60)}`; an `in_place` formatter must name `${file}`. |
| `toolchain` | `{path?, environment?}`: directories inside components added to command `PATH` after the root's `.tools/bin`, and variables (toolchain roots, installer link modes) set for `exec`, PTYs and the pack's own processes. Two installed packs may not set one variable differently. |
| `default_ignores` | gitignore patterns offered when a project is created; directory patterns (`name/`) are also skipped by full `files` project checks. |
| `project_checks` | 0–2 on-demand checks, see [Project checks](#project-checks). |

`command` is `${tool:NAME}` or `${component:ID}/relative/path`. Strings in `args`, `environment`, `initialization_options` and `settings` may use `${component:ID}`, `${tool:NAME}`, `${pack}` and `${root}` (the execution root); formatter arguments may also use `${file}` (the absolute target file); project-check arguments and variables may also use `${scratch}` (the check's persistent cache directory) and their arguments `${files}` (one whole argument that becomes one argument per file). Environment names are `^[A-Z_][A-Z0-9_]{0,63}$`; names the execution environment owns (`PATH`, `HOME`, `TMPDIR`, `SHELL`, locale/time-zone variables, `BASH_ENV`, `ENV`, `IFS` and similar) and every `LD_*` name are refused.

## Installation

`/api/language-packs` ([API](api.md#language-packs)) lists the packs this server offers with their state, and accepts one install or uninstall at a time per pack; operations run in order on the server's `LanguagePackManager`, never on the HTTP request. Progress (phase, component, bytes) is kept in memory; state and the last error persist in `language_pack_installations`.

An install:

1. Refuses a pack whose file patterns or toolchain variables conflict with another installed pack.
2. Downloads each component over HTTPS into a private stage `.staging/<random>/downloads/` (redirects followed manually, at most five, every hop https; no proxy, cookies or decompression). The byte count and sha256 are checked while streaming; more bytes than pinned, a different `Content-Length`, a short body or a different digest fails. The deadline is 60 s plus the time at 512 KiB/s (at most 45 minutes), with a 60 s read-inactivity bound.
3. Extracts each archive into `.staging/<random>/pack/components/<component>/`. Entry names are normalized and must be safe relative paths below `strip_prefix`; absolute paths, `..`, backslashes, duplicates, files beneath files, symbolic links, hard links, device files and FIFOs are refused, and the entry count and the bytes actually written are bounded by the manifest. Files are `0644` (or `0755` when the archive marks them executable or the manifest lists them), directories `0755`; ownership, setuid/setgid/sticky bits and timestamps are not applied. No link is ever created, so no write can pass through one.
4. Writes `manifest.json` (the exact shipped bytes; their sha256 is the manifest identity), makes the staged files durable (`syncfs`), and publishes: the stage is renamed to a new unique directory `packs/<id>/<version>-<random>/`, then `packs/index.json` is replaced atomically (temporary file, fsync, rename, directory fsync). The index is the commit point and nothing published is moved before it: a failure before the rename removes the new directory again, so the published state is always the old pack or the new one. Other directories of the pack are then retired.

Any failure deletes the stage and records the error; a failed upgrade keeps the published version. Uninstall removes the pack from the index first (also a pack whose files failed verification), then retires its files. Retired trees move to `.trash/` and are deleted 15 minutes later by the next operation, or at startup: language servers and commands that still use an old toolchain keep working through the switch (the sidecar restarts sessions of a changed pack within its 15 s housekeeping pass; a command running longer than the grace can lose files it loads lazily). At startup the server removes abandoned `.staging/`, `.trash/` and unpublished version trees, re-reads and verifies every published manifest against the index, and reconciles the database with the index: interrupted operations end with an error, active versions follow the index. A tools volume that is missing or not writable leaves the rest of Harness running and reports `toolsVolume.available: false`.

The volume holds only verified upstream release files. Its layout:

```
<Tools:RootPath>/packs/index.json                          (harness.language-pack-index/2: id, version, manifest_sha256, directory)
<Tools:RootPath>/packs/<id>/<version>-<random>/manifest.json
<Tools:RootPath>/packs/<id>/<version>-<random>/components/<component>/...
<Tools:RootPath>/.staging/   .trash/
```

The server writes it at `Tools:RootPath` (default `/var/lib/harness/tools`); the sidecar mounts the same tree read-only at `/opt/harness-tools`, which the launcher's sandbox already grants read and execute ([Kubernetes runbook](../deploy/kubernetes/README.md#language-pack-tools-volume)). The nine packs use about 1.4 GiB installed (csharp 740 MiB, c-cpp 380 MiB, the others under 125 MiB each).

## Runtime in the execution sidecar

Language servers run in the execution sidecar (`LanguageServerManager`), one session per (execution root, pack), started on first use and then kept warm for the pack's idle grace, so a conversation's turns do not pay a cold start or re-indexing again. Warmth never outranks memory: admission still evicts the least recently used idle session when the session count or the language-server budget needs room, and housekeeping stops idle sessions while the sidecar's cgroup is under memory pressure, so commands keep the memory they need (within one 15 s housekeeping pass). Each server process is launched exactly like a command: through the trusted launcher, confined by Landlock to its execution root (read/write) plus the fixed system paths, which include `/opt` (read/execute) and `/tmp` (shared volatile), with the command environment (`HOME`/`TMPDIR` inside the root, PATH with pack toolchains, no server secrets) plus the pack's variables. The sidecar resolves the pack from the published index by id and exact version and verifies the manifest digest; a pack that changed or was removed stops its sessions at the next housekeeping pass (every 15 s).

Limits (the sidecar has 2 CPU / 3 GiB shared with commands, PTYs and browsers):

| Bound | Default |
|---|---|
| Concurrent sessions | 3; the least recently used idle session is stopped to admit another |
| Language-server memory | 1.5 GiB in total, measured from `/proc` at admission (an unmeasured session counts at its manifest limits); a server above its own `memory_limit_mib` is stopped and restarts with backoff |
| Idle grace | the pack's `idle_timeout_minutes`, else 60 minutes, without a use (sync, diagnostics including listing analysed files, navigation); the indexing servers (rust-analyzer, gopls) keep 90 |
| Memory pressure | while the sidecar cgroup uses more than 80 % of `memory.max` (cgroup v2), each housekeeping pass stops the least recently used idle sessions, one per 5 % above the threshold |
| Open documents per session | 64 (least recently used are closed) |
| Document size | 1 MiB (formatting: 256 KiB) |
| LSP message | 16 MiB body, 4 KiB header block |
| Diagnostics kept | 500 per file and 2,000 files per server, capped when they arrive, and 32 MiB per server (oldest files dropped first); replies carry at most 200 per file and 500 in total |
| Requests | navigation 15 s; initialize per manifest; shutdown 3 s then process termination |
| Crashes | any server of a session (language server or linter) ending is a session crash; every server restarts together after 1, 2, 4 … s (at most 60 s); 5 crashes within 10 minutes disable the session for 10 minutes |
| Stalled input | a write the server does not read within 10 s kills the server (counted as a crash); replies to server requests never block reading its output |
| Formatters | 2 concurrent, each within its manifest timeout |

JSON-RPC framing is strict: a missing, repeated, non-decimal or oversized `Content-Length`, an unknown header, a non-UTF-8 charset, a bare LF line ending or a non-JSON body ends the connection and counts as a crash (the stream position is no longer trustworthy). Server requests are answered: `workspace/configuration` from the manifest settings (`null` for an unknown section), `workspace/workspaceFolders` with the root, `workspace/applyEdit` with `applied: false` (Harness changes files only through its file tools), registration/progress/refresh requests with `null`, others with `MethodNotFound`. Documents are synchronized with full text; positions are negotiated as UTF-32 when the server supports it and converted from UTF-16 or UTF-8 otherwise, so tools always speak 1-based lines and Unicode-scalar columns. Servers with `diagnosticProvider` are pulled; others are waited on for `publishDiagnostics` of the document version (or, without versions, the first publication after the change; such a server's late publication for the previous text can then be taken as current). Documents are matched by decoded absolute path, so a server's own URI percent-encoding does not matter. Session stops (idle, eviction, pack change) run outside the admission lock, so a slow shutdown never delays other roots. Documents changed on disk by other means are re-read when a tool next names them; servers are not sent file-watch events.

The sidecar endpoints (`/v1/language/sync|diagnostics|navigate|format|status|project-check`, [`LanguageServerEndpoints.cs`](../src/Harness.Server/LanguageServerEndpoints.cs)) sit behind the runtime's bearer token, take the exec control protocol v3 root descriptor and reject unknown properties. Agent roots and coding worktree roots (Build and Plan mode) are accepted; project roots are not (`ResolveRoot`). A session is keyed by the whole descriptor, so a conversation switching mode gets a new session under the new policy. Language servers and formatters run under the root's sandbox policy, exactly as `exec` does: in Plan mode the worktree is read-only and only `.harness/plans`, `.harness/exec-output`, `.harness/exec-jobs`, `.home` and `.tmp` are writable, so `HOME`, `TMPDIR` and the toolchain caches point there; an in-place formatter cannot rewrite a file in Plan mode (file tools are refused there anyway).

## Project checks

A pack may declare up to two project checks: command-line analysers that look at the whole worktree (or at changed files) rather than at the open documents of a language server. They exist for the project-wide diagnostics view of coding conversations; nothing runs them at install, at startup or on a timer, only a server request (`LanguagePackProjectChecks.RunAsync`, [`LanguagePackProjectChecks.cs`](../src/Harness.Server/LanguagePackProjectChecks.cs)).

### Manifest

`project_checks[]` = `{id, name, command, args?, file_args?, environment?, output, timeout_seconds (1–600), scope, when_files?, files?, requires_paths?, config_files?, default_args?}`, parsed as strictly as the rest of the manifest:

| Field | Contract |
|---|---|
| `scope` | `project`: always analyses the whole root (cargo, go vet, staticcheck, tsc). `files`: takes a file list through `${files}`: a full run passes every matching file of the worktree (path order, links not followed, hidden directories, `node_modules`, `target`, `vendor`, `__pycache__` and the pack's directory `default_ignores` skipped, at most 5,000 files), a scoped run the changed files. |
| `args`, `file_args` | Arguments of a full run and of a scoped run (`file_args`, only for `files` checks, default `args`); a `files` check passes `${files}` in the arguments it uses for scoped runs. File paths are passed as `./relative`. |
| `output` | The parser: `gcc` (GCC/Clang/clang-tidy `file:line:col: severity: message [code]`, notes dropped), `cargo-json` (`--message-format=json` compiler messages, primary span, duplicates across targets dropped), `go-vet-json` (`go vet -json` objects on standard output, plus the `file:line:col` errors of packages that do not compile on standard error), `staticcheck-json`, `ruff-json`, `eslint-json`, `shellcheck-json1`, `tsc` (`--pretty false`, continuation lines joined). Each tool's documented machine format where it has one; no shipped tool needs SARIF, so no SARIF parser is carried. |
| `when_files` | Root marker names (`*` wildcards), one of which must exist, else the check is `skipped`. |
| `files` | File-name patterns of the check (default: the pack's `files`). |
| `requires_paths` | Root-relative paths that must all exist (for example `node_modules/eslint/bin/eslint.js`), else `unavailable` with the path named. |
| `config_files`, `default_args` | Declared together: `default_args` follow the command only when none of the `config_files` exists at the root, so a project's own configuration (a `.clang-tidy`) is never extended with the pack's defaults. |
| `environment` | Variables for the check (for example `CARGO_TARGET_DIR=${scratch}/target`, `GOCACHE=${scratch}/go-build`); the reserved names of the other environments stay refused. |

Severities are normalized to `error`, `warning`, `info` and `hint`: ESLint 2 → error and 1 → warning (a fatal parse error is an error); ShellCheck `style` → hint; ruff findings are warnings (syntax errors errors); staticcheck labels every finding `error` unless configured, so its findings are warnings and only packages that do not compile are errors; go vet findings are warnings and type errors errors.

### Sidecar endpoint and client

`POST /v1/language/project-check` (behind the runtime token like every control endpoint) takes `{root, packs?, timeoutSeconds (1–1800), changedPaths?}`: a coding worktree descriptor (Build or Plan mode; agent and project roots are refused with 400), pack ids (null: every published pack with checks; an id that is not installed reports `unavailable`), the request's time budget shared by all its checks, and optionally up to 2,000 changed root-relative paths. It replies `{packs: [{pack, check, status, durationMs, analyzedFiles?, truncated, totals {error, warning, info, hint}, items [{path, line, column, severity, message (≤ 500), source, code?}], message?, packVersion?, scope, scopedPaths?, cpuMs?, peakRssBytes?}]}`, one entry per check in pack-id then manifest order:

- `status`: `ok` (the tool exited 0, or with its "findings" status and at least one finding), `timeout` (the check's `timeout_seconds` or the request budget ran out; findings printed before the stop are still listed and the result is `truncated`), `failed` (another exit status, unreadable output, the memory bound; `message` carries the tool's last standard-error lines), `unavailable` (pack, image tool or required path missing), `skipped` (no marker, or no changed path concerns the check).
- `changedPaths` scopes the run: a check runs only when a changed file matches its file patterns or its markers; a `files` check analyses just the changed files that still exist and lists every changed path it covered (deleted ones too) in `scopedPaths`, whose earlier items its items replace. When only a configuration marker changed, the `files` check re-checks everything (`scopedPaths` absent). `project` checks always cover the root.
- Item paths are root-relative; findings outside the worktree (system headers, dependencies) are dropped and counted in `message`.
- Bounds: 2,000 items per check (errors first, then by path and position; `totals` count every finding), 4 MiB of captured output per parsed stream (complete lines or JSON elements before the cut are still read), 1.5 GiB resident per check (sampled from `/proc` every 200 ms; above it the check is stopped and `failed`), and the reply within the runtime transport's 1 MiB (the largest item lists give up their lowest-ranked items first, `truncated`). `cpuMs` and `peakRssBytes` are those samples.

`LanguagePackProjectChecks.RunAsync(root, packIds?, token)` runs a full pass (15-minute budget); the overload `RunAsync(root, packIds?, changedPaths?, timeout, token)` scopes it. Only installed packs that declare checks are sent; a runtime or transport failure becomes one `unavailable` result per pack instead of an exception.

### Execution

Checks run one at a time across the sidecar, at `nice -n 10`, through the trusted launcher with their own policy: the worktree read and execute only, the repository read only, and the check's scratch directory writable, in either mode. A check that writes into the worktree fails (the runtime tests and the language-runtime gate prove it). The scratch directory is `<project>/caches/project-checks/<conversation>/<pack>.<check>/` on the workspace volume, outside the worktree and not writable by the conversation's own commands. It holds `HOME`, `TMPDIR` (emptied before each run), the XDG directories and whatever the pack points there through `${scratch}` (`CARGO_TARGET_DIR`, `GOCACHE`, the ESLint, ruff and tsc caches), and persists between runs so a repeated check is incremental. Each check directory is bounded to 2 GiB (cleared after a run that exceeds it), a project's check caches to 6 GiB (least recently used first), caches unused for 14 days are removed, and caches of a worktree that no longer exists are removed at the project's next check request.

Checks have no network: `HTTP(S)_PROXY`/`ALL_PROXY` (both spellings) point at a closed local port, `NO_PROXY` is empty, and cargo (`CARGO_NET_OFFLINE`), Go (`GOPROXY=off`, `GOTOOLCHAIN=local`), npm, pip and uv are switched offline. This is configuration, not a kernel rule: the launcher does not restrict sockets (Landlock's TCP rules would need a launcher change), so a check that opens raw sockets itself could still reach the network the sidecar has. Dependencies come from what the conversation already fetched (cargo's `.home/.cargo`, Go's `.home/go/pkg/mod`, the project's `node_modules`); a missing one fails the check with the tool's own message.

## Model-facing behaviour

### After `file_edit` and `file_create`

When an installed pack handles the file and the call changed it, the result gains, after the existing fields:

- `format` (only when the root enables formatting): `status` `formatted` with `formatted: true`, the new `sha256` (use it as the next `expected_sha256`) and the formatter's `diff` (the file-tool diff shape); or `unchanged`, `failed`, `timeout`, `conflict` (the file changed meanwhile; the formatted text was not written), `skipped` or `config_error`, with `formatted: false` and an `error`. A stdin formatter's output is written through the same confined, revision-checked replacement as `file_create`; an in-place formatter runs confined to the root and only when the file still holds the edited text (no shipped pack uses in-place mode). Formatting never loses the edit.
- `diagnostics`: `status` (`ok`, `timeout`, `starting`, `unavailable`, `unsupported`, `failed`, `skipped`), `language_pack`, `complete`, `baseline`, and either `new` / `resolved` (relative to the file before this call, at most 25 / 10 items) or, when no baseline could be analysed, `current` (at most 25), plus `totals` per severity after the edit and `omitted_*` counts. Items are `{severity, line, column, message (≤ 500 characters), source?, code?}`. When the reply had to be truncated (more than 200 problems), no delta is computed: `baseline` is `unavailable`, `current` lists the first problems and `totals` still count all of them. The delta compares problems as a multiset of (severity, source, code, message), ignoring position, so a problem that only moved is neither new nor resolved; positions are those after the edit.

The before-edit text is read (confined, ≤ 1 MiB) before the file tool runs; a document already open in the session uses its current analysis. The wait is bounded to 5 s (plus transport grace): a server still starting returns `starting` and keeps analysing, so the next edit or a `diagnostics` call has results. An unavailable runtime returns `unavailable`. Diagnostics never fail or block the edit beyond this bound.

### Format switch

Formatting is off unless the switch enables it. Precedence: a coding project's `formatOnEdit` setting, when set, decides for every applicable pack with a formatter; otherwise the root's `.harness/format.json` decides: `{"format_on_edit": true}` for every installed pack with a formatter, or `{"format_on_edit": ["python", "typescript"]}` for selected packs. Anything else in the file reports `config_error` in `format` and leaves the edit unformatted. Agent roots have no project, so only the file applies there.

## Project settings

A coding project carries two language settings (`language` on the [projects API](api.md#coding-projects); stored in `projects.language_packs` / `projects.format_on_edit`, both nullable):

- `packs`: which installed packs apply in the project's worktrees, as up to 16 pack ids (each offered by this build or installed). `null` means every installed pack; `[]` means none. Ids are checked only when they are newly selected: an id the project already selects stays accepted after the server stops offering that pack (it applies to nothing), so saves that send the selection back unchanged (other settings, an SMB credential replacement) are not refused; it can be deselected at any time, but not selected again. Packs outside the selection give no diagnostics or formatting after file edits, and `diagnostics`/`code_navigate` answer that the project's settings select no pack (or that no applicable pack handles the file). The tools stay advertised while any pack is installed: the catalogue is installation-wide so per-project settings never change a conversation's tool fingerprint.
- `formatOnEdit`: `true`/`false` overrides `.harness/format.json` (see [Format switch](#format-switch)); `null` leaves the decision to the file.

In the web app both settings are in the project's Settings → General (Language packs: every installed pack or a selection of the installed ones, and Format after edits), and New project → More options offers the ignores.

On creation, `addDefaultIgnores: true` appends the selected (or, without a selection, all installed) packs' `default_ignores` to the new repository's `.gitignore` in its first commit (imports: the imported tree's `.gitignore`, created when absent). It is applied only when asked and is rejected with `clone` (a cloned repository's history is not rewritten).

The coding overlay (the stable system-prompt block of coding conversations, [`CodingOverlay.cs`](../src/Harness.Server/CodingOverlay.cs)) lists the applicable installed packs with their `notes` (at most 6,000 characters in total, in pack-id order). Notes belong in the overlay rather than a per-turn frame because they are standing instructions that change only when a pack is installed or removed or the project's selection changes; between those owner actions the prompt, and so the continuation fingerprint, is unchanged.

### `diagnostics` and `code_navigate`

Both tools are advertised only while at least one pack is installed (`language_pack_installations` has an active version), like the Cloak tools: installing the first pack or removing the last one changes the catalogue, and therefore continuation fingerprints, once at that admin event, rather than every conversation carrying two tools that could only answer "no language server". The runtime guard remains authoritative: a call when no pack handles the file returns an explicit `unsupported`/`unavailable` receipt.

- `diagnostics {path?, severity? ("error" | "warning" | "all"), limit? (1–200, default 50)}`: a file path opens and analyses that file (bounded 10 s wait); a directory or no path lists the files the running language servers have already analysed in this root (`coverage` says so) and never starts a server. It is not a whole-project build; run the project's build or type checker with `exec` for that.
- `code_navigate {action, path, line?, column?, new_name?, query?}`: `definition`, `references`, `hover`, `symbols` (outline of `path`, or workspace search with `query`) and `rename_preview`. Lines and columns are 1-based (column counts characters). Results are root-relative paths (absolute with `outside_root: true` for library headers, typeshed stubs and the like), each with a one-line `text` preview; lists stop at 100 locations or 200 symbols. `rename_preview` applies the server's edit set to in-memory copies and returns per-file diffs (at most 50 files, 32 KiB of diffs) with `applied: false`: nothing is written, apply the edits with `file_edit`.

## Verification

- Unit and runtime tests (no network): `LanguagePackManifestTests`, `LanguagePackInstallTests`, `LanguageServerProtocolTests`, `LanguageServerRuntimeTests` (a deterministic fake language server, `tests/Harness.Server.Tests/Fixtures/fake-lsp-server.mjs`, under the managed Landlock sandbox), `LanguageToolsTests`, `LanguagePackCheckOutputsTests` (every parser on output captured from the real tools, `Fixtures/project-checks/`), `LanguageServerProjectCheckTests` (a fake check, `Fixtures/fake-check.mjs`, in a real worktree layout outside `/tmp`: read-only worktree in both modes, persistent scratch, scoping, bounds, timeouts, one check at a time, pruning, the endpoint and the client); database: `LanguagePackPostgreSqlTests`.
- Real artifacts on the host: set `HARNESS_TEST_LANGUAGE_PACK_ARCHIVES` to a directory holding the pinned archives and run `LanguagePackEndToEndTests` (`HARNESS_TEST_LANGUAGE_PACK_NETWORK=1` adds a real download of the Python pack). The managed fallback sandbox grants neither `/opt` nor `/proc`, so these tests install into the workspace and the C# pack (CoreCLR needs `/proc`) is checked only in the image.
- In the execution image: install the packs into a directory with `HARNESS_TEST_LANGUAGE_PACK_TOOLS=<dir>` and the `EveryShippedPackInstallsFromItsPinnedArtifacts` test, build the image (`docker build --target exec-runtime -f src/Harness.Server/Dockerfile -t harness-exec-runtime:local-audit .`) and run `sudo env HARNESS_TEST_EXEC_IMAGE=harness-exec-runtime:local-audit HARNESS_TEST_LANGUAGE_PACK_TOOLS=<dir> HARNESS_TEST_ESLINT_DIR=<dir> node scripts/test-language-runtime.mjs`, where `HARNESS_TEST_ESLINT_DIR` holds `node_modules/eslint` (`npm install --prefix <dir> eslint@10.13.0`; the container cannot install it). It mounts the tools read-only at `/opt/harness-tools` with the production 2 CPU / 3 GiB limits and no network, and drives every pack (diagnostics after an edit, cold and warm, the formatter where present, navigation), the session bound, the pack toolchain in `exec`, the read-only tools mount, worktree roots in both modes, the ESLint linter, and every project check on a worktree seeded with known problems: a full run in Plan and then Build mode (first and repeated, with the worktree unchanged), a scoped run, and the caches outside the worktree.

## Implementation reference

[`LanguagePackManifest.cs`](../src/Harness.Server/LanguagePackManifest.cs); [`LanguagePackArchive.cs`](../src/Harness.Server/LanguagePackArchive.cs); [`LanguagePackFiles.cs`](../src/Harness.Server/LanguagePackFiles.cs); [`LanguagePackManager.cs`](../src/Harness.Server/LanguagePackManager.cs); [`LanguagePackEndpoints.cs`](../src/Harness.Server/LanguagePackEndpoints.cs); [`LanguageServerProtocol.cs`](../src/Harness.Server/LanguageServerProtocol.cs); [`LanguageServerRuntime.cs`](../src/Harness.Server/LanguageServerRuntime.cs); [`LanguageServerSession.cs`](../src/Harness.Server/LanguageServerSession.cs); [`LanguageServerNavigation.cs`](../src/Harness.Server/LanguageServerNavigation.cs); [`LanguageServerEndpoints.cs`](../src/Harness.Server/LanguageServerEndpoints.cs); [`LanguageServerProjectChecks.cs`](../src/Harness.Server/LanguageServerProjectChecks.cs); [`LanguagePackCheckOutputs.cs`](../src/Harness.Server/LanguagePackCheckOutputs.cs); [`LanguagePackProjectChecks.cs`](../src/Harness.Server/LanguagePackProjectChecks.cs); [`LanguageTools.cs`](../src/Harness.Server/LanguageTools.cs).

[Documentation index](README.md) · [Project README](../README.md)
