/// <summary>
/// Schema 11: subagent teams (docs/execution.md#subagents). A team is a root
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
    // A message to named agents: as much as one tool call can carry (HarnessProviderLimits.MaxToolArgumentsBytes), with the
    // call's other arguments and some escaping. A board post is read by everyone, many at a time, and stays short.
    internal const int MaximumMessageCharacters = 60_000;
    internal const int MaximumPostCharacters = 4_000;
    internal const int MaximumBodyCharacters = MaximumMessageCharacters;
    internal const int MaximumWakeCharacters = MaximumBodyCharacters + 1_000;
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
        -- parent-side run whose execution scope decides whether the delivery still stands (a rewind revokes it).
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

        ALTER TABLE team_messages DROP CONSTRAINT IF EXISTS team_messages_body_check;
        ALTER TABLE team_messages ADD CONSTRAINT team_messages_body_check
            CHECK (body = btrim(body) AND char_length(body) BETWEEN 1 AND {{MaximumBodyCharacters}});

        -- A long event that its turn had no room for, and one that is delivered in parts (LongWakes): the turn it was last
        -- queued for, where the parts delivered so far end (UTF-16 units of content), and the run that took the last one.
        ALTER TABLE conversation_wakes ADD COLUMN IF NOT EXISTS offered_run_id uuid;
        ALTER TABLE conversation_wakes ADD COLUMN IF NOT EXISTS part_ends integer[];
        ALTER TABLE conversation_wakes ADD COLUMN IF NOT EXISTS part_run_id uuid;
        CREATE INDEX IF NOT EXISTS conversation_wakes_part_run_idx ON conversation_wakes (part_run_id) WHERE part_run_id IS NOT NULL;

        -- Every wake kind, also those of later steps: each upgrade runs this step again over the wakes there are. A member's task prompt (up to 16,000 characters) is its first message.
        ALTER TABLE conversation_wakes DROP CONSTRAINT IF EXISTS conversation_wakes_kind_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
            CHECK (kind IN ({{ConversationWakeStore.KindsSql}}));
        ALTER TABLE conversation_wakes DROP CONSTRAINT IF EXISTS conversation_wakes_content_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_content_check CHECK (
            -- A report keeps its last bytes as the subagent wrote them.
            (kind='subagent' OR content=btrim(content)) AND char_length(content) BETWEEN 1
                AND CASE kind WHEN 'subagent' THEN {{ConversationWakeStore.MaximumSubagentContentCharacters}}
                    WHEN 'agent_message' THEN {{MaximumWakeCharacters}}
                    WHEN 'exec_job' THEN {{MovedCommandNotice.MaximumContentCharacters}}
                    WHEN 'goal' THEN {{ConversationGoals.MaximumNoticeCharacters}} ELSE 2000 END);
        ALTER TABLE subagent_tasks DROP CONSTRAINT IF EXISTS subagent_tasks_summary_check;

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

    /// <summary>
    /// Schema 13: siblings, the board, budgets and nesting.
    /// Messages get a kind (a member's task, a direct message, a board post) and
    /// board posts a number per team, assigned under the team lock so numbers are committed in order and each agent's
    /// read position (team_board_reads) is exact. A member records at creation whether it may delegate (its catalogue,
    /// fixed for its life). A wait can be implicit (no tool call: a member's run ended while its own children were still
    /// out) and records whether it waits on children, which keeps the member outstanding for its own parent.
    /// harness_activation_live follows an activation's authority up to the team's root, so a failed or cancelled
    /// ancestor run, or a rewind of the root, revokes the whole subtree. Applied after the schema-11 step.
    /// </summary>
    // A successful parent can still authorize its children. Cancellation, a different scope
    // epoch, or a replaced voice binding revokes all of the work below it. Schema 73 (stops): not a person's Stop of a run above,
    // nor a message that interrupted it (ConversationStop.SchemaSql).
    internal static string ActivationAuthoritySql(bool voiceDevices, bool stops = false)
    {
        var ended = stops
            ? """
                authority.status = 'failed' OR (authority.status = 'cancelled' AND NOT authority.team_goes_on)
                    OR authority.autonomous_epoch < COALESCE(scope.team_epoch, scope.autonomous_epoch)
                """
            : "authority.status IN ('failed','cancelled') OR authority.autonomous_epoch <> scope.autonomous_epoch";
        return $$"""
        CREATE OR REPLACE FUNCTION harness_activation_live(p_run uuid) RETURNS boolean LANGUAGE sql STABLE AS $body$
            WITH RECURSIVE chain(run_id, depth) AS (
                SELECT p_run, 0
                UNION ALL
                SELECT task.parent_run_id, chain.depth + 1 FROM chain JOIN subagent_tasks task ON task.id = chain.run_id
                WHERE chain.depth < 8)
            SELECT NOT EXISTS (
                SELECT 1 FROM chain JOIN subagent_tasks task ON task.id = chain.run_id
                JOIN runs authority ON authority.id = task.parent_run_id
                JOIN execution_scopes scope ON scope.id = task.parent_execution_scope_id
                WHERE {{ended}}
                {{(voiceDevices ? $"OR NOT {EsphomeVoiceLineage.RunCurrentSql("authority")}" : "")}})
        $body$;
        """;
    }

    /// <summary>
    /// Schema 64: a member's run that ends while a command of its own runs in the background after a move
    /// (<see cref="ForegroundCommands"/>) waits for its result, as for its children's reports. Schema 68: also for one that its
    /// run yielded to and that has not started yet.
    /// </summary>
    internal static readonly string MovedCommandWaitSql = MemberWaitsSql(movedCommands: true);

    // A member's run that ends while its own children are still out (or their reports still undelivered) does not
    // report yet: it waits (implicitly, for all of them) and reports from the activation their reports start, so its
    // parent never gets a premature report. The same for a command that its run waited for until it moved to the
    // background, while the notice of its end can still wake the member (ConversationWakeStore.UnsuppressedWakeSql).
    internal static string MemberWaitsSql(bool movedCommands) => $$"""
        CREATE OR REPLACE FUNCTION harness_member_waits_for_children() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            IF EXISTS (SELECT 1 FROM subagent_tasks ended WHERE ended.id = NEW.id AND NOT ended.ended_waiting)
                AND (EXISTS (SELECT 1 FROM team_members child WHERE child.parent_conversation_id = NEW.conversation_id
                        AND child.owner_user_id = NEW.owner_user_id AND child.retired_at IS NULL AND {{SubagentStore.OutstandingSql("child")}})
                    OR EXISTS (SELECT 1 FROM conversation_wakes report WHERE report.conversation_id = NEW.conversation_id
                        AND report.owner_user_id = NEW.owner_user_id AND report.kind = 'subagent' AND report.delivered_at IS NULL){{(movedCommands ? """

                    OR EXISTS (SELECT 1 FROM exec_jobs command JOIN runs origin ON origin.id = command.originating_run_id
                        JOIN execution_scopes scope ON scope.id = origin.execution_scope_id
                        WHERE command.conversation_id = NEW.conversation_id AND command.owner_user_id = NEW.owner_user_id AND command.moved
                          AND (command.status IN ('queued','running') OR EXISTS (SELECT 1 FROM conversation_wakes notice
                              WHERE notice.kind = 'exec_job' AND notice.source_id = command.id AND notice.delivered_at IS NULL))
                          AND origin.autonomous_epoch = scope.autonomous_epoch AND harness_activation_live(origin.id))
        """ : "")}}) THEN
                UPDATE subagent_tasks SET ended_waiting = TRUE WHERE id = NEW.id;
                INSERT INTO team_waits (conversation_id, owner_user_id, run_id, tool_execution_id, mode, timeout_at, on_children)
                VALUES (NEW.conversation_id, NEW.owner_user_id, NEW.id, NULL, 'all', NULL, TRUE)
                ON CONFLICT (conversation_id) DO NOTHING;
            END IF;
            RETURN NULL;
        END $body$;
        """;

    internal static readonly string NestingSql = $$"""
        ALTER TABLE subagent_settings
            ADD COLUMN IF NOT EXISTS max_depth integer NOT NULL DEFAULT 1
                CONSTRAINT subagent_settings_max_depth_check CHECK (max_depth BETWEEN 1 AND 4),
            ADD COLUMN IF NOT EXISTS active_members_per_team integer NOT NULL DEFAULT 8
                CONSTRAINT subagent_settings_team_active_check CHECK (active_members_per_team BETWEEN 1 AND 64),
            ADD COLUMN IF NOT EXISTS messages_per_turn integer NOT NULL DEFAULT 200
                CONSTRAINT subagent_settings_turn_messages_check CHECK (messages_per_turn BETWEEN 10 AND 2000),
            ADD COLUMN IF NOT EXISTS messages_per_activation integer NOT NULL DEFAULT 20
                CONSTRAINT subagent_settings_activation_messages_check CHECK (messages_per_activation BETWEEN 1 AND 200),
            ADD COLUMN IF NOT EXISTS team_token_budget bigint NOT NULL DEFAULT 0
                CONSTRAINT subagent_settings_token_budget_check
                CHECK (team_token_budget = 0 OR team_token_budget BETWEEN 50000 AND 50000000);

        -- Whether the member may create members of its own (depth below the limit when it was created): its tool catalogue.
        ALTER TABLE team_members ADD COLUMN IF NOT EXISTS delegates boolean NOT NULL DEFAULT FALSE;

        DO $team_message_kinds$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='team_messages'::regclass AND attname='kind' AND NOT attisdropped) THEN
                ALTER TABLE team_messages ADD COLUMN kind text NOT NULL DEFAULT 'message'
                    CONSTRAINT team_messages_kind_check CHECK (kind IN ('task','message','post')),
                    ADD COLUMN number integer;
                -- Schema 11 wrote a member's task as its first message.
                UPDATE team_messages SET kind='task' WHERE id IN (
                    SELECT DISTINCT ON (d.recipient_conversation_id) m.id FROM team_message_deliveries d
                    JOIN team_messages m ON m.id=d.message_id
                    JOIN team_members member ON member.conversation_id=d.recipient_conversation_id
                        AND member.parent_conversation_id=m.sender_conversation_id
                    ORDER BY d.recipient_conversation_id, m.created_at, m.id);
                ALTER TABLE team_messages ADD CONSTRAINT team_messages_number_check
                    CHECK ((kind = 'post') = (number IS NOT NULL) AND (number IS NULL OR number > 0));
            END IF;
        END $team_message_kinds$;
        CREATE UNIQUE INDEX IF NOT EXISTS team_messages_post_idx ON team_messages (team_conversation_id, number) WHERE number IS NOT NULL;
        CREATE INDEX IF NOT EXISTS team_messages_reply_idx ON team_messages (reply_to) WHERE reply_to IS NOT NULL;

        -- Each agent's highest board post already digested in its status or read with team board.
        CREATE TABLE IF NOT EXISTS team_board_reads (
            conversation_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            read_through integer NOT NULL CHECK (read_through >= 0),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );

        -- An implicit wait has no tool call; on_children: the agent waits for its own children's reports.
        ALTER TABLE team_waits ALTER COLUMN tool_execution_id DROP NOT NULL;
        ALTER TABLE team_waits ADD COLUMN IF NOT EXISTS on_children boolean NOT NULL DEFAULT FALSE;

        {{ActivationAuthoritySql(voiceDevices: false)}}

        -- When the current turn of a team's root conversation began: its latest run that Harness did not start itself (a wake
        -- batch or a scheduled job's result notice continues the turn, budgets included). Schema 15: newest first with a
        -- limit (the runs index walks back from the newest run and stops at the first turn) instead of max() over every run
        -- of the conversation; the same value (runs.created_at is NOT NULL).
        CREATE OR REPLACE FUNCTION harness_team_turn_start(p_team uuid) RETURNS timestamptz LANGUAGE sql STABLE AS $body$
            SELECT COALESCE((SELECT turn.created_at FROM runs turn
                WHERE turn.conversation_id = p_team AND NOT {{RunResponse.WakeSql("turn")}}
                ORDER BY turn.created_at DESC LIMIT 1), '-infinity'::timestamptz)
        $body$;

        -- Provider tokens (input plus output) of the team's member runs since its root's turn began.
        CREATE OR REPLACE FUNCTION harness_team_turn_tokens(p_team uuid) RETURNS bigint LANGUAGE sql STABLE AS $body$
            SELECT COALESCE(sum(COALESCE(usage_run.prompt_tokens, 0) + COALESCE(usage_run.completion_tokens, 0)), 0)::bigint
            FROM team_members usage_member JOIN subagent_tasks usage_task ON usage_task.member_id = usage_member.id
            JOIN runs usage_run ON usage_run.id = usage_task.id
            WHERE usage_member.team_conversation_id = p_team AND usage_run.created_at >= harness_team_turn_start(p_team)
        $body$;

        {{MemberWaitsSql(movedCommands: false)}}
        DROP TRIGGER IF EXISTS runs_member_waits_for_children ON runs;
        CREATE TRIGGER runs_member_waits_for_children AFTER UPDATE OF status ON runs
            FOR EACH ROW WHEN (NEW.status = 'succeeded' AND OLD.status IS DISTINCT FROM 'succeeded')
            EXECUTE FUNCTION harness_member_waits_for_children();
        """;

    /// <summary>
    /// Schema 15: a member's background job notifies the member, which it wakes,
    /// instead of being moved to its parent once the member's run had ended. Notices schema 14 moved to a parent
    /// and that are still undelivered and unreserved go back to a live member (under its own execution scope); a retired
    /// member's are deleted (it never runs again; its parent had its report). team_members.retire_deferred_at marks an
    /// inactivity retirement waiting for cancelled jobs. The release's function changes (the wake
    /// predicates, harness_team_turn_start, harness_owners_with_subagent_work) are rewritten by the steps that define them.
    /// Applied after the schema-14 step; idempotent.
    /// </summary>
    internal const string MemberJobNoticesSql = """
        -- An inactivity retirement waiting for the member's cancelled jobs to settle (the parent's own retire request is
        -- retire_requested_at, which stands); a new activation of the member clears it.
        ALTER TABLE team_members ADD COLUMN IF NOT EXISTS retire_deferred_at timestamptz;
        WITH routed AS (
            SELECT wake.id, job.conversation_id, origin.execution_scope_id, origin.channel_origin_event_id,
                member.retired_at IS NOT NULL AS retired
            FROM conversation_wakes wake
            JOIN exec_jobs job ON job.id = wake.source_id AND job.owner_user_id = wake.owner_user_id
            JOIN runs origin ON origin.id = job.originating_run_id AND origin.owner_user_id = job.owner_user_id
                AND origin.conversation_id = job.conversation_id
            JOIN team_members member ON member.conversation_id = job.conversation_id AND member.owner_user_id = job.owner_user_id
            WHERE wake.kind = 'exec_job' AND wake.delivered_at IS NULL AND wake.steering_run_id IS NULL
              AND wake.conversation_id <> job.conversation_id),
        moved AS (
            UPDATE conversation_wakes wake SET conversation_id = routed.conversation_id, execution_scope_id = routed.execution_scope_id,
                channel_origin_event_id = routed.channel_origin_event_id
            FROM routed WHERE wake.id = routed.id AND NOT routed.retired)
        DELETE FROM conversation_wakes wake USING routed WHERE wake.id = routed.id AND routed.retired;
        """;

    /// <summary>
    /// Schema 47 (tool-tuning group 7): a wait may name the members it waits for (team_waits.members, their team_members
    /// ids; null: every child). ConversationWakeStore.AutonomousWakeSql holds reports while a named member is outstanding.
    /// Applied after the schema-46 step; idempotent.
    /// </summary>
    internal const string WaitMembersSql = """
        ALTER TABLE team_waits ADD COLUMN IF NOT EXISTS members uuid[];
        """;
}
