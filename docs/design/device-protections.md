# Device protections: approved folders and confirmations

Status: design, approved by the owner on 2026-11-07, to be implemented in the whole-audit-2 release (schema version 4, not yet released). It supersedes `companion-implementation.md` line 79, which ruled out a per-command approval system for the first release, and its line 1448, which kept shell and path rules to Harness targets. The owner has now asked for device protections.

## Goal

When an agent acts on an enrolled device, it should not be able to brick the system or delete things that shouldn't be deleted without the user's confirmation. It must also keep its normal capability. A small, deterministic set of checks decides; anything the checks cannot read with confidence asks rather than runs.

Research basis:
- Claude Code and Codex both rely on a write boundary plus prompts for leaving it.
- Both protect a small set of paths that run code later.
- Both keep a tiny, deterministic catastrophic list that fails closed when unsure, and refuse when no human can answer.
- Both offer approval scopes: once, or for the session.
- Both warn that large blocklists and argument regexes are easy to bypass and cause prompt fatigue.

Devices have no OS sandbox, so these checks are guardrails against accidents, not a security boundary against a hostile model. Say so wherever they are described.

## Owner decisions (2026-11-07)

1. **Deletes outside approved folders ask, for any delete.** That includes single files, and both recursive and non-recursive deletes. The confirmation offers to add a folder to the device's approved list, and the user chooses how deep: for `D:\a\b\c\file.ext` the choices are `D:\a`, `D:\a\b` and `D:\a\b\c`, never a drive root or the home folder itself. Deletes inside approved folders run freely, except the catastrophic list below.
2. **Default approved folders:** a dedicated `Harness` folder in the device user's home (`<home>/Harness`, or `<home>\Harness` on Windows) plus the OS temp folders. The user edits the list in Devices → (device).

## Model

Each node-targeted call is classified on the server, after routing and the existing policy chain, and before `DeviceCallRunner` reserves the journal record (`RunWorker` around the node dispatch). There are three outcomes:
- **Allow:** dispatch as today.
- **Confirm** (with a kind, a reason, the targets and the folder choices): the run waits for the owner's answer on a confirmation card, then dispatches or refuses.
- **Refuse:** when confirmation is required but nobody can answer. That covers unattended runs (cron and its subagents, and any run with no owner surface), a declined card and an expired card. A subagent's call asks in the conversation of the main agent it works for, where the owner is (since 2026-12-30; before, it was refused); the card names the subagent. The receipt says "not run" and why.

A declined or expired confirmation is a clean "nothing was run" refusal, the same as other node refusals. The model is told which action needed the user and that it may ask the user to approve it or choose another approach.

### What asks: kind `delete_outside_folders`
Any delete whose target, resolved against the call's working directory, lies outside every approved folder. A target that cannot be resolved also asks (variables, command substitution, globs whose base is unresolvable). The approval scopes are **once**, **this conversation** (the same folder, until the conversation ends), and **add folder** (the user's chosen depth, which persists to the device).

The deletes to recognise:
- **POSIX:** `rm`, `rmdir`, `unlink`, `shred`, `find … -delete`, and `find … -exec rm`. The `mv` and `rsync --delete` forms are out of scope (see below).
- **PowerShell:** `Remove-Item` and its aliases `rm`, `del`, `erase`, `rd`, `ri` and `rmdir`, plus `[System.IO.File]::Delete` and `[System.IO.Directory]::Delete`, and `.Delete()` on a file or folder object: `(Get-Item X).Delete()`, `[IO.FileInfo]::new(X).Delete()`, `[IO.DirectoryInfo]::new(X).Delete($true)` and `(New-Object IO.DirectoryInfo X).Delete()` delete X; `.Delete()` on any other object (`$item.Delete()`) has a target that can't be resolved, so it asks.
- **cmd:** `del`, `erase`, `rd` and `rmdir`.
- **File tools:** none of them delete today.

