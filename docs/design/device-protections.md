# Device protections: approved folders and confirmations

Status: design, approved by the owner on 2026-11-07, to be implemented in the whole-audit-2 release (schema version 4, not yet released). It supersedes `companion-implementation.md` line 79, which ruled out a per-command approval system for the first release, and its line 1448, which kept shell and path rules to Harness targets. The owner has now asked for device protections.

## Goal

When an agent acts on an enrolled device, it should not be able to brick the system or delete things that shouldn't be deleted without the user's confirmation. It must also keep its normal capability. A small, deterministic set of checks decides; anything the checks cannot read with confidence asks rather than runs.

Research basis (`review/whole-audit-20261106/device-protections-research.md`):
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
- **Refuse:** when confirmation is required but nobody can answer. That covers unattended runs (cron, subagent children, and any run with no owner surface), a declined card and an expired card. The receipt says "not run" and why.

A declined or expired confirmation is a clean "nothing was run" refusal, the same as other node refusals. The model is told which action needed the user and that it may ask the user to approve it or choose another approach.

### What asks: kind `delete_outside_folders`
Any delete whose target, resolved against the call's working directory, lies outside every approved folder. A target that cannot be resolved also asks (variables, command substitution, globs whose base is unresolvable). The approval scopes are **once**, **this conversation** (the same folder, until the conversation ends), and **add folder** (the user's chosen depth, which persists to the device).

The deletes to recognise:
- **POSIX:** `rm`, `rmdir`, `unlink`, `shred`, `find … -delete`, and `find … -exec rm`. The `mv` and `rsync --delete` forms are out of scope (see below).
- **PowerShell:** `Remove-Item` and its aliases `rm`, `del`, `erase`, `rd`, `ri` and `rmdir`, plus `[System.IO.File]::Delete` and `[System.IO.Directory]::Delete`.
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
  - `bcdedit`, `bcdboot`, `efibootmgr`, `grub-install` and `update-grub`.
- **Elevation:** `sudo`, `su`, `doas` and `pkexec`; `runas` and `Start-Process … -Verb RunAs`; `gsudo`.
- **System recovery and keys:**
  - `vssadmin delete`, `wbadmin delete`, `wmic shadowcopy delete` and `cipher /w`;
  - `reg delete` or `Remove-Item` on `HKLM:` or `HKCR:`;
  - `chmod`, `chown`, `icacls` or `takeown` applied recursively to a critical path.
- **Power:** `shutdown`, `reboot`, `poweroff` and `halt`; `systemctl poweroff`, `systemctl reboot` and `systemctl halt`; `Restart-Computer` and `Stop-Computer`.
- **Unreadable commands** (fail closed): `-EncodedCommand`/`-enc`, `Invoke-Expression`/`iex` of a non-literal, `eval` of a non-literal, and nesting beyond the analyser's depth.

### What asks for writes: kind `protected_path`
These apply to `file_write`, `file_edit`, `file_create`, a `node_copy` destination, and shell redirection or `Set-Content`/`Out-File` targets where the analyser can resolve them. Writes elsewhere run freely.
- **System folders:** the critical paths above and their contents. Examples: `X:\Windows\…`, `X:\Program Files…\…`, `/usr/…`, `/etc/…`, `/boot/…`, `/System/…`.
- **Files that run code later:**
  - shell rc and profile files (`.bashrc`, `.bash_profile`, `.profile`, `.zshrc`, `.zprofile`, `config.fish`) and PowerShell profile files;
  - `.gitconfig`, `.npmrc`, `.pypirc`;
  - `~/.ssh/**`, `~/.config/autostart/**` and `~/.config/systemd/user/**`;
  - `~/Library/LaunchAgents/**` and `/Library/LaunchDaemons/**`;
  - the Windows Startup folders, scheduled-task XML;
  - the companion's own installation and data folders.
- The "add folder" scope is not offered for protected paths.

### Out of scope, documented as limits
- **Desktop control:** the device's Stop Agent and the Wayland portal remain its controls.
- **Commands that delete through other means:** programs, scripts, `mv` over a file, `rsync --delete`, package managers, `git clean`/`reset`.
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
- **Interactive terminals** (`exec_interactive`) on a device: the starting command, and every line later submitted as input (text up to each newline), are analysed with the terminal's shell. Raw keystrokes without a newline (editor keys, arrows) are not commands and are not analysed.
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
    IReadOnlyList<string> ApprovedFolders);

internal enum DeviceActionKind { DeleteOutsideFolders, Catastrophic, ProtectedPath }

internal sealed record DeviceActionFinding(
    DeviceActionKind Kind,
    string Reason,                        // one short sentence for the user and the model
    IReadOnlyList<string> Targets,        // resolved device paths, or the unresolved text
    IReadOnlyList<string> FolderChoices); // DeleteOutsideFolders only: ancestors shallowest to deepest, never a root or home itself; may be empty

internal sealed record DeviceActionDecision(IReadOnlyList<DeviceActionFinding> Findings)
{
    internal bool RequiresConfirmation => Findings.Count > 0;
    internal bool OnceOnly => Findings.Any(f => f.Kind is not DeviceActionKind.DeleteOutsideFolders);
}

internal static class DeviceActionPolicy
{
    internal static DeviceActionDecision Classify(DeviceActionRequest request);
    internal static IReadOnlyList<string> DefaultApprovedFolders(string os, string home); // <home>/Harness + OS temp
    internal static bool IsWithin(string os, string path, string folder);                 // device path semantics
}
```

There is one card per call, listing every finding. It offers the `conversation` and `folder` scopes only when `OnceOnly` is false. A `conversation` grant covers later `DeleteOutsideFolders` findings in the same conversation and on the same device whose targets all lie within the granted folder (the deepest choice offered for the target).

## Data and API (schema version 4)
- **`device_approved_folders`:** owner, device, path, created_at, created_by (`default`, `user` or `confirmation`). Private to the owner under RLS, like the other device tables. The defaults are materialised when a device first reports its home and OS, and the user can remove them.
- **`device_action_confirmations`:**
  - identity: owner, conversation, run, tool execution, device;
  - content: kind, reason, a summary of the command or path (bounded), targets, folder choices;
  - state: pending, approved_once, approved_conversation, approved_folder, declined or expired, plus answered_at, answered_by and the chosen folder.
  - Private under RLS. It mirrors `mcp_elicitations`: the same 600 s default timeout and at most 8 pending per conversation.
- **Conversation approvals:** `approved_conversation` grants are kept per conversation, device, kind and folder, and are checked before asking.
- **Routes:**
  - `GET/PUT /api/devices/{id}/approved-folders`;
  - `POST /api/conversations/{id}/device-confirmations/{cid}` with `{decision: once|conversation|folder|decline, folder?}`;
  - the transcript and SSE carry pending cards like MCP elicitations.
- **Cloak:** cards are shown and answered like channel MCP elicitations. Only the owner can answer.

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
