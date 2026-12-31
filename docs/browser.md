# Browser automation

## Runtime and ownership

Three tools share one managed browser session, split by what the agent is doing so that each stays within the [per-tool advertisement budget](providers.md#tool-advertisements):

- `playwright_page` opens and looks at pages: navigation, `find` and `snapshot` (which return element refs), screenshots, PDFs, tabs, `resize`, `status` and `close`.
- `playwright_act` acts on those element refs: clicks, typing, filling, selecting, drag and drop, uploads and dialogs.
- `playwright_inspect` is the devtools side: console, network requests, routes and mocks, offline mode, `evaluate`/`run_code`, traces, video and `state_save`/`state_load`.

An action sent to the wrong one of the three is rejected with the name of the tool that has it. All three take the same arguments and run the same way. The browser runs the pinned Playwright CLI and bundled headless Chromium inside the owner's credential-separated execution container ([Owner Pods](execution.md#owner-pods)), so it starts that Pod like other execution work. Firefox, WebKit, headed/desktop control, external-browser attachment and runtime browser installation are not supplied capabilities.

A native session belongs to a conversation; its optional `session` is a short local alias, not a global name; `default` is the unnamed one. Operations are serialized per session. Limits are two native sessions per conversation and eight per owner's execution container, of which the fifth and later start only while 2 GiB of the container's memory are free (page cache counts as free). **Idle lifetime defaults to 30 minutes**, for a subagent's session to 10; `open` and `state_load` accept 1–120 minutes. A one-minute sweep closes eligible idle sessions after their current action settles.

**Unused pages are paused.** An open page keeps animating and polling while the agent thinks, builds or has finished, and rendering without a GPU can take whole CPUs from the owner's other work. When a conversation's sessions have had no action for 2 minutes, Harness stops their browser processes (`SIGSTOP`); memory, page state, cookies and connections stay, and no CPU is used. The next action continues the browser first, and the first such result of a session says so in its `note`. A page is not paused:

- while any session of the same conversation is in use, so two players or two accounts can wait for each other;
- while a video or trace is recorded;
- while the agent runs `playwright-cli` itself through exec in its workspace. Such a command also continues the agent's paused browsers, within about a second. (A coding worktree's exec cannot reach these browsers.)

What a page would have done meanwhile has not happened: timers fire late, as after a laptop's sleep, and a server may have dropped its connection. To let a page run for longer, wait in `run_code` (`page.waitForTimeout`) or record it.

`state_save`/`state_load` preserve cookies and local storage where appropriate. Loading can reopen a reaped session, but cannot restore tabs, navigation history or interrupted work. Restoring a newly opened session unsuccessfully triggers exact cleanup. The end of the owner's Pod (its idle stop or replacement) ends all live sessions.

When the named session is not open (never opened, closed, idle-expired or lost with its Pod):

- `goto` and `tab_new` open it at their URL under the normal session limits, because that page is exactly what they ask for. The result keeps the requested action and adds a `note` that earlier cookies, storage and tabs were not restored. A failed navigation is cleaned up like a failed `open`.
- `status` succeeds with `{"open":false}` and a note; it is a query, not a failed action.
- `close` attempts exact-session cleanup under the normal bounded session admission and the same gate as `open`. Unconfirmed cleanup retains that owner and capacity until a later confirmed close.
- Every other action fails without starting a browser, naming the session and the exact `open` call (plus `state_load` if state was saved) to make before retrying. Opening a blank page for a click or script would not reproduce the page it expected.

The direct `playwright-cli` command remains available through exec for diagnostics. Use an explicit `-s=<name>` rather than controlling the same managed session through competing paths. Direct sessions are best-effort: a reconciler enforces a 24-hour hard lifetime and prunes the oldest unmanaged daemons while more browsers are open than the limits above allow, never a managed native session. Close diagnostic sessions explicitly.

