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

Selection notes for the 2026-10-28 additions (measured in the execution image, 2 CPU / 3 GiB, no network, small seeded fixtures):

- **rust-analyzer from the image, not the pack:** the toolchain's `rust-analyzer-preview` links that toolchain's `librustc_driver-<hash>.so` and does not start from a pack directory; the standalone GitHub binary is a bare `.gz`, not an archive the installer accepts. It is installed from the already pinned rust tarball; `rust-src` (for the standard library) stays a pack component.
- **gopls built in the image:** there is no official binary; `go install golang.org/x/tools/gopls@v0.24.0` with the image's Go 1.27.3, verified by the checksum database, in the language-tools stage. `diagnosticsDelay: 0s` makes its first publication per version complete (with the default 1 s delay the first one was empty). staticcheck 2026.2.2's release binary is built with go1.27.2, so it loads Go 1.27 modules.
- **VSIX packages for the Node servers:** the npm packages of bash-language-server, yaml-language-server, the VS Code JSON server and vscode-eslint are not bundled (each needs a dependency tree); their published VS Code extensions are self-contained zips. The vscode-yaml VSIX is Red Hat's GitHub release 2.0.0 (Open VSX's newest is a dated pre-release); the JSON server is VS Code 1.95.3's (December 2024), the newest self-contained build published separately. No shfmt formatter for Bash: shfmt ships only as a bare binary.
- **clang-tidy:** clangd honours `.clang-tidy` and, without one, runs its own low-noise set (verified: `bugprone-integer-division` and `bugprone-sizeof-expression` reported with no configuration). clang-tidy 23's own default enables no checks, so the project check adds the static analyzer's core/unix/deadcode checks plus the clangd set only for projects without `.clang-tidy`.
- **ESLint both ways:** the vscode-eslint server as a marker-gated linter gives post-edit deltas (first findings 0.7 s, about 81 MiB) and the ESLint project check covers files no session opened; both use the project's own `eslint`.
- **Idle grace:** first diagnostics after an edit took 5.1 s cold and 4 ms warm for rust-analyzer (557 MiB resident on a one-crate fixture with the standard library), 1.2 s / 6 ms for gopls (292 MiB), 1.2 s / 0.5 s for bash-language-server (117 MiB), 0.6 s / 0.2 s for yaml-language-server (83 MiB), 81 / 2 ms for the JSON server (62 MiB). Resident memory did not shrink after 10–15 s idle, so warm sessions are released by memory pressure and admission rather than by a short idle stop; the indexing servers keep 90 minutes.
- **Project checks, first run (Plan mode) / repeated run (Build mode), wall time:** clang-tidy 14 / 14 ms, ruff 7 / 7 ms, tsc 255 / 53 ms (incremental build info), ESLint 215 / 210 ms (Node start dominates), cargo clippy 69 / 45 ms, go vet 6.8 s / 71 ms and staticcheck 7.1 s / 121 ms (the first run fills `GOCACHE` with the standard library: 12 s CPU, about 280 MiB peak), ShellCheck 17 / 7 ms. Every repeated run is served from the check's scratch caches.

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
| `config_files`, `default_args` | `config_files` name the check's configuration files: file names with optional `*` wildcards (`pyproject.toml`, `.shellcheckrc`, `.clang-tidy`). A change to one re-checks the whole root. `default_args` need `config_files`: they follow the command only when none of the `config_files` exists at the root, so a project's own configuration is never extended with the pack's defaults. |
| `environment` | Variables for the check (for example `CARGO_TARGET_DIR=${scratch}/target`, `GOCACHE=${scratch}/go-build`); the reserved names of the other environments stay refused. |

Severities are normalized to `error`, `warning`, `info` and `hint`: ESLint 2 → error and 1 → warning (a fatal parse error is an error); ShellCheck `style` → hint; ruff findings are warnings (syntax errors errors); staticcheck labels every finding `error` unless configured, so its findings are warnings and only packages that do not compile are errors; go vet findings are warnings and type errors errors.

### Sidecar endpoint and client

