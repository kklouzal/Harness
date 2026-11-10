using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Harness.Storage;
using Microsoft.AspNetCore.Server.Kestrel.Core;

// The helper mounts Linux filesystems; it has no other platform.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Harness.StorageHelper;

/// <summary>
/// Entry point of the storage-mount helper container (docs/remote-storage.md). It listens only on
/// a Unix socket in a host directory shared with the Harness server (no network listener),
/// authenticates every request with a bearer token it generates at start, and performs only
/// validated mounts at <c>&lt;workspace root&gt;/users/&lt;owner-id&gt;/projects/&lt;project-id&gt;</c>,
/// and the rmdir of a purged owner's empty root-owned directories.
/// </summary>
internal static class StorageHelperHost
{
    internal const string CompatibilityProbeArgument = "--git-compatibility-probe";
    internal const string DefaultCredentialDirectory = "/run/harness-storage-helper/credentials";
    // Also reads the compatibility probe child's report, which this same instance wrote.
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == CompatibilityProbeArgument)
        {
            // Child mode, started by the helper through setpriv as the workspace user.
            Console.Out.Write(JsonSerializer.Serialize(GitCompatibilityProbe.Run(args[1]), Json));
            return 0;
        }
        if (args.Length != 0)
        {
            await Console.Error.WriteLineAsync($"usage: Harness.StorageHelper [{CompatibilityProbeArgument} <directory>]");
            return 64;
        }
        if (Native.EffectiveUserId != 0)
            throw new InvalidOperationException("The storage-mount helper must run as root (it mounts filesystems).");

        var workspaceRoot = RequiredAbsolute("HARNESS_STORAGE_WORKSPACE_ROOT", null);
        var socketPath = RequiredAbsolute("HARNESS_STORAGE_SOCKET", StorageHelperProtocol.DefaultSocketPath);
        var tokenPath = RequiredAbsolute("HARNESS_STORAGE_TOKEN", StorageHelperProtocol.DefaultTokenPath);
        var credentialDirectory = RequiredAbsolute("HARNESS_STORAGE_CREDENTIAL_DIRECTORY", DefaultCredentialDirectory);
        if (Path.GetDirectoryName(socketPath) != Path.GetDirectoryName(tokenPath))
            throw new InvalidOperationException("The helper socket and token must share one control directory.");
        // Sockets and files are created group-accessible at most; the client group is set below.
        Native.SetUmask(0x7); // 007

        var options = new StorageHelperOptions(workspaceRoot)
        {
            // Authoritative address policy (docs/remote-storage.md "Server addresses"). The node's own
            // addresses are derived from the helper's interfaces at each mount; peer-node addresses can
            // be listed here.
            DeniedNetworks = RemoteStorageAddressPolicy.ParseNetworks(
                Environment.GetEnvironmentVariable("HARNESS_STORAGE_DENIED_NETWORKS"), "HARNESS_STORAGE_DENIED_NETWORKS"),
            ConfiguredNodeAddresses = RemoteStorageAddressPolicy.ParseAddresses(
                Environment.GetEnvironmentVariable("HARNESS_STORAGE_NODE_ADDRESSES"), "HARNESS_STORAGE_NODE_ADDRESSES")
        };
        // The workspace root is the host's /srv/harness/workspaces (Bidirectional propagation).
        WorkspaceLayout.Secure(options);
        var token = PublishControlFiles(socketPath, tokenPath, RemoteStorageValidation.WorkspaceGid);
        var credentials = new CredentialFiles(credentialDirectory, requireRootOwnedTmpfs: true);
        await using var app = Build(options, new BoundedChildProcessRunner(TimeSpan.FromSeconds(2)), MountTable.Read,
            credentials, token, listen => listen.ListenUnixSocket(socketPath, socket => socket.Protocols = HttpProtocols.Http1));
        await app.StartAsync();
        Native.ChangeOwner(socketPath, 0, RemoteStorageValidation.WorkspaceGid);
        File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        app.Logger.LogInformation("Storage-mount helper protocol {Version} listening on {Socket}", StorageHelperProtocol.Version, socketPath);
        await app.WaitForShutdownAsync();
        return 0;
    }

    /// <summary>The HTTP surface; tests supply fake executables, mount tables and a TCP or socket listener.</summary>
    internal static WebApplication Build(StorageHelperOptions options, IChildProcessRunner runner,
        Func<IReadOnlyList<MountEntry>> readMountTable, CredentialFiles credentials, string token,
        Action<KestrelServerOptions> listen)
    {
        if (token.Length < StorageHelperProtocol.MinimumTokenLength)
            throw new InvalidOperationException("The helper control token is too short.");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = StorageHelperProtocol.MaximumRequestBytes;
            kestrel.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
            listen(kestrel);
        });
        var app = builder.Build();
        var manager = new MountManager(options, runner, readMountTable, credentials, app.Logger);
        var expected = Encoding.UTF8.GetBytes($"Bearer {token}");

        app.Use(async (context, next) =>
        {
            var supplied = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
            if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            try { await next(context); }
            catch (Exception failure) when (!context.Response.HasStarted && failure is not OperationCanceledException)
            {
                var (status, error) = failure switch
                {
                    RemoteStorageValidationException invalid => (400, new StorageHelperError(StorageHelperProtocol.InvalidRequest, invalid.Message, invalid.Field)),
                    StorageOperationException operation => (operation.Status, new StorageHelperError(operation.Code, operation.Message)),
                    Microsoft.AspNetCore.Http.BadHttpRequestException bad => (bad.StatusCode, new StorageHelperError(StorageHelperProtocol.InvalidRequest,
                        "The request is not a valid storage helper request.")),
                    JsonException => (400, new StorageHelperError(StorageHelperProtocol.InvalidRequest,
                        "The request body is not a valid storage helper request.")),
                    _ => (500, new StorageHelperError("internal_error", failure.Message))
                };
                if (status == 500) app.Logger.LogError(failure, "Storage helper request {Path} failed", context.Request.Path);
                context.Response.StatusCode = status;
                await context.Response.WriteAsJsonAsync(error, Json);
            }
        });

        app.MapGet("/v1/health", () => Results.Json(new StorageHelperHealth(StorageHelperProtocol.Version, "live"), Json));
        app.MapGet("/v1/mounts", () => Results.Json(manager.List(), Json));
        app.MapGet("/v1/owners/{ownerId}/mounts/{projectId}", async (string ownerId, string projectId, bool? probe, CancellationToken cancellationToken) =>
            Results.Json(await manager.StatusAsync(Canonical(ownerId, "ownerId"), Canonical(projectId, "projectId"), probe ?? true, cancellationToken), Json));
        app.MapPost("/v1/owners/{ownerId}/mounts/{projectId}", async (string ownerId, string projectId, HttpRequest request, CancellationToken cancellationToken) =>
        {
            var owner = Canonical(ownerId, "ownerId");
            var id = Canonical(projectId, "projectId");
            var body = await JsonSerializer.DeserializeAsync<StorageMountRequest>(request.Body, Json, cancellationToken)
                       ?? throw new JsonException("empty request");
            return Results.Json(await manager.MountAsync(owner, id, body, cancellationToken), Json);
        });
        app.MapPost("/v1/owners/{ownerId}/mounts/{projectId}/compatibility", async (string ownerId, string projectId, CancellationToken cancellationToken) =>
            Results.Json(await manager.CompatibilityAsync(Canonical(ownerId, "ownerId"), Canonical(projectId, "projectId"), cancellationToken), Json));
        app.MapDelete("/v1/owners/{ownerId}/mounts/{projectId}", async (string ownerId, string projectId, bool? force, bool? removeMountPoint, CancellationToken cancellationToken) =>
            Results.Json(await manager.UnmountAsync(Canonical(ownerId, "ownerId"), Canonical(projectId, "projectId"), force ?? false, removeMountPoint ?? false, cancellationToken), Json));
        app.MapPost("/v1/owners/{ownerId}/retire", (string ownerId) => Results.Json(manager.RetireOwner(Canonical(ownerId, "ownerId")), Json));
        return app;
    }

    private static Guid Canonical(string text, string field) =>
        Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty && id.ToString("D") == text
            ? id
            : throw new RemoteStorageValidationException(field, "Owner and project IDs must be canonical lowercase UUIDs.");

    private static string RequiredAbsolute(string variable, string? fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable) ?? fallback;
        if (string.IsNullOrEmpty(value) || !Path.IsPathFullyQualified(value) || value == "/")
            throw new InvalidOperationException($"{variable} must be an absolute path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

    // Control directory 0750 root:<client group>; token 0640 root:<client group>, replaced
    // atomically on every start so a restarted helper invalidates the previous token.
    private static string PublishControlFiles(string socketPath, string tokenPath, int clientGroup)
    {
        var directory = Path.GetDirectoryName(socketPath)!;
        if (Native.TryGetMetadata(directory) is not { IsDirectory: true })
            throw new InvalidOperationException($"Control directory {directory} must be an existing directory, not a link.");
        Native.ChangeOwner(directory, 0, clientGroup);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        if (File.Exists(socketPath) || Native.TryGetMetadata(socketPath) is not null) File.Delete(socketPath);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var temporary = Path.Combine(directory, $".token-{Guid.NewGuid():N}");
        using (var stream = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
            stream.Write(Encoding.ASCII.GetBytes(token + "\n"));
        Native.ChangeOwner(temporary, 0, clientGroup);
        File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        File.Move(temporary, tokenPath, overwrite: true);
        return token;
    }
}
