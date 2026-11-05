using System.Net;
using System.Text.Json;
using Harness.Storage;
using Npgsql;

/// <summary>
/// Remote roots an Administrator approved for an account (spec 12.3, docs/remote-storage.md "Approved roots"). A project
/// on NFS or SMB must lie within one of its owner's roots before Harness mounts it, and the roots of two accounts never
/// overlap. NFS authorizes the node, not the account, so without this any User could mount any other account's export.
/// Account metadata without private content, like the network allowlist: no row-level policy, read and written only here.
/// </summary>
internal static class RemoteRoots
{
    internal const int MaximumPerAccount = 32;
    internal const string MigrationName = "2026-11-05-remote-roots-from-projects";

    // Serializes assignments, so two that overlap each other cannot both pass the disjointness check.
    internal const long AssignmentLockKey = 0x48524E5352525453; // "HRNSRRTS"

    internal const string Sql = """
        CREATE TABLE IF NOT EXISTS account_remote_roots (
            user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            kind text NOT NULL CHECK (kind IN ('nfs', 'smb')),
            server text NOT NULL CHECK (char_length(server) BETWEEN 1 AND 255),
            location text NOT NULL CHECK (char_length(location) BETWEEN 1 AND 1024),
            subdirectory text NOT NULL CHECK (char_length(subdirectory) <= 1024),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (user_id, kind, server, location, subdirectory)
        );
        """;

    internal const string NotApprovedReason =
        "This project's location is not within a remote root an Administrator approved for its account, so Harness does not " +
        "mount it (Settings → Accounts assigns roots). Nothing on the share was changed.";

    // Server identity is the canonical name a root or project names (NormalizeServer: lowercase hostname, canonical
    // address), with an IPv4-mapped IPv6 literal taken as its IPv4 address. Names are not resolved: the helper resolves a
    // hostname at each mount, in the node's network, so an address read here at assignment would be another resolver's
    // answer at another time. A project must name its server exactly as approved; telling two names of one server
    // apart is the Administrator's part (docs/remote-storage.md).
    private static string Host(string server) =>
        IPAddress.TryParse(server, out var address) && address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : server;

    /// <summary>True when <paramref name="target"/> is <paramref name="root"/> or below it, compared exactly.</summary>
    internal static bool Covers(RemoteStorageLocation root, RemoteStorageLocation target) =>
        root.Kind == target.Kind && Host(root.Server) == Host(target.Server)
        && (root.Kind == RemoteStorageKind.Nfs
            // NFS names one path on the server: an export and a subdirectory of it are the same place as the longer export.
            ? Within(root.Path, target.Path, StringComparison.Ordinal)
            : root.Location == target.Location && Within(root.Subdirectory, target.Subdirectory, StringComparison.Ordinal));

    /// <summary>
    /// True when the two roots can reach the same files: same kind and server, one path containing the other on a
    /// segment boundary. Compared without case, since the server's filesystem or SMB itself may ignore it; a pair this
    /// refuses that differs only in case is the conservative error.
    /// </summary>
    internal static bool Overlaps(RemoteStorageLocation first, RemoteStorageLocation second) =>
        first.Kind == second.Kind && Host(first.Server) == Host(second.Server)
        && (first.Kind == RemoteStorageKind.Nfs
            ? Within(first.Path, second.Path, StringComparison.OrdinalIgnoreCase) || Within(second.Path, first.Path, StringComparison.OrdinalIgnoreCase)
            : string.Equals(first.Location, second.Location, StringComparison.OrdinalIgnoreCase)
              && (Within(first.Subdirectory, second.Subdirectory, StringComparison.OrdinalIgnoreCase)
                  || Within(second.Subdirectory, first.Subdirectory, StringComparison.OrdinalIgnoreCase)));

    private static bool Within(string root, string path, StringComparison comparison) =>
        root is "" or "/" || path.Equals(root, comparison) || path.StartsWith(root + "/", comparison);

    /// <summary>The canonical location of project settings; null when they do not validate (and so cannot be approved).</summary>
    internal static RemoteStorageLocation? TryLocate(RemoteStorageSettings? settings)
    {
        if (settings is null) return null;
        try { return RemoteStorageValidation.Locate(settings.Kind, settings.Server, settings.Export, settings.Share, settings.Subdirectory); }
        catch (RemoteStorageValidationException) { return null; }
    }