`POST /v1/language/project-check` (behind the runtime token like every control endpoint) takes `{root, packs?, timeoutSeconds (1–1800), changedPaths?}`: a coding worktree descriptor (Build or Plan mode; agent and project roots are refused with 400), pack ids (null: every published pack with checks; an id that is not installed reports `unavailable`), the request's time budget shared by all its checks, and optionally up to 2,000 changed root-relative paths. It replies `{packs: [{pack, check, status, durationMs, analyzedFiles?, truncated, totals {error, warning, info, hint}, items [{path, line, column, severity, message (≤ 500), source, code?}], message?, packVersion?, scope, scopedPaths?, cpuMs?, peakRssBytes?}]}`, one entry per check in pack-id then manifest order:

- `status`: `ok` (the tool exited 0, or with its "findings" status and at least one finding), `timeout` (the check's `timeout_seconds` or the request budget ran out; findings printed before the stop are still listed and the result is `truncated`), `failed` (another exit status, unreadable output, the memory bound; `message` carries the tool's last standard-error lines), `unavailable` (pack, image tool or required path missing), `skipped` (no marker, or no changed path concerns the check).
- `changedPaths` scopes the run: a check runs only when a changed file matches its file patterns, its pack's `files`, its `when_files` or its `config_files`; a `files` check analyses just the changed files that still exist and lists every changed path it covered (deleted ones too) in `scopedPaths`, whose earlier items its items replace. When any changed path is a marker or configuration file, or a pack file the check does not take itself (a header for clang-tidy), the `files` check re-checks everything (`scopedPaths` absent), since such a change can alter any file's findings. `project` checks always cover the root.
- Item paths are root-relative; findings outside the worktree (system headers, dependencies) are dropped and counted in `message`.
- Bounds: 2,000 items per check (errors first, then by path and position; `totals` count every finding), 4 MiB of captured output per parsed stream (complete lines or JSON elements before the cut are still read), 1.5 GiB resident per check (sampled from `/proc` every 200 ms; above it the check is stopped and `failed`), and the reply within the runtime transport's 1 MiB (the largest item lists give up their lowest-ranked items first, `truncated`). `cpuMs` and `peakRssBytes` are those samples.

