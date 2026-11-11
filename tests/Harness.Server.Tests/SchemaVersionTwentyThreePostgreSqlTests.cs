using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 23 (docs/mcp.md#per-account-credentials): mcp_servers.credential_mode, and mcp_account_credentials with its
/// generation sequence, owner policy and the two definer functions; harness_mcp_run_tools offers a per-account
/// server's tools only to an account that has its own credential. RestoreSchemaTwentyTwoSql is the release's down-SQL:
/// every account's own credential is dropped with the table, every server reads as shared again (a per-account server
/// then has no credential until an Administrator enters one or signs in), and the schema-22 body of
/// harness_mcp_run_tools returns. Run the schema-22 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentyThreePostgreSqlTests
{
    internal const string RestoreSchemaTwentyTwoSql = SchemaVersionTwentyFourPostgreSqlTests.RestoreSchemaTwentyThreeSql + """
        UPDATE harness_schema_version SET version = 22;
        CREATE OR REPLACE FUNCTION harness_mcp_run_tools(p_owner uuid, p_conversation uuid) RETURNS jsonb
            LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(jsonb_agg(jsonb_build_object('server_id',selected.server_id,'tool_name',selected.tool_name,
                    'harness_name',selected.harness_name,'definition_sha256',selected.definition_sha256)
                    ORDER BY selected.harness_name), '[]'::jsonb)
            FROM (SELECT t.server_id, t.tool_name, t.harness_name, t.definition_sha256
                FROM mcp_conversation_servers cs
                JOIN mcp_conversation_tools ct ON ct.conversation_id=cs.conversation_id AND ct.server_id=cs.server_id AND ct.enabled
                JOIN mcp_server_tools t ON t.server_id=ct.server_id AND t.tool_name=ct.tool_name
                JOIN mcp_servers s ON s.id=t.server_id AND s.enabled AND s.retired_at IS NULL
                WHERE cs.conversation_id=harness_mcp_selection_conversation(p_conversation) AND cs.owner_user_id=p_owner
                  AND cs.enabled AND t.removed_at IS NULL AND t.schema_error IS NULL AND t.approved_at IS NOT NULL
                ORDER BY t.harness_name LIMIT 256) selected
        $body$;
        CREATE OR REPLACE FUNCTION harness_mcp_run_instructions(p_owner uuid, p_conversation uuid) RETURNS jsonb
            LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(jsonb_agg(jsonb_build_object('server_id',s.id,'name',s.name,'instructions',s.instructions)
                    ORDER BY s.name), '[]'::jsonb)
            FROM mcp_servers s
            WHERE s.instructions IS NOT NULL
              AND s.id IN (SELECT (tool->>'server_id')::uuid FROM jsonb_array_elements(harness_mcp_run_tools(p_owner, p_conversation)) tool)
        $body$;
        DROP FUNCTION harness_mcp_account_credential_count(uuid);
        DROP FUNCTION harness_mcp_clear_account_credentials(uuid);
        DROP TABLE mcp_account_credentials;
        DROP SEQUENCE mcp_account_credential_generations;
        ALTER TABLE mcp_servers DROP CONSTRAINT mcp_servers_credential_mode_check;
        ALTER TABLE mcp_servers DROP COLUMN credential_mode;
        """;

    [PostgreSqlFact]
    public async Task SchemaTwentyTwoMigratesInPlaceKeepsServersSharedAndTheDownSqlDropsEveryAccountCredential()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema23-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema23-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;

        // Schema 23: a server is shared unless set otherwise; per-account needs an authentication kind; a credential
        // belongs to one account and one server and goes with either.
        var (shared, perAccount, doomed, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var ciphertext = new byte[40];
        await ExecuteAsync(cs, """
            INSERT INTO mcp_servers(id, name, url) VALUES(@shared, 'shared', 'https://shared.example/mcp');
            INSERT INTO mcp_servers(id, name, url, auth_kind, credential_mode)
                VALUES(@per, 'tickets', 'https://tickets.example/mcp', 'bearer', 'per_account'), (@doomed, 'doomed', 'https://doomed.example/mcp', 'bearer', 'per_account');
            INSERT INTO users (id, username, normalized_username, display_name, role, state, concurrency_stamp, origin, activated_at)
                VALUES(@other, 'schema23-other', 'schema23-other', 'Other', 'User', 'active', 'stamp', 'invited', clock_timestamp());
            INSERT INTO mcp_account_credentials(server_id, owner_user_id, kind, ciphertext, has_token)
                VALUES(@per, @owner, 'static', @ciphertext, TRUE), (@per, @other, 'static', @ciphertext, TRUE), (@doomed, @owner, 'static', @ciphertext, TRUE);
            """, ("shared", shared), ("per", perAccount), ("doomed", doomed), ("owner", owner), ("other", other), ("ciphertext", ciphertext));
        Assert.Equal("shared", await ScalarAsync<string>(cs, "SELECT credential_mode FROM mcp_servers WHERE id=@id", ("id", shared)));
        Assert.Equal("23514", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs,
            "UPDATE mcp_servers SET credential_mode='per_account' WHERE id=@id", ("id", shared)))).SqlState);
        Assert.Equal(2, await ScalarAsync<int>(cs, "SELECT harness_mcp_account_credential_count(@id)", ("id", perAccount)));
        Assert.Equal(3L, await ScalarAsync<long>(cs, "SELECT count(DISTINCT generation) FROM mcp_account_credentials"));
        // Cascades: the account, and the server.
        await ExecuteAsync(cs, "DELETE FROM users WHERE id=@id", ("id", other));
        await ExecuteAsync(cs, "DELETE FROM mcp_servers WHERE id=@id", ("id", doomed));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_account_credentials"));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT relrowsecurity FROM pg_class WHERE oid='mcp_account_credentials'::regclass"));

        // Down: the credential table, its sequence and functions and the mode are gone; the snapshot function answers again.
        await ExecuteAsync(cs, RestoreSchemaTwentyTwoSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_class WHERE relname IN ('mcp_account_credentials','mcp_account_credential_generations','mcp_account_credentials_owner_idx') AND relnamespace=current_schema()::regnamespace"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_proc WHERE proname IN ('harness_mcp_account_credential_count','harness_mcp_clear_account_credentials') AND pronamespace=current_schema()::regnamespace"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM pg_attribute WHERE attrelid='mcp_servers'::regclass AND attname='credential_mode' AND NOT attisdropped"));
        Assert.Equal("[]", await ScalarAsync<string>(cs, "SELECT harness_mcp_run_tools(@owner, @conversation)::text", ("owner", owner), ("conversation", Guid.NewGuid())));
        Assert.Equal("[]", await ScalarAsync<string>(cs, "SELECT harness_mcp_run_instructions(@owner, @conversation)::text", ("owner", owner), ("conversation", Guid.NewGuid())));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 22 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: every server is shared (the mode did not survive the rollback), and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_servers WHERE credential_mode <> 'shared'"));
        Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_account_credentials"));
        await ExecuteAsync(cs, "DELETE FROM mcp_servers");
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
