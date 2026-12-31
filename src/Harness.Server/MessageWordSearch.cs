/// <summary>
/// The search by words in an owner's own messages, for the web's search box (ConversationMessageSearch) and for
/// memory_search without embeddings (MemoryStore.SearchWordsAsync). PostgreSQL uses an index condition under a row-level
/// policy only when its operator is leakproof, and full text's @@ is not: the serving role would parse the text of
/// every message of the owner again. So harness_find_messages, a definer function, asks the text index and returns only which of the
/// current owner's messages match, never text. It decides nothing about visibility: the caller reads the messages by
/// their IDs under row-level security, with its own conditions.
///
/// A search is words separated by a space, and a message must have them all. A word may have two forms, separated by a tab,
/// of which one is enough, and a form several parts, separated by a line break, which must all occur. A part that ends in *
/// is the beginning of a word. Every part is quoted in the database, so nothing in it is an operator and no text fails; a
/// search over the bounds finds nothing.
/// </summary>
internal static class MessageWordSearch
{
    /// <summary>Messages found per search, the newest. The function returns no more, whatever its caller asks for.</summary>
    internal const int MaximumMessages = 2_000;
    internal const int MaximumWords = RecallWords.MaximumTerms;
    /// <summary>Searches per call: each word of a query and all of them together.</summary>
    internal const int MaximumSearches = MaximumWords + 1;
    internal const int MaximumPartLength = 256;

    internal static string Beginning(string word) => word + "*";

    internal static string Either(string form, string other) => form + "\t" + other;

    internal static string Together(IEnumerable<string> parts) => string.Join('\n', parts);

    internal static string All(IEnumerable<string> words) => string.Join(' ', words);

    // The names in the bodies are resolved here, once (BEGIN ATOMIC), not by whoever calls. The search is turned into a query
    // inside the statement, so its words are not known when the statement is planned: the planner always expects few matches
    // and asks the text index, for a common word too, whose newest matches a plan made for that word would look for in the
    // table. IS TRUE keeps the owner and the conversations filters: leading the plan, by an index of their own, they would
    // have the text of every one of their messages parsed. Compiling the small query of a search took 130 ms: hence jit.
    internal static readonly string SchemaSql = $$"""
        -- In a DO block because Npgsql would end the command at the semicolon inside a body.
        DO $search$ BEGIN
        CREATE OR REPLACE FUNCTION harness_message_query(words text) RETURNS tsquery
            LANGUAGE sql IMMUTABLE PARALLEL SAFE SET search_path = pg_catalog, pg_temp SET jit = off
        BEGIN ATOMIC
            SELECT CASE WHEN count(*) <= {{MaximumWords}} AND bool_and(word.query IS NOT NULL)
                       THEN to_tsquery('simple', string_agg(word.query, ' & ')) END
            FROM string_to_table(words, ' ') asked(forms)
            CROSS JOIN LATERAL (
                SELECT CASE WHEN count(*) <= 2 AND bool_and(form.query IS NOT NULL) THEN '(' || string_agg(form.query, ' | ') || ')' END AS query
                FROM string_to_table(asked.forms, E'\t') given(parts)
                CROSS JOIN LATERAL (
                    SELECT CASE WHEN count(*) <= {{MaximumWords}} AND bool_and(char_length(part.text) BETWEEN 1 AND {{MaximumPartLength}})
                               THEN '(' || string_agg('''' || replace(replace(part.text, '\', '\\'), '''', '''''') || ''''
                                   || CASE WHEN part.beginning THEN ':*' ELSE '' END, ' & ') || ')' END AS query
                    FROM (SELECT right(piece, 1) = '*' AS beginning, CASE WHEN right(piece, 1) = '*' THEN left(piece, -1) ELSE piece END AS text
                          FROM string_to_table(given.parts, E'\n') piece) part) form) word;
        END;

        CREATE OR REPLACE FUNCTION harness_find_messages(searches text[], conversations uuid[], newest integer)
            RETURNS TABLE (search integer, message_id uuid, created_at timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp
        BEGIN ATOMIC
            WITH asked AS MATERIALIZED (
                SELECT given.position::integer AS position, harness_message_query(given.words) AS query
                FROM unnest(searches) WITH ORDINALITY given(words, position)
                WHERE given.position <= {{MaximumSearches}} AND harness_current_owner() IS NOT NULL)
            SELECT asked.position, hit.id, hit.created_at
            FROM asked CROSS JOIN LATERAL (
                SELECT m.id, m.created_at FROM messages m
                WHERE {{ConversationMessageSearch.IndexedVector("m.")}} @@ asked.query
                  AND (m.owner_user_id = harness_current_owner() AND m.conversation_id IN (SELECT unnest(conversations))) IS TRUE
                ORDER BY m.created_at DESC, m.id
                LIMIT greatest(0, least(newest, {{MaximumMessages}}))) hit;
        END;
        REVOKE ALL ON FUNCTION harness_message_query(text), harness_find_messages(text[], uuid[], integer) FROM PUBLIC;
        END $search$;

        """;
}
