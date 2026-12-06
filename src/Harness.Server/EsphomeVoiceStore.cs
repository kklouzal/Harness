using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Harness.Storage;
using Npgsql;
using NpgsqlTypes;

internal sealed record EsphomeVoiceRegistration(
    Guid Id, Guid OwnerUserId, string Name, string Host, int Port, Guid AgentId, Guid ConversationId,
    bool Enabled, string[] DisabledTools, bool ActiveMemory, string ActiveMemorySummarize,
    string[] StopPhrases, byte[] EncryptionKey, Guid Revision, bool ContinuousListening = false, bool RequireAgentName = false,
    int EndSilenceMs = EsphomeVoiceStore.DefaultEndSilenceMs);

internal sealed record EsphomeVoiceInput(
    string Name, string Host, int Port, Guid AgentId, Guid ConversationId, bool Enabled,
    string[] DisabledTools, bool ActiveMemory, string ActiveMemorySummarize, string[] StopPhrases,
    bool? ContinuousListening = null, bool? RequireAgentName = null, int? EndSilenceMs = null);

internal sealed class EsphomeVoiceSaveException(int statusCode, string message) : Exception(message)
{
    internal int StatusCode { get; } = statusCode;
}

internal sealed class EsphomeVoicePresence
{
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    private sealed record Entry(Guid Revision, string Status, string? LastError);

    internal (string Status, string? LastError) Read(Guid id, Guid revision) =>
        _entries.TryGetValue(id, out var entry) && entry.Revision == revision
            ? (entry.Status, entry.LastError) : ("offline", null);

    internal void Set(Guid id, Guid revision, string status, string? lastError = null) =>
        _entries[id] = new(revision, status, lastError);

    internal void Remove(Guid id) => _entries.TryRemove(id, out _);

    // Run after reconciliation retires old sessions. A disabled account or a conversation cascade
    // may remove a registration without going through the Devices endpoint.
    internal void PruneExcept(IReadOnlySet<Guid> registered)
    {
        foreach (var entry in _entries)
            if (!registered.Contains(entry.Key))
                _entries.TryRemove(entry);
    }
}

