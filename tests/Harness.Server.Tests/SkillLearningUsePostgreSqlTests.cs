using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Round 14: learning is tied to use. A window may refine only a learned skill used in one of its runs, at the revision
// that was used, once that revision stood for a day or a tool failed after the use; an active learned skill never used in
// its first 30 days of Active mode is retired, recoverably.
public sealed class SkillLearningUsePostgreSqlTests
{
    private sealed record Fixture(string ConnectionString, Guid Owner, Guid Agent, Guid Conversation, Guid Scope, Guid Run, Guid Tool, Guid Message,
        SkillStore Catalog, SkillLearningStore Store, NpgsqlConnection Connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
        }

        internal async Task<StoredSkill> PublishAsync(SkillDocument document, CancellationToken ct, bool incubate = false)
        {
            await using var transaction = await Connection.BeginTransactionAsync(ct);
            var stored = await Catalog.PublishAsync(Connection, transaction, Owner, Agent, document,
                [new("message", Message, SkillContract.HashContent("Extract the archive safely."))], false, ct, incubate: incubate);
            await transaction.CommitAsync(ct);
            return Assert.IsType<StoredSkill>(stored);
        }

        internal async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, Connection);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<Fixture> CreateAsync(CancellationToken ct)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"skill-use-{Guid.NewGuid():N}", "Skill use tests");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var (agent, conversation, run, tool, message) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(ct);
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'skills','');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill use');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','Extract the archive safely.');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at) VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp(),clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
                provider_result_content,started_at,completed_at)
            VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'archive-check',gen_random_uuid(),'exec','{}','tar -tvf archive.tar','succeeded',0,
                'ok',clock_timestamp()+interval '1 minute',clock_timestamp()+interval '1 minute');
            """, connection))
        {
            seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
            seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("run", run);
            seed.Parameters.AddWithValue("tool", tool); seed.Parameters.AddWithValue("message", message);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var catalog = new SkillStore(cs);
        await catalog.SetModeAsync(owner.Id, SkillMode.Active, ct);
        await using var scope = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run", connection);
        scope.Parameters.AddWithValue("run", run);
        var scopeId = (Guid)(await scope.ExecuteScalarAsync(ct))!;
        return new(cs, owner.Id, agent, conversation, scopeId, run, tool, message, catalog, new SkillLearningStore(configuration, catalog), connection);
    }

    [PostgreSqlFact]
    public async Task OnlyASkillUsedInTheWindowAtItsCurrentRevisionAndPastItsCooldownIsRefinable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await CreateAsync(ct);
        var used = await f.PublishAsync(SkillContractTests.Example, ct);
        var young = await f.PublishAsync(SkillContractTests.Example with { Title = "Inspect a tar archive", Procedure = ["Run tar -tvf.", "Read every path."] }, ct);
        var unused = await f.PublishAsync(SkillContractTests.Example with { Title = "Inspect a zip archive", Procedure = ["Run unzip -l.", "Read every path."] }, ct);
        await f.ExecuteAsync("""
            UPDATE skill_revisions SET created_at=clock_timestamp()-interval '2 days' WHERE skill_id IN (@used,@unused);
            INSERT INTO skill_use_receipts(skill_id,receipt,run_id,created_at) VALUES(@used,'guidance:a',@run,clock_timestamp()),(@young,'guidance:b',@run,clock_timestamp());
            """, ct, ("used", used.Id), ("young", young.Id), ("unused", unused.Id), ("run", f.Run));
        var job = new SkillLearningJob(Guid.NewGuid(), f.Owner, f.Agent, f.Conversation, f.Scope, 0, "distill", 0,
            new([new("message", f.Message, DateTime.UtcNow, "h"), new("tool", f.Tool, DateTime.UtcNow, "h")], [], 0, null, [], []));

        var inPlay = await f.Store.InPlayAsync(job, ct);
        Assert.Equal(new SkillInPlay(used.Id, 1, true, false), inPlay[used.Id]);
        // Written less than a day ago: in play, comparison only.
        Assert.Equal(new SkillInPlay(young.Id, 1, false, false), inPlay[young.Id]);
        Assert.False(inPlay.ContainsKey(unused.Id));

        // A tool failing after the use lifts the cooldown; a use older than the current revision does not count.
        await f.ExecuteAsync("UPDATE tool_executions SET status='failed',exit_code=1 WHERE id=@tool", ct, ("tool", f.Tool));
        Assert.True((await f.Store.InPlayAsync(job, ct))[young.Id] is { Refinable: true, FailedAfterUse: true });
        await f.ExecuteAsync("UPDATE skill_use_receipts SET created_at=clock_timestamp()-interval '3 days' WHERE skill_id=@used", ct, ("used", used.Id));
        Assert.False((await f.Store.InPlayAsync(job, ct))[used.Id].Refinable);

        // A window without that run has nothing in play.
        Assert.Empty(await f.Store.InPlayAsync(job with { State = job.State with { Sources = [new("message", f.Message, DateTime.UtcNow, "h")] } }, ct));
    }

    [PostgreSqlFact]
    public async Task NeverUsedActiveLearnedSkillsRetireAfterThirtyDaysAndCanBeRestored()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await CreateAsync(ct);
        var stale = await f.PublishAsync(SkillContractTests.Example, ct);
        var recent = await f.PublishAsync(SkillContractTests.Example with { Title = "Inspect a tar archive", Procedure = ["Run tar -tvf.", "Read every path."] }, ct);
        var usedOnce = await f.PublishAsync(SkillContractTests.Example with { Title = "Inspect a zip archive", Procedure = ["Run unzip -l.", "Read every path."] }, ct);
        await f.ExecuteAsync("""
            UPDATE user_skill_settings SET updated_at=clock_timestamp()-interval '40 days' WHERE owner_user_id=@owner;
            UPDATE skills SET activated_at=clock_timestamp()-interval '31 days' WHERE id IN (@stale,@used);
            UPDATE skills SET activated_at=clock_timestamp()-interval '29 days' WHERE id=@recent;
            UPDATE skills SET last_used_at=clock_timestamp()-interval '31 days' WHERE id=@used;
            """, ct, ("owner", f.Owner), ("stale", stale.Id), ("recent", recent.Id), ("used", usedOnce.Id));

        Assert.Equal(0, await f.Catalog.RetireInactiveAsync(ct));
        async Task<(string Status, string? Reason)> StateAsync(Guid id)
        {
            await using var read = new NpgsqlCommand("SELECT status,retirement_reason FROM skills WHERE id=@id", f.Connection);
            read.Parameters.AddWithValue("id", id);
            await using var reader = await read.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
        }
        Assert.Equal(("retired", "unused"), await StateAsync(stale.Id));
        Assert.Equal(("active", null), await StateAsync(recent.Id));
        Assert.Equal(("active", null), await StateAsync(usedOnce.Id));
        Assert.DoesNotContain(await f.Catalog.LookupAsync(f.Owner, f.Agent, "zebra archive", ct), item => item.Id == stale.Id);

        // Restore brings it back at its revision and renews its 30 days.
        Assert.True(await f.Catalog.RestoreUserSkillAsync(f.Owner, stale.Id, ct));
        Assert.Equal(("active", null), await StateAsync(stale.Id));
        Assert.Equal(0, await f.Catalog.RetireInactiveAsync(ct));
        Assert.Equal(("active", null), await StateAsync(stale.Id));
        // A learned skill the owner retired is not restorable.
        await f.ExecuteAsync("UPDATE skills SET status='retired',active_revision=NULL,retirement_reason='operator' WHERE id=@id", ct, ("id", recent.Id));
        Assert.False(await f.Catalog.RestoreUserSkillAsync(f.Owner, recent.Id, ct));

        // Mode recently switched to Active: zero use during Shadow is no evidence, so nothing is retired yet.
        await f.ExecuteAsync("""
            UPDATE skills SET activated_at=clock_timestamp()-interval '31 days' WHERE id=@stale;
            UPDATE user_skill_settings SET updated_at=clock_timestamp()-interval '5 days' WHERE owner_user_id=@owner;
            """, ct, ("stale", stale.Id), ("owner", f.Owner));
        await f.Catalog.RetireInactiveAsync(ct);
        Assert.Equal(("active", null), await StateAsync(stale.Id));
    }

    // A new skill learned in Active mode incubates as shadow; a later window promotes it only when independent: another
    // conversation, at least six hours after the revision. An incubating skill that never recurs retires as unused.
    [PostgreSqlFact]
    public async Task IncubatingSkillsPromoteOnlyOnAnIndependentRecurrenceAndOtherwiseRetire()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await CreateAsync(ct);
        var incubating = await f.PublishAsync(SkillContractTests.Example, ct, incubate: true);
        Assert.Equal("shadow", Assert.Single(await f.Catalog.SearchForLearningAsync(f.Owner, f.Agent, "zebra archive", ct)).Status);
        Assert.Empty(await f.Catalog.LookupAsync(f.Owner, f.Agent, "zebra archive", ct));
        var other = Guid.NewGuid();
        await f.ExecuteAsync("INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@id,@owner,@agent,'Later')", ct,
            ("id", other), ("owner", f.Owner), ("agent", f.Agent));
        SkillLearningJob Job(Guid conversation) => new(Guid.NewGuid(), f.Owner, f.Agent, conversation, f.Scope, 0, "distill", 0, new([], [], 0, null, [], []), "active");
        // Same conversation, or too soon: not independent.
        Assert.False(await f.Store.IndependentRecurrenceAsync(Job(f.Conversation), incubating.Id, 1, ct));
        Assert.False(await f.Store.IndependentRecurrenceAsync(Job(other), incubating.Id, 1, ct));
        await f.ExecuteAsync("UPDATE skill_revisions SET created_at=clock_timestamp()-interval '7 hours' WHERE skill_id=@id", ct, ("id", incubating.Id));
        Assert.False(await f.Store.IndependentRecurrenceAsync(Job(f.Conversation), incubating.Id, 1, ct));
        Assert.True(await f.Store.IndependentRecurrenceAsync(Job(other), incubating.Id, 1, ct));
        Assert.False(await f.Store.IndependentRecurrenceAsync(Job(other), incubating.Id, 2, ct));

        // Never recurred in 30 days of Active mode: retired as unused, restorable as an active skill.
        await f.ExecuteAsync("""
            UPDATE user_skill_settings SET updated_at=clock_timestamp()-interval '40 days' WHERE owner_user_id=@owner;
            UPDATE skills SET activated_at=clock_timestamp()-interval '31 days' WHERE id=@id;
            """, ct, ("owner", f.Owner), ("id", incubating.Id));
        await f.Catalog.RetireInactiveAsync(ct);
        await using (var read = new NpgsqlCommand("SELECT status,retirement_reason FROM skills WHERE id=@id", f.Connection))
        {
            read.Parameters.AddWithValue("id", incubating.Id);
            await using var reader = await read.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(("retired", "unused"), (reader.GetString(0), reader.GetString(1)));
        }
        Assert.True(await f.Catalog.RestoreUserSkillAsync(f.Owner, incubating.Id, ct));
        Assert.Equal("active", Assert.Single(await f.Catalog.LookupAsync(f.Owner, f.Agent, "zebra archive", ct)).Status);
    }
}
