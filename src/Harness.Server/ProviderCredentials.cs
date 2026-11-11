using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal static class ProviderCredentialKinds
{
    internal const string None = "none";
    internal const string Basic = "basic";
    internal const string Bearer = "bearer";
    internal const string Headers = "headers";
}

/// <summary>
/// A shared HTTP provider's decrypted credential (docs/providers.md#credentials): HTTP Basic, a bearer token, or
/// static request headers. It is applied to the provider's own origin by <see cref="ProviderCredentialHandler"/>
/// and is never logged, put in errors, URLs, snapshots or fingerprints, or shown to a model.
/// </summary>
internal sealed class ProviderCredential
{
    internal const int MaxUsernameLength = 256;
    internal const int MaxPasswordLength = 4096;
    internal const int MaxTokenLength = 16384;
    // The schema bounds the stored ciphertext to 300,000 bytes.
    internal const int MaxPlaintextBytes = 300_000 - CredentialProtector.OverheadBytes;

    private readonly string? authorization;

    private ProviderCredential(string kind, string? username, string? password, string? token, IReadOnlyDictionary<string, string> headers)
    {
        (Kind, Username, Password, Token, Headers) = (kind, username, password, token, headers);
        authorization = kind switch
        {
            ProviderCredentialKinds.Basic => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")),
            ProviderCredentialKinds.Bearer => token,
            _ => null
        };
    }

    internal string Kind { get; }
    internal string? Username { get; }
    internal string? Password { get; }
    internal string? Token { get; }
    internal IReadOnlyDictionary<string, string> Headers { get; }

    internal static ProviderCredential Basic(string username, string password) =>
        new(ProviderCredentialKinds.Basic, username, password, null, Empty);
    internal static ProviderCredential Bearer(string token) => new(ProviderCredentialKinds.Bearer, null, null, token, Empty);
    internal static ProviderCredential StaticHeaders(IReadOnlyDictionary<string, string> headers) =>
        new(ProviderCredentialKinds.Headers, null, null, null, new Dictionary<string, string>(headers, StringComparer.Ordinal));

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    /// <summary>Sets this credential's headers on a request to the provider's origin, replacing any earlier copy.</summary>
    internal void Apply(HttpRequestHeaders headers)
    {
        if (authorization is not null)
        {
            headers.Authorization = new AuthenticationHeaderValue(Kind == ProviderCredentialKinds.Basic ? "Basic" : "Bearer", authorization);
            return;
        }
        foreach (var (name, value) in Headers)
        {
            headers.Remove(name);
            headers.TryAddWithoutValidation(name, value);
        }
    }

    /// <summary>Removes what <see cref="Apply"/> set.</summary>
    internal void Remove(HttpRequestHeaders headers)
    {
        if (authorization is not null) headers.Authorization = null;
        foreach (var name in Headers.Keys) headers.Remove(name);
    }

    /// <summary>The credential an API <c>replace</c> describes, or a <see cref="ProviderCredentialRequestException"/>.</summary>
    internal static ProviderCredential FromInput(ProviderCredentialInput input)
    {
        switch (input.Kind)
        {
            case ProviderCredentialKinds.Basic:
                if (input.Token is not null || input.Headers is not null)
                    throw ProviderCredentialRequestException.Invalid("A basic credential takes only username and password.");
                if (input.Username is not { Length: >= 1 and <= MaxUsernameLength } username || username.Contains(':')
                    || username.Any(char.IsControl) || username != username.Trim())
                    throw ProviderCredentialRequestException.Invalid(
                        $"credential.username must be 1-{MaxUsernameLength} characters without ':', control characters or surrounding spaces.");
                if (input.Password is not { Length: >= 1 and <= MaxPasswordLength } password || password.Any(char.IsControl))
                    throw ProviderCredentialRequestException.Invalid(
                        $"credential.password must be 1-{MaxPasswordLength} characters without control characters.");
                return Basic(username, password);
            case ProviderCredentialKinds.Bearer:
                if (input.Username is not null || input.Password is not null || input.Headers is not null)
                    throw ProviderCredentialRequestException.Invalid("A bearer credential takes only a token.");
                if (!McpText.IsVisibleAscii(input.Token, MaxTokenLength))
                    throw ProviderCredentialRequestException.Invalid(
                        $"credential.token must be 1-{MaxTokenLength} printable ASCII characters without spaces.");
                return Bearer(input.Token!);
            case ProviderCredentialKinds.Headers:
                if (input.Username is not null || input.Password is not null || input.Token is not null)
                    throw ProviderCredentialRequestException.Invalid("A headers credential takes only headers.");
                if (input.Headers is not { Count: > 0 } headers)
                    throw ProviderCredentialRequestException.Invalid("A headers credential needs at least one header.");
                if (CredentialHeaders.Validate(headers, "provider", name => !IsRequestHeader(name)) is { } error)
                    throw ProviderCredentialRequestException.Invalid(error);
                return StaticHeaders(headers);
            default:
                throw ProviderCredentialRequestException.Invalid("credential.kind must be basic, bearer or headers with action replace.");
        }
    }

