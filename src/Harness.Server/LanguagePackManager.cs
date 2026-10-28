using System.Collections.Concurrent;
using System.Threading.Channels;
using Npgsql;

/// <summary>The packs this server build offers: manifests embedded from <c>LanguagePacks/*.json</c>.</summary>
internal sealed class LanguagePackCatalog
{
    internal LanguagePackCatalog(IEnumerable<(LanguagePackManifest Manifest, byte[] Bytes)> packs)
    {
        Packs = packs.OrderBy(pack => pack.Manifest.Id, StringComparer.Ordinal).ToArray();
        if (Packs.Select(pack => pack.Manifest.Id).Distinct(StringComparer.Ordinal).Count() != Packs.Count)
            throw new InvalidOperationException("Shipped language packs must have unique ids.");
        // Packs install only from this catalogue, so it bounds a worktree's project-diagnostics rows
        // (one language-server row per pack plus its checks), which the cached summary and the
        // Problems view size for.
        if (Packs.Sum(pack => 1 + pack.Manifest.ProjectChecks.Count) > ProjectDiagnostics.MaximumChecksPerAnalysis)
            throw new InvalidOperationException(
                $"Shipped language packs declare more than {ProjectDiagnostics.MaximumChecksPerAnalysis} project-diagnostics checks.");
    }

    internal IReadOnlyList<(LanguagePackManifest Manifest, byte[] Bytes)> Packs { get; }

    internal (LanguagePackManifest Manifest, byte[] Bytes)? Find(string id) =>
        Packs.FirstOrDefault(pack => pack.Manifest.Id == id) is { Manifest: not null } found ? found : null;

