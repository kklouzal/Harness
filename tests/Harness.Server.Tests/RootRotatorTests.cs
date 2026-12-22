using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Harness.Server.Tests;

// The rotator's schedule, idempotency and products, against the fake API server and cert-manager.
public sealed class RootRotatorTests : IDisposable
{
    private static readonly Guid Instance = Guid.Parse("7d8f9a10-1111-4222-8333-444455556666");
    private readonly CompanionTestPki _pki = new("CN=Harness Local CA", "CN=Harness Device CA");
    private readonly CompanionFakeKubernetes _api = new();
    private readonly string _tokenPath = Path.GetTempFileName();

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public RootRotatorTests()
    {
        File.WriteAllText(_tokenPath, new string('t', 32));
        _api.AddRootIssuer("harness-local-ca", _pki.Root, _pki.RootKey);
        _api.SeedBundle(_pki.Bundle(Instance));
    }

    public void Dispose()
    {
        File.Delete(_tokenPath);
        _pki.Dispose();
        _api.Dispose();
    }

    private RootRotator Rotator(TimeProvider time, bool rotateNow = false, TimeSpan? startBefore = null, TimeSpan? stage = null, TimeSpan? cleanup = null, CompanionFakeKubernetes? api = null, string rootDuration = "175200h")
    {
        var options = new RootRotatorOptions(
            new Uri("https://kubernetes.invalid/"), _tokenPath, "/ca.crt", "harness", rotateNow,
            startBefore ?? RootRotatorOptions.DefaultStartBeforeExpiry,
            stage ?? RootRotatorOptions.DefaultStageWindow,
            cleanup ?? RootRotatorOptions.DefaultCleanupAfterCutover,
            rootDuration, "8760h", "2160h", TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(5));
        var client = new KubernetesApiClient(options.ApiBaseUrl, _tokenPath, "/ca.crt", "harness-root-rotator",
            new HttpClient(api ?? _api, disposeHandler: false) { BaseAddress = options.ApiBaseUrl });
        return new RootRotator(client, options, time, TextWriter.Null);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A76: a day with nothing due does nothing at all.
    [Fact]
    public void ASetupFileLeavesOutARootWithAPublishedRetirement()
    {
        var bundle = _pki.Bundle(Instance);
        var old = bundle.Generations[0];
        var staged = bundle with { Generations = [old, new TrustBundleGeneration(2, "new root", null, "cross", null)] };
        Assert.Equal([old.RootPem, "new root"], staged.RootsForNewInstalls());
        // The real rehearsal: a machine whose helper had retired the old root was asked for elevation to add it back.
        var retired = bundle with { Generations = [old with { RetirementPem = "retirement" }, new TrustBundleGeneration(2, "new root", null, "cross", null)] };
        Assert.Equal(["new root"], retired.RootsForNewInstalls());
    }

    [Fact]
    public async Task ADayWithNothingDueWritesNothing()
    {
        var rotator = Rotator(new Clock(DateTimeOffset.UtcNow));
        Assert.Equal(RootRotatorResult.NothingDue, await rotator.RunOnceAsync(Token));
        Assert.All(_api.Requests, request => Assert.StartsWith("GET ", request, StringComparison.Ordinal));
        Assert.Equal(1, _api.ReadBundle()!.ActiveGeneration);
        Assert.Equal("stable", _api.ReadBundle()!.Phase);
    }

    [Fact]
    public async Task NoBundleMeansNothingIsInstalledYet()
    {
        _api.Objects.Remove(CompanionFakeKubernetes.Bundle);
        Assert.Equal(RootRotatorResult.NoBundle, await Rotator(TimeProvider.System).RunOnceAsync(Token));
    }

    // Starts by itself 730 days before the active root expires.
    [Fact]
    public async Task ATransitionStartsOnScheduleFromTheActiveRootsNotAfter()
    {
        var expiry = new DateTimeOffset(_pki.Root.NotAfter.ToUniversalTime());
        var justBefore = expiry - RootRotatorOptions.DefaultStartBeforeExpiry - TimeSpan.FromMinutes(1);
        Assert.Equal(RootRotatorResult.NothingDue, await Rotator(new Clock(justBefore)).RunOnceAsync(Token));
        var due = expiry - RootRotatorOptions.DefaultStartBeforeExpiry + TimeSpan.FromMinutes(1);
        Assert.Equal(RootRotatorResult.Staged, await Rotator(new Clock(due)).RunOnceAsync(Token));
        var bundle = _api.ReadBundle()!;
        Assert.Equal("staging", bundle.Phase);
        Assert.Equal(1, bundle.ActiveGeneration);
        Assert.Equal(2, bundle.TransitionGeneration);
        Assert.Equal(due + RootRotatorOptions.DefaultStageWindow, bundle.CutoverAt);
        // 365 days after cutover or at the old root's expiry, whichever is first.
        Assert.Equal(due + RootRotatorOptions.DefaultStageWindow + RootRotatorOptions.DefaultCleanupAfterCutover > expiry ? expiry : due + RootRotatorOptions.DefaultStageWindow + RootRotatorOptions.DefaultCleanupAfterCutover, bundle.CleanupAt);
    }

    [Fact]
    public async Task StagingProducesAVerifiableCrossCertificateAndNewGenerationObjects()
    {
        Assert.Equal(RootRotatorResult.Staged, await Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token));
        var bundle = _api.ReadBundle()!;
        var staged = bundle.Generation(2)!;

        using var newRoot = X509Certificate2.CreateFromPem(staged.RootPem);
        using var cross = X509Certificate2.CreateFromPem(staged.CrossPem!);
        using var deviceCa = X509Certificate2.CreateFromPem(staged.DeviceCaPem!);
        Assert.Equal("CN=Harness Local CA G2", newRoot.Subject);
        Assert.True(cross.SubjectName.RawData.AsSpan().SequenceEqual(newRoot.SubjectName.RawData));
        Assert.True(cross.PublicKey.EncodedKeyValue.RawData.AsSpan().SequenceEqual(newRoot.PublicKey.EncodedKeyValue.RawData));
        Assert.True(CompanionCertificates.IsCertificateAuthority(cross));
        Assert.True(CompanionCertificates.IsSignedBy(cross, _pki.Root.GetECDsaPublicKey()!), "the current root must directly sign the cross-certificate");
        var san = cross.Extensions.First(extension => extension.Oid?.Value == "2.5.29.17");
        Assert.True(CompanionCertificates.TryReadSingleUriSan(san.RawData, out var uri));
        Assert.Equal($"urn:harness:root:{Instance:D}:2", uri);
        Assert.True(CompanionCertificates.IsSignedBy(deviceCa, newRoot.GetECDsaPublicKey()!));

        // The root is a Secret the rotator made, and no Certificate: nothing could carry a renewed root to a device.
        Assert.False(_api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate("harness-local-ca-g2")));
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Secret("harness-local-ca-g2")));
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Issuer("harness-local-ca-g2")));
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate("harness-device-ca-g2")));
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Issuer("harness-device-issuer-g2")));
        Assert.False(_api.Objects.ContainsKey(CompanionFakeKubernetes.CertificateRequest("harness-cross-g2")));

        // Staging: the proxy accepts both roots, and still serves no cross-certificate.
        Assert.Contains(_pki.RootPem.Trim(), _api.BundleData(TrustBundleDocument.ClientRootsKey), StringComparison.Ordinal);
        Assert.Contains(staged.RootPem.Trim(), _api.BundleData(TrustBundleDocument.ClientRootsKey), StringComparison.Ordinal);
        Assert.Equal(string.Empty, _api.BundleData(TrustBundleDocument.CrossCertificatesKey));
    }

    // A76: no key is ever read, and the rotator's own Secret is the root it published.
    [Fact]
    public async Task NoSecretIsEverReadAndTheKeyGoesOnlyIntoItsSecret()
    {
        await Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token);
        Assert.DoesNotContain(_api.Requests, request => request.StartsWith("GET ", StringComparison.Ordinal) && request.Contains("/secrets", StringComparison.Ordinal));
        AssertConsistentlyStaged(_api, 2);
        var secret = _api.Objects[CompanionFakeKubernetes.Secret("harness-local-ca-g2")];
        Assert.Equal("kubernetes.io/tls", secret["type"]!.GetValue<string>());
        Assert.Equal(2, secret["data"]!.AsObject().Count);
        // Public data only anywhere a person or a device can read.
        Assert.DoesNotContain("PRIVATE KEY", _api.BundleData(TrustBundleDocument.DocumentKey), StringComparison.Ordinal);
        Assert.Null(_api.ReadBundle()!.Pending);
    }

    private void AssertConsistentlyStaged(CompanionFakeKubernetes api, int generation)
    {
        var bundle = api.ReadBundle()!;
        Assert.Equal("staging", bundle.Phase);
        Assert.Equal(generation, bundle.TransitionGeneration);
        Assert.Null(bundle.Pending);
        var staged = bundle.Generation(generation)!;
        var secret = api.Objects[CompanionFakeKubernetes.Secret($"harness-local-ca-g{generation}")]["data"]!;
        var storedRoot = System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(secret["tls.crt"]!.GetValue<string>()));
        var storedKey = System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(secret["tls.key"]!.GetValue<string>()));
        Assert.Equal(staged.RootPem, storedRoot);
        using var root = X509Certificate2.CreateFromPem(staged.RootPem);
        using var key = ECDsa.Create();
        key.ImportFromPem(storedKey);
        Assert.Equal(root.PublicKey.EncodedKeyValue.RawData, X509Certificate2.CreateFromPem(staged.RootPem).PublicKey.EncodedKeyValue.RawData);
        Assert.Equal(root.GetECDsaPublicKey()!.ExportSubjectPublicKeyInfo(), key.ExportSubjectPublicKeyInfo());
        using var cross = X509Certificate2.CreateFromPem(staged.CrossPem!);
        using var oldRoot = X509Certificate2.CreateFromPem(bundle.Generation(generation - 1)!.RootPem);
        Assert.Equal(root.PublicKey.EncodedKeyValue.RawData, cross.PublicKey.EncodedKeyValue.RawData);
        Assert.True(CompanionCertificates.IsSignedBy(cross, oldRoot.GetECDsaPublicKey()!));
        // A leaf names its issuer's identifier, so a client going through the cross-certificate compares them.
        Assert.Equal(cross.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Single().SubjectKeyIdentifier,
            root.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Single().SubjectKeyIdentifier);
        using var deviceCa = X509Certificate2.CreateFromPem(staged.DeviceCaPem!);
        Assert.True(CompanionCertificates.IsSignedBy(deviceCa, root.GetECDsaPublicKey()!));
    }

    // A76: every request of a first transition, failing before it takes effect and failing after. A killed Job is one of
    // these. The next run must finish with the one key that exists, and nothing must have been published before that.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AJobKilledAtAnyRequestLeavesNothingDependingOnALostKey(bool afterItTookEffect)
    {
        for (var failing = 0; ; failing++)
        {
            using var api = new CompanionFakeKubernetes();
            api.AddRootIssuer("harness-local-ca", _pki.Root, _pki.RootKey);
            api.SeedBundle(_pki.Bundle(Instance));
            var seen = 0;
            var fail = (string _, string _) => seen++ == failing;
            if (afterItTookEffect) api.LoseAnswerWhen = fail; else api.FailWhen = fail;
            var first = Rotator(TimeProvider.System, rotateNow: true, api: api);
            var finished = false;
            try
            {
                Assert.Equal(RootRotatorResult.Staged, await first.RunOnceAsync(Token));
                finished = true;
            }
            catch (Exception exception) when (RootRotator.IsExpectedFailure(exception))
            {
                var bundle = api.ReadBundle()!;
                // A generation is published only with a Secret behind it.
                if (bundle.Generation(2) is not null) Assert.True(api.Objects.ContainsKey(CompanionFakeKubernetes.Secret("harness-local-ca-g2")), $"request {failing}");
            }
            api.FailWhen = null;
            api.LoseAnswerWhen = null;
            if (finished)
            {
                Assert.True(failing > 8, "the injection must have reached every step");
                return;
            }
            // The daily run: it was only a person's Job that asked, and the pending record, if any, carries the request on.
            var bundleAfter = api.ReadBundle()!;
            var next = bundleAfter.Pending is null && bundleAfter.Generation(2) is null
                ? Rotator(TimeProvider.System, rotateNow: true, api: api)
                : Rotator(TimeProvider.System, api: api);
            var result = await next.RunOnceAsync(Token);
            Assert.True(result is RootRotatorResult.Staged or RootRotatorResult.StageInProgress, $"request {failing}: {result}");
            AssertConsistentlyStaged(api, 2);
        }
    }

    // The rotator cannot read what it stored, and a failed attempt with no Secret starts again with a fresh key.
    [Fact]
    public async Task AKeyThatWasNeverStoredIsReplacedAndItsCrossCertificateNeverPublished()
    {
        var created = 0;
        _api.LoseAnswerWhen = null;
        _api.FailWhen = (method, path) => method == "POST" && path.EndsWith("/secrets", StringComparison.Ordinal) && created++ == 1;
        await Assert.ThrowsAsync<HttpRequestException>(() => Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token));
        var lost = _api.ReadBundle()!.Pending!;
        Assert.False(_api.Objects.ContainsKey(CompanionFakeKubernetes.Secret("harness-local-ca-g2")));
        Assert.Null(_api.ReadBundle()!.Generation(2));
        _api.FailWhen = null;
        Assert.Equal(RootRotatorResult.Staged, await Rotator(TimeProvider.System).RunOnceAsync(Token));
        AssertConsistentlyStaged(_api, 2);
        Assert.NotEqual(lost.RootPem, _api.ReadBundle()!.Generation(2)!.RootPem);
        Assert.NotEqual(lost.CrossPem, _api.ReadBundle()!.Generation(2)!.CrossPem);
    }

    [Fact]
    public async Task ASecretWithNoValidRecordIsReportedAndNothingIsPublished()
    {
        _api.Objects[CompanionFakeKubernetes.Secret("harness-local-ca-g2")] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "Secret" };
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token));
        Assert.Contains("An administrator must delete that Secret", refused.Message, StringComparison.Ordinal);
        Assert.Equal("stable", _api.ReadBundle()!.Phase);
        Assert.Null(_api.ReadBundle()!.Generation(2));
    }

    // Spec 10.3: the server must not be able to cause a rotation, and it can write this bundle.
    [Fact]
    public async Task APendingRecordWithoutTheActiveRootsSignatureStartsNothing()
    {
        using var forged = new CompanionTestPki("CN=Harness Local CA G2", "CN=Forged Device CA");
        _api.SeedBundle(_pki.Bundle(Instance) with { Pending = new TrustBundlePending(2, forged.RootPem, forged.RootPem) });
        Assert.Equal(RootRotatorResult.NothingDue, await Rotator(TimeProvider.System).RunOnceAsync(Token));
        Assert.Equal("stable", _api.ReadBundle()!.Phase);
        Assert.DoesNotContain(_api.Requests, request => request.StartsWith("POST ", StringComparison.Ordinal));

        _api.Objects[CompanionFakeKubernetes.Secret("harness-local-ca-g2")] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "Secret" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token));
        Assert.Null(_api.ReadBundle()!.Generation(2));
    }

    [Fact]
    public void APendingRecordIsNotTrustDataAndHoldsNoKey()
    {
        var bundle = _pki.Bundle(Instance) with { Pending = new TrustBundlePending(2, "root", "cross") };
        Assert.Equal(_pki.RootPem, bundle.RenderClientRoots());
        Assert.Equal(string.Empty, bundle.RenderCrossCertificates());
        Assert.DoesNotContain(bundle.RootsForNewInstalls(), root => root == "root");
        var withKey = _pki.Bundle(Instance) with { Pending = new TrustBundlePending(2, "-----BEGIN EC PRIVATE KEY-----", "cross") };
        Assert.Throws<InvalidDataException>(() => TrustBundleDocument.Parse(withKey.Serialize()));
    }

    // Owner, 2026-11-04: a suspected problem does not wait for the old root to expire.
    [Fact]
    public async Task ASecondTransitionStartsOnceTheFirstHasCutOverBringingItsCleanupForward()
    {
        var start = DateTimeOffset.UtcNow;
        var first = await CutOverAsync(start);
        foreach (var name in new[] { "harness-local-ca", "harness-device-ca" })
            _api.Objects[CompanionFakeKubernetes.Certificate(name)] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "Certificate" };

        // Nobody asked: the first transition's cleanup keeps its own date.
        Assert.Equal(RootRotatorResult.NothingDue, await Rotator(new Clock(start.AddMinutes(5))).RunOnceAsync(Token));
        Assert.Null(_api.ReadBundle()!.Generation(1)!.RetirementPem);

        var asked = start.AddMinutes(10);
        Assert.Equal(RootRotatorResult.Staged, await Rotator(new Clock(asked), rotateNow: true).RunOnceAsync(Token));
        AssertConsistentlyStaged(_api, 3);
        var bundle = _api.ReadBundle()!;
        Assert.Equal(2, bundle.ActiveGeneration);
        Assert.Equal(asked, bundle.StartedAt);
        Assert.Equal(asked + RootRotatorOptions.DefaultStageWindow, bundle.CutoverAt);
        Assert.NotEqual(first.CutoverAt, bundle.CutoverAt);

        // The old step stays published for a device still on it, now with its retirement, signed by the root it gave way to.
        var old = bundle.Generation(1)!;
        Assert.NotNull(old.RetirementPem);
        using var retirement = X509Certificate2.CreateFromPem(old.RetirementPem!);
        using var g2 = X509Certificate2.CreateFromPem(bundle.Generation(2)!.RootPem);
        Assert.True(CompanionCertificates.IsSignedBy(retirement, g2.GetECDsaPublicKey()!));
        Assert.False(_api.Objects.ContainsKey(CompanionFakeKubernetes.Secret("harness-local-ca")));
        Assert.False(_api.Objects.ContainsKey(CompanionFakeKubernetes.Certificate("harness-local-ca")));
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Issuer("harness-local-ca-g2")));

        // Staging: the active root and the new one authenticate; a new setup file skips the retired one.
        Assert.Equal(g2.ExportCertificatePem().Trim(), bundle.RenderClientRoots().Split("-----END CERTIFICATE-----")[0].Trim() + "\n-----END CERTIFICATE-----");
        Assert.Equal(2, bundle.AcceptedClientGenerations().Count());
        Assert.DoesNotContain(old.RootPem, bundle.RootsForNewInstalls());

        // At the next cutover the chain goes back to every older root still published, newest first.
        var next = bundle with { ActiveGeneration = 3, Phase = "cutover" };
        Assert.Equal(next.Generation(3)!.CrossPem + next.Generation(2)!.CrossPem, next.RenderCrossCertificates());

        // A further run with the flag waits for that cutover.
        Assert.Equal(RootRotatorResult.StageInProgress, await Rotator(new Clock(asked.AddMinutes(1)), rotateNow: true).RunOnceAsync(Token));
        _api.SeedBundle(next);
        Assert.Equal(RootRotatorResult.NothingDue, await Rotator(new Clock(asked.AddMinutes(2))).RunOnceAsync(Token));
        Assert.Equal(RootRotatorResult.Staged, await Rotator(new Clock(asked.AddMinutes(3)), rotateNow: true).RunOnceAsync(Token));
        AssertConsistentlyStaged(_api, 4);
    }

    [Fact]
    public async Task ACleanupRefusedOnTheWayIntoASecondTransitionStartsNothing()
    {
        var start = DateTimeOffset.UtcNow;
        await CutOverAsync(start);
        _api.FailWhen = (method, path) => method == "DELETE" && path == CompanionFakeKubernetes.Secret("harness-local-ca");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Rotator(new Clock(start.AddHours(1)), rotateNow: true).RunOnceAsync(Token));
        Assert.Contains("Cleanup is blocked", failure.Message, StringComparison.Ordinal);
        Assert.Null(_api.ReadBundle()!.Generation(3));
        Assert.DoesNotContain(_api.Requests, request => request.Contains("harness-cross-g3", StringComparison.Ordinal));
    }

    // A year's window is no answer to a suspected problem while a stage is already running.
    [Fact]
    public async Task TheFlagBringsARunningStagesCutoverForwardAndNeverPutsItBack()
    {
        var start = DateTimeOffset.UtcNow;
        Assert.Equal(RootRotatorResult.Staged, await Rotator(new Clock(start), rotateNow: true).RunOnceAsync(Token));
        var scheduled = _api.ReadBundle()!.CutoverAt;

        Assert.Equal(RootRotatorResult.StageInProgress, await Rotator(new Clock(start.AddDays(1))).RunOnceAsync(Token));
        Assert.Equal(RootRotatorResult.StageInProgress, await Rotator(new Clock(start.AddDays(1)), rotateNow: true).RunOnceAsync(Token));
        Assert.Equal(scheduled, _api.ReadBundle()!.CutoverAt);

        var soon = start.AddDays(2);
        Assert.Equal(RootRotatorResult.StageInProgress, await Rotator(new Clock(soon), rotateNow: true, stage: TimeSpan.FromHours(1), cleanup: TimeSpan.FromHours(2)).RunOnceAsync(Token));
        var moved = _api.ReadBundle()!;
        Assert.Equal(soon.AddHours(1), moved.CutoverAt);
        Assert.Equal(soon.AddHours(3), moved.CleanupAt);
        Assert.Equal(RootRotatorResult.StageInProgress, await Rotator(new Clock(soon), rotateNow: true).RunOnceAsync(Token));
        Assert.Equal(soon.AddHours(1), _api.ReadBundle()!.CutoverAt);
    }

    // The end of the provisioned list: the active root stays in force and Settings says so.
    [Fact]
    public async Task AtTheLastGenerationNothingStartsAndCleanupStillRuns()
    {
        using var last = new CompanionTestPki("CN=Harness Local CA G9", "CN=Harness Device CA G9");
        var start = DateTimeOffset.UtcNow;
        var old = _pki.Bundle(Instance).Generations[0] with { Generation = 8 };
        _api.AddRootIssuer("harness-local-ca-g9", last.Root, last.RootKey);
        _api.SeedBundle(_pki.Bundle(Instance) with
        {
            ActiveGeneration = 9,
            Phase = "cutover",
            CleanupAt = start.AddMinutes(-1),
            Generations = [old, new TrustBundleGeneration(9, last.RootPem, last.DeviceCaPem, "cross", null)]
        });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Rotator(new Clock(start), rotateNow: true).RunOnceAsync(Token));
        Assert.Contains("the last this release provisions", failure.Message, StringComparison.Ordinal);
        Assert.Equal(9, _api.ReadBundle()!.ActiveGeneration);
        Assert.NotNull(_api.ReadBundle()!.Generation(8)!.RetirementPem);
        Assert.Null(_api.ReadBundle()!.TransitionGeneration);
        Assert.DoesNotContain(_api.Requests, request => request.Contains("-g10", StringComparison.Ordinal));
    }

    // A killed person's Job leaves its intent, so nobody has to notice and ask again.
    [Fact]
    public async Task ATransitionAOneOffJobBeganIsFinishedByTheNextDailyRun()
    {
        _api.FailWhen = (method, path) => method == "POST" && path.EndsWith("/issuers", StringComparison.Ordinal);
        await Assert.ThrowsAsync<HttpRequestException>(() => Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token));
        _api.FailWhen = null;
        Assert.NotNull(_api.ReadBundle()!.Pending);
        Assert.Equal(RootRotatorResult.Staged, await Rotator(TimeProvider.System).RunOnceAsync(Token));
        AssertConsistentlyStaged(_api, 2);
    }

    // A76: killed mid-transition, the next run resumes and creates nothing twice.
    [Theory]
    [InlineData("POST", "/certificates")]
    [InlineData("POST", "/issuers")]
    [InlineData("POST", "/secrets")]
    [InlineData("POST", "/certificaterequests")]
    [InlineData("DELETE", "/certificaterequests/harness-cross-g2")]
    [InlineData("PATCH", "/configmaps/harness-trust-bundle")]
    public async Task AFailedRunResumesOnTheNext(string method, string pathPart)
    {
        var failures = 0;
        _api.FailWhen = (m, p) => m == method && p.Contains(pathPart, StringComparison.Ordinal) && failures++ == 0;
        var rotator = Rotator(TimeProvider.System, rotateNow: true);
        await Assert.ThrowsAsync<HttpRequestException>(() => rotator.RunOnceAsync(Token));
        await rotator.TryReportFailureAsync(new HttpRequestException("first run"), Token);
        _api.FailWhen = null;
        var failedBundle = _api.ReadBundle()!;
        Assert.Equal(1, failedBundle.ActiveGeneration);
        Assert.Equal("failed", failedBundle.Rotator?.Result);

        Assert.Equal(RootRotatorResult.Staged, await Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token));
        AssertConsistentlyStaged(_api, 2);
        var bundle = _api.ReadBundle()!;

        // A further run on an already staged transition changes nothing.
        var before = bundle.Serialize();
        Assert.Equal(RootRotatorResult.StageInProgress, await Rotator(TimeProvider.System, rotateNow: true).RunOnceAsync(Token));
        Assert.Equal(before, _api.ReadBundle()!.Serialize());
    }

    private async Task<TrustBundleDocument> CutOverAsync(DateTimeOffset now, TimeSpan? cleanup = null, string rootDuration = "175200h")
    {
        Assert.Equal(RootRotatorResult.Staged, await Rotator(new Clock(now), rotateNow: true, cleanup: cleanup, rootDuration: rootDuration).RunOnceAsync(Token));
        var bundle = _api.ReadBundle()! with { ActiveGeneration = 2, Phase = "cutover" };
        _api.SeedBundle(bundle);
        return bundle;
    }

    // cert-manager never retries a request it failed: left there, every later run would wait for it in vain.
    [Fact]
    public async Task ARetirementRequestThatFailedIsMadeAgain()
    {
        var start = DateTimeOffset.UtcNow;
        var bundle = await CutOverAsync(start);
        _api.Objects[CompanionFakeKubernetes.CertificateRequest("harness-retire-g1")] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "CertificateRequest" };
        Assert.Equal(RootRotatorResult.CleanedUp, await Rotator(new Clock(bundle.CleanupAt!.Value.AddMinutes(1))).RunOnceAsync(Token));
        Assert.NotNull(_api.ReadBundle()!.Generation(1)!.RetirementPem);
    }

    [Fact]
    public async Task CleanupWaitsForItsDateThenIssuesASignedRetirementAndKeepsPublishingUntilExpiry()
    {
        var start = DateTimeOffset.UtcNow;
        var bundle = await CutOverAsync(start);
        // Not yet due.
        Assert.Equal(RootRotatorResult.NothingDue, await Rotator(new Clock(start.AddDays(1))).RunOnceAsync(Token));
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Issuer("harness-local-ca-g2")));

        // Due, while the old root is still valid: the retirement appears, and the step stays published.
        _api.Objects[CompanionFakeKubernetes.Certificate("harness-local-ca")] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "Certificate" };
        _api.Objects[CompanionFakeKubernetes.Issuer("harness-local-ca")] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "Issuer" };
        _api.Objects[CompanionFakeKubernetes.Certificate("harness-device-ca")] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "Certificate" };
        _api.Objects[CompanionFakeKubernetes.Issuer("harness-device-issuer")] = new System.Text.Json.Nodes.JsonObject { ["kind"] = "Issuer" };
        var cleanupDue = bundle.CleanupAt!.Value.AddMinutes(1);
        Assert.Equal(RootRotatorResult.CleanedUp, await Rotator(new Clock(cleanupDue)).RunOnceAsync(Token));
        var cleaned = _api.ReadBundle()!;
        var old = cleaned.Generation(1)!;
        Assert.NotNull(old.RetirementPem);
        using var retirement = X509Certificate2.CreateFromPem(old.RetirementPem!);
        var san = retirement.Extensions.First(extension => extension.Oid?.Value == "2.5.29.17");
        Assert.True(CompanionCertificates.TryReadSingleUriSan(san.RawData, out var uri));
        Assert.Equal($"urn:harness:retire:{Instance:D}:{Convert.ToHexStringLower(_pki.Root.GetCertHash(HashAlgorithmName.SHA256))}", uri);
        using var newRoot = X509Certificate2.CreateFromPem(cleaned.Generation(2)!.RootPem);
        Assert.True(CompanionCertificates.IsSignedBy(retirement, newRoot.GetECDsaPublicKey()!), "the newer root must directly sign the retirement");
        Assert.False(CompanionCertificates.IsCertificateAuthority(retirement));

        foreach (var removed in new[]
        {
            CompanionFakeKubernetes.Certificate("harness-local-ca"), CompanionFakeKubernetes.Issuer("harness-local-ca"),
            CompanionFakeKubernetes.Certificate("harness-device-ca"), CompanionFakeKubernetes.Issuer("harness-device-issuer")
        })
            Assert.False(_api.Objects.ContainsKey(removed), removed);
        // Never the new generation.
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Issuer("harness-local-ca-g2")));
        Assert.True(_api.Objects.ContainsKey(CompanionFakeKubernetes.Secret("harness-local-ca-g2")));

        // The old keys go too, and after their Certificates: cert-manager would recreate them otherwise.
        var deletes = _api.Requests.Where(request => request.StartsWith("DELETE ", StringComparison.Ordinal)).ToArray();
        var rootSecret = Array.FindIndex(deletes, request => request.EndsWith("/secrets/harness-local-ca", StringComparison.Ordinal));
        var deviceSecret = Array.FindIndex(deletes, request => request.EndsWith("/secrets/harness-device-ca", StringComparison.Ordinal));
        Assert.True(rootSecret >= 0 && deviceSecret >= 0, string.Join("\n", deletes));
        Assert.True(rootSecret > Array.FindIndex(deletes, request => request.EndsWith("/certificates/harness-local-ca", StringComparison.Ordinal)));
        Assert.True(deviceSecret > Array.FindIndex(deletes, request => request.EndsWith("/certificates/harness-device-ca", StringComparison.Ordinal)));
        Assert.DoesNotContain(deletes, request => request.Contains("-g2", StringComparison.Ordinal) && request.Contains("/secrets/", StringComparison.Ordinal));
        // This run leaves the active generation as the server recorded it.
        Assert.Equal(2, cleaned.ActiveGeneration);
    }

    // A76: the cluster may refuse a retired key's delete, as the policy does with no Ready server certificate.
    // That must not hold back the retirement, must reach Settings, and must clear itself once a later run gets through.
    [Fact]
    public async Task ARefusedKeyDeleteIsReportedKeepsTheRetirementAndTheNextRunFinishes()
    {
        var start = DateTimeOffset.UtcNow;
        var bundle = await CutOverAsync(start);
        var due = new Clock(bundle.CleanupAt!.Value.AddMinutes(1));
        _api.FailWhen = (method, path) => method == "DELETE" && path == CompanionFakeKubernetes.Secret("harness-local-ca");

        var refused = Rotator(due);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => refused.RunOnceAsync(Token));
        Assert.Contains("Cleanup is blocked", failure.Message, StringComparison.Ordinal);
        Assert.Contains("harness-local-ca", failure.Message, StringComparison.Ordinal);
        Assert.True(RootRotator.IsExpectedFailure(failure));
        await refused.TryReportFailureAsync(failure, Token);

        var reported = _api.ReadBundle()!;
        Assert.NotNull(reported.Generation(1)!.RetirementPem);
        Assert.Equal("failed", reported.Rotator!.Result);
        Assert.Contains("Cleanup is blocked", reported.Rotator.Failure, StringComparison.Ordinal);
        Assert.Equal(2, reported.ActiveGeneration);

        _api.FailWhen = null;
        _api.Requests.Clear();
        Assert.Equal(RootRotatorResult.CleanedUp, await Rotator(due).RunOnceAsync(Token));
        var finished = _api.ReadBundle()!;
        Assert.Null(finished.Rotator!.Failure);
        Assert.Equal(reported.Generation(1)!.RetirementPem, finished.Generation(1)!.RetirementPem);
        Assert.DoesNotContain(_api.Requests, request => request.Contains("harness-retire", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARunWithNothingToDoClearsAnEarlierFailure()
    {
        var rotator = Rotator(new Clock(DateTimeOffset.UtcNow));
        await rotator.TryReportFailureAsync(new InvalidOperationException("earlier"), Token);
        Assert.Equal("earlier", _api.ReadBundle()!.Rotator!.Failure![^7..]);
        Assert.Equal(RootRotatorResult.NothingDue, await rotator.RunOnceAsync(Token));
        Assert.Null(_api.ReadBundle()!.Rotator!.Failure);
    }

    [Fact]
    public async Task TheStepStopsBeingPublishedOnlyWhenTheOldRootHasExpired()
    {
        var start = DateTimeOffset.UtcNow;
        // The successor outlives the old root by more than the 730 days that would make it due.
        await CutOverAsync(start, TimeSpan.Zero, "210000h");
        var bundle = _api.ReadBundle()!;
        var cleanupDue = bundle.CleanupAt!.Value.AddSeconds(1);
        Assert.Equal(RootRotatorResult.CleanedUp, await Rotator(new Clock(cleanupDue)).RunOnceAsync(Token));
        var stillPublished = _api.ReadBundle()!;
        Assert.Equal("cleanup", stillPublished.Phase);
        Assert.NotNull(stillPublished.Generation(1));

        var afterExpiry = new DateTimeOffset(_pki.Root.NotAfter.ToUniversalTime()).AddDays(1);
        Assert.Equal(RootRotatorResult.CleanedUp, await Rotator(new Clock(afterExpiry)).RunOnceAsync(Token));
        var finished = _api.ReadBundle()!;
        Assert.Equal("stable", finished.Phase);
        Assert.Null(finished.TransitionGeneration);
        Assert.Null(finished.Generation(1));
        Assert.Equal(2, finished.ActiveGeneration);
        // After cutover the served chain carries the cross-certificate, and only the new root authenticates clients.
        Assert.DoesNotContain(_pki.RootPem.Trim(), _api.BundleData(TrustBundleDocument.ClientRootsKey), StringComparison.Ordinal);
    }

    [Fact]
    public void GenerationZeroAndTenAreNotBundled()
    {
        var document = _pki.Bundle(Instance) with { ActiveGeneration = 10 };
        Assert.Throws<InvalidDataException>(() => TrustBundleDocument.Parse(document.Serialize()));
        var withKey = _pki.Bundle(Instance) with { Generations = [new TrustBundleGeneration(1, "-----BEGIN EC PRIVATE KEY-----", null, null, null)] };
        Assert.Throws<InvalidDataException>(() => TrustBundleDocument.Parse(withKey.Serialize()));
        Assert.Throws<InvalidDataException>(() => TrustBundleDocument.Parse("{not json"));
    }

    [Fact]
    public void BundleRenderingFollowsThePhase()
    {
        using var g2 = new CompanionTestPki("CN=G2", "CN=DG2");
        var stable = _pki.Bundle(Instance);
        Assert.Equal(_pki.RootPem, stable.RenderClientRoots());
        Assert.Equal(string.Empty, stable.RenderCrossCertificates());

        var cross = "-----BEGIN CERTIFICATE-----\nCROSS\n-----END CERTIFICATE-----\n";
        var staging = stable with
        {
            Phase = "staging",
            TransitionGeneration = 2,
            Generations = [.. stable.Generations, new TrustBundleGeneration(2, g2.RootPem, g2.DeviceCaPem, cross, null)]
        };
        Assert.Equal(_pki.RootPem + g2.RootPem, staging.RenderClientRoots());
        Assert.Equal(string.Empty, staging.RenderCrossCertificates());
        Assert.Equal(2, staging.AcceptedClientGenerations().Count());

        var cutover = staging with { ActiveGeneration = 2, Phase = "cutover" };
        Assert.Equal(g2.RootPem, cutover.RenderClientRoots());
        Assert.Equal(cross, cutover.RenderCrossCertificates());
        Assert.Equal(2, Assert.Single(cutover.AcceptedClientGenerations()).Generation);
        Assert.Equal(2, CompanionTrustView.IssuerGenerationFor(cutover, null));
        Assert.Equal(1, CompanionTrustView.IssuerGenerationFor(staging, null));
        Assert.Equal(1, CompanionTrustView.IssuerGenerationFor(staging, 1));
        Assert.Equal(2, CompanionTrustView.IssuerGenerationFor(staging, 2));
    }

    [Fact]
    public async Task TheRootRotatorModeHoldsNoServerConfiguration()
    {
        // The mode returns before the web host exists; a run without the rotator's own directory fails
        // cleanly on what it lacks instead of reading anything of the server's.
        var directory = Path.Combine(Path.GetTempPath(), "harness-rotator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "namespace"), "harness\n", Token);
            Environment.SetEnvironmentVariable("HARNESS_ROTATOR_SERVICE_ACCOUNT_DIRECTORY", directory);
            Environment.SetEnvironmentVariable("HARNESS_ROTATOR_STAGE_SECONDS", "60");
            var options = RootRotatorOptions.FromEnvironment();
            Assert.Equal("harness", options.Namespace);
            Assert.Equal(TimeSpan.FromSeconds(60), options.StageWindow);
            Assert.Equal(RootRotatorOptions.DefaultStartBeforeExpiry, options.StartBeforeExpiry);
            Assert.False(options.RotateNow);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ROTATOR_SERVICE_ACCOUNT_DIRECTORY", null);
            Environment.SetEnvironmentVariable("HARNESS_ROTATOR_STAGE_SECONDS", null);
            Directory.Delete(directory, recursive: true);
        }
    }
}
