/// <summary>
/// Schema 77: message vectors stay as long as their messages. Up to schema 76 those of messages older than 120 days were
/// deleted once Dreaming had read them, so a search by meaning no longer found the message. Each such message waits to be indexed
/// again, under the id it had: models were given that id, and an older forget names the message by it.
/// </summary>
internal static class KeptVectorsSchema
{
    // The index is for memory_get, which finds a waiting message by that id. Most jobs are of new messages and have none.
    internal const string Sql = """
        CREATE INDEX IF NOT EXISTS memory_index_jobs_memory_id_idx ON memory_index_jobs (memory_id) WHERE memory_id IS NOT NULL;
        DO $kept$ BEGIN
            IF to_regclass(format('%I.memory_index_retirements', current_schema())) IS NULL THEN RETURN; END IF;
            -- A job that is there already keeps its state.
            INSERT INTO memory_index_jobs (source_message_id, memory_id)
            SELECT source_message_id, memory_id FROM memory_index_retirements
            ON CONFLICT (source_message_id) DO UPDATE SET memory_id = COALESCE(memory_index_jobs.memory_id, EXCLUDED.memory_id);
            DROP TABLE memory_index_retirements;
        END $kept$;
        """;
}