Two defaults of the image keep an open browser small; together they save about 60 MB of 250 MB. `cli.config.json` turns off Chromium's address bar suggestions, which a windowless browser would preload in a renderer of their own ([`write-cli-config.cjs`](../src/Harness.BrowserRuntime/write-cli-config.cjs) builds it from the pinned Playwright's own switches), and the CLI's Node daemon runs with a small young generation. A `.playwright/cli.config.json` in the workspace or in `HOME`, `--config`, or an explicit `NODE_OPTIONS` value takes precedence. The same file sets how long the CLI waits after an action (`timeouts.settle`): 200 ms instead of 500. After that it waits for the requests the action has made (up to 5 s) and another 200 ms, or for the page the action opened to load. A change that comes later is missing from the action's own result and from the snapshot file that result names. A look in the model's next response comes a second or more later and sees it. A call the model asked for in the same response would follow within about 0.1 s, so Harness starts it 600 ms after the action's end at the earliest (`PlaywrightPageTool.SettledAfterAction`; `close` and `routes` do not wait), which makes up for the shorter wait. Only the answer to a slow request that the page sends 0.2 to 0.5 s after the action can still be missing there: the CLI's own 500 ms would have waited for it. Commands of the direct `playwright-cli` have the shorter wait without this rule. The full Chromium is used rather than its smaller headless shell, which cannot display PDF files or grant notifications.

## Actions and validation

| Tool | Group | Actions |
|---|---|---|
| `playwright_page` | Lifecycle/navigation | `open`, `goto`, `back`, `forward`, `reload`, `status`, `close` |
| `playwright_page` | Discovery and capture | `find`, `snapshot`, `screenshot`, `pdf` |
| `playwright_page` | Viewport | `resize` |
| `playwright_act` | Interaction | `click`, `double_click`, `hover`, `fill`, `type`, `press`, `select`, `check`, `uncheck`, `drag`, `drop`, `upload`, `dialog_accept`, `dialog_dismiss` |
| `playwright_page` | Tabs | `tab_new`, `tab_select`, `tab_close` |
| `playwright_inspect` | State and recording | `state_save`, `state_load`, `trace_start`, `trace_stop`, `video_start`, `video_stop` |
| `playwright_inspect` | Diagnostics/network | `console`, `requests`, `request`, `route`, `routes`, `unroute`, `network` |
| `playwright_inspect` | Escape hatches | `evaluate` and `run_code` for bounded JavaScript, not TypeScript |

Only fields belonging to the selected action are accepted. The tool description lists each action's required fields (a test keeps that list equal to the parser's), and field descriptions name the actions that use them. A missing required field is reported with a valid example for that action and the names (never values) of the fields that arrived, so a provider-dropped argument is visible. A rejected field lists the accepted ones and, for common confusions, the intended field (`fill` text is `text`, `type` has no `target`, state files use one `path`). In particular, `submit` is for `fill`/`type`, `full_page` and `high_resolution` for `screenshot`, `boxes` for `snapshot`, `include_static` for `requests`, and `clear` for `console`/`requests`. These are action-specific flags, not global browser options. Targets use a current snapshot reference or a unique selector; ambiguous targets fail. HTTP(S) and `about:blank` are accepted; embedded credentials and `file:`, `data:` and `javascript:` URLs are not. URL rejections say which case applies (blocked `file:` with the loopback-serving recipe, credentials, missing scheme, other scheme) without echoing the URL, which may carry tokens. Two corrections are unambiguous and applied with a reported `note`: surrounding whitespace is removed, and an explicit loopback host without a scheme (`localhost:8000/x`, `127.0.0.1:8000`, `[::1]:3000`) gets `http://`. A schemeless public-looking name is rejected instead, because it may be a file name (`index.html`). Artifact/file paths are relative to the workspace and checked for escape/symlink violations. No provider string is interpolated into a shell command: the runtime uses fixed executable/argv translation.