`LanguagePackProjectChecks.RunAsync(root, packIds?, changedPaths?, token)` (the view's `IProjectCheckRunner`) runs a pass within a 15-minute budget, scoped to `changedPaths` or, with null, over the whole root; the overload `RunAsync(root, packIds?, changedPaths?, timeout, token)` takes another budget. Only installed packs that declare checks are sent; a runtime or transport failure becomes one `unavailable` result per pack instead of an exception.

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

- `diagnostics {scope? ("file" | "project"), path?, severity? ("error" | "warning" | "all"), limit? (1–200, default 50), cursor?, refresh?}`: with the default file scope, a file path opens and analyses that file (bounded 10 s wait); a directory or no path lists the files the running language servers have already analysed in this root (`coverage` says so) and never starts a server. It is not a whole-project build; run the project's build or type checker with `exec` for that. `scope: "project"` (coding conversations) returns the cached [project-wide analysis](#project-wide-diagnostics); `cursor` and `refresh` are valid only with it.
- `code_navigate {action, path, line?, column?, new_name?, query?}`: `definition`, `references`, `hover`, `symbols` (outline of `path`, or workspace search with `query`) and `rename_preview`. Lines and columns are 1-based (column counts characters). Results are root-relative paths (absolute with `outside_root: true` for library headers, typeshed stubs and the like), each with a one-line `text` preview; lists stop at 100 locations or 200 symbols. `rename_preview` applies the server's edit set to in-memory copies and returns per-file diffs (at most 50 files, 32 KiB of diffs) with `applied: false`: nothing is written, apply the edits with `file_edit`.

## Project-wide diagnostics

Coding conversations also get a whole-project view: Harness analyses each coding worktree in the background, caches the result, tells the agent about it in a small per-turn frame and serves it through `diagnostics` with `scope: "project"` and the coding inspector's **Problems** pane ([Coding UI](coding.md#coding-ui-web)). Agent workspaces and ordinary conversations have none of it. Source: [`ProjectDiagnosticsScheduler.cs`](../src/Harness.Server/ProjectDiagnosticsScheduler.cs) (scheduler and analysis), [`ProjectDiagnosticsStore.cs`](../src/Harness.Server/ProjectDiagnosticsStore.cs) (cache), [`ProjectDiagnosticsFrames.cs`](../src/Harness.Server/ProjectDiagnosticsFrames.cs) (frame, tool scope), [`ProjectDiagnosticsEndpoints.cs`](../src/Harness.Server/ProjectDiagnosticsEndpoints.cs) (API), [`ProjectDiagnosticsContracts.cs`](../src/Harness.Server/ProjectDiagnosticsContracts.cs) (the project-check contract and its validation).

### When an analysis runs

Analyses run strictly on demand: nothing runs at startup, on a timer or for idle worktrees, and nothing runs while no installed pack applies to the project.

| Trigger | Behaviour |
|---|---|
| A coding conversation's turn starts on a worktree that has never been analysed | Queued at once and allowed to run while the turn works (once per worktree). |
| A turn ends with a turn commit (it changed files) | Queued 2 s after the last such turn (bursts coalesce), deferred while any run of that worktree (the turn, a subagent child) is still working in this process, and it cancels a running analysis of that worktree, which the change supersedes. |
| The agent calls `diagnostics` with `scope: "project"` and there is no cache, or a checkpoint recorded after the analysis has a different tree; or it passes `refresh: true` | Queued at once; the call returns the current cache with `running: true` and never waits. |
| The owner presses **Re-run** in the Problems pane (`POST .../project-diagnostics/analyze`) | As for the agent's request. |

One worker runs at most one analysis at a time for the whole server, and a worktree has at most one queued and one running analysis; queued work is bounded (1,024 worktrees; beyond it the oldest automatic request is dropped). An analysis is bounded to 20 minutes (the project checks' shared 15-minute budget, whose end is recorded as `timeout` results, plus the capture, listings and persisting); shutdown and worktree removal cancel it. Each analysis:

1. Resolves the project's applicable packs; with none, the worktree's cache is deleted and nothing runs.
2. **Never redoes work.** Its source identity is the worktree's HEAD commit, the worktree tree (the same private-index capture checkpoints use, so untracked files count and ignored files do not) and the applicable pack set (ids, versions, manifest digests). An automatic request whose newest checkpoint tree was already attempted with the same packs stops before any git work; any request whose captured identity was already attempted stops there too, except that an explicit request retries an identity whose last attempt did not finish every check.
3. Reads the **language servers' already-known diagnostics** first (the sidecar's directory listing, which never starts or evicts a server) as a pseudo-check `language-server` per pack, coverage `open_files`. A pack whose servers have analysed nothing keeps its earlier results, labelled not current.
4. Runs the packs' **project checks** (`IProjectCheckRunner`, the packs workstream's `LanguagePackProjectChecks.RunAsync`) under the worktree's read-only (Plan) descriptor. When the previous analysis finished and every stored check holds a whole-root result of it, the run is **scoped** to the root-relative paths changed since (at most 500, from `git diff-tree` of the two trees); otherwise it covers the whole root. A scoped result replaces only the re-checked files (the paths the check reports it checked plus the files it reports on) and keeps the rest, with totals merged (above 2,000 merged items the lowest-ranked go and the check is marked truncated, which makes the next analysis whole-root); a scoped result without a whole-root result to merge into is stored with coverage `files`, which makes the next analysis whole-root.
5. Validates every reply at the boundary (statuses, safe root-relative paths, severities, positions, message ≤ 500 and label ≤ 100 characters, at most 2,000 items per check, totals that count at least the listed items, pack ids that were requested, no duplicate checks). A check that breaks the contract is recorded `failed` with the reason and keeps its earlier results; a reply that breaks it as a whole, or a runner that fails, marks every stored check `unavailable` the same way.
6. Persists everything in one transaction (only while the worktree is present) and republishes the conversation's coding state.

### Cache