    // A content header (Content-Language, ...) cannot be a request header, so it could never be sent.
    private static bool IsRequestHeader(string name)
    {
        using var probe = new HttpRequestMessage();
        return probe.Headers.TryAddWithoutValidation(name, "x");
    }

    internal byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        kind = Kind,
        username = Username,
        password = Password,
        token = Token,
        headers = Headers
    });

    internal static ProviderCredential Deserialize(string kind, byte[] plaintext)
    {
        using var document = JsonDocument.Parse(plaintext);
        var root = document.RootElement;
        string? Text(string name) => root.GetProperty(name).ValueKind == JsonValueKind.Null ? null : root.GetProperty(name).GetString();
        if (Text("kind") != kind) throw new JsonException("The stored credential kind does not match its column.");
        return kind switch
        {
            ProviderCredentialKinds.Basic => Basic(Text("username")!, Text("password")!),
            ProviderCredentialKinds.Bearer => Bearer(Text("token")!),
            ProviderCredentialKinds.Headers => StaticHeaders(root.GetProperty("headers").EnumerateObject()
                .ToDictionary(header => header.Name, header => header.Value.GetString()!, StringComparer.Ordinal)),
            _ => throw new JsonException("Unknown provider credential kind.")
        };
    }

    public override string ToString() => $"ProviderCredential {{ Kind = {Kind}, [redacted] }}";
}

/// <summary>A write-only credential change from the API; omitted means keep.</summary>
internal sealed record ProviderCredentialInput(string? Action, string? Kind, string? Username, string? Password, string? Token,
    IReadOnlyDictionary<string, string>? Headers)
{
    public override string ToString() => $"ProviderCredentialInput {{ Action = {Action}, Kind = {Kind}, [redacted] }}";
}

/// <summary>What the API returns about a stored credential: never a password, token or header.</summary>
internal sealed record ProviderCredentialSummary(bool Configured, string Kind, string? Username)
{
    internal static readonly ProviderCredentialSummary None = new(false, ProviderCredentialKinds.None, null);
}

/// <summary>An API refusal of a credential change (400), or unavailable credential storage (503).</summary>
internal sealed class ProviderCredentialRequestException(int status, string? code, string message) : Exception(message)
{
    internal int Status { get; } = status;
    internal string? Code { get; } = code;

    internal static ProviderCredentialRequestException Invalid(string message) => new(StatusCodes.Status400BadRequest, null, message);

    internal IResult ToResult() => Code is null
        ? Results.BadRequest(new { error = Message })
        : Results.Json(new { error = Message, code = Code }, statusCode: Status);
}

/// <summary>A credential that exists but cannot be used now; the message names the reason and the fix, never a value.</summary>
internal sealed class ProviderCredentialUnavailableException(string message, string? statusDetail = null) : HttpRequestException(message)
{
    /// <summary>The wording for a provider status answer, which any account that may use the provider reads: fixed text,
    /// never the server's file paths or operating-system messages (those stay in <see cref="Exception.Message"/>).</summary>
    internal string StatusDetail { get; } = statusDetail ?? message;
}

/// <summary>A credential and the one origin (scheme, host, port) it may be sent to: its provider's current base URL.</summary>
internal sealed record ProviderCredentialBinding(ProviderCredential Credential, Uri Origin)
{
    internal bool Covers(Uri target) => ProviderHttp.SameOrigin(Origin, target);
}

internal interface IProviderCredentialSource
{
    /// <summary>The provider's credential and origin, or null when it has none.</summary>
    ValueTask<ProviderCredentialBinding?> ResolveAsync(Guid providerId, CancellationToken cancellationToken);
}

/// <summary>A credential change validated and encrypted before any row is written.</summary>
internal sealed record ProviderCredentialChange(string Kind, byte[]? Ciphertext)
{
    internal static readonly ProviderCredentialChange Remove = new(ProviderCredentialKinds.None, null);
}

