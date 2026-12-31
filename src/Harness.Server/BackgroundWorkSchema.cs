/// <summary>
/// Schema 70: what the background workers ask the database, at the cost of what waits instead of the cost of all that was;
/// and the shrinking of tables that kept the space of rows long gone.
/// </summary>
internal static class BackgroundWorkSchema
{
    // The reactions still to clear are a handful at most, among every event that ever came in; so are the scheduled runs whose
    // delivery is undecided, among every run. The voice messages a run answers are looked for by themselves
    // (ChannelVoiceOutboxStore.ProjectTerminalRunsAsync): in most instances nearly every event is text. The memory changes that
    // failed are asked for by every read of what waits for a person (AttentionPages), among all that were ever proposed.
    internal const string Sql = """
        CREATE INDEX IF NOT EXISTS channel_inbound_events_reaction_cleanup_idx
            ON channel_inbound_events (owner_user_id) WHERE activity_reaction_cleanup_required;
        CREATE INDEX IF NOT EXISTS channel_inbound_events_voice_admitted_idx
            ON channel_inbound_events (owner_user_id, id) WHERE status='admitted' AND kind='message' AND channel_mode='voice';
        CREATE INDEX IF NOT EXISTS cron_job_runs_undecided_idx ON cron_job_runs (cron_job_id) WHERE delivery IS NULL;
        CREATE INDEX IF NOT EXISTS memory_write_candidates_failed_idx
            ON memory_write_candidates (owner_user_id, agent_id) WHERE status='failed';
        """;

    /// <summary>
    /// Rewrites the tables that hold eight times more pages than rows. A row never needs more than one page, so nothing but
    /// space left by updates and deletes looks like that; ordinary vacuum keeps such space in the table, and every scan reads
    /// it. A migration is the moment for it: it needs the table to itself, and nobody is served yet. It reads, and at most
    /// writes again, 512 MB of one table (its large values included) and 1 GB in all, and waits at most three seconds for a
    /// lock. The migration does not depend on it: a table that cannot be rewritten now (in use, a deadlock with a server that
    /// still runs, no space left) keeps its space with a warning and is looked at again by the next migration.
    /// </summary>
    internal const string ShrinkSql = """
        DO $shrink$
        DECLARE
            bloated record;
            remaining bigint := 1073741824;
            waited text := current_setting('lock_timeout');
        BEGIN
            PERFORM set_config('lock_timeout', '3s', TRUE);
            FOR bloated IN
                SELECT entry.oid::regclass::text AS name, key.relname AS identity, pg_table_size(entry.oid) AS bytes
                FROM pg_class entry
                JOIN pg_index identity ON identity.indrelid=entry.oid AND identity.indisprimary
                JOIN pg_class key ON key.oid=identity.indexrelid
                WHERE entry.relnamespace=current_schema()::regnamespace AND entry.relkind='r' AND entry.reltuples>=0
                  AND pg_relation_size(entry.oid) >= 524288 AND pg_table_size(entry.oid) <= 536870912
                  AND pg_relation_size(entry.oid)/current_setting('block_size')::bigint > 8*entry.reltuples
                ORDER BY 3 DESC
            LOOP
                CONTINUE WHEN bloated.bytes>remaining;
                remaining := remaining-bloated.bytes;
                BEGIN
                    EXECUTE format('CLUSTER %s USING %I', bloated.name, bloated.identity);
                    EXECUTE format('ALTER TABLE %s SET WITHOUT CLUSTER', bloated.name);
                EXCEPTION WHEN OTHERS THEN
                    RAISE WARNING 'Table % keeps its unused space for now: %', bloated.name, SQLERRM;
                END;
            END LOOP;
            PERFORM set_config('lock_timeout', waited, TRUE);
        END $shrink$;
        """;
}