    internal static bool Covers(IReadOnlyList<RemoteStorageLocation> roots, RemoteStorageSettings? settings) =>
        TryLocate(settings) is { } target && roots.Any(root => Covers(root, target));

    /// <summary>A root as the mount source names it: <c>server:/path</c> or <c>//server/share/path</c>.</summary>
    internal static string Describe(RemoteStorageLocation root) => root.Kind == RemoteStorageKind.Nfs
        ? $"{(root.Server.Contains(':') ? $"[{root.Server}]" : root.Server)}:{root.Path}"
        : $"//{root.Server}/{root.Path}";

    /// <summary>The wire form: <c>kind</c>, <c>server</c>, <c>export</c> or <c>share</c>, and <c>subdirectory</c> (empty for all of it).</summary>
    internal static object View(RemoteStorageLocation root) => new
    {
        kind = root.Kind == RemoteStorageKind.Nfs ? "nfs" : "smb",
        server = root.Server,
        export = root.Kind == RemoteStorageKind.Nfs ? root.Location : null,
        share = root.Kind == RemoteStorageKind.Smb ? root.Location : null,
        subdirectory = root.Subdirectory
    };

    internal static async Task<List<RemoteStorageLocation>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT kind, server, location, subdirectory FROM account_remote_roots WHERE user_id=@owner ORDER BY kind, server, location, subdirectory",
            connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var roots = new List<RemoteStorageLocation>();
        while (await reader.ReadAsync(cancellationToken))
            roots.Add(new(RemoteStorageValidation.ParseKind(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return roots;
    }

    /// <summary>
    /// Refuses (<see cref="RemoteStorageValidationException"/>) storage outside the owner's approved roots, in the caller's
    /// transaction: the owner's account row is share-locked, so an assignment that removes the root waits for this
    /// transaction (or this one reads the assignment's result), and a project row is never stored against a stale approval.
    /// </summary>
    internal static async Task RequireCoveredAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        RemoteStorageSettings storage, CancellationToken cancellationToken)
    {
        var target = RemoteStorageValidation.Locate(storage.Kind, storage.Server, storage.Export, storage.Share, storage.Subdirectory);
        await using (var account = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@owner FOR SHARE", connection, transaction))
        {
            account.Parameters.AddWithValue("owner", owner);
            await account.ExecuteScalarAsync(cancellationToken);
        }
        var roots = await ReadAsync(connection, transaction, owner, cancellationToken);
        if (roots.Any(root => Covers(root, target))) return;
        var sameServer = roots.Where(root => root.Kind == target.Kind && Host(root.Server) == Host(target.Server)).ToArray();
        var field = sameServer.Length == 0 ? "server"
            : target.Kind == RemoteStorageKind.Nfs ? "export"
            : sameServer.Any(root => root.Location == target.Location) ? "subdirectory" : "share";
        throw new RemoteStorageValidationException(field, roots.Count == 0
            ? "No remote storage is approved for your account. An Administrator must assign you a remote root (Settings → Accounts) before you can create a project on a share."
            : $"{Describe(target)} is not within a remote root approved for your account. Approved: {string.Join(", ", roots.Select(Describe))}.");
    }

    /// <summary>
    /// Once, at the upgrade that introduces approvals: every existing remote project's exact location becomes an approved
    /// root of its owner, so those projects keep working. Locations of different owners that overlap stop the migration
    /// (spec 19.1): Harness cannot choose whose they are, and approving both would keep the exposure this closes.
    /// Settings that no longer validate are skipped and named in the migration's output; such a project never mounts.
    /// </summary>
    internal static async Task MigrateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using (var table = new NpgsqlCommand(Sql, connection, transaction))
            await table.ExecuteNonQueryAsync(cancellationToken);
        await using (var applied = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM harness_schema_migrations WHERE name=@name)", connection, transaction))
        {
            applied.Parameters.AddWithValue("name", MigrationName);
            if (await applied.ExecuteScalarAsync(cancellationToken) is true) return;
        }
        var found = new List<(Guid Owner, Guid Project, RemoteStorageLocation Location)>();
        var skipped = new List<Guid>();
        await using (var projects = new NpgsqlCommand(
            "SELECT owner_user_id, id, storage_settings::text FROM projects WHERE storage_kind <> 'local' ORDER BY owner_user_id, id",
            connection, transaction))
        await using (var reader = await projects.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                RemoteStorageSettings? settings;
                try { settings = JsonSerializer.Deserialize<RemoteStorageSettings>(reader.GetString(2), CodingStore.StorageJson); }
                catch (JsonException) { settings = null; }
                if (TryLocate(settings) is { } location) found.Add((reader.GetGuid(0), reader.GetGuid(1), location));
                else skipped.Add(reader.GetGuid(1));
            }
        if (skipped.Count > 0)
            Console.WriteLine($"Remote roots: {skipped.Count} remote project(s) have storage settings that no longer validate, so no root " +
                $"was approved for them and they will not mount: {string.Join(", ", skipped)}.");
        var conflicts = (from first in found
                         from second in found
                         where first.Owner.CompareTo(second.Owner) < 0 && Overlaps(first.Location, second.Location)
                         select $"project {first.Project} of account {first.Owner} ({Describe(first.Location)}) and project {second.Project} of account {second.Owner} ({Describe(second.Location)})")
            .ToArray();
        if (conflicts.Length > 0)
            throw new InvalidOperationException(
                "Remote projects of different accounts use overlapping share locations, and Harness cannot decide whose they are " +
                $"(docs/remote-storage.md, \"Approved roots\"): {string.Join("; ", conflicts)}. Delete or recreate one project of each pair " +
                "on a separate location with the previous release, then run the migration again.");
        foreach (var (owner, _, location) in found)
            await InsertAsync(connection, transaction, owner, location, cancellationToken);
        await using var mark = new NpgsqlCommand("INSERT INTO harness_schema_migrations (name) VALUES (@name) ON CONFLICT DO NOTHING", connection, transaction);
        mark.Parameters.AddWithValue("name", MigrationName);
        await mark.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        RemoteStorageLocation root, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO account_remote_roots (user_id, kind, server, location, subdirectory) VALUES (@owner, @kind, @server, @location, @subdirectory)
            ON CONFLICT DO NOTHING
            """, connection, transaction);
        insert.Parameters.AddWithValue("owner", owner);
        insert.Parameters.AddWithValue("kind", root.Kind == RemoteStorageKind.Nfs ? "nfs" : "smb");
        insert.Parameters.AddWithValue("server", root.Server);
        insert.Parameters.AddWithValue("location", root.Location);
        insert.Parameters.AddWithValue("subdirectory", root.Subdirectory);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

}

/// <summary>An account's approved roots, for the mount gate (<see cref="ProjectStorage"/>).</summary>
internal interface IRemoteRootApprovals
{
    Task<IReadOnlyList<RemoteStorageLocation>> RootsAsync(Guid owner, CancellationToken cancellationToken);
}

internal enum RemoteRootChange { Applied, NotFound, NotEligible, Overlap }

/// <summary>Reads and assigns approved remote roots (spec 12.3), audited like the network allowlist.</summary>
internal sealed class RemoteRootStore(IConfiguration configuration) : IRemoteRootApprovals
{
    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    public async Task<IReadOnlyList<RemoteStorageLocation>> RootsAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        return await RemoteRoots.ReadAsync(connection, null, owner, cancellationToken);
    }

    /// <summary>
    /// Replaces an account's roots. Refused when one overlaps another account's root (<see cref="RemoteRoots.Overlaps"/>);
    /// <paramref name="conflict"/> then names it. Removing a root stops future mounts at once; the storage monitor unmounts a
    /// project it no longer covers within one probe interval.
    /// </summary>
    internal async Task<(RemoteRootChange Change, string? Conflict)> SetAsync(Guid actor, Guid target,
        IReadOnlyList<RemoteStorageLocation> roots, CancellationToken cancellationToken)
    {
        var requested = roots.Distinct().ToArray();
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var serialize = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
        {
            serialize.Parameters.AddWithValue("key", RemoteRoots.AssignmentLockKey);
            await serialize.ExecuteNonQueryAsync(cancellationToken);
        }
        // Conflicts with the share lock a project creation of this owner takes (RemoteRoots.RequireCoveredAsync).
        await using (var account = new NpgsqlCommand("SELECT state FROM users WHERE id=@id FOR NO KEY UPDATE", connection, transaction))
        {
            account.Parameters.AddWithValue("id", target);
            switch (await account.ExecuteScalarAsync(cancellationToken))
            {
                case null: return (RemoteRootChange.NotFound, null);
                case AccountStates.Deleting: return (RemoteRootChange.NotEligible, null);
            }
        }
        var others = new List<(string Username, RemoteStorageLocation Root)>();
        await using (var read = new NpgsqlCommand("""
            SELECT u.username, r.kind, r.server, r.location, r.subdirectory
            FROM account_remote_roots r JOIN users u ON u.id = r.user_id WHERE r.user_id <> @id
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("id", target);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                others.Add((reader.GetString(0), new(RemoteStorageValidation.ParseKind(reader.GetString(1)), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4))));
        }
        foreach (var root in requested)
            if (others.FirstOrDefault(other => RemoteRoots.Overlaps(root, other.Root)) is { Username: not null } taken)
                return (RemoteRootChange.Overlap,
                    $"{RemoteRoots.Describe(root)} overlaps {RemoteRoots.Describe(taken.Root)}, approved for {taken.Username}. NFS and SMB " +
                    "share one machine identity for every account, so two accounts' roots must not contain one another.");
        await using (var clear = new NpgsqlCommand("DELETE FROM account_remote_roots WHERE user_id=@id", connection, transaction))
        {
            clear.Parameters.AddWithValue("id", target);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var root in requested) await RemoteRoots.InsertAsync(connection, transaction, target, root, cancellationToken);
        await AccountStore.AuditAsync(connection, transaction, actor, "account.remote_roots", target, "account", "applied",
            new { count = requested.Length }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (RemoteRootChange.Applied, null);
    }
}