/// <summary>
/// Stores and resolves shared HTTP provider credentials (<c>providers.credential_kind</c>, <c>credential_ciphertext</c>):
/// AES-256-GCM under the operator credential key, bound to the provider id and kind like MCP credentials. Resolution
/// is cached per provider: the server is the only writer and invalidates on every change, and an epoch keeps a read
/// that raced a change from caching the old value. Failures (no key, another key) are not cached.
/// </summary>
internal sealed class ProviderCredentialStore(IConfiguration configuration, CredentialProtector protector) : IProviderCredentialSource
{
    private const int MaximumCachedProviders = 1024;
    // Read where a credential is first resolved, not at construction: the provider HTTP clients that carry this
    // handler are built in hosts and tests with no database, and only a request that names a provider needs it.
    private string ConnectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly object gate = new();
    private readonly Dictionary<Guid, ProviderCredentialBinding?> cache = [];
    private readonly ConcurrentDictionary<Guid, ProviderCredentialBinding> drafts = new();
    private long epoch;

    private static string AssociatedData(Guid providerId, string kind) => $"harness:provider-credential:v1:{providerId:D}:{kind}";

    public async ValueTask<ProviderCredentialBinding?> ResolveAsync(Guid providerId, CancellationToken cancellationToken)
    {
        if (providerId == Guid.Empty) return null;
        if (drafts.TryGetValue(providerId, out var draft)) return draft;
        long observed;
        lock (gate)
        {
            if (cache.TryGetValue(providerId, out var cached)) return cached;
            observed = epoch;
        }
        var loaded = await LoadAsync(providerId, cancellationToken);
        lock (gate)
        {
            if (epoch == observed)
            {
                if (cache.Count >= MaximumCachedProviders) cache.Clear();
                cache[providerId] = loaded;
            }
        }
        return loaded;
    }

    /// <summary>Drops cached credentials after a provider's credential or base URL changed, or it was removed.</summary>
    internal void Invalidate(Guid providerId)
    {
        lock (gate)
        {
            epoch++;
            cache.Remove(providerId);
        }
    }

