using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLibraryMigrationTests
{
    [PostgreSqlFact]
    public async Task LegacySkillsUpgradeWithoutLosingIdentityOrDependingOnTheOriginAgent()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var token = TestContext.Current.CancellationToken;
        var schema = "skill_library_migration_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // The real migration is executed against the relevant legacy tables in
        // a rollback-only schema, not by changing other tests' public schema.
        async Task Exec(string sql)
        { await using var command = new NpgsqlCommand(sql, connection, transaction); await command.ExecuteNonQueryAsync(token); }
        async Task<object?> Scalar(string sql)
        { await using var command = new NpgsqlCommand(sql, connection, transaction); return await command.ExecuteScalarAsync(token); }
        await Exec($"CREATE SCHEMA {schema}; SET LOCAL search_path TO {schema};");
        await Exec("""
            CREATE TABLE users(id uuid PRIMARY KEY);
            CREATE TABLE agents(id uuid PRIMARY KEY,owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,UNIQUE(id,owner_user_id));
            CREATE TABLE conversations(id uuid PRIMARY KEY,owner_user_id uuid,agent_id uuid);
            CREATE TABLE execution_scopes(id uuid PRIMARY KEY,owner_user_id uuid,conversation_id uuid,active_compaction_id uuid,
                provider_continuation_id text,provider_continuation_fingerprint text,autonomous_epoch bigint DEFAULT 0);
            CREATE TABLE runs(id uuid PRIMARY KEY,owner_user_id uuid,execution_scope_id uuid,status text,created_at timestamptz,
                started_at timestamptz,completed_at timestamptz,error text);
            CREATE TABLE messages(id uuid PRIMARY KEY,content text);
            CREATE TABLE tool_executions(id uuid PRIMARY KEY,completed_at timestamptz,learning_evidence jsonb);
            CREATE TABLE exec_jobs(id uuid PRIMARY KEY,learning_evidence jsonb);
            CREATE TABLE skills (
                id uuid PRIMARY KEY,owner_user_id uuid NOT NULL,agent_id uuid NOT NULL,active_revision integer,
                status text NOT NULL CHECK(status IN ('active','shadow','retired')),CHECK((status='retired')=(active_revision IS NULL)),
                retirement_reason text,source_key text NOT NULL,evidence_key text NOT NULL,
                activated_at timestamptz NOT NULL DEFAULT clock_timestamp(),last_used_at timestamptz,
                FOREIGN KEY(agent_id,owner_user_id) REFERENCES agents(id,owner_user_id) ON DELETE CASCADE,
                UNIQUE(owner_user_id,agent_id,source_key));
            CREATE TABLE skill_source_tombstones(owner_user_id uuid NOT NULL,agent_id uuid NOT NULL,evidence_key text NOT NULL,
                PRIMARY KEY(owner_user_id,agent_id,evidence_key),
                FOREIGN KEY(agent_id,owner_user_id) REFERENCES agents(id,owner_user_id) ON DELETE CASCADE);
            CREATE TABLE skill_revision_tombstones(owner_user_id uuid NOT NULL,agent_id uuid NOT NULL,skill_id uuid NOT NULL,
                revision integer NOT NULL,content_hash text NOT NULL,evidence_key text NOT NULL,reason text NOT NULL,retired_at timestamptz NOT NULL,
                PRIMARY KEY(skill_id,revision),FOREIGN KEY(agent_id,owner_user_id) REFERENCES agents(id,owner_user_id) ON DELETE CASCADE);
            INSERT INTO users VALUES('11111111-1111-1111-1111-111111111111');
            INSERT INTO agents VALUES('22222222-2222-2222-2222-222222222222','11111111-1111-1111-1111-111111111111'),
                ('33333333-3333-3333-3333-333333333333','11111111-1111-1111-1111-111111111111');
            INSERT INTO skills(id,owner_user_id,agent_id,status,source_key,evidence_key) VALUES
                ('44444444-4444-4444-4444-444444444444','11111111-1111-1111-1111-111111111111','22222222-2222-2222-2222-222222222222','retired','source-one','proof-one');
            INSERT INTO skill_source_tombstones SELECT owner_user_id,id,'proof-one' FROM agents;
            INSERT INTO skill_revision_tombstones VALUES('11111111-1111-1111-1111-111111111111','22222222-2222-2222-2222-222222222222',
                '44444444-4444-4444-4444-444444444444',1,repeat('a',64),'proof-one','operator',clock_timestamp());
            """);
        await Exec(SkillStore.SchemaSql);
        await Exec(SkillStore.SchemaSql); // idempotent initialization, including already-upgraded constraints
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM skill_source_tombstones"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM skills"));
        Assert.Equal("source-one", await Scalar("SELECT source_key FROM skills"));
        await Exec("DELETE FROM agents WHERE id='22222222-2222-2222-2222-222222222222'");
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM skills"));
        Assert.IsType<DBNull>(await Scalar("SELECT agent_id FROM skills"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM skill_revision_tombstones"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM skill_source_tombstones"));
        // Removing the owner still owns and removes this data. Disable only the
        // runtime withdrawal trigger for this schema-shape fixture: full tests
        // cover it against the actual run/conversation schema.
        await Exec("ALTER TABLE skills DISABLE TRIGGER skills_withdraw_context; DELETE FROM users;");
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM skills"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM skill_source_tombstones"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM skill_revision_tombstones"));
        await transaction.RollbackAsync(token);
    }
}
