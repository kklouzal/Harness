/// <summary>
/// Schema 11: subagent teams (review/subagents/plan.md, release 1; docs/execution.md#subagents). A team is a root
/// conversation and its members. A member (<c>team_members</c>) is one child agent with a handle unique for the team's
/// lifetime; its conversation holds its history. Each run of a member is an activation (<c>subagent_tasks</c>, one row
/// per child run, which keeps the per-run settlement, report and authority rules the table always had). Messages
/// between agents (<c>team_messages</c>) reach each recipient through a delivery row and a <c>conversation_wakes</c>
/// row of kind <c>agent_message</c>; a pending <c>team.wait</c> is a <c>team_waits</c> row plus, with a timeout, a wake
/// of kind <c>team_wait</c>. A retired member keeps its row (state retired, handle taken) and its conversation. The structure also holds what later releases
/// add (nesting: <c>parent_member_id</c>, <c>depth</c>; isolation; board posts: a message without deliveries).
/// Applied after the schema-10 step, so a fresh schema and a migrated one have the same column order.
/// </summary>
internal static class SubagentSchema
{
    // A team.send message; a member's task prompt (its first message) may be longer (SubagentTools.MaxPromptCharacters).
    internal const int MaximumMessageCharacters = 4_000;
    internal const int MaximumBodyCharacters = 16_000;
    internal const int MaximumWakeCharacters = 17_000;
    internal const int MaximumHandleCharacters = 24;