    private async Task<ProviderCredentialBinding?> LoadAsync(Guid providerId, CancellationToken cancellationToken)
    {
        string kind;
        byte[] ciphertext;
        Uri origin;
        await using (var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            SELECT credential_kind, credential_ciphertext, base_url FROM providers
            WHERE id=@id AND owner_user_id IS NULL AND credential_ciphertext IS NOT NULL AND base_url IS NOT NULL
            """, connection))
        {
            command.Parameters.AddWithValue("id", providerId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            (kind, ciphertext, origin) = (reader.GetString(0), reader.GetFieldValue<byte[]>(1), ProviderHttp.Origin(new Uri(reader.GetString(2))));
        }
        return new(Decrypt(providerId, kind, ciphertext), origin);
    }

    internal const string CredentialKeyUnavailableStatus =
        "The provider's credential cannot be used: the server's credential key is unavailable. An Administrator can find the cause in docs/configuration.md.";

    private ProviderCredential Decrypt(Guid providerId, string kind, byte[] ciphertext)
    {
        byte[] plaintext;
        try { plaintext = protector.Unprotect(ciphertext, AssociatedData(providerId, kind), ProviderCredential.MaxPlaintextBytes); }
        catch (CredentialProtectionException failure)
        {
            if (failure.Failure == CredentialProtectionFailure.Unavailable)
                throw new ProviderCredentialUnavailableException(
                    $"The provider's credential cannot be used. {failure.Message.TrimEnd('.')}. See docs/configuration.md.",
                    CredentialKeyUnavailableStatus);
            throw new ProviderCredentialUnavailableException(failure.Failure switch
            {
                CredentialProtectionFailure.KeyChanged => "The provider's credential was encrypted with a different credential key. An Administrator can enter it again in Settings → Providers.",
                _ => "The provider's credential could not be decrypted. An Administrator can enter it again in Settings → Providers."
            });
        }
        try { return ProviderCredential.Deserialize(kind, plaintext); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ProviderCredentialUnavailableException(
                "The provider's credential could not be read. An Administrator can enter it again in Settings → Providers.");
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>
    /// Lends a credential to an unsaved provider (model discovery) under a fresh id, for the lifetime of the lease.
    /// </summary>
    internal DraftLease Lend(ProviderCredentialBinding binding)
    {
        var id = Guid.NewGuid();
        drafts[id] = binding;
        return new(this, id);
    }

    internal sealed class DraftLease(ProviderCredentialStore store, Guid id) : IDisposable
    {
        internal Guid Id { get; } = id;
        public void Dispose() => store.drafts.TryRemove(Id, out _);
    }

    /// <summary>
    /// Validates an API credential change for provider <paramref name="providerId"/> and encrypts a replacement; null keeps the
    /// stored credential. A stored credential belongs to its base URL's origin: moving the provider to another origin needs
    /// the credential replaced or removed, so it is never sent somewhere new without the Administrator entering it again.
    /// </summary>
    internal ProviderCredentialChange? Prepare(Guid providerId, ProviderCredentialInput? input, bool takesCredential,
        string currentKind, Uri? currentBaseUrl, Uri? newBaseUrl)
    {
        var action = input?.Action ?? "keep";
        if (action is not ("keep" or "replace" or "remove"))
            throw ProviderCredentialRequestException.Invalid("credential.action must be keep, replace or remove.");
        if (action != "replace" && (input?.Kind is not null || input?.Username is not null || input?.Password is not null
            || input?.Token is not null || input?.Headers is not null))
            throw ProviderCredentialRequestException.Invalid("Credential values are accepted only with credential action replace.");
        if (!takesCredential)
        {
            if (action == "replace")
                throw ProviderCredentialRequestException.Invalid("Only HTTP providers take a credential.");
            return null;
        }
        if (action == "remove") return currentKind == ProviderCredentialKinds.None ? null : ProviderCredentialChange.Remove;
        if (action == "keep")
        {
            if (currentKind != ProviderCredentialKinds.None && currentBaseUrl is not null
                && (newBaseUrl is null || !ProviderHttp.SameOrigin(currentBaseUrl, newBaseUrl)))
                throw ProviderCredentialRequestException.Invalid(
                    "The base URL now points to another origin. Enter the credential again for it, or remove the credential.");
            return null;
        }
        var credential = ProviderCredential.FromInput(input!);
        return new(credential.Kind, Encrypt(providerId, credential));
    }

    /// <summary>Validates a model-discovery credential (an unsaved form) without storing it.</summary>
    internal async Task<ProviderCredentialBinding?> ForDiscoveryAsync(Guid? providerId, ProviderCredentialInput? input,
        bool takesCredential, Uri? baseUrl, CancellationToken cancellationToken)
    {
        var action = input?.Action ?? "keep";
        if (action is not ("keep" or "replace" or "remove"))
            throw ProviderCredentialRequestException.Invalid("credential.action must be keep, replace or remove.");
        if (action != "replace" && (input?.Kind is not null || input?.Username is not null || input?.Password is not null
            || input?.Token is not null || input?.Headers is not null))
            throw ProviderCredentialRequestException.Invalid("Credential values are accepted only with credential action replace.");
        if (!takesCredential)
        {
            if (action == "replace") throw ProviderCredentialRequestException.Invalid("Only HTTP providers take a credential.");
            return null;
        }
        if (baseUrl is null || action == "remove") return null;
        if (action == "replace") return new(ProviderCredential.FromInput(input!), ProviderHttp.Origin(baseUrl));
        // A kept credential is lent only to its own origin: discovery never sends it to a URL typed into the form.
        if (providerId is not { } id) return null;
        var stored = await ResolveAsync(id, cancellationToken);
        return stored is not null && stored.Covers(baseUrl) ? stored : null;
    }

    private byte[] Encrypt(Guid providerId, ProviderCredential credential)
    {
        var plaintext = credential.Serialize();
        try
        {
            if (!protector.Available(out var reason))
                throw new ProviderCredentialRequestException(StatusCodes.Status503ServiceUnavailable, "credential_storage_unavailable",
                    $"Provider credentials cannot be saved. {reason?.TrimEnd('.')}. See docs/configuration.md.");
            if (plaintext.Length > ProviderCredential.MaxPlaintextBytes)
                throw ProviderCredentialRequestException.Invalid("The credential is too large.");
            return protector.Protect(plaintext, AssociatedData(providerId, credential.Kind));
        }
        catch (CredentialProtectionException failure)
        {
            throw new ProviderCredentialRequestException(StatusCodes.Status503ServiceUnavailable, "credential_storage_unavailable",
                $"Provider credentials cannot be saved. {failure.Message}");
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>Writes a prepared change in the caller's transaction; the caller invalidates after commit.</summary>
    internal static async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid providerId,
        ProviderCredentialChange change, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE providers SET credential_kind=@kind, credential_ciphertext=@ciphertext WHERE id=@id AND owner_user_id IS NULL",
            connection, transaction);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("kind", change.Kind);
        command.Parameters.Add("ciphertext", NpgsqlDbType.Bytea).Value = (object?)change.Ciphertext ?? DBNull.Value;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Only a shared provider row stores a credential.");
    }

    /// <summary>The API's view of a stored credential: its kind, and the username of a basic one when it can be read.</summary>
    internal ProviderCredentialSummary Summarize(Guid providerId, string kind, byte[]? ciphertext)
    {
        if (kind == ProviderCredentialKinds.None || ciphertext is null) return ProviderCredentialSummary.None;
        if (kind != ProviderCredentialKinds.Basic) return new(true, kind, null);
        try { return new(true, kind, Decrypt(providerId, kind, ciphertext).Username); }
        catch (ProviderCredentialUnavailableException) { return new(true, kind, null); }
    }
}
