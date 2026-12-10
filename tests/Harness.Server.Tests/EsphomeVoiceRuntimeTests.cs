using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class EsphomeVoiceRuntimeTests
{
    [PostgreSqlFact]
    public async Task ContinuousSpeechUsesCurrentOptInAndOptionalAgentNameBeforeCreatingATurn()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var config = PostgresTestSupport.Configuration(cs, $"continuous-voice-{Guid.NewGuid():N}", "Voice owner");
        config["VoiceDevices:AllowedNetworks"] = "192.168.241.201/32";
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        await using var app = new DatabaseApplicationFactory(cs, owner);
        using var client = app.CreateClient();
        var conversation = await PostgresTestSupport.CreateConversation(client);
        await SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs,
            "UPDATE agents SET name='Claudia' WHERE id=@agent", ("agent", conversation.AgentId));

        var store = new EsphomeVoiceStore(config, new CredentialProtector(new byte[32]));
        var deviceId = Guid.NewGuid();
        var request = new EsphomeVoiceEndpoints.SaveEsphomeVoiceDeviceRequest(
            "Test speaker", "192.168.241.201", 6053, conversation.AgentId, conversation.Id,
            true, null, false, "agent", ["stop"], null);
        var local = Assert.IsType<EsphomeVoiceRegistration>(await store.SaveAsync(owner.Id, deviceId,
            EsphomeVoiceEndpoints.Normalize(request), new byte[32], create: true, null, token));
        var turns = app.Services.GetRequiredService<EsphomeVoiceTurns>();
        var admitted = new List<Guid>();

        // A voice request with no wake is refused on the default profile.
        Assert.Null(await AdmitAsync(local, "Claudia, can you hear me?", ambient: true));
        var named = Assert.IsType<EsphomeVoiceRegistration>(await store.SaveAsync(owner.Id, deviceId,
            EsphomeVoiceEndpoints.Normalize(request with { ContinuousListening = true, RequireAgentName = true }),
            null, create: false, local.Revision, token));
        Assert.Null(await AdmitAsync(local, "Claudia, are you there?", ambient: true));
        Assert.Null(await AdmitAsync(named, "I was talking to Claudia earlier.", ambient: true));
        Assert.Empty(admitted);

        var called = Assert.IsType<Guid>(await AdmitAsync(named, "Claudia, how are you?", ambient: true));
        await FinishAsync(called);
        var explicitWake = Assert.IsType<Guid>(await AdmitAsync(named, "How about tomorrow?", ambient: false));
        await FinishAsync(explicitWake);

        var open = Assert.IsType<EsphomeVoiceRegistration>(await store.SaveAsync(owner.Id, deviceId,
            EsphomeVoiceEndpoints.Normalize(request with { ContinuousListening = true, RequireAgentName = false }),
            null, create: false, named.Revision, token));
        var noWake = Assert.IsType<Guid>(await AdmitAsync(open, "And what's next?", ambient: true));
        Assert.Equal(new[] { called, explicitWake, noWake }, admitted);
        Assert.Equal(3L, await SchemaVersionFivePostgreSqlTests.ScalarAsync<long>(cs, """
            SELECT count(*) FROM messages WHERE conversation_id=@conversation AND role='user'
            """, ("conversation", conversation.Id)));

        // An emphasis-marked transcript becomes the user message; the name check reads the plain transcript.
        await FinishAsync(noWake);
        var renamed = Assert.IsType<EsphomeVoiceRegistration>(await store.SaveAsync(owner.Id, deviceId,
            EsphomeVoiceEndpoints.Normalize(request with { ContinuousListening = true, RequireAgentName = true }),
            null, create: false, open.Revision, token));
        var stressed = Assert.IsType<Guid>(await turns.AdmitAsync(renamed, Guid.NewGuid(), "Claudia, I really need this",
            ambient: true, admitted.Add, token, marked: "*Claudia*, I **really** need this"));
        Assert.Equal("*Claudia*, I **really** need this", await SchemaVersionFivePostgreSqlTests.ScalarAsync<string>(cs,
            "SELECT content FROM messages WHERE run_id=@run AND role='user'", ("run", stressed)));

        Task<Guid?> AdmitAsync(EsphomeVoiceRegistration registration, string transcript, bool ambient) =>
            turns.AdmitAsync(registration, Guid.NewGuid(), transcript, ambient, admitted.Add, token);

        Task FinishAsync(Guid run) => SchemaVersionFivePostgreSqlTests.ExecuteAsync(cs, """
            UPDATE runs SET status='succeeded',started_at=clock_timestamp(),completed_at=clock_timestamp()
            WHERE id=@run
            """, ("run", run));
    }

    [Fact]
    public void VoicePcmIsBoundedAndEncodedInLibreEchoCompatibleWave()
    {
        byte[] pcm = [0x01, 0x02, 0x03, 0x04];
        var wav = EsphomeVoiceTurns.ToWave(pcm);
        Assert.Equal(pcm, wav[44..]);
        Assert.Equal(16_000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(pcm.Length, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        EsphomeVoiceTurns.ValidatePlaybackWave(wav);
        Assert.Throws<InvalidDataException>(() => EsphomeVoiceTurns.ToWave([0]));
        Assert.Throws<InvalidDataException>(() => EsphomeVoiceTurns.ToWave(new byte[EsphomeVoiceTurns.MaximumPcmBytes + 2]));
    }

    [Theory]
    [InlineData("https://harness.example/", true)]
    [InlineData("http://harness.example/", false)]
    [InlineData("https://private@harness.example/", false)]
    [InlineData("https://harness.example/subpath", false)]
    [InlineData("https://harness.example/?secret=abc", false)]
    [InlineData("https://[fd00::1]/", false)]
    [InlineData("https://harness.local:0/", false)]
    [InlineData("https://harness_lab.local/", false)]
    [InlineData("https://harness-.local/", false)]
    public void PlaybackRequiresAnHttpsOrigin(string address, bool accepted) =>
        Assert.Equal(accepted, EsphomeReplyAudio.ReadBaseUri(address) is not null);

    [Fact]
    public void PlaybackOriginUsesTheAsciiHostnameAcceptedByTheBridgeAndFirmware()
    {
        var origin = EsphomeReplyAudio.ReadBaseUri("https://höme.example.:8443/");
        Assert.Equal("https://xn--hme-sna.example:8443/", origin?.AbsoluteUri);
    }

    [Theory]
    [InlineData("That’s   enough!", "that's enough", true)]
    [InlineData("Arrête…", "arrête", true)]
    [InlineData("Please stop the timer.", "stop", false)]
    public void StandaloneStopPhrasesUseTheRegistrationWordBoundaries(string transcript, string phrase, bool expected)
    {
        Assert.Equal(expected, EsphomeVoiceTurns.IsStop(transcript, [phrase]));
    }

    [Fact]
    public void OfflineStatusShowsKnownDiagnosticsAndKeepsUnrecognizedChildOutputPrivate()
    {
        var known = JsonSerializer.SerializeToElement(new { error = "ESPHome authentication or connection failed." });
        Assert.Contains("encryption key", EsphomeVoiceRuntime.DisconnectReason(known), StringComparison.Ordinal);
        var other = JsonSerializer.SerializeToElement(new { error = "secret from device" });
        Assert.Equal("The voice transport disconnected.", EsphomeVoiceRuntime.DisconnectReason(other));
    }

    [Fact]
    public async Task LineReaderCannotAccumulateAnOversizeOrTruncatedChildFrame()
    {
        using var partial = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes("partial")));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            new EsphomeVoiceRuntime.BridgeLines(partial).NextAsync(CancellationToken.None));
        using var large = new StreamReader(new MemoryStream(new byte[2_561_025]));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new EsphomeVoiceRuntime.BridgeLines(large).NextAsync(CancellationToken.None));
    }

    [Fact]
    public void ReplyTicketAllowsFirmwareRetriesAndIsScopedToTheDeviceRevision()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["VoiceDevices:PlaybackBaseUrl"] = "https://harness.example/" }).Build();
        var replies = new EsphomeReplyAudio(config);
        var device = new EsphomeVoiceRegistration(Guid.NewGuid(), Guid.NewGuid(), "Echo", "192.168.1.4", 6053,
            Guid.NewGuid(), Guid.NewGuid(), true, [], false, "agent", ["stop"], [], Guid.NewGuid());
        var turn = Guid.NewGuid();
        var run = Guid.NewGuid();
        var url = replies.Publish(device, turn, run, [42]);
        Assert.NotNull(url);
        var token = new Uri(url).Segments[^1];
        replies.Revoke(device.Id, Guid.NewGuid(), turn);
        for (var attempt = 0; attempt < 7; attempt++)
        {
            var reply = Assert.IsType<EsphomeReplyAudio.Reply>(replies.TryFetch(token));
            Assert.Equal(device.OwnerUserId, reply.Owner);
            Assert.Equal(run, reply.Run);
        }
        Assert.Null(replies.TryFetch(token));
        var next = new Uri(replies.Publish(device, turn, run, [43])!).Segments[^1];
        Assert.NotNull(replies.TryFetch(next));
        replies.Revoke(device.Id, device.Revision, turn);
        Assert.Null(replies.TryFetch(next));
    }
}