    internal static readonly string Sql = $$"""
        -- Instance-wide limits (Settings -> Execution -> Subagents). Release 1 has the limits it enforces.
        CREATE TABLE IF NOT EXISTS subagent_settings (
            singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
            active_children_per_agent integer NOT NULL DEFAULT 4
                CONSTRAINT subagent_settings_active_children_check CHECK (active_children_per_agent BETWEEN 1 AND 16),
            creations_per_run integer NOT NULL DEFAULT 32
                CONSTRAINT subagent_settings_creations_check CHECK (creations_per_run BETWEEN 1 AND 128),
            activation_minutes integer NOT NULL DEFAULT 60
                CONSTRAINT subagent_settings_activation_check CHECK (activation_minutes BETWEEN 5 AND 240),
            retirement_minutes integer NOT NULL DEFAULT 60
                CONSTRAINT subagent_settings_retirement_check CHECK (retirement_minutes BETWEEN 5 AND 1440),
            wait_timeout_minutes integer NOT NULL DEFAULT 60
                CONSTRAINT subagent_settings_wait_timeout_check CHECK (wait_timeout_minutes BETWEEN 1 AND 1440),
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        INSERT INTO subagent_settings (singleton) VALUES (TRUE) ON CONFLICT (singleton) DO NOTHING;

        CREATE TABLE IF NOT EXISTS team_members (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            -- The team's root conversation, and the conversation of the agent that created this member.
            team_conversation_id uuid NOT NULL,
            parent_conversation_id uuid NOT NULL,
            parent_member_id uuid,
            depth smallint NOT NULL DEFAULT 1 CHECK (depth BETWEEN 1 AND 4),
            conversation_id uuid NOT NULL UNIQUE,
            handle text NOT NULL CONSTRAINT team_members_handle_check
                CHECK (handle ~ '^[a-z][a-z0-9-]*[0-9]$' AND char_length(handle) <= {{MaximumHandleCharacters}}),
            title text NOT NULL CHECK (char_length(title) BETWEEN 1 AND 100),
            isolation text NOT NULL DEFAULT 'shared' CHECK (isolation IN ('shared', 'worktree')),
            reasoning_effort text CHECK (reasoning_effort IS NULL OR char_length(reasoning_effort) BETWEEN 1 AND 100),
            creation_tool_id uuid UNIQUE REFERENCES tool_executions (id) ON DELETE CASCADE,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            -- The parent's subagent.retire while something was still pending: retired as soon as nothing is.
            retire_requested_at timestamptz,
            -- Retired: no longer resumable, addressable or listed; its conversation stays as the parent's archived history.
            retired_at timestamptz,
            UNIQUE (id, owner_user_id),
            UNIQUE (team_conversation_id, handle),
            FOREIGN KEY (team_conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (parent_conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (parent_member_id, owner_user_id) REFERENCES team_members (id, owner_user_id) ON DELETE CASCADE,
            CHECK (conversation_id <> parent_conversation_id AND conversation_id <> team_conversation_id),
            CHECK ((depth = 1) = (parent_member_id IS NULL)),
            CHECK (depth > 1 OR parent_conversation_id = team_conversation_id)
        );
        CREATE INDEX IF NOT EXISTS team_members_parent_idx ON team_members (parent_conversation_id, created_at, id);
        CREATE INDEX IF NOT EXISTS team_members_team_idx ON team_members (team_conversation_id);
        CREATE INDEX IF NOT EXISTS team_members_live_idx ON team_members (owner_user_id) WHERE retired_at IS NULL;
        CREATE INDEX IF NOT EXISTS team_members_parent_member_idx ON team_members (parent_member_id) WHERE parent_member_id IS NOT NULL;

        -- One message, written once. Its recipients are its deliveries; a message without deliveries is a board post.
        CREATE TABLE IF NOT EXISTS team_messages (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            team_conversation_id uuid NOT NULL,
            sender_conversation_id uuid NOT NULL,
            reply_to uuid REFERENCES team_messages (id) ON DELETE SET NULL,
            body text NOT NULL CONSTRAINT team_messages_body_check
                CHECK (body = btrim(body) AND char_length(body) BETWEEN 1 AND {{MaximumBodyCharacters}}),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (team_conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (sender_conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS team_messages_team_idx ON team_messages (team_conversation_id, created_at, id);
        CREATE INDEX IF NOT EXISTS team_messages_sender_idx ON team_messages (sender_conversation_id);

        -- One recipient of a message. Its id is the source of the recipient's agent_message wake. The authority run is the
        -- parent-side run whose execution scope decides whether the delivery still stands (a Stop revokes it).
        CREATE TABLE IF NOT EXISTS team_message_deliveries (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            message_id uuid NOT NULL REFERENCES team_messages (id) ON DELETE CASCADE,
            recipient_conversation_id uuid NOT NULL,
            authority_run_id uuid NOT NULL REFERENCES runs (id) ON DELETE CASCADE,
            wake boolean NOT NULL,
            UNIQUE (message_id, recipient_conversation_id),
            FOREIGN KEY (recipient_conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS team_message_deliveries_recipient_idx ON team_message_deliveries (recipient_conversation_id);
        CREATE INDEX IF NOT EXISTS team_message_deliveries_authority_idx ON team_message_deliveries (authority_run_id);

        -- A pending team.wait: the agent's run ended waiting. Any later run of the conversation supersedes it.
        CREATE TABLE IF NOT EXISTS team_waits (
            conversation_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            run_id uuid NOT NULL,
            tool_execution_id uuid NOT NULL UNIQUE REFERENCES tool_executions (id) ON DELETE CASCADE,
            mode text NOT NULL CHECK (mode IN ('any', 'all')),
            timeout_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (run_id, owner_user_id, conversation_id) REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE
        );

        -- Wake kinds for agent messages and wait timeouts. A member's task prompt (up to 16,000 characters) is its first message.
        ALTER TABLE conversation_wakes DROP CONSTRAINT IF EXISTS conversation_wakes_kind_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
            CHECK (kind IN ('exec_job','timer','runtime','subagent','agent_message','team_wait'));
        ALTER TABLE conversation_wakes DROP CONSTRAINT IF EXISTS conversation_wakes_content_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_content_check CHECK (
            content=btrim(content) AND char_length(content) BETWEEN 1
                AND CASE kind WHEN 'subagent' THEN 10000 WHEN 'agent_message' THEN {{MaximumWakeCharacters}} ELSE 2000 END);

        -- Existing children become depth-1 members of their parent's team (one activation each). Finished ones are retired
        -- by the first sweep; in-flight ones continue and retire once they have reported.
        DO $team_migration$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='subagent_tasks'::regclass AND attname='title' AND NOT attisdropped) THEN
                INSERT INTO team_members (id, owner_user_id, team_conversation_id, parent_conversation_id, depth, conversation_id,
                    handle, title, creation_tool_id, created_at)
                SELECT t.id, t.owner_user_id, t.parent_conversation_id, t.parent_conversation_id, 1, t.child_conversation_id,
                    'task-' || row_number() OVER (PARTITION BY t.parent_conversation_id ORDER BY t.created_at, t.id),
                    t.title, t.creation_tool_id, t.created_at
                FROM subagent_tasks t
                ON CONFLICT (id) DO NOTHING;
                -- Children of schema 10 could never be resumed: each retires as soon as it has ended (the first sweep for
                -- a finished one), keeping its transcript.
                UPDATE team_members SET retire_requested_at = clock_timestamp();
                ALTER TABLE subagent_tasks ADD COLUMN member_id uuid;
                UPDATE subagent_tasks SET member_id = id;
                ALTER TABLE subagent_tasks ALTER COLUMN member_id SET NOT NULL;
                ALTER TABLE subagent_tasks DROP CONSTRAINT IF EXISTS subagent_tasks_child_conversation_id_key;
                ALTER TABLE subagent_tasks DROP COLUMN title, DROP COLUMN creation_tool_id;
                ALTER TABLE subagent_tasks ADD CONSTRAINT subagent_tasks_member_fk
                    FOREIGN KEY (member_id, owner_user_id) REFERENCES team_members (id, owner_user_id) ON DELETE CASCADE;
                -- A binding that switched delegation off keeps it off under the new tool names.
                UPDATE channel_bindings SET disabled_tools = ARRAY(
                    SELECT name FROM unnest(disabled_tools) name WHERE name NOT LIKE 'subagent\_%'
                    UNION SELECT unnest(ARRAY['subagent','team']) WHERE 'subagent_create' = ANY(disabled_tools))
                WHERE disabled_tools && ARRAY['subagent_create','subagent_status','subagent_cancel','subagent_wait'];
                DROP TRIGGER IF EXISTS subagent_tasks_delete_conversation ON subagent_tasks;
                DROP FUNCTION IF EXISTS harness_delete_subagent_conversation();
            END IF;
        END $team_migration$;
        -- The activation ended with team.wait: it reports nothing (its parent already has its message).
        ALTER TABLE subagent_tasks ADD COLUMN IF NOT EXISTS ended_waiting boolean NOT NULL DEFAULT FALSE;
        CREATE INDEX IF NOT EXISTS subagent_tasks_member_idx ON subagent_tasks (member_id, created_at, id);
        CREATE INDEX IF NOT EXISTS subagent_tasks_child_conversation_idx ON subagent_tasks (child_conversation_id);

        -- A member's conversation (kept after retirement as the parent's history) does not outlive its member row, which goes
        -- with the parent conversation. After the deleting statement: a statement deleting a parent and its child together
        -- cannot have a BEFORE trigger remove a row it has yet to reach (PostgreSQL 27000).
        CREATE OR REPLACE FUNCTION harness_delete_member_conversation() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            DELETE FROM conversations WHERE id=OLD.conversation_id AND owner_user_id=OLD.owner_user_id;
            RETURN NULL;
        END $body$;
        DROP TRIGGER IF EXISTS team_members_delete_conversation ON team_members;
        CREATE TRIGGER team_members_delete_conversation AFTER DELETE ON team_members
            FOR EACH ROW EXECUTE FUNCTION harness_delete_member_conversation();

        -- Any new run of a conversation means its agent woke: a pending wait (and its future timeout) is superseded, so a
        -- timeout never causes a second wake. A timeout already due stays and is delivered as a notice, never as a wake.
        CREATE OR REPLACE FUNCTION harness_supersede_team_wait() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            DELETE FROM conversation_wakes wake USING team_waits wait
            WHERE wait.conversation_id=NEW.conversation_id AND wait.owner_user_id=NEW.owner_user_id
              AND wake.kind='team_wait' AND wake.source_id=wait.tool_execution_id
              AND wake.delivered_at IS NULL AND wake.steering_run_id IS NULL AND wake.wake_at > clock_timestamp();
            DELETE FROM team_waits WHERE conversation_id=NEW.conversation_id AND owner_user_id=NEW.owner_user_id;
            RETURN NULL;
        END $body$;
        DROP TRIGGER IF EXISTS runs_supersede_team_wait ON runs;
        CREATE TRIGGER runs_supersede_team_wait AFTER INSERT ON runs
            FOR EACH ROW EXECUTE FUNCTION harness_supersede_team_wait();
        """;
}
