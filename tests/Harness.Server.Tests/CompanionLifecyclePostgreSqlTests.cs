using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The server's half of the trust lifecycle (specification section 10.3), hostname propagation and the
// generation-aware HTTPS builders, against PostgreSQL and the fake API server and cert-manager.
public sealed class CompanionLifecyclePostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required string ConnectionString { get; init; }
        internal readonly CompanionTestPki Pki = new("CN=Harness Local CA", "CN=Harness Device CA");
        internal readonly CompanionTestPki G2 = new("CN=Harness Local CA G2", "CN=Harness Device CA G2");
        internal readonly CompanionFakeKubernetes Api = new();
        internal readonly CompanionTrustView Trust = new();
        internal readonly Clock Time = new();
        internal readonly string Directory = Path.Combine(Path.GetTempPath(), "harness-lifecycle-" + Guid.NewGuid().ToString("N"));
        internal CurrentUser Owner = null!;
        private readonly List<Guid> _extraOwners = [];
        internal CompanionInstanceStore Instances = null!;
        internal CompanionDeviceStore Devices = null!;
        internal KubernetesHttpsAutomation Automation = null!;
        internal CompanionLifecycleWorker Worker = null!;

        internal static async Task<Fixture> CreateAsync(PrivatePostgresSchema schema, bool manageIngress = true)
        {
            var fixture = new Fixture { ConnectionString = schema.ConnectionString };
            fixture.Owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                fixture.ConnectionString, $"lifecycle-{Guid.NewGuid():N}", "Lifecycle"));
            await schema.GrantRuntimeAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                [new KeyValuePair<string, string?>("ConnectionStrings:Postgres", schema.RuntimeConnectionString)]).Build();
            await fixture.ResetInstanceAsync();
            fixture.Instances = new CompanionInstanceStore(configuration, NullLogger<CompanionInstanceStore>.Instance);
            fixture.Devices = new CompanionDeviceStore(configuration);
            System.IO.Directory.CreateDirectory(fixture.Directory);
            var tokenPath = Path.Combine(fixture.Directory, "token");
            await File.WriteAllTextAsync(tokenPath, new string('t', 32));
            var settings = new HttpsAutomationSettings(true, new Uri("https://kubernetes.invalid/"), "harness",
                tokenPath, "/ca.crt", Path.Combine(fixture.Directory, "root.crt"), "nginx", "172.16.8.17", "172.16.8.19",
                Path.Combine(fixture.Directory, "device-ca.crt"), ManageIngress: manageIngress);
            var client = settings.CreateApiClient(new HttpClient(fixture.Api, disposeHandler: false) { BaseAddress = settings.ApiBaseUrl });
            fixture.Automation = new KubernetesHttpsAutomation(settings, client, fixture.Instances, fixture.Trust, fixture.Time, NullLogger<KubernetesHttpsAutomation>.Instance);
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            fixture.Worker = new CompanionLifecycleWorker(settings, new CompanionTrustBundleClient("harness", client), fixture.Trust, fixture.Instances,
                fixture.Devices, new KubernetesCertificateSigner(settings, client), fixture.Automation, readiness, fixture.Time, NullLogger<CompanionLifecycleWorker>.Instance);
            return fixture;
        }

        // Each test starts from a fresh instance; the record itself outlives every owner.
        private async Task ResetInstanceAsync()
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var delete = new NpgsqlCommand("DELETE FROM companion_instances", connection);
            await delete.ExecuteNonQueryAsync();
        }

        internal async Task<Guid> AddOwnerAsync()
        {
            var user = await TestDatabase.ProvisionAsync(ConnectionString, $"lifecycle-other-{Guid.NewGuid():N}", "Other owner");
            _extraOwners.Add(user.Id);
            return user.Id;
        }

        internal async Task<Guid> ActiveDeviceAsync(Guid owner, string? urlAck = null, string? urlError = null, int? rootAck = null)
        {
            var id = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO companion_devices (id, owner_user_id, state, public_key_spki, spki_sha256, registered_at, companion_url_ack, companion_url_error, successor_root_ack)
                VALUES (@id, @owner, 'active', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), @ack, @error, @root)
                """, connection);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.Add("ack", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)urlAck ?? DBNull.Value;
            insert.Parameters.Add("error", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)urlError ?? DBNull.Value;
            insert.Parameters.Add("root", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)rootAck ?? DBNull.Value;
            await insert.ExecuteNonQueryAsync();
            return id;
        }

        internal Task ProjectAsync()
        {
            File.WriteAllText(Path.Combine(Directory, "root.crt"), Pki.RootPem);
            File.WriteAllText(Path.Combine(Directory, "device-ca.crt"), Pki.DeviceCaPem);
            return Task.CompletedTask;
        }

        internal async Task<TrustBundleDocument> StageAsync(TimeSpan cutoverIn)
        {
            var instance = await Instances.GetInstanceAsync(CancellationToken.None);
            Api.AddRootIssuer("harness-local-ca", Pki.Root, Pki.RootKey);
            Api.AddRootIssuer("harness-local-ca-g2", G2.Root, G2.RootKey);
            var staged = Pki.Bundle(instance.InstanceId) with
            {
                Phase = "staging",
                TransitionGeneration = 2,
                StartedAt = Time.Now,
                CutoverAt = Time.Now + cutoverIn,
                CleanupAt = Time.Now + cutoverIn + TimeSpan.FromDays(365),
                Generations =
                [
                    new TrustBundleGeneration(1, Pki.RootPem, Pki.DeviceCaPem, null, null),
                    new TrustBundleGeneration(2, G2.RootPem, G2.DeviceCaPem, G2.RootPem, null)
                ]
            };
            Api.SeedBundle(staged);
            return staged;
        }

        public async ValueTask DisposeAsync()
        {
            System.IO.Directory.Delete(Directory, recursive: true);
            await PostgresTestSupport.DeleteUsers(ConnectionString, [Owner.Id, .. _extraOwners]);
            Pki.Dispose();
            G2.Dispose();
            Api.Dispose();
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string IssuerOf(CompanionFakeKubernetes api, string certificate) =>
        api.Objects[CompanionFakeKubernetes.Certificate(certificate)]["spec"]!["issuerRef"]!["name"]!.GetValue<string>();

    private static string[] DnsNames(CompanionFakeKubernetes api) =>
        api.Objects[CompanionFakeKubernetes.Certificate("harness-companion-tls")]["spec"]!["dnsNames"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();

    [PostgreSqlFact]
    public async Task GenerationOneObjectsAndTheBundleAreCreatedAndHostnamesPersisted()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        var status = await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("Harness-Companion.Example.Test."), Token);
        Assert.Equal("harness.example.test", status.Hostname);
        Assert.Equal("172.16.8.17", status.ExternalAddress);
        Assert.Equal("harness-companion.example.test", status.Companion!.Hostname);
        Assert.Equal("https://harness-companion.example.test", status.Companion.Url);
        Assert.Equal("172.16.8.19", status.Companion.ExternalAddress);
        foreach (var certificate in new[] { "harness-local-ca", "harness-device-ca", "harness-tls", "harness-companion-tls" })
            Assert.True(fixture.Api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate(certificate)), certificate);
        foreach (var issuer in new[] { "harness-selfsigned-bootstrap", "harness-local-ca", "harness-device-issuer" })
            Assert.True(fixture.Api.Objects.ContainsKey(CompanionFakeKubernetes.Issuer(issuer)), issuer);
        var deviceCa = fixture.Api.Objects[CompanionFakeKubernetes.Certificate("harness-device-ca")]["spec"]!;
        Assert.True(deviceCa["isCA"]!.GetValue<bool>());
        Assert.Equal("8760h", deviceCa["duration"]!.GetValue<string>());
        Assert.Equal("2160h", deviceCa["renewBefore"]!.GetValue<string>());
        Assert.Equal("Never", deviceCa["privateKey"]!["rotationPolicy"]!.GetValue<string>());
        Assert.Equal("harness-local-ca", deviceCa["issuerRef"]!["name"]!.GetValue<string>());
        var instance = await fixture.Instances.GetInstanceAsync(Token);
        Assert.Equal("harness.example.test", instance.ManagedHostname);
        Assert.Equal("harness-companion.example.test", instance.CompanionHostname);

        // The bundle waits until the kubelet has projected both public certificates.
        await fixture.Worker.TickAsync(Token);
        Assert.Null(fixture.Api.ReadBundle());
        await fixture.ProjectAsync();
        await fixture.Worker.TickAsync(Token);
        var bundle = fixture.Api.ReadBundle()!;
        Assert.Equal(1, bundle.ActiveGeneration);
        Assert.Equal(instance.InstanceId, bundle.InstanceId);
        Assert.Equal(fixture.Pki.DeviceCaPem, bundle.Active.DeviceCaPem);
        Assert.Equal(fixture.Pki.RootPem, fixture.Api.BundleData(TrustBundleDocument.ClientRootsKey));
        await fixture.Worker.TickAsync(Token);
        Assert.NotNull(fixture.Trust.Document);
        Assert.Single(fixture.Trust.AcceptedKeys);
        Assert.Equal(bundle.Serialize(), (await fixture.Instances.GetInstanceAsync(Token)).TrustDocument);
    }

    [PostgreSqlFact]
    public async Task TheCompanionHostnameFieldOmittedKeepsNullClearsAndAChangePutsTwoNamesOnTheLeaf()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("first.example.test"), Token);
        Assert.Equal(["first.example.test"], DnsNames(fixture.Api));

        // An older page saving only the browser hostname cannot remove it.
        await fixture.Automation.ConfigureAsync("harness2.example.test", CompanionHostnameUpdate.Unchanged, Token);
        Assert.Equal(["first.example.test"], DnsNames(fixture.Api));
        Assert.Equal("first.example.test", (await fixture.Instances.GetInstanceAsync(Token)).CompanionHostname);

        var changed = await fixture.Automation.ConfigureAsync("harness2.example.test", CompanionHostnameUpdate.Set("second.example.test"), Token);
        Assert.Equal(["second.example.test", "first.example.test"], DnsNames(fixture.Api));
        Assert.Equal("first.example.test", changed.Companion!.PreviousHostname);

        // Old name removed once every active device has acknowledged the new one.
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["second.example.test"], DnsNames(fixture.Api));
        Assert.Null((await fixture.Instances.GetInstanceAsync(Token)).CompanionPreviousHostname);

        await fixture.Automation.ConfigureAsync("harness2.example.test", CompanionHostnameUpdate.Clear, Token);
        Assert.False(fixture.Api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate("harness-companion-tls")));
        Assert.Null((await fixture.Instances.GetInstanceAsync(Token)).CompanionHostname);
    }

    [PostgreSqlFact]
    public async Task SavingOnlyTheBrowserHostnameCannotTakeTheCompanionsName()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("devices.example.test"), Token);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Automation.ConfigureAsync("Devices.Example.Test", CompanionHostnameUpdate.Unchanged, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("harness.example.test"), Token));
        var instance = await fixture.Instances.GetInstanceAsync(Token);
        Assert.Equal("harness.example.test", instance.ManagedHostname);
        Assert.Equal("devices.example.test", instance.CompanionHostname);
        // The two can swap only by saving both, which leaves them different.
        await fixture.Automation.ConfigureAsync("devices.example.test", CompanionHostnameUpdate.Set("harness.example.test"), Token);
        Assert.Equal("devices.example.test", (await fixture.Instances.GetInstanceAsync(Token)).ManagedHostname);
    }

    [PostgreSqlFact]
    public async Task AHostnameChangeClearsAnErrorAboutThePreviousName()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("first.example.test"), Token);
        var deviceId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Token);
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO companion_devices (id, owner_user_id, state, public_key_spki, spki_sha256, registered_at, companion_url_ack, companion_url_error)
            VALUES (@id, @owner, 'active', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), 'https://first.example.test', 'https://second.example.test: no such host')
            """, connection))
        {
            insert.Parameters.AddWithValue("id", deviceId);
            insert.Parameters.AddWithValue("owner", fixture.Owner.Id);
            await insert.ExecuteNonQueryAsync(Token);
        }
        // The name is the instance's, so the warning goes for every owner's device at once.
        var otherDevice = await fixture.ActiveDeviceAsync(await fixture.AddOwnerAsync(), "https://first.example.test", "https://second.example.test: no such host");
        await using var read = new NpgsqlCommand("SELECT count(*) FROM companion_devices WHERE id = ANY(@ids) AND companion_url_error IS NOT NULL", connection);
        read.Parameters.AddWithValue("ids", new[] { deviceId, otherDevice });
        // Only the old name going, the moment a device still on it most needs its warning kept.
        await fixture.Instances.SetCompanionHostnameAsync("first.example.test", null, null, Token);
        Assert.Equal(2L, await read.ExecuteScalarAsync(Token));
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("third.example.test"), Token);
        Assert.Equal(0L, await read.ExecuteScalarAsync(Token));
    }

    [PostgreSqlFact]
    public async Task TheOldNameStaysUntilDevicesAcknowledgeOrTheOverlapEnds()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("first.example.test"), Token);
        var deviceId = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO companion_devices (id, owner_user_id, state, public_key_spki, spki_sha256, registered_at, companion_url_ack)
                VALUES (@id, @owner, 'active', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp(), 'https://first.example.test')
                """, connection);
            insert.Parameters.AddWithValue("id", deviceId);
            insert.Parameters.AddWithValue("owner", fixture.Owner.Id);
            await insert.ExecuteNonQueryAsync(Token);
        }
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("second.example.test"), Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["second.example.test", "first.example.test"], DnsNames(fixture.Api));

        // Until it moves, the device's acknowledgment names the old URL. Then it acknowledges.
        await fixture.Devices.ApplyDeviceStateAsync(fixture.Owner.Id, deviceId, UrlAck("https://second.example.test"), fixture.Time.Now, Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["second.example.test"], DnsNames(fixture.Api));

        // A device still behind does not hold the old name past 30 days.
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("third.example.test"), Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["third.example.test", "second.example.test"], DnsNames(fixture.Api));
        fixture.Time.Now += HttpsAutomationSettings.CompanionHostnameOverlap + TimeSpan.FromMinutes(1);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["third.example.test"], DnsNames(fixture.Api));
    }

    // A71's server half: no human action; A73a: a later PUT leaves the leaf on the new generation.
    [PostgreSqlFact]
    public async Task ScheduledCutoverMovesBothLeavesAndAPutAfterItCannotBringTheOldRootBack()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("companion.example.test"), Token);
        await fixture.StageAsync(TimeSpan.FromDays(10));

        // Before its date: staging only, with both generations accepted and leaves on the old root.
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("staging", fixture.Trust.Document!.Phase);
        Assert.Equal(2, fixture.Trust.AcceptedKeys.Count);
        Assert.Equal("harness-local-ca", IssuerOf(fixture.Api, "harness-tls"));
        var staged = await fixture.Instances.GetInstanceAsync(Token);
        Assert.Equal("staging", staged.TransitionPhase);
        Assert.Equal(2, staged.TransitionGeneration);
        Assert.Equal(1, staged.TrustGeneration);

        fixture.Time.Now += TimeSpan.FromDays(10) + TimeSpan.FromMinutes(1);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("harness-local-ca-g2", IssuerOf(fixture.Api, "harness-tls"));
        Assert.Equal("harness-local-ca-g2", IssuerOf(fixture.Api, "harness-companion-tls"));
        Assert.Equal(2, (await fixture.Instances.GetInstanceAsync(Token)).TrustGeneration);
        await fixture.Worker.TickAsync(Token);
        var done = fixture.Api.ReadBundle()!;
        Assert.Equal(2, done.ActiveGeneration);
        Assert.Equal("cutover", done.Phase);
        Assert.Equal(fixture.G2.RootPem, fixture.Api.BundleData(TrustBundleDocument.ClientRootsKey));
        Assert.Contains("CERTIFICATE", fixture.Api.BundleData(TrustBundleDocument.CrossCertificatesKey), StringComparison.Ordinal);
        var accepted = Assert.Single(fixture.Trust.AcceptedKeys);
        Assert.Equal(2, accepted.Generation);
        var instance = await fixture.Instances.GetInstanceAsync(Token);
        Assert.Equal(2, instance.TrustGeneration);
        Assert.Null(instance.CutoverAttemptStartedAt);

        // A73a.
        var requestsBefore = fixture.Api.Requests.Count;
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Unchanged, Token);
        Assert.Equal("harness-local-ca-g2", IssuerOf(fixture.Api, "harness-tls"));
        Assert.Equal("harness-local-ca-g2", IssuerOf(fixture.Api, "harness-companion-tls"));
        var later = fixture.Api.Requests.Skip(requestsBefore).Where(request => request.StartsWith("PATCH ", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(later, request => request.EndsWith("/certificates/harness-local-ca", StringComparison.Ordinal));
        Assert.DoesNotContain(later, request => request.EndsWith("/certificates/harness-device-ca", StringComparison.Ordinal));
        Assert.DoesNotContain(later, request => request.Contains("/issuers/", StringComparison.Ordinal));

        // The ca-certificate route follows the bundle, and any generation can be asked for by number.
        Assert.Equal(fixture.G2.RootPem, System.Text.Encoding.ASCII.GetString((await fixture.Automation.GetCaCertificateAsync(null, Token))!));
        Assert.Equal(fixture.Pki.RootPem, System.Text.Encoding.ASCII.GetString((await fixture.Automation.GetCaCertificateAsync(1, Token))!));
        Assert.Null(await fixture.Automation.GetCaCertificateAsync(5, Token));
    }

    // A74: the new certificate cannot be issued: blocked, reported, old chain still serving, no trust removed.
    // A crash between the bundle recording a cutover and this database clearing the attempt.
    [PostgreSqlFact]
    public async Task AnAttemptLeftOpenByACrashAfterCutoverIsClosed()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("companion.example.test"), Token);
        await fixture.StageAsync(TimeSpan.FromMinutes(1));
        fixture.Time.Now += TimeSpan.FromMinutes(2);
        await fixture.Worker.TickAsync(Token); // Adopts the bundle and starts the attempt.
        var started = await fixture.Instances.GetInstanceAsync(Token);
        Assert.NotNull(started.CutoverAttemptStartedAt);

        fixture.Api.SeedBundle(fixture.Api.ReadBundle()! with { ActiveGeneration = 2, Phase = "cutover" });
        await fixture.Worker.TickAsync(Token);
        var healed = await fixture.Instances.GetInstanceAsync(Token);
        Assert.Null(healed.CutoverAttemptStartedAt);
        Assert.Equal(2, healed.TrustGeneration);
    }

    [PostgreSqlFact]
    public async Task ACutoverThatCannotIssueIsBlockedRestoredAndRetried()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("companion.example.test"), Token);
        await fixture.StageAsync(TimeSpan.FromMinutes(1));
        fixture.Time.Now += TimeSpan.FromMinutes(2);
        fixture.Api.LeafIssuanceWorks = false;
        await fixture.Worker.TickAsync(Token); // Adopts the bundle and starts the attempt.
        Assert.Equal("harness-local-ca-g2", IssuerOf(fixture.Api, "harness-tls"));

        await fixture.Worker.TickAsync(Token);
        Assert.Equal("staging", fixture.Api.ReadBundle()!.Phase);

        fixture.Time.Now += CompanionLifecycleWorker.CutoverDeadline + TimeSpan.FromSeconds(1);
        await fixture.Worker.TickAsync(Token);
        var blocked = fixture.Api.ReadBundle()!;
        Assert.Equal("blocked", blocked.Phase);
        Assert.Contains("could not be issued", blocked.Failure, StringComparison.Ordinal);
        Assert.Equal(1, blocked.ActiveGeneration);
        Assert.Equal("harness-local-ca", IssuerOf(fixture.Api, "harness-tls"));
        Assert.Equal("harness-local-ca", IssuerOf(fixture.Api, "harness-companion-tls"));
        Assert.Equal(1, (await fixture.Instances.GetInstanceAsync(Token)).TrustGeneration);
        // Both roots still accepted: nothing was removed.
        Assert.Contains(fixture.Pki.RootPem.Trim(), fixture.Api.BundleData(TrustBundleDocument.ClientRootsKey), StringComparison.Ordinal);
        Assert.Contains(fixture.G2.RootPem.Trim(), fixture.Api.BundleData(TrustBundleDocument.ClientRootsKey), StringComparison.Ordinal);
        var status = await fixture.Automation.GetStatusAsync(Token);
        Assert.Contains("could not be issued", status.Trust?.Failure ?? (await fixture.Instances.GetInstanceAsync(Token)).TransitionFailure ?? string.Empty, StringComparison.Ordinal);

        // No retry before its time; then a retry that works finishes the cutover.
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("harness-local-ca", IssuerOf(fixture.Api, "harness-tls"));
        fixture.Api.LeafIssuanceWorks = true;
        fixture.Time.Now += CompanionLifecycleWorker.CutoverRetryInterval + TimeSpan.FromSeconds(1);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("harness-local-ca-g2", IssuerOf(fixture.Api, "harness-tls"));
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("cutover", fixture.Api.ReadBundle()!.Phase);
        Assert.Equal(2, fixture.Api.ReadBundle()!.ActiveGeneration);
    }

    [PostgreSqlFact]
    public async Task AnIncompleteStagedGenerationBlocksRatherThanCuttingOver()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Unchanged, Token);
        var staged = await fixture.StageAsync(TimeSpan.Zero);
        fixture.Api.SeedBundle(staged with
        {
            Generations = [staged.Generations[0], staged.Generations[1] with { CrossPem = null }]
        });
        fixture.Time.Now += TimeSpan.FromSeconds(1);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("blocked", fixture.Api.ReadBundle()!.Phase);
        Assert.Equal("harness-local-ca", IssuerOf(fixture.Api, "harness-tls"));
    }

    // The bundle outlives a replaced database, whose new instance follows it while nothing is registered.
    [PostgreSqlFact]
    public async Task AFreshDatabaseAdoptsTheBundlesInstanceButARegisteredOneRefuses()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var bundleInstance = Guid.NewGuid();
        fixture.Api.SeedBundle(fixture.Pki.Bundle(bundleInstance));
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(bundleInstance, (await fixture.Instances.GetInstanceAsync(Token)).InstanceId);

        // Any owner's registration protects the instance, whichever account would have noticed.
        await fixture.ActiveDeviceAsync(await fixture.AddOwnerAsync());
        fixture.Api.SeedBundle(fixture.Pki.Bundle(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Worker.TickAsync(Token));
    }

    [PostgreSqlFact]
    public async Task ARestartDuringAnApiOutageKeepsThePersistedTrustState()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var instance = await fixture.Instances.GetInstanceAsync(Token);
        fixture.Api.SeedBundle(fixture.Pki.Bundle(instance.InstanceId));
        await fixture.Worker.TickAsync(Token);
        var restarted = new CompanionTrustView();
        var settings = new HttpsAutomationSettings(true, new Uri("https://kubernetes.invalid/"), "harness",
            Path.Combine(fixture.Directory, "token"), "/ca.crt", "/public-ca.crt", "nginx", "");
        var client = settings.CreateApiClient(new HttpClient(fixture.Api, disposeHandler: false) { BaseAddress = settings.ApiBaseUrl });
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        var automation = new KubernetesHttpsAutomation(settings, client, fixture.Instances, restarted, fixture.Time, NullLogger<KubernetesHttpsAutomation>.Instance);
        var worker = new CompanionLifecycleWorker(settings, new CompanionTrustBundleClient("harness", client), restarted, fixture.Instances,
            fixture.Devices, new KubernetesCertificateSigner(settings, client), automation, readiness, fixture.Time, NullLogger<CompanionLifecycleWorker>.Instance);
        fixture.Api.FailWhen = (_, _) => true;
        await Assert.ThrowsAnyAsync<Exception>(() => worker.TickAsync(Token));
        Assert.NotNull(restarted.Document);
        Assert.Single(restarted.AcceptedKeys);
        // And the hostname the origin gate needs comes from PostgreSQL alone.
        Assert.True((await fixture.Instances.GetAsync(Token)).Known);
    }

    [PostgreSqlFact]
    public async Task StartupBackfillsTheManagedHostnameFromTheCertificate()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Unchanged, Token);
        await fixture.Instances.SetManagedHostnameAsync(null, Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("harness.example.test", (await fixture.Instances.GetInstanceAsync(Token)).ManagedHostname);
    }

    [PostgreSqlFact]
    public async Task DisableRemovesLeavesButRetainsRootsAndTheDeviceCa()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("companion.example.test"), Token);
        var status = await fixture.Automation.DisableAsync(Token);
        Assert.False(status.Configured);
        foreach (var removed in new[] { "harness-tls", "harness-companion-tls" })
            Assert.False(fixture.Api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate(removed)), removed);
        foreach (var kept in new[] { "harness-local-ca", "harness-device-ca" })
            Assert.True(fixture.Api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate(kept)), kept);
        Assert.DoesNotContain(fixture.Api.Objects.Keys, key => key.EndsWith("/ingresses/harness", StringComparison.Ordinal));
        var instance = await fixture.Instances.GetInstanceAsync(Token);
        Assert.Null(instance.ManagedHostname);
        Assert.Null(instance.CompanionHostname);
        Assert.Equal(new ManagedHostname(true, null), await fixture.Instances.GetAsync(Token));
    }

    // In production the server's Ingress Role is gone, so one Ingress request would fail the whole
    // operation. The fake refuses them as that Role's absence would, and the log shows none was sent.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IngressRequestsFollowTheSetting(bool manageIngress)
    {
        await using var fixture = await Fixture.CreateAsync(schema, manageIngress);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        if (!manageIngress) fixture.Api.FailWhen = (_, path) => path.Contains("/ingresses/", StringComparison.Ordinal);

        var configured = await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("companion.example.test"), Token);
        Assert.Equal("harness.example.test", configured.Hostname);
        var status = await fixture.Automation.GetStatusAsync(Token);
        Assert.Equal("harness.example.test", status.Hostname);
        if (!manageIngress) Assert.Equal("ready", status.State);
        var disabled = await fixture.Automation.DisableAsync(Token);
        Assert.False(disabled.Configured);
        Assert.False(fixture.Api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate("harness-tls")));

        string[] requests;
        lock (fixture.Api.Requests) requests = [.. fixture.Api.Requests];
        var ingress = requests.Where(request => request.Contains("/ingresses/", StringComparison.Ordinal)).ToArray();
        if (manageIngress)
        {
            // The sensitivity of the assertion below: these operations do reach the Ingress when managing it.
            Assert.Contains(ingress, request => request.StartsWith("PATCH ", StringComparison.Ordinal));
            Assert.Contains(ingress, request => request.StartsWith("GET ", StringComparison.Ordinal));
            Assert.Contains(ingress, request => request.StartsWith("DELETE ", StringComparison.Ordinal));
        }
        else Assert.Empty(ingress);
    }

    [PostgreSqlFact]
    public async Task MaintenanceExpiresSetupsAndRetriesCertificateRequestDeletion()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var (device, enrollment) = await fixture.Devices.CreateEnrollmentAsync(fixture.Owner.Id, "linux", "x86_64", "installer", fixture.Time.Now.AddMinutes(1), Token);
        Assert.Equal(SetupSecretResult.Replaced, await fixture.Devices.ReplaceSetupSecretAsync(fixture.Owner.Id, enrollment.Id, new byte[32], null, null, fixture.Time.Now, Token));
        fixture.Time.Now += TimeSpan.FromMinutes(2);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("expired", (await fixture.Devices.GetEnrollmentAsync(fixture.Owner.Id, enrollment.Id, Token))!.State);
        Assert.Equal("pending", (await fixture.Devices.GetDeviceAsync(fixture.Owner.Id, device.Id, Token))!.State);
    }

    private static DeviceStateUpdate UrlAck(string url) =>
        new(null, null, null, null, null, null, null, null, null, url, null, null, null, null);

    // What the serving role can do with no owner set: count and name accounts through the narrow functions, and
    // read no device. Each function is pinned, runs as the migration role, returns only IDs or counts, and has no
    // grant to PUBLIC.
    [PostgreSqlFact]
    public async Task TheNarrowFunctionsAreTheOnlyPathWithNoOwnerAndReturnOnlyIdsAndCounts()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var device = await fixture.ActiveDeviceAsync(fixture.Owner.Id, urlError: "no such host");
        await using var runtime = new NpgsqlConnection(schema.RuntimeConnectionString);
        await runtime.OpenAsync(Token);
        async Task<object?> AsRuntimeAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, runtime);
            command.Parameters.AddWithValue("device", device);
            return await command.ExecuteScalarAsync(Token);
        }
        Assert.Equal(PrivatePostgresSchema.RuntimeRole, await AsRuntimeAsync("SELECT current_user"));
        foreach (var table in new[] { "companion_devices", "companion_enrollments", "companion_issuances", "companion_renewal_challenges", "companion_device_calls", "companion_device_outputs" })
            Assert.Equal(0L, await AsRuntimeAsync($"SELECT count(*) FROM {table}"));
        Assert.Equal(fixture.Owner.Id, await AsRuntimeAsync("SELECT harness_companion_device_owner(@device)"));
        Assert.Equal(DBNull.Value, await AsRuntimeAsync($"SELECT harness_companion_device_owner('{Guid.NewGuid()}')"));
        Assert.Equal(1, await AsRuntimeAsync("SELECT harness_companion_registered_device_count()"));
        Assert.Equal(1, await AsRuntimeAsync("SELECT harness_companion_unacknowledged_url_device_count('https://x')"));
        Assert.Equal(fixture.Owner.Id, await AsRuntimeAsync("SELECT harness_companion_owners_with_url_errors()"));

        await using var owner = new NpgsqlConnection(fixture.ConnectionString);
        await owner.OpenAsync(Token);
        await using var read = new NpgsqlCommand("""
            SELECT p.proname, p.prosecdef, p.prorettype::regtype::text, p.proretset, p.proconfig::text, current_schema(),
                   EXISTS (SELECT 1 FROM aclexplode(p.proacl) acl WHERE acl.grantee = 0)
            FROM pg_proc p WHERE p.pronamespace = current_schema()::regnamespace AND p.proname LIKE 'harness\_companion\_%'
            """, owner);
        var functions = 0;
        await using var reader = await read.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            functions++;
            Assert.True(reader.GetBoolean(1), reader.GetString(0));
            Assert.Contains(reader.GetString(2), new[] { "uuid", "integer" });
            Assert.Equal($"{{search_path={reader.GetString(5)},pg_temp}}", reader.GetString(4).Replace(" ", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal));
            Assert.False(reader.GetBoolean(6), reader.GetString(0));
        }
        Assert.Equal(6, functions);
    }

    [PostgreSqlFact]
    public async Task CompanionTablesAreClassifiedForRowLevelSecurity()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Token);
        await using var read = new NpgsqlCommand("""
            SELECT c.relname, c.relrowsecurity FROM pg_class c
            WHERE c.relnamespace = current_schema()::regnamespace AND c.relkind = 'r' AND c.relname LIKE 'companion\_%' OR c.oid = 'harness_instance'::regclass
            """, connection);
        var tables = 0;
        await using var reader = await read.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            tables++;
            var name = reader.GetString(0);
            if (name is "companion_instances" or "harness_instance")
            {
                Assert.Contains(name, RowLevelSecurity.UnprotectedTables);
                Assert.False(reader.GetBoolean(1), name);
            }
            else
            {
                Assert.Contains(name, RowLevelSecurity.OwnerColumnTables);
                Assert.True(reader.GetBoolean(1), name);
            }
        }
        Assert.Equal(8, tables);
    }

    // AC91: the old name waits for every owner's devices. One owner's acknowledgment cannot end it for
    // another's, nor can it be made on another's behalf; the 30-day overlap still ends it for a device behind.
    [PostgreSqlFact]
    public async Task AHostnameChangeDoesNotCompleteOnOneOwnersAcknowledgment()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("first.example.test"), Token);
        var other = await fixture.AddOwnerAsync();
        var mine = await fixture.ActiveDeviceAsync(fixture.Owner.Id, "https://first.example.test");
        var theirs = await fixture.ActiveDeviceAsync(other, "https://first.example.test");
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("second.example.test"), Token);

        await fixture.Devices.ApplyDeviceStateAsync(fixture.Owner.Id, mine, UrlAck("https://second.example.test"), fixture.Time.Now, Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["second.example.test", "first.example.test"], DnsNames(fixture.Api));
        Assert.Equal("first.example.test", (await fixture.Instances.GetInstanceAsync(Token)).CompanionPreviousHostname);

        // A write naming the wrong owner lands nowhere.
        await fixture.Devices.ApplyDeviceStateAsync(fixture.Owner.Id, theirs, UrlAck("https://second.example.test"), fixture.Time.Now, Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["second.example.test", "first.example.test"], DnsNames(fixture.Api));

        await fixture.Devices.ApplyDeviceStateAsync(other, theirs, UrlAck("https://second.example.test"), fixture.Time.Now, Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["second.example.test"], DnsNames(fixture.Api));
        Assert.Null((await fixture.Instances.GetInstanceAsync(Token)).CompanionPreviousHostname);

        // A revoked device is not eligible, and the overlap still ends the wait for an active one behind.
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("third.example.test"), Token);
        await fixture.Devices.RevokeDeviceAsync(other, theirs, fixture.Time.Now, Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["third.example.test", "second.example.test"], DnsNames(fixture.Api));
        fixture.Time.Now += HttpsAutomationSettings.CompanionHostnameOverlap + TimeSpan.FromMinutes(1);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(["third.example.test"], DnsNames(fixture.Api));
    }

    // AC91's root half: staging ends at its date, so no owner's acknowledgment of the successor can end it.
    [PostgreSqlFact]
    public async Task ARootTransitionDoesNotCompleteOnOneOwnersAcknowledgment()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("companion.example.test"), Token);
        await fixture.StageAsync(TimeSpan.FromDays(10));
        await fixture.ActiveDeviceAsync(fixture.Owner.Id, rootAck: 2);
        await fixture.ActiveDeviceAsync(await fixture.AddOwnerAsync());
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("staging", fixture.Api.ReadBundle()!.Phase);
        Assert.Equal(1, fixture.Api.ReadBundle()!.ActiveGeneration);
        Assert.Equal("harness-local-ca", IssuerOf(fixture.Api, "harness-tls"));
        var instance = await fixture.Instances.GetInstanceAsync(Token);
        Assert.Equal("staging", instance.TransitionPhase);
        Assert.Equal(1, instance.TrustGeneration);
    }

    // One proxy serves every owner's devices, so its reload evidence counts them all.
    [PostgreSqlFact]
    public async Task ProxyCertificateEvidenceCountsEveryOwnersDevices()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        foreach (var owner in new[] { fixture.Owner.Id, other })
        {
            var device = await fixture.ActiveDeviceAsync(owner);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var online = new NpgsqlCommand(
                "UPDATE companion_devices SET session_generation = 1, last_seen_at = clock_timestamp(), server_cert_not_after = @old WHERE id = @id", connection);
            online.Parameters.AddWithValue("id", device);
            online.Parameters.AddWithValue("old", DateTimeOffset.UtcNow.AddDays(1));
            await online.ExecuteNonQueryAsync(Token);
        }
        Assert.Equal(2, await fixture.Instances.CountDevicesBehindCompanionCertificateAsync(DateTimeOffset.UtcNow.AddDays(30), Token));
    }

    // Issuance cleanup reaches every owner a page at a time, and each owner's work stays that owner's.
    [PostgreSqlFact]
    public async Task MaintenanceReachesEveryOwnerInBoundedPages()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var owners = new List<Guid> { fixture.Owner.Id };
        for (var index = 0; index < CompanionDeviceStore.MaxMaintenanceOwnersPerTick; index++) owners.Add(await fixture.AddOwnerAsync());
        var setups = new List<(Guid Owner, Guid Enrollment)>();
        foreach (var owner in owners)
        {
            var (_, enrollment) = await fixture.Devices.CreateEnrollmentAsync(owner, "linux", "x86_64", "installer", fixture.Time.Now.AddMinutes(1), Token);
            setups.Add((owner, enrollment.Id));
        }
        fixture.Time.Now += TimeSpan.FromMinutes(2);
        var due = await fixture.Devices.ListOwnersDueForMaintenanceAsync(fixture.Time.Now, Token);
        Assert.Equal(CompanionDeviceStore.MaxMaintenanceOwnersPerTick, due.Count);

        await fixture.Worker.TickAsync(Token);
        var states = new List<string>();
        foreach (var (owner, enrollment) in setups) states.Add((await fixture.Devices.GetEnrollmentAsync(owner, enrollment, Token))!.State);
        Assert.Equal(CompanionDeviceStore.MaxMaintenanceOwnersPerTick, states.Count(state => state == "expired"));
        Assert.Single(states, state => state == "pending");

        await fixture.Worker.TickAsync(Token);
        foreach (var (owner, enrollment) in setups)
            Assert.Equal("expired", (await fixture.Devices.GetEnrollmentAsync(owner, enrollment, Token))!.State);
        Assert.Empty(await fixture.Devices.ListOwnersDueForMaintenanceAsync(fixture.Time.Now, Token));
    }

    [PostgreSqlFact]
    public async Task CertificateRequestCleanupReachesEveryOwner()
    {
        await using var fixture = await Fixture.CreateAsync(schema);
        var other = await fixture.AddOwnerAsync();
        var operations = new List<Guid>();
        foreach (var owner in new[] { fixture.Owner.Id, other })
        {
            var device = await fixture.ActiveDeviceAsync(owner);
            var operation = Guid.NewGuid();
            operations.Add(operation);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(Token);
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO companion_issuances (operation_id, owner_user_id, device_id, kind, state, csr_der, csr_sha256, public_key_spki, spki_sha256,
                    issuer_generation, request_name, failure, completed_at)
                VALUES (@operation, @owner, @device, 'renewal', 'failed', '\x00', decode(repeat('00', 32), 'hex'), '\x00', decode(repeat('00', 32), 'hex'),
                    1, @name, 'registration_removed', clock_timestamp())
                """, connection);
            insert.Parameters.AddWithValue("operation", operation);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.AddWithValue("device", device);
            insert.Parameters.AddWithValue("name", CompanionEnrollmentService.RequestName(operation));
            await insert.ExecuteNonQueryAsync(Token);
        }
        await fixture.Worker.TickAsync(Token);
        string[] requests;
        lock (fixture.Api.Requests) requests = [.. fixture.Api.Requests];
        foreach (var operation in operations)
            Assert.Contains(requests, request => request.StartsWith("DELETE ", StringComparison.Ordinal)
                && request.EndsWith(CompanionEnrollmentService.RequestName(operation), StringComparison.Ordinal));
        Assert.Empty(await fixture.Devices.ListUndeletedRequestsAsync(fixture.Owner.Id, Token));
        Assert.Empty(await fixture.Devices.ListUndeletedRequestsAsync(other, Token));
    }

    [Fact]
    public void TheStatusRecordsSerializeForTheOwnerApi()
    {
        var json = JsonSerializer.Serialize(new HttpsCompanionStatus("c", "p", "https://c", "ready", null, "172.16.8.19", null, true, null, false),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        Assert.Equal("172.16.8.19", document.RootElement.GetProperty("externalAddress").GetString());
        Assert.False(document.RootElement.GetProperty("proxyCertificateStale").GetBoolean());
    }
}
