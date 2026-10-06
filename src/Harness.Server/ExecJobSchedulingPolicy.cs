using System.Globalization;
using System.Text.Json;
using Npgsql;

// Admission limits share the execution sidecar's cgroup ceiling; they reserve
// scheduler slots, not CPU, memory, or application-level service readiness.
internal sealed record ExecJobSchedulingPolicy(
    int FiniteConcurrency, int ServiceConcurrency, int MaxQueued, int MaxOutstandingPerOwner)
{
    internal const long AdvisoryLock = 0x4841524E45584A42;
    internal const string OccupiedSql = """
        (started_at IS NOT NULL AND process_settled_at IS NULL)
        """;
    internal int TotalConcurrency => FiniteConcurrency + ServiceConcurrency;

    internal static ExecJobSchedulingPolicy Read(IConfiguration configuration)
    {
        var finite = ReadInteger(configuration, "FiniteConcurrency", 2, 1, 32);
        var service = ReadInteger(configuration, "ServiceConcurrency", 2, 1, 32);
        var queued = ReadInteger(configuration, "MaxQueued", 64, 1, 4096);
        var owner = ReadInteger(configuration, "MaxOutstandingPerOwner", 16, 1, 4096);
        if (finite + service > 32)
            throw new InvalidOperationException("ExecJobs combined concurrency must not exceed 32.");
        if (owner > queued + finite + service)
            throw new InvalidOperationException("ExecJobs:MaxOutstandingPerOwner exceeds total outstanding capacity.");
        return new(finite, service, queued, owner);
    }

    private static int ReadInteger(IConfiguration configuration, string name, int fallback, int minimum, int maximum)
    {
        var raw = configuration[$"ExecJobs:{name}"];
        if (raw is null) return fallback;
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value < minimum || value > maximum)
            throw new InvalidOperationException($"ExecJobs:{name} must be an integer from {minimum} to {maximum}.");
        return value;
    }

    internal static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        // A separate statement is essential: READ COMMITTED must acquire a new
        // snapshot after waiting for a competing admission/claim transaction.
        if (transaction.IsolationLevel != System.Data.IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("Background exec admission requires READ COMMITTED isolation.");
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction);
        command.Parameters.AddWithValue("key", AdvisoryLock);
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<Capacity> ReadCapacityAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid ownerId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($$"""
            SELECT count(*) FILTER (WHERE status='running' AND timeout_seconds<>-1),
                   count(*) FILTER (WHERE status='running' AND timeout_seconds=-1),
                   count(*) FILTER (WHERE status='queued'),
                   count(*) FILTER (WHERE owner_user_id=@owner),
                   count(*) FILTER (WHERE timeout_seconds=-1),
                   count(*) FILTER (WHERE {{OccupiedSql}} AND timeout_seconds<>-1),
                   count(*) FILTER (WHERE {{OccupiedSql}} AND timeout_seconds=-1),
                   count(*) FILTER (WHERE {{OccupiedSql}} AND status<>'running' AND timeout_seconds<>-1),
                   count(*) FILTER (WHERE {{OccupiedSql}} AND status<>'running' AND timeout_seconds=-1)
            FROM exec_jobs WHERE status='queued' OR {{OccupiedSql}};
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerId);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new(reader.GetInt64(0), FiniteConcurrency, reader.GetInt64(1), ServiceConcurrency,
            reader.GetInt64(2), MaxQueued, reader.GetInt64(3), MaxOutstandingPerOwner, reader.GetInt64(4),
            reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8));
    }

    internal string? AdmissionFailure(Capacity capacity, int timeoutSeconds) =>
        timeoutSeconds != -1 && capacity.FiniteQuarantined >= FiniteConcurrency ? "execution_quarantined" :
        capacity.OwnerOutstanding >= MaxOutstandingPerOwner ? "owner_outstanding" :
        capacity.Queued >= MaxQueued ? "global_queue" :
        timeoutSeconds == -1 && capacity.ServiceOutstanding >= ServiceConcurrency ? "service_capacity" : null;

    internal static Scheduling Describe(string status, bool started, int timeoutSeconds, Capacity capacity, bool processSettled = false) => new(
        timeoutSeconds == -1 ? "service" : "finite",
        status == "queued" ? "queued" : status == "running" ? "dispatched" : "terminal",
        started, null,
        status == "queued" ? "not_started" : status == "running" ? "application_check_required" : "terminal",
        status != "queued" ? null : timeoutSeconds == -1 && capacity.ServiceOccupied >= capacity.ServiceLimit
            ? "service_capacity" : timeoutSeconds != -1 && capacity.FiniteOccupied >= capacity.FiniteLimit
                ? "finite_capacity" : "fair_queue", capacity,
        started && !processSettled,
        !started ? "not_dispatched" : processSettled ? "confirmed" : status == "running" ? "pending" : "unconfirmed");

    internal sealed record Capacity(long FiniteRunning, int FiniteLimit, long ServiceRunning, int ServiceLimit,
        long Queued, int QueuedLimit, long OwnerOutstanding, int OwnerLimit, long ServiceOutstanding,
        long FiniteOccupied = 0, long ServiceOccupied = 0, long FiniteQuarantined = 0, long ServiceQuarantined = 0)
    {
        internal object ProviderPayload() => JsonSerializer.SerializeToElement(this, ProviderJson);
    }

    internal sealed record Scheduling(string Lane, string State, bool Started, bool? ServiceReady,
        string Readiness, string? WaitingReason, Capacity Capacity, bool LeaseHeld, string Settlement)
    {
        internal object ProviderPayload() => JsonSerializer.SerializeToElement(this, ProviderJson);
    }

    private static readonly JsonSerializerOptions ProviderJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}

internal sealed class ExecJobAdmissionException(string reason, ExecJobSchedulingPolicy.Capacity capacity)
    : InvalidOperationException("Background exec capacity is exhausted; no job was created. Inspect existing jobs before submitting again.")
{
    internal string Reason { get; } = reason;
    internal ExecJobSchedulingPolicy.Capacity Capacity { get; } = capacity;
    internal object ProviderPayload() => new
    {
        status = "execution_failed",
        background = true,
        code = "background_exec_capacity_exhausted",
        reason = Reason,
        error = Message,
        capacity = Capacity.ProviderPayload()
    };
}
