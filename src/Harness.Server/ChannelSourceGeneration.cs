using Npgsql;
using NpgsqlTypes;

// Native edit identity is independent of turn_revision, which identifies a
// re-admission/request. Claims additionally bind the durable attempt and turn.
internal sealed record ChannelSourceGeneration(
    Guid OwnerUserId, Guid AccountId, Guid EventId, long Revision,
    int? AttemptCount = null, int? TurnRevision = null)
{
    internal static ChannelSourceGeneration FromReceipt(ChannelInboundReceipt receipt) =>
        new(receipt.OwnerUserId, receipt.AccountId, receipt.Id,
            receipt.SourceMutationRevision, receipt.AttemptCount, receipt.TurnRevision);

    internal async Task<bool> TryLockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        if (Revision < 0 || AttemptCount is < 1 || TurnRevision is < 0
            || (AttemptCount is null) != (TurnRevision is null))
            throw new ArgumentException("Channel source generation proof is invalid.");
        // Mutation and admission use this same owner→source order. Retain the
        // source lock through file IO and DB commitment: a newer edit must not
        // be able to replace its staged identity after the proof was checked.
        await using (var owner = new NpgsqlCommand(
            "SELECT id FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction))
        {
            owner.Parameters.AddWithValue("owner", OwnerUserId);
            if (await owner.ExecuteScalarAsync(token) is null) return false;
        }
        await using var source = new NpgsqlCommand("""
            SELECT id FROM channel_inbound_events
            WHERE id=@id AND owner_user_id=@owner AND account_id=@account
              AND source_mutation_revision=@revision
              AND (@attempt IS NULL OR (status='processing'
                   AND attempt_count=@attempt AND turn_revision=@turn))
            FOR UPDATE;
            """, connection, transaction);
        source.Parameters.AddWithValue("id", EventId);
        source.Parameters.AddWithValue("owner", OwnerUserId);
        source.Parameters.AddWithValue("account", AccountId);
        source.Parameters.AddWithValue("revision", Revision);
        source.Parameters.Add("attempt", NpgsqlDbType.Integer).Value = (object?)AttemptCount ?? DBNull.Value;
        source.Parameters.Add("turn", NpgsqlDbType.Integer).Value = (object?)TurnRevision ?? DBNull.Value;
        return await source.ExecuteScalarAsync(token) is not null;
    }

    internal const string SchemaSql = """
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS source_mutation_revision bigint NOT NULL DEFAULT 0;
        DO $source_column$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='channel_inbound_events'::regclass
                AND attname='source_mutation_revision' AND NOT attisdropped AND atttypid='bigint'::regtype) THEN
                RAISE EXCEPTION 'channel source mutation revision has an incompatible canonical type';
            END IF;
        END
        $source_column$;
        ALTER TABLE channel_inbound_events ALTER COLUMN source_mutation_revision SET NOT NULL;
        ALTER TABLE channel_inbound_events ALTER COLUMN source_mutation_revision SET DEFAULT 0;
        DO $source_revision$
        DECLARE actual record; canonical record;
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_inbound_events'::regclass
                AND conname='__harness_source_revision_canonical') THEN
                RAISE EXCEPTION 'reserved channel source revision migration constraint already exists';
            END IF;
            ALTER TABLE channel_inbound_events ADD CONSTRAINT __harness_source_revision_canonical
                CHECK (source_mutation_revision >= 0) NOT VALID;
            SELECT oid,contype,conkey,conbin,convalidated INTO actual FROM pg_constraint
                WHERE conrelid='channel_inbound_events'::regclass
                    AND conname='channel_inbound_events_source_mutation_revision_check';
            SELECT contype,conkey,conbin INTO STRICT canonical FROM pg_constraint
                WHERE conrelid='channel_inbound_events'::regclass
                    AND conname='__harness_source_revision_canonical';
            IF actual.oid IS NOT NULL AND actual.contype=canonical.contype
                AND actual.conkey=canonical.conkey AND actual.conbin=canonical.conbin THEN
                ALTER TABLE channel_inbound_events DROP CONSTRAINT __harness_source_revision_canonical;
                IF NOT actual.convalidated THEN
                    ALTER TABLE channel_inbound_events
                        VALIDATE CONSTRAINT channel_inbound_events_source_mutation_revision_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE channel_inbound_events
                        DROP CONSTRAINT channel_inbound_events_source_mutation_revision_check;
                END IF;
                ALTER TABLE channel_inbound_events RENAME CONSTRAINT __harness_source_revision_canonical
                    TO channel_inbound_events_source_mutation_revision_check;
                ALTER TABLE channel_inbound_events
                    VALIDATE CONSTRAINT channel_inbound_events_source_mutation_revision_check;
            END IF;
        END
        $source_revision$;
        CREATE OR REPLACE FUNCTION harness_advance_channel_source_revision()
        RETURNS trigger LANGUAGE plpgsql AS $source_revision$
        BEGIN
            IF NEW.source_mutation_revision IS DISTINCT FROM OLD.source_mutation_revision THEN
                RAISE EXCEPTION 'channel source mutation revision is owned by its semantic payload'
                    USING ERRCODE='23514';
            END IF;
            IF ROW(NEW.content,NEW.native_attachments) IS DISTINCT FROM ROW(OLD.content,OLD.native_attachments) THEN
                IF OLD.source_mutation_revision=9223372036854775807 THEN
                    RAISE EXCEPTION 'channel source mutation revision capacity was exhausted'
                        USING ERRCODE='22003';
                END IF;
                NEW.source_mutation_revision := OLD.source_mutation_revision+1;
            END IF;
            RETURN NEW;
        END
        $source_revision$;
        DROP TRIGGER IF EXISTS channel_inbound_source_revision ON channel_inbound_events;
        CREATE TRIGGER channel_inbound_source_revision
            BEFORE UPDATE OF content,native_attachments,source_mutation_revision ON channel_inbound_events
            FOR EACH ROW EXECUTE FUNCTION harness_advance_channel_source_revision();
        """;
}