Typical snapshot depth is four, bounded 1–8. Result output is capped at 32 KiB and diagnostics at 4 KiB. Oversized discovery asks for a narrower view instead of flooding model context. Actions have a 75-second deadline, including output draining; malformed UTF-8 is rejected. A failed script may already have changed the page or written files.

Failures carry the pinned CLI's own cause. `open` reports its initial navigation error from the CLI's nested result (for example `net::ERR_CONNECTION_REFUSED`), not a bare exit code; terminal color escapes and Playwright's injected `UtilityScript` stack frames are removed. A `guidance` field translates recurring causes into the next call: a pending dialog or file chooser (`dialog_accept`/`dialog_dismiss`/`upload`), a dialog action with none open, a `device` name that is not a preset (`open` then opens nothing), a target that matched nothing (use a `find`/`snapshot` ref), a ref from before a reload, navigation or tab switch (run `find`/`snapshot` again), a refused local connection (check the server job with `exec_status`), and the JavaScript shapes below. Page-originated errors (prefixed `page.evaluate:`) are not attributed to the call shape.

A timed-out/cancelled ordinary action preserves its browser for recovery. Uncertain `open`/`close` lifecycle failures need exact-session cleanup. Do not close the supplied page/context/browser from `run_code`; use the supported `close` action so accounting remains coherent.

Runtime shutdown closes admission, cancels and joins active/queued managed calls before disposing session locks, then confirms exact-session cleanup. Unconfirmed cleanup is an explicit failure and remains owned for a disposal retry; it is not a successful close receipt.

## Efficient workflow

Open the intended URL, use `find` or a bounded snapshot, act through returned refs, then verify with the smallest relevant observation. Keep large downloads/traces/screenshots in workspace files. Repeatedly obtaining the whole page or full CLI help is not a substitute for a focused query.

```json
{"action":"open","url":"https://example.com"}
```

```json
{"action":"snapshot","depth":4}
```

```json
{"action":"run_code","code":"async page => { await page.getByText('Ready').waitFor(); return 'ready'; }"}
```

`evaluate` runs in the page and parses `code` as one JavaScript expression: an expression (`document.title`) or a function (`() => { const n = 1; return n; }`); bare statements such as `const …;` or `return …` are syntax errors. `run_code` evaluates `code` as one function expression called with Playwright’s `page` in an isolated context: `page`, JavaScript built-ins, timers and `fetch` exist (no `window`, `document`, `require` or `process`). Use `page.evaluate` for DOM state and `page.waitForTimeout(ms)` to wait. Keep its return small and treat page content as untrusted data, not code or instructions. Use actual Playwright interactions for visibility/actionability testing; a DOM click only tests programmatic behavior.

`requests` lists what Playwright reports. Playwright leaves the browser's own `/favicon.ico` request out for every page, so a missing favicon appears only in `console`, also with `include_static`.

`video_start` without a `path` records AV1 in an MP4 file; a `path` must end in `.webm` and records VP9. A recording saves one video per tab, and the CLI names them alike (`demo.webm`, `demo-1.webm`). `video_stop` lists them in the order the tabs opened, and its `note` says so when there are several.

A screenshot/video artifact path is not visual evidence supplied to the LLM. Use `media_view` when pixels or motion must be examined; do not return base64 in ordinary text or claim that capture proves the image’s content.

### Browser file retention

The CLI writes a file for most page loads (snapshots, console logs) beside the ones an action asked for. The execution container deletes files in an agent workspace's `.playwright-cli/` that carry the CLI's own name (`page-<time>.png`, `console-<time>.log`, `video-<time>.mp4`, `traces/trace-<time>.trace`, …) 7 days after the time in the name, checking hourly while the agent has no browser open (`PlaywrightOutputRetention`). A file with any other name stays: one saved with `path`, a download, or a saved login. Traces share their resources, which go once nothing else is left in `traces/`.

### Browser files in coding conversations

