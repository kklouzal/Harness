/// <summary>
/// Memory lookups in multi-user channels (owner decision 2026-11-10, review/whole-audit-20261106/mumemory.md). A multi-user
/// conversation (a multi-user binding's conversation or sub-conversation, and every subagent child of its runs) cannot
/// retrieve the agent's memory, so the owner's saved facts, Wiki and past conversations cannot reach the other people in
/// the channel. It still creates memory: memory_edit stays, its messages are indexed and are Dreaming evidence, and the
/// owner's private conversations recall them. An Administrator can allow lookups for one binding
/// (<c>channel_bindings.allow_memory_lookups</c>, default off, multi-user bindings only); only such a binding can also turn
/// active memory on (owner, 2026-11-10). Past-conversation recall still never uses multi-user conversations as sources.
///
/// The retrieval tools join the run's switched-off tools (<see cref="ChannelToolSwitches"/>): a run takes the union at
/// claim (<c>harness_run_tool_exclusions</c>), so the catalog leaves them out, <see cref="ChannelToolsPolicy"/> refuses
/// them at dispatch, active memory (which needs memory_search) stays off, and a subagent child takes its parent run's
/// set through <c>harness_run_disabled_tools</c>; since schema 34 the child is also judged by its team's root conversation
/// (<see cref="TeamRootSql"/>), which the skill-learning checks read directly.
/// </summary>
internal static class MultiUserMemoryLookups
{
    /// <summary>
    /// Every tool that reads memory back: search (saved memories, Wiki passages, past conversations), read by ID, and the
    /// recent list with snippets. memory_edit only writes and returns its own receipt, so it stays.
    /// </summary>
    internal static readonly IReadOnlyList<string> RetrievalTools = [MemoryTools.SearchName, MemoryTools.GetName, MemoryTools.ListName];

    internal static bool IsRetrieval(string toolName) => RetrievalTools.Contains(toolName, StringComparer.Ordinal);

    // Schema 12. harness_run_tool_exclusions wraps harness_run_disabled_tools rather than changing it, so a child still
    // resolves through its parent run's stored set (which already holds the union) and the helper keeps one owner.
    internal static readonly string SchemaSql = $$"""
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS allow_memory_lookups boolean NOT NULL DEFAULT FALSE;
        DO $memory_lookups$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_memory_lookups_multi_user
                CHECK (NOT allow_memory_lookups OR multi_user);
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $memory_lookups$;
        -- Active memory (schema 8's check) is allowed on a multi-user binding only while it allows memory lookups; replaced
        -- once, so a repeated migration does not revalidate it.
        DO $active_memory_lookups$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_bindings'::regclass
                AND conname='channel_bindings_active_memory_check' AND pg_get_constraintdef(oid) LIKE '%allow_memory_lookups%') THEN
                ALTER TABLE channel_bindings DROP CONSTRAINT IF EXISTS channel_bindings_active_memory_check;
                ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_active_memory_check
                    CHECK (NOT active_memory OR ((NOT multi_user OR allow_memory_lookups)
                        AND NOT ('{{MemoryTools.SearchName}}' = ANY (disabled_tools))));
            END IF;
        END $active_memory_lookups$;

        -- Whether the conversation's own binding, or the binding whose sub-conversation it is, is multi-user without
        -- memory lookups allowed. A subagent child is never bound; it inherits through its parent run's set. Schema 34's
        -- TeamRootSql replaces this body (it is replayed after this step on every migration).
        CREATE OR REPLACE FUNCTION harness_memory_lookups_blocked(p_owner uuid, p_conversation uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_bindings b
                 WHERE b.conversation_id=p_conversation AND b.owner_user_id=p_owner),
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_binding_subconversations sc
                 INNER JOIN channel_bindings b ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
                 WHERE sc.conversation_id=p_conversation AND sc.owner_user_id=p_owner),
                FALSE)
        $body$;

        -- What a run of the conversation takes at claim: the binding's switched-off tools, plus the memory retrieval tools
        -- when lookups are blocked (each name once, switched-off tools first).
        CREATE OR REPLACE FUNCTION harness_run_tool_exclusions(p_owner uuid, p_conversation uuid)
            RETURNS text[] LANGUAGE sql STABLE AS $body$
            SELECT CASE WHEN harness_memory_lookups_blocked(p_owner, p_conversation)
                THEN disabled || ARRAY(SELECT name FROM unnest(ARRAY['{{string.Join("','", RetrievalTools)}}']::text[])
                    WITH ORDINALITY AS t(name, position) WHERE NOT name = ANY (disabled) ORDER BY position)
                ELSE disabled END
            FROM (SELECT harness_run_disabled_tools(p_owner, p_conversation) AS disabled) current
        $body$;
        """;
    /// <summary>
    /// Schema 34: harness_memory_lookups_blocked judges a subagent member's conversation by its team's root conversation
    /// (<c>team_members.team_conversation_id</c>, the conversation every member at every depth belongs to), so the rule
    /// covers every subagent child of a blocked conversation for the checks that read the function directly (skill
    /// learning, skill outcomes and matching) and not only through the parent run's stored tool set. Then, for the root:
    /// its own binding, the binding whose sub-conversation it is, or the binding a cron job of it posts its results to
    /// (where it was created, or the binding chosen for it; schema 32), even while that destination is unreachable, so a
    /// scheduled result cannot carry the owner's saved facts into the channel either. Replaces the schema-12 and
    /// schema-32 bodies; applied after schema 33's step; idempotent.
    /// </summary>
    internal const string TeamRootSql = """
        CREATE OR REPLACE FUNCTION harness_memory_lookups_blocked(p_owner uuid, p_conversation uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_bindings b
                 WHERE b.conversation_id=root.id AND b.owner_user_id=p_owner),
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM channel_binding_subconversations sc
                 INNER JOIN channel_bindings b ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
                 WHERE sc.conversation_id=root.id AND sc.owner_user_id=p_owner),
                (SELECT b.multi_user AND NOT b.allow_memory_lookups FROM cron_jobs j
                 LEFT JOIN channel_inbound_events e ON e.id=j.origin_event_id AND e.owner_user_id=j.owner_user_id AND j.deliver_to_origin
                 INNER JOIN channel_bindings b ON b.id=COALESCE(j.delivery_binding_id, e.binding_id) AND b.owner_user_id=j.owner_user_id
                 WHERE j.conversation_id=root.id AND j.owner_user_id=p_owner),
                FALSE)
            FROM (SELECT COALESCE((SELECT m.team_conversation_id FROM team_members m
                WHERE m.conversation_id=p_conversation AND m.owner_user_id=p_owner), p_conversation) AS id) root
        $body$;
        """;
}