    /// <summary>Loads and strictly validates every embedded manifest; an invalid one stops startup.</summary>
    internal static LanguagePackCatalog LoadShipped()
    {
        var assembly = typeof(LanguagePackCatalog).Assembly;
        var packs = new List<(LanguagePackManifest, byte[])>();
        foreach (var name in assembly.GetManifestResourceNames().Where(name =>
                     name.StartsWith("LanguagePacks.", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Language-pack resource {name} is unavailable.");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            packs.Add((LanguagePackManifest.Parse(bytes), bytes));
        }
        return new LanguagePackCatalog(packs);
    }
}

/// <summary>
/// Filesystem half of an install: download and verify every component into a private stage,
/// extract it safely, write the manifest, then publish atomically (<see cref="LanguagePackFiles.Publish"/>).
/// Any failure deletes the stage; the previously published version (if any) stays in place.
/// </summary>
internal sealed class LanguagePackInstaller(LanguagePackFiles files, LanguagePackDownloader downloader)
{
    internal LanguagePackFiles Files { get; } = files;

    internal async Task InstallAsync(LanguagePackManifest manifest, byte[] manifestBytes, LanguagePackProgress progress,
        CancellationToken cancellationToken)
    {
        if (LanguagePackManifest.Parse(manifestBytes).Sha256 != manifest.Sha256)
            throw new InvalidOperationException("Language-pack manifest bytes do not match the parsed manifest.");
        var (installed, _) = Files.ReadInstalled();
        RejectConflicts(manifest, installed.Where(pack => pack.Id != manifest.Id).Select(pack => pack.Manifest));
        var stage = Files.CreateStage();
        try
        {
            var pack = Path.Combine(stage, "pack");
            var components = Path.Combine(pack, "components");
            var downloads = Path.Combine(stage, "downloads");
            Directory.CreateDirectory(components);
            Directory.CreateDirectory(downloads);
            foreach (var component in manifest.Components)
            {
                var archive = Path.Combine(downloads, component.Id);
                progress.Set("downloading", component.Id);
                await downloader.DownloadAsync(component.Artifact, archive, progress.AddBytes, cancellationToken);
                progress.Set("extracting", component.Id);
                await Task.Run(() => LanguagePackArchive.Extract(archive, component, Path.Combine(components, component.Id),
                    cancellationToken), cancellationToken);
                File.Delete(archive);
            }
            progress.Set("publishing", null);
            await using (var manifestFile = new FileStream(Path.Combine(pack, "manifest.json"), FileMode.CreateNew, FileAccess.Write))
            {
                await manifestFile.WriteAsync(manifestBytes, cancellationToken);
                manifestFile.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Files.Publish(pack, manifest);
        }
        finally
        {
            if (Directory.Exists(stage)) LanguagePackFiles.DeleteTree(stage);
        }
    }

    /// <summary>Installed packs must not claim the same file pattern or set one variable differently.</summary>
    internal static void RejectConflicts(LanguagePackManifest candidate, IEnumerable<LanguagePackManifest> installed)
    {
        foreach (var other in installed)
        {
            var shared = candidate.Files.Select(file => file.Pattern).Intersect(other.Files.Select(file => file.Pattern)).FirstOrDefault();
            if (shared is not null)
                throw new LanguagePackInstallException("conflict",
                    $"Pack {candidate.Id} claims {shared}, which installed pack {other.Id} already handles. Uninstall {other.Id} first.");
            foreach (var (name, value) in candidate.Toolchain.Environment)
                if (other.Toolchain.Environment.TryGetValue(name, out var existing) && existing != value)
                    throw new LanguagePackInstallException("conflict",
                        $"Pack {candidate.Id} sets {name} differently from installed pack {other.Id}.");
        }
    }
}

/// <summary>Live progress of the current operation (memory only; status and errors persist in the database).</summary>
internal sealed class LanguagePackProgress(string kind, string version, long bytesTotal, DateTimeOffset startedAt)
{
    private long _bytesDone;
    internal string Kind { get; } = kind;
    internal string Version { get; } = version;
    internal DateTimeOffset StartedAt { get; } = startedAt;
    internal long BytesTotal { get; } = bytesTotal;
    internal long BytesDone => Interlocked.Read(ref _bytesDone);
    internal volatile string Phase = "queued";
    internal volatile string? Component;

    internal void Set(string phase, string? component) { Phase = phase; Component = component; }
    internal void AddBytes(long bytes) => Interlocked.Add(ref _bytesDone, bytes);
}

internal sealed record LanguagePackRow(
    string PackId, string? ActiveVersion, DateTimeOffset? InstalledAt,
    string? Operation, string? OperationVersion, DateTimeOffset? OperationStartedAt,
    string? LastError, DateTimeOffset? LastErrorAt);

/// <summary>
/// Durable install state (global: packs are installation-wide tools). One row per pack id; the
/// published state itself is the tools-volume index, which startup reconciles into this table.
/// </summary>
internal sealed class LanguagePackStore(string connectionString)
{
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS language_pack_installations (
            pack_id text PRIMARY KEY CHECK (pack_id ~ '^[a-z][a-z0-9-]{0,31}$'),
            active_version text NULL CHECK (active_version IS NULL OR length(active_version) BETWEEN 1 AND 64),
            active_manifest_sha256 text NULL CHECK (active_manifest_sha256 IS NULL OR active_manifest_sha256 ~ '^[0-9a-f]{64}$'),
            active_language text NULL CHECK (active_language IS NULL OR length(active_language) BETWEEN 1 AND 64),
            active_notes text NULL CHECK (active_notes IS NULL OR length(active_notes) <= 2000),
            installed_at timestamptz NULL,
            operation text NULL CHECK (operation IS NULL OR operation IN ('install','uninstall')),
            operation_id uuid NULL,
            operation_version text NULL CHECK (operation_version IS NULL OR length(operation_version) BETWEEN 1 AND 64),
            operation_started_at timestamptz NULL,
            requested_by uuid NULL REFERENCES users(id) ON DELETE SET NULL,
            last_error text NULL CHECK (last_error IS NULL OR length(last_error) <= 2000),
            last_error_at timestamptz NULL,
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT language_pack_installations_active_state
                CHECK ((active_version IS NULL) = (active_manifest_sha256 IS NULL) AND (active_version IS NULL) = (installed_at IS NULL)
                    AND (active_version IS NULL) = (active_language IS NULL) AND (active_version IS NULL) = (active_notes IS NULL)),
            CONSTRAINT language_pack_installations_operation_state
                CHECK ((operation IS NULL) = (operation_id IS NULL) AND (operation IS NULL) = (operation_version IS NULL)
                    AND (operation IS NULL) = (operation_started_at IS NULL)),
            CONSTRAINT language_pack_installations_error_state CHECK ((last_error IS NULL) = (last_error_at IS NULL))
        );
        -- Project language settings (docs/language-packs.md#project-settings): which installed packs
        -- apply in the project's worktrees (NULL: all of them) and its format-on-edit switch (NULL:
        -- the root's .harness/format.json decides).
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS language_packs text[] NULL;
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS format_on_edit boolean NULL;
        DO $language$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='projects'::regclass AND conname='projects_language_packs_bound') THEN
                ALTER TABLE projects ADD CONSTRAINT projects_language_packs_bound
                    CHECK (language_packs IS NULL OR (cardinality(language_packs) <= 16 AND array_position(language_packs, NULL) IS NULL));
            END IF;
        END $language$;
        """;

    /// <summary>The tool-catalogue predicate: language tools are advertised while any pack is installed.</summary>
    internal const string AvailableSql = "SELECT EXISTS(SELECT 1 FROM language_pack_installations WHERE active_version IS NOT NULL)";

    internal static async Task<bool> AnyInstalledAsync(string connectionString, CancellationToken cancellationToken,
        NpgsqlConnection? existing = null, NpgsqlTransaction? transaction = null)
    {
        await using var owned = existing is null ? new NpgsqlConnection(connectionString) : null;
        var connection = existing ?? owned!;
        if (owned is not null) await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(AvailableSql, connection, transaction);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<IReadOnlyList<LanguagePackRow>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT pack_id,active_version,installed_at,operation,operation_version,operation_started_at,last_error,
                   last_error_at
            FROM language_pack_installations ORDER BY pack_id
            """, connection);
        var rows = new List<LanguagePackRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new LanguagePackRow(reader.GetString(0), Nullable<string>(reader, 1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2), Nullable<string>(reader, 3),
                Nullable<string>(reader, 4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                Nullable<string>(reader, 6), reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7)));
        return rows;
    }