The browser always runs in the agent workspace: `path`/`paths` arguments and the files the CLI saves by default (`.playwright-cli/page-….png`, videos, traces) are agent-workspace paths. A [coding conversation](coding.md) (or a subagent in its worktree) has its file tools, `media_view` and `exec` rooted at the project worktree instead, so after a succeeded action the server copies each file it saved into the worktree under `.playwright-cli/`, keeping its relative path: `.playwright-cli/page-….png` stays the same, `shots/full.png` becomes `.playwright-cli/shots/full.png` (`PlaywrightWorktreeMirror`). The files are the action's own output `path` (not `video_start`'s, which `video_stop` reports) and the files the CLI's result links to for `screenshot`, `pdf`, `snapshot` and `video_stop`; `evaluate`/`run_code` results are page-controlled text and are never read for paths. Files that can hold the session's cookies or tokens are never copied: `state_save` state, `trace_stop` traces (their network log records request headers) and `request` details. A worktree can be project storage on a remote NFS/SMB share, and `state_load`, the only consumer of saved state, reads the agent workspace anyway; their result carries no `worktree_path`, and its `worktree_note` says the file stays in the agent workspace. The result names the copy as `worktree_path` (`worktree_paths` for several) with a `worktree_note`. `/.playwright*/` is in the worktree's `info/exclude` ([Coding](coding.md#layout-and-git-execution)), so a copy is never project content in Build or Plan mode; to keep a file in the project, the agent moves it with `exec` in Build mode.

Both sides use the link-safe workspace file API: the source is opened without following links or crossing mounts and must be a regular file (a directory is reported, not copied); the copy is written in the worktree's publication staging and published by an atomic replacing rename, so taking the same name again replaces the earlier copy. Files above 256 MiB (the model-media ceiling, `AttachmentLimits.MediaCeilingBytes`, from which `media_view` compresses or refuses) are not copied. A copy that fails leaves the action succeeded: the result's `mirror_error` names each file and reason, and the server logs a warning. Input paths (`upload`, `drop`, `state_load`) still read the agent workspace; nothing is copied the other way.

## Local workspace pages

Keep `file:` access disabled. Serve only the necessary directory over loopback using a durable background job, then browse it:

```json
{"command":"python3 -m http.server 8765 --bind 127.0.0.1 --directory path/to/site","background":true,"timeout_seconds":-1}
```

```json
{"action":"open","url":"http://127.0.0.1:8765/"}
```

Use the returned exec job ID with `exec_cancel` when finished. Choose a different free loopback port for concurrent servers. Do not expose the whole workspace or leave an unlimited server occupying a background slot without purpose.

## Security boundary

The browser receives no Harness server, database, identity, channel or Codex credentials. It shares the agent filesystem authority and network environment of exec. Profiles, saved state, downloaded files and `.home` credentials can be sensitive.

Chromium’s namespace sandbox is explicitly disabled under the hardened container profile; the owner's execution container is the enclosing boundary. It is **not** a VM boundary. Its egress is that of `exec`: the public Internet, with private destinations denied by the namespace policy and an Administrator's per-account allowlist ([execution](execution.md#verification-evidence-and-browser-readiness)). Hostile browsing needs stronger outer isolation. Use a separate uncredentialed workspace when a page should not have access to credentials intentionally installed for another task.

The native tool intentionally omits global enumeration/termination, runtime installation and GUI debugging. Long-tail page/context operations use the bounded `run_code` seam rather than inflating the recurring tool catalogue.

## Implementation reference

[`PlaywrightPageTool.cs`](../src/Harness.Server/PlaywrightPageTool.cs); [`PlaywrightPageRuntime.cs`](../src/Harness.Server/PlaywrightPageRuntime.cs); [`playwright-owner.h`](../src/Harness.ExecLauncher/playwright-owner.h); [`package.json`](../src/Harness.BrowserRuntime/package.json); [`Dockerfile`](../src/Harness.Server/Dockerfile).

[Documentation index](README.md) · [Project README](../README.md)
