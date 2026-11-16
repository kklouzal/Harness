using Npgsql;

namespace Harness.Server.Tests;

// Evidence messages of every provenance class (MemoryNominationSchema): a web-chat user message (direct), an assistant
// report whose run had a succeeded tool call (observed), an assistant report without one (reported), group-channel
// messages by a participant (speaker), by the owner's configured Cloak user id (direct) and by a label two people share
// (reported).
internal sealed class MemoryNominationFixture
{
    internal const string OwnerCloakId = "0123456789abcdef0123456789abcdef";
    internal const string DanaNativeId = "dana-native-7f3a";

    internal required string ConnectionString { get; init; }
    internal required Guid Owner { get; init; }
    internal Guid Agent { get; init; } = Guid.NewGuid();
    internal Guid WebConversation { get; } = Guid.NewGuid();
    internal Guid GroupConversation { get; } = Guid.NewGuid();
    internal Guid WebUser { get; private set; }
    internal Guid ToolReport { get; private set; }
    internal Guid PlainReport { get; private set; }
    internal Guid GroupDana { get; private set; }
    internal Guid GroupOwner { get; private set; }
    internal Guid GroupSam { get; private set; }
    private Guid account;

    internal static async Task<MemoryNominationFixture> CreateAsync(string connectionString, Guid owner, CancellationToken token,
        bool createAgent = true, Guid? agent = null)
    {
        var fixture = new MemoryNominationFixture { ConnectionString = connectionString, Owner = owner, Agent = agent ?? Guid.NewGuid() };
        await fixture.SeedAsync(createAgent, token);
        return fixture;
    }

    private async Task SeedAsync(bool createAgent, CancellationToken token)
    {
        account = Guid.NewGuid();
        await ExecuteAsync(token, (createAgent ? "INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');\n" : "") + """
            UPDATE users SET cloak_user_id=@cloak WHERE id=@owner;
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@web,@owner,@agent,'Web'),(@group,@owner,@agent,'Room');
            INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state) VALUES(@account,@owner,'Cloak','cloak','not_required');
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,
                    native_scope_id,native_conversation_id,channel_mode,require_agent_name,multi_user)
                VALUES(gen_random_uuid(),@owner,@account,@agent,@group,'Room','group','server','room','text',TRUE,TRUE);
            """, ("agent", Agent), ("owner", Owner), ("cloak", OwnerCloakId), ("web", WebConversation), ("group", GroupConversation),
            ("account", account));
        WebUser = await MessageAsync(WebConversation, "user", "I prefer tabs.", multiUser: false, token);
        ToolReport = await MessageAsync(WebConversation, "assistant", "The build now uses .NET 10.", multiUser: false, token, tool: true);
        PlainReport = await MessageAsync(WebConversation, "assistant", "I think the server moved.", multiUser: false, token);
        GroupDana = await MessageAsync(GroupConversation, "user", "[user: Dana]: I live in Lisbon now.", multiUser: true, token,
            speaker: ("Dana", DanaNativeId));
        // Cloak hands ids out dashed or undashed; the owner's stored id is the undashed lowercase form.
        GroupOwner = await MessageAsync(GroupConversation, "user", "[user: Kai]: We moved the repository.", multiUser: true, token,
            speaker: ("Kai", "01234567-89AB-cdef-0123-456789abcdef"));
        GroupSam = await MessageAsync(GroupConversation, "user", "[user: Sam]: I like tea.", multiUser: true, token, speaker: ("Sam", "sam-one"));
        await MessageAsync(GroupConversation, "user", "[user: Sam]: Hello.", multiUser: true, token, speaker: ("Sam", "sam-two"));
    }

    internal async Task<Guid> MessageAsync(Guid conversation, string role, string content, bool multiUser, CancellationToken token,
        bool tool = false, (string Label, string NativeId)? speaker = null, DateTime? at = null, bool voice = false)
    {
        var (run, message) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(token, """
            INSERT INTO runs (id, owner_user_id, conversation_id, status, completed_at, multi_user_channel)
                VALUES (@run, @owner, @conversation, 'succeeded', clock_timestamp(), @multi);
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at)
                VALUES (@message, @owner, @conversation, @run, 0, @role, @content, COALESCE(@at, clock_timestamp()));
            """, ("run", run), ("owner", Owner), ("conversation", conversation), ("multi", multiUser), ("message", message),
            ("role", role), ("content", content), ("at", (object?)at ?? DBNull.Value));
        if (tool)
            await ExecuteAsync(token, """
                INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id,
                        status, started_at, completed_at, command, exit_code)
                    VALUES (gen_random_uuid(), @owner, @agent, @conversation, @run, 1, 1, 'call', 'succeeded', clock_timestamp(),
                        clock_timestamp(), 'dotnet build', 0);
                """, ("owner", Owner), ("agent", Agent), ("conversation", conversation), ("run", run));
        if (speaker is { } who)
            await ExecuteAsync(token, """
                INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,native_conversation_id,
                        native_user_id,native_message_id,content,channel_mode,status,conversation_id,run_id,sender_label)
                    VALUES(gen_random_uuid(),@owner,@account,@key,'message','group','room',@native,@key,@content,@mode,'admitted',
                        @conversation,@run,@label);
                """, ("owner", Owner), ("account", account), ("key", Guid.NewGuid().ToString("N")), ("native", who.NativeId), ("mode", voice ? "voice" : "text"),
                ("content", content), ("conversation", conversation), ("run", run), ("label", who.Label));
        return message;
    }

    internal async Task<Guid> DreamPageAsync(CancellationToken token)
    {
        var page = Guid.NewGuid();
        await ExecuteAsync(token, "INSERT INTO memory_dream_pages(id,owner_user_id,agent_id,conversation_id,stage_item_cursor) VALUES(@page,@owner,@agent,@web,0);",
            ("page", page), ("owner", Owner), ("agent", Agent), ("web", WebConversation));
        return page;
    }

    private async Task ExecuteAsync(CancellationToken token, string sql, params (string Key, object Value)[] values)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
        await command.ExecuteNonQueryAsync(token);
    }
}