    /// <summary>Admits one operation for a pack; false when another operation is in progress.</summary>
    internal async Task<bool> BeginAsync(string packId, string operation, string version, Guid operationId,
        Guid? requestedBy, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO language_pack_installations AS p(pack_id,operation,operation_id,operation_version,operation_started_at,requested_by)
            VALUES(@pack,@operation,@id,@version,clock_timestamp(),@user)
            ON CONFLICT (pack_id) DO UPDATE SET operation=EXCLUDED.operation,operation_id=EXCLUDED.operation_id,
                operation_version=EXCLUDED.operation_version,operation_started_at=EXCLUDED.operation_started_at,
                requested_by=EXCLUDED.requested_by,updated_at=clock_timestamp()
            WHERE p.operation IS NULL
            RETURNING 1
            """, connection);
        command.Parameters.AddWithValue("pack", packId);
        command.Parameters.AddWithValue("operation", operation);
        command.Parameters.AddWithValue("id", operationId);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("user", (object?)requestedBy ?? DBNull.Value);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    internal async Task CompleteInstallAsync(string packId, Guid operationId, LanguagePackManifest manifest,
        CancellationToken cancellationToken) =>
        await ExecuteAsync("""
            UPDATE language_pack_installations SET active_version=@version,active_manifest_sha256=@sha,
                active_language=@language,active_notes=@notes,
                installed_at=clock_timestamp(),operation=NULL,operation_id=NULL,operation_version=NULL,
                operation_started_at=NULL,last_error=NULL,last_error_at=NULL,updated_at=clock_timestamp()
            WHERE pack_id=@pack AND operation_id=@id
            """, cancellationToken, ("pack", packId), ("id", operationId), ("version", manifest.Version), ("sha", manifest.Sha256),
            ("language", manifest.Language), ("notes", manifest.Notes));

    internal async Task CompleteRemovalAsync(string packId, Guid operationId, CancellationToken cancellationToken) =>
        await ExecuteAsync("DELETE FROM language_pack_installations WHERE pack_id=@pack AND operation_id=@id",
            cancellationToken, ("pack", packId), ("id", operationId));

    /// <summary>Ends a failed operation; the published version (if any) is unchanged.</summary>
    internal async Task FailAsync(string packId, Guid operationId, string error, CancellationToken cancellationToken) =>
        await ExecuteAsync("""
            UPDATE language_pack_installations SET operation=NULL,operation_id=NULL,operation_version=NULL,
                operation_started_at=NULL,last_error=@error,last_error_at=clock_timestamp(),updated_at=clock_timestamp()
            WHERE pack_id=@pack AND operation_id=@id
            """, cancellationToken, ("pack", packId), ("id", operationId), ("error", TextBounds.BoundDiagnostic(error, 2000)));

    /// <summary>
    /// Startup reconciliation with the published index (the commit point): active columns follow the
    /// index, interrupted operations end with an error, and rows that hold nothing are removed.
    /// </summary>
    internal async Task ReconcileAsync(IReadOnlyList<InstalledLanguagePack> published, IReadOnlyList<string> problems,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand("""
            UPDATE language_pack_installations SET last_error='The operation was interrupted by a server restart; nothing beyond the published version was kept.',
                last_error_at=clock_timestamp(),operation=NULL,operation_id=NULL,operation_version=NULL,operation_started_at=NULL,
                updated_at=clock_timestamp()
            WHERE operation IS NOT NULL;
            UPDATE language_pack_installations p SET active_version=NULL,active_manifest_sha256=NULL,installed_at=NULL,
                active_language=NULL,active_notes=NULL,updated_at=clock_timestamp()
            WHERE active_version IS NOT NULL AND NOT EXISTS(SELECT 1 FROM unnest(@ids::text[],@versions::text[]) AS i(id,version)
                WHERE i.id=p.pack_id AND i.version=p.active_version);
            INSERT INTO language_pack_installations AS p(pack_id,active_version,active_manifest_sha256,active_language,active_notes,installed_at)
            SELECT i.id,i.version,i.sha,i.language,i.notes,clock_timestamp()
            FROM unnest(@ids::text[],@versions::text[],@hashes::text[],@languages::text[],@notes::text[]) AS i(id,version,sha,language,notes)
            ON CONFLICT (pack_id) DO UPDATE SET active_version=EXCLUDED.active_version,
                active_manifest_sha256=EXCLUDED.active_manifest_sha256,active_language=EXCLUDED.active_language,
                active_notes=EXCLUDED.active_notes,
                installed_at=COALESCE(CASE WHEN p.active_version=EXCLUDED.active_version THEN p.installed_at END, clock_timestamp()),
                updated_at=clock_timestamp()
            WHERE p.active_version IS DISTINCT FROM EXCLUDED.active_version
               OR p.active_manifest_sha256 IS DISTINCT FROM EXCLUDED.active_manifest_sha256
               OR p.active_notes IS DISTINCT FROM EXCLUDED.active_notes;
            DELETE FROM language_pack_installations WHERE active_version IS NULL AND operation IS NULL AND last_error IS NULL;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("ids", published.Select(pack => pack.Id).ToArray());
            command.Parameters.AddWithValue("versions", published.Select(pack => pack.Version).ToArray());
            command.Parameters.AddWithValue("hashes", published.Select(pack => pack.Manifest.Sha256).ToArray());
            command.Parameters.AddWithValue("languages", published.Select(pack => pack.Manifest.Language).ToArray());
            command.Parameters.AddWithValue("notes", published.Select(pack => pack.Manifest.Notes).ToArray());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var problem in problems)
        {
            var id = problem.Split(' ', 2)[0];
            await using var command = new NpgsqlCommand("""
                INSERT INTO language_pack_installations AS p(pack_id,last_error,last_error_at) VALUES(@pack,@error,clock_timestamp())
                ON CONFLICT (pack_id) DO UPDATE SET last_error=EXCLUDED.last_error,last_error_at=EXCLUDED.last_error_at,
                    updated_at=clock_timestamp()
                """, connection, transaction);
            command.Parameters.AddWithValue("pack", id);
            command.Parameters.AddWithValue("error", TextBounds.BoundDiagnostic("Published files failed verification and were not loaded: " + problem, 2000));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static T? Nullable<T>(NpgsqlDataReader reader, int ordinal) where T : class =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<T>(ordinal);
}

/// <summary>
/// Owns pack operations: startup recovery, one operation at a time (later requests wait in
/// order), progress, and the installed-pack snapshot used by the language tools. Operations run on
/// this hosted service, never on the HTTP request that admitted them; shutdown cancels the current
/// one, whose stage is deleted, and startup recovery records it as interrupted.
/// </summary>
internal sealed class LanguagePackManager(
    LanguagePackCatalog catalog,
    LanguagePackInstaller installer,
    LanguagePackStore store,
    DatabaseInitializationReadiness readiness,
    ILogger<LanguagePackManager> logger,
    TimeProvider timeProvider) : BackgroundService, ILanguagePackSource
{
    // Unbounded, yet bounded in practice: the database admits one operation per pack id.
    private readonly Channel<Operation> _queue = Channel.CreateUnbounded<Operation>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, LanguagePackProgress> _progress = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile IReadOnlyList<InstalledLanguagePack> _installed = [];
    private volatile string? _volumeError = "The tools volume has not been checked yet.";
    // The volume error is only that the index could not be read after a failed operation: the next
    // successful read clears it (recovery errors need a restart, which repeats the recovery).
    private volatile bool _indexUnreadable;
    private readonly Lock _volumeGate = new();

    // Each operation owns its progress entry: a finishing operation removes only its own,
    // never one a later request for the same pack published after the row was released.
    private sealed record Operation(string PackId, string Kind, Guid Id, LanguagePackManifest? Manifest, byte[]? Bytes,
        LanguagePackProgress Progress);

    internal LanguagePackCatalog Catalog => catalog;
    public IReadOnlyList<InstalledLanguagePack> Installed => _installed;
    internal string? VolumeError => _volumeError;
    internal LanguagePackProgress? Progress(string id) => _progress.TryGetValue(id, out var progress) ? progress : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        await RecoverAsync(stoppingToken);
        await foreach (var operation in _queue.Reader.ReadAllAsync(stoppingToken))
            await RunAsync(operation, stoppingToken);
    }

    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        try
        {
            installer.Files.EnsureWritable();
            installer.Files.RemoveAbandoned();
            var (packs, problems) = installer.Files.ReadInstalled();
            await store.ReconcileAsync(packs, problems, cancellationToken);
            _installed = packs;
            _volumeError = null;
            foreach (var problem in problems)
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning("Language pack not loaded: {Problem}", problem);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // The rest of Harness keeps running; installs are refused with this reason.
            _volumeError = $"Language packs at {installer.Files.Root} could not be recovered: {TextBounds.BoundDiagnostic(exception.Message, 300)}";
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Language-pack recovery failed");
        }
        finally
        {
            _recovered.TrySetResult();
        }
    }

    // The published packs after an operation; a successful read ends an unreadable-index error.
    // Serialized: requests and the operation worker both read, and the error and its kind change together.
    private void ReadInstalled()
    {
        lock (_volumeGate)
        {
            _installed = installer.Files.ReadInstalled().Packs;
            if (!_indexUnreadable) return;
            _indexUnreadable = false;
            _volumeError = null;
        }
    }

    private void RefreshInstalled()
    {
        lock (_volumeGate)
        {
            try { ReadInstalled(); }
            catch (Exception readFailure) when (readFailure is not OutOfMemoryException)
            {
                // A recovery error stays the reason; an unreadable index is retried by the next install request.
                if (_volumeError is not null && !_indexUnreadable) return;
                _volumeError = "The tools volume index could not be read after a failed operation: " + readFailure.Message;
                _indexUnreadable = true;
            }
        }
    }

    internal Task WaitRecoveredAsync(CancellationToken cancellationToken) => _recovered.Task.WaitAsync(cancellationToken);

    internal async Task<string> RequestInstallAsync(string id, Guid? requestedBy, CancellationToken cancellationToken)
    {
        await WaitRecoveredAsync(cancellationToken);
        if (catalog.Find(id) is not { } shipped) return "unknown_pack";
        if (_indexUnreadable) RefreshInstalled();
        if (_volumeError is not null) return "tools_volume_unavailable";
        if (_installed.Any(pack => pack.Id == id && pack.Manifest.Sha256 == shipped.Manifest.Sha256)) return "already_installed";
        var operation = new Operation(id, "install", Guid.NewGuid(), shipped.Manifest, shipped.Bytes,
            new LanguagePackProgress("install", shipped.Manifest.Version, shipped.Manifest.DownloadBytes,
                timeProvider.GetUtcNow()));
        if (!await store.BeginAsync(id, "install", shipped.Manifest.Version, operation.Id, requestedBy, cancellationToken))
            return "operation_in_progress";
        _progress[id] = operation.Progress;
        _queue.Writer.TryWrite(operation);
        return "accepted";
    }

    internal async Task<string> RequestUninstallAsync(string id, Guid? requestedBy, CancellationToken cancellationToken)
    {
        await WaitRecoveredAsync(cancellationToken);
        // The index, not the verified set: a damaged published pack can still be removed.
        LanguagePackIndexEntry? published;
        try { published = installer.Files.ReadIndex().FirstOrDefault(entry => entry.Id == id); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException
                                          or UnauthorizedAccessException)
        { return "tools_volume_unavailable"; }
        if (published is null) return "not_installed";
        var operation = new Operation(id, "uninstall", Guid.NewGuid(), null, null,
            new LanguagePackProgress("uninstall", published.Version, 0, timeProvider.GetUtcNow()));
        if (!await store.BeginAsync(id, "uninstall", published.Version, operation.Id, requestedBy, cancellationToken))
            return "operation_in_progress";
        _progress[id] = operation.Progress;
        _queue.Writer.TryWrite(operation);
        return "accepted";
    }

    private async Task RunAsync(Operation operation, CancellationToken stoppingToken)
    {
        var progress = operation.Progress;
        try
        {
            try { installer.Files.DeleteExpiredRetirements(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Retired language-pack trees could not be deleted; startup retries");
            }
            if (operation.Kind == "install")
            {
                await installer.InstallAsync(operation.Manifest!, operation.Bytes!, progress, stoppingToken);
                ReadInstalled();
                await store.CompleteInstallAsync(operation.PackId, operation.Id, operation.Manifest!, CancellationToken.None);
            }
            else
            {
                progress.Set("removing", null);
                await Task.Run(() => installer.Files.Remove(operation.PackId), stoppingToken);
                ReadInstalled();
                await store.CompleteRemovalAsync(operation.PackId, operation.Id, CancellationToken.None);
            }
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Language pack {Pack} {Kind} completed", operation.PackId, operation.Kind);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Startup reconciliation records the interruption; the stage was deleted.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Every failure ends the operation: the queue keeps serving and the row is released.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Language pack {Pack} {Kind} failed", operation.PackId, operation.Kind);
            RefreshInstalled();
            try { await store.FailAsync(operation.PackId, operation.Id, exception.Message, CancellationToken.None); }
            catch (NpgsqlException recordFailure)
            {
                // The row keeps its operation; startup reconciliation ends it from the published index.
                logger.LogError(recordFailure, "Language pack {Pack} failure could not be recorded", operation.PackId);
            }
        }
        finally
        {
            _progress.TryRemove(KeyValuePair.Create(operation.PackId, progress));
        }
    }
}
