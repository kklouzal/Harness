using System.Buffers.Binary;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

// The worker supplies a registration selected under RLS. The peer never supplies an owner or conversation.
internal sealed class EsphomeVoiceTurns(
    IConfiguration configuration,
    ConversationTurnAdmissionService admission,
    ProviderSpeechService speech,
    RunCancellationCoordinator cancellation,
    AssistantDeltaBroadcaster deltas,
    OwnerWorkFence fence)
{
    private readonly string _connectionString = ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    internal const int SampleRate = 16_000;
    internal const int MaximumPcmBytes = SampleRate * 2 * 60;
    internal const int MaximumAmbientPcmBytes = SampleRate * 2 * 20;
    internal const int MaximumReplyCharacters = 1_200;
    internal const int MaximumReplyBytes = 8 * 1024 * 1024;
    internal async Task<Reply?> ReplyAsync(EsphomeVoiceRegistration device, Guid turnId, byte[] pcm,
        bool ambient, CancellationToken token)
    {
        if (ambient && !device.ContinuousListening) return null;
        using var scope = await fence.EnterActiveAsync(device.OwnerUserId, token);
        token = scope.Token;
        if (!await CurrentAsync(device.OwnerUserId, device.Id, device.Revision, token)) return null;
        var wave = ToWave(pcm);
        CryptographicOperations.ZeroMemory(pcm);
        string transcript;
        string? marked;
        try
        {
            using var input = new MemoryStream(wave, writable: false);
            var transcription = await speech.TranscribeAsync(device.OwnerUserId, new(input, "audio/wav"), token);
            (transcript, marked) = (transcription.Text, transcription.EmphasizedText);
        }
        finally { CryptographicOperations.ZeroMemory(wave); }
        if (transcript.Length is 0 or > 8_000 || IsStop(transcript, device.StopPhrases)) return null;

        Guid? runId = null;
        try
        {
            var admitted = await AdmitAsync(device, turnId, transcript, ambient, run => runId = run, token, marked);
            if (admitted is not { } run) return null;
            var reply = await WaitForReplyAsync(device, run, token);
            if (string.IsNullOrWhiteSpace(reply)) return null;
            // Only a durably succeeded run yields text; its cancellation transaction would be a no-op.
            runId = null;
            var spoken = reply.Trim();
            if (spoken.Length > MaximumReplyCharacters)
            {
                const string shortening = "... See the conversation for the rest.";
                var length = MaximumReplyCharacters - shortening.Length;
                if (char.IsHighSurrogate(spoken[length - 1])) length--;
                spoken = string.Concat(spoken.AsSpan(0, length), shortening);
            }
            using var output = new BoundedReplyStream(MaximumReplyBytes);
            await speech.SynthesizeAsync(device.OwnerUserId, new(spoken), output, token);
            if (!await CurrentReplyAsync(device.OwnerUserId, device.Id, device.Revision, run, token)) return null;
            var wav = output.ToArray();
            ValidatePlaybackWave(wav);
            return new(run, wav);
        }
        finally
        {
            if (runId is { } run)
            {
                using var retirement = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await CancelAsync(device.OwnerUserId, run, retirement.Token);
            }
        }
    }

    /// <param name="marked">The transcript's emphasis markup (SpeechEmphasisMarkup), which becomes the user message; the
    /// plain <paramref name="transcript"/> is what the name check reads.</param>
    internal async Task<Guid?> AdmitAsync(EsphomeVoiceRegistration device, Guid turnId, string transcript, bool ambient,
        Action<Guid> recordBeforeCommit, CancellationToken token, string? marked = null)
    {
        await using var db = await OwnerDb.BeginAsync(_connectionString, device.OwnerUserId, token);
        // The account lock serializes device edits. Conversation deletion takes the conversation
        // lock before cascading to the device, so don't lock the device row before admission.
        await using (var owner = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner AND state='active' FOR NO KEY UPDATE", db.Connection, db.Transaction))
        {
            owner.Parameters.AddWithValue("owner", device.OwnerUserId);
            if (await owner.ExecuteScalarAsync(token) is null) return null;
        }
        await using (var proof = new NpgsqlCommand("""
            SELECT agent.name, voice.require_agent_name
            FROM esphome_voice_devices voice
            JOIN agents agent ON agent.id=voice.agent_id AND agent.owner_user_id=voice.owner_user_id
            WHERE voice.id=@id AND voice.owner_user_id=@owner AND voice.revision=@revision AND voice.enabled
              AND (NOT @ambient OR voice.continuous_listening)
            """, db.Connection, db.Transaction))
        {
            proof.Parameters.AddWithValue("id", device.Id);
            proof.Parameters.AddWithValue("owner", device.OwnerUserId);
            proof.Parameters.AddWithValue("revision", device.Revision);
            proof.Parameters.AddWithValue("ambient", ambient);
            await using var reader = await proof.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            if (ambient && reader.GetBoolean(1) &&
                ChannelAgentNameMatcher.Classify(transcript, reader.GetString(0), speech: true) != ChannelNameUse.Called)
                return null;
        }
        var outcome = await admission.AdmitInTransactionAsync(db.Connection, db.Transaction, device.OwnerUserId,
            device.ConversationId, marked ?? transcript, $"esphome:{device.Id:D}:{turnId:D}", null, token);
        // Replays keep their existing transcript but never repeat the physical playback.
        if (outcome is not { Status: ConversationTurnAdmissionStatus.Admitted, RunId: { } run }) return null;
        await using var update = new NpgsqlCommand("""
            UPDATE runs SET esphome_voice_device_id=@id, esphome_voice_revision=@revision,
                esphome_voice_active_memory=@memory, esphome_voice_active_memory_summarize=@summarize,
                disabled_tools=@tools
            WHERE id=@run AND owner_user_id=@owner AND status='queued'
            """, db.Connection, db.Transaction);
        update.Parameters.AddWithValue("id", device.Id);
        update.Parameters.AddWithValue("revision", device.Revision);
        update.Parameters.AddWithValue("memory", device.ActiveMemory);
        update.Parameters.Add("summarize", NpgsqlDbType.Text).Value =
            device.ActiveMemorySummarize is "on" or "off" ? device.ActiveMemorySummarize : DBNull.Value;
        update.Parameters.AddWithValue("tools", device.DisabledTools.Append(TaskLedgerTool.Name).ToArray());
        update.Parameters.AddWithValue("run", run);
        update.Parameters.AddWithValue("owner", device.OwnerUserId);
        if (await update.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("The admitted voice run was not stamped.");
        // A cancelled or broken commit can still have reached PostgreSQL. The caller retires this exact run either way.
        recordBeforeCommit(run);
        await db.Transaction.CommitAsync(token);
        admission.NotifyAdmitted(device.OwnerUserId, device.ConversationId);
        return run;
    }

    internal Task<bool> CurrentAsync(Guid owner, Guid device, Guid revision, CancellationToken token)
        => CurrentAsync(owner, device, revision, null, token);

    internal Task<bool> CurrentReplyAsync(Guid owner, Guid device, Guid revision, Guid run, CancellationToken token)
        => CurrentAsync(owner, device, revision, run, token);

    private async Task<bool> CurrentAsync(Guid owner, Guid device, Guid revision, Guid? run, CancellationToken token)
    {
        await using var db = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM esphome_voice_devices voice JOIN users u ON u.id=voice.owner_user_id
                WHERE voice.owner_user_id=@owner AND voice.id=@id AND voice.revision=@revision
                  AND voice.enabled AND u.state='active'
                  AND (@run IS NULL OR EXISTS (SELECT 1 FROM runs r
                      WHERE r.id=@run AND r.owner_user_id=voice.owner_user_id
                        AND r.esphome_voice_device_id=voice.id AND r.esphome_voice_revision=voice.revision
                        AND r.status='succeeded' AND r.transcript_hidden_by IS NULL)))
        """, db.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", device);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)run ?? DBNull.Value;
        return await command.ExecuteScalarAsync(token) is true;
    }

    internal TimeSpan ReplyPoll { get; init; } = TimeSpan.FromMilliseconds(500);

    // The run's end is announced to the conversation's subscribers after its commit; the poll covers what is not.
    internal async Task<string?> WaitForReplyAsync(EsphomeVoiceRegistration device, Guid run, CancellationToken token)
    {
        using var changes = deltas.Subscribe(device.OwnerUserId, device.ConversationId);
        while (true)
        {
            // Taken before the read: a change committed after it ends the wait below.
            changes?.DurableStateChanges.TryRead(out _);
            var result = await ReadRunAsync(device.OwnerUserId, run, token);
            if (result.Status == "succeeded") return result.Text;
            if (result.Status is not ("queued" or "running")) return null;
            using var poll = CancellationTokenSource.CreateLinkedTokenSource(token);
            poll.CancelAfter(ReplyPoll);
            try
            {
                if (changes is null || !await changes.DurableStateChanges.WaitToReadAsync(poll.Token))
                    await Task.Delay(Timeout.Infinite, poll.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
    }

    internal async Task<(string? Status, string? Text)> ReadRunAsync(Guid owner, Guid run, CancellationToken token)
    {
        await using var db = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            SELECT r.status, CASE WHEN r.status='succeeded' THEN (
                SELECT m.content FROM messages m
                WHERE m.run_id=r.id AND m.owner_user_id=r.owner_user_id AND m.role='assistant'
                ORDER BY m.run_sequence DESC LIMIT 1) ELSE NULL END
            FROM runs r WHERE r.owner_user_id=@owner AND r.id=@run
                AND r.transcript_hidden_by IS NULL AND {EsphomeVoiceLineage.RunCurrentSql("r")}
            """, db.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("run", run);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))
            : (null, null);
    }

    private async Task CancelAsync(Guid owner, Guid run, CancellationToken token)
    {
        await using var db = await OwnerDb.BeginAsync(_connectionString, owner, token);
        // Deferred work checks this voice origin's status. Other turns share the conversation's epoch.
        var result = await RunCancellationPersistence.CancelInTransactionAsync(
            db.Connection, db.Transaction, owner, run, token,
            reason: "The voice device turn ended before its reply was delivered.");
        if (result is null) return;
        await ConversationGoals.PauseAfterCancelledTurnAsync(db.Connection, db.Transaction, owner, result.ConversationId,
            "The voice device ended its last turn.", token);
        await db.Transaction.CommitAsync(token);
        cancellation.Cancel(run);
        deltas.NotifyDurableStateChanged(owner, result.ConversationId);
    }

    internal async Task RetireUnsettledAsync(bool starting, CancellationToken token)
    {
        var owners = await AccountDirectory.ReadAsync(_connectionString,
            starting ? "SELECT harness_owners_with_unsettled_esphome_voice(TRUE)"
                : "SELECT harness_owners_with_unsettled_esphome_voice(FALSE)", token);
        foreach (var owner in owners)
        {
            while (true)
            {
                var runs = new List<Guid>();
                await using (var db = await OwnerDb.ScopeAsync(_connectionString, owner, token))
                await using (var command = new NpgsqlCommand($"""
                    SELECT r.id FROM runs r WHERE r.owner_user_id=@owner AND r.esphome_voice_device_id IS NOT NULL
                        AND r.status IN ('queued','running')
                        AND ((@starting AND r.request_id LIKE 'esphome:%') OR NOT {EsphomeVoiceLineage.RunCurrentSql("r")})
                    ORDER BY r.created_at,r.id LIMIT 32
                    """, db.Connection))
                {
                    command.Parameters.AddWithValue("owner", owner);
                    command.Parameters.AddWithValue("starting", starting);
                    await using var reader = await command.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token)) runs.Add(reader.GetGuid(0));
                }
                if (runs.Count == 0) break;
                foreach (var run in runs) await CancelAsync(owner, run, token);
                if (!starting) break;
            }
        }
    }

    internal static bool IsStop(string transcript, IReadOnlyList<string> phrases)
    {
        // Configuration and speech must agree on Unicode normalization, apostrophes and word boundaries.
        var candidate = string.Join(' ', ChannelVoiceStopWord.Tokens(transcript));
        return phrases.Contains(candidate, StringComparer.Ordinal);
    }

    internal static byte[] ToWave(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length is 0 or > MaximumPcmBytes || pcm.Length % 2 != 0)
            throw new InvalidDataException("Unsupported voice PCM size.");
        var file = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), file.Length - 8);
        "WAVEfmt "u8.CopyTo(file.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(24), SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(28), SampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(34), 16);
        "data"u8.CopyTo(file.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(40), pcm.Length);
        pcm.CopyTo(file.AsSpan(44));
        return file;
    }

    // LibreEcho 0.14.6 only accepts PCM16 in a WAV, mono/stereo and 8–48 kHz.
    internal static void ValidatePlaybackWave(ReadOnlySpan<byte> wav)
    {
        var frames = new WaveAudioValidation(MaximumReplyBytes);
        frames.Consume(wav);
        frames.Complete();
        if (!frames.IsUncompressed || frames.Channels is < 1 or > 2 || frames.SampleRate is < 8_000 or > 48_000)
            throw new InvalidDataException("The reply format is not supported by the voice device.");
        var pcmFormat = false;
        var data = false;
        for (var offset = 12; offset <= wav.Length - 8;)
        {
            var chunk = wav[offset..];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunk[..4].SequenceEqual("fmt "u8))
            {
                pcmFormat = size is >= 16 and <= 64 && chunk.Length >= 24
                    && BinaryPrimitives.ReadUInt16LittleEndian(chunk[8..]) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(chunk[22..]) == 16;
            }
            if (chunk[..4].SequenceEqual("data"u8))
            {
                if (data || !pcmFormat || offset > 64 * 1024)
                    throw new InvalidDataException("The voice device requires one PCM16 audio chunk and a bounded WAV header.");
                data = true;
            }
            var next = offset + 8L + size + (size & 1);
            if (next > wav.Length) break;
            offset = (int)next;
        }
        if (!data) throw new InvalidDataException("The voice device requires a PCM16 WAV reply.");
    }

    internal sealed record Reply(Guid RunId, byte[] Wave);

    private sealed class BoundedReplyStream(int maximum) : MemoryStream
    {
        private void Check(int count)
        {
            if (count < 0 || Position > maximum - count)
                throw new InvalidDataException("The spoken reply exceeded the voice-device size limit.");
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Check(count);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override void SetLength(long value)
        {
            if (value > maximum) throw new InvalidDataException("The spoken reply exceeded the voice-device size limit.");
            base.SetLength(value);
        }
    }
}