/// <summary>
/// <c>GET</c> and <c>PUT /api/admin/accounts/{id}/remote-roots</c> (Administrator; the change with fresh authentication), and
/// <c>GET /api/account/remote-roots</c>, the caller's own roots for the Coding project form.
/// </summary>
internal static class RemoteRootEndpoints
{
    internal sealed record RootRequest(string? Kind, string? Server, string? Export, string? Share, string? Subdirectory);

    internal sealed record RootsRequest(RootRequest[]? Roots);

    internal static IEndpointRouteBuilder MapRemoteRoots(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/account/remote-roots", async (CurrentIdentity identity, RemoteRootStore store, CancellationToken cancellationToken) =>
            Results.Ok(new { roots = (await store.RootsAsync(identity.User.Id, cancellationToken)).Select(RemoteRoots.View) }));
        app.MapGet("/api/admin/accounts/{accountId:guid}/remote-roots", async (Guid accountId, RemoteRootStore store, CancellationToken cancellationToken) =>
            Results.Ok(new { roots = (await store.RootsAsync(accountId, cancellationToken)).Select(RemoteRoots.View) })).RequireAdministrator();
        app.MapPut("/api/admin/accounts/{accountId:guid}/remote-roots", SetAsync).RequireAdministrator()
            .WithMetadata(new RequireFreshAuthenticationAttribute());
        return app;
    }

    private static async Task<IResult> SetAsync(Guid accountId, RootsRequest request, CurrentIdentity identity, RemoteRootStore store,
        CancellationToken cancellationToken)
    {
        var requested = request.Roots ?? [];
        if (requested.Length > RemoteRoots.MaximumPerAccount)
            return Results.BadRequest(new { error = $"An account has at most {RemoteRoots.MaximumPerAccount} remote roots." });
        var roots = new List<RemoteStorageLocation>(requested.Length);
        for (var index = 0; index < requested.Length; index++)
        {
            var root = requested[index] ?? new RootRequest(null, null, null, null, null);
            try
            {
                roots.Add(RemoteStorageValidation.Locate(root.Kind, root.Server, root.Export, root.Share,
                    string.IsNullOrEmpty(root.Subdirectory) ? null : root.Subdirectory));
            }
            catch (RemoteStorageValidationException invalid)
            {
                return Results.BadRequest(new { error = $"Root {index + 1}: {invalid.Message}", field = invalid.Field, index });
            }
        }
        var (change, conflict) = await store.SetAsync(identity.User.Id, accountId, roots, cancellationToken);
        return change switch
        {
            RemoteRootChange.Applied => Results.Ok(new { roots = (await store.RootsAsync(accountId, cancellationToken)).Select(RemoteRoots.View) }),
            RemoteRootChange.NotFound => Results.NotFound(),
            RemoteRootChange.NotEligible => Results.Conflict(new { error = "This account's state does not allow that.", code = "not_eligible" }),
            _ => Results.Conflict(new { error = conflict, code = "remote_root_overlap" })
        };
    }
}
