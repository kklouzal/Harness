using System.Net.Http.Json;
using System.Text.Json;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 59 removes the goal ledger's own tables, columns, triggers and functions, and nothing else.</summary>
public sealed class SchemaVersionFiftyNinePostgreSqlTests
{
    // What the names below still belong to: the evidence order that skill learning reads. A conversation's own goal (/goal,
    // schema 63) is another feature and is left out by its exact names.
    private const string RemainingNamesSql = """
        SELECT string_agg(name, ' ' ORDER BY name) FROM (
            SELECT relname::text AS name FROM pg_class WHERE relnamespace=current_schema()::regnamespace AND relname LIKE '%goal%'
            UNION SELECT proname::text FROM pg_proc WHERE pronamespace=current_schema()::regnamespace AND prosrc ILIKE '%goal%'
            UNION SELECT tgname::text FROM pg_trigger JOIN pg_class c ON c.oid=tgrelid
                WHERE c.relnamespace=current_schema()::regnamespace AND NOT tgisinternal AND tgname LIKE '%goal%'
            UNION SELECT c.relname || '.' || attname FROM pg_attribute JOIN pg_class c ON c.oid=attrelid AND c.relkind='r'
                WHERE c.relnamespace=current_schema()::regnamespace AND NOT attisdropped AND attname LIKE '%goal%') named
        WHERE name !~ '^(conversation_goals($|[._])|harness_pause_goal_after_(run|stop)$|(execution_scopes|runs)_pause_goal$|runtime_settings\.goal_maximum_follow_ups$)'
        """;

    [PostgreSqlFact]
    public async Task AnUpgradeRemovesTheGoalLedgerOnceAndKeepsEvidenceOrderAndStoredHistory()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema59-{Guid.NewGuid():N}", "Ledger removal");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);

