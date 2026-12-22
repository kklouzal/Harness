using System.Text.Json;
using Npgsql;

/// <summary>A kind's last-known facts for one owner: what passive reads answer with instead of waking a Pod.</summary>
internal sealed record NativeAccountMetadata(
    bool? Authenticated, string? AccountType, string? DisplayIdentifier, string? PlanType, long? AuthGeneration, bool Unresolved,
    DateTimeOffset? AccountVerifiedAt, IReadOnlyList<ProviderModel>? Models, long? CatalogAuthGeneration, string? CatalogImage, DateTimeOffset? CatalogVerifiedAt,
    bool RefreshFailed = false)
{
    internal bool NeedsSignIn => Unresolved || Authenticated == false;

    /// <summary>
    /// The one word every passive route reports for a native kind (ledger MD26): unknown before any check, signed_in, or
    /// sign_in_required, which includes a sign-in that could not settle. Reading it wakes nothing (spec 9.2.4).
    /// </summary>
    internal static string StatusOf(NativeAccountMetadata? known) =>
        known?.NeedsSignIn == true ? "sign_in_required" : known?.Authenticated == true ? "signed_in" : "unknown";
}

internal interface INativeProviderMetadata
{
    Task<NativeAccountMetadata?> ReadAsync(Guid owner, string kind, CancellationToken cancellationToken);
    Task SaveAccountAsync(Guid owner, string kind, NativeAuthStatusReply status, DateTimeOffset verifiedAt, CancellationToken cancellationToken);
    Task<bool> SaveCatalogAsync(Guid owner, string kind, IReadOnlyList<ProviderModel> models, long authGeneration, string? image, DateTimeOffset verifiedAt, CancellationToken cancellationToken);
    /// <summary>A check could not finish. What the last good one learned stays, flagged as possibly out of date.</summary>
    Task MarkRefreshFailedAsync(Guid owner, string kind, CancellationToken cancellationToken,
        DateTimeOffset? notNewerThan = null, long? generation = null);
    /// <summary>The account was erased: nothing about it remains here but the fact and its new generation.</summary>
    Task SaveErasedAsync(Guid owner, string kind, long? authGeneration, DateTimeOffset verifiedAt, CancellationToken cancellationToken);
}

internal static class NativeProviderMetadataSchema
{
    internal const string Sql = """
        CREATE TABLE IF NOT EXISTS native_provider_metadata (
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            native_kind text NOT NULL CHECK (native_kind IN ('codex','claude-code')),
            authenticated boolean,
            account_type text,
            display_identifier text,
            plan_type text,
            auth_generation bigint,
            auth_unresolved boolean NOT NULL DEFAULT FALSE,
            account_verified_at timestamp with time zone,
            models jsonb,
            catalog_auth_generation bigint,
            catalog_image text,
            catalog_verified_at timestamp with time zone,
            refresh_failed boolean NOT NULL DEFAULT FALSE,
            PRIMARY KEY (owner_user_id, native_kind)
        );
        """;
}

/// <summary>Private to its owner under RLS. One row per (owner, kind), so presets of a kind share it and deleting one leaves it.</summary>
internal sealed class NativeProviderMetadataStore(IConfiguration configuration) : INativeProviderMetadata
{
    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    // Account generations supersede timestamps when both observations prove
    // their epochs. Ordering by observation start protects same-epoch changes
    // and an unresolved observation whose generation cannot be attributed.
    private const string IsCurrentObservation = """
        CASE WHEN native_provider_metadata.auth_generation IS NOT NULL AND EXCLUDED.auth_generation IS NOT NULL
            AND native_provider_metadata.auth_generation <> EXCLUDED.auth_generation
        THEN native_provider_metadata.auth_generation < EXCLUDED.auth_generation
        ELSE native_provider_metadata.account_verified_at IS NULL OR native_provider_metadata.account_verified_at <= EXCLUDED.account_verified_at END
        """;

