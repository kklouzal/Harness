using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Explicit operator opt-in: real speech HTTP, with a unique owner/defaults in
// harness_test. This is not production HTTP ingress or a Cloak playback test.
[Collection(InstanceScope.Name)]
public sealed class SpeechProviderLiveSmokeTests(ITestOutputHelper output)
{
    private const string Sentence = "The speech integration check is ready.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        WriteIndented = true
    };

    [PostgreSqlFact]
    public async Task ConfiguredOwnerDefaultsRoundTripGenericSpeechThroughRealHttp()
    {
        var snapshotPath = Environment.GetEnvironmentVariable("HARNESS_TEST_SPEECH_SNAPSHOT");
        if (string.IsNullOrWhiteSpace(snapshotPath))
            Assert.Skip("Set HARNESS_TEST_SPEECH_SNAPSHOT and HARNESS_TEST_SPEECH_REPORT_DIR for explicit live speech requests.");
        var reportDirectory = Environment.GetEnvironmentVariable("HARNESS_TEST_SPEECH_REPORT_DIR");
        Assert.False(string.IsNullOrWhiteSpace(reportDirectory), "A new speech report directory is required.");
        var connectionString = InstanceScope.ConnectionString!;
        Assert.Equal("harness_test", new NpgsqlConnectionStringBuilder(connectionString).Database);
        var token = TestContext.Current.CancellationToken;

        byte[] snapshotBytes;
        await using (var input = new FileStream(snapshotPath!, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.InRange(input.Length, 1, 64 * 1024);
            snapshotBytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(snapshotBytes, token);
        }
        var snapshot = JsonSerializer.Deserialize<Snapshot>(snapshotBytes, Json);
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot.Schema);
        Assert.NotEqual(default, snapshot.CapturedAt);
        Assert.NotNull(snapshot.SpeechToText);
        Assert.NotNull(snapshot.TextToSpeech);
        var stt = Normalize(snapshot.SpeechToText, ProviderTypes.OpenAiSpeechToText,
            OpenAiSpeechToTextProviderAdapter.PluginDescriptor, 0);
        var tts = Normalize(snapshot.TextToSpeech, ProviderTypes.OpenAiTextToSpeech,
            OpenAiTextToSpeechProviderAdapter.PluginDescriptor, 1);

        var directory = Path.GetFullPath(reportDirectory!);
        Assert.False(Directory.Exists(directory), "Speech evidence directory must be new; old evidence is preserved.");
        Directory.CreateDirectory(directory);
        // CreateNew on every artifact prevents overwriting any concurrent/prior receipt.
        await WriteNewAsync(Path.Combine(directory, "snapshot.json"), snapshotBytes);
        var report = new Dictionary<string, object?>
        {
            ["schema"] = 1,
            ["scope"] = "Harness service/default selection in harness_test with a live-config snapshot and real downstream HTTP; no production ingress, conversation, or Cloak event",
            ["snapshotSha256"] = Convert.ToHexStringLower(SHA256.HashData(snapshotBytes)),
            ["snapshot"] = snapshot,
            ["expectedText"] = Sentence,
            ["status"] = "incomplete",
            ["phase"] = "fixture_setup"
        };
        await WriteNewAsync(Path.Combine(directory, "intent.json"), JsonSerializer.SerializeToUtf8Bytes(report, Json));
        CurrentUser? owner = null;
        ServiceProvider? services = null;
        FileStream? wave = null;
        List<Exception> failures = [];
        try
        {
            var configuration = PostgresTestSupport.Configuration(connectionString,
                $"speech-live-{Guid.NewGuid():N}", "Speech integration fixture");
            owner = await TestDatabase.InitializeAsync(configuration);
            report["testOwnerId"] = owner.Id;
            var sttId = Guid.NewGuid();
            var ttsId = Guid.NewGuid();
            report["allocatedTestProviderIds"] = new { speechToText = sttId, textToSpeech = ttsId };
            await SeedDefaultsAsync(connectionString, owner.Id, sttId, stt, ttsId, tts, token);
            var registry = new ProviderRegistryStore(configuration);
            var selectedStt = await registry.GetDefaultSpeechToTextAsync(owner.Id, token);
            var selectedTts = await registry.GetDefaultTextToSpeechAsync(owner.Id, token);
            Assert.NotNull(selectedStt);
            Assert.NotNull(selectedTts);
            Assert.Equal(sttId, selectedStt.Id);
            Assert.Equal(ttsId, selectedTts.Id);
            Assert.Equal(snapshot.SpeechToText.Model, selectedStt.Model);
            Assert.Equal(snapshot.TextToSpeech.Model, selectedTts.Model);
            Assert.Equal(snapshot.TextToSpeech.DefaultVoice,
                OpenAiSpeechProviderConfiguration.DefaultVoice(selectedTts));
            report["selectedTestProviderIds"] = new { speechToText = sttId, textToSpeech = ttsId };

            var collection = new ServiceCollection();
            collection.AddHttpClient(OpenAiSpeechTransport.HttpClientName,
                client => client.Timeout = Timeout.InfiniteTimeSpan);
            services = collection.BuildServiceProvider();
            var transport = new OpenAiSpeechTransport(services.GetRequiredService<IHttpClientFactory>());
            var speech = new ProviderSpeechService(registry, new ProviderAdapterCatalog([
                new OpenAiSpeechToTextProviderAdapter(transport),
                new OpenAiTextToSpeechProviderAdapter(transport)
            ]));
            wave = new FileStream(Path.Combine(directory, "speech.wav"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            {
                await using var bounded = new AttachmentWriteStream(wave,
                    ProviderSpeechContract.MaxAudioBytes,
                    () => new ProviderProtocolException("Live speech audio exceeds the existing 25 MiB limit."));
                report["phase"] = "text_to_speech";
                var clock = Stopwatch.StartNew();
                var audio = await speech.SynthesizeAsync(owner.Id, new(Sentence), bounded, token);
                report["textToSpeechSeconds"] = clock.Elapsed.TotalSeconds;
                report["audioMediaType"] = audio.MediaType;
                report["audioBytes"] = wave.Length;
                Assert.Equal("audio/wav", audio.MediaType);
                Assert.InRange(wave.Length, 1, ProviderSpeechContract.MaxAudioBytes);
                // The actual adapter already validates RIFF/WAVE structure while writing.
                await wave.FlushAsync(token);
                wave.Position = 0;
                report["audioSha256"] = Convert.ToHexStringLower(await SHA256.HashDataAsync(wave, token));
                wave.Position = 0;
                report["phase"] = "speech_to_text";
                clock.Restart();
                var transcription = await speech.TranscribeAsync(owner.Id,
                    new(wave, audio.MediaType, FileName: "speech-check.wav"), token);
                report["speechToTextSeconds"] = clock.Elapsed.TotalSeconds;
                report["actualText"] = transcription.Text;
                report["language"] = transcription.Language;
                Assert.True(transcription.Text.Any(char.IsLetter), "The generic speech fixture must return lexical text.");
                report["exactTextIgnoringCase"] = string.Equals(Sentence, transcription.Text,
                    StringComparison.OrdinalIgnoreCase);
                report["semanticReviewRequired"] = true;
                report["status"] = "transport_passed_semantic_review_required";
                report["phase"] = "completed";
            }
        }
        catch (Exception exception)
        {
            failures.Add(exception);
            report["status"] = "failed";
            report["failureType"] = exception.GetType().FullName;
        }
        finally
        {
            try
            {
                if (wave is not null) await wave.DisposeAsync();
            }
            catch (Exception cleanup) { failures.Add(cleanup); }
            try
            {
                if (services is not null) await services.DisposeAsync();
            }
            catch (Exception cleanup) { failures.Add(cleanup); }
            try
            {
                if (owner is not null)
                {
                    await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
                    report["testOwnerDeleted"] = true;
                }
            }
            catch (Exception cleanup) { failures.Add(cleanup); }
            try
            {
                if (failures.Count > 0) report["status"] = "failed";
                report["failureTypes"] = failures.Select(error => error.GetType().FullName).ToArray();
                await WriteNewAsync(Path.Combine(directory, "report.json"), JsonSerializer.SerializeToUtf8Bytes(report, Json));
            }
            catch (Exception publication) { failures.Add(publication); }
        }
        try
        {
            if (failures.Count > 0)
                throw new AggregateException(
                    $"Live speech smoke, fixture cleanup, or report publication failed; test owner: {owner?.Id.ToString() ?? "not returned"}.", failures);
            output.WriteLine("Speech transport completed; evidence={0}; semantic review remains explicit.", directory);
        }
        finally { failures.Clear(); }
    }

    private static ProviderConfigInput Normalize(
        Endpoint endpoint, string type, ProviderPluginDescriptor descriptor, int displayOrder)
    {
        Assert.Equal(type, endpoint.Type);
        Assert.NotEqual(Guid.Empty, endpoint.SourceProviderId);
        if (type == ProviderTypes.OpenAiSpeechToText) Assert.Null(endpoint.DefaultVoice);
        var configuration = type == ProviderTypes.OpenAiSpeechToText
            ? JsonSerializer.SerializeToElement(new { baseUrl = endpoint.BaseUrl })
            : JsonSerializer.SerializeToElement(new { baseUrl = endpoint.BaseUrl, defaultVoice = endpoint.DefaultVoice });
        Assert.True(ProviderConfig.TryNormalize("Speech live fixture", type, endpoint.Model,
            endpoint.RequestTimeoutSeconds, true, displayOrder, configuration, descriptor,
            out var input, out var error), error);
        return input!;
    }

    private static async Task SeedDefaultsAsync(string connectionString, Guid ownerId,
        Guid sttId, ProviderConfigInput stt, Guid ttsId, ProviderConfigInput tts, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        foreach (var (id, provider) in new[] { (sttId, stt), (ttsId, tts) })
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO providers(id, owner_user_id, name, type, base_url, model,
                    request_timeout_seconds, enabled, display_order, configuration)
                VALUES(@id, NULL, @name, @type, @url, @model, @timeout, TRUE, @order, @configuration::jsonb);
                """, connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("owner", ownerId);
            command.Parameters.AddWithValue("name", provider.Name);
            command.Parameters.AddWithValue("type", provider.Type);
            command.Parameters.AddWithValue("url", provider.BaseUrl!);
            command.Parameters.AddWithValue("model", provider.Model);
            command.Parameters.AddWithValue("timeout", provider.RequestTimeoutSeconds);
            command.Parameters.AddWithValue("order", provider.DisplayOrder);
            command.Parameters.AddWithValue("configuration", provider.ConfigurationJson);
            await command.ExecuteNonQueryAsync(token);
        }
        // Initialization already owns the required chat default. Only change the
        // two speech selectors on that exact fixture row, in this transaction.
        await using var defaults = new NpgsqlCommand("""
            UPDATE provider_defaults
            SET default_speech_to_text_provider_id = @stt, default_text_to_speech_provider_id = @tts
            WHERE owner_user_id IS NULL;
            """, connection, transaction);
        defaults.Parameters.AddWithValue("owner", ownerId);
        defaults.Parameters.AddWithValue("stt", sttId);
        defaults.Parameters.AddWithValue("tts", ttsId);
        Assert.Equal(1, await defaults.ExecuteNonQueryAsync(token));
        await transaction.CommitAsync(token);
    }

    private static async Task WriteNewAsync(string path, byte[] bytes)
    {
        // Teardown/reporting remain possible after the request token is cancelled.
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await destination.WriteAsync(bytes);
    }

    private sealed record Snapshot(int Schema, DateTimeOffset CapturedAt,
        Endpoint SpeechToText, Endpoint TextToSpeech);
    private sealed record Endpoint(Guid SourceProviderId, string Type, string BaseUrl,
        string Model, int RequestTimeoutSeconds, string? DefaultVoice = null);
}
