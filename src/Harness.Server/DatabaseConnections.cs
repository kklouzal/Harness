using Npgsql;

/// <summary>
/// What every connection of the server gets unless the configured connection string says otherwise (docs/configuration.md
/// "Database connections"). A setting the operator wrote wins.
/// </summary>
internal static class DatabaseConnections
{
    // PostgreSQL's defaults for these two assume rotating disks and long reports. Harness's statements are short and read few
    // rows, so compiling one costs more than running it, and an index read costs about what a sequential one does.
    internal const string SessionOptions = "-c jit=off -c random_page_cost=1.1";

    // A returned connection is not reset: every owner, lock and setting the server uses ends with its transaction
    // (OwnerTransaction), and the one connection that listens is not pooled (CommittedNoticeListener). The reset cost seven
    // statements for each use of a connection and threw away the plans that triggers and policies had cached.
    // A statement a connection runs again is prepared there, so the often repeated ones are planned once.
    // The pool stays below the 97 connections PostgreSQL gives a plain login by default, with room for those outside it: a
    // request at the limit then waits for one that is returned, where the server would refuse it.
    private static readonly (string Key, string Value)[] Defaults =
        [("No Reset On Close", "true"), ("Max Auto Prepare", "128"), ("Auto Prepare Min Usages", "3"),
         ("Maximum Pool Size", "90")];

    private sealed record Resolved(string Configured, string? Role, string Value);
    // The server has one connection string: the last answer is the answer.
    private static volatile Resolved? _last;

    /// <param name="role">The role the connection assumes (test suites only), unless the string has options of its own.</param>
    internal static string Resolve(string configured, string? role)
    {
        if (_last is { } last && last.Configured == configured && last.Role == role) return last.Value;
        var builder = new NpgsqlConnectionStringBuilder(configured);
        var given = builder.Keys.Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Defaults)
            if (!given.Contains(key)) builder[key] = value;
        var own = given.Contains("Options") ? builder.Options : role is null ? null : $"-c role={role}";
        // PostgreSQL takes the last value of a setting that is given twice.
        builder.Options = own is null ? SessionOptions : $"{SessionOptions} {own}";
        var resolved = builder.ConnectionString;
        _last = new(configured, role, resolved);
        return resolved;
    }
}
