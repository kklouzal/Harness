using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 67 lets a conversation be branched (ConversationBranchSchema): earlier rows are originals, and keep their files.</summary>
public sealed class SchemaVersionSixtySevenPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnUpgradeKeepsEveryRowAndAConversationFromBeforeItCanBeBranched()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema67-{Guid.NewGuid():N}", "Branches");
        var owner = await TestDatabase.InitializeAsync(configuration, token);
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        var freshCatalog = await CatalogAsync(cs);

        await ExecuteAsync(cs, ConversationBranchSchemaRollback.Sql);
        await ExecuteAsync(cs, ConversationBranchSchemaRollback.Sql);
        Assert.Equal(65, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.NotEqual(freshCatalog, await CatalogAsync(cs));
        var (run, input, reply, file) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@input,@owner,@conversation,@run,0,'user','What is this?');
            INSERT INTO message_attachments(id,owner_user_id,agent_id,conversation_id,message_id,ordinal,original_file_name,kind,media_type,byte_length,sha256,content,
                    workspace_relative_path,attached_at)
                SELECT @file,@owner,agent_id,id,@input,0,'note.txt','file','text/plain',4,sha256('teal'),'teal','inbox/' || @file || '/note.txt',clock_timestamp()
                FROM conversations WHERE id=@conversation;
            UPDATE runs SET status='running',started_at=clock_timestamp() WHERE id=@run;
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@reply,@owner,@conversation,@run,1,'assistant','A kettle.');
            UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
            """, ("run", run), ("input", input), ("reply", reply), ("file", file), ("owner", owner.Id), ("conversation", conversation.Id));
        const string evidenceSql = "SELECT count(*) FROM memory_index_jobs";
        var evidence = await ScalarAsync<long>(cs, evidenceSql);
        Assert.True(evidence > 0);

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }

        var made = await new ConversationBranchService(configuration).BranchAsync(owner.Id, conversation.Id, reply, null, token);
        Assert.Equal(ConversationBranchStatus.Created, made.Status);
        const string filesSql = "SELECT string_agg(COALESCE(encode(content,'escape'), 'shared'), ' ' ORDER BY content NULLS LAST) FROM message_attachments";
        Assert.Equal("teal shared", await ScalarAsync<string>(cs, filesSql));
        Assert.Equal(evidence, await ScalarAsync<long>(cs, evidenceSql));

        // Going back gives a branch files of its own; coming again leaves both as ordinary conversations.
        await ExecuteAsync(cs, ConversationBranchSchemaRollback.Sql);
        Assert.Equal("teal teal", await ScalarAsync<string>(cs, filesSql));
        await DatabaseInitializer.MigrateAsync(configuration, token);
        Assert.Equal(freshCatalog, await CatalogAsync(cs));
        Assert.Equal(4L, await ScalarAsync<long>(cs, "SELECT count(*) FROM messages WHERE copied_from_id IS NULL"));
    }
}
