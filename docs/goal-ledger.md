# Goal ledger

Harness can maintain a compact live statement of the user's current intent before each main-model run. The observer is deliberately narrow: it reads state, returns one complete replacement ledger, and cannot answer the user, call tools, or mutate any other feature.

## Runtime contract

For each admitted run, after any context compaction and before the first main-provider call, Harness supplies the observer with:

- the newest successful non-isolated ledger, when one exists;
- canonical user and assistant events after that ledger's source cursor through the active user message;
- bounded attachment metadata, but never attachment contents; and
- an explicit `earlierEventsOmitted` signal when event-count or UTF-8 input limits retain only the newest suffix.

The observer returns strict JSON containing a concise `focus` and one to eight goals. A goal has an `outcome`, an `active`, `paused`, `satisfied`, or `cancelled` state, and up to eight typed details (`constraint`, `acceptance`, `progress`, `blocker`, `question`, or `dependency`). Unknown properties, empty or null placeholders, surrounding field whitespace, control characters, invalid vocabulary, malformed JSON, and output beyond 4,096 UTF-8 bytes fail validation. The observer request uses temperature zero, disables thinking, prefers prompt-cache reuse, exposes no tools, requires provider-enforced JSON Schema, and permits no automatic provider fallback or retry. One configured request timeout bounds metadata discovery, exact prompt counting, and completion together.

Each attempt is recorded in `conversation_goal_ledger_updates`. It records the run, monotonically increasing conversation revision, source cursor and content fingerprint, isolation mode, immutable provider/configuration snapshot, prompt/schema versions, bounded usage or failure, and the validated replacement ledger. Terminal attempts are retained as audit history. A source edit prevents in-flight completion or reuse of the old observation; the next run resumes from the most recent still-valid ledger and current canonical messages. Older records without a fingerprint remain historical and are rebuilt on the next observation. Startup marks interrupted pending attempts failed. Completed audit history does not prevent [provider removal](provider-removal.md): its original provider/configuration snapshot remains intact after the live registry entry is removed. An explicit goal-ledger default must be replaced or cleared first, and pending observations block removal.

Stored JSON is validated against its compact representation, so PostgreSQL's added formatting whitespace cannot make a previously valid ledger unreadable. Exact prompt admission counts the ledger-bearing transcript directly; it does not first count a bare transcript that will never be sent. Structured completion and its token-count request use the same thinking setting. The HTTP adapters pass the requested `enable_thinking: false` template option to both llama.cpp and vLLM; llama.cpp documents this option in its [server API](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md#post-v1chatcompletions-openai-compatible-chat-completions-api).

Successful active state is prepended once to the active user message as a transient Harness envelope, preserving its conversation-derived user authority. Harness's separate context-status metadata may still use a provider-supported late system role. The ledger is never persisted in `messages`, never duplicated during the tool loop, and is included in exact context admission and compaction pressure. The permanent agent instruction only contains a short awareness contract, not ledger contents.

Isolated Cron occurrences start without a previous ledger and observe only their own occurrence transcript. Their result is occurrence-local and cannot become the prior state for another isolated occurrence. Continuous jobs follow ordinary conversation semantics.

## Rollout

`GoalLedger__Mode` accepts:

- `disabled`: no observation, persistence, injection, blocking, or context-accounting change;
- `shadow`: observe and persist, but do not inject, block the main run on observer failure, or alter context pressure;
- `active-canary`: active behavior for UUIDs listed in `GoalLedger__CanaryOwnerIds` or `GoalLedger__CanaryConversationIds`, with shadow behavior elsewhere; and
- `active`: active behavior for every conversation.

The provider is an explicit owner default selected in Settings. There is no fallback to the chat provider. Only enabled llama.cpp or vLLM records that advertise prompt metrics, non-streaming completion, and enforced structured output are eligible. A complete startup import uses `GoalLedger__ProviderType`, `GoalLedger__BaseUrl`, `GoalLedger__Model`, and `GoalLedger__RequestTimeoutSeconds` once without overwriting later registry choices.

In active behavior, an unavailable provider, timeout, invalid response, insufficient context, or projection that cannot preserve configured completion headroom fails the run before the main provider is called and leaves the previous successful ledger authoritative. Shadow failures are persisted and surfaced in the read-only Chat inspector while the main run continues.

Settings shows rollout state and the explicit provider. Chat shows the newest attempt, provider/model snapshot, source cursor, failure, and the applicable successful ledger over SSE. `GET /api/goal-ledger/status` exposes non-secret deployment status for the current owner.