One row per worktree (`project_diagnostic_analyses`: last attempted identity, whether it finished, duration, the newest checkpoint sequence at capture, a precomputed summary and its change key, a revision), one row per pack check (`project_diagnostic_checks`: the last attempt's status, message, time and duration, and the identity, time, coverage, totals and truncation of the items it stores) and the bounded items (`project_diagnostic_items`). A failed, timed-out or unavailable check keeps its earlier items with their older identity, and every surface labels it not current; nothing older is ever presented as current. **Freshness**: a cache is out of date when Harness recorded a checkpoint after the analysis whose tree differs from the analysed one (an analysis newer than the last checkpoint saw uncheckpointed files and is not stale). Rows cascade with the branch record and are deleted in the statement that marks the worktree removed (maintenance's reconcile); the schema is created idempotently at startup for fresh and upgraded databases. Totals are the sum of the checks' totals; a problem two checks report counts twice and is listed with each check.

### Per-turn frame

At a coding conversation's own turn (not a subagent child's), after the coding notice and with the same anchor and context window, Harness records a `[Harness project diagnostics]` frame at the turn's input when the summary changed since the last frame of this window: it is persisted like the coding notice, so rebuilds replay the exact bytes, and it is never part of the system prompt, so the stable prompt prefix and its cache are untouched. The change key hashes the totals, file count, top files, samples and the checks' status, coverage, currency and truncation, not the analysed commit or time, so an analysis that finds the same problems at a new commit sends nothing. There is no frame before the first analysis, when no pack applies, or when there are no problems and this window was never told about any (after problems were reported, an all-clear is sent once). A compaction starts a new window, which re-announces current problems. The frame is at most 1,536 bytes; top files (at most 5) and samples (at most 5, errors first) are added while they fit, with paths cut at 100 and messages at 160 characters (the stored summary already holds them cut, so the change key ignores what the frame cannot show). Its wording:

```
[Harness project diagnostics]
Project analysis of commit 0123456789ab with uncommitted changes, 2026-10-28 14:03 UTC: 2 errors, 1 warning, 1 hint in 2 files.
Files changed after this analysis, so it may be out of date.
Coverage: only the files the language servers have open; no whole-project check ran.
Top files: src/main.rs (2 errors); src/lib.rs (1 warning, 1 hint).
Examples:
- src/main.rs:10:5 error [rustc E0308]: mismatched types
- src/lib.rs:3:9 warning [clippy unused_variables]: unused variable: `x`
Not current: rust/clippy (timeout, earlier results).
Details: call diagnostics with scope "project" (optional path, severity, limit; cursor for the next page; refresh: true re-analyses).
[/Harness project diagnostics]
```

The second to fourth lines and the `Not current` line appear only when they apply; with no problems the first line ends `no problems found` and the details line is left out. Building it is one indexed read of the precomputed summary (measured 2026-10-28 against the test database with a 2,000-item cache: p50 2.0 ms, p95 4.0 ms including the round trip; rendering 0.02 ms; an automatic request for an already-attempted tree 1.8 ms p50 without git).

### `diagnostics` with project scope

`{scope: "project", path?, severity?, limit?, cursor?, refresh?}` returns `{status, scope, analysis: {state: "current" | "stale" | "none", commit, uncommitted_changes, analyzed_at, files_changed_since, running}, totals, checks: [{check: "pack/check", status, current, coverage, truncated, totals, analyzed_at?, message?}], files: [{path, problems: [{severity, line, column, message, check, source?, code?}]}], next_cursor?, note}`. `path` filters to a file or directory (`src` matches `src/...`, never `srcx`), `severity` as for file scope, `limit` counts problems (default 50, at most 200). Problems are ordered by path, line and column; `next_cursor` continues the listing and is refused, with a request to start again, once a newer analysis has been recorded. `state` is `stale` when files changed since the analysis or a check is not current; `none` before the first analysis. The call never waits: when it starts an analysis it says so (`running: true`) and the agent calls again later.

## Verification

