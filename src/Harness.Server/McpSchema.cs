using Npgsql;

/// <summary>
/// MCP storage (docs/mcp.md#storage). Instance configuration, with no owner and no row-level security
/// because it holds no private content: the server registry, every tool a server has advertised with
/// its pinned and pending definitions, encrypted credentials, OAuth sign-in flows, and content-addressed
/// advertised definitions for run snapshots. Private to the consuming owner: per-conversation selections
/// and elicitation requests. A conversation's selection is materialized from the defaults when the
/// conversation commits (every creation path, through the deferred trigger below); subagent children
/// have no rows and resolve to their parent. Runs record their effective MCP tools at claim.
/// </summary>
internal static class McpSchema
{
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS mcp_servers (
            id uuid PRIMARY KEY,
            -- Attribution only: the account that configured it, never its owner (spec 9.4).
            created_by_user_id uuid,
            name text NOT NULL CHECK (name ~ '^[a-z0-9][a-z0-9-]{0,31}$'),
            url text NOT NULL CHECK (char_length(url) BETWEEN 8 AND 2048 AND url ~ '^https?://'),
            transport text NOT NULL DEFAULT 'auto' CHECK (transport IN ('auto','streamable_http','sse')),
            auth_kind text NOT NULL DEFAULT 'none' CHECK (auth_kind IN ('none','headers','bearer','oauth')),
            allow_private_network boolean NOT NULL DEFAULT false,
            trust_annotations boolean NOT NULL DEFAULT false,
            default_enabled boolean NOT NULL DEFAULT false,
            -- Off fences every owner: no new selection, session or dispatch.
            enabled boolean NOT NULL DEFAULT true,
            connect_timeout_seconds integer NOT NULL DEFAULT 30 CHECK (connect_timeout_seconds BETWEEN 1 AND 300),
            call_timeout_seconds integer NOT NULL DEFAULT 120 CHECK (call_timeout_seconds BETWEEN 1 AND 900),
            result_model_bytes integer NOT NULL DEFAULT 32768 CHECK (result_model_bytes BETWEEN 1024 AND 262144),
            server_info jsonb CHECK (server_info IS NULL OR (jsonb_typeof(server_info)='object' AND octet_length(server_info::text) <= 8192)),
            instructions text CHECK (instructions IS NULL OR octet_length(instructions) BETWEEN 1 AND 2048),
            protocol_era text CHECK (protocol_era IS NULL OR protocol_era ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'),
            last_status text NOT NULL DEFAULT 'unknown' CHECK (last_status IN ('unknown','connected','error','failed','needs_auth')),
            last_error text CHECK (last_error IS NULL OR char_length(last_error) BETWEEN 1 AND 2000),
            last_checked_at timestamptz,
            -- The server's discovered capabilities (null until first connected), the "Offer prompts as
            -- commands" switch, and resource counts from the last listing. These, the status above and
            -- the instructions come from administrative discovery only, never a consuming owner's session.
            offer_prompts boolean NOT NULL DEFAULT true,
            capabilities jsonb CHECK (capabilities IS NULL OR jsonb_typeof(capabilities)='object'),
            resource_count integer CHECK (resource_count IS NULL OR resource_count >= 0),
            resource_template_count integer CHECK (resource_template_count IS NULL OR resource_template_count >= 0),
            resource_counts_complete boolean NOT NULL DEFAULT false,
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            -- Advances when the credential is replaced or removed or a sign-in installs new tokens, not
            -- when a refresh rotates them: sessions and refresh leases belong to one generation.
            credential_generation bigint NOT NULL DEFAULT 1 CHECK (credential_generation > 0),
            -- Removed servers stay as tombstones with their configuration and credentials gone: run
            -- snapshots, receipts and selections refer to them (spec 9.4).
            retired_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT mcp_servers_http_private_check CHECK (url ~ '^https://' OR allow_private_network),
            CHECK ((resource_count IS NULL) = (resource_template_count IS NULL))
        );

        -- Static headers / bearer token ('static') and the OAuth credential ('oauth': the
        -- pre-registered client and/or the tokens with the client registration they were issued to):
        -- AES-256-GCM ciphertext under the operator credential key, bound to the server id and kind.
        -- For 'oauth', has_token says tokens are stored and oauth_client that a pre-registered client
        -- is; the issuer, granted scope and expiry are kept in clear for display (none is a secret).
        CREATE TABLE IF NOT EXISTS mcp_credentials (
            server_id uuid NOT NULL REFERENCES mcp_servers(id) ON DELETE CASCADE,
            kind text NOT NULL CHECK (kind IN ('static','oauth')),
            ciphertext bytea NOT NULL CHECK (octet_length(ciphertext) BETWEEN 38 AND 300000),
            header_names text[] NOT NULL DEFAULT '{}' CHECK (cardinality(header_names) <= 32),
            has_token boolean NOT NULL DEFAULT false,
            oauth_client boolean NOT NULL DEFAULT false,
            oauth_issuer text CHECK (oauth_issuer IS NULL OR char_length(oauth_issuer) BETWEEN 1 AND 2048),
            oauth_scope text CHECK (oauth_scope IS NULL OR char_length(oauth_scope) BETWEEN 1 AND 4096),
            oauth_expires_at timestamptz,
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (server_id, kind)
        );

        -- One browser sign-in (docs/mcp.md#oauth): the SHA-256 of its state, at most ten minutes, used
        -- once (consumed_at), by the administrator's session that started it, for the configuration
        -- and credential generation it started under. The PKCE verifier stays in the SDK's memory, so a flow outlives
        -- neither its process nor expiry. The SDK itself checks the issuer and sends the resource
        -- and callback, so the flow does not record them; the columns that once did are dropped.
        CREATE TABLE IF NOT EXISTS mcp_oauth_flows (
            id uuid PRIMARY KEY,
            initiated_by_user_id uuid NOT NULL,
            initiating_session_id uuid NOT NULL,
            server_id uuid NOT NULL REFERENCES mcp_servers(id) ON DELETE CASCADE,
            configuration_revision bigint NOT NULL,
            credential_generation bigint NOT NULL,
            state_sha256 text NOT NULL UNIQUE CHECK (state_sha256 ~ '^[0-9a-f]{64}$'),
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            consumed_at timestamptz,
            CHECK (expires_at > created_at AND expires_at <= created_at + interval '10 minutes')
        );
        ALTER TABLE mcp_oauth_flows DROP COLUMN IF EXISTS expected_issuer, DROP COLUMN IF EXISTS resource,
            DROP COLUMN IF EXISTS redirect_uri;
        CREATE INDEX IF NOT EXISTS mcp_oauth_flows_server_idx ON mcp_oauth_flows(server_id);

        -- A server's request for user input during one tool call (docs/mcp.md#elicitation): form
        -- fields (Harness's normalized flat schema) or a URL. Answers go to the server and are not
        -- stored; status records the outcome.
        CREATE TABLE IF NOT EXISTS mcp_elicitations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            run_id uuid NOT NULL,
            tool_execution_id uuid NOT NULL,
            server_id uuid NOT NULL REFERENCES mcp_servers(id),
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
            FOREIGN KEY (run_id, owner_user_id, conversation_id) REFERENCES runs(id, owner_user_id, conversation_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS mcp_elicitations_pending_idx ON mcp_elicitations(conversation_id) WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS mcp_elicitations_run_idx ON mcp_elicitations(run_id);

        CREATE TABLE IF NOT EXISTS mcp_server_tools (
            server_id uuid NOT NULL REFERENCES mcp_servers(id) ON DELETE CASCADE,
            tool_name text NOT NULL CHECK (char_length(tool_name) BETWEEN 1 AND 128),
            harness_name text NOT NULL CHECK (harness_name ~ '^[A-Za-z0-9_-]{1,50}$' AND position('__' in harness_name) > 0),
            title text CHECK (title IS NULL OR char_length(title) BETWEEN 1 AND 200),
            description text NOT NULL DEFAULT '' CHECK (char_length(description) <= 10000),
            input_schema jsonb CHECK (input_schema IS NULL OR jsonb_typeof(input_schema)='object'),
            output_schema jsonb,
            annotations jsonb CHECK (annotations IS NULL OR jsonb_typeof(annotations)='object'),
            definition_sha256 text NOT NULL CHECK (definition_sha256 ~ '^[0-9a-f]{64}$'),
            -- The pinned definition as the server advertised it (what an Administrator reviews); the columns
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
            -- Null: found by automatic discovery and held back from every conversation until an
            -- Administrator approves it (spec 9.3). Administrative discovery approves what it lists.
            approved_at timestamptz DEFAULT clock_timestamp(),
            -- Harness's own per-server resource tools (<server>__read_resource, <server>__list_resources)
            -- are rows here so selection, defaults, snapshots, naming and Plan mode treat them like
            -- every tool. Their reserved tool names contain ':', which reconciliation refuses for
            -- server-advertised tools.
            kind text NOT NULL DEFAULT 'tool',
            PRIMARY KEY (server_id, tool_name),
            CHECK (kind IN ('tool','resource_read','resource_list')
                AND (kind='tool' OR tool_name IN ('harness:read_resource','harness:list_resources'))),
            CHECK ((pending_definition IS NULL) = (pending_sha256 IS NULL)),
            CHECK (input_schema IS NOT NULL OR schema_error IS NOT NULL)
        );

        -- Advertised definitions by pin, immutable: a run's snapshot names (server, tool, sha) and
        -- replay, counting and maintenance rebuild exactly that catalogue after later approvals.
        CREATE TABLE IF NOT EXISTS mcp_tool_definitions (
            server_id uuid NOT NULL REFERENCES mcp_servers(id) ON DELETE CASCADE,
            tool_name text NOT NULL,
            definition_sha256 text NOT NULL CHECK (definition_sha256 ~ '^[0-9a-f]{64}$'),
            harness_name text NOT NULL,
            description text NOT NULL CHECK (char_length(description) <= 10000),
            input_schema jsonb NOT NULL CHECK (jsonb_typeof(input_schema)='object'),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (server_id, tool_name, definition_sha256)
        );

        CREATE TABLE IF NOT EXISTS mcp_conversation_servers (
            conversation_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            server_id uuid NOT NULL,
            enabled boolean NOT NULL,
            PRIMARY KEY (conversation_id, server_id),
            CONSTRAINT mcp_conversation_servers_owner_key UNIQUE (conversation_id, server_id, owner_user_id),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations(id, owner_user_id) ON DELETE CASCADE,
            -- No cascade: removing a shared server must not reach private history.
            FOREIGN KEY (server_id) REFERENCES mcp_servers(id)
        );
        CREATE INDEX IF NOT EXISTS mcp_conversation_servers_server_idx ON mcp_conversation_servers(server_id);
        CREATE TABLE IF NOT EXISTS mcp_conversation_tools (
            conversation_id uuid NOT NULL,
            owner_user_id uuid NOT NULL,
            server_id uuid NOT NULL,
            tool_name text NOT NULL,
            enabled boolean NOT NULL,
            PRIMARY KEY (conversation_id, server_id, tool_name),
            FOREIGN KEY (conversation_id, server_id, owner_user_id)
                REFERENCES mcp_conversation_servers(conversation_id, server_id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (server_id, tool_name) REFERENCES mcp_server_tools(server_id, tool_name)
        );
        CREATE INDEX IF NOT EXISTS mcp_conversation_tools_tool_idx ON mcp_conversation_tools(server_id, tool_name);

        -- Prompts a server lists (docs/mcp.md#prompts). They are user-triggered slash commands whose
        -- content the server returns at each prompts/get, so there is no pinning: the listing is
        -- recorded for the command menu and refreshed with the tools.
        CREATE TABLE IF NOT EXISTS mcp_server_prompts (
            server_id uuid NOT NULL REFERENCES mcp_servers(id) ON DELETE CASCADE,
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
            CHECK (command_name IS NOT NULL OR command_error IS NOT NULL)
        );

        ALTER TABLE runs ADD COLUMN IF NOT EXISTS mcp_tools jsonb;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS mcp_instructions jsonb;
        DO $mcp_runs$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='runs'::regclass AND conname='runs_mcp_snapshot_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_mcp_snapshot_check CHECK (
                    (mcp_tools IS NULL OR jsonb_typeof(mcp_tools)='array')
                    AND (mcp_instructions IS NULL OR jsonb_typeof(mcp_instructions)='array'));
            END IF;
        END $mcp_runs$;
        """;

    // After the conversion: these name columns only the instance shape has.
    internal const string RoutinesSql = """
        -- Among present servers a name is the tool prefix; a retired one frees it.
        CREATE UNIQUE INDEX IF NOT EXISTS mcp_servers_name_key ON mcp_servers(name) WHERE retired_at IS NULL;
        -- No two advertisable tools share a model-facing name.
        CREATE UNIQUE INDEX IF NOT EXISTS mcp_server_tools_advertised_name_idx
            ON mcp_server_tools(harness_name) WHERE removed_at IS NULL AND schema_error IS NULL;
        -- No two offered prompts share a command name.
        CREATE UNIQUE INDEX IF NOT EXISTS mcp_server_prompts_command_idx
            ON mcp_server_prompts(command_name) WHERE removed_at IS NULL AND command_error IS NULL;

        -- The conversation whose selection applies: a subagent child uses its parent's.
        CREATE OR REPLACE FUNCTION harness_mcp_selection_conversation(p_conversation uuid) RETURNS uuid
            LANGUAGE sql STABLE AS $body$
            SELECT COALESCE((SELECT parent_conversation_id FROM subagent_tasks WHERE child_conversation_id=p_conversation),
                p_conversation)
        $body$;

        -- A run's effective MCP tools, recorded at claim (RunWorker.ClaimAsync) in harness_name order,
        -- at most 256 (McpSelectionStore.MaxEnabledTools; native catalogues allow 1000 tools in all).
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

        -- Instructions of the servers that contribute at least one of those tools, by server name.
        CREATE OR REPLACE FUNCTION harness_mcp_run_instructions(p_owner uuid, p_conversation uuid) RETURNS jsonb
            LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(jsonb_agg(jsonb_build_object('server_id',s.id,'name',s.name,'instructions',s.instructions)
                    ORDER BY s.name), '[]'::jsonb)
            FROM mcp_servers s
            WHERE s.instructions IS NOT NULL
              AND s.id IN (SELECT (tool->>'server_id')::uuid FROM jsonb_array_elements(harness_mcp_run_tools(p_owner, p_conversation)) tool)
        $body$;

        -- Deferred to commit, when a subagent child's subagent_tasks row exists, so every creation
        -- path (web, project, channel routing and rotation, /new, cron) materializes the defaults and
        -- children never do. Defaults changed later never touch existing conversations.
        CREATE OR REPLACE FUNCTION harness_mcp_materialize_selection() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM conversations WHERE id=NEW.id)
               OR EXISTS(SELECT 1 FROM subagent_tasks WHERE child_conversation_id=NEW.id) THEN
                RETURN NULL;
            END IF;
            INSERT INTO mcp_conversation_servers(conversation_id, owner_user_id, server_id, enabled)
                SELECT NEW.id, NEW.owner_user_id, s.id, TRUE FROM mcp_servers s
                WHERE s.default_enabled AND s.enabled AND s.retired_at IS NULL
                ON CONFLICT DO NOTHING;
            INSERT INTO mcp_conversation_tools(conversation_id, owner_user_id, server_id, tool_name, enabled)
                SELECT NEW.id, NEW.owner_user_id, t.server_id, t.tool_name, TRUE
                FROM mcp_server_tools t JOIN mcp_servers s ON s.id=t.server_id
                WHERE s.default_enabled AND s.enabled AND s.retired_at IS NULL AND t.default_enabled AND t.removed_at IS NULL
                  AND t.approved_at IS NOT NULL
                ON CONFLICT DO NOTHING;
            RETURN NULL;
        END $body$;
        DROP TRIGGER IF EXISTS harness_mcp_materialize_selection_trigger ON conversations;
        CREATE CONSTRAINT TRIGGER harness_mcp_materialize_selection_trigger AFTER INSERT ON conversations
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION harness_mcp_materialize_selection();
        """;
}

/// <summary>
/// The one conversion from per-owner MCP rows to instance configuration: servers, credentials, tools and
/// prompts keep their identifiers and ciphertext (credential binding data names the server, not an owner),
/// the owner becomes attribution, and selections and elicitations stay with their owner. It refuses,
/// changing nothing, when historical owners hold configuration that would have to be chosen between
/// (spec 19.1). Sign-in flows are dropped: each lived in its process's memory, which has ended.
/// </summary>
internal static class McpScopeMigration
{
    internal const string ConversionSql = """
        DO $scope$
        DECLARE item record;
        BEGIN
            FOR item IN SELECT conrelid::regclass AS relation, conname FROM pg_constraint
                WHERE contype='f' AND ((confrelid='mcp_servers'::regclass AND cardinality(conkey)=2)
                    OR conrelid='mcp_conversation_tools'::regclass)
            LOOP
                EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I', item.relation, item.conname);
            END LOOP;
        END $scope$;
        ALTER TABLE mcp_servers
            DROP CONSTRAINT mcp_servers_owner_name_key,
            DROP CONSTRAINT mcp_servers_id_owner_key,
            ADD COLUMN created_by_user_id uuid,
            ADD COLUMN enabled boolean NOT NULL DEFAULT true,
            ADD COLUMN credential_generation bigint NOT NULL DEFAULT 1 CHECK (credential_generation > 0),
            ADD COLUMN retired_at timestamptz;
        UPDATE mcp_servers SET created_by_user_id=owner_user_id;
        ALTER TABLE mcp_servers DROP COLUMN owner_user_id;
        ALTER TABLE mcp_credentials DROP COLUMN owner_user_id,
            ADD FOREIGN KEY (server_id) REFERENCES mcp_servers(id) ON DELETE CASCADE;
        DELETE FROM mcp_oauth_flows;
        ALTER TABLE mcp_oauth_flows DROP COLUMN owner_user_id,
            ADD COLUMN initiated_by_user_id uuid NOT NULL,
            ADD COLUMN initiating_session_id uuid NOT NULL,
            ADD COLUMN configuration_revision bigint NOT NULL,
            ADD COLUMN credential_generation bigint NOT NULL,
            ADD FOREIGN KEY (server_id) REFERENCES mcp_servers(id) ON DELETE CASCADE;
        ALTER TABLE mcp_elicitations ADD FOREIGN KEY (server_id) REFERENCES mcp_servers(id);
        ALTER TABLE mcp_server_tools DROP COLUMN owner_user_id,
            ADD COLUMN approved_at timestamptz DEFAULT clock_timestamp(),
            ADD FOREIGN KEY (server_id) REFERENCES mcp_servers(id) ON DELETE CASCADE;
        ALTER TABLE mcp_server_prompts DROP COLUMN owner_user_id,
            ADD FOREIGN KEY (server_id) REFERENCES mcp_servers(id) ON DELETE CASCADE;
        ALTER TABLE mcp_conversation_servers
            ADD CONSTRAINT mcp_conversation_servers_owner_key UNIQUE (conversation_id, server_id, owner_user_id),
            ADD FOREIGN KEY (server_id) REFERENCES mcp_servers(id);
        ALTER TABLE mcp_conversation_tools
            ADD FOREIGN KEY (conversation_id, server_id, owner_user_id)
                REFERENCES mcp_conversation_servers(conversation_id, server_id, owner_user_id) ON DELETE CASCADE,
            ADD FOREIGN KEY (server_id, tool_name) REFERENCES mcp_server_tools(server_id, tool_name);
        """;

    internal static async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        bool perOwner;
        await using (var shape = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='mcp_servers'::regclass AND attname='owner_user_id' AND NOT attisdropped)
            """, connection, transaction))
            perOwner = await shape.ExecuteScalarAsync(cancellationToken) is true;
        if (perOwner)
        {
            var conflicts = await FindConflictsAsync(connection, transaction, cancellationToken);
            if (conflicts.Count > 0) throw new InstanceScopeConflictException(conflicts);
            await using var convert = new NpgsqlCommand(ConversionSql, connection, transaction);
            await convert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var routines = new NpgsqlCommand(McpSchema.RoutinesSql, connection, transaction);
        await routines.ExecuteNonQueryAsync(cancellationToken);
    }

    // A server's name is its tool and command prefix, so two accounts' servers of one name cannot both be
    // shared; names derived from different prefixes can still meet, and every index below becomes instance-wide.
    private static async Task<IReadOnlyList<string>> FindConflictsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 'MCP server name "' || name || '" is configured by ' || count(*) || ' accounts ('
                || string_agg(owner_user_id::text, ', ' ORDER BY owner_user_id) || ')'
            FROM mcp_servers GROUP BY name HAVING count(*) > 1
            UNION ALL
            SELECT 'MCP tool name "' || harness_name || '" is advertised by ' || count(DISTINCT owner_user_id) || ' accounts ('
                || string_agg(DISTINCT owner_user_id::text, ', ') || ')'
            FROM mcp_server_tools WHERE removed_at IS NULL AND schema_error IS NULL
            GROUP BY harness_name HAVING count(DISTINCT owner_user_id) > 1
            UNION ALL
            SELECT 'MCP prompt command "' || command_name || '" is offered by ' || count(DISTINCT owner_user_id) || ' accounts ('
                || string_agg(DISTINCT owner_user_id::text, ', ') || ')'
            FROM mcp_server_prompts WHERE removed_at IS NULL AND command_error IS NULL
            GROUP BY command_name HAVING count(DISTINCT owner_user_id) > 1
            ORDER BY 1
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var conflicts = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) conflicts.Add(reader.GetString(0));
        return conflicts;
    }
}
