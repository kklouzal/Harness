using Npgsql;

internal static class DatabaseFailure
{
    /// <summary>
    /// A failure that says nothing about the statement: the same work can succeed on another attempt. A PostgreSQL server that
    /// is restarting ends its connections with the last two codes, which Npgsql does not call transient.
    /// </summary>
    internal static bool IsTransient(Exception exception) => exception is TimeoutException or NpgsqlException { IsTransient: true }
        or PostgresException { SqlState: PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown };
}