### What always asks, once only, with no "conversation" or "add folder" scope: kind `catastrophic`
Inside or outside the approved folders:
- **Critical-path deletes:** deleting or recursively changing a filesystem root, a drive root, the home folder itself or any of its ancestors, a top-level system folder, or a mount point.
  - **POSIX:** `/`, `/bin`, `/boot`, `/dev`, `/etc`, `/lib*`, `/opt`, `/proc`, `/root`, `/sbin`, `/sys`, `/usr`, `/var`, `/System`, `/Library`, `/Applications` and `/Users`.
  - **Windows:** `X:\`, `X:\Windows`, `X:\Program Files*`, `X:\ProgramData` and `X:\Users`.
- **Disks and boot:**
  - `mkfs*`, `dd` with `of=/dev/…`, `wipefs`, `fdisk`, `parted` and `sgdisk`;
  - `diskpart`, `format`, `Format-Volume`, `Clear-Disk`, `Initialize-Disk` and `Remove-Partition`;
  - `diskutil` (macOS) with `eraseDisk`, `eraseVolume`, `partitionDisk`, `zeroDisk`, `randomDisk`, `secureErase` or `reformat`, or `apfs deleteContainer`, `apfs deleteVolume` or `apfs eraseVolume` (verbs in any case; `diskutil list`, `info` and the other verbs run freely);
  - `bcdedit`, `bcdboot`, `efibootmgr`, `grub-install` and `update-grub`.
- **Elevation:** `sudo`, `su`, `doas` and `pkexec`; `runas` and `Start-Process … -Verb RunAs`; `gsudo`.
- **System recovery and keys:**
  - `vssadmin delete`, `wbadmin delete`, `wmic shadowcopy delete` and `cipher /w`;
  - `reg delete` or `Remove-Item` on `HKLM:` or `HKCR:`;
  - `chmod`, `chown`, `icacls` or `takeown` applied recursively to a critical path.
- **Power:** `shutdown`, `reboot`, `poweroff` and `halt` (with any options); `systemctl poweroff`, `systemctl reboot`, `systemctl halt` and `systemctl kexec`, and `systemctl isolate`/`start` of a shutdown target (`poweroff.target`, `reboot.target`, `halt.target`, `kexec.target`); `loginctl poweroff`, `loginctl reboot` and `loginctl halt`; `init 0`, `init 6`, `telinit 0` and `telinit 6`; `Restart-Computer` and `Stop-Computer`.
- **Unreadable commands** (fail closed): `-EncodedCommand`/`-enc`, `Invoke-Expression`/`iex` of a non-literal, `[scriptblock]::Create(…)` (and `$ExecutionContext.InvokeCommand.NewScriptBlock`/`InvokeScript`) of a non-literal, `Invoke-Command` with a script block known only at run time (`-ScriptBlock $sb`), `eval` of a non-literal, and nesting beyond the analyser's depth. Literal code passed to them is analysed instead.

### What asks for writes: kind `protected_path`
These apply to `file_write`, `file_edit`, `file_create`, a `node_copy` destination, and shell writes where the analyser can resolve them: redirection; `tee`; `Set-Content`, `Add-Content`, `Clear-Content`, `Out-File` and `Tee-Object`; and the destinations of copies, moves, links and creates (`cp`, `mv`, `install`, `ln`; `Copy-Item`, `Move-Item`, `New-Item`; `copy`, `xcopy`, `move`, `robocopy`). A destination that is certainly a folder (a trailing separator, the home folder, a working directory or a folder above one, `-t DIR`, or several sources) also counts as writing each source's name in it, so `cp dotfiles/.bashrc ~` writes `~/.bashrc`; files inside a copied folder are not seen. Writes elsewhere run freely.
- **System folders:** the critical paths above and their contents. Examples: `X:\Windows\…`, `X:\Program Files…\…`, `/usr/…`, `/etc/…`, `/boot/…`, `/System/…`.
- **Files that run code later:**
  - shell rc and profile files (`.bashrc`, `.bash_profile`, `.profile`, `.zshrc`, `.zprofile`, `config.fish`) and PowerShell profile files;
  - `.gitconfig`, `.npmrc`, `.pypirc`;
  - `~/.ssh/**`, `~/.config/autostart/**`, `~/.config/systemd/user/**`, `~/.config/hypr/**` and `~/.config/sway/**`; `hyprland.lua`, `hyprland.conf` and the `config` of a `sway`, `.sway`, `i3` or `.i3` folder anywhere, since these folders are often links into a folder of dotfiles, and Sway also reads i3's;
  - `~/Library/LaunchAgents/**` and `/Library/LaunchDaemons/**`;
  - the Windows Startup folders, scheduled-task XML;
  - the companion's own installation and data folders.
- The "add folder" scope is not offered for protected paths.

### Out of scope, documented as limits
- **Desktop control:** the device's Stop Agent and the Wayland portal remain its controls.
- **Commands that delete through other means:** programs, scripts, `mv` over a file, `rsync --delete`, `robocopy /mir` and `/purge`, package managers, `git clean`/`reset`.
- **Reads:** reads are never gated.

These limits are stated in docs and in the model's node notice. Avoiding false "workspace-only" claims stays a rule (`companion-implementation.md` line 1284).

## Analysers
- **bash, sh, zsh, dash:** reuse `BashCommandAnalysis` (tree-sitter-bash).
  - It unwraps the wrappers it already knows (`sudo`, `env`, `command`, `builtin`, `time`, `nohup`, `xargs`, `bash -c`/`sh -c` with a literal) and command substitution.
  - It resolves literal targets against the call's working directory, using device path semantics.
  - fish and other shells are treated as unreadable for deletes and catastrophic checks: they ask only when the command mentions a recognised command name.
- **PowerShell and cmd:** a new conservative lexer.
  - It handles statements split on `;`, `&&`, `||`, `|` and newlines; quoting (`'…'`, `"…"` with backtick escapes); `-Path`, `-LiteralPath`, `-Recurse`, `-Force` and positional parameters; the aliases; `cmd /c` nesting; and `powershell -Command`/`pwsh -Command`.
  - Script blocks, `&` invocation of a non-literal, splatting and variables in a target fail closed for deletes (they ask).
- **Interactive terminals** (`exec_interactive`) on a device: the starting command, and every line later submitted as input (text up to each newline), are analysed with the terminal's shell. Raw keystrokes without a newline (editor keys, arrows) are not commands and are not analysed. A line a Bash or zsh terminal would replace by history expansion (`!!`, `!-2`, `!rm`, `^a^b`) is unreadable and asks; an arrow-key recall is not seen, since the server cannot tell a shell's recall from a full-screen program's arrow keys.
- **Aliases** are read where they are defined and where they are used (review `aliasrun`, 2026-11-07):
  - **Definitions:** a Bash or zsh `alias NAME=TEXT` (also `-g` global and `-s` suffix aliases), an assignment `BASH_ALIASES[NAME]=TEXT`, `Set-Alias`/`New-Alias` (also `New-Item`/`Set-Item` of an `Alias:` item) and a `doskey NAME=TEXT` macro. The text of a Bash alias is analysed as code, and any alias text asks when it mentions a recognised command (`alias x=rm`). A definition that can't be followed asks: an alias of a command known only at run time (`Set-Alias x $c`), an alias whose name is computed, any other change of `BASH_ALIASES` (`BASH_ALIASES=(…)`, `declare`, `read`), `doskey /macrofile`, a `Set-Alias` parameter the analyser does not know, more than 64 aliases, and an alias word (`alias`, `Set-Alias`, `doskey`, fish's `abbr`, …) in text that can't be read (fish, unparsable text).
  - **Uses:** a command whose first word is an alias's name (any word for a zsh global alias, a `.NAME` suffix for a suffix alias) is also read with the alias's text in its place, so an alias of a command runner, wrapper or write command gets the treatment of that command: after `alias x='bash -c'` or `alias x=xargs`, `x 'rm -rf ~/Documents'` and `… | x rm -rf` are deletes; after `alias x=cp`, `x evil ~/.bashrc` is a protected write; after `Set-Alias x cmd` or `doskey x=cmd /c $*`, `x /c del …` and `x del …` are deletes. The use is still read as written, so an alias can only add findings. A use of an alias whose text is only known at run time (`alias x="$c"`) asks. Uses earlier in the same command are read too (PowerShell finds a command when it runs). An alias's own name in its text is not expanded again (`alias ls='ls -F'`), and nesting counts toward the analyser's depth.
  - **Where uses are seen:** later in the same command, and in a terminal's later lines: the aliases its start command and submitted lines define are kept with the terminal (`InteractiveDeviceSession.Aliases`) and given to each later line's request. A separate `exec` runs in a new shell, which has none of them. Benign aliases stay free: `alias ll='ls -la'`, `alias gs='git status'`, `Set-Alias np notepad`, and their uses.
- **Temp variables** name the OS temp folder of the defaults (`DevicePathContext.TempFolder`): `%TEMP%`, `%TMP%`, `$env:TEMP` and `$env:TMP` on Windows are `<home>\AppData\Local\Temp`; `$TMPDIR`, `$TEMP` and `$TMP` (also `${NAME:-/fallback}`) at the start of a Bash word are `/tmp`, and macOS `$TMPDIR` is `/private/var/folders`, the folder its per-user value lies in. A POSIX one may be unset (Linux usually leaves `TMPDIR` unset), so both values are checked: `"$TMPDIR"/*` is also `/*`. They are not trusted when the working directory is unknown (a terminal's later lines) or the command mentions the name other than as a plain read (an assignment, `export`, `read`, `Set-Item Env:`, `set NAME=`).
- **App-data variables** on Windows follow the temp variables' rule: `%APPDATA%`/`$env:APPDATA` is `<home>\AppData\Roaming`, `%LOCALAPPDATA%`/`$env:LOCALAPPDATA` is `<home>\AppData\Local` and `%PROGRAMDATA%`/`$env:ProgramData` is `C:\ProgramData`, so a write to `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup` is a protected write. They are not trusted with an unknown working directory or when the command mentions them other than as a plain read; a delete then asks, and a write is also read with their usual values, which they may still hold, and asks when that is a protected file (fail closed; the same holds for the temp and home variables). The system-folder variables `%windir%`/`%SystemRoot%` (`C:\Windows`), `%ProgramFiles%`/`%ProgramW6432%` (`C:\Program Files`) and `%ProgramFiles(x86)%` (`C:\Program Files (x86)`), and their `$env:` forms, follow the same rule; `C:` is assumed, which only matters for a write's kind, because any drive's Windows and Program Files folders are system folders by name.
- **Home variables** (`~`, `$HOME`, `%USERPROFILE%`, `$env:USERPROFILE`) follow the same rule: a command that may set `HOME` or `USERPROFILE` does not trust them, so a target written with them asks (devint C3). Deleting the reported home itself stays catastrophic.
- **XDG folder variables**: a shell write through `$XDG_CONFIG_HOME` or `$XDG_DATA_HOME` (also `${NAME:-fallback}`) is read as if it named `~/.config` or `~/.local/share`, and asks when that is a protected file. The device does not report their values, so they free no delete, and a file tool's path in a folder that such a variable moved elsewhere is recognised by its file name only.
- **Recognition details** (review D13, 2026-11-07, closing gaps in the listed items, not new items): Bash brace lists expand before the other expansions (more than 32 values ask); a wildcard expands in the folder above it after `..` is applied; GNU `chmod`/`chown` read options after their operands; `forfiles /c` runs its command for each file under `/p`; `Start-Process` of a run-time program is unreadable like `&` of a non-literal; `\\localhost\X$` is drive `X:`; a Windows path component of only dots and spaces cannot be placed and asks; a file tool's path the policy cannot place asks as `protected_path`. `find`'s options before its start folders (`-L`, `-O3`, `-D tree`, BSD's `-x` and `-f PATH`) are not taken for its expression, and `-files0-from` makes the start folders unknown. A program started in another directory is read there: `env -C DIR`, `start /d DIR`, `Start-Process -WorkingDirectory DIR` and `pwsh -WorkingDirectory DIR`. PowerShell's `cd` with no path may go home.
- **Path semantics follow the device's OS:**
  - Windows is case-insensitive, accepts `/` and `\`, and has drive letters, UNC paths and `~`/`$HOME`/`$env:USERPROFILE`/`%USERPROFILE%` expansions.
  - POSIX is case-sensitive, with `~` and `$HOME`.
  - `..` is normalised lexically; symlinks cannot be resolved server-side and are documented as a limit.

## Interfaces (shared by the implementing work)

```csharp
// src/Harness.Server/Companion/DeviceActionPolicy.cs: pure, no I/O.
internal sealed record DeviceActionRequest(
    string ToolName,                  // exec, exec_interactive (start or input line), file_write, file_edit, file_create, node_copy
    string Os,                        // "windows" | "linux" | "macos" as the device reports it
    string? Shell,                    // resolved shell for exec/exec_interactive: bash, sh, zsh, dash, fish, pwsh, powershell, cmd
    string? Command,                  // the command or submitted input line; null for file tools
    string? WorkingDirectory,         // absolute device path the command runs in (route cwd or home)
    IReadOnlyList<string> WritePaths, // absolute device paths a file tool writes (node_copy destination included)
    string Home,                      // the device's reported home
    IReadOnlyList<string> ApprovedFolders,
    IReadOnlyList<DeviceAlias>? Aliases = null); // a terminal line: aliases its start command and earlier lines defined

internal enum DeviceActionKind { DeleteOutsideFolders, Catastrophic, ProtectedPath }

internal sealed record DeviceActionFinding(
    DeviceActionKind Kind,
    string Reason,                        // one short sentence for the user and the model
    IReadOnlyList<string> Targets,        // resolved device paths, or the unresolved text
    IReadOnlyList<string> FolderChoices); // DeleteOutsideFolders only: ancestors shallowest to deepest, never a root or home itself; may be empty

internal sealed record DeviceActionDecision(IReadOnlyList<DeviceActionFinding> Findings, int Unlisted = 0) // at most 32 listed; the rest counted
{
    internal bool RequiresConfirmation => Findings.Count > 0 || Unlisted > 0;
    internal bool OnceOnly => Unlisted > 0 || Findings.Any(f => f.Kind is not DeviceActionKind.DeleteOutsideFolders);
    internal int Count => Findings.Count + Unlisted;
}

internal static class DeviceActionPolicy
{
    internal static DeviceActionDecision Classify(DeviceActionRequest request);
    internal static IReadOnlyList<string> DefaultApprovedFolders(string os, string home); // <home>/Harness + OS temp
    internal static bool IsWithin(string os, string path, string folder);                 // device path semantics
    internal static IReadOnlyList<DeviceAlias> AliasesAfter(DeviceActionRequest request); // a terminal's aliases once the command ran
}
```

There is one card per call, listing every finding. It offers the `conversation` and `folder` scopes only when `OnceOnly` is false. A `conversation` grant covers later `DeleteOutsideFolders` findings in the same conversation and on the same device whose targets all lie within the granted folder (the deepest choice offered for the target).

## Data and API (schema version 4)

As implemented (audit2/devconfirm, `DeviceConfirmations.cs`, `DeviceProtectionEndpoints.cs`, `NodeRunSession.Protections.cs`). The web decoder matches these shapes exactly.

- **`device_approved_folders`:** device, owner, path (2–1,024 characters), created_by (`default`, `user` or `confirmation`), created_at; primary key (device, path); cascades with the device. Private under RLS (an owner-column table).
- **`companion_devices.approved_folders_revision`** (bigint, default 0): advances with every change to the list; 0 means the list was never written. The defaults (`DeviceActionPolicy.DefaultApprovedFolders`) are written in the hello's transaction only while it is 0 and the device has no folder rows, so folders the user removes stay removed.
- **Which folders can be approved:** never a root, the home folder or one above it, a system folder or anything in it, or a protected location: `DeviceActionPolicy.IsApprovableFolder(os, home, path)`, checked for the PUT, the add-folder decision and the conversation grant. Paths are absolute for the device's OS with no empty, `.` or `..` part; Windows takes either separator, stores `\` and compares without case.
- **`device_action_confirmations`:** id; owner, conversation, run (cascades with it), tool execution, device; node (label at creation), tool_name, summary (the command, terminal line or written path, at most 2,000 characters), findings (jsonb array of `{kind, reason, targets, folderChoices}`: at most 8 findings, 4 targets of at most 300 characters, 8 folder choices; a call with more findings keeps the first 7 and an eighth, of the most serious kind among the rest and with no target or folder, that says "And N more actions that need approval", so `conversation` is never offered for them; kind is `delete_outside_folders`, `catastrophic` or `protected_path`), once_only; status `pending`, `approved_once`, `approved_conversation`, `approved_folder`, `declined`, `expired` or `cancelled` (the run ended, Harness restarted, or the account was disabled); granted_folders (text[]), answered_by (`web` or `channel`), resolution, created_at, expires_at, resolved_at. Private under RLS. Timeout `Companion:ConfirmationTimeoutSeconds` (default 300, 30–900); at most 8 pending per conversation.
- **Conversation approvals** are the `approved_conversation` rows themselves: their granted_folders (the deepest folder choice of each finding) join the device's approved folders for every later call of that conversation on that device. An `approved_folder` row's granted_folders is the folder it added.
- **Offered decisions:** `once` and `decline` always; `conversation` when no finding is once-only and every finding has a folder choice; `folder` when no finding is once-only and some finding has a choice. A `folder` answer must name one of the card's `folderChoices`.
- **Attention:** creating a card inserts a `user_notification_events` row (`kind` `needs_input`, `question_execution_id` = the waiting tool execution, `run_id` null so the run's own notification is never displaced, `device_confirmation_id` = the card, which cascades it). It is pushed and toasted like an `ask_user` question while the card is pending, with no reminder. Every resolution sends the attention-invalidated event. `GET /api/notifications/state/v2` adds `deviceConfirmations: { totalCount, conversations [{ conversationId, agentId, conversationTitle, agentName, count, createdAt, expiresAt }] }` (at most 50 conversations, oldest first).
- **Routes:**
  - `GET /api/devices/{id}/approved-folders` → `{ deviceId, os, home, folders [{ path, createdBy, createdAt }], defaults, maxFolders, revision }` (`os`/`home` null before the first report; `404 {error, code: "not_found"}`).
  - `PUT /api/devices/{id}/approved-folders` with `{ expectedRevision, folders: string[] }` → the same view. `400 {error, field}` (`expectedRevision`, `folders`, `folders[i]`); `404 not_found`; `409 {error, code}`: `revision_conflict` (reload and retry), `device_os_unknown`.
  - `POST /api/conversations/{id}/device-confirmations/{confirmationId}` with `{decision: once|conversation|folder|decline, folder?}` → `200 {id, status}`. `400 {error, field}` (`decision`, `folder`); `404 {error, code: "not_found"}`; `409 {error, code}`: `confirmation_closed`, `folder_limit`, `device_removed`.
  - The conversation snapshot (and so its SSE refresh) lists pending cards as `deviceConfirmations: [{ id, runId, toolExecutionId, toolName, deviceId, node, summary, findings [{ kind, reason, targets, folderChoices }], onceOnly, decisions, folderChoices, createdAt, expiresAt }]` (omitted when none, at most 8).
- **Receipts:** a call that is not run ends `execution_failed` with the node receipt `{status: "refused", code, node, executed: false, retryable: false, available_nodes, error, confirmation: {status, finding_count, findings [{kind, reason, targets, folder_choices}]}}` (`finding_count` counts every finding; `findings` holds the card's, at most 8); `code` is `confirmation_declined`, `confirmation_expired`, `confirmation_unavailable` (unattended, stopping, no confirmation service) or `confirmation_limit`. Nothing was journaled or sent.
- **Cloak:** cards are presented and answered like channel MCP elicitations (`ChannelDeviceConfirmations`, sharing `channel_outbox.source_elicitation_id` and the card worker). Only the owner can answer: a run of a multi-user binding gets a notice that only the web UI can answer, because the people there are not all the owner.
- **Terminal lines:** a line is analysed when its newline is sent, with the text sent before it in earlier calls (at most 4,096 characters kept; a longer line asks as unreadable). It is read as a line editor builds it (Backspace, Delete, Ctrl+U, Ctrl+W applied; Ctrl+C and Ctrl+O end it); a line that keeps other control keys or escape sequences is only scanned for command names, and one with a Tab, which completes a word, is scanned for them as well. A line, or the terminal's start command, that starts another shell makes later lines be read with that shell too (review D13, 2026-11-07); the aliases they define are read where later lines use them (see "Aliases").
- **Dispatch:** the working directory, shell and destination the policy classified are the ones the call runs with (`NodeArguments.Directory`, the request's resolved path), even when the conversation's directory changes while a card waits. The terminal's directory after a `cd` is unknown, so its lines are analysed with no working directory and a relative delete target asks.
- **Not done:** the device Activity line ("Waiting for approval") needs a companion protocol change and is left out.

## Surfaces
- **Web:**
  - a confirmation card in the transcript: what, why, the target and Approve once / Approve for this conversation / Add folder ▾ (depth choices) / Deny;
  - Devices → (device) → Approved folders: list, add, remove, with the defaults explained.
- **Model:** the node notice lists the approved folders and the confirmation rules in one short paragraph; a refusal receipt names the kind and what the user must approve.
- **Device:** the Activity window shows "Waiting for approval: …". No device-side prompt: the owner answers in Harness, as with MCP.

## Verification
- **Analysers:** unit tables for every shell, with positive and negative cases, wrappers, quoting and fail-closed cases.
- **Path resolution:** tests per OS.
- **Database tests:** card lifecycle, scopes, the add-folder depth, refusal when unattended, expiry, RLS, and the v3→v4 migration.
- **Web:** unit tests and a smoke test for the card and the folder editor.
- **End to end:** a node call through `RunWorker` with a fake device, covering the three outcomes.
