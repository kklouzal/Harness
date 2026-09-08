# Development in Harness

Ordinary `exec` calls start fresh Bash processes in the agent workspace root.
Their cwd and shell variables do not persist. Native file paths are relative to
that same root. `$HOME` is the internal, Git-ignored `.home` directory; keep
project sources in a workspace directory such as `app/`. Each exec receipt
reports its `execution.initial_cwd`. Use `cd app && ...` inside each command that
needs a project directory. Tracked background jobs must keep their server/test
command in the foreground; ordinary detached children are stopped on exit.

For a dependent edit/build script, start with `set -e -o pipefail`, explicitly
check preconditions, and let failed checks stop later mutations. Bash still has
its documented exceptions for conditional commands and pipelines: check expected
failures explicitly rather than treating this prefix as a transaction. Exit zero
reports command completion, not that every intermediate step or test passed.
Harness preserves this distinction in the expanded exec bubble. Errors/timeouts
do not undo earlier side effects.

Use `file_read` on the needed line range to obtain current content and the
whole-file SHA-256. Prefer `file_edit` with a unique exact anchor for incremental
changes. It reports before/after hashes and byte sizes. Whole-file `file_create`
replacement requires the current hash, has a 30,000-character content limit, and
now reports prior size alongside bytes written. Reuse the returned revision for
subsequent edits when appropriate; reread after unexpected changes. Oversize
requests are rejected, never silently truncated. Do not open an existing file
for writing before reading the contents needed for its replacement. Harness
does not add recovery or rollback machinery to shell/native edits.

Start with a minimal runnable slice and use the project's actual checks,
including type checking when applicable. Bundling TypeScript alone is not a type
check. Tests must assert their setup exists and the expected behavior occurred;
printing null, false, or missing fixtures is not a pass. Browser tests of user
flows should interact with visible controls. Direct DOM clicks and simulation
hooks may test logic while bypassing hidden or unusable UI. See
[browser automation](browser-automation.md) for execution realms and captures.

Associate results with the source/build artifact actually tested and rerun
relevant checks after edits. Repeated failures call for inspecting current state
and narrowing the cause before generating another large replacement. Save
verified reusable facts in memory; keep uncertain hypotheses in task notes.
Use `memory_edit` revise with the obsolete fact and correction in content instead
of adding contradictory remember entries.

Active-run history is protected during both automatic and explicit compaction.
The existing context_status/context_compact tools can inspect capacity and compact
eligible older history; a checkpoint cannot necessarily shrink the current long
run. Do not treat the automatic threshold as a deadline. No additional model critique,
automatic media submission, or compaction provider calls were introduced.

Provider-turn information logs include per-turn usage, cached/cache-write tokens,
provider-reported context size, and supplied timing metrics on both provider
paths. These are not cumulative run totals. Missing measurements remain unknown;
no prompts, tool arguments, or file contents are logged. Existing log retention
applies. The run row still stores cumulative token usage and the latest metrics;
these logs provide future per-turn diagnosis without a new database table or
extra provider requests. They do not retroactively explain an older run.