    public async Task<NativeAccountMetadata?> ReadAsync(Guid owner, string kind, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT authenticated, account_type, display_identifier, plan_type, auth_generation, auth_unresolved, account_verified_at,
                   models, catalog_auth_generation, catalog_image, catalog_verified_at, refresh_failed
            FROM native_provider_metadata WHERE owner_user_id=@owner AND native_kind=@kind
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(
            reader.IsDBNull(0) ? null : reader.GetBoolean(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<ProviderModel[]>(reader.GetString(7), NativeBridgeJson.Options),
            reader.IsDBNull(8) ? null : reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetBoolean(11));
    }

    // A slower verification finishing after a newer one never replaces it.
    public async Task SaveAccountAsync(Guid owner, string kind, NativeAuthStatusReply status, DateTimeOffset verifiedAt, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO native_provider_metadata (owner_user_id, native_kind, authenticated, account_type, display_identifier, plan_type,
                auth_generation, auth_unresolved, account_verified_at)
            VALUES (@owner, @kind, @authenticated, @type, @identifier, @plan, @generation, @unresolved, @at)
            ON CONFLICT (owner_user_id, native_kind) DO UPDATE SET
                authenticated=EXCLUDED.authenticated, account_type=EXCLUDED.account_type, display_identifier=EXCLUDED.display_identifier,
                plan_type=EXCLUDED.plan_type, auth_generation=EXCLUDED.auth_generation, auth_unresolved=EXCLUDED.auth_unresolved,
                account_verified_at=EXCLUDED.account_verified_at, refresh_failed=FALSE,
                catalog_auth_generation=CASE
                    WHEN NOT EXCLUDED.authenticated OR EXCLUDED.auth_unresolved
                        OR native_provider_metadata.auth_generation IS DISTINCT FROM EXCLUDED.auth_generation
                        OR native_provider_metadata.account_type IS DISTINCT FROM EXCLUDED.account_type
                        OR native_provider_metadata.display_identifier IS DISTINCT FROM EXCLUDED.display_identifier
                        OR native_provider_metadata.plan_type IS DISTINCT FROM EXCLUDED.plan_type
                    THEN NULL ELSE native_provider_metadata.catalog_auth_generation END
            WHERE {IsCurrentObservation}
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("authenticated", status.Authenticated);
        command.Parameters.Add(new NpgsqlParameter<string?>("type", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = status.AccountType });
        command.Parameters.Add(new NpgsqlParameter<string?>("identifier", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = status.DisplayIdentifier });
        command.Parameters.Add(new NpgsqlParameter<string?>("plan", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = status.PlanType });
        command.Parameters.Add(new NpgsqlParameter<long?>("generation", NpgsqlTypes.NpgsqlDbType.Bigint) { TypedValue = status.AuthGeneration });
        command.Parameters.AddWithValue("unresolved", status.Unresolved);
        command.Parameters.AddWithValue("at", verifiedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> SaveCatalogAsync(Guid owner, string kind, IReadOnlyList<ProviderModel> models, long authGeneration, string? image, DateTimeOffset verifiedAt, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE native_provider_metadata
            SET models=@models::jsonb, catalog_auth_generation=@generation, catalog_image=@image,
                catalog_verified_at=@at, refresh_failed=FALSE
            WHERE owner_user_id=@owner AND native_kind=@kind AND authenticated AND NOT auth_unresolved
                AND auth_generation=@generation AND account_verified_at <= @at
                AND (catalog_auth_generation IS DISTINCT FROM @generation OR catalog_verified_at IS NULL OR catalog_verified_at <= @at)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("models", JsonSerializer.Serialize(models, NativeBridgeJson.Options));
        command.Parameters.AddWithValue("generation", authGeneration);
        command.Parameters.Add(new NpgsqlParameter<string?>("image", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = image });
        command.Parameters.AddWithValue("at", verifiedAt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task MarkRefreshFailedAsync(Guid owner, string kind, CancellationToken cancellationToken,
        DateTimeOffset? notNewerThan = null, long? generation = null)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO native_provider_metadata (owner_user_id, native_kind, refresh_failed) VALUES (@owner, @kind, TRUE)
            ON CONFLICT (owner_user_id, native_kind) DO UPDATE SET refresh_failed=TRUE
            WHERE (@at IS NULL OR native_provider_metadata.account_verified_at IS NULL OR native_provider_metadata.account_verified_at <= @at)
                AND (@generation IS NULL OR native_provider_metadata.auth_generation=@generation)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { TypedValue = notNewerThan });
        command.Parameters.Add(new NpgsqlParameter<long?>("generation", NpgsqlTypes.NpgsqlDbType.Bigint) { TypedValue = generation });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveErasedAsync(Guid owner, string kind, long? authGeneration, DateTimeOffset verifiedAt, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO native_provider_metadata (owner_user_id, native_kind, authenticated, auth_generation, account_verified_at)
            VALUES (@owner, @kind, FALSE, @generation, @at)
            ON CONFLICT (owner_user_id, native_kind) DO UPDATE SET
                authenticated=FALSE, account_type=NULL, display_identifier=NULL, plan_type=NULL, auth_generation=EXCLUDED.auth_generation,
                auth_unresolved=FALSE, account_verified_at=EXCLUDED.account_verified_at, models=NULL, catalog_auth_generation=NULL,
                catalog_image=NULL, catalog_verified_at=NULL, refresh_failed=FALSE
            WHERE {IsCurrentObservation}
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.Add(new NpgsqlParameter<long?>("generation", NpgsqlTypes.NpgsqlDbType.Bigint) { TypedValue = authGeneration });
        command.Parameters.AddWithValue("at", verifiedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// Which owner, kind and browser session each native sign-in belongs to (spec 9.2.3). The record exists before dispatch,
/// every follow-up must match all of it, and a mismatch is the same not-found a nonexistent id gets. The session's end
/// cancels the login. Memory is enough: a restarted server cannot follow one up, and it abandons them on reconnect.
/// </summary>
internal sealed class NativeLoginRegistry(
    IOwnerRuntimes runtimes, AccountAuthorityRegistry authority, TimeProvider timeProvider, ILogger<NativeLoginRegistry> logger)
{
    private const int MaximumRecordsPerOwnerKind = 8;
    private static readonly TimeSpan ExpiryGrace = TimeSpan.FromMinutes(1);

    internal sealed class Record(Guid owner, string kind, Guid? session)
    {
        internal Guid Owner { get; } = owner;
        internal string Kind { get; } = kind;
        internal Guid? Session { get; } = session;
        // The Pod it runs in, when that is not the owner's own.
        internal Guid? SignInPod { get; set; }
        // Its outcome, readable after its Pod has gone. Terminal native replies can
        // be observed by concurrent poll/cancel requests, but only one verifies it.
        private ProviderAuthenticationCompletion? _final;
        internal ProviderAuthenticationCompletion? Final
        {
            get => Volatile.Read(ref _final);
            set => Volatile.Write(ref _final, value);
        }
        /// <summary>For a sign-in whose outcome can no longer be read. One another request recorded meanwhile stands.</summary>
        internal ProviderAuthenticationCompletion Lost(ProviderAuthenticationCompletion failed) =>
            Interlocked.CompareExchange(ref _final, failed, null) ?? failed;
        internal SemaphoreSlim VerifyCompletion { get; } = new(1, 1);
        internal Guid OperationId { get; } = Guid.NewGuid();
        internal string? LoginId { get; set; }
        internal bool Settled { get; set; }
        internal AccountAuthorityRegistry.Handle? Handle { get; set; }
        internal CancellationTokenRegistration SessionEnded { get; set; }
        internal ITimer? Expiry { get; set; }
    }

    private readonly object _gate = new();
    private readonly List<Record> _records = [];

    /// <summary>Before any native process starts.</summary>
    internal Record Reserve(Guid owner, string kind, Guid? session)
    {
        var record = new Record(owner, kind, session);
        Record? oldestSettled;
        lock (_gate)
        {
            var mine = _records.Where(item => item.Owner == owner && item.Kind == kind).ToArray();
            oldestSettled = mine.Length < MaximumRecordsPerOwnerKind ? null : mine.FirstOrDefault(item => item.Settled);
            if (mine.Length >= MaximumRecordsPerOwnerKind && oldestSettled is null)
                throw new ProviderAuthenticationCapacityException(new InvalidOperationException("Too many sign-ins are retained for this account."));
            _records.Add(record);
        }
        if (oldestSettled is not null) Remove(oldestSettled);
        return record;
    }

    /// <summary>Its outcome stays readable until expiry, but it no longer holds a place from a new attempt.</summary>
    internal void Observe(Record record, ProviderAuthenticationCompletionState state)
    {
        if (state != ProviderAuthenticationCompletionState.Pending) lock (_gate) record.Settled = true;
    }

    internal void Publish(Record record, string loginId, DateTimeOffset expiresAt)
    {
        record.LoginId = loginId;
        record.Expiry = timeProvider.CreateTimer(_ => Remove(record), null,
            TimeSpanOrZero(expiresAt - timeProvider.GetUtcNow() + ExpiryGrace), Timeout.InfiniteTimeSpan);
        if (record.Session is not { } session) return;
        var handle = authority.Register(session, record.Owner);
        record.Handle = handle;
        record.SessionEnded = handle.Cancellation.Token.Register(() => _ = EndWithSessionAsync(record));
    }

    private static TimeSpan TimeSpanOrZero(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;

    internal void Remove(Record record)
    {
        lock (_gate) if (!_records.Remove(record)) return;
        record.Expiry?.Dispose();
        record.SessionEnded.Dispose();
        if (record.Handle is { } handle) authority.Unregister(handle);
    }

    /// <summary>The record this actor may follow up. Anything else is not found: no different for another owner's id than for a made-up one.</summary>
    internal Record Require(ProviderAuthenticationActor actor, string kind, string loginId)
    {
        lock (_gate)
        {
            var record = _records.FirstOrDefault(item => item.LoginId == loginId && item.Owner == actor.OwnerUserId && item.Kind == kind && item.Session == actor.SessionId);
            return record ?? throw new ProviderAuthenticationSessionNotFoundException(new InvalidOperationException("No matching sign-in."));
        }
    }

    // Logout closes that session's controls and settles its pending sign-in. It never erases established credentials.
    private async Task EndWithSessionAsync(Record record)
    {
        await Task.Yield();
        var native = record.SignInPod is null ? runtimes.TryRunningNative(record.Owner) : runtimes.TryRunningClaudeSignIn(record.Owner);
        try
        {
            if (native is not null && record.LoginId is { } loginId)
                await native.CancelLoginAsync(new NativeCall(record.Kind, OperationId: record.OperationId, BrowserSessionId: record.Session), loginId, CancellationToken.None);
            if (record.SignInPod is { } signIn) await runtimes.EndClaudeSignInAsync(record.Owner, signIn, CancellationToken.None);
        }
        catch (Exception exception) when (exception is ProviderUnavailableException or ProviderAuthenticationSessionNotFoundException or ProviderProtocolException
            or HttpRequestException or IOException or OperationCanceledException or ArgumentException)
        {
            // The worker's own expiry still ends it. Its login pins the Pod until then, as any pending sign-in does.
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not cancel a sign-in whose session ended");
        }
        Remove(record);
    }
}

/// <summary>
/// The server's side of one native kind (spec 9.2.2): the same capabilities and descriptor as the adapter in the worker,
/// which it reaches only through the owner's lease. Passive reads answer from last-known metadata and never wake a Pod.
/// There is no path from here to a local process, another owner's runtime or a different provider.
/// </summary>
internal abstract class NativeWorkerProviderAdapter(
    string kind,
    ProviderPluginDescriptor descriptor,
    IOwnerRuntimes runtimes,
    INativeProviderMetadata metadata,
    NativeLoginRegistry logins,
    TimeProvider timeProvider,
    string? nativeImage,
    ProviderCallRecorder? callRecorder = null) :
    IProviderPlugin, IProviderChatCapability, IProviderTurnExecutor, IProviderStreamingChatCapability, IProviderInlineToolExecutionCapability,
    IProviderNativeContinuationCapability, IProviderReasoningEffortSelectionCapability, IProviderModelCatalogCapability, IProviderHealthCapability,
    IProviderAuthenticationCapability, IProviderInteractiveAuthenticationCapability, IProviderLiveRefreshCapability
{
    // Catalog discovery with no provider row yet, as after a sign-in. "default" is the alias both CLIs resolve themselves.
    private static readonly TimeSpan AccountOperationTimeout = TimeSpan.FromSeconds(30);

    public ProviderPluginDescriptor Descriptor => descriptor;
    public IProviderTurnExecutor TurnExecutor => this;
    public string ProviderType => kind;
    public bool SupportsImageToolResults => true;
    // A derived class's own member would not implement the interface's: this class holds that mapping.
    public virtual bool SupportsGoalGuidance => false;

    private static NativeProviderSnapshot AccountSnapshot(string kind) =>
        new(Guid.Empty, kind, "default", (long)AccountOperationTimeout.TotalMilliseconds, "{}");

    // A native provider is always one owner's. Scope is the registry's invariant; this refuses to guess when it is broken.
    private Guid RequireOwner(ProviderConfig provider)
    {
        if (provider.Type != kind) throw new ArgumentException("Provider type does not match this executor.", nameof(provider));
        return provider.OwnerUserId is { } owner && owner != Guid.Empty ? owner
            : throw new ProviderUnavailableException("A native provider needs its owner's account.");
    }

    private async Task<OwnerRuntimeLease> AcquireAsync(Guid owner, OwnerRuntimePurpose purpose, CancellationToken cancellationToken)
    {
        RefuseDuringSignIn(owner, purpose);
        OwnerRuntimeLease lease;
        try { lease = await runtimes.AcquireAsync(owner, purpose, cancellationToken); }
        catch (OwnerRuntimeUnavailableException exception) { throw new ProviderUnavailableException(exception.Message, exception); }
        // After, too. A sign-in reserved from here on sees this owner's Pod connected and fences it; one reserved before is refused here.
        try { RefuseDuringSignIn(owner, purpose); }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
        return lease;
    }

    // A pending sign-in may be replacing these credentials in another Pod: nothing runs on them, and nothing reads them as current.
    private void RefuseDuringSignIn(Guid owner, OwnerRuntimePurpose purpose)
    {
        if (!UsesSignInPod || !runtimes.IsClaudeSignInPending(owner)) return;
        if (purpose == OwnerRuntimePurpose.NativeLogin)
            throw new ProviderAuthenticationCapacityException(new InvalidOperationException("A sign-in is in progress for this account."));
        throw new ProviderUnavailableException($"A {descriptor.DisplayName} sign-in is in progress. Finish or cancel it to continue.");
    }

    /// <summary>Whose sign-in runs in its own Pod (spec 13.1). Claude's opens a loopback listener while pending; Codex's device-code flow opens none.</summary>
    private protected virtual bool UsesSignInPod => false;

    private NativeCall Call(ProviderConfig provider, NativeProviderSnapshot snapshot, Guid? run = null, long? authGeneration = null) =>
        new(kind, provider.Id, snapshot.Revision, Guid.NewGuid(), run, null, authGeneration);

    private async Task<string> RuntimeStateAsync(Guid owner, CancellationToken cancellationToken) =>
        (await runtimes.GetStatusAsync(owner, cancellationToken)).State;

    // ---- Passive: last-known, with its age. A stopped Pod is not a signed-out account.

    private async Task<ProviderAuthenticationStatus> LastKnownAsync(Guid owner, CancellationToken cancellationToken)
    {
        var known = await metadata.ReadAsync(owner, kind, cancellationToken);
        var state = await RuntimeStateAsync(owner, cancellationToken);
        return known?.Authenticated is { } authenticated
            ? new(authenticated, known.AccountType, known.DisplayIdentifier, known.PlanType, true, known.AccountVerifiedAt, state, known.Unresolved)
            : new(false, null, Known: false, RuntimeState: state);
    }

    public Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        LastKnownAsync(RequireOwner(provider), cancellationToken);

    public Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(ProviderAuthenticationActor actor, CancellationToken cancellationToken) =>
        LastKnownAsync(actor.OwnerUserId, cancellationToken);

    public async Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var known = await metadata.ReadAsync(RequireOwner(provider), kind, cancellationToken);
        // Last verified signed out still needs a sign-in. Last verified signed in says nothing about now.
        return new(known?.NeedsSignIn == true ? ProviderHealthState.Unavailable : ProviderHealthState.Unverified);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        return UsableCatalog(await metadata.ReadAsync(RequireOwner(provider), kind, cancellationToken))
            ?? throw new ProviderUnavailableException("This provider's models have not been verified. Refresh it to check.");
    }

    // A catalog belongs to the account and CLI build that listed it (spec 9.2.4): a new sign-in's account or a new
    // image may not have these models. It is simply unknown then, until something verifies it again.
    private IReadOnlyList<ProviderModel>? UsableCatalog(NativeAccountMetadata? known) =>
        known is { Authenticated: true, Unresolved: false, AuthGeneration: not null, Models: { } models }
        && known.CatalogAuthGeneration == known.AuthGeneration && known.CatalogImage == nativeImage ? models : null;

    /// <summary>What Account → Providers shows: the owner's last-known row and the catalog that still counts. Starts nothing.</summary>
    internal async Task<(NativeAccountMetadata? Known, IReadOnlyList<ProviderModel>? Models)> ReadLastKnownAsync(Guid owner, CancellationToken cancellationToken)
    {
        var known = await metadata.ReadAsync(owner, kind, cancellationToken);
        return (known, UsableCatalog(known));
    }

    internal Task<ProviderLiveRefresh> RefreshOwnerAsync(Guid owner, CancellationToken cancellationToken) =>
        RefreshCoreAsync(owner, AccountSnapshot(kind), Guid.Empty, cancellationToken);

    internal Task MarkRefreshFailedAsync(Guid owner, CancellationToken cancellationToken, DateTimeOffset? notNewerThan = null) =>
        metadata.MarkRefreshFailedAsync(owner, kind, cancellationToken, notNewerThan);

    /// <summary>
    /// Erases this kind's whole native account for its owner (AC83). The worker moves the generation behind the same fence a
    /// sign-in takes, so active work refuses it and it invalidates every catalog and continuation. Other presets stay; they need a new sign-in.
    /// </summary>
    internal async Task EraseAccountAsync(ProviderAuthenticationActor actor, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetUtcNow();
        await using var lease = await AcquireAsync(actor.OwnerUserId, OwnerRuntimePurpose.NativeLogin, cancellationToken);
        NativeAuthScope scope;
        try { scope = await lease.Native.EraseAccountAsync(new(kind, OperationId: Guid.NewGuid(), BrowserSessionId: actor.SessionId), cancellationToken); }
        catch (Exception exception) when (exception is not ProviderAuthenticationCapacityException && ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            // It may have gone part of the way, so the last-known account no longer stands. The next check reports what the worker knows.
            await metadata.SaveAccountAsync(actor.OwnerUserId, kind, new(false, null, null, null, null, Unresolved: true), started, cancellationToken);
            throw;
        }
        await metadata.SaveErasedAsync(actor.OwnerUserId, kind, scope.Generation, started, cancellationToken);
    }

    // ---- Explicit: wakes the Pod, validates, and leaves the result for the next passive read.

    // Only ever follows a sign-in, whose worker verified the result as it settled (CompletionAsync), so nothing is woken to repeat that.
    public Task<ProviderAuthenticationStatus> RefreshAuthenticationStatusAsync(ProviderAuthenticationActor actor, CancellationToken cancellationToken) =>
        LastKnownAsync(actor.OwnerUserId, cancellationToken);

    public Task<ProviderLiveRefresh> RefreshAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        return RefreshCoreAsync(RequireOwner(provider), NativeProviderSnapshot.From(provider), provider.Id, cancellationToken);
    }

    private async Task<ProviderLiveRefresh> RefreshCoreAsync(Guid owner, NativeProviderSnapshot snapshot, Guid providerId, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetUtcNow();
        try
        {
            await using var lease = await AcquireAsync(owner, OwnerRuntimePurpose.Native, cancellationToken);
            return await VerifyAsync(lease.Native, owner, snapshot, providerId, started, cancellationToken);
        }
        catch (ProviderAuthenticationCapacityException exception)
        {
            await MarkRefreshFailedAsync(owner, cancellationToken, started);
            throw new ProviderUnavailableException("The native account is busy. Wait for its current operation and check again.", exception);
        }
        catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
        {
            await MarkRefreshFailedAsync(owner, cancellationToken, started);
            throw;
        }
    }

    private async Task<ProviderLiveRefresh> VerifyAsync(INativeWorkerClient worker, Guid owner, NativeProviderSnapshot snapshot,
        Guid providerId, DateTimeOffset verifiedAt, CancellationToken cancellationToken)
    {
        var call = new NativeCall(kind, providerId, snapshot.Revision, Guid.NewGuid());
        var status = await worker.ReadAuthenticationAsync(call, cancellationToken);
        ProviderResultContract.Validate(new ProviderAuthenticationStatus(status.Authenticated, status.AccountType, status.DisplayIdentifier, status.PlanType));
        await metadata.SaveAccountAsync(owner, kind, status, verifiedAt, cancellationToken);
        IReadOnlyList<ProviderModel>? models = null;
        if (status is { Authenticated: true, Unresolved: false, AuthGeneration: { } generation })
        {
            try
            {
                var catalog = await worker.ListModelsAsync(call with { OperationId = Guid.NewGuid() }, snapshot, cancellationToken);
                if (catalog.AuthGeneration == generation)
                {
                    var observed = ProviderModelCatalogContract.Normalize(catalog.Models);
                    if (await metadata.SaveCatalogAsync(owner, kind, observed, generation, nativeImage, verifiedAt, cancellationToken))
                        models = observed;
                }
            }
            catch (Exception exception) when (exception is ProviderAuthenticationCapacityException
                || ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
            {
                // Account verification stands independently of catalog discovery.
            }
            if (models is null)
                await metadata.MarkRefreshFailedAsync(owner, kind, cancellationToken, verifiedAt, generation);
        }
        return new(new(status.Authenticated, status.AccountType, status.DisplayIdentifier, status.PlanType, true, verifiedAt,
            OwnerRuntimeStates.Ready, status.Unresolved), models);
    }

    // ---- Native inference is live Pod work, with or without tool calls, wherever its tools run.

    public async Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        await using var lease = await AcquireAsync(RequireOwner(provider), OwnerRuntimePurpose.Native, cancellationToken);
        var snapshot = NativeProviderSnapshot.From(provider);
        return HarnessProviderModelSupport.Validate(await lease.Native.ReadModelSupportAsync(Call(provider, snapshot), snapshot, cancellationToken));
    }

    public async Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        await using var lease = await AcquireAsync(RequireOwner(provider), OwnerRuntimePurpose.Native, cancellationToken);
        var snapshot = NativeProviderSnapshot.From(provider);
        return ProviderResultContract.ValidateContinuationScope(
            await lease.Native.ReadContinuationScopeAsync(Call(provider, snapshot), snapshot, cancellationToken));
    }

    public async Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken)
    {
        ProviderTurnRequestContract.ValidateCore(provider, request, kind);
        await using var lease = await AcquireAsync(RequireOwner(provider), OwnerRuntimePurpose.Native, cancellationToken);
        var snapshot = NativeProviderSnapshot.From(provider);
        var scope = await lease.Native.ReadAuthScopeAsync(Call(provider, snapshot), cancellationToken);
        // Never another account or provider: the outcome of a sign-in is unknown, so only a new sign-in can resolve it.
        if (scope.Unresolved)
            throw new ProviderUnavailableException($"The {descriptor.DisplayName} account's last sign-in did not finish cleanly. Sign in again to continue.");
        var call = Call(provider, snapshot, request.RunId, scope.Generation);
        if (callRecorder is null) return await lease.Native.ExecuteTurnAsync(call, provider, request, cancellationToken);
        // A native turn's usage is the turn's total, reported as it grows: a failed turn counts what was last reported.
        HarnessTurnUsage? reported = null;
        var observed = request with
        {
            UsageUpdatedCallback = usage =>
            {
                reported = usage;
                request.UsageUpdatedCallback?.Invoke(usage);
            }
        };
        return await callRecorder.ObserveAsync(provider, request.Attribution, "native turn",
            () => lease.Native.ExecuteTurnAsync(call, provider, observed, cancellationToken),
            turn => (ProviderCallTokens.From(turn.Usage), turn.ProviderMetrics), cancellationToken,
            () => ProviderCallTokens.From(reported));
    }

    // ---- Sign-in. Owner, kind and session are the server's own; a login id alone authorizes nothing.

    public async Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(ProviderAuthenticationActor actor, CancellationToken cancellationToken)
    {
        var record = logins.Reserve(actor.OwnerUserId, kind, actor.SessionId);
        try
        {
            var snapshot = AccountSnapshot(kind);
            var call = new NativeCall(kind, snapshot.Id, snapshot.Revision, record.OperationId, null, actor.SessionId);
            NativeLoginStart start;
            if (UsesSignInPod)
            {
                start = null!;
                try { record.SignInPod = await runtimes.StartClaudeSignInAsync(actor.OwnerUserId, async (worker, token) => start = await worker.StartLoginAsync(call, token), cancellationToken); }
                catch (OwnerRuntimeUnavailableException exception) when (exception.Code == OwnerRuntimeUnavailableException.Capacity) { throw new ProviderAuthenticationCapacityException(exception); }
                catch (OwnerRuntimeUnavailableException exception) { throw new ProviderUnavailableException(exception.Message, exception); }
            }
            else
            {
                await using var lease = await AcquireAsync(actor.OwnerUserId, OwnerRuntimePurpose.NativeLogin, cancellationToken);
                start = await lease.Native.StartLoginAsync(call, cancellationToken);
            }
            logins.Publish(record, start.LoginId, start.ExpiresAt);
            return new(start.LoginId, start.VerificationUrl, start.UserCode, start.ExpiresAt, start.FlowKind);
        }
        catch
        {
            logins.Remove(record);
            throw;
        }
    }

    // Polling never starts a Pod and never extends the sign-in or the Pod's idle window: only a running worker can answer.
    private INativeWorkerClient RunningWorker(NativeLoginRegistry.Record record) =>
        (record.SignInPod is null ? runtimes.TryRunningNative(record.Owner) : runtimes.TryRunningClaudeSignIn(record.Owner))
            ?? throw new ProviderUnavailableException("The execution environment for this sign-in is no longer running.");

    // The outcome is verified once, on the worker that settled it, and kept: later polls answer from the record and last-known, and wake nothing.
    // An ended sign-in Pod leaves nothing behind but what is recorded here, so it is read while the worker is still there to ask.
    private async Task<ProviderAuthenticationCompletion> CompletionAsync(NativeLoginRegistry.Record record, INativeWorkerClient worker, NativeLoginCompletion completion, CancellationToken cancellationToken)
    {
        logins.Observe(record, completion.State);
        ProviderAuthenticationCompletion result = new(completion.State, completion.ExpiresAt);
        // Unavailable is the worker failing to say: the sign-in may still be going, so its Pod stays until a pass or the deadline ends it.
        if (completion.State is ProviderAuthenticationCompletionState.Pending or ProviderAuthenticationCompletionState.Unavailable) return result;
        await record.VerifyCompletion.WaitAsync(cancellationToken);
        try
        {
            if (record.Final is { } final) return final;
            var started = timeProvider.GetUtcNow();
            try { await VerifyAsync(worker, record.Owner, AccountSnapshot(kind), Guid.Empty, started, cancellationToken); }
            catch (ProviderAuthenticationCapacityException)
            {
                // The native receipt is terminal, but a busy worker did not
                // verify its account yet. A follow-up can finish that read.
                await MarkRefreshFailedAsync(record.Owner, cancellationToken, started);
                return new(ProviderAuthenticationCompletionState.Pending, completion.ExpiresAt);
            }
            catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
            {
                // The worker's durable record stands, and the next check reads it. Last-known is older until then.
                await MarkRefreshFailedAsync(record.Owner, cancellationToken, started);
            }
            record.Final = result;
            if (record.SignInPod is { } signIn) await runtimes.EndClaudeSignInAsync(record.Owner, signIn, cancellationToken);
            return result;
        }
        finally { record.VerifyCompletion.Release(); }
    }

    // A sign-in Pod that went without a recorded outcome can never say how it ended (found in staging, by losing one). Failed is what a person can
    // act on: a 503 left the browser unable to cancel or start again for the rest of the sign-in's life. A fence it held stays with the durable mark.
    private bool LostSignIn(NativeLoginRegistry.Record record) =>
        record.SignInPod is not null && runtimes.TryRunningClaudeSignIn(record.Owner) is null;

    private ProviderAuthenticationCompletion Lost(NativeLoginRegistry.Record record) =>
        record.Lost(new(ProviderAuthenticationCompletionState.Failed, timeProvider.GetUtcNow()));

    public async Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(ProviderAuthenticationActor actor, string loginId, TimeSpan wait, CancellationToken cancellationToken)
    {
        var record = logins.Require(actor, kind, loginId);
        if (record.Final is { } final) return final;
        if (LostSignIn(record)) return Lost(record);
        var worker = RunningWorker(record);
        return await CompletionAsync(record, worker, await worker.PollLoginAsync(
            new(kind, OperationId: record.OperationId, BrowserSessionId: actor.SessionId), loginId, wait, cancellationToken), cancellationToken);
    }

    public async Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(ProviderAuthenticationActor actor, string loginId, CancellationToken cancellationToken)
    {
        var record = logins.Require(actor, kind, loginId);
        if (record.Final is { } final) return final;
        if (LostSignIn(record)) return Lost(record);
        var worker = RunningWorker(record);
        try
        {
            return await CompletionAsync(record, worker, await worker.CancelLoginAsync(
                new(kind, OperationId: record.OperationId, BrowserSessionId: actor.SessionId), loginId, cancellationToken), cancellationToken);
        }
        catch (Exception exception) when (record.SignInPod is { } signIn && exception is ProviderUnavailableException or HttpRequestException or IOException)
        {
            // The owner gave up and the worker cannot answer: its Pod goes, as for any ended sign-in, and the reconciler proves that.
            await runtimes.EndClaudeSignInAsync(record.Owner, signIn, cancellationToken);
            return Lost(record);
        }
    }

    public async Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(ProviderAuthenticationActor actor, string loginId, string authorizationCode, CancellationToken cancellationToken)
    {
        var record = logins.Require(actor, kind, loginId);
        if (record.Final is { } final) return final;
        if (LostSignIn(record)) return Lost(record);
        var worker = RunningWorker(record);
        return await CompletionAsync(record, worker, await worker.SubmitLoginCodeAsync(
            new(kind, OperationId: record.OperationId, BrowserSessionId: actor.SessionId), loginId, authorizationCode, cancellationToken), cancellationToken);
    }

    /// <summary>An explicit owner diagnostic, which needs that owner's worker and nothing else.</summary>
    internal async Task<CodexAuthenticationDiagnosticResult> DiagnoseAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var lease = await AcquireAsync(owner, OwnerRuntimePurpose.Diagnostics, cancellationToken);
        return await lease.Native.DiagnoseAsync(new(kind, OperationId: Guid.NewGuid()), cancellationToken);
    }
}

internal sealed class CodexWorkerProviderAdapter(
    IOwnerRuntimes runtimes, INativeProviderMetadata metadata, NativeLoginRegistry logins, TimeProvider timeProvider, string? nativeImage,
    ProviderCallRecorder? callRecorder = null)
    : NativeWorkerProviderAdapter(ProviderTypes.Codex, CodexProviderAdapter.PluginDescriptor, runtimes, metadata, logins, timeProvider, nativeImage,
        callRecorder),
    IProviderPromptCachingCapability, IProviderRunSteeringCapability
{
    public override bool SupportsGoalGuidance => true;
}

internal sealed class ClaudeCodeWorkerProviderAdapter(
    IOwnerRuntimes runtimes, INativeProviderMetadata metadata, NativeLoginRegistry logins, TimeProvider timeProvider, string? nativeImage,
    ProviderCallRecorder? callRecorder = null)
    : NativeWorkerProviderAdapter(ProviderTypes.ClaudeCode, ClaudeCodeProviderAdapter.PluginDescriptor, runtimes, metadata, logins, timeProvider, nativeImage,
        callRecorder)
{
    private protected override bool UsesSignInPod => true;
}