- Project-wide diagnostics: `ProjectDiagnosticsTests` and `ProjectDiagnosticsSchedulerTests` (no database); `ProjectDiagnosticsPostgreSqlTests` and the `RunWorkerPostgreSqlTests.ProjectDiagnostics*` methods (database and sandboxed git).
- Unit and runtime tests (no network): `LanguagePackManifestTests`, `LanguagePackInstallTests`, `LanguageServerProtocolTests`, `LanguageServerRuntimeTests` (a deterministic fake language server, `tests/Harness.Server.Tests/Fixtures/fake-lsp-server.mjs`, under the managed Landlock sandbox), `LanguageToolsTests`, `LanguagePackCheckOutputsTests` (every parser on output captured from the real tools, `Fixtures/project-checks/`), `LanguageServerProjectCheckTests` (a fake check, `Fixtures/fake-check.mjs`, in a real worktree layout outside `/tmp`: read-only worktree in both modes, persistent scratch, scoping, bounds, timeouts, one check at a time, pruning, the endpoint and the client); database: `LanguagePackPostgreSqlTests`.
- Real artifacts on the host: set `HARNESS_TEST_LANGUAGE_PACK_ARCHIVES` to a directory holding the pinned archives and run `LanguagePackEndToEndTests` (`HARNESS_TEST_LANGUAGE_PACK_NETWORK=1` adds a real download of the Python pack). The managed fallback sandbox grants neither `/opt` nor `/proc`, so these tests install into the workspace and the C# pack (CoreCLR needs `/proc`) is checked only in the image.
- In the execution image: install the packs into a directory with `HARNESS_TEST_LANGUAGE_PACK_TOOLS=<dir>` and the `EveryShippedPackInstallsFromItsPinnedArtifacts` test, build the image (`docker build --target exec-runtime -f src/Harness.Server/Dockerfile -t harness-exec-runtime:local-audit .`) and run `sudo env HARNESS_TEST_EXEC_IMAGE=harness-exec-runtime:local-audit HARNESS_TEST_LANGUAGE_PACK_TOOLS=<dir> HARNESS_TEST_ESLINT_DIR=<dir> node scripts/test-language-runtime.mjs`, where `HARNESS_TEST_ESLINT_DIR` holds `node_modules/eslint` (`npm install --prefix <dir> eslint@10.13.0`; the container cannot install it). It mounts the tools read-only at `/opt/harness-tools` with the production 2 CPU / 3 GiB limits and no network, and drives every pack (diagnostics after an edit, cold and warm, the formatter where present, navigation), the session bound, the pack toolchain in `exec`, the read-only tools mount, worktree roots in both modes, the ESLint linter, and every project check on a worktree seeded with known problems: a full run in Plan and then Build mode (first and repeated, with the worktree unchanged), a scoped run, and the caches outside the worktree.

## Implementation reference

[`LanguagePackManifest.cs`](../src/Harness.Server/LanguagePackManifest.cs); [`LanguagePackArchive.cs`](../src/Harness.Server/LanguagePackArchive.cs); [`LanguagePackFiles.cs`](../src/Harness.Server/LanguagePackFiles.cs); [`LanguagePackManager.cs`](../src/Harness.Server/LanguagePackManager.cs); [`LanguagePackEndpoints.cs`](../src/Harness.Server/LanguagePackEndpoints.cs); [`LanguageServerProtocol.cs`](../src/Harness.Server/LanguageServerProtocol.cs); [`LanguageServerRuntime.cs`](../src/Harness.Server/LanguageServerRuntime.cs); [`LanguageServerSession.cs`](../src/Harness.Server/LanguageServerSession.cs); [`LanguageServerNavigation.cs`](../src/Harness.Server/LanguageServerNavigation.cs); [`LanguageServerEndpoints.cs`](../src/Harness.Server/LanguageServerEndpoints.cs); [`LanguageServerProjectChecks.cs`](../src/Harness.Server/LanguageServerProjectChecks.cs); [`LanguagePackCheckOutputs.cs`](../src/Harness.Server/LanguagePackCheckOutputs.cs); [`LanguagePackProjectChecks.cs`](../src/Harness.Server/LanguagePackProjectChecks.cs); [`LanguageTools.cs`](../src/Harness.Server/LanguageTools.cs).

[Documentation index](README.md) · [Project README](../README.md)