internal sealed class EsphomeVoiceStore(IConfiguration configuration, CredentialProtector credentials, EsphomeVoiceChangeSignal? changes = null)
{
    internal const int StandardPort = 6053;
    internal const int MaximumDevices = 8;
    internal const int DefaultEndSilenceMs = 2000;
    private const int MinimumEndSilenceMs = 500;
    private const int MaximumEndSilenceMs = 5000;
    private const int EndSilenceStepMs = 100;
    private const int KeyLength = 32;
    internal const string AllowedNetworksSetting = "VoiceDevices:AllowedNetworks";
    private const string Columns =
        "id, owner_user_id, name, host, port, agent_id, conversation_id, enabled, disabled_tools, active_memory, " +
        "active_memory_summarize, stop_phrases, encryption_key, revision, continuous_listening, require_agent_name, end_silence_ms";

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS esphome_voice_devices (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            name text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 80),
            host text NOT NULL CHECK (char_length(host) BETWEEN 7 AND 15),
            port integer NOT NULL CHECK (port = 6053),
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            enabled boolean NOT NULL,
            disabled_tools text[] NOT NULL CHECK (cardinality(disabled_tools) <= 128),
            active_memory boolean NOT NULL,
            active_memory_summarize text NOT NULL CHECK (active_memory_summarize IN ('agent', 'on', 'off')),
            stop_phrases text[] NOT NULL CHECK (cardinality(stop_phrases) BETWEEN 1 AND 16),
            encryption_key bytea NOT NULL,
            revision uuid NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id, agent_id)
                REFERENCES conversations (id, owner_user_id, agent_id) ON DELETE CASCADE,
            CONSTRAINT esphome_voice_devices_conversation_key UNIQUE (conversation_id)
        );
        CREATE INDEX IF NOT EXISTS esphome_voice_devices_owner_idx
            ON esphome_voice_devices (owner_user_id, created_at, id);
        CREATE UNIQUE INDEX IF NOT EXISTS esphome_voice_devices_active_endpoint_idx
            ON esphome_voice_devices (host, port) WHERE enabled;

        ALTER TABLE runs ADD COLUMN IF NOT EXISTS esphome_voice_device_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS esphome_voice_revision uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS esphome_voice_active_memory boolean;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS esphome_voice_active_memory_summarize text;
        CREATE INDEX IF NOT EXISTS runs_esphome_voice_origin_idx
            ON runs (owner_user_id, esphome_voice_device_id, esphome_voice_revision)
            WHERE esphome_voice_device_id IS NOT NULL;
        """;

    internal const string ListeningModeSql = """
        ALTER TABLE esphome_voice_devices
            ADD COLUMN IF NOT EXISTS continuous_listening boolean NOT NULL DEFAULT false,
            ADD COLUMN IF NOT EXISTS require_agent_name boolean NOT NULL DEFAULT false;
        DO $voice_listening$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='esphome_voice_devices'::regclass
                AND conname='esphome_voice_devices_require_agent_name_check') THEN
                ALTER TABLE esphome_voice_devices ADD CONSTRAINT esphome_voice_devices_require_agent_name_check
                    CHECK (NOT require_agent_name OR continuous_listening);
            END IF;
        END $voice_listening$;
        """;

    internal static readonly string EndSilenceSql = $$"""
        ALTER TABLE esphome_voice_devices ADD COLUMN IF NOT EXISTS end_silence_ms integer NOT NULL DEFAULT {{DefaultEndSilenceMs}};
        DO $voice_silence$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='esphome_voice_devices'::regclass
                AND conname='esphome_voice_devices_end_silence_ms_check') THEN
                ALTER TABLE esphome_voice_devices ADD CONSTRAINT esphome_voice_devices_end_silence_ms_check
                    CHECK (end_silence_ms BETWEEN {{MinimumEndSilenceMs}} AND {{MaximumEndSilenceMs}}
                        AND end_silence_ms % {{EndSilenceStepMs}} = 0);
            END IF;
        END $voice_silence$;
        """;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    private static readonly IPNetwork[] PrivateNetworks =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16")];

    internal bool IsAddressAllowed(string host, int port)
    {
        if (port != StandardPort || ParsePrivateAddress(host) is not { } address) return false;

        var settings = configuration.GetSection(AllowedNetworksSetting);
        var entries = (settings.Value ?? "").Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Concat(settings.GetChildren().Select(child => child.Value?.Trim() ?? ""));
        if (!entries.Any(entry => IPNetwork.TryParse(entry, out var network) &&
            network.BaseAddress.AddressFamily == AddressFamily.InterNetwork &&
            PrivateNetworks.Any(range => network.PrefixLength >= range.PrefixLength && range.Contains(network.BaseAddress)) &&
            network.Contains(address)))
            return false;

        // Same deployment boundary as remote storage: an owner-supplied address is neither a cluster
        // service nor the server itself. Use the operator's existing addresses rather than a second topology list.
        var denied = RemoteStorageAddressPolicy.ParseNetworks(configuration["ProjectStorage:DeniedNetworks"],
            "ProjectStorage:DeniedNetworks");
        var nodes = RemoteStorageAddressPolicy.ParseAddresses(configuration["ProjectStorage:NodeAddresses"],
            "ProjectStorage:NodeAddresses");
        try
        {
            return RemoteStorageAddressPolicy.Refusal(address, denied, nodes) is null &&
                !RemoteStorageAddressPolicy.LocalAddresses().Contains(address);
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    internal static IPAddress? ParsePrivateAddress(string host) =>
        host.Length is >= 7 and <= 15 && IPAddress.TryParse(host, out var address) &&
        address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == host &&
        PrivateNetworks.Any(network => network.Contains(address)) ? address : null;

    internal static string AssociatedData(Guid owner, Guid id) => $"esphome-voice:{owner:D}:{id:D}";

    internal byte[] DecryptKey(EsphomeVoiceRegistration device) =>
        credentials.Unprotect(device.EncryptionKey, AssociatedData(device.OwnerUserId, device.Id), KeyLength);

    internal async Task<IReadOnlyList<EsphomeVoiceRegistration>> ListAsync(Guid owner, CancellationToken token) =>
        await ReadAsync(owner, enabledOnly: false, token);

    internal async Task<IReadOnlyList<EsphomeVoiceRegistration>> ReadEnabledAsync(Guid owner, CancellationToken token) =>
        await ReadAsync(owner, enabledOnly: true, token);

    private async Task<IReadOnlyList<EsphomeVoiceRegistration>> ReadAsync(Guid owner, bool enabledOnly, CancellationToken token)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM esphome_voice_devices
            WHERE owner_user_id=@owner AND (NOT @enabled_only OR enabled)
              AND EXISTS (SELECT 1 FROM users WHERE id=@owner AND state='active')
            ORDER BY created_at, id
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("enabled_only", enabledOnly);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<EsphomeVoiceRegistration>();
        while (await reader.ReadAsync(token)) rows.Add(ReadRegistration(reader));
        return rows;
    }

    internal async Task<EsphomeVoiceRegistration?> SaveAsync(Guid owner, Guid id, EsphomeVoiceInput input,
        byte[]? plaintextKey, bool create, Guid? expectedRevision, CancellationToken token)
    {
        if (input.EndSilenceMs is { } requestedSilence &&
            (requestedSilence is < MinimumEndSilenceMs or > MaximumEndSilenceMs || requestedSilence % EndSilenceStepMs != 0))
            throw new EsphomeVoiceSaveException(400,
                $"Set the pause between {MinimumEndSilenceMs} and {MaximumEndSilenceMs} milliseconds in {EndSilenceStepMs}-millisecond increments.");
        await using var scope = await OwnerDb.BeginAsync(_connectionString, owner, token);
        if (!await LockActiveOwnerAsync(scope, owner, token)) return null;
        var continuous = input.ContinuousListening ?? false;
        var requireName = input.RequireAgentName ?? false;
        var endSilence = input.EndSilenceMs ?? DefaultEndSilenceMs;

        // The owner row serializes the capacity check, edits and removal. A separate global unique index owns the
        // enabled endpoint across owners and reports only that the address is in use.
        if (create)
        {
            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM esphome_voice_devices WHERE owner_user_id=@owner", scope.Connection, scope.Transaction);
            count.Parameters.AddWithValue("owner", owner);
            if ((long)(await count.ExecuteScalarAsync(token))! >= MaximumDevices)
                throw new EsphomeVoiceSaveException(409, $"An account can register at most {MaximumDevices} voice devices.");
        }
        else
        {
            await using var existing = new NpgsqlCommand(
                "SELECT revision, continuous_listening, require_agent_name, end_silence_ms FROM esphome_voice_devices WHERE id=@id AND owner_user_id=@owner",
                scope.Connection, scope.Transaction);
            existing.Parameters.AddWithValue("id", id);
            existing.Parameters.AddWithValue("owner", owner);
            await using var reader = await existing.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            if (reader.GetGuid(0) != expectedRevision)
                throw new EsphomeVoiceSaveException(409, "The voice device changed. Reload the registration before editing it.");
            continuous = input.ContinuousListening ?? reader.GetBoolean(1);
            requireName = input.RequireAgentName ?? (continuous && reader.GetBoolean(2));
            endSilence = input.EndSilenceMs ?? reader.GetInt32(3);
        }
        if (requireName && !continuous)
            throw new EsphomeVoiceSaveException(400, "Requiring the agent's name is available only with continuous listening.");

        if ((create || input.Enabled) && !IsAddressAllowed(input.Host, input.Port))
            throw new EsphomeVoiceSaveException(400, "Use an IPv4 address in the operator's allowed voice device networks, on port 6053.");

        await using (var target = new NpgsqlCommand("""
            SELECT NOT EXISTS (
                SELECT 1 FROM channel_bindings b WHERE b.owner_user_id=c.owner_user_id AND b.conversation_id=c.id
                UNION ALL SELECT 1 FROM channel_binding_subconversations s WHERE s.owner_user_id=c.owner_user_id AND s.conversation_id=c.id
                UNION ALL SELECT 1 FROM team_members m WHERE m.owner_user_id=c.owner_user_id AND m.conversation_id=c.id
                UNION ALL SELECT 1 FROM subagent_tasks t WHERE t.owner_user_id=c.owner_user_id AND t.child_conversation_id=c.id
            )
            FROM conversations c
            WHERE c.id=@conversation AND c.agent_id=@agent AND c.owner_user_id=@owner
            FOR KEY SHARE OF c
            """, scope.Connection, scope.Transaction))
        {
            target.Parameters.AddWithValue("conversation", input.ConversationId);
            target.Parameters.AddWithValue("agent", input.AgentId);
            target.Parameters.AddWithValue("owner", owner);
            if (await target.ExecuteScalarAsync(token) is not true)
                throw new EsphomeVoiceSaveException(400, "Choose an owned private conversation for this agent that has no external binding.");
        }

        var ciphertext = plaintextKey is null ? null : credentials.Protect(plaintextKey, AssociatedData(owner, id));
        await using var command = new NpgsqlCommand(create ? $"""
            INSERT INTO esphome_voice_devices
                (id, owner_user_id, name, host, port, agent_id, conversation_id, enabled, disabled_tools,
                 active_memory, active_memory_summarize, stop_phrases, encryption_key, revision, continuous_listening, require_agent_name, end_silence_ms)
            VALUES (@id,@owner,@name,@host,@port,@agent,@conversation,@enabled,@tools,@memory,@summarize,@stop,@key,@revision,@continuous,@require_name,@end_silence)
            RETURNING {Columns}
            """ : $"""
            UPDATE esphome_voice_devices SET name=@name, host=@host, port=@port, agent_id=@agent,
                conversation_id=@conversation, enabled=@enabled, disabled_tools=@tools, active_memory=@memory,
                active_memory_summarize=@summarize, stop_phrases=@stop, encryption_key=COALESCE(@key,encryption_key),
                continuous_listening=@continuous, require_agent_name=@require_name, end_silence_ms=@end_silence,
                revision=@revision, updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND id=@id
            RETURNING {Columns}
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("name", input.Name);
        command.Parameters.AddWithValue("host", input.Host);
        command.Parameters.AddWithValue("port", input.Port);
        command.Parameters.AddWithValue("agent", input.AgentId);
        command.Parameters.AddWithValue("conversation", input.ConversationId);
        command.Parameters.AddWithValue("enabled", input.Enabled);
        command.Parameters.AddWithValue("tools", input.DisabledTools);
        command.Parameters.AddWithValue("memory", input.ActiveMemory);
        command.Parameters.AddWithValue("summarize", input.ActiveMemorySummarize);
        command.Parameters.AddWithValue("stop", input.StopPhrases);
        command.Parameters.Add("key", NpgsqlDbType.Bytea).Value = (object?)ciphertext ?? DBNull.Value;
        command.Parameters.AddWithValue("revision", Guid.NewGuid());
        command.Parameters.AddWithValue("continuous", continuous);
        command.Parameters.AddWithValue("require_name", requireName);
        command.Parameters.AddWithValue("end_silence", endSilence);
        EsphomeVoiceRegistration? saved;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            saved = await reader.ReadAsync(token) ? ReadRegistration(reader) : null;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation &&
            ex.ConstraintName is "esphome_voice_devices_active_endpoint_idx" or "esphome_voice_devices_conversation_key")
        {
            throw new EsphomeVoiceSaveException(409, ex.ConstraintName == "esphome_voice_devices_active_endpoint_idx"
                ? "That ESPHome address already has an enabled voice registration."
                : "That conversation already has a voice device binding.");
        }
        if (saved is null) return null;
        await AccountStore.AuditAsync(scope.Connection, scope.Transaction, owner,
            create ? "voice_device.create" : "voice_device.update", owner, "voice_device", "success",
            new { deviceId = id, saved.Enabled }, token);
        await scope.CommitAsync(token);
        changes?.Signal();
        return saved;
    }

    internal async Task<bool> DeleteAsync(Guid owner, Guid id, CancellationToken token)
    {
        await using var scope = await OwnerDb.BeginAsync(_connectionString, owner, token);
        if (!await LockActiveOwnerAsync(scope, owner, token)) return false;
        await using var command = new NpgsqlCommand(
            "DELETE FROM esphome_voice_devices WHERE owner_user_id=@owner AND id=@id", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        if (await command.ExecuteNonQueryAsync(token) == 0) return false;
        await AccountStore.AuditAsync(scope.Connection, scope.Transaction, owner, "voice_device.delete",
            owner, "voice_device", "success", new { deviceId = id }, token);
        await scope.CommitAsync(token);
        changes?.Signal();
        return true;
    }

    private static async Task<bool> LockActiveOwnerAsync(OwnerTransaction scope, Guid owner, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id FROM users WHERE id=@owner AND state='active' FOR NO KEY UPDATE", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    private static EsphomeVoiceRegistration ReadRegistration(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetGuid(5),
        reader.GetGuid(6), reader.GetBoolean(7), reader.GetFieldValue<string[]>(8), reader.GetBoolean(9),
        reader.GetString(10), reader.GetFieldValue<string[]>(11), reader.GetFieldValue<byte[]>(12), reader.GetGuid(13),
        reader.GetBoolean(14), reader.GetBoolean(15), reader.GetInt32(16));

    internal static byte[] ParseKey(string? encoded)
    {
        var key = new byte[KeyLength];
        if (encoded is { Length: 44 } && Convert.TryFromBase64String(encoded, key, out var bytes) &&
            bytes == KeyLength && Convert.ToBase64String(key) == encoded && key.Any(value => value != 0))
            return key;
        CryptographicOperations.ZeroMemory(key);
        throw new EsphomeVoiceSaveException(400, "Enter the ESPHome encryption key as the 44-character base64 value from LibreEcho.");
    }
}
