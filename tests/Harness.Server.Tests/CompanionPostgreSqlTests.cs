using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Enrollment, renewal, device authentication and removal through the real routes and PostgreSQL. The
// signer stands in for cert-manager and signs for real, so everything downstream sees true certificates.
public sealed class CompanionPostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private sealed class FakeSigner(CompanionTestPki pki) : ICompanionCertificateSigner
    {
        internal readonly object Gate = new();
        internal readonly List<string> Submissions = [];
        internal readonly List<string> Deleted = [];
        internal readonly Dictionary<string, string> Issued = new();
        internal bool Unavailable { get; set; }
        internal bool Hold { get; set; }
        internal TimeSpan? LeafLifetime { get; set; }
        internal DateTimeOffset? LeafNotBefore { get; set; }
        internal Func<Task>? BeforeIssue { get; set; }
        internal Func<byte[], string>? ChainOverride { get; set; }
        internal string? LastIssuer { get; private set; }

        public async Task<CompanionSigningResult> SubmitAsync(string requestName, byte[] csrDer, string issuerName, CancellationToken cancellationToken)
        {
            if (Unavailable) throw new HttpRequestException("cert-manager is down");
            lock (Gate)
            {
                Submissions.Add(requestName);
                LastIssuer = issuerName;
            }
            if (Hold) return new(CompanionSigningState.Pending, null, null);
            if (BeforeIssue is { } before) await before();
            lock (Gate)
            {
                if (!Issued.TryGetValue(requestName, out var chain))
                    Issued[requestName] = chain = ChainOverride?.Invoke(csrDer) ?? pki.SignChain(csrDer, LeafLifetime, LeafNotBefore);
                return new(CompanionSigningState.Issued, chain, null);
            }
        }

        public Task DeleteAsync(string requestName, CancellationToken cancellationToken)
        {
            lock (Gate) Deleted.Add(requestName);
            return Task.CompletedTask;
        }
    }

    private sealed class AdjustableTime : TimeProvider
    {
        internal TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required PrivatePostgresSchema Schema { get; init; }
        internal string ConnectionString => Schema.ConnectionString;
        internal readonly AdjustableTime Time = new();
        internal readonly CompanionTestPki Pki = new();
        internal readonly FakeSigner Signer;
        internal CurrentUser Owner = null!;
        internal DatabaseApplicationFactory Factory = null!;
        internal HttpClient Owners = null!;
        internal HttpClient Devices = null!;
        internal Guid InstanceId;
        internal CompanionDeviceRouter Router = null!;
        internal string PayloadRoot = null!;
        private string WorkspaceRoot => PayloadRoot + "-workspaces";
        private readonly List<IAsyncDisposable> _extra = [];
        private readonly List<Guid> _extraOwners = [];

        internal Fixture() => Signer = new FakeSigner(Pki);

        internal static async Task<Fixture> CreateAsync(PrivatePostgresSchema schema, bool withPayloads = true, bool kestrel = false)
        {
            var fixture = new Fixture { Schema = schema };
            await fixture.InitializeAsync(withPayloads, kestrel);
            return fixture;
        }

        private async Task InitializeAsync(bool withPayloads, bool kestrel)
        {
            Owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                ConnectionString, $"companion-{Guid.NewGuid():N}", "Companion test"));
            PayloadRoot = Path.Combine(Path.GetTempPath(), "harness-companion-tests-" + Guid.NewGuid().ToString("N"));
            if (withPayloads) WritePayloads();
            await using (var connection = new NpgsqlConnection(ConnectionString))
            {
                // Each test starts from a fresh instance; the record itself outlives every owner.
                await connection.OpenAsync();
                await using var reset = new NpgsqlCommand("DELETE FROM companion_instances", connection);
                await reset.ExecuteNonQueryAsync();
            }
            await Schema.GrantRuntimeAsync();
            Factory = NewFactory(Owner);
            if (kestrel) Factory.UseKestrel(0);
            Owners = Factory.CreateClient();
            Devices = kestrel ? new HttpClient { BaseAddress = Factory.ClientOptions.BaseAddress } : Factory.Server.CreateClient();
            Devices.DefaultRequestHeaders.Add(ApiProxyKeyGate.CompanionHeaderName, HarnessWebApplicationFactory.CompanionProxyKey);
            Router = Factory.Services.GetRequiredService<CompanionDeviceRouter>();
            var instances = Factory.Services.GetRequiredService<CompanionInstanceStore>();
            InstanceId = (await instances.GetInstanceAsync(CancellationToken.None)).InstanceId;
            await instances.SetManagedHostnameAsync("harness.example.test", CancellationToken.None);
            await instances.SetCompanionHostnameAsync("harness-companion.example.test", null, null, CancellationToken.None);
            Factory.Services.GetRequiredService<CompanionTrustView>().Publish(Pki.Bundle(InstanceId));
        }

        private DatabaseApplicationFactory NewFactory(CurrentUser user, bool noBrowserIdentity = false) =>
            new(Schema.RuntimeConnectionString, user, WorkspaceRoot, services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Time);
                services.RemoveAll<ICompanionCertificateSigner>();
                services.AddSingleton<ICompanionCertificateSigner>(Signer);
                services.RemoveAll<HttpsAutomationSettings>();
                services.AddSingleton(new HttpsAutomationSettings(
                    true, new Uri("https://kubernetes.invalid/"), "harness", "/token", "/ca.crt", "/public-ca.crt", "nginx", "172.16.8.17", "172.16.8.19"));
                services.RemoveAll<CompanionPayloadStore>();
                services.AddSingleton(sp => new CompanionPayloadStore(
                    new ConfigurationBuilder().AddInMemoryCollection(
                        [new KeyValuePair<string, string?>(CompanionPayloadStore.RootConfigurationKey, PayloadRoot)]).Build(),
                    sp.GetRequiredService<ILogger<CompanionPayloadStore>>()));
                if (noBrowserIdentity)
                {
                    // As in production: an account exists only inside a request that signed in as one.
                    services.RemoveAll<CurrentIdentity>();
                    services.AddScoped<CurrentIdentity>();
                }
            });

        // A second account on the same database and the same instance, signed in on its own host.
        internal async Task<SecondOwner> AddOwnerAsync()
        {
            var user = await TestDatabase.ProvisionAsync(ConnectionString, $"companion-other-{Guid.NewGuid():N}", "Other owner");
            _extraOwners.Add(user.Id);
            var factory = NewFactory(user);
            _extra.Add(factory);
            factory.Services.GetRequiredService<CompanionTrustView>().Publish(Pki.Bundle(InstanceId));
            return new(user, factory, factory.CreateClient());
        }

        // The machine routes as a device sees them: from here Devices reaches a host where no account can be signed in.
        internal DatabaseApplicationFactory UseMachineOnlyHost()
        {
            var factory = NewFactory(Owner, noBrowserIdentity: true);
            _extra.Add(factory);
            factory.Services.GetRequiredService<CompanionTrustView>().Publish(Pki.Bundle(InstanceId));
            Devices.Dispose();
            Devices = factory.Server.CreateClient();
            Devices.DefaultRequestHeaders.Add(ApiProxyKeyGate.CompanionHeaderName, HarnessWebApplicationFactory.CompanionProxyKey);
            return factory;
        }

        private void WritePayloads()
        {
            var directory = Path.Combine(PayloadRoot, "0.1.0+abcdef012345");
            Directory.CreateDirectory(directory);
            var payload = Encoding.ASCII.GetBytes("PREBUILT-COMPANION-BINARY" + new string('x', 1000));
            File.WriteAllBytes(Path.Combine(directory, "harness-companion-linux-x86_64"), payload);
            File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(new
            {
                schema = 1,
                version = "0.1.0+abcdef012345",
                protocol_min = 1,
                protocol_max = 1,
                launcher_contract = 1,
                payloads = new[]
                {
                    new
                    {
                        platform = "linux", arch = "x86_64", file = "harness-companion-linux-x86_64",
                        setup_file_name = "harness-companion-setup-0.1.0+abcdef012345-x86_64", format = "executable",
                        sha256 = Convert.ToHexStringLower(SHA256.HashData(payload)), size = (long)payload.Length,
                        os_minimum = "Ubuntu 26.04", desktop_backends = new[] { "kde-plasma-x11" }, browsers = new[] { "chrome" }
                    }
                }
            }));
        }

        // The test clients say HTTPS, as a signed-in browser's proxy does. This one came in over plain HTTP.
        internal HttpClient PlainHttpOwner()
        {
            var client = Factory.CreateClient();
            client.DefaultRequestHeaders.Remove(OwnerOriginGate.ForwardedProtoHeader);
            return client;
        }

        internal HttpRequestMessage HttpsOwner(HttpMethod method, string path) => new(method, path)
        {
            Headers = { { "X-Forwarded-Proto", "https" } }
        };

        internal async Task<(Guid EnrollmentId, Guid DeviceId)> CreateEnrollmentAsync(string platform = "linux", HttpClient? owner = null)
        {
            using var request = HttpsOwner(HttpMethod.Post, "/api/devices/enrollments");
            request.Content = JsonContent.Create(new { platform, architecture = "x86_64", delivery = "installer" });
            using var response = await (owner ?? Owners).SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (json.GetProperty("enrollmentId").GetGuid(), json.GetProperty("deviceId").GetGuid());
        }

        internal async Task<string> DownloadRegistrationAsync(Guid enrollmentId, HttpClient? owner = null)
        {
            using var request = HttpsOwner(HttpMethod.Get, $"/api/devices/enrollments/{enrollmentId}/registration");
            using var response = await (owner ?? Owners).SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return json.GetProperty("enrollment_secret").GetString()!;
        }

        internal sealed record Enrolled(Guid DeviceId, ECDsa Key, string LeafPem, string Serial);
        internal sealed record SecondOwner(CurrentUser User, DatabaseApplicationFactory Factory, HttpClient Client);

        internal object EnrollBody(Guid enrollmentId, Guid deviceId, Guid operationId, string secret, byte[] csr, Guid? instance = null) => new
        {
            instance_id = instance ?? InstanceId,
            device_id = deviceId,
            enrollment_id = enrollmentId,
            operation_id = operationId,
            enrollment_secret = secret,
            csr_der = CompanionCertificates.Base64Url(csr),
            hostname = "dev-01",
            platform = "linux",
            arch = "x86_64",
            os_version = "Ubuntu 26.04",
            version = "0.1.0+abcdef012345"
        };

        internal async Task<Enrolled> EnrollAsync(HttpClient? owner = null)
        {
            var (enrollmentId, deviceId) = await CreateEnrollmentAsync(owner: owner);
            var secret = await DownloadRegistrationAsync(enrollmentId, owner);
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var csr = CompanionTestPki.DeviceCsr(key, deviceId);
            using var response = await Devices.PostAsJsonAsync("/api/companion/enroll", EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), secret, csr));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            return new Enrolled(deviceId, key, json.GetProperty("certificate_chain_pem")[0].GetString()!, json.GetProperty("serial").GetString()!);
        }

        // Connects as a device and reads the welcome.
        internal static async Task<WebSocket> ConnectAsync(DatabaseApplicationFactory host, string leafPem, string serial, string hostname = "dev-01", bool agentStopped = false)
        {
            var client = host.Server.CreateWebSocketClient();
            client.ConfigureRequest = request =>
            {
                request.Headers[ApiProxyKeyGate.CompanionHeaderName] = HarnessWebApplicationFactory.CompanionProxyKey;
                request.Headers[CompanionClientAuthenticator.VerifyHeader] = "SUCCESS";
                request.Headers[CompanionClientAuthenticator.CertificateHeader] = Uri.EscapeDataString(leafPem);
            };
            var socket = await client.ConnectAsync(new Uri("ws://localhost/api/companion/connect"), Token);
            var hello = JsonSerializer.SerializeToNode(new CompanionHelloFrame(
                1, 1, hostname, "linux", "Ubuntu 26.04", "x86_64", "0.1.0+abcdef012345", ["process.start"],
                new CompanionDesktopReadiness(false, null, "no session"), [], serial,
                new CompanionTrustState(1, null, null, null), new CompanionServerCertSeen("ab", "2027-01-01T00:00:00Z"), agentStopped,
                new CompanionUpdateState("current", null, null), "/home/u", "https://harness-companion.example.test"), CompanionFrames.ReadOptions)!.AsObject();
            hello["type"] = "hello";
            await socket.SendAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), WebSocketMessageType.Text, true, Token);
            var buffer = new byte[64 * 1024];
            var received = await socket.ReceiveAsync(buffer.AsMemory(), Token);
            using var welcome = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
            Assert.Equal("welcome", welcome.RootElement.GetProperty("type").GetString());
            return socket;
        }

        internal Task SetAccountStateAsync(Guid owner, string state) => SqlAsync(this, "UPDATE users SET state=@state WHERE id=@owner", ("state", state), ("owner", owner));

        internal static void AddIdentity(HttpRequestMessage request, string leafPem, string verify = "SUCCESS")
        {
            request.Headers.Add(CompanionClientAuthenticator.VerifyHeader, verify);
            request.Headers.Add(CompanionClientAuthenticator.CertificateHeader, Uri.EscapeDataString(leafPem));
        }

        internal async Task<HttpResponseMessage> GetAuthenticatedAsync(string path, string leafPem, string verify = "SUCCESS")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            AddIdentity(request, leafPem, verify);
            return await Devices.SendAsync(request);
        }

        internal async Task<JsonElement> ChallengeAsync(Guid deviceId, Guid operationId, byte[] csr)
        {
            using var response = await Devices.PostAsJsonAsync("/api/companion/certificate-challenges", new
            {
                instance_id = InstanceId,
                device_id = deviceId,
                operation_id = operationId,
                csr_sha256 = CompanionCertificates.Hex(SHA256.HashData(csr))
            });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        internal static string SignProof(ECDsa key, JsonElement challenge, Dictionary<string, object?>? claimOverrides = null, Dictionary<string, object>? headerExtras = null)
        {
            var claims = new Dictionary<string, object?>
            {
                ["challenge_id"] = challenge.GetProperty("challenge_id").GetString(),
                ["nonce"] = challenge.GetProperty("nonce").GetString(),
                ["instance_id"] = challenge.GetProperty("instance_id").GetString(),
                ["device_id"] = challenge.GetProperty("device_id").GetString(),
                ["operation_id"] = challenge.GetProperty("operation_id").GetString(),
                ["aud"] = challenge.GetProperty("audience").GetString(),
                ["purpose"] = challenge.GetProperty("purpose").GetString(),
                ["csr_sha256"] = challenge.GetProperty("csr_sha256").GetString(),
                ["exp"] = challenge.GetProperty("expires_at").GetDateTimeOffset().ToUnixTimeSeconds()
            };
            foreach (var (name, value) in claimOverrides ?? []) claims[name] = value;
            var header = new Dictionary<string, object> { ["alg"] = "ES256", ["typ"] = "harness-device-renewal+jwt", ["kid"] = challenge.GetProperty("key_id").GetString()! };
            foreach (var (name, value) in headerExtras ?? []) header[name] = value;
            var signing = CompanionCertificates.Base64Url(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + CompanionCertificates.Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
            return signing + "." + CompanionCertificates.Base64Url(key.SignData(Encoding.ASCII.GetBytes(signing), HashAlgorithmName.SHA256));
        }

        internal Task<HttpResponseMessage> RenewAsync(Guid deviceId, Guid operationId, byte[] csr, string proof) =>
            Devices.PostAsJsonAsync("/api/companion/certificate-renewals", new
            {
                device_id = deviceId,
                operation_id = operationId,
                csr_der = CompanionCertificates.Base64Url(csr),
                proof
            });

        public async ValueTask DisposeAsync()
        {
            Owners?.Dispose();
            Devices?.Dispose();
            if (Factory is not null) await Factory.DisposeAsync();
            foreach (var factory in _extra) await factory.DisposeAsync();
            if (Directory.Exists(PayloadRoot)) Directory.Delete(PayloadRoot, recursive: true);
            if (Directory.Exists(WorkspaceRoot)) Directory.Delete(WorkspaceRoot, recursive: true);
            await PostgresTestSupport.DeleteUsers(ConnectionString, [Owner.Id, .. _extraOwners]);
            Pki.Dispose();
        }
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        Assert.Equal(code, document.RootElement.GetProperty("code").GetString());
        Assert.True(document.RootElement.TryGetProperty("message", out _));
        Assert.True(document.RootElement.TryGetProperty("retryable", out _));
    }

    private static async Task<T> Scalar<T>(Fixture fixture, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    [PostgreSqlFact]
    public async Task SupportReportsTheFeatureAndMissingPayloadsCleanly()
    {
        await using var fixture = await Fixture.CreateAsync(schema, withPayloads: false);
        var json = await fixture.Owners.GetFromJsonAsync<JsonElement>("/api/devices/support", TestContext.Current.CancellationToken);
        Assert.True(json.GetProperty("available").GetBoolean());
        // The origin gate admits an owner route only over HTTPS, so a request that got this far came in on it.
        Assert.True(json.GetProperty("https").GetBoolean());
        Assert.Equal("https://harness.example.test/", json.GetProperty("httpsUrl").GetString());
        Assert.Equal(0, json.GetProperty("targets").GetArrayLength());
        Assert.Equal("This Harness image carries no companion payloads.", json.GetProperty("payloadProblem").GetString());
        Assert.True(json.GetProperty("unsigned").GetBoolean());
        Assert.Equal(1, json.GetProperty("roots").GetArrayLength());
        using var request = fixture.HttpsOwner(HttpMethod.Post, "/api/devices/enrollments");
        request.Content = JsonContent.Create(new { platform = "linux", architecture = "x86_64", delivery = "installer" });
        using var response = await fixture.Owners.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // A51's setup-download case.
    [PostgreSqlFact]
    public async Task SetupMaterialIsRefusedOverPlainHttp()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var (enrollmentId, _) = await fixture.CreateEnrollmentAsync();
        using var plain = fixture.PlainHttpOwner();
        foreach (var path in new[] { $"/api/devices/enrollments/{enrollmentId}/setup", $"/api/devices/enrollments/{enrollmentId}/registration" })
        {
            using var response = await plain.GetAsync(path, TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("https_required", body, StringComparison.Ordinal);
        }
        using var create = await plain.PostAsJsonAsync("/api/devices/enrollments", new { platform = "linux", architecture = "x86_64", delivery = "installer" }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
    }

    // While the Ingress terminates TLS, the managed hostname in Host is the check.
    [PostgreSqlFact]
    public async Task TheManagedHostnameSatisfiesTheHttpsRuleWhileTheIngressExists()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/devices/enrollments")
        {
            Content = JsonContent.Create(new { platform = "linux", architecture = "x86_64", delivery = "installer" })
        };
        request.Headers.Host = "harness.example.test";
        using var response = await fixture.Owners.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // A02, sections 3.2 and 6.3: the same payload with no trailer, no secret and no enrollment.
    [PostgreSqlFact]
    public async Task TheGenericInstallerIsThePayloadWithNoTrailerAndComesOnlyOverHttps()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        const string path = "/api/devices/installers/linux/x86_64";
        using var request = fixture.HttpsOwner(HttpMethod.Get, path);
        using var response = await fixture.Owners.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal("harness-companion-setup-0.1.0+abcdef012345-x86_64-generic", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("PREBUILT-COMPANION-BINARY", Encoding.ASCII.GetString(bytes), StringComparison.Ordinal);
        Assert.DoesNotContain("HARNESS-SETUP-v1", Encoding.ASCII.GetString(bytes), StringComparison.Ordinal);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), response.Headers.GetValues("X-Harness-Setup-Sha256").Single());

        using var support = fixture.HttpsOwner(HttpMethod.Get, "/api/devices/support");
        using var supported = await fixture.Owners.SendAsync(support);
        var target = JsonDocument.Parse(await supported.Content.ReadAsStringAsync()).RootElement.GetProperty("targets")[0];
        Assert.Equal(path, target.GetProperty("genericInstallerPath").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), target.GetProperty("sha256").GetString());

        using var plain = fixture.PlainHttpOwner();
        using var refused = await plain.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("https_required", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        using var unknownRequest = fixture.HttpsOwner(HttpMethod.Get, "/api/devices/installers/windows/..%2F..%2Fsecret");
        using var unknown = await fixture.Owners.SendAsync(unknownRequest);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [PostgreSqlFact]
    public async Task EachSetupDownloadCarriesAFreshSecretAndRecordsTheDigestOfItsBytes()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var (enrollmentId, deviceId) = await fixture.CreateEnrollmentAsync();
        async Task<(byte[] Bytes, string Digest)> DownloadAsync()
        {
            using var request = fixture.HttpsOwner(HttpMethod.Get, $"/api/devices/enrollments/{enrollmentId}/setup");
            using var response = await fixture.Owners.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
            Assert.Equal("harness-companion-setup-0.1.0+abcdef012345-x86_64", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
            return (bytes, response.Headers.GetValues("X-Harness-Setup-Sha256").Single());
        }
        var first = await DownloadAsync();
        var second = await DownloadAsync();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(first.Bytes)), first.Digest);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(second.Bytes)), second.Digest);
        Assert.NotEqual(first.Digest, second.Digest);

        // Binary, JSON, big-endian length, JSON digest, magic.
        Assert.StartsWith("PREBUILT-COMPANION-BINARY", Encoding.ASCII.GetString(second.Bytes[..25]), StringComparison.Ordinal);
        Assert.Equal("HARNESS-SETUP-v1"u8.ToArray(), second.Bytes[^16..]);
        var length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(second.Bytes.AsSpan(second.Bytes.Length - 56, 8));
        var jsonBytes = second.Bytes[(second.Bytes.Length - 56 - length)..(second.Bytes.Length - 56)];
        Assert.Equal(SHA256.HashData(jsonBytes), second.Bytes[(second.Bytes.Length - 48)..(second.Bytes.Length - 16)]);
        var registration = JsonDocument.Parse(jsonBytes).RootElement;
        Assert.Equal(1, registration.GetProperty("schema").GetInt32());
        Assert.Equal(fixture.InstanceId, registration.GetProperty("instance_id").GetGuid());
        Assert.Equal(deviceId, registration.GetProperty("device_id").GetGuid());
        Assert.Equal(enrollmentId, registration.GetProperty("enrollment_id").GetGuid());
        Assert.Equal("https://harness.example.test", registration.GetProperty("harness_url").GetString());
        Assert.Equal("https://harness-companion.example.test", registration.GetProperty("companion_url").GetString());
        Assert.Equal("wss://harness-companion.example.test/api/companion/connect", registration.GetProperty("control_url").GetString());
        Assert.Equal(fixture.Pki.RootPem, registration.GetProperty("root_certificates_pem")[0].GetString());
        Assert.Equal(32, Convert.FromBase64String(registration.GetProperty("enrollment_secret").GetString()!.Replace('-', '+').Replace('_', '/') + "=").Length);

        // The stored form is a hash, and the digest is visible from any browser.
        Assert.Equal(second.Digest, await Scalar<string>(fixture, "SELECT setup_sha256 FROM companion_enrollments WHERE id=@id", ("id", enrollmentId)));
        var list = await fixture.Owners.GetFromJsonAsync<JsonElement>("/api/devices", TestContext.Current.CancellationToken);
        Assert.Equal(second.Digest, list.GetProperty("pending")[0].GetProperty("setupSha256").GetString());
        Assert.Equal(0, list.GetProperty("devices").GetArrayLength());
    }

    [PostgreSqlFact]
    public async Task EnrollmentRegistersOneDeviceAndTheSameOperationReturnsTheSameResult()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var (enrollmentId, deviceId) = await fixture.CreateEnrollmentAsync();
        var secret = await fixture.DownloadRegistrationAsync(enrollmentId);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = CompanionTestPki.DeviceCsr(key, deviceId);
        var operation = Guid.NewGuid();
        var body = fixture.EnrollBody(enrollmentId, deviceId, operation, secret, csr);
        using var first = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", body, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstJson = await first.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(2, firstJson.GetProperty("certificate_chain_pem").GetArrayLength());
        Assert.Equal(fixture.InstanceId, firstJson.GetProperty("instance_id").GetGuid());
        Assert.Equal(1, firstJson.GetProperty("trust_generation").GetInt32());
        Assert.Equal(1, firstJson.GetProperty("device_ca_generation").GetInt32());
        Assert.Equal("wss://harness-companion.example.test/api/companion/connect", firstJson.GetProperty("control_url").GetString());

        // A05/A04: a lost response is retried exactly, with no second issuance.
        using var retry = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", body, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var retryJson = await retry.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(firstJson.GetProperty("serial").GetString(), retryJson.GetProperty("serial").GetString());
        Assert.Single(fixture.Signer.Issued);
        Assert.Contains(CompanionEnrollmentService.RequestName(operation), fixture.Signer.Deleted);
        Assert.Equal(1, await Scalar<long>(fixture, "SELECT count(*) FROM companion_issuances WHERE device_id=@id", ("id", deviceId)));

        // A06: another key under the same enrollment, or another operation, is a conflict.
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cloned = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll",
            fixture.EnrollBody(enrollmentId, deviceId, operation, secret, CompanionTestPki.DeviceCsr(otherKey, deviceId)), TestContext.Current.CancellationToken);
        await AssertRefusedAsync(cloned, HttpStatusCode.Conflict, "enrollment_conflict");
        using var otherOperation = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll",
            fixture.EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), secret, csr), TestContext.Current.CancellationToken);
        await AssertRefusedAsync(otherOperation, HttpStatusCode.Conflict, "enrollment_conflict");

        // Setup material is refused once bound.
        using var redownload = fixture.HttpsOwner(HttpMethod.Get, $"/api/devices/enrollments/{enrollmentId}/registration");
        using var refused = await fixture.Owners.SendAsync(redownload, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        var list = await fixture.Owners.GetFromJsonAsync<JsonElement>("/api/devices", TestContext.Current.CancellationToken);
        var device = list.GetProperty("devices")[0];
        Assert.Equal(deviceId, device.GetProperty("id").GetGuid());
        Assert.Equal("active", device.GetProperty("state").GetString());
        Assert.Equal("dev-01", device.GetProperty("name").GetString());
        Assert.Equal("dev-01", device.GetProperty("nodeLabel").GetString());
        Assert.False(device.GetProperty("online").GetBoolean());
        Assert.Equal(firstJson.GetProperty("serial").GetString(), device.GetProperty("certificate").GetProperty("serial").GetString());
    }

    [PostgreSqlFact]
    public async Task EnrollmentRefusals()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var (enrollmentId, deviceId) = await fixture.CreateEnrollmentAsync();
        var secret = await fixture.DownloadRegistrationAsync(enrollmentId);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = CompanionTestPki.DeviceCsr(key, deviceId);
        async Task Refused(object body, HttpStatusCode status, string code)
        {
            using var response = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", body);
            await AssertRefusedAsync(response, status, code);
        }
        await Refused(fixture.EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), secret, csr, Guid.NewGuid()), HttpStatusCode.BadRequest, "wrong_instance");
        await Refused(fixture.EnrollBody(Guid.NewGuid(), deviceId, Guid.NewGuid(), secret, csr), HttpStatusCode.BadRequest, "setup_invalid");
        var wrongSecret = CompanionCertificates.Base64Url(RandomNumberGenerator.GetBytes(32));
        await Refused(fixture.EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), wrongSecret, csr), HttpStatusCode.Conflict, "enrollment_conflict");
        await Refused(fixture.EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), "short", csr), HttpStatusCode.BadRequest, "setup_invalid");
        // A18 through the route: refused before the signer ever sees it.
        var extraSan = CompanionTestPki.Csr(key, $"CN=harness-device-{deviceId:D}", request =>
            request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{deviceId:D}", "urn:uuid:" + Guid.NewGuid())));
        await Refused(fixture.EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), secret, extraSan), HttpStatusCode.BadRequest, "setup_invalid");
        Assert.Empty(fixture.Signer.Submissions);
        using var missingField = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", new { instance_id = fixture.InstanceId }, TestContext.Current.CancellationToken);
        await AssertRefusedAsync(missingField, HttpStatusCode.BadRequest, "setup_invalid");
        Assert.Equal(0L, await Scalar<long>(fixture, "SELECT count(*) FROM companion_issuances WHERE device_id=@id", ("id", deviceId)));
    }

    // A05: expiry before binding refuses; expiry during a bound operation does not strand it.
    [PostgreSqlFact]
    public async Task AnExpiredUnboundSecretIsRefusedButABoundOperationFinishesAfterExpiry()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var (unboundId, unboundDevice) = await fixture.CreateEnrollmentAsync();
        var unboundSecret = await fixture.DownloadRegistrationAsync(unboundId);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Scalar<object>(fixture, "UPDATE companion_enrollments SET expires_at = clock_timestamp() - interval '1 hour' WHERE id=@id RETURNING 1", ("id", unboundId));
        using var expired = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll",
            fixture.EnrollBody(unboundId, unboundDevice, Guid.NewGuid(), unboundSecret, CompanionTestPki.DeviceCsr(key, unboundDevice)), TestContext.Current.CancellationToken);
        await AssertRefusedAsync(expired, HttpStatusCode.Gone, "setup_expired");
        using var download = fixture.HttpsOwner(HttpMethod.Get, $"/api/devices/enrollments/{unboundId}/registration");
        using var refusedDownload = await fixture.Owners.SendAsync(download, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Gone, refusedDownload.StatusCode);

        var (boundId, boundDevice) = await fixture.CreateEnrollmentAsync();
        var boundSecret = await fixture.DownloadRegistrationAsync(boundId);
        using var boundKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = CompanionTestPki.DeviceCsr(boundKey, boundDevice);
        var operation = Guid.NewGuid();
        var body = fixture.EnrollBody(boundId, boundDevice, operation, boundSecret, csr);
        // A crash after binding: cert-manager never answered, and the deadline then passed.
        fixture.Signer.Unavailable = true;
        using var pending = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", body, TestContext.Current.CancellationToken);
        await AssertRefusedAsync(pending, HttpStatusCode.ServiceUnavailable, "issuance_pending");
        await Scalar<object>(fixture, "UPDATE companion_enrollments SET expires_at = clock_timestamp() - interval '1 hour' WHERE id=@id RETURNING 1", ("id", boundId));
        fixture.Signer.Unavailable = false;
        using var finished = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", body, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
    }

    // A21: cert-manager unavailable: issuance_pending is retried, then completes after return.
    [PostgreSqlFact]
    public async Task IssuancePendingIsRetryableAndLeavesTheOperationOpen()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        var operation = Guid.NewGuid();
        var challenge = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);

        fixture.Signer.Unavailable = true;
        using var pending = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, Fixture.SignProof(key, challenge));
        await AssertRefusedAsync(pending, HttpStatusCode.ServiceUnavailable, "issuance_pending");
        var body = await pending.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.True(body.GetProperty("retryable").GetBoolean());
        Assert.Equal(5, body.GetProperty("retry_after_seconds").GetInt32());
        // An existing connection's identity is unaffected.
        using var authenticated = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);

        fixture.Signer.Unavailable = false;
        // A fresh challenge for the same operation retrieves the result: the old one was consumed.
        var fresh = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        using var renewed = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, Fixture.SignProof(key, fresh));
        Assert.True(renewed.StatusCode == HttpStatusCode.OK, await renewed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [PostgreSqlFact]
    public async Task RenewalIssuesFromTheRegisteredKeyAndALostResponseRetrievesTheSameResult()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        var operation = Guid.NewGuid();
        var challenge = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        Assert.Equal("renew-device-certificate", challenge.GetProperty("purpose").GetString());
        Assert.Equal("https://harness-companion.example.test/api/companion/certificate-renewals", challenge.GetProperty("audience").GetString());
        Assert.Equal(CompanionCertificates.KeyId(SHA256.HashData(key.ExportSubjectPublicKeyInfo())), challenge.GetProperty("key_id").GetString());
        var expires = challenge.GetProperty("expires_at").GetDateTimeOffset();
        Assert.InRange(expires, DateTimeOffset.UtcNow.AddSeconds(100), DateTimeOffset.UtcNow.AddSeconds(121));

        using var renewed = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, Fixture.SignProof(key, challenge));
        Assert.True(renewed.StatusCode == HttpStatusCode.OK, await renewed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var json = await renewed.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var serial = json.GetProperty("serial").GetString()!;
        Assert.NotEqual(enrolled.Serial, serial);

        var fresh = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        using var retrieved = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, Fixture.SignProof(key, fresh));
        Assert.True(retrieved.StatusCode == HttpStatusCode.OK, await retrieved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(serial, (await retrieved.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("serial").GetString());

        // Both leaves still connect: renewal does not invalidate the previous one before it expires.
        using var oldLeaf = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        Assert.Equal(HttpStatusCode.OK, oldLeaf.StatusCode);
        using var newLeaf = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", json.GetProperty("certificate_chain_pem")[0].GetString()!);
        Assert.Equal(HttpStatusCode.OK, newLeaf.StatusCode);
    }

    // A16: every proof substitution, and replay.
    [PostgreSqlFact]
    public async Task RenewalProofRefusals()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        var operation = Guid.NewGuid();

        async Task Refused(Func<JsonElement, string> proof, string code, byte[]? submittedCsr = null, Guid? submittedOperation = null)
        {
            var challenge = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
            using var response = await fixture.RenewAsync(enrolled.DeviceId, submittedOperation ?? operation, submittedCsr ?? csr, proof(challenge));
            await AssertRefusedAsync(response, HttpStatusCode.BadRequest, code);
            // Refused proofs consume nothing; these outstanding challenges would reach the bound.
            await Scalar<object>(fixture, "DELETE FROM companion_renewal_challenges WHERE device_id=@id RETURNING 1", ("id", enrolled.DeviceId));
        }
        string Tampered(JsonElement challenge, string claim, object? value) =>
            Fixture.SignProof(key, challenge, new Dictionary<string, object?> { [claim] = value });

        await Refused(c => Tampered(c, "nonce", CompanionCertificates.Base64Url(RandomNumberGenerator.GetBytes(32))), "proof_invalid");
        await Refused(c => Tampered(c, "aud", "https://attacker.example/api/companion/certificate-renewals"), "proof_invalid");
        await Refused(c => Tampered(c, "purpose", "something-else"), "proof_invalid");
        await Refused(c => Tampered(c, "csr_sha256", new string('0', 64)), "proof_invalid");
        await Refused(c => Tampered(c, "instance_id", Guid.NewGuid().ToString("D")), "proof_invalid");
        await Refused(c => Tampered(c, "device_id", Guid.NewGuid().ToString("D")), "proof_invalid");
        await Refused(c => Tampered(c, "operation_id", Guid.NewGuid().ToString("D")), "proof_invalid");
        await Refused(c => Tampered(c, "exp", 4102444800L), "proof_invalid");
        await Refused(c => Tampered(c, "challenge_id", Guid.NewGuid().ToString("D")), "proof_invalid");

        // A wrong key cannot sign, even with a matching kid.
        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Refused(c => Fixture.SignProof(attacker, c), "proof_invalid");
        // Caller-supplied key material and other forbidden headers.
        await Refused(c => Fixture.SignProof(key, c, headerExtras: new() { ["jku"] = "https://attacker.example/keys" }), "proof_invalid");
        await Refused(c => Fixture.SignProof(key, c, headerExtras: new() { ["x5c"] = new[] { "AAAA" } }), "proof_invalid");
        await Refused(c => Fixture.SignProof(key, c, headerExtras: new() { ["jwk"] = new { kty = "EC" } }), "proof_invalid");
        await Refused(c => Fixture.SignProof(key, c, headerExtras: new() { ["crit"] = new[] { "x" } }), "proof_invalid");
        // A wrong typ, alg none, garbage and an oversized proof.
        await Refused(c => Fixture.SignProof(key, c, headerExtras: new() { ["typ"] = "JWT" }), "proof_invalid");
        await Refused(c => Fixture.SignProof(key, c, headerExtras: new() { ["kid"] = new string('0', 64) }), "proof_invalid");
        await Refused(_ =>
        {
            var header = CompanionCertificates.Base64Url("{\"alg\":\"none\",\"typ\":\"harness-device-renewal+jwt\"}"u8);
            return header + "." + CompanionCertificates.Base64Url("{}"u8) + ".";
        }, "proof_invalid");
        await Refused(_ => "not.a.jws", "proof_invalid");
        await Refused(_ => new string('a', 9000), "proof_invalid");

        // Substituted CSR bytes under a valid proof for another digest.
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Refused(c => Fixture.SignProof(key, c), "certificate_invalid", submittedCsr: CompanionTestPki.DeviceCsr(other, enrolled.DeviceId));
        // The proof for one operation submitted under another.
        await Refused(c => Fixture.SignProof(key, c), "proof_invalid", submittedOperation: Guid.NewGuid());

        // A correctly proven CSR whose key is not the registered one.
        var stranger = CompanionTestPki.DeviceCsr(other, enrolled.DeviceId);
        var strangerOperation = Guid.NewGuid();
        var strangerChallenge = await fixture.ChallengeAsync(enrolled.DeviceId, strangerOperation, stranger);
        using var keySwap = await fixture.RenewAsync(enrolled.DeviceId, strangerOperation, stranger, Fixture.SignProof(key, strangerChallenge));
        await AssertRefusedAsync(keySwap, HttpStatusCode.BadRequest, "certificate_invalid");

        // Replay: the same proof twice.
        var valid = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        var proofText = Fixture.SignProof(key, valid);
        using var first = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, proofText);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var replay = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, proofText);
        await AssertRefusedAsync(replay, HttpStatusCode.BadRequest, "proof_invalid");

        // A changed CSR under the same operation is a conflict at the challenge already.
        var changed = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        using var conflict = await fixture.Devices.PostAsJsonAsync("/api/companion/certificate-challenges", new
        {
            instance_id = fixture.InstanceId,
            device_id = enrolled.DeviceId,
            operation_id = operation,
            csr_sha256 = CompanionCertificates.Hex(SHA256.HashData(changed))
        }, TestContext.Current.CancellationToken);
        await AssertRefusedAsync(conflict, HttpStatusCode.Conflict, "renewal_conflict");
    }

    [PostgreSqlFact]
    public async Task AnExpiredChallengeIsRefusedWithItsOwnCode()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        var operation = Guid.NewGuid();
        var challenge = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        var proof = Fixture.SignProof(key, challenge);
        fixture.Time.Offset = CompanionEnrollmentService.ChallengeLifetime + TimeSpan.FromSeconds(1);
        using var response = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, proof);
        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "challenge_expired");
        Assert.Equal(0L, await Scalar<long>(fixture, "SELECT count(*) FROM companion_issuances WHERE operation_id=@id", ("id", operation)));
    }

    [PostgreSqlFact]
    public async Task ChallengesAreBoundedPerDeviceAndAcceptOnlyAKnownInstance()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        for (var index = 0; index < CompanionDeviceStore.MaxOutstandingChallengesPerDevice; index++)
            await fixture.ChallengeAsync(enrolled.DeviceId, Guid.NewGuid(), csr);
        var body = new
        {
            instance_id = fixture.InstanceId,
            device_id = enrolled.DeviceId,
            operation_id = Guid.NewGuid(),
            csr_sha256 = CompanionCertificates.Hex(SHA256.HashData(csr))
        };
        using var limited = await fixture.Devices.PostAsJsonAsync("/api/companion/certificate-challenges", body, TestContext.Current.CancellationToken);
        await AssertRefusedAsync(limited, HttpStatusCode.TooManyRequests, "overload");
        using var foreign = await fixture.Devices.PostAsJsonAsync("/api/companion/certificate-challenges", new
        {
            instance_id = Guid.NewGuid(),
            device_id = enrolled.DeviceId,
            operation_id = Guid.NewGuid(),
            csr_sha256 = CompanionCertificates.Hex(SHA256.HashData(csr))
        }, TestContext.Current.CancellationToken);
        await AssertRefusedAsync(foreign, HttpStatusCode.BadRequest, "wrong_instance");
        using var unknown = await fixture.Devices.PostAsJsonAsync("/api/companion/certificate-challenges", new
        {
            instance_id = fixture.InstanceId,
            device_id = Guid.NewGuid(),
            operation_id = Guid.NewGuid(),
            csr_sha256 = CompanionCertificates.Hex(SHA256.HashData(csr))
        }, TestContext.Current.CancellationToken);
        await AssertRefusedAsync(unknown, HttpStatusCode.NotFound, "registration_required");
    }

    // A17: a removal racing an issuance cannot revive the device.
    [PostgreSqlFact]
    public async Task RevocationDuringEnrollmentAndRenewalPreventsRevival()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var (enrollmentId, deviceId) = await fixture.CreateEnrollmentAsync();
        var secret = await fixture.DownloadRegistrationAsync(enrollmentId);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        fixture.Signer.BeforeIssue = async () =>
        {
            using var removed = await fixture.Owners.DeleteAsync($"/api/devices/{deviceId}");
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        };
        using var racing = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll",
            fixture.EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), secret, CompanionTestPki.DeviceCsr(key, deviceId)), TestContext.Current.CancellationToken);
        await AssertRefusedAsync(racing, HttpStatusCode.Forbidden, "registration_removed");
        fixture.Signer.BeforeIssue = null;
        Assert.Equal("revoked", await Scalar<string>(fixture, "SELECT state FROM companion_devices WHERE id=@id", ("id", deviceId)));

        var enrolled = await fixture.EnrollAsync();
        using var enrolledKey = enrolled.Key;
        var csr = CompanionTestPki.DeviceCsr(enrolledKey, enrolled.DeviceId);
        var operation = Guid.NewGuid();
        var challenge = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        fixture.Signer.BeforeIssue = async () =>
        {
            using var removed = await fixture.Owners.DeleteAsync($"/api/devices/{enrolled.DeviceId}");
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        };
        using var renew = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, Fixture.SignProof(enrolledKey, challenge));
        await AssertRefusedAsync(renew, HttpStatusCode.Forbidden, "registration_removed");
        fixture.Signer.BeforeIssue = null;
        using var after = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        await AssertRefusedAsync(after, HttpStatusCode.Forbidden, "registration_removed");
    }

    // Section 18.2, every step that does not need a live socket.
    [PostgreSqlFact]
    public async Task RemovalLeavesATombstoneAndDeniesEverything()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var (pendingEnrollment, pendingDevice) = await fixture.CreateEnrollmentAsync();
        var pendingSecret = await fixture.DownloadRegistrationAsync(pendingEnrollment);

        using var removed = await fixture.Owners.DeleteAsync($"/api/devices/{enrolled.DeviceId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var removedPending = await fixture.Owners.DeleteAsync($"/api/devices/{pendingDevice}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, removedPending.StatusCode);
        using var missing = await fixture.Owners.DeleteAsync($"/api/devices/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // Tombstones are kept, and hidden unless asked for.
        var visible = await fixture.Owners.GetFromJsonAsync<JsonElement>("/api/devices", TestContext.Current.CancellationToken);
        Assert.Equal(0, visible.GetProperty("devices").GetArrayLength());
        var all = await fixture.Owners.GetFromJsonAsync<JsonElement>("/api/devices?includeRevoked=true", TestContext.Current.CancellationToken);
        Assert.Equal("revoked", Assert.Single(all.GetProperty("devices").EnumerateArray(), d => d.GetProperty("id").GetGuid() == enrolled.DeviceId).GetProperty("state").GetString());

        // Reconnect, updates and trust repair under the old certificate.
        using var connect = await fixture.GetAuthenticatedAsync("/api/companion/connect", enrolled.LeafPem);
        await AssertRefusedAsync(connect, HttpStatusCode.Forbidden, "registration_removed");
        using var manifest = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        await AssertRefusedAsync(manifest, HttpStatusCode.Forbidden, "registration_removed");
        // Renewal and recovery.
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        using var challenge = await fixture.Devices.PostAsJsonAsync("/api/companion/certificate-challenges", new
        {
            instance_id = fixture.InstanceId,
            device_id = enrolled.DeviceId,
            operation_id = Guid.NewGuid(),
            csr_sha256 = CompanionCertificates.Hex(SHA256.HashData(csr))
        }, TestContext.Current.CancellationToken);
        await AssertRefusedAsync(challenge, HttpStatusCode.Forbidden, "registration_removed");
        // Unused setup material for that identity.
        using var enrollRetry = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll",
            fixture.EnrollBody(pendingEnrollment, pendingDevice, Guid.NewGuid(), pendingSecret, CompanionTestPki.DeviceCsr(key, pendingDevice)), TestContext.Current.CancellationToken);
        await AssertRefusedAsync(enrollRetry, HttpStatusCode.Forbidden, "enrollment_revoked");
        using var request = fixture.HttpsOwner(HttpMethod.Get, $"/api/devices/enrollments/{pendingEnrollment}/registration");
        using var download = await fixture.Owners.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
    }

    // A09: every leaf that must not pass, before any upgrade.
    [PostgreSqlFact]
    public async Task DeviceAuthenticationRefusals()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        const string Route = "/api/companion/connect";

        // Proxy's verdict, and what it forwards.
        using (var none = await fixture.GetAuthenticatedAsync(Route, enrolled.LeafPem, "NONE"))
            await AssertRefusedAsync(none, HttpStatusCode.BadRequest, "certificate_invalid");
        using (var failed = await fixture.GetAuthenticatedAsync(Route, enrolled.LeafPem, "FAILED:certificate has expired"))
            await AssertRefusedAsync(failed, HttpStatusCode.BadRequest, "certificate_invalid");
        using (var absent = await fixture.Devices.GetAsync(Route, TestContext.Current.CancellationToken))
            await AssertRefusedAsync(absent, HttpStatusCode.BadRequest, "certificate_invalid");
        using (var garbage = await fixture.GetAuthenticatedAsync(Route, "not a certificate"))
            await AssertRefusedAsync(garbage, HttpStatusCode.BadRequest, "certificate_invalid");

        string Leaf(string chain) => chain[..(chain.IndexOf("-----END CERTIFICATE-----", StringComparison.Ordinal) + 25)] + "\n";
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);

        // A foreign CA.
        using var foreign = new CompanionTestPki("CN=Foreign Root", "CN=Foreign Device CA");
        using (var response = await fixture.GetAuthenticatedAsync(Route, Leaf(foreign.SignChain(csr))))
            await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "certificate_invalid");
        // A leaf issued directly by the accepted root.
        using (var response = await fixture.GetAuthenticatedAsync(Route, Leaf(fixture.Pki.SignChain(csr, issuer: fixture.Pki.Root, issuerKey: fixture.Pki.RootKey))))
            await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "certificate_invalid");
        // Expired, and not yet valid.
        var expired = Leaf(fixture.Pki.SignChain(csr, TimeSpan.FromMinutes(1), DateTimeOffset.UtcNow.AddHours(-2)));
        using (var response = await fixture.GetAuthenticatedAsync(Route, expired))
            await AssertRefusedAsync(response, HttpStatusCode.Unauthorized, "certificate_expired");
        // Correct issuer and key, but the serial is not in the issuance records: newer than a restored database.
        using (var response = await fixture.GetAuthenticatedAsync(Route, Leaf(fixture.Pki.SignChain(csr))))
            await AssertRefusedAsync(response, HttpStatusCode.NotFound, "registration_required");
        // A key that is not the registered one, on an otherwise valid leaf.
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using (var response = await fixture.GetAuthenticatedAsync(Route, Leaf(fixture.Pki.SignChain(CompanionTestPki.DeviceCsr(otherKey, enrolled.DeviceId)))))
            await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "certificate_invalid");
        // An unknown device, and an ambiguous device SAN.
        using (var response = await fixture.GetAuthenticatedAsync(Route, Leaf(fixture.Pki.SignChain(CompanionTestPki.DeviceCsr(otherKey, Guid.NewGuid())))))
            await AssertRefusedAsync(response, HttpStatusCode.NotFound, "registration_required");
        var ambiguous = CompanionTestPki.Csr(key, "CN=x", request => request.CertificateExtensions.Add(
            CompanionTestPki.UriSan($"urn:uuid:{enrolled.DeviceId:D}", $"urn:uuid:{Guid.NewGuid():D}")));
        using (var response = await fixture.GetAuthenticatedAsync(Route, Leaf(fixture.Pki.SignChain(ambiguous))))
            await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "certificate_invalid");
        // The right leaf, but no WebSocket upgrade.
        using (var response = await fixture.GetAuthenticatedAsync(Route, enrolled.LeafPem))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [PostgreSqlFact]
    public async Task TheRealConnectRouteAdmitsAVerifiedDeviceAndAWelcomeFollowsHello()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var client = fixture.Factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers[ApiProxyKeyGate.CompanionHeaderName] = HarnessWebApplicationFactory.CompanionProxyKey;
            request.Headers[CompanionClientAuthenticator.VerifyHeader] = "SUCCESS";
            request.Headers[CompanionClientAuthenticator.CertificateHeader] = Uri.EscapeDataString(enrolled.LeafPem);
        };
        using var socket = await client.ConnectAsync(new Uri("ws://localhost/api/Companion/connect"), TestContext.Current.CancellationToken);
        var hello = JsonSerializer.SerializeToNode(new CompanionHelloFrame(
            1, 1, "dev-01-renamed", "linux", "Ubuntu 26.04", "x86_64", "0.0.9+old", ["process.start"],
            new CompanionDesktopReadiness(true, "x11", null), [new CompanionShell("bash", "/bin/bash")], enrolled.Serial,
            new CompanionTrustState(1, null, null, null), new CompanionServerCertSeen("abcd", "2027-01-01T00:00:00Z"), false,
            new CompanionUpdateState("idle", null, null), "/home/u", "https://harness-companion.example.test"), CompanionFrames.ReadOptions)!.AsObject();
        hello["type"] = "hello";
        await socket.SendAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        var buffer = new byte[64 * 1024];
        var received = await socket.ReceiveAsync(buffer.AsMemory(), TestContext.Current.CancellationToken);
        using var welcome = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
        Assert.Equal("welcome", welcome.RootElement.GetProperty("type").GetString());
        Assert.Equal("https://harness-companion.example.test", welcome.RootElement.GetProperty("companion_url").GetString());
        // A new version is offered because the device reported a different one.
        Assert.Equal("0.1.0+abcdef012345", welcome.RootElement.GetProperty("update").GetProperty("version").GetString());
        Assert.True(fixture.Router.IsOnline(enrolled.DeviceId));

        var row = await fixture.Factory.Services.GetRequiredService<CompanionDeviceStore>().GetDeviceAsync(fixture.Owner.Id, enrolled.DeviceId, TestContext.Current.CancellationToken);
        Assert.Equal("dev-01-renamed", row!.Hostname);
        Assert.Equal("https://harness-companion.example.test", row.CompanionUrlAck);
        Assert.Equal("abcd", row.ServerCertSerial);
        Assert.NotNull(row.LastSeenAt);

        // Removal closes the live session from the owner side.
        using var removed = await fixture.Owners.DeleteAsync($"/api/devices/{enrolled.DeviceId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        string? code = null;
        while (socket.State == WebSocketState.Open)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(), TestContext.Current.CancellationToken);
            if (frame.MessageType != WebSocketMessageType.Text) break;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
            if (document.RootElement.GetProperty("type").GetString() == "refused")
                code = document.RootElement.GetProperty("code").GetString();
        }
        Assert.Equal("registration_removed", code);
    }

    // On Kestrel rather than TestServer's own WebSocket feature, so the scoped UseWebSockets is what upgrades.
    [PostgreSqlFact]
    public async Task ARealHttpConnectionUpgradesThroughTheScopedMiddlewareAndOwnerRoutesDoNot()
    {
        await using var fixture = await Fixture.CreateAsync(schema, kestrel: true);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var baseAddress = fixture.Factory.ClientOptions.BaseAddress;
        var target = new UriBuilder(baseAddress) { Scheme = "ws", Path = "/api/companion/connect" }.Uri;
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(ApiProxyKeyGate.CompanionHeaderName, HarnessWebApplicationFactory.CompanionProxyKey);
        socket.Options.SetRequestHeader(CompanionClientAuthenticator.VerifyHeader, "SUCCESS");
        socket.Options.SetRequestHeader(CompanionClientAuthenticator.CertificateHeader, Uri.EscapeDataString(enrolled.LeafPem));
        await socket.ConnectAsync(target, TestContext.Current.CancellationToken);
        var hello = JsonSerializer.SerializeToNode(new CompanionHelloFrame(
            1, 1, "dev-01", "linux", "Ubuntu 26.04", "x86_64", "0.1.0+abcdef012345", [],
            new CompanionDesktopReadiness(false, null, "no session"), [], enrolled.Serial,
            new CompanionTrustState(1, null, null, null), new CompanionServerCertSeen("ab", "2027-01-01T00:00:00Z"), false,
            new CompanionUpdateState("current", null, null), "/home/u", "https://harness-companion.example.test"), CompanionFrames.ReadOptions)!.AsObject();
        hello["type"] = "hello";
        await socket.SendAsync(Encoding.UTF8.GetBytes(hello.ToJsonString()), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        var buffer = new byte[64 * 1024];
        var received = await socket.ReceiveAsync(buffer.AsMemory(), TestContext.Current.CancellationToken);
        using var welcome = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
        Assert.Equal("welcome", welcome.RootElement.GetProperty("type").GetString());
        // The device is current, so nothing is offered.
        Assert.False(welcome.RootElement.TryGetProperty("update", out _));

        // A forged identity without the proxy's key never reaches the route.
        using var forged = new ClientWebSocket();
        forged.Options.SetRequestHeader(CompanionClientAuthenticator.VerifyHeader, "SUCCESS");
        forged.Options.SetRequestHeader(CompanionClientAuthenticator.CertificateHeader, Uri.EscapeDataString(enrolled.LeafPem));
        var refused = await Assert.ThrowsAnyAsync<WebSocketException>(() => forged.ConnectAsync(target, TestContext.Current.CancellationToken));
        Assert.Contains("403", refused.Message, StringComparison.Ordinal);
        // The owner key does not admit the family either.
        using var withOwnerKey = new ClientWebSocket();
        withOwnerKey.Options.SetRequestHeader(ApiProxyKeyGate.HeaderName, HarnessWebApplicationFactory.ProxyKey);
        withOwnerKey.Options.SetRequestHeader(CompanionClientAuthenticator.VerifyHeader, "SUCCESS");
        withOwnerKey.Options.SetRequestHeader(CompanionClientAuthenticator.CertificateHeader, Uri.EscapeDataString(enrolled.LeafPem));
        await Assert.ThrowsAnyAsync<WebSocketException>(() => withOwnerKey.ConnectAsync(target, TestContext.Current.CancellationToken));
    }

    [PostgreSqlFact]
    public async Task UpdateRoutesServeTheCarriedVersionWithRanges()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        using var manifest = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        var json = await manifest.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("0.1.0+abcdef012345", json.GetProperty("version").GetString());
        Assert.Equal("executable", json.GetProperty("format").GetString());
        Assert.Equal(1, json.GetProperty("protocol_min").GetInt32());
        Assert.Equal(1, json.GetProperty("launcher_contract").GetInt32());
        Assert.Equal("Ubuntu 26.04", json.GetProperty("os_minimum").GetString());
        var size = json.GetProperty("size").GetInt64();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/companion/updates/0.1.0%2Babcdef012345/linux/x86_64");
        Fixture.AddIdentity(request, enrolled.LeafPem);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, null);
        using var ranged = await fixture.Devices.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.PartialContent, ranged.StatusCode);
        Assert.Equal(10, ranged.Content.Headers.ContentRange!.From);
        Assert.Equal(size, ranged.Content.Headers.ContentRange.Length);
        Assert.Equal(size - 10, (await ranged.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length);

        using var absent = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=windows&arch=x86_64", enrolled.LeafPem);
        await AssertRefusedAsync(absent, HttpStatusCode.NotFound, "update_unavailable");
        using var old = await fixture.GetAuthenticatedAsync("/api/companion/updates/0.0.1/linux/x86_64", enrolled.LeafPem);
        await AssertRefusedAsync(old, HttpStatusCode.NotFound, "update_unavailable");
        using var unauthenticated = await fixture.Devices.GetAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", TestContext.Current.CancellationToken);
        await AssertRefusedAsync(unauthenticated, HttpStatusCode.BadRequest, "certificate_invalid");
    }

    [PostgreSqlFact]
    public async Task TheTrustRoutePublishesTheContractsDocument()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var json = await fixture.Devices.GetFromJsonAsync<JsonElement>("/api/companion/trust", TestContext.Current.CancellationToken);
        Assert.Equal(1, json.GetProperty("schema").GetInt32());
        Assert.Equal(fixture.InstanceId, json.GetProperty("instance_id").GetGuid());
        Assert.Equal(1, json.GetProperty("trust_generation").GetInt32());
        Assert.Equal("stable", json.GetProperty("phase").GetString());
        Assert.Equal("https://harness-companion.example.test", json.GetProperty("companion_url").GetString());
        var root = json.GetProperty("roots")[0];
        Assert.Equal(fixture.Pki.RootPem, root.GetProperty("certificate_pem").GetString());
        Assert.Equal(Convert.ToHexStringLower(fixture.Pki.Root.GetCertHash(HashAlgorithmName.SHA256)), root.GetProperty("fingerprint_sha256").GetString());
        Assert.Equal(0, json.GetProperty("steps").GetArrayLength());
        Assert.Equal(0, json.GetProperty("retirements").GetArrayLength());
        Assert.Equal(1, json.GetProperty("device_ca").GetProperty("active_generation").GetInt32());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("device_ca").GetProperty("staged_generation").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("transition").ValueKind);
        Assert.Equal(0, json.GetProperty("roots_to_retire").GetArrayLength());
    }

    // A44: a stale backup, the runbook, then re-enrollment. A leaf newer than the database is refused.
    [PostgreSqlFact]
    public async Task TheRestoreResetRevokesRegistrationsAndUnusedSetupsAndReenrollmentWorks()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var (pendingEnrollment, pendingDevice) = await fixture.CreateEnrollmentAsync();
        var pendingSecret = await fixture.DownloadRegistrationAsync(pendingEnrollment);

        var sql = await File.ReadAllTextAsync(Path.Combine(
            AppContext.BaseDirectory, "../../../../../scripts/companion-restore-reset.sql"), TestContext.Current.CancellationToken);
        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            await using var again = new NpgsqlCommand(sql, connection);
            await again.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        using var connect = await fixture.GetAuthenticatedAsync("/api/companion/connect", enrolled.LeafPem);
        await AssertRefusedAsync(connect, HttpStatusCode.Forbidden, "registration_removed");
        using var oldSetup = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll",
            fixture.EnrollBody(pendingEnrollment, pendingDevice, Guid.NewGuid(), pendingSecret, CompanionTestPki.DeviceCsr(key, pendingDevice)), TestContext.Current.CancellationToken);
        await AssertRefusedAsync(oldSetup, HttpStatusCode.Forbidden, "enrollment_revoked");

        // A fresh enrollment works; its UUID is new, because a removed identity stays removed.
        var again2 = await fixture.EnrollAsync();
        using var newKey = again2.Key;
        Assert.NotEqual(enrolled.DeviceId, again2.DeviceId);
        using var fresh = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", again2.LeafPem);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [PostgreSqlFact]
    public async Task IssuanceUsesTheStagedDeviceCaOnlyForDevicesThatInstalledItsRoot()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        using var staged = new CompanionTestPki("CN=Test Harness Root G2", "CN=Test Device CA G2");
        var trust = fixture.Factory.Services.GetRequiredService<CompanionTrustView>();
        var bundle = fixture.Pki.Bundle(fixture.InstanceId);
        trust.Publish(bundle with
        {
            Phase = "staging",
            TransitionGeneration = 2,
            StartedAt = DateTimeOffset.UtcNow,
            CutoverAt = DateTimeOffset.UtcNow.AddDays(30),
            Generations = [.. bundle.Generations, new TrustBundleGeneration(2, staged.RootPem, staged.DeviceCaPem, staged.RootPem, null)]
        });
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        var operation = Guid.NewGuid();
        var challenge = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        using (var renewed = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, Fixture.SignProof(key, challenge)))
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Equal("harness-device-issuer", fixture.Signer.LastIssuer);

        var store = fixture.Factory.Services.GetRequiredService<CompanionDeviceStore>();
        await store.ApplyDeviceStateAsync(fixture.Owner.Id, enrolled.DeviceId, new DeviceStateUpdate(null, null, null, null, null, 1, 2, null, null, null, null, null, null, null),
            DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        fixture.Signer.ChainOverride = der => staged.SignChain(der);
        var operation2 = Guid.NewGuid();
        var challenge2 = await fixture.ChallengeAsync(enrolled.DeviceId, operation2, csr);
        using var renewed2 = await fixture.RenewAsync(enrolled.DeviceId, operation2, csr, Fixture.SignProof(key, challenge2));
        Assert.Equal(HttpStatusCode.OK, renewed2.StatusCode);
        Assert.Equal("harness-device-issuer-g2", fixture.Signer.LastIssuer);
        var body = await renewed2.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(2, body.GetProperty("device_ca_generation").GetInt32());
        Assert.Equal(2, body.GetProperty("trust_generation").GetInt32());
        // During staging both generations authenticate; the staged leaf connects too (A19's sibling).
        using var both = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", body.GetProperty("certificate_chain_pem")[0].GetString()!);
        Assert.Equal(HttpStatusCode.OK, both.StatusCode);
        using var old = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        Assert.Equal(HttpStatusCode.OK, old.StatusCode);

        // At cutover, old device-CA leaves stop being accepted; removal stays independent of this.
        trust.Publish(trust.Document! with { ActiveGeneration = 2, Phase = "cutover" });
        using var rejected = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        await AssertRefusedAsync(rejected, HttpStatusCode.BadRequest, "certificate_invalid");
        using var accepted = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", body.GetProperty("certificate_chain_pem")[0].GetString()!);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    // A19: the device CA renews with the same key: old and new leaves both connect, identified by key.
    [PostgreSqlFact]
    public async Task ARenewedDeviceCaWithTheSameKeyStillAuthenticatesOldLeaves()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var now = DateTimeOffset.UtcNow;
        var renewedCa = new CertificateRequestFactory(fixture.Pki).RenewDeviceCa(now);
        var bundle = fixture.Pki.Bundle(fixture.InstanceId);
        fixture.Factory.Services.GetRequiredService<CompanionTrustView>().Publish(bundle with
        {
            Generations = [bundle.Generations[0] with { DeviceCaPem = renewedCa.ExportCertificatePem() + "\n" }]
        });
        using var response = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private sealed class CertificateRequestFactory(CompanionTestPki pki)
    {
        internal System.Security.Cryptography.X509Certificates.X509Certificate2 RenewDeviceCa(DateTimeOffset now)
        {
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                pki.DeviceCa.SubjectName, pki.DeviceCaKey, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
            return request.Create(pki.Root, now.AddDays(-1), now.AddYears(1), [9, 9, 9, 9]);
        }
    }

    private static Task<bool> HasColumnAsync(Fixture fixture, string table, string column) => Scalar<bool>(fixture,
        "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema=current_schema() AND table_name=@table AND column_name=@column)",
        ("table", table), ("column", column));

    [PostgreSqlFact]
    public async Task TheSchemaIsIdempotentWithNodeSelectionColumns()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        foreach (var (table, column) in new[]
        {
            ("conversations", "default_node_id"), ("channel_bindings", "node_id"), ("channel_bindings", "node_restricted"), ("cron_jobs", "node_id"),
            ("runs", "default_node_id"), ("runs", "node_scope"), ("exec_jobs", "device_id"), ("exec_jobs", "device_job_id"),
            ("conversation_node_state", "working_directory"), ("companion_devices", "owner_user_id"), ("companion_enrollments", "owner_user_id"),
            ("companion_issuances", "owner_user_id"), ("companion_renewal_challenges", "owner_user_id"), ("companion_instances", "singleton")
        })
            Assert.True(await HasColumnAsync(fixture, table, column), $"{table}.{column}");
        Assert.False(await HasColumnAsync(fixture, "companion_instances", "owner_user_id"));
        // Running initialization again changes nothing and fails on nothing.
        var repeat = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            fixture.ConnectionString, $"companion-repeat-{Guid.NewGuid():N}", "Repeat"));
        await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, repeat.Id);
    }

    // The hostname the origin gate needs comes from PostgreSQL: a Kubernetes outage cannot refuse it.
    [PostgreSqlFact]
    public async Task TheManagedHostnameIsAdmittedFromPersistedStateAloneAndFollowsMutations()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        async Task<HttpStatusCode> WithHostAsync(string host)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            request.Headers.Host = host;
            using var response = await fixture.Owners.SendAsync(request);
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await WithHostAsync("harness.example.test"));
        Assert.Equal(HttpStatusCode.Forbidden, await WithHostAsync("other.example.test"));
        var instances = fixture.Factory.Services.GetRequiredService<CompanionInstanceStore>();
        await instances.SetManagedHostnameAsync("other.example.test", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, await WithHostAsync("other.example.test"));
        Assert.Equal(HttpStatusCode.Forbidden, await WithHostAsync("harness.example.test"));
        await instances.SetManagedHostnameAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, await WithHostAsync("other.example.test"));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(HttpStatusCode Status, string Body)> ReadAsync(HttpResponseMessage response) =>
        (response.StatusCode, await response.Content.ReadAsStringAsync(Token));

    // Two owners' computers can share a hostname. Each sees only its own, under its plain name, with no
    // disambiguating suffix that would reveal the other, and each one's catalog follows only its own devices.
    [PostgreSqlFact]
    public async Task TwoOwnersDevicesWithTheSameHostnameStaySeparateInCatalogs()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var third = await fixture.AddOwnerAsync();
        var mine = await fixture.EnrollAsync();
        using var mineKey = mine.Key;
        var theirs = await fixture.EnrollAsync(other.Client);
        using var theirsKey = theirs.Key;

        foreach (var (client, device) in new[] { (fixture.Owners, mine.DeviceId), (other.Client, theirs.DeviceId) })
        {
            var nodes = await client.GetFromJsonAsync<JsonElement>("/api/nodes", Token);
            Assert.True(nodes.GetProperty("hasActiveDevice").GetBoolean());
            var listed = nodes.GetProperty("nodes").EnumerateArray().ToArray();
            Assert.Equal(["Harness", "dev-01"], listed.Select(node => node.GetProperty("label").GetString()));
            Assert.Equal(device, listed[1].GetProperty("id").GetGuid());
            var owned = await client.GetFromJsonAsync<JsonElement>("/api/devices", Token);
            var row = Assert.Single(owned.GetProperty("devices").EnumerateArray());
            Assert.Equal(device, row.GetProperty("id").GetGuid());
            Assert.Equal("dev-01", row.GetProperty("nodeLabel").GetString());
        }
        var none = await third.Client.GetFromJsonAsync<JsonElement>("/api/nodes", Token);
        Assert.False(none.GetProperty("hasActiveDevice").GetBoolean());

        // The tool catalog's condition, and the books a run routes by.
        var books = fixture.Factory.Services.GetRequiredService<INodeBookSource>();
        Assert.Equal(mine.DeviceId, Assert.Single((await books.ReadAsync(fixture.Owner.Id, Token)).Devices).Id);
        Assert.Equal(theirs.DeviceId, Assert.Single((await books.ReadAsync(other.User.Id, Token)).Devices).Id);
        Assert.Empty((await books.ReadAsync(third.User.Id, Token)).Devices);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Token);
        Task<bool> HasTools(Guid owner) => NodeSelectionStore.HasNodeToolsAsync(connection, null, owner, null, NodeScopes.AnyDevice, Token);
        Assert.True(await HasTools(fixture.Owner.Id));
        Assert.True(await HasTools(other.User.Id));
        Assert.False(await HasTools(third.User.Id));

        // One owner removing its device changes only its own catalog.
        using (var removed = await fixture.Owners.DeleteAsync($"/api/devices/{mine.DeviceId}", Token))
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.False(await HasTools(fixture.Owner.Id));
        Assert.True(await HasTools(other.User.Id));
    }

    // A foreign ID answers byte for byte as an ID that does not exist, on every owner route that takes one.
    [PostgreSqlFact]
    public async Task AnotherOwnersIdsAnswerExactlyLikeAbsentOnes()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var (foreignEnrollment, foreignPending) = await fixture.CreateEnrollmentAsync();
        var foreign = await fixture.EnrollAsync();
        using var key = foreign.Key;
        var absent = Guid.NewGuid();

        async Task SameAsAbsentAsync(Func<Guid, HttpRequestMessage> build, Guid id)
        {
            using var foreignRequest = build(id);
            using var foreignResponse = await other.Client.SendAsync(foreignRequest, Token);
            using var absentRequest = build(absent);
            using var absentResponse = await other.Client.SendAsync(absentRequest, Token);
            var (foreignStatus, foreignBody) = await ReadAsync(foreignResponse);
            var (absentStatus, absentBody) = await ReadAsync(absentResponse);
            Assert.Equal(HttpStatusCode.NotFound, foreignStatus);
            Assert.Equal(absentStatus, foreignStatus);
            Assert.Equal(absentBody.Replace(absent.ToString("D"), "ID"), foreignBody.Replace(id.ToString("D"), "ID"));
        }
        await SameAsAbsentAsync(id => fixture.HttpsOwner(HttpMethod.Delete, $"/api/devices/{id}"), foreign.DeviceId);
        await SameAsAbsentAsync(id => fixture.HttpsOwner(HttpMethod.Delete, $"/api/devices/{id}"), foreignPending);
        await SameAsAbsentAsync(id => fixture.HttpsOwner(HttpMethod.Get, $"/api/devices/enrollments/{id}/registration"), foreignEnrollment);
        await SameAsAbsentAsync(id => fixture.HttpsOwner(HttpMethod.Get, $"/api/devices/enrollments/{id}/setup"), foreignEnrollment);

        // Selecting one for a conversation, and asking for a removed node by its ID.
        var conversation = await PostgresTestSupport.CreateConversation(other.Client);
        using var foreignSelect = await other.Client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/node-selection", new { nodeId = foreign.DeviceId }, Token);
        using var absentSelect = await other.Client.PutAsJsonAsync($"/api/conversations/{conversation.Id}/node-selection", new { nodeId = absent }, Token);
        Assert.Equal(HttpStatusCode.NotFound, foreignSelect.StatusCode);
        Assert.Equal(await absentSelect.Content.ReadAsStringAsync(Token), await foreignSelect.Content.ReadAsStringAsync(Token));
        var included = await other.Client.GetFromJsonAsync<JsonElement>($"/api/nodes?include={foreign.DeviceId}", Token);
        Assert.Equal("Harness", Assert.Single(included.GetProperty("nodes").EnumerateArray()).GetProperty("label").GetString());

        // None of that touched the device, and its owner still has it.
        var store = fixture.Factory.Services.GetRequiredService<CompanionDeviceStore>();
        Assert.Null(await store.GetDeviceAsync(other.User.Id, foreign.DeviceId, Token));
        Assert.Equal("active", (await store.GetDeviceAsync(fixture.Owner.Id, foreign.DeviceId, Token))!.State);
        Assert.Equal("pending", (await store.GetDeviceAsync(fixture.Owner.Id, foreignPending, Token))!.State);
        Assert.Null(await store.GetEnrollmentAsync(other.User.Id, foreignEnrollment, Token));
        Assert.Null(await store.RevokeDeviceAsync(other.User.Id, foreign.DeviceId, DateTimeOffset.UtcNow, Token));
    }

    // AC51, AC92: enrollment, renewal, updates, connection and unregister on a host where no account can be
    // signed in. Each proof finds its registration, and from there everything runs as the stored owner.
    [PostgreSqlFact]
    public async Task ADeviceWithNoBrowserIdentityEnrollsRenewsConnectsAndBindsItsStoredOwner()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var (enrollmentId, deviceId) = await fixture.CreateEnrollmentAsync();
        var secret = await fixture.DownloadRegistrationAsync(enrollmentId);
        var machine = fixture.UseMachineOnlyHost();
        await using (var scope = machine.Services.CreateAsyncScope())
            Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<CurrentIdentity>().User);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = CompanionTestPki.DeviceCsr(key, deviceId);
        using var enrolled = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", fixture.EnrollBody(enrollmentId, deviceId, Guid.NewGuid(), secret, csr), Token);
        Assert.Equal(HttpStatusCode.OK, enrolled.StatusCode);
        var enrollment = await enrolled.Content.ReadFromJsonAsync<JsonElement>(Token);
        var store = machine.Services.GetRequiredService<CompanionDeviceStore>();
        var row = await store.FindDeviceForProofAsync(deviceId, Token);
        Assert.Equal(fixture.Owner.Id, row!.Device.OwnerUserId);
        Assert.Equal("active", row.Device.State);
        Assert.Null(await store.GetDeviceAsync(other.User.Id, deviceId, Token));

        var operation = Guid.NewGuid();
        var challenge = await fixture.ChallengeAsync(deviceId, operation, csr);
        Assert.Equal(fixture.Owner.Id, (await store.GetChallengeAsync(fixture.Owner.Id, challenge.GetProperty("challenge_id").GetGuid(), Token))!.OwnerUserId);
        Assert.Null(await store.GetChallengeAsync(other.User.Id, challenge.GetProperty("challenge_id").GetGuid(), Token));
        using var renewed = await fixture.RenewAsync(deviceId, operation, csr, Fixture.SignProof(key, challenge));
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        var renewal = await renewed.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(fixture.Owner.Id, (await store.GetIssuanceAsync(fixture.Owner.Id, operation, Token))!.OwnerUserId);
        Assert.Null(await store.GetIssuanceAsync(other.User.Id, operation, Token));

        var leaf = renewal.GetProperty("certificate_chain_pem")[0].GetString()!;
        using (var manifest = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", leaf))
            Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        Assert.NotEqual(renewal.GetProperty("serial").GetString(), enrollment.GetProperty("serial").GetString());

        using var socket = await Fixture.ConnectAsync(machine, leaf, renewal.GetProperty("serial").GetString()!, "dev-01-renamed");
        var router = machine.Services.GetRequiredService<CompanionDeviceRouter>();
        Assert.Equal(fixture.Owner.Id, router.GetPresence(deviceId)!.OwnerUserId);
        // The hello's write filtered on the stored owner, so landing at all shows the session carries it.
        Assert.Equal("dev-01-renamed", (await store.GetDeviceAsync(fixture.Owner.Id, deviceId, Token))!.Hostname);

        using var unregister = new HttpRequestMessage(HttpMethod.Post, "/api/companion/unregister");
        Fixture.AddIdentity(unregister, leaf);
        using var unregistered = await fixture.Devices.SendAsync(unregister, Token);
        Assert.Equal(HttpStatusCode.NoContent, unregistered.StatusCode);
        Assert.Equal("revoked", (await store.GetDeviceAsync(fixture.Owner.Id, deviceId, Token))!.State);

        // AC56: a device's whole maintenance life, renewal included, happens with the owner's Pod asleep: none of it asked for one.
        Assert.Equal(0, Assert.IsType<TestOwnerRuntimes>(machine.Services.GetRequiredService<IOwnerRuntimes>()).AcquireAttempts);
    }

    // AC52's journal half: a call ID is global, its record is not. The same ID under another owner is a
    // conflict that reveals and changes nothing, and that owner cannot journal a call to this device at all.
    [PostgreSqlFact]
    public async Task ACallReplayedUnderAnotherOwnerIsAConflictThatChangesNothing()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var journal = fixture.Factory.Services.GetRequiredService<IDeviceCallJournal>();
        var call = Guid.NewGuid();
        var digest = SHA256.HashData("request"u8);
        var expiry = DateTimeOffset.UtcNow.AddMinutes(1);
        Task<(CallReservation Status, JournaledCall? Existing)> Reserve(Guid owner, Guid id) =>
            journal.ReserveAsync(owner, id, enrolled.DeviceId, null, null, "process.start", digest, expiry, Token);
        Assert.Equal(CallReservation.Reserved, (await Reserve(fixture.Owner.Id, call)).Status);

        var replay = await Reserve(other.User.Id, call);
        Assert.Equal(CallReservation.Conflict, replay.Status);
        Assert.Null(replay.Existing);
        await journal.CompleteAsync(other.User.Id, call, "completed", null, null, Token);
        var repeat = await Reserve(fixture.Owner.Id, call);
        Assert.Equal(CallReservation.Duplicate, repeat.Status);
        Assert.Equal("started", repeat.Existing!.State);

        await journal.CompleteAsync(fixture.Owner.Id, call, "completed", null, null, Token);
        Assert.Equal("completed", (await Reserve(fixture.Owner.Id, call)).Existing!.State);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => Reserve(other.User.Id, Guid.NewGuid()));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, refused.SqlState);
    }

    // AC90: the instance is no account's. Removing the one who configured it leaves its UUID, names and
    // trust, and every other owner's device keeps working under them.
    [PostgreSqlFact]
    public async Task DeletingAnOwnerLeavesTheInstanceAndAnotherOwnersDevices()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var instances = other.Factory.Services.GetRequiredService<CompanionInstanceStore>();
        await instances.SaveTrustDocumentAsync("{}", 1, "stable", null, null, null, null, Token);
        var before = await instances.GetInstanceAsync(Token);
        Assert.Equal(fixture.InstanceId, before.InstanceId);
        var mine = await fixture.EnrollAsync();
        using var mineKey = mine.Key;
        var theirs = await fixture.EnrollAsync(other.Client);
        using var theirsKey = theirs.Key;

        await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.Owner.Id);
        Assert.Equal(before, await instances.GetInstanceAsync(Token));
        Assert.Equal(1L, await Scalar<long>(fixture, "SELECT count(*) FROM companion_instances"));
        var store = other.Factory.Services.GetRequiredService<CompanionDeviceStore>();
        Assert.Null(await store.FindDeviceForProofAsync(mine.DeviceId, Token));
        Assert.Equal("active", (await store.GetDeviceAsync(other.User.Id, theirs.DeviceId, Token))!.State);
        using var manifest = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", theirs.LeafPem);
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
    }

    // An operation ID is unique across owners, and this owner's transaction cannot see another's. Renewal finds
    // that when it claims the ID, before anything is signed.
    [PostgreSqlFact]
    public async Task ARenewalNamingAnotherOwnersOperationIsAConflict()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var mine = await fixture.EnrollAsync();
        using var mineKey = mine.Key;
        var theirs = await fixture.EnrollAsync(other.Client);
        using var theirsKey = theirs.Key;
        var theirCsr = CompanionTestPki.DeviceCsr(theirsKey, theirs.DeviceId);
        var operation = Guid.NewGuid();
        var theirChallenge = await fixture.ChallengeAsync(theirs.DeviceId, operation, theirCsr);
        using (var renewed = await fixture.RenewAsync(theirs.DeviceId, operation, theirCsr, Fixture.SignProof(theirsKey, theirChallenge)))
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);

        var submissions = fixture.Signer.Submissions.Count;
        var csr = CompanionTestPki.DeviceCsr(mineKey, mine.DeviceId);
        var challenge = await fixture.ChallengeAsync(mine.DeviceId, operation, csr);
        using var conflict = await fixture.RenewAsync(mine.DeviceId, operation, csr, Fixture.SignProof(mineKey, challenge));
        await AssertRefusedAsync(conflict, HttpStatusCode.Conflict, "renewal_conflict");
        Assert.Equal(submissions, fixture.Signer.Submissions.Count);
        Assert.Equal(theirs.DeviceId, (await fixture.Factory.Services.GetRequiredService<CompanionDeviceStore>().GetIssuanceAsync(other.User.Id, operation, Token))!.DeviceId);
    }

    private static async Task<(WebSocketMessageType Type, string? Frame, WebSocketCloseStatus? Close)> NextFrameAsync(WebSocket socket, params string[] ignoring)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(), Token);
            if (received.MessageType == WebSocketMessageType.Close) return (received.MessageType, null, socket.CloseStatus);
            var text = Encoding.UTF8.GetString(buffer, 0, received.Count);
            using var document = JsonDocument.Parse(text);
            if (!ignoring.Contains(document.RootElement.GetProperty("type").GetString())) return (received.MessageType, text, null);
        }
    }

    // AC54: disabling closes the work connection, so the device cancels what it owns. It comes back for maintenance
    // only: renewal, updates and unregister work, no work call goes out and no new registration is made. Another
    // owner's device notices nothing. Reactivating restores new work without replaying anything.
    [PostgreSqlFact]
    public async Task AC54ADisabledOwnersDeviceKeepsOnlyMaintenanceUntilReactivation()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        var theirs = await fixture.EnrollAsync(other.Client);
        using var theirsKey = theirs.Key;
        var (pendingEnrollment, pendingDevice) = await fixture.CreateEnrollmentAsync();
        var pendingSecret = await fixture.DownloadRegistrationAsync(pendingEnrollment);
        var router = fixture.Router;
        var management = fixture.Factory.Services.GetRequiredService<CompanionDeviceManagement>();
        using var socket = await Fixture.ConnectAsync(fixture.Factory, enrolled.LeafPem, enrolled.Serial);
        using var theirSocket = await Fixture.ConnectAsync(fixture.Factory, theirs.LeafPem, theirs.Serial);
        Assert.False(router.IsFenced(enrolled.DeviceId));

        await fixture.SetAccountStateAsync(fixture.Owner.Id, AccountStates.Disabled);
        await management.AfterAccountDisabledAsync(fixture.Owner.Id, Token);
        var closed = await NextFrameAsync(socket, "heartbeat");
        Assert.Equal(WebSocketMessageType.Close, closed.Type);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, closed.Close);
        Assert.False(router.IsFenced(theirs.DeviceId));
        Assert.True(router.IsOnline(theirs.DeviceId));

        using var back = await Fixture.ConnectAsync(fixture.Factory, enrolled.LeafPem, enrolled.Serial);
        Assert.True(router.IsFenced(enrolled.DeviceId));
        foreach (var method in new[] { CompanionProtocol.Methods.ProcessStart, CompanionProtocol.Methods.FileRead, CompanionProtocol.Methods.DesktopCapture, CompanionProtocol.Methods.DesktopPerform })
        {
            var refused = await router.CallAsync(enrolled.DeviceId, new CompanionCall(method), Token);
            Assert.Equal(NodeErrors.AccountDisabled, refused.Error!.Code);
            Assert.False(refused.Sent);
        }
        using (var manifest = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", enrolled.LeafPem))
            Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        var csr = CompanionTestPki.DeviceCsr(key, enrolled.DeviceId);
        var operation = Guid.NewGuid();
        var challenge = await fixture.ChallengeAsync(enrolled.DeviceId, operation, csr);
        using (var renewed = await fixture.RenewAsync(enrolled.DeviceId, operation, csr, Fixture.SignProof(key, challenge)))
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using (var refusedEnrollment = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", fixture.EnrollBody(pendingEnrollment, pendingDevice, Guid.NewGuid(), pendingSecret, CompanionTestPki.DeviceCsr(newKey, pendingDevice)), Token))
            await AssertRefusedAsync(refusedEnrollment, HttpStatusCode.Forbidden, "enrollment_revoked");

        await fixture.SetAccountStateAsync(fixture.Owner.Id, AccountStates.Active);
        management.AfterAccountReactivated(fixture.Owner.Id);
        Assert.False(router.IsFenced(enrolled.DeviceId));
        var stat = router.CallAsync(enrolled.DeviceId, new CompanionCall(CompanionProtocol.Methods.FileStat, new CompanionStatParams("/x"), TimeSpan.FromMilliseconds(100)), Token);
        // The first thing this session is sent is the new call: nothing refused earlier comes back.
        var frame = await NextFrameAsync(back, "heartbeat");
        using (var call = JsonDocument.Parse(frame.Frame!))
            Assert.Equal(CompanionProtocol.Methods.FileStat, call.RootElement.GetProperty("method").GetString());
        Assert.True((await stat).Sent);

        // Self-unregister works whether or not the account is active.
        await fixture.SetAccountStateAsync(fixture.Owner.Id, AccountStates.Disabled);
        using var unregister = new HttpRequestMessage(HttpMethod.Post, "/api/companion/unregister");
        Fixture.AddIdentity(unregister, enrolled.LeafPem);
        using (var unregistered = await fixture.Devices.SendAsync(unregister, Token))
            Assert.Equal(HttpStatusCode.NoContent, unregistered.StatusCode);
    }

    // A change this process was not told about, or made before it started: the supervisor's pass applies the state.
    [PostgreSqlFact]
    public async Task TheSupervisorsPassAppliesAnAccountsDurableState()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var enrolled = await fixture.EnrollAsync();
        using var key = enrolled.Key;
        using var socket = await Fixture.ConnectAsync(fixture.Factory, enrolled.LeafPem, enrolled.Serial);
        var supervisor = fixture.Factory.Services.GetRequiredService<DeviceJobSupervisor>();
        await supervisor.ScanAsync(Token);
        Assert.False(fixture.Router.IsFenced(enrolled.DeviceId));

        await fixture.SetAccountStateAsync(fixture.Owner.Id, AccountStates.Disabled);
        await supervisor.ScanAsync(Token);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, (await NextFrameAsync(socket, "heartbeat")).Close);

        using var back = await Fixture.ConnectAsync(fixture.Factory, enrolled.LeafPem, enrolled.Serial);
        Assert.True(fixture.Router.IsFenced(enrolled.DeviceId));
        await fixture.SetAccountStateAsync(fixture.Owner.Id, AccountStates.Active);
        await supervisor.ScanAsync(Token);
        Assert.False(fixture.Router.IsFenced(enrolled.DeviceId));
    }

    // AC90 and 15.4: deletion revokes every registration, invalidates what was not redeemed, says why on the open
    // connection and stops renewal. Another owner's device and the instance stay exactly as they were.
    [PostgreSqlFact]
    public async Task AC90DeletingAnAccountRevokesItsDevicesAndOnlyThose()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var mine = await fixture.EnrollAsync();
        using var mineKey = mine.Key;
        var theirs = await fixture.EnrollAsync(other.Client);
        using var theirsKey = theirs.Key;
        var (pendingEnrollment, pendingDevice) = await fixture.CreateEnrollmentAsync();
        var pendingSecret = await fixture.DownloadRegistrationAsync(pendingEnrollment);
        var instances = other.Factory.Services.GetRequiredService<CompanionInstanceStore>();
        var before = await instances.GetInstanceAsync(Token);
        using var socket = await Fixture.ConnectAsync(fixture.Factory, mine.LeafPem, mine.Serial);
        using var theirSocket = await Fixture.ConnectAsync(fixture.Factory, theirs.LeafPem, theirs.Serial);

        await fixture.SetAccountStateAsync(fixture.Owner.Id, AccountStates.Deleting);
        // Before anything is revoked, its state alone already stops the machine routes.
        using (var early = await fixture.GetAuthenticatedAsync("/api/companion/updates/manifest?platform=linux&arch=x86_64", mine.LeafPem))
            await AssertRefusedAsync(early, HttpStatusCode.Forbidden, "registration_removed");
        var management = fixture.Factory.Services.GetRequiredService<CompanionDeviceManagement>();
        await management.AfterAccountDeletingAsync(fixture.Owner.Id, Token);
        await management.AfterAccountDeletingAsync(fixture.Owner.Id, Token);

        var refused = await NextFrameAsync(socket, "heartbeat");
        using (var frame = JsonDocument.Parse(refused.Frame!))
        {
            Assert.Equal("refused", frame.RootElement.GetProperty("type").GetString());
            Assert.Equal("registration_removed", frame.RootElement.GetProperty("code").GetString());
        }
        var store = fixture.Factory.Services.GetRequiredService<CompanionDeviceStore>();
        Assert.Equal("revoked", (await store.GetDeviceAsync(fixture.Owner.Id, mine.DeviceId, Token))!.State);
        Assert.Equal("revoked", (await store.GetDeviceAsync(fixture.Owner.Id, pendingDevice, Token))!.State);
        Assert.Equal("revoked", (await store.GetEnrollmentAsync(fixture.Owner.Id, pendingEnrollment, Token))!.State);
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using (var enroll = await fixture.Devices.PostAsJsonAsync("/api/companion/enroll", fixture.EnrollBody(pendingEnrollment, pendingDevice, Guid.NewGuid(), pendingSecret, CompanionTestPki.DeviceCsr(newKey, pendingDevice)), Token))
            await AssertRefusedAsync(enroll, HttpStatusCode.Forbidden, "enrollment_revoked");
        using (var challenge = await fixture.Devices.PostAsJsonAsync("/api/companion/certificate-challenges", new
        {
            instance_id = fixture.InstanceId,
            device_id = mine.DeviceId,
            operation_id = Guid.NewGuid(),
            csr_sha256 = CompanionCertificates.Hex(SHA256.HashData("csr"u8))
        }, Token))
            await AssertRefusedAsync(challenge, HttpStatusCode.Forbidden, "registration_removed");

        Assert.Equal("active", (await store.GetDeviceAsync(other.User.Id, theirs.DeviceId, Token))!.State);
        Assert.True(fixture.Router.IsOnline(theirs.DeviceId));
        Assert.False(fixture.Router.IsFenced(theirs.DeviceId));
        Assert.Equal(before, await instances.GetInstanceAsync(Token));
    }

    private const string OwnerKeyedInstanceTable = """
        DROP TABLE companion_instances;
        CREATE TABLE companion_instances (
            owner_user_id uuid PRIMARY KEY REFERENCES users (id) ON DELETE CASCADE,
            instance_id uuid NOT NULL UNIQUE,
            managed_hostname text CHECK (char_length(managed_hostname) BETWEEN 1 AND 253),
            companion_hostname text CHECK (char_length(companion_hostname) BETWEEN 1 AND 253),
            companion_previous_hostname text CHECK (char_length(companion_previous_hostname) BETWEEN 1 AND 253),
            companion_hostname_changed_at timestamptz,
            trust_generation integer NOT NULL DEFAULT 1 CHECK (trust_generation BETWEEN 1 AND 9),
            transition_phase text NOT NULL DEFAULT 'stable'
                CHECK (transition_phase IN ('stable', 'staging', 'cutover', 'cleanup', 'blocked')),
            transition_generation integer CHECK (transition_generation BETWEEN 2 AND 9),
            transition_started_at timestamptz,
            transition_cutover_at timestamptz,
            transition_failure text CHECK (char_length(transition_failure) <= 2000),
            cutover_attempt_started_at timestamptz,
            cutover_web_revision bigint,
            cutover_companion_revision bigint,
            cutover_retry_at timestamptz,
            trust_document text CHECK (octet_length(trust_document) <= 1048576),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        """;

    private static async Task SqlAsync(Fixture fixture, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static Task MigrateAsync(Fixture fixture) => DatabaseInitializer.MigrateAsync(
        PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), Token);

    // The record from before accounts keeps everything it knew, in place, and a repeat changes nothing.
    [PostgreSqlFact]
    public async Task AnOwnerKeyedInstanceRecordBecomesTheInstancesInPlace()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var instance = Guid.NewGuid();
        var started = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        await SqlAsync(fixture, OwnerKeyedInstanceTable + """
            INSERT INTO companion_instances (owner_user_id, instance_id, managed_hostname, companion_hostname, companion_previous_hostname,
                companion_hostname_changed_at, trust_generation, transition_phase, transition_generation, transition_started_at, transition_cutover_at,
                transition_failure, cutover_attempt_started_at, cutover_web_revision, cutover_companion_revision, cutover_retry_at, trust_document)
            VALUES (@owner, @instance, 'harness.example.test', 'new.example.test', 'old.example.test', @at, 3, 'blocked', 4, @at, @at, 'waiting', @at, 7, 8, @at, '{"trust":true}');
            """, ("owner", fixture.Owner.Id), ("instance", instance), ("at", started));
        var expected = new CompanionInstance(instance, "harness.example.test", "new.example.test", "old.example.test", started, 3, "blocked", 4, started, started,
            "waiting", started, 7, 8, started, """{"trust":true}""");

        await MigrateAsync(fixture);
        var store = new CompanionInstanceStore(new ConfigurationBuilder().AddInMemoryCollection(
            [new KeyValuePair<string, string?>("ConnectionStrings:Postgres", fixture.ConnectionString)]).Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CompanionInstanceStore>.Instance);
        Assert.Equal(expected, await store.GetInstanceAsync(Token));
        Assert.False(await HasColumnAsync(fixture, "companion_instances", "owner_user_id"));

        await MigrateAsync(fixture);
        Assert.Equal(expected, await store.GetInstanceAsync(Token));
        Assert.Equal(instance, await Scalar<Guid>(fixture, "SELECT instance_id FROM harness_instance"));
        Assert.False(await HasColumnAsync(fixture, "companion_instances", "instance_id"));
        var second = await Assert.ThrowsAsync<PostgresException>(() =>
            SqlAsync(fixture, "INSERT INTO companion_instances DEFAULT VALUES"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, second.SqlState);
        var notSingleton = await Assert.ThrowsAsync<PostgresException>(() =>
            SqlAsync(fixture, "INSERT INTO companion_instances (singleton) VALUES (FALSE)"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, notSingleton.SqlState);

        await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.Owner.Id);
        Assert.Equal(expected, await store.GetInstanceAsync(Token));
    }

    // Spec 4.1: one instance UUID. A row already converted but still holding its own gives it to harness_instance.
    [PostgreSqlFact]
    public async Task AnInstanceRowsOwnUuidBecomesTheInstancesOneUuid()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var established = Guid.NewGuid();
        Assert.NotEqual(established, await Scalar<Guid>(fixture, "SELECT instance_id FROM harness_instance"));
        await SqlAsync(fixture, "ALTER TABLE companion_instances ADD COLUMN instance_id uuid; UPDATE companion_instances SET instance_id=@id;", ("id", established));
        await MigrateAsync(fixture);
        Assert.Equal(established, await Scalar<Guid>(fixture, "SELECT instance_id FROM harness_instance"));
        Assert.False(await HasColumnAsync(fixture, "companion_instances", "instance_id"));
        Assert.Equal(1L, await Scalar<long>(fixture, "SELECT count(*) FROM companion_instances"));
        var instances = fixture.Factory.Services.GetRequiredService<CompanionInstanceStore>();
        Assert.Equal(established, (await instances.GetInstanceAsync(Token)).InstanceId);
    }

    // Two instance identities need a person's decision: the migration stops with its explanation and leaves
    // both as they were, and it works once the operator has chosen.
    [PostgreSqlFact]
    public async Task MoreThanOneOwnerKeyedInstanceRecordIsRefusedUntilAnOperatorChooses()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var kept = Guid.NewGuid();
        await SqlAsync(fixture, OwnerKeyedInstanceTable + """
            INSERT INTO companion_instances (owner_user_id, instance_id, managed_hostname) VALUES (@first, @kept, 'kept.example.test'), (@second, @dropped, 'dropped.example.test');
            """, ("first", fixture.Owner.Id), ("second", other.User.Id), ("kept", kept), ("dropped", Guid.NewGuid()));
        try
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(fixture));
            Assert.Contains("2 owner-keyed rows", refused.MessageText, StringComparison.Ordinal);
            Assert.Contains("delete the other rows", refused.Hint, StringComparison.Ordinal);
            Assert.True(await HasColumnAsync(fixture, "companion_instances", "owner_user_id"));
            Assert.Equal(2L, await Scalar<long>(fixture, "SELECT count(*) FROM companion_instances"));

            await SqlAsync(fixture, "DELETE FROM companion_instances WHERE instance_id <> @kept", ("kept", kept));
            await MigrateAsync(fixture);
            Assert.Equal(kept, await Scalar<Guid>(fixture, "SELECT instance_id FROM harness_instance"));
            Assert.Equal("kept.example.test", await Scalar<string>(fixture, "SELECT managed_hostname FROM companion_instances"));
        }
        finally
        {
            // Whatever failed above, the next test in this schema needs a table it can migrate.
            await SqlAsync(fixture, "DELETE FROM companion_instances");
            await MigrateAsync(fixture);
        }
    }
}
