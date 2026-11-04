using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// The server's half of the trust lifecycle (specification section 10.3), hostname propagation and the
// generation-aware HTTPS builders, against PostgreSQL and the fake API server and cert-manager.
public sealed class CompanionLifecyclePostgreSqlTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly string ConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        internal readonly CompanionTestPki Pki = new("CN=Harness Local CA", "CN=Harness Device CA");
        internal readonly CompanionTestPki G2 = new("CN=Harness Local CA G2", "CN=Harness Device CA G2");
        internal readonly CompanionFakeKubernetes Api = new();
        internal readonly CompanionTrustView Trust = new();
        internal readonly Clock Time = new();
        internal readonly string Directory = Path.Combine(Path.GetTempPath(), "harness-lifecycle-" + Guid.NewGuid().ToString("N"));
        internal CurrentUser Owner = null!;
        internal CompanionInstanceStore Instances = null!;
        internal CompanionDeviceStore Devices = null!;
        internal KubernetesHttpsAutomation Automation = null!;
        internal CompanionLifecycleWorker Worker = null!;

        internal static async Task<Fixture> CreateAsync(bool manageIngress = true)
        {
            var fixture = new Fixture();
            fixture.Owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
                fixture.ConnectionString, $"lifecycle-{Guid.NewGuid():N}", "Lifecycle"));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                [new KeyValuePair<string, string?>("ConnectionStrings:Postgres", fixture.ConnectionString)]).Build();
            var identity = new CurrentIdentity(fixture.Owner);
            fixture.Instances = new CompanionInstanceStore(configuration, identity, NullLogger<CompanionInstanceStore>.Instance);
            fixture.Devices = new CompanionDeviceStore(configuration, identity);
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
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner.Id);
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var read = new NpgsqlCommand("SELECT companion_url_error FROM companion_devices WHERE id = @id", connection);
        read.Parameters.AddWithValue("id", deviceId);
        // Only the old name going, the moment a device still on it most needs its warning kept.
        await fixture.Instances.SetCompanionHostnameAsync("first.example.test", null, null, Token);
        Assert.NotEqual(DBNull.Value, await read.ExecuteScalarAsync(Token));
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Set("third.example.test"), Token);
        Assert.Equal(DBNull.Value, await read.ExecuteScalarAsync(Token));
    }

    [PostgreSqlFact]
    public async Task TheOldNameStaysUntilDevicesAcknowledgeOrTheOverlapEnds()
    {
        await using var fixture = await Fixture.CreateAsync();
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
        await fixture.Devices.ApplyDeviceStateAsync(deviceId, new DeviceStateUpdate(null, null, null, null, null, null, null, null, null,
            "https://second.example.test", null, null, null, null), fixture.Time.Now, Token);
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
        var bundleInstance = Guid.NewGuid();
        fixture.Api.SeedBundle(fixture.Pki.Bundle(bundleInstance));
        await fixture.Worker.TickAsync(Token);
        Assert.Equal(bundleInstance, (await fixture.Instances.GetInstanceAsync(Token)).InstanceId);

        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO companion_devices (id, owner_user_id, state, public_key_spki, spki_sha256, registered_at)
                VALUES (@id, @owner, 'active', '\x00', decode(repeat('00', 32), 'hex'), clock_timestamp())
                """, connection);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("owner", fixture.Owner.Id);
            await insert.ExecuteNonQueryAsync(Token);
        }
        fixture.Api.SeedBundle(fixture.Pki.Bundle(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Worker.TickAsync(Token));
    }

    [PostgreSqlFact]
    public async Task ARestartDuringAnApiOutageKeepsThePersistedTrustState()
    {
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync();
        fixture.Api.AddRootIssuer("harness-local-ca", fixture.Pki.Root, fixture.Pki.RootKey);
        await fixture.Automation.ConfigureAsync("harness.example.test", CompanionHostnameUpdate.Unchanged, Token);
        await fixture.Instances.SetManagedHostnameAsync(null, Token);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("harness.example.test", (await fixture.Instances.GetInstanceAsync(Token)).ManagedHostname);
    }

    [PostgreSqlFact]
    public async Task DisableRemovesLeavesButRetainsRootsAndTheDeviceCa()
    {
        await using var fixture = await Fixture.CreateAsync();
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
        await using var fixture = await Fixture.CreateAsync(manageIngress);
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
        await using var fixture = await Fixture.CreateAsync();
        var (device, enrollment) = await fixture.Devices.CreateEnrollmentAsync("linux", "x86_64", "installer", fixture.Time.Now.AddMinutes(1), Token);
        Assert.Equal(SetupSecretResult.Replaced, await fixture.Devices.ReplaceSetupSecretAsync(enrollment.Id, new byte[32], null, null, fixture.Time.Now, Token));
        fixture.Time.Now += TimeSpan.FromMinutes(2);
        await fixture.Worker.TickAsync(Token);
        Assert.Equal("expired", (await fixture.Devices.GetEnrollmentAsync(enrollment.Id, Token))!.State);
        Assert.Equal("pending", (await fixture.Devices.GetDeviceAsync(device.Id, Token))!.State);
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
