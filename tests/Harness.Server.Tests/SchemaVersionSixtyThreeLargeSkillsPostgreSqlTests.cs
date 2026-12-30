using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 63 lets a user's skill hold 64 KiB and records the form a skill was sent in; what was sent before was whole.</summary>
public sealed class SchemaVersionSixtyThreeLargeSkillsPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsEveryDeliveryAndTheLimitOfLearnedSkills()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema63-{Guid.NewGuid():N}", "Large skills");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var skill = await new SkillStore(cs).CreateUserSkillAsync(owner.Id, SkillFormsTests.Sized(8192), token);
        var freshCatalog = await CatalogAsync(cs);
        await ExecuteAsync(cs, LargeSkillSchemaRollback.RestoreSchemaSixtyTwoSql);
        await ExecuteAsync(cs, LargeSkillSchemaRollback.RestoreSchemaSixtyTwoSql);
        Assert.Equal(62, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        var (run, message) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(@message,@owner,@conversation,@run,0,'user','Start');
            INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,delivery_order,anchor_message_id,run_id,status)
                SELECT execution_scope_id,'window',@skill,1,11,@message,@run,'accepted' FROM runs WHERE id=@run;
            """, ("run", run), ("message", message), ("owner", owner.Id), ("conversation", conversation.Id), ("skill", skill.Id));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }
        Assert.Equal("full:11", await ScalarAsync<string>(cs, "SELECT form || ':' || delivery_order FROM skill_context_deliveries"));
        // The card of the same revision can stand beside its text, and more than twelve deliveries fit in a window.
        await ExecuteAsync(cs, """
            INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,delivery_order,anchor_message_id,run_id,status,form)
                SELECT scope_id,window_key,skill_id,revision,12,anchor_message_id,run_id,status,'card' FROM skill_context_deliveries;
            """);
    }
}
