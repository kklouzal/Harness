using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 64 asks a subagent's device confirmation in its main agent's conversation, and holds project bindings to their node.</summary>
public sealed class SchemaVersionSixtyFourDevicesPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsConfirmationsAndTheDevicesProjectBindingsCouldUseAndEndsWithTheFreshCatalog()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema64-{Guid.NewGuid():N}", "Devices");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var project = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);

        await ExecuteAsync(cs, """
            INSERT INTO runs(id,owner_user_id,conversation_id,status,node_scope) VALUES(gen_random_uuid(),@owner,@conversation,'running','project');
            """, ("owner", owner.Id), ("conversation", conversation.Id));
        await ExecuteAsync(cs, SchemaSixtyThreeRestore.Sql);
        await ExecuteAsync(cs, SchemaSixtyThreeRestore.Sql);
        Assert.Equal(63, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal("any_device", await ScalarAsync<string>(cs, "SELECT node_scope FROM runs"));
        await ExecuteAsync(cs, """
            INSERT INTO companion_devices(id,owner_user_id,state,hostname,platform,public_key_spki,spki_sha256,registered_at)
                VALUES(@device,@owner,'active','dev-01','linux','\x00',decode(repeat('00',32),'hex'),clock_timestamp());
            INSERT INTO device_action_confirmations(id,owner_user_id,conversation_id,run_id,tool_execution_id,device_id,node,tool_name,summary,findings,once_only,status,granted_folders,answered_by,resolved_at,expires_at)
                SELECT gen_random_uuid(),@owner,@conversation,id,gen_random_uuid(),@device,'dev-01','exec','rm /srv/data/a','[]',FALSE,
                    'approved_conversation',ARRAY['/srv/data'],'web',clock_timestamp(),clock_timestamp()+interval '5 minutes' FROM runs WHERE conversation_id=@conversation;
            INSERT INTO projects(id,owner_user_id,name,default_branch,state,main_commit) VALUES(@project_id,@owner,'Project','main','ready',repeat('a',40));
            INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,enabled)
                VALUES(@account,@owner,'Account','cloak','{}','authenticated',TRUE);
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,project_id)
                VALUES(gen_random_uuid(),@owner,@account,@chat_agent,@conversation,'Chat','group','server','chat',NULL),
                      (gen_random_uuid(),@owner,@account,@project_agent,@project_conversation,'Project','group','server','project',@project_id);
            """, ("owner", owner.Id), ("conversation", conversation.Id), ("chat_agent", conversation.AgentId), ("project_conversation", project.Id),
            ("project_agent", project.AgentId), ("device", Guid.NewGuid()), ("project_id", Guid.NewGuid()), ("account", Guid.NewGuid()));
        const string Restricted = "SELECT string_agg(display_name || ':' || node_restricted, ',' ORDER BY display_name) FROM channel_bindings";
        Assert.Equal("Chat:true,Project:true", await ScalarAsync<string>(cs, Restricted));
        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
            // Once, at the upgrade: what the owner chooses later stays.
            Assert.Equal(pass == 0 ? "Chat:true,Project:false" : "Chat:true,Project:true", await ScalarAsync<string>(cs, Restricted));
            await ExecuteAsync(cs, "UPDATE channel_bindings SET node_restricted=TRUE");
        }
        Assert.True(await ScalarAsync<bool>(cs, "SELECT bool_and(run_conversation_id=conversation_id) FROM device_action_confirmations"));
    }
}
