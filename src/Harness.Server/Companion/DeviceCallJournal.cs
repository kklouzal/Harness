using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

internal enum CallReservation { Reserved, Duplicate, Conflict }

internal sealed record JournaledCall(Guid CallId, string Method, string State, JsonElement? Result, string? ErrorCode, string? JobId);

/// <summary>
/// The Harness side of durable duplicate suppression (specification 13.3). The reservation commits
/// before a frame leaves, and the same ID with a changed request is a conflict, so a retry can never
/// become a second effect. It provides suppression with explicit uncertainty, not exactly-once effects.
/// Every operation names the run's owner: the same ID under another owner is a conflict that reveals and
/// changes nothing of the record.
/// </summary>
internal interface IDeviceCallJournal
{
    /// <summary>Commits accepted and then started before the caller sends. A failure here means nothing is sent.</summary>
    Task<(CallReservation Status, JournaledCall? Existing)> ReserveAsync(Guid ownerUserId, Guid callId, Guid deviceId, Guid? runId, Guid? toolExecutionId,
        string method, byte[] requestSha256, DateTimeOffset admissionExpiry, CancellationToken cancellationToken);

    Task CompleteAsync(Guid ownerUserId, Guid callId, string state, JsonElement? result, string? errorCode, CancellationToken cancellationToken);
}

internal sealed class PostgresDeviceCallJournal(IConfiguration configuration) : IDeviceCallJournal
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");

    public async Task<(CallReservation Status, JournaledCall? Existing)> ReserveAsync(Guid ownerUserId, Guid callId, Guid deviceId, Guid? runId, Guid? toolExecutionId,
        string method, byte[] requestSha256, DateTimeOffset admissionExpiry, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = scope.Connection;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO companion_device_calls
                (call_id, owner_user_id, device_id, run_id, tool_execution_id, method, request_sha256, state, admission_expires_at)
            VALUES (@call, @owner, @device, @run, @tool, @method, @digest, 'started', @expiry)
            ON CONFLICT (call_id) DO NOTHING;
            """, connection))
        {
            insert.Parameters.AddWithValue("call", callId);
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("device", deviceId);
            insert.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)runId ?? DBNull.Value;
            insert.Parameters.Add("tool", NpgsqlDbType.Uuid).Value = (object?)toolExecutionId ?? DBNull.Value;
            insert.Parameters.AddWithValue("method", method);
            insert.Parameters.AddWithValue("digest", requestSha256);
            insert.Parameters.AddWithValue("expiry", admissionExpiry.UtcDateTime);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1) return (CallReservation.Reserved, null);
        }
        await using var existing = new NpgsqlCommand("""
            SELECT method, request_sha256, state, result::text, error_code, device_job_id
            FROM companion_device_calls WHERE call_id=@call AND owner_user_id=@owner;
            """, connection);
        existing.Parameters.AddWithValue("call", callId);
        existing.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (CallReservation.Conflict, null);
        if (reader.GetString(0) != method || !reader.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(requestSha256))
            return (CallReservation.Conflict, null);
        JsonElement? result = reader.IsDBNull(3) ? null : JsonDocument.Parse(reader.GetString(3)).RootElement.Clone();
        return (CallReservation.Duplicate, new(callId, method, reader.GetString(2), result,
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
    }

    public async Task CompleteAsync(Guid ownerUserId, Guid callId, string state, JsonElement? result, string? errorCode, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE companion_device_calls
            SET state=@state, result=@result::jsonb, error_code=@code, completed_at=clock_timestamp(),
                device_job_id=COALESCE(@result::jsonb->>'job_id', device_job_id)
            WHERE call_id=@call AND owner_user_id=@owner;
            """, connection);
        command.Parameters.AddWithValue("call", callId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.Add("result", NpgsqlDbType.Text).Value = (object?)BoundedResult(result) ?? DBNull.Value;
        command.Parameters.Add("code", NpgsqlDbType.Text).Value = (object?)errorCode ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Terminal metadata, not a transcript: a large result is dropped rather than retained.
    private static string? BoundedResult(JsonElement? result) =>
        result is { } value && value.ValueKind == JsonValueKind.Object && value.GetRawText() is { Length: <= 65_536 } text ? text : null;
}

/// <summary>Stable IDs and digests for journaled calls.</summary>
internal static class DeviceCallIdentity
{
    /// <summary>A call's ID derives from its tool execution and position, so re-entering the same execution reaches the same record.</summary>
    internal static Guid For(Guid toolExecutionId, int step)
    {
        Span<byte> input = stackalloc byte[20];
        toolExecutionId.TryWriteBytes(input);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(input[16..], step);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        hash[6] = (byte)(hash[6] & 0x0f | 0x50);
        hash[8] = (byte)(hash[8] & 0x3f | 0x80);
        return new Guid(hash[..16]);
    }

    /// <summary>Over method, normalized JSON arguments and run: session routing metadata stays out, by section 13.3.</summary>
    internal static byte[] Digest(string method, JsonElement parameters, Guid? runId)
    {
        var canonical = new StringBuilder(method).Append('\n').Append(runId?.ToString("D") ?? "").Append('\n');
        AppendCanonical(canonical, JsonNode.Parse(parameters.GetRawText()));
        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    private static void AppendCanonical(StringBuilder output, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject value:
                output.Append('{');
                foreach (var property in value.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    output.Append(JsonSerializer.Serialize(property.Key)).Append(':');
                    AppendCanonical(output, property.Value);
                    output.Append(',');
                }
                output.Append('}');
                break;
            case JsonArray items:
                output.Append('[');
                foreach (var item in items) { AppendCanonical(output, item); output.Append(','); }
                output.Append(']');
                break;
            default:
                output.Append(node is null ? "null" : node.ToJsonString());
                break;
        }
    }
}