        await ExecuteAsync(cs, LedgerSchemaRollback.RestoreSchemaFiftyEightSql);
        await ExecuteAsync(cs, LedgerSchemaRollback.RestoreSchemaFiftyEightSql);
        Assert.Equal(58, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        var (provider, run, message, tool, goal) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order)
                VALUES (@provider, NULL, 'Shared', 'llama_cpp', 'http://provider.invalid/', 'model', 60, TRUE, 0);
            INSERT INTO provider_defaults (owner_user_id, default_chat_provider_id)
                VALUES (@owner, @provider)
                ON CONFLICT (owner_user_id) DO UPDATE SET default_chat_provider_id=EXCLUDED.default_chat_provider_id;
            UPDATE provider_defaults SET default_goal_ledger_provider_id=@provider,
                default_skill_learning_provider_id=@provider,
                unavailable_default_roles='{goal_ledger,embedding}' WHERE owner_user_id IS NULL;
            INSERT INTO runtime_settings (reserved_completion_tokens) SELECT 4096 WHERE NOT EXISTS (SELECT 1 FROM runtime_settings);
            UPDATE runtime_settings SET goal_ledger_mode='active', goal_ledger_max_tokens=12000;
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, completed_at, goal_ledger_error)
                VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), clock_timestamp(), 'An old warning.');
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                VALUES (@message, @owner, @conversation, @run, 0, 'user', 'Release the site.');
            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                    provider_turn_id, provider_tool_name, provider_arguments_json, provider_result_content, command, status, exit_code, started_at, completed_at)
                VALUES (@tool, @owner, @agent, @conversation, @run, 1, 1, 'call',
                    gen_random_uuid(), 'exec', '{}', 'Done', 'true', 'succeeded', 0, clock_timestamp(), clock_timestamp());
            INSERT INTO goal_nodes (scope_id, id, alias, payload)
                SELECT execution_scope_id, @goal, 1, jsonb_build_object('id', @goal::text,
                    'alias', 1, 'state', 'active', 'revision', 1, 'outcome', 'Release', 'evidenceRefs', jsonb_build_array(@message::text), 'details', '[]'::jsonb)
                FROM runs WHERE id=@run;
            INSERT INTO goal_history (scope_id, goal_id, revision, payload) SELECT scope_id, id, 0, payload FROM goal_nodes;
            INSERT INTO goal_guidance_contexts (scope_id, version, payload)
                SELECT execution_scope_id, 1, '{}' FROM runs WHERE id=@run;
            INSERT INTO conversation_goal_ledger_updates (id, owner_user_id, conversation_id, run_id, execution_scope_id, revision, status, isolated,
                    source_message_id, source_message_created_at, prompt_version, schema_version, ledger, started_at, completed_at, observation_cursor)
                SELECT gen_random_uuid(), @owner, @conversation, id, execution_scope_id, revision, CASE revision WHEN 1 THEN 'succeeded' ELSE 'pending' END, FALSE,
                    @message, clock_timestamp(), 1, 1, CASE revision WHEN 1 THEN '{}'::jsonb END, clock_timestamp(),
                    CASE revision WHEN 1 THEN clock_timestamp() END, '{"At":"2026-11-01T10:00:00Z"}'
                FROM runs, generate_series(1, 2) revision WHERE id=@run;
            UPDATE conversations SET goal_evidence_fence='2026-11-01T10:00:00Z' WHERE id=@conversation;
            INSERT INTO provider_calls (owner_user_id, started_at, completed_at, purpose, provider_id, provider_name, provider_type, provider_model, outcome)
                SELECT @owner, clock_timestamp(), clock_timestamp(), purpose, @provider, 'Shared', 'llama_cpp', 'model', 'succeeded'
                FROM unnest(ARRAY['goal_ledger', 'goal_summary']) purpose;
            INSERT INTO context_injections (owner_user_id, conversation_id, run_id, provider_request, kind, label, carrier, anchor_kind, anchor_id,
                    position, content, content_chars, content_sha256, dedupe_key)
                VALUES (@owner, @conversation, @run, 1, 'goal', 'Harness goal update', 'user', 'message',
                    @message, 'after', 'Done: x', 7, sha256('Done: x'), sha256('goal'));
            """, ("owner", owner.Id), ("agent", conversation.AgentId), ("conversation", conversation.Id), ("provider", provider),
            ("run", run), ("message", message), ("tool", tool), ("goal", goal));
        const string order = """
            SELECT concat_ws(' ', (SELECT goal_evidence_fence FROM conversations WHERE id=@conversation),
                (SELECT goal_ledger_changed_at FROM messages WHERE id=@message), (SELECT goal_ledger_changed_at FROM tool_executions WHERE id=@tool))
            """;
        var before = await ScalarAsync<string>(cs, order, ("conversation", conversation.Id), ("message", message), ("tool", tool));

        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
        Assert.Equal("conversations.goal_evidence_fence goal_ledger_evidence_timestamp invalidate_edited_goal_ledger_evidence "
            + "messages.goal_ledger_changed_at messages_goal_ledger_edit messages_goal_ledger_insert stamp_inserted_goal_ledger_evidence "
            + "tool_executions.goal_ledger_changed_at tool_executions_goal_ledger_complete tool_executions_goal_ledger_insert",
            await ScalarAsync<string>(cs, RemainingNamesSql));
        Assert.Equal(before, await ScalarAsync<string>(cs, order, ("conversation", conversation.Id), ("message", message), ("tool", tool)));
        Assert.Equal("{embedding}", await ScalarAsync<string>(cs,
            "SELECT unavailable_default_roles::text FROM provider_defaults WHERE owner_user_id IS NULL"));
        Assert.Equal(provider, await ScalarAsync<Guid>(cs,
            "SELECT default_skill_learning_provider_id FROM provider_defaults WHERE owner_user_id IS NULL"));
        Assert.Equal(provider, await ScalarAsync<Guid>(cs,
            "SELECT default_chat_provider_id FROM provider_defaults WHERE owner_user_id=@owner", ("owner", owner.Id)));

        // An edit still moves the evidence behind the fence and advances the epoch, now without a goal to correct.
        await ExecuteAsync(cs, "UPDATE messages SET content='Release the other site.' WHERE id=@message", ("message", message));
        Assert.True(await ScalarAsync<bool>(cs, """
            SELECT m.goal_ledger_changed_at>c.goal_evidence_fence AND s.evidence_epoch=1
            FROM messages m JOIN conversations c ON c.id=m.conversation_id JOIN execution_scopes s ON s.id=m.execution_scope_id WHERE m.id=@message
            """, ("message", message)));

        // Calls and injected text of the old ledger are history: still read and shown.
        var now = DateTimeOffset.UtcNow;
        var usage = await client.GetFromJsonAsync<JsonElement>($"/api/usage?from={Uri.EscapeDataString(now.AddHours(-2).ToString("O"))}"
            + $"&to={Uri.EscapeDataString(now.AddHours(1).ToString("O"))}&bucket=hour&tz=UTC", token);
        Assert.Equal(["goal_ledger", "goal_summary"], usage.GetProperty("recentCalls").EnumerateArray()
            .Select(call => call.GetProperty("purpose").GetString()).Order());
        var injections = await client.GetFromJsonAsync<JsonElement>($"/api/conversations/{conversation.Id}/context-injections", token);
        var stored = Assert.Single(injections.GetProperty("injections").EnumerateArray());
        Assert.Equal(("goal", "Harness goal update"), (stored.GetProperty("kind").GetString(), stored.GetProperty("label").GetString()));

        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
    }
}
