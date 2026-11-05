using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The one conversion from per-owner MCP rows to instance configuration (spec 9.3, 19.1), against a schema with the
// tables exactly as the single-owner build created them. Each test has a schema of its own.
public sealed class McpScopeMigrationPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IConfiguration Configuration(string connectionString) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = connectionString,
            [RowLevelSecurity.RuntimeRoleSetting] = PrivatePostgresSchema.RuntimeRole
        }).Build();

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync(Token))!;
    }

    // The tables as they were; verbatim from the last per-owner McpSchema.
    private const string LegacyShapeSql = """
        DROP TABLE mcp_conversation_tools, mcp_conversation_servers, mcp_elicitations, mcp_server_prompts, mcp_tool_definitions,
            mcp_server_tools, mcp_oauth_flows, mcp_credentials, mcp_servers;
        CREATE TABLE mcp_servers (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            name text NOT NULL CHECK (name ~ '^[a-z0-9][a-z0-9-]{0,31}$'),
            url text NOT NULL CHECK (char_length(url) BETWEEN 8 AND 2048 AND url ~ '^https?://'),
            transport text NOT NULL DEFAULT 'auto' CHECK (transport IN ('auto','streamable_http','sse')),
            auth_kind text NOT NULL DEFAULT 'none' CHECK (auth_kind IN ('none','headers','bearer','oauth')),
            allow_private_network boolean NOT NULL DEFAULT false,
            trust_annotations boolean NOT NULL DEFAULT false,
            default_enabled boolean NOT NULL DEFAULT false,
            connect_timeout_seconds integer NOT NULL DEFAULT 30 CHECK (connect_timeout_seconds BETWEEN 1 AND 300),
            call_timeout_seconds integer NOT NULL DEFAULT 120 CHECK (call_timeout_seconds BETWEEN 1 AND 900),
            result_model_bytes integer NOT NULL DEFAULT 32768 CHECK (result_model_bytes BETWEEN 1024 AND 262144),
            server_info jsonb CHECK (server_info IS NULL OR (jsonb_typeof(server_info)='object' AND octet_length(server_info::text) <= 8192)),
            instructions text CHECK (instructions IS NULL OR octet_length(instructions) BETWEEN 1 AND 2048),
            protocol_era text CHECK (protocol_era IS NULL OR protocol_era ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'),
            last_status text NOT NULL DEFAULT 'unknown' CHECK (last_status IN ('unknown','connected','error','failed','needs_auth')),
            last_error text CHECK (last_error IS NULL OR char_length(last_error) BETWEEN 1 AND 2000),
            last_checked_at timestamptz,
            -- The server's discovered capabilities (null until first connected), the owner's "Offer
            -- prompts as commands" switch, and resource counts from the last listing.
            offer_prompts boolean NOT NULL DEFAULT true,
            capabilities jsonb CHECK (capabilities IS NULL OR jsonb_typeof(capabilities)='object'),
            resource_count integer CHECK (resource_count IS NULL OR resource_count >= 0),
            resource_template_count integer CHECK (resource_template_count IS NULL OR resource_template_count >= 0),
            resource_counts_complete boolean NOT NULL DEFAULT false,
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT mcp_servers_owner_name_key UNIQUE (owner_user_id, name),
            CONSTRAINT mcp_servers_id_owner_key UNIQUE (id, owner_user_id),
            CONSTRAINT mcp_servers_http_private_check CHECK (url ~ '^https://' OR allow_private_network),
            CHECK ((resource_count IS NULL) = (resource_template_count IS NULL))
        );

        -- Static headers / bearer token ('static') and the OAuth credential ('oauth': the owner's
        -- pre-registered client and/or the tokens with the client registration they were issued to):
        -- AES-256-GCM ciphertext under the operator credential key, bound to the server id and kind.
        -- For 'oauth', has_token says tokens are stored and oauth_client that a pre-registered client
        -- is; the issuer, granted scope and expiry are kept in clear for display (none is a secret).
        CREATE TABLE mcp_credentials (
            server_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            kind text NOT NULL CHECK (kind IN ('static','oauth')),
            ciphertext bytea NOT NULL CHECK (octet_length(ciphertext) BETWEEN 38 AND 300000),
            header_names text[] NOT NULL DEFAULT '{}' CHECK (cardinality(header_names) <= 32),
            has_token boolean NOT NULL DEFAULT false,
            oauth_client boolean NOT NULL DEFAULT false,
            oauth_issuer text CHECK (oauth_issuer IS NULL OR char_length(oauth_issuer) BETWEEN 1 AND 2048),
            oauth_scope text CHECK (oauth_scope IS NULL OR char_length(oauth_scope) BETWEEN 1 AND 4096),
            oauth_expires_at timestamptz,
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (server_id, kind),
            FOREIGN KEY (server_id, owner_user_id) REFERENCES mcp_servers(id, owner_user_id) ON DELETE CASCADE
        );

        -- One browser sign-in (docs/mcp.md#oauth): the SHA-256 of its state, at most ten minutes,
        -- used once (consumed_at). The PKCE verifier stays in the SDK's memory, so a flow outlives
        -- neither its process nor expiry. The SDK itself checks the issuer and sends the resource
        -- and callback, so the flow does not record them; the columns that once did are dropped.
        CREATE TABLE mcp_oauth_flows (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            server_id uuid NOT NULL,
            state_sha256 text NOT NULL UNIQUE CHECK (state_sha256 ~ '^[0-9a-f]{64}$'),
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            consumed_at timestamptz,
            CHECK (expires_at > created_at AND expires_at <= created_at + interval '10 minutes'),
            FOREIGN KEY (server_id, owner_user_id) REFERENCES mcp_servers(id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX mcp_oauth_flows_server_idx ON mcp_oauth_flows(server_id);

        -- A server's request for user input during one tool call (docs/mcp.md#elicitation): form
        -- fields (Harness's normalized flat schema) or a URL. Answers go to the server and are not
        -- stored; status records the outcome.
        CREATE TABLE mcp_elicitations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            run_id uuid NOT NULL,
            tool_execution_id uuid NOT NULL,
            server_id uuid NOT NULL,
            tool_name text NOT NULL CHECK (char_length(tool_name) BETWEEN 1 AND 128),
            mode text NOT NULL CHECK (mode IN ('form','url')),
            message text NOT NULL CHECK (char_length(message) BETWEEN 1 AND 4000),
            fields jsonb CHECK (fields IS NULL OR (jsonb_typeof(fields)='array' AND octet_length(fields::text) <= 131072)),
            url text CHECK (url IS NULL OR char_length(url) BETWEEN 8 AND 2048),
            status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','accepted','declined','cancelled','expired')),
            resolution text CHECK (resolution IS NULL OR char_length(resolution) BETWEEN 1 AND 500),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expires_at timestamptz NOT NULL,
            resolved_at timestamptz,
            CHECK ((mode = 'form') = (fields IS NOT NULL) AND (mode = 'url') = (url IS NOT NULL)),
            CHECK ((status = 'pending') = (resolved_at IS NULL)),
            FOREIGN KEY (run_id, owner_user_id, conversation_id) REFERENCES runs(id, owner_user_id, conversation_id) ON DELETE CASCADE,
            FOREIGN KEY (server_id, owner_user_id) REFERENCES mcp_servers(id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX mcp_elicitations_pending_idx ON mcp_elicitations(conversation_id) WHERE status = 'pending';
        CREATE INDEX mcp_elicitations_run_idx ON mcp_elicitations(run_id);

        CREATE TABLE mcp_server_tools (
            server_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            tool_name text NOT NULL CHECK (char_length(tool_name) BETWEEN 1 AND 128),
            harness_name text NOT NULL CHECK (harness_name ~ '^[A-Za-z0-9_-]{1,50}$' AND position('__' in harness_name) > 0),
            title text CHECK (title IS NULL OR char_length(title) BETWEEN 1 AND 200),
            description text NOT NULL DEFAULT '' CHECK (char_length(description) <= 10000),
            input_schema jsonb CHECK (input_schema IS NULL OR jsonb_typeof(input_schema)='object'),
            output_schema jsonb,
            annotations jsonb CHECK (annotations IS NULL OR jsonb_typeof(annotations)='object'),
            definition_sha256 text NOT NULL CHECK (definition_sha256 ~ '^[0-9a-f]{64}$'),
            -- The pinned definition as the server advertised it (what the owner reviews); the columns
            -- above are what Harness derives from it and advertises.
            pinned_definition jsonb NOT NULL CHECK (jsonb_typeof(pinned_definition)='object'),
            pending_definition jsonb CHECK (pending_definition IS NULL OR jsonb_typeof(pending_definition)='object'),
            pending_sha256 text CHECK (pending_sha256 IS NULL OR pending_sha256 ~ '^[0-9a-f]{64}$'),
            default_enabled boolean NOT NULL DEFAULT false,
            read_only boolean NOT NULL DEFAULT false,
            -- input_schema NULL: the pinned schema cannot be made safe (schema_error says why).
            -- input_schema set with schema_error: the name collides with another tool.
            schema_error text CHECK (schema_error IS NULL OR char_length(schema_error) BETWEEN 1 AND 1000),
            token_estimate integer CHECK (token_estimate IS NULL OR token_estimate >= 0),
            first_seen_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            last_seen_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            removed_at timestamptz,
            -- Harness's own per-server resource tools (<server>__read_resource, <server>__list_resources)
            -- are rows here so selection, defaults, snapshots, naming and Plan mode treat them like
            -- every tool. Their reserved tool names contain ':', which reconciliation refuses for
            -- server-advertised tools.
            kind text NOT NULL DEFAULT 'tool',
            PRIMARY KEY (server_id, tool_name),
            FOREIGN KEY (server_id, owner_user_id) REFERENCES mcp_servers(id, owner_user_id) ON DELETE CASCADE,
            CHECK (kind IN ('tool','resource_read','resource_list')
                AND (kind='tool' OR tool_name IN ('harness:read_resource','harness:list_resources'))),
            CHECK ((pending_definition IS NULL) = (pending_sha256 IS NULL)),
            CHECK (input_schema IS NOT NULL OR schema_error IS NOT NULL)
        );
        -- No two advertisable tools of one owner share a model-facing name.
        CREATE UNIQUE INDEX mcp_server_tools_advertised_name_idx
            ON mcp_server_tools(owner_user_id, harness_name) WHERE removed_at IS NULL AND schema_error IS NULL;

        -- Advertised definitions by pin, immutable: a run's snapshot names (server, tool, sha) and
        -- replay, counting and maintenance rebuild exactly that catalogue after later approvals.
        CREATE TABLE mcp_tool_definitions (
            server_id uuid NOT NULL REFERENCES mcp_servers(id) ON DELETE CASCADE,
            tool_name text NOT NULL,
            definition_sha256 text NOT NULL CHECK (definition_sha256 ~ '^[0-9a-f]{64}$'),
            harness_name text NOT NULL,
            description text NOT NULL CHECK (char_length(description) <= 10000),
            input_schema jsonb NOT NULL CHECK (jsonb_typeof(input_schema)='object'),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (server_id, tool_name, definition_sha256)
        );

        CREATE TABLE mcp_conversation_servers (
            conversation_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            server_id uuid NOT NULL,
            enabled boolean NOT NULL,
            PRIMARY KEY (conversation_id, server_id),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (server_id, owner_user_id) REFERENCES mcp_servers(id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX mcp_conversation_servers_server_idx ON mcp_conversation_servers(server_id);
        CREATE TABLE mcp_conversation_tools (
            conversation_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            server_id uuid NOT NULL,
            tool_name text NOT NULL,
            enabled boolean NOT NULL,
            PRIMARY KEY (conversation_id, server_id, tool_name),
            FOREIGN KEY (conversation_id, server_id) REFERENCES mcp_conversation_servers(conversation_id, server_id) ON DELETE CASCADE,
            FOREIGN KEY (server_id, tool_name) REFERENCES mcp_server_tools(server_id, tool_name) ON DELETE CASCADE
        );
        CREATE INDEX mcp_conversation_tools_tool_idx ON mcp_conversation_tools(server_id, tool_name);

        -- Prompts a server lists (docs/mcp.md#prompts). They are user-triggered slash commands whose
        -- content the server returns at each prompts/get, so there is no pinning: the listing is
        -- recorded for the command menu and refreshed with the tools.
        CREATE TABLE mcp_server_prompts (
            server_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            prompt_name text NOT NULL CHECK (char_length(prompt_name) BETWEEN 1 AND 256),
            title text CHECK (title IS NULL OR char_length(title) BETWEEN 1 AND 200),
            description text CHECK (description IS NULL OR char_length(description) BETWEEN 1 AND 2000),
            arguments jsonb NOT NULL DEFAULT '[]' CHECK (jsonb_typeof(arguments)='array' AND jsonb_array_length(arguments) <= 32),
            command_name text CHECK (command_name IS NULL OR command_name ~ '^[a-z0-9][a-z0-9_-]{0,31}$'),
            command_error text CHECK (command_error IS NULL OR char_length(command_error) BETWEEN 1 AND 1000),
            first_seen_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            last_seen_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            removed_at timestamptz,
            PRIMARY KEY (server_id, prompt_name),
            FOREIGN KEY (server_id, owner_user_id) REFERENCES mcp_servers(id, owner_user_id) ON DELETE CASCADE,
            CHECK (command_name IS NOT NULL OR command_error IS NOT NULL)
        );
        -- No two offered prompts of one owner share a command name.
        CREATE UNIQUE INDEX mcp_server_prompts_command_idx
            ON mcp_server_prompts(owner_user_id, command_name) WHERE removed_at IS NULL AND command_error IS NULL;
        """;

    private sealed record Account(Guid Owner, Guid Conversation);

    // Accounts and conversations come first: the selection trigger belongs to the instance shape.
    private static async Task<Account> AccountAsync(string connectionString, string name)
    {
        var (owner, agent, conversation, provider) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(connectionString, """
            INSERT INTO users (id, username, normalized_username, display_name, role, state, concurrency_stamp, origin, activated_at)
            VALUES (@owner, @name, @name, @name, 'Administrator', 'active', @owner::text, 'invited', clock_timestamp());
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
            VALUES (@provider, NULL, @name, 'llama.cpp', 'http://service.invalid/', 'model', 60, TRUE,
                (SELECT count(*) FROM providers WHERE owner_user_id IS NULL), jsonb_build_object('baseUrl', 'http://service.invalid/'));
            INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@agent, @owner, 'Agent', 'Prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model) VALUES (@conversation, @owner, @agent, 'History', @provider, 'model');
            """, ("owner", owner), ("name", name), ("agent", agent), ("conversation", conversation), ("provider", provider));
        return new(owner, conversation);
    }

    private static async Task<Guid> LegacyServerAsync(string connectionString, Account account, string name, string tool)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(connectionString, """
            INSERT INTO mcp_servers (id, owner_user_id, name, url, default_enabled, last_status) VALUES (@id, @owner, @name, 'https://mcp.example/' || @name, TRUE, 'connected');
            INSERT INTO mcp_server_tools (server_id, owner_user_id, tool_name, harness_name, input_schema, definition_sha256, pinned_definition, default_enabled)
            VALUES (@id, @owner, 'echo', @tool, '{"type":"object"}', repeat('a', 64), '{"name":"echo","inputSchema":{"type":"object"}}', TRUE);
            INSERT INTO mcp_tool_definitions (server_id, tool_name, definition_sha256, harness_name, description, input_schema)
            VALUES (@id, 'echo', repeat('a', 64), @tool, 'Echo.', '{"type":"object"}');
            INSERT INTO mcp_server_prompts (server_id, owner_user_id, prompt_name, command_name) VALUES (@id, @owner, 'review', @name || '-review');
            INSERT INTO mcp_conversation_servers (conversation_id, owner_user_id, server_id, enabled) VALUES (@conversation, @owner, @id, TRUE);
            INSERT INTO mcp_conversation_tools (conversation_id, owner_user_id, server_id, tool_name, enabled) VALUES (@conversation, @owner, @id, 'echo', TRUE);
            """, ("id", id), ("owner", account.Owner), ("name", name), ("tool", tool), ("conversation", account.Conversation));
        return id;
    }

    [PostgreSqlFact]
    public async Task TwoOwnersServersBecomeInstanceConfigurationKeepingIdsCiphertextAndPrivateSelections()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = Configuration(cs);
        await DatabaseInitializer.MigrateAsync(configuration, Token);
        var (alice, bob) = (await AccountAsync(cs, "alice"), await AccountAsync(cs, "bob"));
        await ExecuteAsync(cs, LegacyShapeSql);
        var aliceServer = await LegacyServerAsync(cs, alice, "docs", "docs__echo");
        var bobServer = await LegacyServerAsync(cs, bob, "tickets", "tickets__echo");
        var protector = new CredentialProtector(RandomNumberGenerator.GetBytes(32));
        var secret = new McpStaticCredential(new Dictionary<string, string> { ["X-Key"] = "header-secret" }, null);
        var ciphertext = protector.Protect(secret.Serialize(), $"harness:mcp-credential:v1:{bobServer:D}:static");
        await ExecuteAsync(cs, """
            UPDATE mcp_servers SET auth_kind='headers' WHERE id=@id;
            INSERT INTO mcp_credentials (server_id, owner_user_id, kind, ciphertext, header_names) VALUES (@id, @owner, 'static', @ciphertext, '{X-Key}');
            INSERT INTO mcp_oauth_flows (id, owner_user_id, server_id, state_sha256, created_at, expires_at)
            VALUES (gen_random_uuid(), @owner, @id, repeat('b', 64), clock_timestamp(), clock_timestamp() + interval '5 minutes');
            """, ("id", bobServer), ("owner", bob.Owner), ("ciphertext", ciphertext));

        for (var repeat = 0; repeat < 2; repeat++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, Token);
            foreach (var table in new[] { "mcp_servers", "mcp_credentials", "mcp_server_tools", "mcp_server_prompts", "mcp_oauth_flows" })
                Assert.Equal(0L, await ScalarAsync<long>(cs,
                    "SELECT count(*) FROM pg_attribute WHERE attrelid=@table::regclass AND attname='owner_user_id' AND NOT attisdropped", ("table", table)));
            Assert.Equal(alice.Owner, await ScalarAsync<Guid>(cs, "SELECT created_by_user_id FROM mcp_servers WHERE id=@id", ("id", aliceServer)));
            Assert.Equal(bob.Owner, await ScalarAsync<Guid>(cs, "SELECT created_by_user_id FROM mcp_servers WHERE id=@id", ("id", bobServer)));
            Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_server_tools WHERE server_id=@id AND approved_at IS NOT NULL", ("id", aliceServer)));
            // Selections stay with their owner, as a foreign key now ties them to it.
            Assert.Equal(alice.Owner, await ScalarAsync<Guid>(cs, "SELECT owner_user_id FROM mcp_conversation_tools WHERE conversation_id=@c", ("c", alice.Conversation)));
            // Each flow lived in a process's memory; none outlives the conversion.
            Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_oauth_flows"));
        }

        // The ciphertext's binding names the server, not an owner, so it still decrypts, through the restricted role.
        var store = new McpStore(configuration, protector);
        Assert.Equal("header-secret", (await store.ReadCredentialAsync(bobServer, Token))!.Headers["X-Key"]);
        Assert.Equal(new[] { "docs", "tickets" }, (await store.ListServersAsync(Token)).Select(server => server.Config.Name));
        // A conversation's run snapshot reads as before, and a later conversation gets both servers' defaults.
        var snapshot = await ScalarAsync<string>(cs, "SELECT harness_mcp_run_tools(@owner, @c)::text", ("owner", alice.Owner), ("c", alice.Conversation));
        Assert.Contains("docs__echo", snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain("tickets__echo", snapshot, StringComparison.Ordinal);
        var later = await AccountAsync(cs, "carol");
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_conversation_servers WHERE conversation_id=@c", ("c", later.Conversation)));

        // A creator's removal takes no shared server with it.
        await ExecuteAsync(cs, "DELETE FROM users WHERE id=@owner", ("owner", alice.Owner));
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_servers WHERE id=@id", ("id", aliceServer)));
    }

    public static TheoryData<string, string, string, string> Collisions => new()
    {
        { "docs", "docs__echo", "docs", "other__echo" },
        { "docs", "same__echo", "tickets", "same__echo" },
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Collisions))]
    public async Task ConfigurationTwoOwnersCannotBothKeepIsRefusedChangingNothing(string firstName, string firstTool, string secondName, string secondTool)
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = Configuration(cs);
        await DatabaseInitializer.MigrateAsync(configuration, Token);
        var (alice, bob) = (await AccountAsync(cs, "alice"), await AccountAsync(cs, "bob"));
        await ExecuteAsync(cs, LegacyShapeSql);
        var kept = await LegacyServerAsync(cs, alice, firstName, firstTool);
        var renamed = await LegacyServerAsync(cs, bob, secondName, secondTool);

        var refused = await Assert.ThrowsAsync<InstanceScopeConflictException>(() => DatabaseInitializer.MigrateAsync(configuration, Token));
        Assert.Contains(alice.Owner.ToString(), refused.Message, StringComparison.Ordinal);
        Assert.Contains(bob.Owner.ToString(), refused.Message, StringComparison.Ordinal);
        Assert.Equal(alice.Owner, await ScalarAsync<Guid>(cs, "SELECT owner_user_id FROM mcp_servers WHERE id=@id", ("id", kept)));

        // The operator's decision, then the conversion goes through.
        await ExecuteAsync(cs, """
            UPDATE mcp_servers SET name='renamed' WHERE id=@id;
            UPDATE mcp_server_tools SET harness_name='renamed__echo' WHERE server_id=@id;
            UPDATE mcp_server_prompts SET command_name='renamed-review' WHERE server_id=@id;
            """, ("id", renamed));
        await DatabaseInitializer.MigrateAsync(configuration, Token);
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM mcp_servers WHERE created_by_user_id IS NOT NULL"));
    }
}