/// <summary>
/// One device call with its journal and unknown-outcome reconciliation (specification 13.3). When a call
/// ends with no terminal result, this runs <c>call.inspect</c> when the device is reachable, and waits at
/// most until the call's own deadline for it to return. Nothing here ever repeats a call.
/// </summary>
internal sealed class DeviceCallRunner(ICompanionDeviceRouter router, IDeviceCallJournal journal, TimeProvider time)
{
    internal static readonly TimeSpan ReconnectPoll = TimeSpan.FromMilliseconds(500);
    internal const string JournalUnavailableCode = "call_journal_unavailable";

    internal async Task<CompanionCallOutcome> CallAsync(Guid ownerUserId, Guid deviceId, CompanionCall call, Guid? toolExecutionId, int step, CancellationToken cancellationToken)
    {
        if (!CompanionProtocol.EffectfulMethods.Contains(call.Method) || toolExecutionId is null)
            return await router.CallAsync(deviceId, call, cancellationToken);

        var callId = DeviceCallIdentity.For(toolExecutionId.Value, step);
        var timeout = call.Timeout ?? TimeSpan.FromMilliseconds(CompanionProtocol.RpcTimeoutDefaultMs);
        var parameters = call.Params is JsonElement element ? element : JsonSerializer.SerializeToElement(call.Params, CompanionFrames.ReadOptions);
        var digest = DeviceCallIdentity.Digest(call.Method, parameters, call.RunId);
        var deadline = time.GetUtcNow() + timeout;
        (CallReservation Status, JournaledCall? Existing) reservation;
        try
        {
            reservation = await journal.ReserveAsync(ownerUserId, callId, deviceId, call.RunId, toolExecutionId, call.Method, digest, deadline, cancellationToken);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            // The durable reservation precedes the effect: no record, no frame.
            return new(callId, "error", null, new CompanionErrorBody(JournalUnavailableCode,
                "Harness could not record this call before sending it, so it was not sent.", false, true), false);
        }
        if (reservation.Status == CallReservation.Conflict)
            return new(callId, "error", null, new CompanionErrorBody(CompanionProtocol.Errors.DuplicateIdConflict,
                "This call ID was already used for a different request. Nothing was sent.", false, false), false);
        if (reservation.Status == CallReservation.Duplicate)
            return await ResolveDuplicateAsync(deviceId, reservation.Existing!, cancellationToken);

        var outcome = await router.CallAsync(deviceId, call with { CallId = callId, Params = parameters }, cancellationToken);
        if (outcome.Status == "unknown")
        {
            try
            {
                outcome = await ReconcileAsync(deviceId, callId, outcome, deadline, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The run stopped while asking. What is known so far is still the honest result.
            }
        }
        await RecordAsync(ownerUserId, callId, outcome);
        return outcome;
    }

    // Same ID, same request: the existing record answers. A record with no final state is asked about;
    // it is never sent again.
    private async Task<CompanionCallOutcome> ResolveDuplicateAsync(Guid deviceId, JournaledCall existing, CancellationToken cancellationToken)
    {
        switch (existing.State)
        {
            case "completed":
                return new(existing.CallId, "ok", existing.Result, null, true);
            case "cancelled":
                return new(existing.CallId, "cancelled", existing.Result, null, true);
            case "error":
                return new(existing.CallId, "error", existing.Result,
                    new CompanionErrorBody(existing.ErrorCode ?? CompanionProtocol.Errors.OutcomeUnknown,
                        "This call already ended with this error.", false, false), true);
        }
        var unknown = new CompanionCallOutcome(existing.CallId, "unknown", null, new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown,
            "This call was already sent and has no recorded result.", true, false), true);
        return await ReconcileAsync(deviceId, existing.CallId, unknown, time.GetUtcNow(), cancellationToken);
    }

    internal async Task<CompanionCallOutcome> ReconcileAsync(Guid deviceId, Guid callId, CompanionCallOutcome original, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (router.IsOnline(deviceId))
            {
                var inspected = await router.InspectCallAsync(deviceId, callId, cancellationToken);
                if (inspected.IsOk && inspected.ResultAs<CompanionCallInspectResult>() is { } state)
                {
                    switch (state.State)
                    {
                        case "completed":
                            return new(callId, "ok", state.Result, null, true);
                        case "error":
                            return new(callId, "error", state.Result, state.Error ?? original.Error, true);
                        case "cancelled":
                            return new(callId, "cancelled", state.Result, state.Error, true);
                        case "unknown" or "not_found":
                            return original;
                    }
                }
                else if (!inspected.IsOk && inspected.Error?.Code != NodeErrors.DeviceOffline)
                {
                    return original;
                }
            }
            if (time.GetUtcNow() >= deadline) return original;
            await Task.Delay(ReconnectPoll, time, cancellationToken);
        }
    }

    // A failed write after the effect loses only the record; the outcome already in hand stays true.
    private async Task RecordAsync(Guid ownerUserId, Guid callId, CompanionCallOutcome outcome)
    {
        var state = outcome.Status switch
        {
            "ok" => "completed",
            "cancelled" => "cancelled",
            "unknown" => "unknown",
            _ => "error"
        };
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await journal.CompleteAsync(ownerUserId, callId, state, outcome.Result, outcome.Error?.Code, deadline.Token);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            // The row stays started; a duplicate resolves through call.inspect, not by sending again.
        }
    }
}
