# Provider removal

Settings previews removal before asking for confirmation. The preview reports how many conversations will move, the replacement default chat provider and configured model, and any blocker. Conversation counts include ordinary Chat, channel conversations and child conversations, and private Cron conversations.

## Preconditions

- Replace every default role referencing the provider first, or clear its assignment where that role is optional and supports clearing. Chat, goal-ledger, compaction, memory-curator, embedding, speech-to-text, and text-to-speech roles are independent; removing a speech or embedding default must not silently substitute a chat model.
- Finish or cancel affected queued/running runs and background execution jobs. Pending compactions and goal-ledger observations also block removal, including work using the provider after its conversation has selected another provider.
- If conversations need migration, the replacement must be a different, enabled, installed chat-capable provider selected as the owner's chat default.

Removal moves live conversation selections to that default provider's configured model and clears reasoning overrides and native continuation state. Related Cron and channel-binding editor revisions advance. Conversation messages and historical run, compaction, and goal-ledger provider/model attribution are preserved; pending timers and completed-job wakes use the current conversation selection when they next queue a run.

## API and consistency

`GET /api/providers/{providerId}/deletion-preview` is read-only. `DELETE /api/providers/{providerId}` rechecks eligibility inside the migration transaction before changing or deleting anything. Settings supplies `expectedConversationCount`, `expectedReplacementProviderId`, and `expectedReplacementModel` query parameters from its preview. When the expected count is supplied, a changed count or applicable replacement produces `409` and requires reviewing the preview again. The parameters are optional for existing direct API clients; eligibility checks always apply.

Owner-scoped registry serialization and non-waiting locks on affected jobs, bindings, and conversations prevent partial migrations and conflicting edits. Busy settings return `409` for a later retry. Successful removal commits migration, registry deletion, and display-order adjustment together, then notifies affected conversation streams.

Historical provider IDs are provenance rather than foreign keys into the live registry. Conversation and default-role foreign keys remain enforced. Startup removes the old historical foreign keys idempotently and retains recorded snapshot identity. Legacy empty HTTP configuration is reconstructed from the snapshot's own recorded URL, never from today's conversation provider or default.

After a referenced provider has been removed, older server versions that recreate historical foreign keys are not compatible with that database. A rollback to those versions requires restoring the pre-removal database state; use the normal database backup procedure before rollout. This implementation does not itself deploy changes or alter the production database.

Removing a provider record does not sign out its connected account. Existing Codex authentication reconciliation can recreate a Codex record on a subsequent successful account refresh if none remains. This is the existing account-management behavior, not a provider-deletion retry.
