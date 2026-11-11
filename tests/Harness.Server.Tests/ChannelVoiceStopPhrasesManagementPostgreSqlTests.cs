using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A voice binding's stop words (docs/channels.md#voice-stop-word).
public sealed partial class ChannelManagementPostgreSqlTests
{
    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceStopPhrasesManagementPostgreSqlCases
    {
        private static string[] Phrases(JsonElement binding) =>
            binding.GetProperty("voiceStopPhrases").EnumerateArray().Select(item => item.GetString()!).ToArray();

        private static async Task<string[]?> StoredAsync(Guid binding)
        {
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT voice_stop_phrases FROM channel_bindings WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", binding);
            return await command.ExecuteScalarAsync() as string[];
        }

        [PostgreSqlFact]
        public async Task StopWordsDefaultToStopAreNormalizedKeptWhenOmittedValidatedAndVoiceOnly()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var body = fixture.Binding("stop-words-default");
                using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var binding = await Json(create);
                var bindingId = binding.GetProperty("id").GetGuid();
                Assert.Equal(["stop"], Phrases(binding));
                Assert.Null(await StoredAsync(bindingId));

                var listed = fixture.Binding("stop-words-create");
                listed["voiceStopPhrases"] = new[] { " Cancel ", "BE  quiet", "cancel" };
                using (var created = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", listed))
                {
                    Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                    Assert.Equal(["cancel", "be quiet"], Phrases(await Json(created)));
                }

                // Normalized, de-duplicated, in the given order; omitted and null keep the list.
                body["voiceStopPhrases"] = new[] { "Be quiet", "Cancel", "stop", "cancel" };
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(["be quiet", "cancel", "stop"], Phrases(binding));
                Assert.Equal(["be quiet", "cancel", "stop"], (await StoredAsync(bindingId))!);
                body.Remove("voiceStopPhrases");
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(["be quiet", "cancel", "stop"], Phrases(binding));
                body["voiceStopPhrases"] = null;
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(["be quiet", "cancel", "stop"], Phrases(binding));
                var read = (await fixture.Client.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings"))!
                    .Single(row => row.GetProperty("id").GetGuid() == bindingId);
                Assert.Equal(["be quiet", "cancel", "stop"], Phrases(read));
                // The default list is stored as none of its own.
                body["voiceStopPhrases"] = new[] { "STOP" };
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(["stop"], Phrases(binding));
                Assert.Null(await StoredAsync(bindingId));
                body["voiceStopPhrases"] = new[] { "cancel" };
                binding = await fixture.SaveAsync(binding, body);

                // Refused, with the entry's number; the stored list is unchanged.
                foreach (var (entries, message) in new (object, string)[]
                {
                    (Array.Empty<string>(), "A voice binding needs at least one stop word."),
                    (new[] { "cancel", "stop!" }, "Stop word 2 may contain only letters, digits, apostrophes and spaces."),
                    (new[] { "one two three four five" }, "Stop word 1 must be at most 4 words."),
                    (new[] { "please" }, "Stop word 1 needs a word other than hey, ok, okay, please, it, that, now, talking and playing."),
                    (new[] { "stop", "Voice name agent stop" }, "Stop word 2 must not contain the agent’s name."),
                    (Enumerable.Range(0, 17).Select(index => $"word{index}").ToArray(), "At most 16 stop words can be set."),
                })
                {
                    body["voiceStopPhrases"] = entries;
                    body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                    using var refused = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body);
                    Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                    Assert.Equal(message, (await Json(refused)).GetProperty("error").GetString());
                }
                Assert.Equal(["cancel"], (await StoredAsync(bindingId))!);
                var named = fixture.Binding("stop-words-named");
                named["voiceStopPhrases"] = new[] { "voice name agent" };
                using (var namedCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", named))
                    Assert.Equal(HttpStatusCode.BadRequest, namedCreate.StatusCode);

                // A new agent is checked against the list the binding keeps: the Administrator edits the list to change agent.
                var cancelAgent = await CreateAgent(fixture.Client, "Cancel");
                body.Remove("voiceStopPhrases");
                body["agentId"] = cancelAgent;
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var keptNamesAgent = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
                {
                    Assert.Equal(HttpStatusCode.BadRequest, keptNamesAgent.StatusCode);
                    Assert.Equal("Stop word 1 must not contain the agent’s name.", (await Json(keptNamesAgent)).GetProperty("error").GetString());
                }
                Assert.Equal(["cancel"], (await StoredAsync(bindingId))!);
                body["voiceStopPhrases"] = new[] { "halt" };
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(cancelAgent, binding.GetProperty("agentId").GetGuid());
                Assert.Equal(["halt"], Phrases(binding));
                // Keeping the agent keeps the list.
                body.Remove("voiceStopPhrases");
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(["halt"], Phrases(binding));

                // An ordinary User cannot read or change them.
                var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(PostgreSqlFactAttribute.ConnectionString!,
                    $"stop-words-user-{Guid.NewGuid():N}", "Ordinary"));
                try
                {
                    await using var userFactory = new DatabaseApplicationFactory(PostgreSqlFactAttribute.ConnectionString!, user with { Role = AccountRoles.User });
                    using var client = userFactory.CreateClient();
                    body["voiceStopPhrases"] = new[] { "silence" };
                    using var forbidden = await client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body);
                    Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
                    Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/channel-bindings")).StatusCode);
                    Assert.Equal(["halt"], (await StoredAsync(bindingId))!);
                }
                finally { await PostgresTestSupport.DeleteUsers(PostgreSqlFactAttribute.ConnectionString!, user.Id); }

                // A text binding has none: it refuses a list, and becoming text clears it; voice again is the default.
                body["channelMode"] = "text";
                body.Remove("voiceStopPhrases");
                binding = await fixture.SaveAsync(binding, body);
                Assert.Empty(Phrases(binding));
                Assert.Null(await StoredAsync(bindingId));
                body["voiceStopPhrases"] = new[] { "cancel" };
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var textList = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
                {
                    Assert.Equal(HttpStatusCode.BadRequest, textList.StatusCode);
                    Assert.Equal("Voice stop words are available only for voice channels.", (await Json(textList)).GetProperty("error").GetString());
                }
                body["channelMode"] = "voice";
                body.Remove("voiceStopPhrases");
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal(["stop"], Phrases(binding));
                body["voiceStopPhrases"] = "cancel";
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                using (var malformed = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body))
                    Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            });
        }
    }
}
